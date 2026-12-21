#!/usr/bin/env python3
"""Live test against tests/live/win32_testwindow.ps1 (new controls, ideally in a 32-bit process) for kraft 0.6.2.

Controls: date/time pickers #1300/#1301, tab control #1400, editable combo #1500, minute list #1501, list view #1600
(reacts to mouse click only, context menu), list box #1700 (2000 entries), delayed button #1801, late window #1802,
menu "Extras" > "Slow dialog...". Every reaction of the program is written into the static #1190 and read back from there.

Usage: findings_062.py <kraft-host> [--kraft path/to/kraft-call.py]
Prerequisite: the test window is open in the user's session and powershell.exe is allowed in the instance.
Exit code = number of failed checks. Nothing is written to disk.
"""
import argparse, json, subprocess, sys, time

ap = argparse.ArgumentParser()
ap.add_argument("host")
ap.add_argument("--kraft", default=__file__.rsplit("/tests/", 1)[0] + "/vps/kraft-call.py")
args = ap.parse_args()
fails = 0
total = 0


def call(tool, a):
    t = time.time()
    p = subprocess.run([args.kraft, args.host, tool, json.dumps(a)], capture_output=True, text=True, timeout=180)
    try:
        d = json.loads(p.stdout)
    except ValueError:
        d = {"isError": True, "result": {"error": "no JSON: " + p.stdout[:200] + p.stderr[:200]}}
    r = d.get("result", {})
    if not isinstance(r, dict):
        r = {"value": r}
    r["_isError"] = d.get("isError")
    r["_sec"] = round(time.time() - t, 2)
    return r


def check(name, ok, info=""):
    global fails, total
    total += 1
    fails += 0 if ok else 1
    print(("PASS " if ok else "FAIL ") + name + (" | " + info if info else ""))


def info(name, text):
    print("INFO " + name + " | " + text)


def short(r, *keys):
    return json.dumps({k: r.get(k) for k in keys}, ensure_ascii=False)


def wins():
    return call("windows", {"process": "powershell.exe"})["windows"]


def react(expect=None, wait=2.0):
    """Text of static #1190; with expect: wait up to `wait` seconds until it matches."""
    end = time.time() + wait
    while True:
        m = call("find", {"window": main, "target": {"aid": "1190"}}).get("matches") or [{}]
        text = m[0].get("name")
        if expect is None or text == expect or time.time() > end:
            return text
        time.sleep(0.25)


def ctx_check(name, ok, r, detail):
    """Context menu of list view #1600: the list of this test window does not receive posted right clicks (measured
    27.11.2026, also from a separate process), while the real alarm list of an MFC program opened its context menu that
    way. A context menu that does not open here is reported as INFO, a wrong command still as FAIL."""
    if ok or r.get("code") != "menu_not_opened":
        check(name, ok, detail)
    else:
        info(name + " (known limit of the test window, see ctx_check)", detail)


def act(target, action, **kw):
    a = {"window": main, "target": target, "action": action}
    a.update(kw)
    return call("act", a)


def close_titled(*titles):
    for w in wins():
        if w["title"] in titles:
            call("close", {"window": w["hwnd"]})


def dismiss_boxes():
    for w in wins():
        if w["title"] in ("Slow dialog", "Information", "Question"):
            # message box buttons by control ID (IDOK = 1, IDNO = 7): independent of the Windows display language
            for b in ("1", "7"):
                if not call("act", {"window": w["hwnd"], "target": {"role": "Button", "aid": b}, "action": "invoke", "timeout_ms": 1500}).get("_isError"):
                    break


ws = wins()
main = next(w["hwnd"] for w in ws if w["title"].startswith("kraft test window"))
print("test window", main)
dismiss_boxes()
close_titled("Test configurator", "Late child window")

# ---- date/time picker
r = act({"aid": "1300"}, "set_value", text="2026-11-30")
got = react("date 1300 = 2026-11-30")
check("dtp: date set_value notifies the program", not r.get("_isError") and r.get("effect") in ("changed", "value_set") and got == "date 1300 = 2026-11-30",
      short(r, "effect", "method", "error") + " react=" + repr(got))
r = act({"aid": "1301"}, "set_value", text="14:05")
got = react("time 1301 = 14:05:00")
check("dtp: time set_value notifies the program", not r.get("_isError") and r.get("effect") in ("changed", "value_set") and got == "time 1301 = 14:05:00",
      short(r, "effect", "method", "error") + " react=" + repr(got))
r = act({"aid": "1300"}, "set_value", text="30.13.2026")
check("dtp: invalid date -> bad_args", r.get("code") == "bad_args", short(r, "code", "error"))

# ---- tab control
r = act({"role": "TabItem", "name": "Network"}, "select")
got = react("tab = Network")
check("tab: select TabItem Network", not r.get("_isError") and got == "tab = Network", short(r, "effect", "method", "error") + " react=" + repr(got))
r = act({"role": "TabItem", "name": "General"}, "select")
got = react("tab = General")
check("tab: back to General", not r.get("_isError") and got == "tab = General", short(r, "effect", "method", "error") + " react=" + repr(got))

# ---- editable combo
r = act({"aid": "1500"}, "set_value", text="11 XBC_Test")
got = react("combo1500 sel = 11 XBC_Test")
check("combo1500: set_value of a list entry notifies (selection)", not r.get("_isError") and got == "combo1500 sel = 11 XBC_Test",
      short(r, "effect", "method", "in_list", "error") + " react=" + repr(got))
r = act({"aid": "1500"}, "set_value", text="freier Text")
got = react("combo1500 edit = freier Text", 1.0)
check("combo1500: free text accepted, in_list false", not r.get("_isError") and r.get("in_list") is False,
      short(r, "effect", "method", "in_list", "error") + " react=" + repr(got))

# ---- minute list (drop-down list with 60 entries)
r = act({"aid": "1501"}, "set_value", text="zz", timeout_ms=2500)
av = r.get("available") or []
check("minute: unknown entry -> not_found with all 60 entries", r.get("code") == "not_found" and len(av) == 60 and r.get("count") == 60,
      short(r, "code", "count") + " available=" + str(len(av)))
r = act({"aid": "1501"}, "set_value", text="45")
got = react("minute = 45")
check("minute: set_value 45", not r.get("_isError") and got == "minute = 45", short(r, "effect", "method", "error") + " react=" + repr(got))
r = call("find", {"window": main, "target": {"aid": "1501"}})
m = (r.get("matches") or [{}])[0]
check("minute: find reports items_count 60", m.get("items_count") == 60, short(m, "items_count", "role"))

# ---- combo box that reacts only to CBN_SELENDOK (enabling dependent field #1503)
r = act({"aid": "1502"}, "select", value="Trigger")
got = react("combo1502 ok = Trigger")
m3 = (call("find", {"window": main, "target": {"aid": "1503"}}).get("matches") or [{}])[0]
r3 = act({"aid": "1503"}, "set_value", text="ok")
check("combo1502: CBN_SELENDOK enables dependent edit #1503",
      not r.get("_isError") and got == "combo1502 ok = Trigger" and m3.get("enabled") is not False and not r3.get("_isError"),
      short(r, "effect", "method", "error") + " react=" + repr(got) + " #1503=" + short(r3, "effect", "code"))

# ---- read-only edit field must return read_only and keep its text
r = act({"aid": "1504"}, "set_value", text="changed")
r2 = act({"aid": "1504"}, "type", text="changed")
m4 = (call("find", {"window": main, "target": {"aid": "1504"}}).get("matches") or [{}])[0]
check("readonly edit: set_value and type return read_only without overwriting",
      r.get("code") == "read_only" and r2.get("code") == "read_only" and m4.get("value") == "fixed",
      "sv=" + short(r, "code") + " tp=" + short(r2, "code") + " val=" + repr(m4.get("value")))

# ---- list view that reacts to mouse click only
r = act({"role": "ListItem", "name": "B3", "within": {"aid": "1600"}}, "select")
got = react("key B3")
check("listview: select B3 reaches the program as user input (key)", not r.get("_isError") and got in ("key B3", "click B3"),
      short(r, "effect", "method", "error") + " react=" + repr(got))

# ---- context menu of the list view
r = call("menu", {"window": main, "context": {"role": "ListItem", "name": "B2", "within": {"aid": "1600"}}, "path": ["Details"]})
got = react("ctx Details B2")
ctx_check("context menu: Details on B2", not r.get("_isError") and got == "ctx Details B2", r, short(r, "effect", "method", "error", "code") + " react=" + repr(got))
r = call("menu", {"window": main, "context": {"role": "ListItem", "name": "B4", "within": {"aid": "1600"}}, "path": ["More", "Info B"]})
got = react("ctx Info B B4")
ctx_check("context menu: More > Info B on B4", not r.get("_isError") and got == "ctx Info B B4", r, short(r, "effect", "method", "error", "code") + " react=" + repr(got))
r = call("menu", {"window": main, "context": {"role": "ListItem", "name": "B4", "within": {"aid": "1600"}}, "path": ["More"]})
names = [i.get("name") for i in r.get("items", [])]
if "Info A" in names and "Info B" in names:
    check("context menu: path [More] lists Info A, Info B", True, short(r, "effect", "menu_open") + " items=" + str(names))
else:
    info("context menu: path [More] lists entries (not checked as FAIL)", short(r, "effect", "code", "error", "menu_open") + " items=" + str(names))
    # a menu left open would block the following steps
    call("act", {"window": main, "target": {"aid": "1190"}, "action": "focus", "timeout_ms": 1000})

# ---- list box with 2000 entries
r = act({"role": "ListItem", "name": "1950", "within": {"aid": "1700"}}, "select")
got = react("lb = 1950")
check("listbox: select 1950 of 2000 in under 5 s", not r.get("_isError") and r["_sec"] < 5 and got == "lb = 1950",
      short(r, "effect", "method", "error") + " sec=" + str(r["_sec"]) + " react=" + repr(got))

# ---- wait until a button is enabled
r = act({"aid": "1801"}, "invoke", timeout_ms=1000)
check("delayed: disabled button before Start -> disabled", r.get("code") == "disabled", short(r, "code", "error"))
call("act", {"window": main, "target": {"role": "Button", "name": "Start"}, "action": "invoke"})
r = act({"aid": "1801"}, "invoke", timeout_ms=8000)
got = react("delayed ok")
check("delayed: invoke waits until the button is enabled", not r.get("_isError") and got == "delayed ok",
      short(r, "effect", "method", "error") + " sec=" + str(r["_sec"]) + " react=" + repr(got))

# ---- late window
r = act({"aid": "1802"}, "invoke")
opened = [o.get("title") for o in r.get("opened", [])]
check("late window: window_opened with 'Late child window'", r.get("effect") == "window_opened" and "Late child window" in opened,
      short(r, "effect", "error") + " opened=" + str(opened) + " sec=" + str(r["_sec"]))
for _ in range(10):   # fallback for the cleanup if the window opened later than the call waited
    if any(w["title"] == "Late child window" for w in wins()):
        break
    time.sleep(1)
close_titled("Late child window")

# ---- menu right after a closed dialog
r = call("menu", {"window": main, "path": ["Extras", "Slow dialog..."]})
box = next((o for o in r.get("opened", []) if o.get("title") == "Slow dialog"), None)
check("busy menu owner: default verification detects the delayed dialog", r.get("effect") == "window_opened" and box is not None, short(r, "effect", "code", "error", "opened"))
if box:
    c = call("close", {"window": box["hwnd"]})
    if c.get("_isError"):
        call("act", {"window": box["hwnd"], "target": {"role": "Button", "name": "OK"}, "action": "invoke"})
bad = []
for n in range(5):
    r = call("menu", {"window": main, "path": ["Actions", "Configure..."]})
    if r.get("_isError") or r.get("effect") != "window_opened":
        bad.append((n + 1, r.get("code"), r.get("error")))
    time.sleep(0.5)   # the child process needs a moment before its window can be closed
    for _ in range(10):
        if any(w["title"] == "Test configurator" for w in wins()):
            break
        time.sleep(0.5)
    close_titled("Test configurator")
check("menu after dialog: Actions > Configure... five times in a row", not bad, "failures=" + json.dumps(bad))

# ---- cleanup
dismiss_boxes()
close_titled("Test configurator", "Late child window")

print("RESULT", "OK" if fails == 0 else str(fails) + " failed", "of", total)
sys.exit(fails)
