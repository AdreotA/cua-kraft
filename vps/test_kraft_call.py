#!/usr/bin/env python3
"""Tests for kraft-call.py without a device: vps/fake_bridge.py runs instead of ssh (KRAFT_CALL_BRIDGE).

Usage: python3 vps/test_kraft_call.py      (standard library only; needs systemctl --user for the daemon tests)
Own log and socket folders in a temp directory (KRAFT_CALL_LOGDIR, KRAFT_CALL_RUNDIR), host "fake";
the unit names carry a hash of the socket folder, real hosts and logs stay untouched.
All test daemons are stopped at the end.
"""
import base64, hashlib, importlib.util, json, os, shutil, subprocess, sys, tempfile, time, unittest

HERE = os.path.dirname(os.path.abspath(__file__))
KC = os.path.join(HERE, "kraft-call.py")
FAKE = os.path.join(HERE, "fake_bridge.py")
TMP = tempfile.mkdtemp(prefix="kc")
LOGDIR = os.path.join(TMP, "logs")
RUNDIR = os.path.join(TMP, "run")
CALLLOG = os.path.join(LOGDIR, "kraft-call.jsonl")
DAEMONLOG = os.path.join(LOGDIR, "kraft-daemon-fake.log")
RUNDIRS = [RUNDIR]
HOSTSFILE = os.path.join(TMP, "hosts.json")
with open(HOSTSFILE, "w") as _f:
    json.dump({"ssh_key": "~/.ssh/test_key", "hosts": {
        "pc1": {"user": "admin", "address": "192.0.2.10"},
        "pc2": {"user": "admin", "address": "127.0.0.1", "root": "D:\\Kraft\\kraft-test",
                "ssh_options": ["-o", "Port=2222", "-o", "HostKeyAlias=pc2"]}}}, _f)


def env(extra=None, daemon=True, rundir=None):
    e = dict(os.environ)
    for k in list(e):
        if k.startswith("KRAFT_"):
            del e[k]
    e.update({"KRAFT_CALL_BRIDGE": "%s %s" % (sys.executable, FAKE), "KRAFT_CALL_LOGDIR": LOGDIR,
              "KRAFT_CALL_RUNDIR": rundir or RUNDIR, "KRAFT_HOSTS": HOSTSFILE, "KRAFT_DAEMON_IDLE": "120", "KRAFT_CALL_TIMEOUT": "30",
              "XDG_RUNTIME_DIR": "/run/user/%d" % os.getuid()})
    if not daemon:
        e["KRAFT_CALL_DAEMON"] = "0"
    e.update(extra or {})
    return e


def kc(*args, stdin=None, daemon=True, extra=None, rundir=None):
    p = subprocess.run([sys.executable, KC] + list(args), input=stdin, capture_output=True, text=True,
                       env=env(extra, daemon, rundir), timeout=90)
    return p.returncode, p.stdout, p.stderr


def j(out):
    return json.loads(out)


def log_entries():
    if not os.path.exists(CALLLOG):
        return []
    with open(CALLLOG) as f:
        return [json.loads(x) for x in f if x.strip()]


def stop_all():
    for rd in RUNDIRS:
        kc("stop", "fake", rundir=rd)


def read(path):
    try:
        with open(path, "rb") as f:
            return f.read()
    except OSError:
        return b""


def all_logs_bytes():
    b = b""
    if os.path.isdir(LOGDIR):
        for n in sorted(os.listdir(LOGDIR)):
            b += read(os.path.join(LOGDIR, n))
    return b


def load_module():
    os.environ["KRAFT_HOSTS"] = HOSTSFILE
    spec = importlib.util.spec_from_file_location("kraft_call_mod", KC)
    m = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(m)
    return m


class Direct(unittest.TestCase):
    def test_01_hosts(self):
        m = load_module()
        self.assertEqual(m.HOSTS_FILE, HOSTSFILE)
        self.assertEqual(m.HOSTS["pc1"], ("admin", "192.0.2.10", r"cmd /c C:\Tools\cua-kraft\bin\kraft.exe bridge", []))
        self.assertEqual(m.HOSTS["pc2"][2], r"cmd /c D:\Kraft\kraft-test\bin\kraft.exe bridge")
        argv = m.bridge_argv("pc2")
        self.assertEqual(argv[-1], r"cmd /c D:\Kraft\kraft-test\bin\kraft.exe bridge")
        self.assertEqual(argv[-2], "admin@127.0.0.1")
        self.assertIn(os.path.expanduser("~/.ssh/test_key"), argv)
        self.assertIn("Port=2222", argv)
        sh = read(os.path.join(HERE, "kraft-remote.sh")).decode()
        self.assertIn("kraft-call.py\" mcp", sh)
        # without hosts.json: clear message, exit code 2
        e = env({"KRAFT_HOSTS": os.path.join(TMP, "missing.json")})
        p = subprocess.run([sys.executable, KC, "hosts"], capture_output=True, text=True, env=e)
        if not os.path.isfile(os.path.join(HERE, "hosts.json")) and not os.path.isfile(os.path.expanduser("~/.config/cua-kraft/hosts.json")):
            self.assertEqual(p.returncode, 2)
        # "fake" only with KRAFT_CALL_BRIDGE, unknown hosts exit code 2
        e = env()
        del e["KRAFT_CALL_BRIDGE"]
        p = subprocess.run([sys.executable, KC, "fake", "list"], capture_output=True, text=True, env=e)
        self.assertEqual(p.returncode, 2)
        self.assertEqual(kc("nowhere", "list")[0], 2)

    def test_02_direct_call_and_new_session_each_time(self):
        rc, out, err = kc("fake", "counter", "{}", daemon=False)
        self.assertEqual(rc, 0, err)
        a = j(out)
        self.assertEqual((a["tool"], a["isError"], a["result"]["n"]), ("counter", False, 1))
        rc, out, err = kc("fake", "counter", daemon=False)
        b = j(out)
        self.assertEqual(b["result"]["n"], 1)                       # new session per direct call
        self.assertNotEqual(a["result"]["pid"], b["result"]["pid"])
        self.assertEqual(log_entries()[-1]["via"], "direct")
        self.assertEqual(kc("status", "fake")[0], 3)                # KRAFT_CALL_DAEMON=0 starts no daemon

    def test_02b_unwritable_log_does_not_fail_the_call(self):
        blocker = os.path.join(TMP, "not-a-dir")
        with open(blocker, "w") as f:
            f.write("x")
        rc, out, err = kc("fake", "counter", "{}", daemon=False, extra={"KRAFT_CALL_LOGDIR": os.path.join(blocker, "logs")})
        self.assertEqual(rc, 0, err)
        self.assertEqual(j(out)["result"]["n"], 1)
        self.assertIn("log not written", err)
        self.assertNotIn("Traceback", err)

    def test_03_list(self):
        rc, out, err = kc("fake", "list", daemon=False)
        self.assertEqual(rc, 0, err)
        names = [t["name"] for t in j(out)]
        self.assertIn("screenshot", names)
        self.assertIn("counter", names)

    def test_04_errors_unchanged(self):
        rc, out, err = kc("fake", "iserr", daemon=False)
        self.assertEqual(rc, 1)
        self.assertTrue(j(out)["isError"])
        self.assertEqual(j(out)["result"]["code"], "not_allowed")
        rc, out, err = kc("fake", "rpcerr", daemon=False)
        self.assertEqual(rc, 1)
        self.assertEqual(err.strip(), 'kraft-call: error: {"code": -32602, "message": "invalid arguments (fake)"}')
        rc, out, err = kc("fake", "notool", daemon=False)
        self.assertEqual(rc, 1)
        self.assertIn("-32601", err)
        self.assertEqual(kc("fake", "counter", "{broken", daemon=False)[0], 2)

    def test_05_batch_same_session(self):
        steps = [{"tool": "mkid"}, {"tool": "useid", "args": {"id": "e1"}}, {"tool": "counter"}]
        rc, out, err = kc("fake", "batch", json.dumps(steps), daemon=False)
        self.assertEqual(rc, 0, err)
        r = j(out)
        self.assertEqual([x["tool"] for x in r], ["mkid", "useid", "counter"])
        self.assertTrue(r[1]["result"]["ok"])                       # ID from step 1 valid in step 2
        self.assertEqual(len({x["result"]["pid"] for x in r}), 1)
        # stops at the first error, results so far stay in the output
        steps = [{"tool": "counter"}, {"tool": "iserr"}, {"tool": "counter"}]
        rc, out, err = kc("fake", "batch", json.dumps(steps), daemon=False)
        self.assertEqual(rc, 1)
        self.assertEqual(len(j(out)), 2)
        # ID from another direct call is invalid
        kc("fake", "mkid", daemon=False)
        rc, out, err = kc("fake", "useid", '{"id":"e1"}', daemon=False)
        self.assertEqual(rc, 1)
        self.assertEqual(j(out)["result"]["code"], "unknown_id")
        self.assertEqual(kc("fake", "batch", '{"tool":"x"}', daemon=False)[0], 2)

    def test_06_verify_false_stops_batch_like_an_error(self):
        steps = [{"tool": "counter"}, {"tool": "verify", "args": {"ok": True}}, {"tool": "counter"}]
        rc, out, err = kc("fake", "batch", json.dumps(steps), daemon=False)
        self.assertEqual(rc, 0, err)
        r = j(out)
        self.assertEqual(len(r), 3)
        self.assertNotIn("verify_failed", r[1])
        steps = [{"tool": "counter"}, {"tool": "verify", "args": {"ok": False}}, {"tool": "counter"}]
        rc, out, err = kc("fake", "batch", json.dumps(steps), daemon=False)
        self.assertEqual(rc, 1)
        r = j(out)
        self.assertEqual([x["tool"] for x in r], ["counter", "verify"])      # third step not run
        self.assertTrue(r[1]["verify_failed"])
        self.assertFalse(r[1]["isError"])
        self.assertFalse(r[1]["result"]["ok"])
        self.assertEqual(log_entries()[-1]["status"], "verify_failed")
        # single call: exit code 1 as well, ok:true stays 0
        rc, out, err = kc("fake", "verify", '{"ok":false}', daemon=False)
        self.assertEqual(rc, 1)
        self.assertTrue(j(out)["verify_failed"])
        rc, out, err = kc("fake", "verify", '{}', daemon=False)
        self.assertEqual(rc, 0)
        self.assertNotIn("verify_failed", j(out))


class RecordFetch(unittest.TestCase):
    def test_scp_argv_uses_root_and_ssh_options(self):
        m = load_module()
        argv = m.scp_argv("pc2", "20261213-104200-export", "/tmp/x")
        self.assertEqual(argv[:3], ["scp", "-r", "-q"])
        self.assertEqual(argv[-2], "admin@127.0.0.1:D:/Kraft/kraft-test/recordings/20261213-104200-export")
        self.assertEqual(argv[-1], "/tmp/x")
        self.assertIn("Port=2222", argv)
        self.assertIn(os.path.expanduser("~/.ssh/test_key"), argv)
        self.assertEqual(m.scp_argv("pc1", "20261213-104200", "d")[-2], "admin@192.0.2.10:C:/Tools/cua-kraft/recordings/20261213-104200")

    def test_session_names(self):
        m = load_module()
        for ok in ("20261213-104200", "20261213-104200-zertifikat-export"):
            self.assertTrue(m.SESSION_RE.match(ok), ok)
        for bad in ("../x", "20261213-104200-../../a", "x", "20261213-104200-A B", "20261213-104200;rm"):
            self.assertFalse(m.SESSION_RE.match(bad), bad)

    def test_usage_errors(self):
        self.assertEqual(kc("pc1", "record-fetch", "../evil", TMP)[0], 2)
        self.assertEqual(kc("pc1", "record-fetch")[0], 2)
        os.makedirs(os.path.join(TMP, "rf", "20261213-104200"), exist_ok=True)
        rc, out, err = kc("pc1", "record-fetch", "20261213-104200", os.path.join(TMP, "rf"))
        self.assertEqual(rc, 2)
        self.assertIn("already exists", err)
        rc, out, err = kc("fake", "record-fetch", "latest", daemon=False)
        self.assertEqual(rc, 2)
        self.assertIn("root", err)


    def test_latest_reads_wrapped_listing(self):
        # kraft-call prints {"tool":..,"result":{"sessions":[..]}}; record-fetch must look inside "result".
        from unittest import mock
        m = load_module()
        calls = []
        listing = json.dumps({"tool": "record", "isError": False, "result": {
            "sessions": [{"session": "20261213-104200-export", "steps": 3}], "recording": None}})

        def run(argv, **kw):
            calls.append(argv)
            if argv[0] == "scp":
                return subprocess.CompletedProcess(argv, 1, "", "denied")
            return subprocess.CompletedProcess(argv, 0, listing, "")
        with mock.patch.object(m.subprocess, "run", side_effect=run):
            rc = m.record_fetch("pc2", ["latest", os.path.join(TMP, "rf-latest")])
        self.assertEqual(rc, 1)
        self.assertEqual(calls[-1][0], "scp")
        self.assertTrue(calls[-1][-2].endswith("/recordings/20261213-104200-export"))

class Images(unittest.TestCase):
    def setUp(self):
        self.d = os.path.join(TMP, "img-" + self._testMethodName)
        os.makedirs(self.d)

    def test_01a_screenshot_format_from_extension(self):
        for name, fmt, magic in (("a.png", "png", b"\x89PNG"), ("a.jpg", "jpeg", b"\xff\xd8"), ("a.JPEG", "jpeg", b"\xff\xd8")):
            p = os.path.join(self.d, name)
            rc, out, err = kc("fake", "screenshot", '{"desktop":true}', "--out", p, daemon=False)
            self.assertEqual(rc, 0, err)
            self.assertEqual(j(out)["result"][1]["format"], fmt)    # the fake echoes the format it received
            self.assertTrue(read(p).startswith(magic), name)
            self.assertEqual(err, "")
        # explicit format wins, contradiction only warns
        p = os.path.join(self.d, "b.png")
        rc, out, err = kc("fake", "screenshot", '{"format":"jpeg"}', "--out", p, daemon=False)
        self.assertEqual(rc, 0, err)
        self.assertEqual(j(out)["result"][1]["format"], "jpeg")
        self.assertIn("warning", err)
        # batch: per-step out
        rc, out, err = kc("fake", "batch", json.dumps([{"tool": "screenshot", "out": os.path.join(self.d, "c.png")}]), daemon=False)
        self.assertEqual(rc, 0, err)
        self.assertEqual(j(out)[0]["result"][1]["format"], "png")

    def test_01_screenshot_out(self):
        p = os.path.join(self.d, "s.png")
        rc, out, err = kc("fake", "screenshot", "{}", "--out", p, daemon=False)
        self.assertEqual(rc, 0, err)
        r = j(out)
        self.assertEqual(r["result"][0]["image_saved"], p)
        self.assertEqual(r["result"][0]["mimeType"], "image/png")
        self.assertEqual(r["result"][1]["width"], 2)                # text JSON part parsed, then in order
        data = read(p)
        self.assertTrue(data.startswith(b"\x89PNG\r\n\x1a\n"))
        self.assertEqual(r["result"][0]["bytes"], len(data))
        self.assertNotIn("iVBOR", out)                              # no base64 on stdout
        self.assertNotIn(base64.b64encode(data).decode(), out)

    def test_02_default_path_and_structured(self):
        rc, out, err = kc("fake", "get_window_state", "{}", daemon=False)
        self.assertEqual(rc, 0, err)
        r = j(out)
        img = r["result"][1]["image_saved"]
        try:
            self.assertRegex(img, r"^/tmp/kraft-fake-get_window_state-\d+\.png$")
            self.assertTrue(read(img).startswith(b"\x89PNG"))
            self.assertEqual(oct(os.stat(img).st_mode & 0o777), "0o600")
        finally:
            if os.path.exists(img):
                os.unlink(img)
        self.assertEqual(r["result"][0], {"window": "window"})
        self.assertEqual(r["result"][2], {"tree": "..."})
        self.assertEqual(r["structured"]["elements"], 3)

    def test_03_two_images_suffix_and_batch_out(self):
        p = os.path.join(self.d, "m.png")
        rc, out, err = kc("fake", "multi", "{}", "--out", p, daemon=False)
        self.assertEqual(rc, 0, err)
        r = j(out)["result"]
        self.assertEqual([r[0]["image_saved"], r[1]["image_saved"]], [p, os.path.join(self.d, "m-2.png")])
        self.assertEqual(r[1]["mimeType"], "image/jpeg")
        self.assertEqual(r[2], {"n_images": 2})
        self.assertTrue(os.path.exists(os.path.join(self.d, "m-2.png")))
        # batch: field "out" per step; the same path twice in one call -> -2 (nothing is overwritten)
        a, b = os.path.join(self.d, "a.png"), os.path.join(self.d, "b.png")
        steps = [{"tool": "screenshot", "out": a}, {"tool": "screenshot", "out": b}, {"tool": "screenshot", "out": a}]
        rc, out, err = kc("fake", "batch", json.dumps(steps), daemon=False)
        self.assertEqual(rc, 0, err)
        self.assertEqual([x["result"][0]["image_saved"] for x in j(out)], [a, b, os.path.join(self.d, "a-2.png")])
        for n in ("a.png", "b.png"):
            self.assertTrue(os.path.exists(os.path.join(self.d, n)))

    def test_04_single_text_part_stays_plain_json(self):
        rc, out, err = kc("fake", "read", '{"x":1}', daemon=False)
        r = j(out)
        self.assertIsInstance(r["result"], dict)
        self.assertEqual(r["result"]["args"], {"x": 1})
        self.assertNotIn("structured", r)

    def test_04b_agent_remark_goes_into_notes(self):
        rc, out, err = kc("fake", "read", '{"note":1}', daemon=False)
        r = j(out)
        self.assertIsInstance(r["result"], dict)          # was a list of two parts
        self.assertEqual(len(r["notes"]), 1)
        self.assertIn("cannot be read", r["notes"][0])

    def test_05_image_via_daemon(self):
        stop_all()
        p = os.path.join(self.d, "d.png")
        rc, out, err = kc("fake", "screenshot", "{}", "--out", p)
        self.assertEqual(rc, 0, err)
        self.assertTrue(read(p).startswith(b"\x89PNG"))
        self.assertNotIn("data", j(out)["result"][0])
        self.assertEqual(log_entries()[-1]["via"], "daemon")

    def test_06_read_visual_fallback_image_saved(self):
        p = os.path.join(self.d, "vis.jpg")
        rc, out, err = kc("fake", "read", '{"visual":"auto"}', "--out", p, daemon=False)
        self.assertEqual(rc, 0, err)
        r = j(out)["result"]
        self.assertEqual(r[0]["image_saved"], p)
        self.assertTrue(read(p).startswith(b"\xff\xd8\xff"))
        self.assertTrue(r[1]["visual_fallback"])
        self.assertEqual(r[1]["screenshot"]["capture_id"], "c1")


class DaemonTests(unittest.TestCase):
    def setUp(self):
        stop_all()

    def test_01_start_reuse_state(self):
        if os.path.exists(DAEMONLOG):
            os.unlink(DAEMONLOG)
        self.assertEqual(kc("status", "fake")[0], 3)
        rc, out, err = kc("fake", "counter")
        self.assertEqual(rc, 0, err)
        a = j(out)["result"]
        self.assertEqual(a["n"], 1)
        self.assertEqual(log_entries()[-1]["via"], "daemon")
        self.assertEqual(kc("status", "fake")[0], 0)
        rc, out, err = kc("fake", "counter")
        b = j(out)["result"]
        self.assertEqual((b["n"], b["pid"]), (2, a["pid"]))        # state and bridge process remain
        rc, out, err = kc("fake", "peek")
        self.assertEqual(j(out)["result"]["n"], 2)
        starts = [l for l in read(DAEMONLOG).decode().splitlines() if " connected," in l]
        self.assertEqual(len(starts), 1)                            # only one start
        starts_total = [l for l in read(DAEMONLOG).decode().splitlines() if " ready " in l]
        self.assertEqual(len(starts_total), 1)

    def test_02_ids_across_calls(self):
        rc, out, err = kc("fake", "mkid")
        self.assertEqual(j(out)["result"]["id"], "e1")
        rc, out, err = kc("fake", "useid", '{"id":"e1"}')
        self.assertEqual(rc, 0, err)                                # ID valid in the next call
        rc, out, err = kc("fake", "batch", json.dumps([{"tool": "mkid"}, {"tool": "useid", "args": {"id": "e2"}}]))
        self.assertEqual(rc, 0, err)
        self.assertEqual([x["tool"] for x in j(out)], ["mkid", "useid"])
        self.assertEqual(log_entries()[-1]["via"], "daemon")

    def test_03_parallel_clients_one_after_another(self):
        kc("fake", "counter")                                       # start the daemon beforehand
        ps = [subprocess.Popen([sys.executable, KC, "fake", "counter"], stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                               text=True, env=env()) for _ in range(4)]
        res = []
        for p in ps:
            o, e = p.communicate(timeout=60)
            self.assertEqual(p.returncode, 0, e)
            res.append(j(o)["result"])
        self.assertEqual(sorted(r["n"] for r in res), [2, 3, 4, 5])
        self.assertEqual(len({r["pid"] for r in res}), 1)

    def test_04_cold_start_parallel(self):
        ps = [subprocess.Popen([sys.executable, KC, "fake", "counter"], stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                               text=True, env=env()) for _ in range(3)]
        res = []
        for p in ps:
            o, e = p.communicate(timeout=60)
            self.assertEqual(p.returncode, 0, e)
            res.append(j(o)["result"])
        self.assertEqual(sorted(r["n"] for r in res), [1, 2, 3])
        self.assertEqual(len({r["pid"] for r in res}), 1)

    def test_05_socket_permissions(self):
        kc("fake", "counter")
        self.assertEqual(oct(os.stat(RUNDIR).st_mode & 0o777), "0o700")
        self.assertEqual(oct(os.stat(os.path.join(RUNDIR, "fake.sock")).st_mode & 0o777), "0o600")

    def test_06_reconnect_idempotent_is_repeated(self):
        rc, out, err = kc("fake", "counter")
        pid1 = j(out)["result"]["pid"]
        kc("fake", "arm", '{"after":1}')
        rc, out, err = kc("fake", "windows", '{"q":1}')             # kraft read tool: is retried
        self.assertEqual(rc, 0, err)
        r = j(out)["result"]
        self.assertNotEqual(r["pid"], pid1)                         # new bridge
        self.assertEqual(r["args"], {"q": 1})
        self.assertIn("reconnected, retried", log_entries()[-1].get("daemon_note", [""])[0])
        # readOnlyHint from tools/list
        kc("fake", "arm", '{"after":1}')
        rc, out, err = kc("fake", "ro_probe")
        self.assertEqual(rc, 0, err)
        # peek has readOnlyHint
        kc("fake", "arm", '{"after":1}')
        rc, out, err = kc("fake", "peek")
        self.assertEqual(rc, 0, err)
        # tools/list after the bridge died (process is already gone before the request)
        kc("fake", "arm", '{"after":1}')
        kc("fake", "counter")                                       # dies, result unknown, a new session follows
        rc, out, err = kc("fake", "list")
        self.assertEqual(rc, 0, err)
        # screenshot
        kc("fake", "arm", '{"after":1}')
        rc, out, err = kc("fake", "screenshot", '{}', "--out", os.path.join(TMP, "re.png"))
        self.assertEqual(rc, 0, err)

    def test_07_reconnect_non_idempotent_is_unknown(self):
        rc, out, err = kc("fake", "counter")
        pid1 = j(out)["result"]["pid"]
        kc("fake", "arm", '{"after":1}')
        rc, out, err = kc("fake", "counter")                        # not idempotent, was sent
        self.assertEqual(rc, 1)
        self.assertIn("result unknown", err)
        self.assertEqual(out.strip(), "")
        self.assertIn("result unknown", log_entries()[-1]["status"])
        rc, out, err = kc("fake", "counter")                        # next call: new session, counter starts over
        self.assertEqual(rc, 0, err)
        r = j(out)["result"]
        self.assertEqual(r["n"], 1)                                 # the lost call was not retried
        self.assertNotEqual(r["pid"], pid1)
        self.assertEqual(log_entries()[-1]["via"], "daemon")

    def test_08_reconnect_aborts_batch_remainder(self):
        steps = [{"tool": "mkid"}, {"tool": "arm", "args": {"after": 1}}, {"tool": "windows"}, {"tool": "useid", "args": {"id": "e1"}}]
        rc, out, err = kc("fake", "batch", json.dumps(steps))
        self.assertEqual(rc, 1)
        self.assertIn("session re-established", err)
        self.assertEqual([x["tool"] for x in j(out)], ["mkid", "arm"])   # results so far remain

    def test_09_status_and_stop(self):
        kc("fake", "counter")
        rc, out, err = kc("status", "fake")
        self.assertEqual(rc, 0)
        self.assertIn("running", out)
        self.assertIn(os.path.join(RUNDIR, "fake.sock"), out)
        rc, out, err = kc("stop", "fake")
        self.assertEqual(rc, 0)
        t_end = time.time() + 10
        while time.time() < t_end and kc("status", "fake")[0] == 0:
            time.sleep(0.2)
        rc, out, err = kc("status", "fake")
        self.assertEqual(rc, 3)
        self.assertIn("stopped", out)
        self.assertFalse(os.path.exists(os.path.join(RUNDIR, "fake.sock")))
        # new start afterwards: fresh session
        rc, out, err = kc("fake", "counter")
        self.assertEqual(j(out)["result"]["n"], 1)

    def test_10_idle_end(self):
        rd = os.path.join(TMP, "run-idle")
        RUNDIRS.append(rd)
        rc, out, err = kc("fake", "counter", rundir=rd, extra={"KRAFT_DAEMON_IDLE": "2"})
        self.assertEqual(rc, 0, err)
        self.assertEqual(kc("status", "fake", rundir=rd)[0], 0)
        t_end = time.time() + 15
        while time.time() < t_end and kc("status", "fake", rundir=rd)[0] == 0:
            time.sleep(0.5)
        self.assertEqual(kc("status", "fake", rundir=rd)[0], 3)
        self.assertIn("idle 2s, exiting", read(DAEMONLOG).decode())

    def test_11_fallback_to_direct_if_daemon_unusable(self):
        # socket path longer than 108 characters: the daemon cannot bind and exits, the call goes direct.
        rd = os.path.join(TMP, "x" * 110, "run")
        RUNDIRS.append(rd)
        rc, out, err = kc("fake", "counter", rundir=rd)
        self.assertEqual(rc, 0, err)
        self.assertEqual(j(out)["result"]["n"], 1)
        e = log_entries()[-1]
        self.assertEqual(e["via"], "direct")
        self.assertIn("daemon:", e.get("note", ""))

    def test_12_daemon_off_switch(self):
        rc, out, err = kc("fake", "counter", daemon=False)
        self.assertEqual(log_entries()[-1]["via"], "direct")
        self.assertEqual(kc("status", "fake")[0], 3)


class Secrets(unittest.TestCase):
    def check_no_leak(self, secret, *outputs):
        for o in outputs:
            self.assertNotIn(secret, o)
        self.assertNotIn(secret.encode(), all_logs_bytes())
        self.assertNotIn(json.dumps(secret)[1:-1].encode(), all_logs_bytes())

    def test_01_secret_stdin_direct_and_daemon(self):
        stop_all()
        for daemon in (False, True):
            secret = "Sec-%s-%d" % (os.urandom(6).hex(), daemon)
            rc, out, err = kc("fake", "secret_set", "{}", "--secret-stdin", "text", stdin=secret + "\n", daemon=daemon)
            self.assertEqual(rc, 0, err)
            self.assertEqual(j(out)["result"]["len"], len(secret))
            self.check_no_leak(secret, out, err)
            self.assertEqual(log_entries()[-1]["via"], "daemon" if daemon else "direct")
            self.assertTrue(log_entries()[-1]["secret_stdin"])
            if daemon:
                rc, out, err = kc("fake", "peek")
                self.assertEqual(j(out)["result"]["secret_sha256"], hashlib.sha256(secret.encode()).hexdigest())  # arrived
                self.assertEqual(j(out)["result"]["secret_len"], len(secret))
        self.assertTrue(os.path.exists(DAEMONLOG))

    def test_02_secret_echoed_by_agent_is_scrubbed(self):
        stop_all()
        secret = "Echo-%s" % os.urandom(6).hex()
        rc, out, err = kc("fake", "act", '{"action":"set_value"}', "--secret-stdin", "text", stdin=secret)
        self.assertEqual(rc, 0, err)
        self.assertIn("<secret>", out)                              # fake echoes args including the value
        self.check_no_leak(secret, out, err)

    def test_03_batch_secret_field_and_other_field(self):
        secret = "Batch-%s" % os.urandom(6).hex()
        steps = [{"tool": "windows", "args": {"text": "visible-text"}},
                 {"tool": "secret_set", "args": {}, "secret_field": "text"}]
        rc, out, err = kc("fake", "batch", json.dumps(steps), "--secret-stdin", "password", stdin=secret)
        self.assertEqual(rc, 0, err)
        r = j(out)
        self.assertEqual(r[1]["result"]["len"], len(secret))
        self.assertNotIn("password", r[0]["result"]["args"])        # step without secret_field gets nothing
        self.check_no_leak(secret, out, err)
        self.assertNotIn(b"visible-text", read(CALLLOG))         # "text" is redacted in the client log

    def test_04_daemon_log_has_no_arguments(self):
        stop_all()
        kc("fake", "windows", '{"marker":"ZZ-ARG-MARKER-77"}')
        kc("fake", "secret_set", "{}", "--secret-stdin", "text", stdin="again-secret-123")
        log = read(DAEMONLOG).decode()
        self.assertIn("tools/call windows", log)
        self.assertNotIn("ZZ-ARG-MARKER-77", log)
        self.assertNotIn("again-secret-123", log)
        self.assertRegex(log, r"tools/call windows \d+\.\d\ds ok")

    def test_05a_client_log_redacts_any_case_and_the_value(self):
        # field names case-insensitively; the stdin value itself wherever it appears in the arguments
        stop_all()
        secret = "Val-%s" % os.urandom(6).hex()
        args = {"Password": "Case-Hidden-1", "TEXT": "Case-Hidden-2", "within": {"name": "Login " + secret}}
        rc, out, err = kc("fake", "secret_set", json.dumps(args), "--secret-stdin", "pin", stdin=secret, daemon=False)
        self.assertEqual(rc, 0, err)
        log = read(CALLLOG)
        for hidden in ("Case-Hidden-1", "Case-Hidden-2", secret):
            self.assertNotIn(hidden.encode(), log)
        m = load_module()
        m.SECRETS[:] = ["ab", "Long-Secret"]
        self.assertEqual(m.redact({"PassWord": "x", "pin": "ab", "note": "a Long-Secret b", "other": "abc"}),
                         {"PassWord": "<1 chars>", "pin": "<secret>", "note": "a <secret> b", "other": "abc"})

    def test_05_empty_stdin_rejected(self):
        rc, out, err = kc("fake", "secret_set", "{}", "--secret-stdin", "text", stdin="\n", daemon=False)
        self.assertEqual(rc, 2)
        self.assertEqual(kc("fake", "counter", "{}", "--secret-stdin", daemon=False)[0], 2)

    def test_06_server_side_batch_object_single_rpc(self):
        stop_all()
        payload = {"window": {"process": "setup.exe"}, "fast": True, "after_read": "auto",
                   "steps": [{"tool": "act", "args": {"target": "e1", "action": "invoke"}},
                             {"tool": "act", "args": {"target": "e2", "action": "invoke"}}]}
        rc, out, err = kc("fake", "batch", json.dumps(payload), daemon=False)
        self.assertEqual(rc, 0, err)
        r = j(out)
        self.assertIsInstance(r, dict)
        self.assertEqual(r["tool"], "batch")
        self.assertEqual(r["result"]["calls"], 1)   # single RPC to server-side batch tool
        self.assertEqual(len(r["result"]["args"]["steps"]), 2)
        # invalid batch object (missing steps list) still rejected with exit 2
        self.assertEqual(kc("fake", "batch", '{"fast":true}', daemon=False)[0], 2)


class ZCleanup(unittest.TestCase):
    def test_zz_all_test_daemons_stopped(self):
        stop_all()
        r = subprocess.run(["systemctl", "--user", "list-units", "--all", "--plain", "--no-legend", "kraft-call-fake*"],
                           capture_output=True, text=True, env=env())
        self.assertEqual(r.stdout.strip(), "")
        for rd in RUNDIRS:
            self.assertFalse(os.path.exists(os.path.join(rd, "fake.sock")))


def main():
    try:
        res = unittest.main(exit=False, verbosity=2, argv=[sys.argv[0]]).result
    finally:
        stop_all()
        shutil.rmtree(TMP, ignore_errors=True)
    return 0 if res.wasSuccessful() else 1


if __name__ == "__main__":
    sys.exit(main())
