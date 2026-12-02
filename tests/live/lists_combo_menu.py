#!/usr/bin/env python3
"""Live test against tests/live/win32_testwindow.ps1 (real Win32 controls, ideally in a 32-bit process).

Checks the findings from real use fixed in 0.6.0:
  within   row search in a list scope (native, complete), ambiguous_within, not_found names the scope and the selection
  combo    set_value on a drop-down list chooses the entry and notifies the program (CBN_SELCHANGE), reacted only for
           changes outside the field, no prefix match
  label    find names the caption left of a field when the UIA name is a foreign text
  menu     one path element lists the entries, command starting another process -> window_opened, modal box -> blocked,
           question box answered with "No"

Usage: lists_combo_menu.py <kraft-host> [--kraft path/to/kraft-call.py]
Prerequisite: the test window is open in the user's session and powershell.exe is allowed in the instance.
"""
import argparse, json, subprocess, sys, time

ap = argparse.ArgumentParser()
ap.add_argument("host")
ap.add_argument("--kraft", default=__file__.rsplit("/tests/", 1)[0] + "/vps/kraft-call.py")
args = ap.parse_args()
fails = 0


def call(tool, a):
    t = time.time()
    p = subprocess.run([args.kraft, args.host, tool, json.dumps(a)], capture_output=True, text=True, timeout=120)
    d = json.loads(p.stdout)
    r = d.get("result", {})
    r["_isError"] = d.get("isError")
    r["_sec"] = round(time.time() - t, 2)
    return r


def check(name, ok, info=""):
    global fails
    fails += 0 if ok else 1
    print(("PASS " if ok else "FAIL ") + name + (" | " + info if info else ""))


def short(r, *keys):
    return json.dumps({k: r.get(k) for k in keys}, ensure_ascii=False)


wins = call("windows", {"process": "powershell.exe"})["windows"]
main = next(w["hwnd"] for w in wins if w["title"].startswith("kraft test window"))
print("test window", main)
# leftovers of an earlier run: answer open boxes ("No" never triggers anything)
for w in wins:
    if w["title"] in ("Question", "Information"):
        for b in ("No", "Nein", "OK"):
            if not call("act", {"window": w["hwnd"], "target": {"role": "Button", "name": b}, "action": "invoke", "timeout_ms": 1500}).get("_isError"):
                break
    elif w["title"] == "Test configurator":
        call("close", {"window": w["hwnd"]})

# ---- within (finding: ListItem with within not found, unwanted action on the old selection)
r = call("find", {"window": main, "target": {"role": "ListItem", "name": "7100", "within": {"aid": "1000", "role": "List"}}})
check("within: row 7100 of 120 found completely", r.get("count") == 1 and not r.get("truncated"), short(r, "count", "truncated", "ms"))
r = call("act", {"window": main, "target": {"role": "ListItem", "name": "2003", "within": {"aid": "1000", "role": "List"}}, "action": "select"})
check("within: select 2003, result names the selection", r.get("effect") == "changed" and (r.get("list") or {}).get("selected") == ["2003"],
      short(r, "effect", "method", "list", "ms"))
r = call("act", {"window": main, "target": {"role": "ListItem", "name": "A1", "within": {"role": "List"}}, "action": "select"})
check("within: two lists -> ambiguous_within", r.get("code") == "ambiguous_within" and len(r.get("candidates", [])) == 2,
      short(r, "code", "error") + " candidates=" + str([c.get("aid") for c in r.get("candidates", [])]))
r = call("act", {"window": main, "target": {"role": "ListItem", "name": "9999", "within": {"aid": "1000", "role": "List"}}, "action": "select", "timeout_ms": 2500})
check("within: missing row -> not_found with scope and current selection",
      r.get("code") == "not_found" and (r.get("within") or {}).get("aid") == "1000" and (r.get("list") or {}).get("selected") == ["2003"],
      short(r, "code", "error", "within", "list"))
r = call("act", {"window": main, "target": {"role": "ListItem", "name": "2003", "within": {"aid": "4711"}}, "action": "select", "timeout_ms": 2500})
check("within: missing scope -> not_found missing=within", r.get("code") == "not_found" and r.get("missing") == "within", short(r, "code", "error", "missing"))

# ---- combo (finding: set_value on a Win32 selection list, program noticed nothing)
r = call("act", {"window": main, "target": {"aid": "1007"}, "action": "set_value", "text": "11 XBC_Test"})
info = call("find", {"window": main, "target": {"aid": "1180"}})["matches"][0]["name"]
check("combo: set_value chooses and notifies", r.get("effect") == "changed" and r.get("reacted") is True and info == "Group '11 XBC_Test' contains:",
      short(r, "effect", "reacted", "method") + " info=" + repr(info))
r = call("act", {"window": main, "target": {"aid": "1007"}, "action": "set_value", "text": "11 XBC_Test"})
check("combo: same entry again -> already, reacted false", r.get("effect") == "already" and r.get("reacted") is False, short(r, "effect", "reacted"))
r = call("act", {"window": main, "target": {"aid": "1007"}, "action": "set_value", "text": "1"})
check("combo: no prefix match ('1') -> not_found with entries", r.get("code") == "not_found" and "1 All" in r.get("available", []), short(r, "code", "available"))
r = call("act", {"window": main, "target": {"aid": "1007"}, "action": "set_value", "text": "10 testint"})
check("combo: back to 10 testint", r.get("effect") == "changed" and r.get("reacted") is True, short(r, "effect", "reacted"))

# ---- combo list window (0.6.1): select on an entry in the open drop-down list (separate ComboLBox window)
call("act", {"window": main, "target": {"aid": "1007"}, "action": "expand"})
lb = [w for w in call("windows", {"process": "powershell.exe"})["windows"] if w["class"] == "ComboLBox"]
if lb:
    r = call("act", {"window": lb[0]["hwnd"], "target": {"role": "ListItem", "name": "1 All"}, "action": "select"})
    info = call("find", {"window": main, "target": {"aid": "1180"}})["matches"][0]["name"]
    still = [w for w in call("windows", {"process": "powershell.exe"})["windows"] if w["class"] == "ComboLBox"]
    check("combo list: select in ComboLBox chooses, notifies and closes the list",
          (r.get("method") or "").startswith("CB_SETCURSEL") and info == "Group '1 All' contains:" and not still,
          short(r, "effect", "method", "reacted") + " info=" + repr(info) + " list_open=" + str(bool(still)))
else:
    check("combo list: ComboLBox window after expand", False, "no ComboLBox window")
call("act", {"window": main, "target": {"aid": "1007"}, "action": "set_value", "text": "10 testint"})

# ---- label (finding: field carries the name of a foreign caption)
r = call("find", {"window": main, "target": {"aid": "1152"}, "rects": True})
m = (r.get("matches") or [{}])[0]
check("label: caption left of the field", m.get("label") == "Suffix for name" and m.get("rect") is not None,
      json.dumps({k: m.get(k) for k in ("name", "label", "rect")}, ensure_ascii=False))

# ---- menu
r = call("menu", {"window": main, "path": ["Actions"]})
names = [i.get("name") for i in r.get("items", [])]
check("menu: one path element lists the entries", r.get("effect") == "menu_opened" and "Trigger..." in names and r.get("menu_open") is False,
      short(r, "effect", "menu_open") + " items=" + json.dumps(r.get("items"), ensure_ascii=False))
r = call("menu", {"window": main, "path": ["Actions", "Configure..."]})
opened = [o.get("title") for o in r.get("opened", [])]
check("menu: command starts a child process -> window_opened, no menu left", r.get("effect") == "window_opened" and "Test configurator" in opened and r.get("menu_open") is False,
      short(r, "effect", "menu_open", "steps") + " opened=" + str(opened))
for w in call("windows", {"process": "powershell.exe"})["windows"]:
    if w["title"] == "Test configurator":
        call("close", {"window": w["hwnd"]})
r = call("menu", {"window": main, "path": ["Help", "Info"]})
check("menu: Info opens the modal box", r.get("effect") == "window_opened", short(r, "effect", "opened"))
r = call("menu", {"window": main, "path": ["Actions", "Trigger..."]})
bw = [b.get("title") for b in r.get("blocking_windows") or []]
check("menu: modal box open -> blocked with blocking_windows", r.get("code") == "blocked" and "Information" in bw, short(r, "code", "error") + " blocking=" + str(bw))
box = next(b["hwnd"] for b in r.get("blocking_windows") or [{"hwnd": 0}])
call("act", {"window": box, "target": {"role": "Button", "name_contains": "OK"}, "action": "invoke"})
time.sleep(1)   # like a user: the next menu call right after a modal box closed failed once (26.11.2026)
r = call("menu", {"window": main, "path": ["Actions", "Trigger..."]})
q = next((o for o in r.get("opened", []) if o.get("title") == "Question"), None)
check("menu: Trigger opens the question box", r.get("effect") == "window_opened" and q is not None, short(r, "effect", "opened"))
if q:
    c = call("close", {"window": q["hwnd"]})
    check("close: Yes/No box -> close_refused with its buttons, box stays", c.get("code") == "close_refused" and "No" in (c.get("buttons") or []),
          short(c, "code", "error", "buttons"))
    t = call("find", {"window": q["hwnd"], "target": {"role": "Text"}})
    text = [x.get("name") for x in t.get("matches", [])]
    no = call("act", {"window": q["hwnd"], "target": {"role": "Button", "name": "Nein"}, "action": "invoke"})
    if no.get("_isError"):
        no = call("act", {"window": q["hwnd"], "target": {"role": "Button", "name": "No"}, "action": "invoke"})
    info = call("find", {"window": main, "target": {"aid": "1180"}})["matches"][0]["name"]
    check("menu: question names the selected row 2003, answered No", any("2003" in (x or "") for x in text) and info == "not triggered (2003)",
          "question=" + str(text) + " info=" + repr(info))

print("RESULT", "OK" if fails == 0 else str(fails) + " failed")
sys.exit(1 if fails else 0)
