#!/usr/bin/env python3
"""Live test for web content in Edge, elevated installer wizards and Win32 dialog input against a Windows machine with kraft.

  tests/live/web_installer_dialog.py <kraft-host> --ssh user@address [--key ~/.ssh/key] [--only edge,msi,netdrive]

1. edge      Edge certificate warning page (self-signed.badssl.com): web content is found on the FIRST access,
             "Erweitert"/"Advanced" (aid details-button) can be invoked, set_value into a web field stays in the background.
2. msi       Elevated MSI wizard (tests/live/msi, built once on the target with build-msi.ps1): without the installer
             profile kraft names the missing process (hidden_matches); with it the wizard is operated to the end and
             the product is uninstalled again.
3. netdrive  "Map Network Drive": set_value enables "Finish" (reacted), notify:false is the negative control,
             type enables it as well, set_value "" disables it again. Nothing is ever mapped (always Cancel).

Prerequisites on the target (config.json/config.d of the kraft instance): allow msedge.exe and rundll32.exe,
launch "netdrive": ["C:\\Windows\\System32\\rundll32.exe", "shell32.dll,SHHelpShortcuts_RunDLL", "Connect"].
All input goes through kraft in the background; programs are opened via a scheduled task in the user's session.
Exit code 0 when every check passed.
"""
import argparse, json, os, subprocess, sys, time
from pathlib import Path

HERE = Path(__file__).resolve().parent
CALL = HERE.parent.parent / "vps" / "kraft-call.py"
REMOTE_DIR = None   # %LOCALAPPDATA%\Temp\kraft-live-test of the SSH user (not Public: the helpers run elevated)
results = []


def check(name, ok, detail=""):
    results.append(ok)
    print(("PASS " if ok else "FAIL ") + name + (f"  [{detail}]" if detail else ""), flush=True)
    return ok


class Target:
    def __init__(self, host, ssh, key):
        self.host, self.ssh = host, ssh
        self.sshopt = ["-o", "BatchMode=yes", "-o", "ConnectTimeout=20", "-o", "LogLevel=ERROR"]
        if key:
            self.sshopt = ["-i", os.path.expanduser(key), "-o", "IdentitiesOnly=yes"] + self.sshopt

    def k(self, tool, args):
        p = subprocess.run([sys.executable, str(CALL), self.host, tool, json.dumps(args)], capture_output=True, text=True, timeout=180)
        try:
            d = json.loads(p.stdout)
        except ValueError:
            return {"code": "call_failed", "error": (p.stdout + p.stderr).strip()[:300]}
        return d.get("result") or {}

    def ps(self, command):
        p = subprocess.run(["ssh", *self.sshopt, self.ssh, "powershell -NoProfile -ExecutionPolicy Bypass -Command -"],
                           input=command, capture_output=True, text=True, timeout=300)
        return p.stdout.strip()

    def put(self, local, remote_name):
        subprocess.run(["scp", "-q", *self.sshopt, str(local), f"{self.ssh}:{(REMOTE_DIR + '/' + remote_name).replace(chr(92), '/')}"], check=True)

    def open_user(self, exe, arguments, elevated=False):
        args = f"-Exe '{exe}' -Arguments '{arguments}'" + (" -Elevated" if elevated else "")
        return self.ps(f"& '{REMOTE_DIR}\\open-user.ps1' {args}")

    def hwnds(self, proc):
        return {w["hwnd"]: w for w in self.k("windows", {"process": proc}).get("windows", [])}


def finish_enabled(t, win):
    m = t.k("find", {"window": win, "target": {"aid": "finishbutton"}}).get("matches", [])
    return bool(m) and m[0].get("enabled", True)


def test_edge(t):
    prof = REMOTE_DIR + r"\edge-profile"
    t.ps(f"Get-CimInstance Win32_Process -Filter \"Name='msedge.exe'\" | ? CommandLine -like '*kraft-live-test*' | "
         "% { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }")
    time.sleep(2)
    before = t.hwnds("msedge.exe")
    edge_args = f'--user-data-dir="{prof}" --no-first-run --no-default-browser-check'
    t.open_user("msedge", f"{edge_args} https://self-signed.badssl.com/")
    win = None
    for _ in range(30):
        time.sleep(1)
        new = [h for h in t.hwnds("msedge.exe") if h not in before]
        if new:
            win = new[0]
            break
    if not check("edge: new browser window with the warning page", win is not None):
        return
    time.sleep(3)
    r = t.k("find", {"window": win, "target": {"aid": "details-button"}})
    check("edge: first find already sees the web content (details-button)", r.get("count") == 1, f"ms={r.get('ms')}")
    r = t.k("act", {"window": win, "target": {"aid": "details-button"}, "action": "invoke"})
    check("edge: invoke details-button", r.get("effect") in ("changed", "window_opened"), f"{r.get('method')} {r.get('effect') or r.get('error')}")
    r = t.k("find", {"window": win, "target": {"aid": "proceed-link"}})
    check("edge: proceed link appeared", r.get("count") == 1)
    page = "data:text/html,<title>kraftform</title><input%20aria-label=Testfeld>"
    t.open_user("msedge", f"{edge_args} {page}")
    time.sleep(4)
    w2 = {"process": "msedge.exe", "title_contains": "kraftform"}
    r = t.k("act", {"window": w2, "target": {"role": "Edit", "name": "Testfeld"}, "action": "set_value", "text": "kraft live"})
    check("edge: set_value into a web field", r.get("effect") == "changed" and r.get("target", {}).get("value") == "kraft live",
          f"{r.get('method')} {r.get('effect') or r.get('error')}")
    check("edge: set_value did not change the foreground", "foreground_changed" not in r)
    r = t.k("act", {"window": w2, "target": {"role": "Edit", "name": "Testfeld"}, "action": "type", "text": "x"})
    check("edge: type refuses web content (would need the foreground)", r.get("code") == "no_pattern")
    for h in t.hwnds("msedge.exe"):
        if h not in before:
            t.k("close", {"window": h})
    time.sleep(3)
    t.ps(f"Remove-Item -Recurse -Force '{prof}' -ErrorAction SilentlyContinue")


def test_msi(t):
    msi = REMOTE_DIR + r"\msi\KraftTest.msi"
    if t.ps(f"Test-Path '{msi}'") != "True":
        for f in ("KraftTest.wxs", "readme.txt", "license.rtf", "build-msi.ps1"):
            t.ps(f"New-Item -ItemType Directory -Force '{REMOTE_DIR}\\msi' | Out-Null")
            t.put(HERE / "msi" / f, "msi/" + f)
        print("     building the test MSI on the target (WiX 5 as local dotnet tool) ...", flush=True)
        t.ps(f"& '{REMOTE_DIR}\\msi\\build-msi.ps1'")
    if not check("msi: test MSI present", t.ps(f"Test-Path '{msi}'") == "True"):
        return
    t.ps("Get-CimInstance Win32_Process -Filter \"Name='msiexec.exe'\" | ? CommandLine -like '*KraftTest.msi*' | "
         "% { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }")
    time.sleep(1)
    before = t.hwnds("msiexec.exe")
    t.open_user("msiexec.exe", f'/i "{msi}"', elevated=True)
    time.sleep(6)
    r = t.k("windows", {"process": "msiexec.exe"})
    new = [x["hwnd"] for x in r.get("windows", []) if x["hwnd"] not in before]
    if not r.get("windows"):
        hm = r.get("hidden_matches") or []
        check("msi: without installer profile kraft names msiexec.exe", any(x.get("process") == "msiexec.exe" for x in hm), r.get("hint", ""))
        f = t.k("find", {"window": {"process": "msiexec.exe"}, "target": {"role": "Button"}})
        check("msi: find reports not_allowed (not window_not_found)", f.get("code") == "not_allowed")
        t.ps("Get-CimInstance Win32_Process -Filter \"Name='msiexec.exe'\" | ? CommandLine -like '*KraftTest.msi*' | "
             "% { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }")
        print("     (allow msiexec.exe, e.g. examples/config.d/60-installer.json, restart the agent and run again for the wizard part)")
        return
    if not check("msi: wizard window visible to kraft", len(new) == 1, str(new)):
        return
    w = {"process": "msiexec.exe", "pid": r["windows"][[x["hwnd"] for x in r["windows"]].index(new[0])]["pid"]}
    r = t.k("act", {"window": w, "target": {"role": "CheckBox"}, "action": "set_toggle", "state": True})
    check("msi: accept license (set_toggle with boolean)", r.get("effect") == "changed", r.get("method") or r.get("error"))
    r = t.k("act", {"window": w, "target": {"aid": "84"}, "action": "invoke"})   # Install
    check("msi: Install", r.get("effect") in ("changed", "window_opened", "window_closed"), r.get("effect") or r.get("error"))
    r = t.k("wait", {"window": w, "element": {"role": "Button", "name": "Finish"}, "timeout_ms": 60000})
    check("msi: finish page", bool(r.get("met")))
    r = t.k("act", {"window": w, "target": {"role": "Button", "name": "Finish"}, "action": "invoke"})
    check("msi: Finish closes the wizard", r.get("effect") == "window_closed", r.get("effect") or r.get("error"))
    reg = "Get-ItemProperty HKLM:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\* | ? DisplayName -eq 'Kraft Test-MSI' | % DisplayVersion"
    check("msi: product installed", t.ps(reg) == "1.0.0")
    t.ps(f"Start-Process msiexec.exe -ArgumentList '/x \"{msi}\" /qn' -Wait")
    check("msi: product uninstalled again", t.ps(reg) == "")


def test_netdrive(t):
    title = {"title": "Netzlaufwerk verbinden"}

    def fresh():
        for h, wi in t.hwnds("rundll32.exe").items():
            if wi.get("class") == "NativeHWNDHost":
                t.k("act", {"window": h, "target": {"aid": "cancelbutton"}, "action": "invoke"})
        r = t.k("launch", {"name": "netdrive"})
        return (r.get("window") or {}).get("hwnd")

    edit = {"role": "Edit", "aid": "1001"}
    unc = r"\\127.0.0.1\kraft-test"
    win = fresh()
    if not check("netdrive: dialog opened via launch", win is not None):
        return
    title = win
    check("netdrive: Finish disabled at start", finish_enabled(t, title) is False)
    r = t.k("act", {"window": title, "target": edit, "action": "set_value", "text": unc})
    check("netdrive: set_value reports reacted", r.get("effect") == "changed" and r.get("reacted") is True, f"{r.get('method')} {r.get('effect')}")
    check("netdrive: Finish enabled after set_value", finish_enabled(t, title) is True)
    r = t.k("act", {"window": title, "target": edit, "action": "set_value", "text": unc})
    check("netdrive: same value again is 'already'", r.get("effect") == "already")
    r = t.k("act", {"window": title, "target": edit, "action": "set_value", "text": ""})
    check("netdrive: set_value \"\" disables Finish again", finish_enabled(t, title) is False, r.get("method"))
    title = fresh()
    r = t.k("act", {"window": title, "target": edit, "action": "set_value", "text": unc, "notify": False})
    check("netdrive: negative control notify:false (plain WM_SETTEXT) -> unchanged, value_set, reacted false",
          r.get("effect") == "unchanged" and r.get("value_set") is True and r.get("reacted") is False
          and "hint" in r and finish_enabled(t, title) is False, f"{r.get('effect')} {r.get('hint', '')[:60]}")
    title = fresh()
    r = t.k("act", {"window": title, "target": {"role": "ComboBox", "name_contains": "Ordner"}, "action": "type", "text": unc})
    check("netdrive: type into the combo box", r.get("effect") == "changed" and r.get("target", {}).get("value") == unc, f"{r.get('method')} {r.get('effect') or r.get('error')}")
    check("netdrive: Finish enabled after type", finish_enabled(t, title) is True)
    check("netdrive: no foreground change by set_value/type", "foreground_changed" not in r)
    t.k("act", {"window": title, "target": {"aid": "cancelbutton"}, "action": "invoke"})


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("host")
    ap.add_argument("--ssh", required=True, help="user@address of the target (SSH as administrator)")
    ap.add_argument("--key", default=os.environ.get("KRAFT_SSH_KEY"))
    ap.add_argument("--only", default="edge,msi,netdrive")
    a = ap.parse_args()
    global REMOTE_DIR
    t = Target(a.host, a.ssh, a.key)
    REMOTE_DIR = t.ps("$d = Join-Path $env:LOCALAPPDATA 'Temp\\kraft-live-test'; New-Item -ItemType Directory -Force $d | Out-Null; $d")
    if not REMOTE_DIR:
        print("SSH to the target failed"); return 1
    t.put(HERE / "open-user.ps1", "open-user.ps1")
    for name in a.only.split(","):
        print(f"== {name}", flush=True)
        {"edge": test_edge, "msi": test_msi, "netdrive": test_netdrive}[name](t)
    print(f"{sum(results)}/{len(results)} checks passed")
    return 0 if results and all(results) else 1


if __name__ == "__main__":
    sys.exit(main())
