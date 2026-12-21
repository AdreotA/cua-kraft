"""Benchmark runner: the same tasks with cua-kraft, agent-desktop and Cua Driver, each as a local stdio MCP server.

  python run.py [--tools cua-kraft,agent-desktop,cua-driver] [--tasks a,b] [--runs 5] [--out out/results.jsonl]

Every run starts from a fresh application window (started by the runner, not timed). The time of a run is the wall
time from the first tool call until the effect is observed: for the fixture tasks, until the fixture's own event log
shows every expected event; for the Windows tasks, until the last tool call returns, then the result is checked
independently (verify.ps1 or the file system). Each tool is driven the way its documentation describes, headless
(no foreground or physical input), with one scripted sequence per tool and task. Results are JSON lines; they hold
no tool output, only times, call counts and short error codes.
"""
import argparse
import ctypes
import ctypes.wintypes as wt
import json
import os
import platform
import re
import shutil
import subprocess
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
from mcp_client import Mcp, McpError  # noqa: E402
from servers import SERVERS, TOOLS  # noqa: E402

WORK = os.path.join(HERE, "work")
FIXTURE = os.environ.get("KRAFT_FIXTURE") or os.path.join(HERE, "fixture", "bin", "Release", "net8.0-windows", "kraft-fixture.exe")
user32 = ctypes.WinDLL("user32", use_last_error=True)


class Fail(Exception):
    def __init__(self, step, info=""):
        super().__init__(step)
        self.step, self.info = step, str(info)[:300]


# ------------------------------------------------------------------ windows and processes

def top_windows():
    out = []
    proc = ctypes.WINFUNCTYPE(wt.BOOL, wt.HWND, wt.LPARAM)

    def cb(h, _):
        if user32.IsWindowVisible(h):
            n = user32.GetWindowTextLengthW(h)
            buf = ctypes.create_unicode_buffer(n + 1)
            user32.GetWindowTextW(h, buf, n + 1)
            pid = wt.DWORD()
            user32.GetWindowThreadProcessId(h, ctypes.byref(pid))
            out.append((h, pid.value, buf.value))
        return True
    user32.EnumWindows(proc(cb), 0)
    return out


def wait_window(pred, timeout=20):
    end = time.time() + timeout
    while time.time() < end:
        for h, pid, title in top_windows():
            if pred(pid, title):
                return h, pid, title
        time.sleep(0.1)
    raise Fail("setup", "window did not appear")


def kill(*images):
    for i in images:
        subprocess.run(["taskkill", "/f", "/im", i], capture_output=True)


def ps(*args):
    r = subprocess.run(["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", os.path.join(HERE, "verify.ps1")] + list(args),
                       capture_output=True, timeout=120)
    return r.stdout.decode("utf-8", "replace")


def invoker_env():
    env = dict(os.environ)
    env["__COMPAT_LAYER"] = "RunAsInvoker"   # MMC snap-ins ask for elevation otherwise
    return env


# ------------------------------------------------------------------ run context

class Ctx:
    def __init__(self, tool, mcp):
        self.tool, self.mcp = tool, mcp
        self.calls = 0
        self.transcript = []

    def call(self, name, args, timeout=120):
        self.calls += 1
        try:
            r = self.mcp.call(name, args, timeout)
        except McpError as e:
            self.transcript.append({"tool": name, "args": args, "exception": str(e)})
            raise Fail(name, e)
        self.transcript.append({"tool": name, "args": args, "s": round(r[0], 3), "error": r[1], "text": r[2][:6000]})
        return r

    # cua-kraft: result JSON, errors raise
    def k(self, name, args, step=None):
        _, err, text, _ = self.call(name, args)
        try:
            r = json.loads(text)
        except ValueError:
            r = {"text": text}
        if err:
            raise Fail(step or name, "%s: %s" % (r.get("code"), r.get("error", "")[:200]))
        return r

    # agent-desktop: JSON envelope {ok, data | error}
    def ad(self, name, args, step=None):
        _, err, text, sc = self.call(name, args)
        try:
            r = sc if isinstance(sc, dict) and "ok" in sc else json.loads(text)
        except ValueError:
            raise Fail(step or name, text[:200])
        if not r.get("ok"):
            e = r.get("error") or {}
            raise Fail(step or name, "%s: %s" % (e.get("code"), (e.get("message") or "")[:200]))
        return r.get("data")

    # Cua Driver: text with "Current view N" and numbered rows
    def cu(self, args, step=None):
        _, err, text, _ = self.call("computer", args)
        if not err and "actions" not in args and "Observe again" in text:
            _, err, text, _ = self.call("computer", {k: v for k, v in args.items() if k == "query"})
        if err:
            raise Fail(step or "computer", text[:300])
        return CuaView(text)


def refs(obj, out=None):
    """Every element with a ref_id in an agent-desktop answer: (ref, role, name, native id, element)."""
    out = [] if out is None else out
    if isinstance(obj, dict):
        if obj.get("ref_id"):
            nid = obj.get("native_id")
            out.append((obj["ref_id"], obj.get("role", ""), obj.get("name", ""), nid.get("value") if isinstance(nid, dict) else nid, obj))
        for v in obj.values():
            refs(v, out)
    elif isinstance(obj, list):
        for v in obj:
            refs(v, out)
    return out


def pick(data, step, path_has=None, skip_roles=("text", "statictext", "label")):
    """Ref of the first find match with a ref, optionally one whose ancestor path mentions path_has."""
    for m in (data or {}).get("matches") or []:
        if not m.get("ref_id") or m.get("role") in skip_roles:
            continue
        if path_has and path_has not in json.dumps(m.get("path")):
            continue
        return m["ref_id"]
    raise Fail(step, "no matching element with a ref")


def one_ref(data, step, role=None, name=None, native=None):
    """First element with a ref that matches (find answers are already filtered by the tool)."""
    hits = [r for r in refs(data) if (role is None or r[1] == role) and (name is None or r[2] == name) and (native is None or r[3] == native)]
    if not hits:
        raise Fail(step, "no matching element")
    return hits[0][0]


ROW = re.compile(r'^(\s*)- (?:\[(\d+)\] )?(\w+)(?: "((?:[^"\\]|\\.)*)")?(.*)$')


class CuaView:
    def __init__(self, text):
        self.text = text
        m = re.search(r"Current view (\d+)", text)
        self.view = int(m.group(1)) if m else None
        self.rows = []
        for line in text.splitlines():
            r = ROW.match(line)
            if r:
                self.rows.append({"depth": len(r.group(1)), "row": int(r.group(2)) if r.group(2) else None,
                                  "role": r.group(3), "name": (r.group(4) or "").replace('\\"', '"'), "rest": r.group(5)})

    def find(self, step, role=None, name=None, contains=None, under=None):
        """Row number of the element; under = (role, name) of an ancestor."""
        for i, r in enumerate(self.rows):
            if r["row"] is None or (role and r["role"] != role) or (name is not None and r["name"] != name):
                continue
            if contains and contains not in r["name"] and contains not in r["rest"]:
                continue
            if under:
                d, ok = r["depth"], False
                for p in reversed(self.rows[:i]):
                    if p["depth"] < d:
                        if p["role"] == under[0] and p["name"] == under[1]:
                            ok = True
                            break
                        d = p["depth"]
                if not ok:
                    continue
            return r["row"]
        raise Fail(step, "row not found" + (": " + self.note() if self.note() else ""))

    def note(self):
        """Cua Driver's own explanation when a view has no usable rows (window handles removed)."""
        for line in self.text.splitlines():
            line = line.strip()
            if line.startswith("(") or "timed out" in line or "did not answer" in line:
                return re.sub(r"hwnd 0x[0-9a-fA-F]+, ", "", line.strip("()"))[:200]
        return ""


# ------------------------------------------------------------------ fixture

class Fixture:
    def __init__(self, rows):
        os.makedirs(WORK, exist_ok=True)
        self.log = os.path.join(WORK, "fixture-%d.log" % int(time.time() * 1000))
        self.title = "Kraft Fixture"
        self.p = subprocess.Popen([FIXTURE, "rows=%d" % rows, "title=" + self.title, "log=" + self.log])
        self.hwnd, self.pid, _ = wait_window(lambda pid, t: pid == self.p.pid and t == self.title)
        self.wait_events(["shown"], 20)
        self.seen = len(self.events())

    def events(self):
        try:
            with open(self.log, encoding="utf-8") as f:
                return [l.split(" ", 1)[1].strip() for l in f if " " in l]
        except OSError:
            return []

    def wait_events(self, want, timeout):
        end = time.perf_counter() + timeout
        while time.perf_counter() < end:
            got = self.events()[getattr(self, "seen", 0):]
            if all(w in got for w in want):
                return time.perf_counter()
            time.sleep(0.02)
        return None

    def close(self):
        self.p.kill()
        self.p.wait(10)
        try:
            os.remove(self.log)
        except OSError:
            pass


# ------------------------------------------------------------------ tasks: fixture

def fx_window_ad(c, fx):
    wins = c.ad("desktop_list_windows", {"app": "kraft-fixture"})
    for w in wins or []:
        if w.get("pid") == fx.pid:
            return w["id"]
    raise Fail("list_windows", "fixture window not listed")


def ad_window(c, app, title):
    """agent-desktop window id by title (packaged apps run under a frame host, so not by pid)."""
    wins = c.ad("desktop_list_windows", {"app": app} if app else {}) or []
    for x in wins:
        if x.get("title") == title:
            return x["id"]
    for x in wins:
        if title in (x.get("title") or "") or (x.get("title") or "#") in title:
            return x["id"]
    raise Fail("list_windows", "window not listed")


def fx_select_cua(c, pid):
    _, err, text, _ = c.call("apps", {"select": pid})
    if err:
        raise Fail("apps", text[:200])


# F1: "Apply" exists in group Source and group Target; press the one in Target
def f1_kraft(c, fx):
    c.k("act", {"window": {"pid": fx.pid}, "action": "invoke",
                "target": {"name": "Apply", "within": {"name": "Target", "role": "Group"}}})


def f1_ad(c, fx):
    w = fx_window_ad(c, fx)
    # groups carry no ref (not interactive): take the "Apply" whose path runs through group "Target"
    b = pick(c.ad("desktop_find", {"window_id": w, "name": "Apply", "role": "button"}), "find button", path_has="Target")
    c.ad("desktop_click", {"ref_id": b})


def f1_cua(c, fx):
    fx_select_cua(c, fx.pid)
    v = c.cu({"query": "Apply"})
    c.cu({"view": v.view, "actions": [{"click": {"row": v.find("find", "Button", "Apply", under=("Group", "Target"))}}]})


# F2: combo box without name or label: choose "Blue"
def f2_kraft(c, fx):
    c.k("act", {"window": {"pid": fx.pid}, "target": {"role": "ComboBox"}, "action": "set_value", "text": "Blue"})


def f2_ad(c, fx):
    w = fx_window_ad(c, fx)
    cb = one_ref(c.ad("desktop_find", {"window_id": w, "role": "combobox"}), "find combo")
    c.ad("desktop_select", {"ref_id": cb, "value": "Blue"})


def f2_cua(c, fx):
    fx_select_cua(c, fx.pid)
    v = c.cu({"query": "ComboBox"})
    c.cu({"view": v.view, "actions": [{"set": {"row": v.find("find", "ComboBox"), "value": "Blue"}}]})


# F3: modal dialog: Settings..., Display name "Alpha", OK
def f3_kraft(c, fx):
    c.k("act", {"window": {"pid": fx.pid}, "target": {"name": "Settings...", "role": "Button"}, "action": "invoke"})
    d = {"title": "Settings"}
    c.k("act", {"window": d, "target": {"aid": "displayName"}, "action": "set_value", "text": "Alpha"})
    c.k("act", {"window": d, "target": {"name": "OK", "role": "Button"}, "action": "invoke"})


def f3_ad(c, fx):
    w = fx_window_ad(c, fx)
    c.ad("desktop_click", {"ref_id": one_ref(c.ad("desktop_find", {"window_id": w, "name": "Settings..."}), "find settings")})
    dlg = None
    for _ in range(50):
        dlg = next((x["id"] for x in c.ad("desktop_list_windows", {"app": "kraft-fixture"}) or [] if x.get("title") == "Settings"), None)
        if dlg:
            break
        time.sleep(0.1)
    if not dlg:
        raise Fail("dialog", "dialog window not listed")
    f = one_ref(c.ad("desktop_find", {"window_id": dlg, "native_id": "displayName"}), "find field")
    c.ad("desktop_set_value", {"ref_id": f, "value": "Alpha"})
    c.ad("desktop_click", {"ref_id": one_ref(c.ad("desktop_find", {"window_id": dlg, "name": "OK", "role": "button"}), "find ok")})


def f3_cua(c, fx):
    fx_select_cua(c, fx.pid)
    v = c.cu({"query": "Settings"})
    c.cu({"view": v.view, "actions": [{"click": {"row": v.find("find", "Button", "Settings...")}}]})
    v = c.cu({})   # the new dialog is selected automatically
    c.cu({"view": v.view, "actions": [{"set": {"row": v.find("find field", "Edit"), "value": "Alpha"}},
                                      {"click": {"row": v.find("find ok", "Button", "OK")}}]})


# F4: context menu of row "Item 0042": Delete
def f4_kraft(c, fx):
    row = {"name": "Item 0042", "role": "ListItem", "within": {"aid": "items"}}
    c.k("act", {"window": {"pid": fx.pid}, "target": row, "action": "select"})
    c.k("menu", {"window": {"pid": fx.pid}, "context": row, "path": ["Delete"]})


def f4_ad(c, fx):
    w = fx_window_ad(c, fx)
    r = pick(c.ad("desktop_find", {"window_id": w, "name": "Item 0042"}), "find row")
    c.ad("desktop_click", {"ref_id": r})   # a click on a row selects it
    c.ad("desktop_right_click", {"ref_id": r})
    m = one_ref(c.ad("desktop_find", {"app": "kraft-fixture", "surface": "menu", "name": "Delete"}), "find menu item")
    c.ad("desktop_click", {"ref_id": m})


def f4_cua(c, fx):
    fx_select_cua(c, fx.pid)
    v = c.cu({"query": "Item 0042"})
    row = v.find("find", "ListItem", "Item 0042")
    # an action that opens a menu ends the batch: choose the entry from the next view
    v = c.cu({"view": v.view, "actions": [{"click": {"row": row}}, {"right_click": {"row": row}}]})
    if v.view is None or not any(r["name"] == "Delete" for r in v.rows):
        v = c.cu({"query": "Delete"})
    c.cu({"view": v.view, "actions": [{"click": {"row": v.find("find menu item", "MenuItem", "Delete")}}]})


# F5: select "Item 1500" in a 2000-row list
def f5_kraft(c, fx):
    c.k("act", {"window": {"pid": fx.pid}, "action": "select",
                "target": {"name": "Item 1500", "role": "ListItem", "within": {"aid": "items"}}})


def f5_ad(c, fx):
    w = fx_window_ad(c, fx)
    # budgets raised to 10 s as the tool's own error suggestions advise for large trees
    snap = c.ad("desktop_snapshot", {"window_id": w, "interactive_only": True, "compact": True, "timeout_ms": 10000})
    lst = one_ref(snap, "find list", native="items")
    c.ad("desktop_select", {"ref_id": lst, "value": "Item 1500", "timeout_ms": 10000})


def f5_cua(c, fx):
    fx_select_cua(c, fx.pid)
    v = c.cu({"query": "Item 1500"})
    c.cu({"view": v.view, "actions": [{"click": {"row": v.find("find", "ListItem", "Item 1500")}}]})


# F6: three steps: Notes "batch run", Save, tick Enabled
def f6_kraft(c, fx):
    c.k("batch", {"window": {"pid": fx.pid}, "steps": [
        {"tool": "act", "args": {"target": {"aid": "notes"}, "action": "set_value", "text": "batch run"}},
        {"tool": "act", "args": {"target": {"name": "Save", "role": "Button"}, "action": "invoke"}},
        {"tool": "act", "args": {"target": {"name": "Enabled", "role": "CheckBox"}, "action": "set_toggle", "state": "on"}}]})


def f6_ad(c, fx):
    w = fx_window_ad(c, fx)
    snap = c.ad("desktop_snapshot", {"window_id": w, "interactive_only": True, "compact": True})
    notes, save, check = one_ref(snap, "notes", native="notes"), one_ref(snap, "save", native="save"), one_ref(snap, "check", native="enabledCheck")
    c.ad("desktop_batch", {"stop_on_error": True, "commands_json": json.dumps([
        {"command": "set-value", "args": {"ref_id": notes, "value": "batch run"}},
        {"command": "click", "args": {"ref_id": save}},
        {"command": "check", "args": {"ref_id": check}}])})


def f6_cua(c, fx):
    fx_select_cua(c, fx.pid)
    v = c.cu({"query": "Notes|Save|Enabled"})
    c.cu({"view": v.view, "actions": [{"set": {"row": v.find("notes", "Edit", "Notes"), "value": "batch run"}},
                                      {"click": {"row": v.find("save", "Button", "Save")}},
                                      {"click": {"row": v.find("check", "CheckBox", "Enabled")}}]})


# F7: menu bar: View > Sort > By size
def f7_kraft(c, fx):
    c.k("menu", {"window": {"pid": fx.pid}, "path": ["View", "Sort", "By size"]})


def f7_ad(c, fx):
    w = fx_window_ad(c, fx)
    c.ad("desktop_click", {"ref_id": one_ref(c.ad("desktop_find", {"window_id": w, "name": "View", "role": "menuitem"}), "find view")})
    for item in ("Sort", "By size"):
        ref = None
        for x in c.ad("desktop_list_windows", {"app": "kraft-fixture"}) or []:   # the drop-down is a window of its own
            if x["id"] != w:
                try:
                    ref = pick(c.ad("desktop_find", {"window_id": x["id"], "name": item}), "find " + item)
                    break
                except Fail:
                    pass
        if not ref:
            raise Fail("find " + item, "menu item not found in any window of the program")
        c.ad("desktop_click", {"ref_id": ref})


def f7_cua(c, fx):
    fx_select_cua(c, fx.pid)
    v = c.cu({"query": "View"})
    try:
        row = v.find("find", "MenuItem", "View")
    except Fail:
        v = c.cu({})   # the query may hide the menu bar: look at the whole window once
        row = v.find("find", "MenuItem", "View")
    c.cu({"view": v.view, "actions": [{"click": {"row": row}},
                                      {"click": {"name": "Sort"}}, {"click": {"name": "By size"}}]})


# ------------------------------------------------------------------ tasks: Windows programs

class App:
    """A program started by the runner (not timed) and closed after the run."""

    def __init__(self, cmd, images, match, env=None, prep=None):
        kill(*images)
        self.expected = prep() if prep else None
        self.images = images
        subprocess.Popen(cmd, env=env)
        self.hwnd, self.pid, self.title = wait_window(match, 30)
        time.sleep(1.0)   # let the program finish building its window

    def close(self):
        kill(*self.images)


def notepad_reset():
    # Notepad restores the tabs of the last session: start empty
    d = os.path.expandvars(r"%LOCALAPPDATA%\Packages\Microsoft.WindowsNotepad_8wekyb3d8bbwe\LocalState\TabState")
    shutil.rmtree(d, ignore_errors=True)


NOTE = "hello from the benchmark 42"


def w1_kraft(c, a):
    c.k("act", {"window": {"pid": a.pid}, "target": {"role": "Document"}, "action": "set_value", "text": NOTE})


def w1_ad(c, a):
    w = ad_window(c, "notepad", a.title)
    d = one_ref(c.ad("desktop_find", {"window_id": w, "role": "textfield"}), "find document")
    c.ad("desktop_set_value", {"ref_id": d, "value": NOTE})


def w1_cua(c, a):
    fx_select_cua(c, a.pid)
    v = c.cu({"query": "Document"})
    c.cu({"view": v.view, "actions": [{"set": {"row": v.find("find", "Document"), "value": NOTE}}]})


CALC = ["num1Button", "num2Button", "multiplyButton", "num3Button", "num4Button", "equalButton"]


def w2_kraft(c, a):
    c.k("batch", {"window": {"title": "Calculator"}, "verify": "fast",
                  "steps": [{"tool": "act", "args": {"target": {"aid": b}, "action": "invoke"}} for b in CALC]})


def w2_ad(c, a):
    w = ad_window(c, None, "Calculator")
    snap = c.ad("desktop_snapshot", {"window_id": w, "interactive_only": True, "compact": True})
    c.ad("desktop_batch", {"stop_on_error": True, "commands_json": json.dumps(
        [{"command": "click", "args": {"ref_id": one_ref(snap, b, native=b)}} for b in CALC])})


def w2_cua(c, a):
    fx_select_cua(c, a.pid)
    v = c.cu({})
    c.cu({"view": v.view, "actions": [{"click": {"row": v.find(b, contains="id=" + b)}} for b in CALC]})


def w3_kraft(c, a):
    return c.k("read", {"window": {"pid": a.pid}})["tree"]


def w3_ad(c, a):
    w = ad_window(c, "mmc", a.title)
    return json.dumps(c.ad("desktop_snapshot", {"window_id": w, "timeout_ms": 10000}))


def w3_cua(c, a):
    fx_select_cua(c, a.pid)
    return c.cu({}).text


ROOTS = "Trusted Root Certification Authorities"


def w4_kraft(c, a):
    w = {"pid": a.pid}
    c.k("act", {"window": w, "target": {"name": ROOTS, "role": "TreeItem"}, "action": "expand"})
    c.k("act", {"window": w, "target": {"name": "Certificates", "role": "TreeItem", "within": {"name": ROOTS, "role": "TreeItem"}}, "action": "select"})
    return c.k("read", {"window": w})["tree"]


def w4_ad(c, a):
    w = ad_window(c, "mmc", a.title)
    t = one_ref(c.ad("desktop_find", {"window_id": w, "role": "treeitem", "name": ROOTS}), "find store")
    c.ad("desktop_expand", {"ref_id": t})
    cert = one_ref(c.ad("desktop_find", {"window_id": w, "root": t, "role": "treeitem", "name": "Certificates"}), "find certificates")
    c.ad("desktop_select", {"ref_id": cert, "value": "Certificates"})
    return json.dumps(c.ad("desktop_snapshot", {"window_id": w, "timeout_ms": 10000}))


def w4_cua(c, a):
    fx_select_cua(c, a.pid)
    v = c.cu({"query": ROOTS})
    v = c.cu({"view": v.view, "actions": [{"double_click": {"row": v.find("find store", "TreeItem", ROOTS)}}]})
    v = c.cu({"query": "Certificates"})
    c.cu({"view": v.view, "actions": [{"click": {"row": v.find("find certificates", "TreeItem", "Certificates", under=("TreeItem", ROOTS))}}]})
    return c.cu({}).text


FILES = os.path.join(WORK, "files")


def files_reset():
    shutil.rmtree(FILES, ignore_errors=True)
    os.makedirs(FILES)
    for n in ("alpha.txt", "gamma.txt", "delta.txt"):
        with open(os.path.join(FILES, n), "w") as f:
            f.write(n)


def w5_kraft(c, a):
    c.k("act", {"window": {"title": a.title}, "target": {"role": "Edit", "name": "Name", "within": {"name": "alpha", "role": "ListItem"}},
                "action": "set_value", "text": "beta"})


def w5_ad(c, a):
    w = ad_window(c, "explorer", a.title)
    item = pick(c.ad("desktop_find", {"window_id": w, "name": "alpha"}), "find item")
    f = one_ref(c.ad("desktop_find", {"window_id": w, "root": item, "role": "textfield"}), "find name field")
    c.ad("desktop_set_value", {"ref_id": f, "value": "beta"})


def w5_cua(c, a):
    fx_select_cua(c, a.pid)
    v = c.cu({"query": "alpha"})
    c.cu({"view": v.view, "actions": [{"set": {"row": v.find("find", "Edit", "Name", under=("ListItem", "alpha")), "value": "beta"}}]})


def check_notepad(_out, _a):
    return NOTE in ps("notepad-text")


def check_calc(_out, _a):
    return "408" in ps("calc-display")


def newest_event():
    prov, _, eid = ps("newest-event", "System").strip().partition("|")
    return re.sub(r"^Microsoft-Windows-", "", prov), eid.strip()


def check_events(out, a):
    # the newest event when Event Viewer was opened must be in the output (provider without "Microsoft-Windows-")
    short, eid = a.expected
    return bool(out) and short in out and re.search(r"\b%s\b" % re.escape(eid), out) is not None


def check_roots(out, _a):
    names = [n.strip() for n in ps("root-subjects").splitlines() if n.strip()]
    return bool(out) and len(names) >= 3 and sum(1 for n in names if n in out) >= 3


def check_rename(_out, _a):
    return os.path.exists(os.path.join(FILES, "beta.txt")) and not os.path.exists(os.path.join(FILES, "alpha.txt"))


def explorer_window(pid, title):
    return title == "files" or title.startswith("files - ")


TASKS = {
    "fixture-duplicate-buttons": dict(kind="fixture", rows=50, events=["apply:target"], fn=(f1_kraft, f1_ad, f1_cua)),
    "fixture-unnamed-combo": dict(kind="fixture", rows=50, events=["combo:Blue"], fn=(f2_kraft, f2_ad, f2_cua)),
    "fixture-modal-dialog": dict(kind="fixture", rows=50, events=["dialog:ok:Alpha"], fn=(f3_kraft, f3_ad, f3_cua)),
    "fixture-context-menu": dict(kind="fixture", rows=50, events=["context:delete:Item 0042"], fn=(f4_kraft, f4_ad, f4_cua)),
    "fixture-large-list": dict(kind="fixture", rows=2000, events=["select:Item 1500"], fn=(f5_kraft, f5_ad, f5_cua)),
    "fixture-three-steps": dict(kind="fixture", rows=50, events=["save:batch run", "check:on"], fn=(f6_kraft, f6_ad, f6_cua)),
    "fixture-menu-bar": dict(kind="fixture", rows=50, events=["menu:sort:size"], fn=(f7_kraft, f7_ad, f7_cua)),
    "notepad-type": dict(kind="app", app=lambda: App(["notepad.exe"], ["notepad.exe"], lambda p, t: t.endswith("Notepad"), prep=notepad_reset),
                         check=check_notepad, fn=(w1_kraft, w1_ad, w1_cua)),
    "calculator-12x34": dict(kind="app", app=lambda: App(["calc.exe"], ["CalculatorApp.exe"], lambda p, t: t == "Calculator"),
                             check=check_calc, fn=(w2_kraft, w2_ad, w2_cua)),
    "eventvwr-system-log": dict(kind="app", app=lambda: App(["mmc.exe", "eventvwr.msc", "/c:System"], ["mmc.exe"], lambda p, t: t == "Event Viewer", env=invoker_env(), prep=newest_event),
                                check=check_events, fn=(w3_kraft, w3_ad, w3_cua)),
    "certmgr-trusted-roots": dict(kind="app", app=lambda: App(["mmc.exe", "certmgr.msc"], ["mmc.exe"], lambda p, t: t.startswith("certmgr"), env=invoker_env()),
                                  check=check_roots, fn=(w4_kraft, w4_ad, w4_cua)),
    "explorer-rename": dict(kind="app", app=lambda: App(["explorer.exe", FILES], [], explorer_window, prep=files_reset),
                            check=check_rename, fn=(w5_kraft, w5_ad, w5_cua)),
}
ORDER = ["cua-kraft", "agent-desktop", "cua-driver"]
DEBUG = None


def close_explorer_files():
    for h, pid, title in top_windows():
        if explorer_window(pid, title):
            user32.PostMessageW(h, 0x0010, 0, 0)   # WM_CLOSE


def one_run(tool, ctx, name, spec):
    fn = spec["fn"][ORDER.index(tool)]
    rec = {"tool": tool, "task": name}
    target = None
    try:
        target = Fixture(spec["rows"]) if spec["kind"] == "fixture" else spec["app"]()
    except Fail as e:
        rec.update(ok=False, step="setup", info=e.info)
        return rec
    except Exception as e:
        rec.update(ok=False, step="setup", info=str(e)[:200])
        return rec
    ctx.calls = 0
    t0 = time.perf_counter()
    out = None
    try:
        out = fn(ctx, target)
        t1 = time.perf_counter()
        if spec["kind"] == "fixture":
            seen = target.wait_events(spec["events"], 5)
            ok = seen is not None
            rec.update(ok=ok, seconds=round(max(t1, seen or t1) - t0, 3))
            if not ok:
                rec.update(step="effect", info="expected events not logged: %s" % target.events()[target.seen:])
        else:
            ok = spec["check"](out, target)
            rec.update(ok=ok, seconds=round(t1 - t0, 3))
            if not ok:
                rec.update(step="check", info="independent check failed")
    except Fail as e:
        rec.update(ok=False, seconds=round(time.perf_counter() - t0, 3), step=e.step, info=e.info)
    except Exception as e:
        rec.update(ok=False, seconds=round(time.perf_counter() - t0, 3), step="runner", info="%s: %s" % (type(e).__name__, str(e)[:200]))
    rec["calls"] = ctx.calls
    if DEBUG:
        os.makedirs(DEBUG, exist_ok=True)
        with open(os.path.join(DEBUG, "%s-%s-%d.json" % (tool, name, int(time.time() * 1000))), "w", encoding="utf-8") as f:
            json.dump({"rec": rec, "out": (out or "")[:20000] if isinstance(out, str) else None, "calls": ctx.transcript}, f, indent=1)
    ctx.transcript = []
    try:
        if isinstance(target, Fixture):
            target.close()
        else:
            target.close()
            close_explorer_files()
    except Exception:
        pass
    return rec


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--tools", default=",".join(ORDER))
    ap.add_argument("--tasks", default=",".join(TASKS))
    ap.add_argument("--runs", type=int, default=5)
    ap.add_argument("--out", default=os.path.join(HERE, "out", "results.jsonl"))
    ap.add_argument("--debug", help="folder for per-run transcripts (contain tool output: keep private)")
    a = ap.parse_args()
    global DEBUG
    DEBUG = a.debug
    os.makedirs(os.path.dirname(os.path.abspath(a.out)), exist_ok=True)
    env = {"python": platform.python_version(), "date": time.strftime("%Y-%m-%d")}
    try:
        env.update(json.loads(ps("machine")))
    except ValueError:
        env["os"] = platform.platform()
    with open(a.out, "a", encoding="utf-8") as out:
        for tool in a.tools.split(","):
            mcp = Mcp(SERVERS[tool]())
            info = mcp.init.get("serverInfo") or {}
            tools = mcp.tools()
            listed = len(json.dumps({"tools": tools}, separators=(",", ":")).encode())
            out.write(json.dumps({"tool": tool, "server": info, "init_s": round(mcp.init_s, 3), "tools_list_bytes": listed,
                                  "tools_count": len(tools), "env": env}) + "\n")
            ctx = Ctx(tool, mcp)
            for name in a.tasks.split(","):
                for i in range(a.runs):
                    rec = one_run(tool, ctx, name, TASKS[name])
                    rec.update(run=i, version=info.get("version"))
                    out.write(json.dumps(rec) + "\n")
                    out.flush()
                    print(json.dumps(rec))
                    if mcp.p.poll() is not None:   # the server died: start a new one for the next run
                        mcp = Mcp(SERVERS[tool]())
                        ctx = Ctx(tool, mcp)
            mcp.close()


if __name__ == "__main__":
    main()
