#!/usr/bin/env python3
"""Live test for dialogs inside web content (kraft 0.7.0): tests/live/web_dialog.html open in Edge or another Chromium
browser. The switch "Local environment" and the button "Delete item" ask first (role alertdialog/dialog); act must answer
dialog_opened with the dialog's buttons instead of unchanged. Every dialog is cancelled, nothing changes.

Usage: web_dialog.py <kraft-host> [--kraft path/to/kraft-call.py]
Start the browser so that it renders while in the background, e.g.
  msedge --user-data-dir=<throw-away> --disable-features=CalculateNativeWinOcclusion file:///<path>/web_dialog.html
"""
import argparse, json, subprocess, sys

ap = argparse.ArgumentParser()
ap.add_argument("host")
ap.add_argument("--kraft", default=__file__.rsplit("/tests/", 1)[0] + "/vps/kraft-call.py")
args = ap.parse_args()
fails = total = 0


def call(tool, a):
    p = subprocess.run([args.kraft, args.host, tool, json.dumps(a)], capture_output=True, text=True, timeout=120)
    d = json.loads(p.stdout)
    r = d.get("result", {})
    r["_isError"] = d.get("isError")
    return r


def check(name, ok, info=""):
    global fails, total
    total += 1
    fails += 0 if ok else 1
    print(("PASS " if ok else "FAIL ") + name + (" | " + info if info else ""))


ws = [w for w in call("windows", {})["windows"] if w["title"].startswith("kraft web dialog test")]
if not ws:
    sys.exit("test page not open")
win = ws[0]["hwnd"]
for target, action, title in (({"aid": "sw"}, "toggle", "Turn on local environment?"), ({"name": "Delete item"}, "invoke", "Delete this item?")):
    r = call("act", {"window": win, "target": target, "action": action})
    d = r.get("dialog") or {}
    names = [b.get("name") for b in d.get("buttons", [])]
    check(action + ": dialog_opened", r.get("effect") == "dialog_opened" and d.get("name") == title and "Cancel" in names,
          json.dumps({k: r.get(k) for k in ("effect", "verified", "dialog")}, ensure_ascii=False))
    cancel = next((b["id"] for b in d.get("buttons", []) if b.get("name") == "Cancel"), None)
    if cancel:
        c = call("act", {"window": win, "target": cancel, "action": "invoke"})
        check(action + ": dialog cancelled by its button id", not c.get("_isError") and c.get("effect") != "unchanged", c.get("effect") or c.get("code"))
print("%d of %d checks failed" % (fails, total))
sys.exit(fails)
