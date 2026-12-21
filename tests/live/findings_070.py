#!/usr/bin/env python3
"""Live test against tests/live/win32_testwindow.ps1 for the findings fixed in kraft 0.7.0.

list view #1000 (120 rows): read reports all rows and rows_total although UIA shows only max_children of them; find of a
row by name without within is answered natively. Button "Copy" #1803: clipboard_changed. Button "Busy" #1804 (window hangs 3 to 9 s after
the click): the next act waits instead of app_hung. Rich edit #1805: set_value reads the text back (multi-line) without foreground change.
Menu "Help" > "Info": act on the main window answers blocked with blocking_windows. not_found names the active tab.

Usage: findings_070.py <kraft-host> [--kraft path/to/kraft-call.py]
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

# 1. list view rows beyond max_children
r = call("read", {"window": main, "max_children": 40, "max_elements": 2000})
tree = r.get("tree", "")
check("read: rows_total 120 with max_children 40", r.get("rows_total") == 120 and "of 120 rows; all rows read natively" in tree and "Row 119:" in tree,
      short(r, "rows_total", "native_rows", "_isError"))

# 2. find a row by name without within (natively, fast)
r = call("find", {"window": main, "target": {"role": "ListItem", "name": "7105"}})
check("find ListItem 7105 (row 110, beyond the UIA rows) without within", r.get("count") == 1 and not r.get("truncated") and r.get("ms", 9999) < 3000, short(r, "count", "truncated", "ms"))
r = call("find", {"window": main, "query": {"aid": "1190"}})
check("find with query as alias of target", r.get("count") == 1, short(r, "count", "_isError", "error"))

# 3. clipboard button
r = act({"role": "Button", "name": "Copy"}, "invoke")
check("Copy: clipboard_changed", r.get("effect") == "clipboard_changed" and r.get("verified") is True, short(r, "effect", "verified", "method"))

# 4. busy program: the next act waits within timeout_ms instead of app_hung
r = call("act", {"window": main, "target": {"role": "Button", "name": "Busy"}, "action": "invoke"})
time.sleep(1.0)   # the window hangs from 3 s to 9 s after the click; the click itself returns after about 5 s
r = act({"role": "Button", "name": "Start"}, "invoke", timeout_ms=15000)
check("busy: act invoke waits instead of app_hung", not r.get("_isError") and r.get("waited_hung_ms", 0) > 0, short(r, "effect", "waited_hung_ms", "code", "_sec"))
check("busy: program finished", react("busy done", 6) == "busy done")

# 5. rich edit: set_value multi-line, read back with WM_GETTEXT, no foreground change
text = "Alarm: <KEY>\nconfirmed by: <NAME>"
r = act({"aid": "1805"}, "set_value", text=text)
check("rich edit set_value verified", r.get("verified") is True and r.get("effect") in ("changed", "value_set") and "foreground_changed" not in r,
      short(r, "effect", "verified", "method", "foreground_changed", "reacted"))
check("rich edit: program got EN_CHANGE", react("rich changed") == "rich changed")

# 6. modal box open: act on the main window answers blocked
m = call("menu", {"window": main, "path": ["Help", "Info"]})
box = next((o for o in m.get("opened", []) if o.get("title") == "Information"), None)
r = act({"role": "Button", "name": "Start"}, "invoke", timeout_ms=1500)
check("modal box: act answers blocked", r.get("code") == "blocked" and any(b.get("title") == "Information" for b in (r.get("blocking_windows") or [])),
      short(r, "code", "blocking_windows"))
dismiss_boxes()

# 7. not_found names the active tab
r = act({"name": "Field on another tab"}, "focus", timeout_ms=600)
check("not_found: active_tab", r.get("code") == "not_found" and r.get("active_tab") == ["General"], short(r, "code", "active_tab"))

print("%d of %d checks failed" % (fails, total))
sys.exit(fails)
