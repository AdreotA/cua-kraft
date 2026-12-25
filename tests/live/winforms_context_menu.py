#!/usr/bin/env python3
"""Live test against tests/live/winforms_testwindow.ps1: context menu of a WinForms list (ContextMenuStrip, no #32768 window).

Usage: winforms_context_menu.py <kraft-host> [--kraft path/to/kraft-call.py]
Prerequisite: the test window is open in the user's session and powershell.exe is allowed in the instance.
Exit code = number of failed checks. Nothing is written to disk.
"""
import argparse, json, subprocess, sys

ap = argparse.ArgumentParser()
ap.add_argument("host")
ap.add_argument("--kraft", default=__file__.rsplit("/tests/", 1)[0] + "/vps/kraft-call.py")
args = ap.parse_args()
fails = 0


def call(tool, a):
    p = subprocess.run([sys.executable, args.kraft, args.host, tool, json.dumps(a)], capture_output=True, text=True, timeout=180)
    try:
        d = json.loads(p.stdout)
    except ValueError:
        return {"error": "no JSON: " + p.stdout[:200] + p.stderr[:200], "_isError": True}
    r = d.get("result") if isinstance(d.get("result"), dict) else {"value": d.get("result")}
    r["_isError"] = d.get("isError")
    return r


def check(name, ok, r):
    global fails
    fails += 0 if ok else 1
    print(("PASS " if ok else "FAIL ") + name + ("" if ok else " | " + json.dumps(r, ensure_ascii=False)[:900]))


def forms():
    return [w for w in call("windows", {"process": "powershell.exe"}).get("windows", []) if w["class"].startswith("WindowsForms10.")]


def react():
    return (call("find", {"window": H, "target": {"aid": "react"}}).get("matches") or [{}])[0].get("name")


H = next(w["hwnd"] for w in forms() if w["title"] == "kraft WinForms test")
for title, context, path, want in (
        ("entry on a text cell", {"role": "Text", "name": "two.wav"}, ["Delete file"], "ctx Delete file two.wav"),
        ("entry on a row wider than the window", {"role": "ListItem", "name": "three.wav"}, ["Rename"], "ctx Rename three.wav"),
        ("entry in a submenu", {"role": "ListItem", "name": "one.wav"}, ["More", "Info"], "ctx Info one.wav")):
    r = call("menu", {"window": H, "context": context, "path": path})
    got = react()
    check(title, not r["_isError"] and got == want, {"react": got, **r})
r = call("act", {"window": H, "target": {"aid": "two"}, "action": "invoke"})
r = call("menu", {"window": H, "context": {"role": "ListItem", "name": "two.wav"}, "path": ["Delete file"]})
check("only the named row, although two were selected", not r["_isError"] and react() == "ctx Delete file two.wav", {"react": react(), **r})
r = call("menu", {"window": H, "context": {"role": "ListItem", "name": "one.wav"}, "path": ["More"]})
check("path ending at a submenu lists its entries", r.get("effect") == "menu_opened" and [i["name"] for i in r.get("items", [])] == ["Info"], r)
old = react()
r = call("menu", {"window": H, "context": {"name": "Name Row 1"}, "path": ["Drop row"]})
got = react()
check("table: the named row or nothing", got == "grid r2" or (r["_isError"] and got == old), {"react": got, **r})
print("INFO table | " + json.dumps({"react": got, "code": r.get("code"), "error": r.get("error"), "steps": r.get("steps")}))
r = call("menu", {"window": H, "path": ["File"]})
print("INFO menu bar: path [File] (known limit: opens the menu, lists no entries) | " + json.dumps({"effect": r.get("effect"), "items": r.get("items")}))
for path, want in ((["File", "Open"], "ctx Open"), (["File", "Recent", "Report"], "ctx Report")):
    r = call("menu", {"window": H, "path": path})
    got = react()
    # These commands only update the label. An open drop-down is not a new dialog.
    check("menu bar: " + " > ".join(path), not r["_isError"] and r.get("effect") != "window_opened"
          and (got or "").startswith(want), {"react": got, **r})
r = call("menu", {"window": H, "context": {"role": "ListItem", "name": "one.wav"}, "path": ["No such entry"]})
check("missing entry names the available ones", r.get("code") == "not_found" and "Delete file" in (r.get("available") or []), r)
check("no menu left open", len(forms()) == 1, forms())
r = call("menu", {"window": H, "context": {"role": "ListItem", "name": "one.wav"}, "path": ["Properties..."]})
check("a dialog one second after the command", r.get("effect") == "window_opened" and r["opened"][0]["title"] == "kraft late dialog", r)
if r.get("opened"):
    call("close", {"window": r["opened"][0]["hwnd"]})
sys.exit(fails)
