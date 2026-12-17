#!/usr/bin/env python3
"""Call cua-kraft from a Linux controller (shell access for agents and scripts).

  kraft-call.py <host> list                              tools (kraft and passed-through cua-driver tools)
  kraft-call.py <host> <tool> '<json>' [--out <path>]    one call
  kraft-call.py <host> batch '[{"tool":..,"args":{..},"out":"<path>"}, ...]'   client-side batch (several RPCs, supports out/secret_field)
  kraft-call.py <host> batch '{"window":..,"steps":[{"tool":..,"args":{..}}],"fast":true,"after_read":"auto"}'  server-side batch (one RPC on the machine)
  kraft-call.py serve <host>                             session daemon (normally starts by itself)
  kraft-call.py status|stop <host>                       check daemon (exit code 3 = stopped) / stop it
  kraft-call.py mcp <host>                               stdio MCP bridge (for MCP clients, see kraft-remote.sh)
  kraft-call.py hosts                                    configured hosts and path of hosts.json
  kraft-call.py <host> record-fetch <session|latest|current> [<dir>]   copy a recording (record tool: index.html, steps.md,
                         steps.json, images) via scp to <dir> (default ./kraft-recordings/<session>)
  --secret-stdin <field>  read the value for args[<field>] (or every step with "secret_field") from stdin, e.g.
                         pass show testaccount | kraft-call.py pc1 act '{..."action":"set_value","secret":true}' --secret-stdin text
                         The value never appears in argv, in the log (client and daemon) or in the output (occurrences
                         in the output of 4 or more characters are replaced by <secret>). It only travels via stdin and
                         the Unix socket (mode 600) to the daemon, which never logs arguments.

Hosts: from hosts.json (first existing file): $KRAFT_HOSTS, <folder of this script>/hosts.json,
       ~/.config/cua-kraft/hosts.json. Format and example: examples/hosts.json, CUSTOMIZING.md.
Output: the agent's JSON (per step), exit code 0 ok, 1 isError/runtime error/verify with ok:false, 2 usage error.
        verify is a normal result when a condition is not met ({"ok":false,...}); the client treats it like an error:
        a batch stops there, the step carries "verify_failed":true, exit code 1.
        Agent errors (JSON-RPC error) go unchanged to stderr: "kraft-call: error: {...}".
Log: <log_dir>/kraft-call.jsonl (without texts/values), field "via" = daemon | direct. log_dir from hosts.json,
     default ~/.local/state/cua-kraft.
Tools: windows, read, find, act, menu, wait, verify, batch, close, launch, kill, screenshot (descriptions: kraft-call.py <host> list).
screenshot: desktop image only with desktop:true; without window and without desktop:true the result is bad_args.

Passthrough: names kraft does not know go unchanged to cua-driver (arguments as there), e.g.
  kraft-call.py pc1 get_window_state '{"pid":1234,"window_id":5678}' --out /tmp/w.png
Blocked (default deny list, not_allowed): kill_app, launch_app, clipboard_read, clipboard_write, get_config,
set_config, install_extension, install_ffmpeg. They are missing from list; calling them -> isError code not_allowed. To
start or stop programs: kraft launch (entries from config.json) and kill (only programs it started). Can only be changed
on the machine itself (config.json: passthrough_deny, elevated).
Desktop coordinates (click, double_click, right_click, drag, scroll, move_cursor with scope "desktop" without
capture_id) are always real screen pixels; kraft takes care of that, nothing is scaled implicitly.
Image -> screen conversion for screenshot: sx = rect[0] + ix/scale.

Images: a content part of type "image" (screenshot, get_window_state ...) is saved as a file, never printed as
  base64: with --out <path> (in batch the field "out" per step, overrides --out), otherwise
  /tmp/kraft-<host>-<tool>-<ms>.<jpg|png>. Several images to the same path: the second gets "-2" before the
  extension (a.png, a-2.png, a-3.png). screenshot without "format": taken from the --out extension (.png -> png,
  .jpg/.jpeg -> jpeg); a contradicting "format" is kept and a warning goes to stderr (no conversion). Replacement in the output: {"image_saved":"<path>","mimeType":..,"bytes":n}.
  Result shape: exactly one text part -> "result" is its JSON (as before). Several parts or an image ->
  "result" is a list of the parts in order (text parsed). Remarks of the agent about itself (e.g. a configuration
  file it cannot read) go into "notes" and do not change the shape of "result". structuredContent appears alongside as "structured".

Session and IDs: an MCP session belongs to ONE connection. IDs like e12 are only valid in the session that issued them.
  - batch sends all steps over the same session (IDs stay valid from step to step).
  - Path "daemon" (default): per host a session daemon (systemd --user unit kraft-call-<host>, started on the
    first call) keeps the connection ssh -> bridge open. IDs then stay valid across separate calls as long as
    the daemon runs. They expire when it ends (idle KRAFT_DAEMON_IDLE, default 900 s; stop; crash) or the
    connection is re-established. Unix socket /run/user/<uid>/kraft-call/<host>.sock
    (fallback <run_dir>, default <log_dir>/run; folder 700, socket 600), log <log_dir>/kraft-daemon-<host>.log
    (only method, tool name, duration). Clients are served one after another.
  - If the connection drops, the daemon re-establishes it. Idempotent calls (tools/list, windows, read, find,
    wait, verify, screenshot and tools with annotations.readOnlyHint) are retried once. Anything else that was already
    sent reports "result unknown" (exit code 1) and is NOT retried: check the state first. In a batch, a
    reconnect aborts the remaining steps because their IDs would be invalid.
  - If the daemon is unusable before the request was sent, the call takes the direct path (own session per
    call: IDs only within one batch). Force it with KRAFT_CALL_DAEMON=0.

Environment: KRAFT_CALL_TIMEOUT (s per request, 180), KRAFT_DAEMON_IDLE (s, 900), KRAFT_CALL_DAEMON=0.
Test aids (do not set in production): KRAFT_CALL_BRIDGE="<command>" starts this command as the bridge instead of ssh
  and allows the host "fake" (e.g. python3 vps/fake_bridge.py); KRAFT_CALL_LOGDIR replaces log_dir;
  KRAFT_CALL_RUNDIR replaces the socket folder (the unit name then gets a hash of it).
"""
import base64, hashlib, json, os, select, shlex, signal, socket, subprocess, sys, time

HOST_FILES = [os.environ.get("KRAFT_HOSTS"), os.path.join(os.path.dirname(os.path.realpath(__file__)), "hosts.json"),
              os.path.expanduser("~/.config/cua-kraft/hosts.json")]
DEFAULT_ROOT = r"C:\Tools\cua-kraft"


ROOTS = {}   # host -> program folder on the machine (only hosts configured with "root", for record-fetch)


def load_hosts():
    """Read hosts.json: {"ssh_key": .., "log_dir": .., "run_dir": .., "hosts": {name: {user, address, root|bridge,
    ssh_options}}}. Returns (path, settings, {name: (user, address, bridge command, ssh options)})."""
    for f in HOST_FILES:
        if f and os.path.isfile(f):
            with open(f) as fh:
                cfg = json.load(fh)
            hosts = {}
            for name, h in (cfg.get("hosts") or {}).items():
                if not (isinstance(name, str) and name.replace("-", "").replace("_", "").isalnum()):
                    raise SystemExit("kraft-call: %s: invalid host name %r" % (f, name))
                bridge = h.get("bridge") or "cmd /c %s\\bin\\kraft.exe bridge" % h.get("root", DEFAULT_ROOT)
                if not h.get("bridge"):
                    ROOTS[name] = h.get("root", DEFAULT_ROOT)
                hosts[name] = (h["user"], h["address"], bridge, [os.path.expanduser(o) for o in h.get("ssh_options", [])])
            return f, cfg, hosts
    return None, {}, {}


HOSTS_FILE, SETTINGS, HOSTS = load_hosts()
SSH_KEY = os.path.expanduser(SETTINGS["ssh_key"]) if SETTINGS.get("ssh_key") else None
FAKE_BRIDGE = os.environ.get("KRAFT_CALL_BRIDGE")   # test aid: instead of ssh
FAKE_HOSTS = ("fake",)
LOGDIR = os.environ.get("KRAFT_CALL_LOGDIR") or os.path.expanduser(SETTINGS.get("log_dir") or "~/.local/state/cua-kraft")
LOG = os.path.join(LOGDIR, "kraft-call.jsonl")
TIMEOUT = float(os.environ.get("KRAFT_CALL_TIMEOUT", "180"))
IDLE = float(os.environ.get("KRAFT_DAEMON_IDLE", "900"))
_rt = "/run/user/%d" % os.getuid()
RUNDIR = (os.environ.get("KRAFT_CALL_RUNDIR")
          or (os.path.join(_rt, "kraft-call") if os.path.isdir(_rt)
              else os.path.expanduser(SETTINGS.get("run_dir") or os.path.join(LOGDIR, "run"))))
if os.environ.get("KRAFT_HOSTS") and not os.environ.get("KRAFT_CALL_RUNDIR"):
    # another hosts file may mean another instance under the same host name: never share its session daemon
    RUNDIR += "-" + hashlib.sha1(os.path.realpath(os.environ["KRAFT_HOSTS"]).encode()).hexdigest()[:8]
LOST = -32099      # daemon: connection lost during the call, result unknown
UNAVAIL = -32098   # daemon: connection cannot be restored, daemon exits
RESET = -32097     # daemon: session was re-established, the client's IDs are invalid
IDEMPOTENT_TOOLS = ("windows", "read", "find", "wait", "verify", "screenshot")
REDACT_KEYS = ("text", "value", "password", "passwort", "kennwort", "secret")
SECRETS = []       # secrets of this process, only for scrub()


def known_host(h):
    return h in HOSTS or (bool(FAKE_BRIDGE) and h in FAKE_HOSTS)


def sock_path(host):
    return os.path.join(RUNDIR, host + ".sock")


def scrub(s):
    for sec in SECRETS:
        if len(sec) >= 4:
            s = s.replace(sec, "<secret>").replace(json.dumps(sec)[1:-1], "<secret>")
    return s


def redact(o):
    """Arguments for the client log: known field names (any case) only as their length, and the --secret-stdin
    value itself wherever it appears (whole value or, from 4 characters on, inside a longer text)."""
    if isinstance(o, dict):
        return {k: ("<%d chars>" % len(v) if str(k).lower() in REDACT_KEYS and isinstance(v, str) else redact(v))
                for k, v in o.items()}
    if isinstance(o, list):
        return [redact(x) for x in o]
    if isinstance(o, str):
        return "<secret>" if o in SECRETS else scrub(o)
    return o


class Unavailable(Exception):
    """Daemon path unusable before a request reached the bridge: take the direct path."""


class Lost(Exception):
    """Connection to the bridge lost. sent: the request was (possibly) already sent."""
    def __init__(self, msg, sent):
        Exception.__init__(self, msg)
        self.sent = sent


# ---------------------------------------------------------------- bridge process (ssh -> kraft.exe bridge)

def bridge_argv(host):
    if FAKE_BRIDGE:
        return shlex.split(FAKE_BRIDGE)
    usr, ip, cmd, extra = HOSTS[host]
    key = ["-i", SSH_KEY, "-o", "IdentitiesOnly=yes"] if SSH_KEY else []
    return ["ssh"] + key + ["-o", "BatchMode=yes",
            "-o", "ConnectTimeout=20", "-o", "ServerAliveInterval=30", "-o", "ServerAliveCountMax=4",
            "-o", "ControlMaster=auto", "-o", "ControlPath=" + os.path.expanduser("~/.ssh/cm-kraft-" + host),
            "-o", "ControlPersist=10m", "-o", "LogLevel=ERROR"] + extra + ["-T", "%s@%s" % (usr, ip), cmd]


class Bridge:
    """MCP line protocol over stdin/stdout of the bridge process; responses with a deadline (select)."""

    def __init__(self, host, dl, stderr=None):
        self.p = subprocess.Popen(bridge_argv(host), stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=stderr, bufsize=0)
        self.buf, self.nid = b"", 0
        try:
            self.rpc("initialize", {"protocolVersion": "2025-06-18", "capabilities": {},
                                    "clientInfo": {"name": "kraft-call", "version": "2"}}, dl)
            self._write({"jsonrpc": "2.0", "method": "notifications/initialized"})
        except BaseException:
            self.close()
            raise

    def _write(self, msg):
        try:
            self.p.stdin.write((json.dumps(msg) + "\n").encode())
        except OSError as e:
            raise Lost("bridge unreachable: %s" % e, False)

    def alive(self):
        return self.p.poll() is None

    def _readline(self, dl):
        fd = self.p.stdout.fileno()
        while b"\n" not in self.buf:
            rest = dl - time.time()
            if rest <= 0:
                raise TimeoutError
            r, _, _ = select.select([fd], [], [], rest)
            if r:
                chunk = os.read(fd, 1 << 20)
                if not chunk:
                    raise Lost("bridge exited", True)
                self.buf += chunk
        line, self.buf = self.buf.split(b"\n", 1)
        return line

    def rpc(self, method, params, dl):
        """Raw JSON-RPC response. Lost (with sent), TimeoutError."""
        self.nid += 1
        mid = self.nid
        self._write({"jsonrpc": "2.0", "id": mid, "method": method, "params": params})
        while True:
            line = self._readline(dl)
            try:
                r = json.loads(line)
            except ValueError:
                continue
            if isinstance(r, dict) and r.get("id") == mid:
                return r
            # discard notifications and responses to expired requests

    def close(self):
        try:
            self.p.stdin.close()
            self.p.wait(timeout=5)
        except Exception:
            self.p.kill()
            try:
                self.p.wait(timeout=5)
            except Exception:
                pass


# ---------------------------------------------------------------- transport: direct

class Direct:
    via = "direct"

    def __init__(self, host):
        self.host = host
        self.notes = []
        try:
            self.b = Bridge(host, time.time() + TIMEOUT)
        except Lost as e:
            raise SystemExit("kraft-call: connection closed (agent/bridge): %s" % e)
        except TimeoutError:
            raise SystemExit("kraft-call: Timeout")
        except OSError as e:
            raise SystemExit("kraft-call: cannot start bridge: %s" % e)

    def rpc(self, method, params):
        try:
            r = self.b.rpc(method, params, time.time() + TIMEOUT)
        except Lost as e:
            raise SystemExit("kraft-call: connection closed (agent/bridge)%s" %
                             (", result unknown" if e.sent and method == "tools/call" else ""))
        except TimeoutError:
            raise SystemExit("kraft-call: Timeout")
        if "error" in r:
            raise SystemExit("kraft-call: error: " + json.dumps(r["error"], ensure_ascii=False))
        return r["result"]

    def close(self):
        self.b.close()


# ---------------------------------------------------------------- transport: daemon (client side)

class ViaDaemon:
    via = "daemon"

    def __init__(self, host):
        self.host, self.nid, self.sent, self.done, self.epoch = host, 0, False, 0, None
        self.notes = []
        self.s = self._connect(host)
        self.f = self.s.makefile("rwb")

    def _connect(self, host):
        path = sock_path(host)
        s = _try_connect(path)
        if s:
            return s
        start_daemon(host)
        # The daemon creates the socket only after a successful MCP handshake.
        t_end = time.time() + min(TIMEOUT, 45)
        while time.time() < t_end:
            s = _try_connect(path)
            if s:
                return s
            if not _unit_active(host):
                time.sleep(0.3)
                s = _try_connect(path)
                if s:
                    return s
                raise Unavailable("daemon not started")
            time.sleep(0.1)
        raise Unavailable("daemon not ready")

    def rpc(self, method, params):
        self.nid += 1
        dl = time.time() + TIMEOUT
        msg = {"id": self.nid, "method": method, "params": params, "deadline": dl}
        if self.epoch is not None:
            msg["epoch"] = self.epoch
        log = os.path.join(LOGDIR, "kraft-daemon-%s.log" % self.host)
        try:
            self.s.settimeout(TIMEOUT + 5)
            self.f.write((json.dumps(msg) + "\n").encode())
            self.f.flush()
            # The first response line ("queued") means the daemon accepted the request. Until then the direct
            # path may still run it (e.g. the daemon just exited).
            line = self.f.readline()
        except TimeoutError:
            raise SystemExit("kraft-call: Timeout")
        except OSError as e:
            if not self.sent and not self.done:
                raise Unavailable("Socket: %s" % e)
            raise SystemExit("kraft-call: daemon connection broken (%s)" % e)
        if not line:
            if not self.sent and not self.done:
                raise Unavailable("daemon closed the connection")
            raise SystemExit("kraft-call: daemon exited, result unknown (see %s)" % log)
        r = json.loads(line)
        if r.get("queued"):
            self.sent = True
            try:
                self.s.settimeout(max(dl - time.time(), 1) + 10)
                line = self.f.readline()
            except TimeoutError:
                raise SystemExit("kraft-call: Timeout")
            except OSError as e:
                raise SystemExit("kraft-call: daemon connection broken, result unknown (%s)" % e)
            if not line:
                raise SystemExit("kraft-call: daemon exited, result unknown (see %s)" % log)
            r = json.loads(line)
        if r.get("note"):
            self.notes.append(r["note"])
        if "error" in r:
            err = r["error"]
            code = err.get("code")
            if code == UNAVAIL and not err.get("sent") and not self.done:
                raise Unavailable(err.get("message"))
            if code == "timeout":
                raise SystemExit("kraft-call: Timeout")
            if code == LOST:
                raise SystemExit("kraft-call: result unknown: %s" % err.get("message"))
            if code == RESET:
                raise SystemExit("kraft-call: session re-established: %s" % err.get("message"))
            raise SystemExit("kraft-call: %s" % err.get("message"))
        self.epoch = r.get("epoch", self.epoch)
        self.done += 1
        self.sent = False
        if "agent_error" in r:
            raise SystemExit("kraft-call: error: " + json.dumps(r["agent_error"], ensure_ascii=False))
        return r["result"]

    def close(self):
        try:
            self.f.close()
            self.s.close()
        except Exception:
            pass


def _try_connect(path):
    if not os.path.exists(path):
        return None
    s = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
    try:
        s.connect(path)
        return s
    except OSError:
        s.close()
        return None


def _unit(host):
    u = "kraft-call-" + host
    if os.environ.get("KRAFT_CALL_RUNDIR") or os.environ.get("KRAFT_HOSTS"):   # own unit name per socket folder
        u += "-" + hashlib.sha1(RUNDIR.encode()).hexdigest()[:8]
    return u


def _sysenv():
    env = dict(os.environ)
    env.setdefault("XDG_RUNTIME_DIR", "/run/user/%d" % os.getuid())
    return env


def _unit_active(host):
    try:
        r = subprocess.run(["systemctl", "--user", "is-active", "--quiet", _unit(host)],
                           stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, env=_sysenv(), timeout=10)
    except Exception:
        return False
    return r.returncode == 0


def start_daemon(host):
    # Own transient user unit so the daemon does not depend on the calling process (gateway, agent session).
    # If the unit is already running (started by a parallel call), systemd-run fails harmlessly.
    cmd = ["systemd-run", "--user", "--collect", "--quiet", "--unit", _unit(host),
           "--description", "kraft-call session daemon " + host, "-p", "RuntimeMaxSec=1d",
           "--setenv=KRAFT_DAEMON_IDLE=%s" % IDLE, "--setenv=KRAFT_CALL_TIMEOUT=%s" % TIMEOUT]
    for k in ("KRAFT_CALL_BRIDGE", "KRAFT_CALL_LOGDIR", "KRAFT_CALL_RUNDIR", "KRAFT_HOSTS"):
        if os.environ.get(k):
            cmd.append("--setenv=%s=%s" % (k, os.environ[k]))
    cmd += [sys.executable, os.path.abspath(__file__), "serve", host]
    try:
        subprocess.run(cmd, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=15, env=_sysenv())
    except Exception:
        pass


# ---------------------------------------------------------------- daemon (server side)

class _Stop(BaseException):
    pass


class Daemon:
    def __init__(self, host):
        self.host = host
        os.makedirs(LOGDIR, exist_ok=True)
        self.logf = open(os.path.join(LOGDIR, "kraft-daemon-%s.log" % host), "a", buffering=1)
        self.b = None
        self.epoch = 0
        self.readonly = set()
        self.used = False

    def log(self, msg):
        self.logf.write("%s pid=%d %s\n" % (time.strftime("%Y-%m-%dT%H:%M:%S%z"), os.getpid(), msg))

    # -- bridge connection
    def connect(self):
        self.close_bridge()
        dl = time.time() + 60
        self.b = Bridge(self.host, dl, stderr=self.logf)
        r = self.b.rpc("tools/list", {}, dl)
        tools = (r.get("result") or {}).get("tools") or []
        self.readonly = {t["name"] for t in tools if (t.get("annotations") or {}).get("readOnlyHint")}
        self.epoch += 1
        self.log("connected, %d tools, session %d, bridge pid=%d" % (len(tools), self.epoch, self.b.p.pid))

    def close_bridge(self):
        if self.b:
            self.b.close()
            self.b = None

    def alive(self):
        return self.b is not None and self.b.alive()

    def handle(self, req):
        method, params = req.get("method"), req.get("params") or {}
        dl = min(float(req.get("deadline") or 0) or time.time() + TIMEOUT, time.time() + 3600)
        if dl <= time.time():
            return {"error": {"code": "timeout"}}
        name = params.get("name", "") if method == "tools/call" else ""
        idempotent = method == "tools/list" or (method == "tools/call" and (name in IDEMPOTENT_TOOLS or name in self.readonly))
        want = req.get("epoch")
        note, sent = None, False
        for attempt in (1, 2):
            try:
                if not self.alive():
                    raise Lost("bridge not active", False)
                if want is not None and want != self.epoch:
                    return {"error": {"code": RESET, "daemon": True,
                                      "message": "connection to the agent was lost, session re-established; IDs from earlier steps are invalid"}}
                r = self.b.rpc(method, params, dl)
                out = {"result": r["result"]} if "result" in r else {"agent_error": r.get("error")}
                out["epoch"] = self.epoch
                if note:
                    out["note"] = note
                return out
            except TimeoutError:
                # The response may arrive later and is then discarded (id no longer matches).
                self.log("timeout %s %s" % (method, name))
                return {"error": {"code": "timeout"}}
            except (Lost, OSError) as e:
                sent = getattr(e, "sent", True)
                self.log("connection lost (%s, sent=%s), reconnecting" % (type(e).__name__, sent))
                if attempt == 2:
                    break
                try:
                    self.connect()
                except Exception as e2:
                    self.log("reconnect failed: %s" % type(e2).__name__)
                    return {"error": {"code": UNAVAIL, "sent": sent, "message": "reconnect failed"}, "_exit": True}
                note = "reconnected" + (", retried" if sent else "")
                if sent and not idempotent:
                    return {"error": {"code": LOST, "message":
                            "connection broke during the call; session re-established (IDs invalid). Do not retry blindly"}}
        if sent and not idempotent:
            return {"error": {"code": LOST, "message": "connection lost again, result unknown; daemon exits"}, "_exit": True}
        return {"error": {"code": UNAVAIL, "sent": sent, "message": "connection lost again"}, "_exit": True}

    def serve(self):
        os.makedirs(RUNDIR, mode=0o700, exist_ok=True)
        os.chmod(RUNDIR, 0o700)
        path = sock_path(self.host)
        if _try_connect(path):
            self.log("another daemon active, exiting")
            return 0
        try:
            self.connect()
        except BaseException as e:
            self.log("start failed: %s" % type(e).__name__)
            self.close_bridge()
            return 1
        if os.path.exists(path):
            os.unlink(path)
        srv = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
        try:
            old = os.umask(0o177)
            try:
                srv.bind(path)
            finally:
                os.umask(old)
        except OSError as e:
            self.log("cannot create socket %s: %s" % (path, e))
            srv.close()
            self.close_bridge()
            return 1
        srv.listen(16)
        ino = os.stat(path).st_ino

        def on_term(*a):
            raise _Stop()
        signal.signal(signal.SIGTERM, on_term)
        self.log("ready %s (idle %ds)" % (path, IDLE))
        last = time.time()
        exiting = False
        try:
            while not exiting:
                rest = last + IDLE - time.time()
                if rest <= 0:
                    self.log("idle %ds, exiting" % IDLE)
                    break
                srv.settimeout(min(rest, 5))
                try:
                    c, _ = srv.accept()
                except socket.timeout:
                    try:
                        if os.stat(path).st_ino != ino:
                            self.log("socket replaced, exiting")
                            break
                    except FileNotFoundError:
                        self.log("socket removed, exiting")
                        break
                    continue
                self.used = False
                try:
                    exiting = self.client(c)
                except Exception as e:
                    self.log("error in client: %s" % type(e).__name__)
                    exiting = False
                if self.used:  # plain connection probes (status) do not count as activity
                    last = time.time()
        except _Stop:
            self.log("SIGTERM, exiting")
        finally:
            try:
                if os.stat(path).st_ino == ino:
                    os.unlink(path)
            except OSError:
                pass
            srv.close()
            self.close_bridge()
            self.log("stopped")
        return 0

    def client(self, c):
        """Serves one client until the connection ends. Returns True = daemon should exit."""
        c.settimeout(TIMEOUT + 30)
        f = c.makefile("rwb")
        try:
            while True:
                try:
                    line = f.readline()
                except OSError:
                    return False
                if not line:
                    return False
                try:
                    req = json.loads(line)
                    if float(req.get("deadline") or 0) and float(req["deadline"]) <= time.time():
                        self.log("expired request discarded")
                        return False
                    f.write(b'{"queued":true}\n')
                    f.flush()
                except (ValueError, OSError) as e:
                    self.log("client error: %s" % type(e).__name__)
                    return False
                self.used = True
                t1 = time.time()
                r = self.handle(req)
                exit_ = r.pop("_exit", False)
                p = req.get("params") or {}
                res = "ok"
                if "error" in r:
                    res = "error:%s" % r["error"].get("code")
                elif "agent_error" in r:
                    res = "agent_error"
                elif (r.get("result") or {}).get("isError"):
                    res = "isError"
                # Only method, tool name and duration; never arguments or results.
                self.log("%s %s %.2fs %s" % (req.get("method"), p.get("name", "") if req.get("method") == "tools/call" else "",
                                             time.time() - t1, res))
                r["id"] = req.get("id")
                try:
                    f.write((json.dumps(r) + "\n").encode())
                    f.flush()
                except OSError:
                    return exit_
                if exit_:
                    return True
        finally:
            try:
                f.close()
                c.close()
            except OSError:
                pass


# ---------------------------------------------------------------- call

def parse_text(txt):
    try:
        return json.loads(txt)
    except ValueError:
        return txt


class Images:
    """Assigns file names: first use of a path exactly, further ones with -2, -3 before the extension."""

    def __init__(self):
        self.used = {}

    def alloc(self, path):
        n = self.used[path] = self.used.get(path, 0) + 1
        if n == 1:
            return path
        base, ext = os.path.splitext(path)
        return "%s-%d%s" % (base, n, ext)


def save_image(part, host, tool, out, imgs):
    mime = part.get("mimeType") or "image/png"
    try:
        data = base64.b64decode(part.get("data") or "", validate=True)
    except ValueError:
        return {"image_error": "invalid base64", "mimeType": mime}
    if out:
        path = imgs.alloc(out)
    else:
        ext = {"image/jpeg": "jpg", "image/jpg": "jpg", "image/png": "png"}.get(mime, mime.split("/")[-1] or "bin")
        path = imgs.alloc("/tmp/kraft-%s-%s-%d.%s" % (host, tool, int(time.time() * 1000), ext))
    d = os.path.dirname(path)
    if d:
        os.makedirs(d, exist_ok=True)
    fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
    with os.fdopen(fd, "wb") as f:
        f.write(data)
    return {"image_saved": path, "mimeType": mime, "bytes": len(data)}


def shape(r, host, tool, out, imgs):
    parts = r.get("content") or []
    res = {"tool": tool, "isError": bool(r.get("isError"))}
    # Remarks of the agent ("cua-kraft: configuration changed but cannot be read ...") come as an extra text part: they
    # go into "notes", so that "result" keeps the shape the tool always has
    if len(parts) > 1 and parts[0].get("type") == "text":
        notes = [p["text"] for p in parts[1:] if p.get("type") == "text" and (p.get("text") or "").startswith("cua-kraft: ")]
        if notes:
            parts = [parts[0]] + [p for p in parts[1:] if not (p.get("type") == "text" and p.get("text") in notes)]
            res["notes"] = notes
    if not parts:
        res["result"] = ""
    elif len(parts) == 1 and parts[0].get("type") == "text":
        res["result"] = parse_text(parts[0].get("text", ""))
    else:
        lst = []
        for p in parts:
            if p.get("type") == "text":
                lst.append(parse_text(p.get("text", "")))
            elif p.get("type") == "image":
                lst.append(save_image(p, host, tool, out, imgs))
            else:
                lst.append(p)
        res["result"] = lst
    if r.get("structuredContent") is not None:
        res["structured"] = r["structuredContent"]
    return res


def format_for_out(path):
    """Image format implied by the file extension, or None."""
    return {".png": "png", ".jpg": "jpeg", ".jpeg": "jpeg"}.get(os.path.splitext(path or "")[1].lower())


def execute(conn, host, tool, args, out, secret, secret_field, results):
    """Runs the call, appends results to results. Returns (rc, status, output)."""
    if tool == "list":
        tools = conn.rpc("tools/list", {})["tools"]
        return 0, "ok", json.dumps([{"name": t["name"], "description": t.get("description", "")} for t in tools],
                                   indent=1, ensure_ascii=False)
    client_batch = tool == "batch" and isinstance(args, list)
    steps = args if client_batch else [{"tool": tool, "args": args}]
    imgs = Images()
    status, rc = "ok", 0
    for st in steps:
        a = dict(st.get("args") or {})
        if secret is not None and (not client_batch or st.get("secret_field")):
            a[st.get("secret_field") or secret_field] = secret
            a["secret"] = True
        opath = st.get("out") or out
        want = format_for_out(opath)
        if st["tool"] == "screenshot" and want:
            if "format" not in a:
                a["format"] = want          # the agent defaults to JPEG: do not write JPEG bytes into a .png file
            elif str(a["format"]).lower() != want:
                print("kraft-call: warning: format %s does not match the extension of %s (no conversion)"
                      % (a["format"], opath), file=sys.stderr)
        t1 = time.time()
        r = conn.rpc("tools/call", {"name": st["tool"], "arguments": a})
        res = shape(r, host, st["tool"], opath, imgs)
        res["sec"] = round(time.time() - t1, 2)
        for p in res["result"] if isinstance(res["result"], list) else []:
            if isinstance(p, dict) and p.get("screen_stale_possible"):   # also seen when the output is thrown away
                print("kraft-call: warning: the desktop image may be old: %s" % p.get("hint", ""), file=sys.stderr)
        results.append(res)
        if res["isError"]:
            status, rc = "isError:" + st["tool"], 1
            break
        if st["tool"] == "verify" and isinstance(res["result"], dict) and res["result"].get("ok") is False:
            # a verify that does not hold is a normal agent result, but for a script it ends the run like an error
            res["verify_failed"] = True
            status, rc = "verify_failed", 1
            break
    return rc, status, None


def render(tool, results, is_list=False):
    return json.dumps(results[0] if not is_list and results else results, indent=1, ensure_ascii=False)


def control(cmd, host):
    path = sock_path(host)
    if cmd == "status":
        s = _try_connect(path)
        if s:
            s.close()
        print("%s: %s (%s, unit %s %s)" % (host, "running" if s else "stopped", path, _unit(host),
                                           "active" if _unit_active(host) else "inactive"))
        return 0 if s else 3
    subprocess.run(["systemctl", "--user", "stop", _unit(host)], stderr=subprocess.DEVNULL, env=_sysenv())
    return 0


def pop_opt(argv, flag):
    if flag not in argv:
        return argv, None, None
    i = argv.index(flag)
    if i + 1 >= len(argv):
        return argv, None, "kraft-call: %s needs a value" % flag
    return argv[:i] + argv[i + 2:], argv[i + 1], None


def no_host(h):
    if not HOSTS_FILE:
        print("kraft-call: no hosts.json found (%s); template examples/hosts.json"
              % ", ".join(f for f in HOST_FILES if f), file=sys.stderr)
    else:
        print("kraft-call: unknown host %s (%s: %s)" % (h, HOSTS_FILE, ", ".join(HOSTS)), file=sys.stderr)
    return 2


SESSION_RE = __import__("re").compile(r"^\d{8}-\d{6}(-[a-z0-9-]{1,40})?$")


def scp_argv(host, session, dest):
    """scp command that copies <root>\\recordings\\<session> of the host into dest (same ssh options as the bridge)."""
    usr, ip, _, extra = HOSTS[host]
    root = ROOTS[host].replace("\\", "/").rstrip("/")
    key = ["-i", SSH_KEY, "-o", "IdentitiesOnly=yes"] if SSH_KEY else []
    return (["scp", "-r", "-q"] + key + ["-o", "BatchMode=yes", "-o", "ConnectTimeout=20", "-o", "LogLevel=ERROR"] + extra
            + ["%s@%s:%s/recordings/%s" % (usr, ip, root, session), dest])


def record_fetch(host, argv):
    """kraft-call.py <host> record-fetch <session|latest|current> [<dir>]"""
    if not argv:
        print("kraft-call: record-fetch <session|latest|current> [<dir>]", file=sys.stderr)
        return 2
    session = argv[0]
    if host not in ROOTS:
        print("kraft-call: record-fetch needs a host with \"root\" in hosts.json (not a custom bridge)", file=sys.stderr)
        return 2
    if session in ("latest", "current"):
        r = subprocess.run([sys.executable, os.path.realpath(__file__), host, "record", '{"action":"list"}'],
                           capture_output=True, text=True)
        try:
            listing = json.loads(r.stdout)
            if isinstance(listing.get("result"), dict):
                listing = listing["result"]
            sessions = listing.get("sessions") or []
            session = (listing.get("recording") if argv[0] == "current" else None) or (sessions[0]["session"] if sessions else None)
        except (ValueError, KeyError, IndexError, AttributeError):
            session = None
        if not session:
            print("kraft-call: no recording found on %s%s" % (host, (": " + r.stderr.strip()) if r.stderr.strip() else ""), file=sys.stderr)
            return 1
    if not SESSION_RE.match(session):
        print("kraft-call: invalid session name %r (expected e.g. 20261213-104200-label)" % session, file=sys.stderr)
        return 2
    base = argv[1] if len(argv) > 1 else os.path.join(os.getcwd(), "kraft-recordings")
    dest = os.path.join(base, session)
    if os.path.exists(dest):
        print("kraft-call: %s already exists" % dest, file=sys.stderr)
        return 2
    os.makedirs(base, exist_ok=True)
    r = subprocess.run(scp_argv(host, session, dest), capture_output=True, text=True)
    if r.returncode != 0 or not os.path.isfile(os.path.join(dest, "index.html")):
        print("kraft-call: scp failed (%d): %s" % (r.returncode, r.stderr.strip()), file=sys.stderr)
        return 1
    steps = 0
    try:
        with open(os.path.join(dest, "steps.json"), encoding="utf-8") as f:
            steps = len(json.load(f).get("steps") or [])
    except (OSError, ValueError):
        pass
    images = len([x for x in os.listdir(dest) if x.endswith(".jpg")])
    print(json.dumps({"session": session, "dir": dest, "report": os.path.join(dest, "index.html"),
                      "markdown": os.path.join(dest, "steps.md"), "steps": steps, "images": images}, indent=1, ensure_ascii=False))
    return 0


def mcp(host):
    """stdio MCP bridge: ssh -> kraft.exe bridge, stdin/stdout passed through, stderr to the log."""
    os.makedirs(LOGDIR, exist_ok=True)
    fd = os.open(os.path.join(LOGDIR, "kraft-remote-%s.log" % host), os.O_WRONLY | os.O_CREAT | os.O_APPEND, 0o600)
    os.dup2(fd, 2)
    argv = bridge_argv(host)
    os.execvp(argv[0], argv)


def main(argv):
    if argv[:1] == ["hosts"]:
        print(json.dumps({"file": HOSTS_FILE, "hosts": {k: {"user": v[0], "address": v[1], "bridge": v[2]} for k, v in HOSTS.items()}},
                         ensure_ascii=False, indent=1))
        return 0 if HOSTS_FILE else 2
    if len(argv) >= 2 and argv[0] in ("serve", "status", "stop", "mcp"):
        if not known_host(argv[1]):
            return no_host(argv[1])
        if argv[0] == "mcp":
            return mcp(argv[1])
        return Daemon(argv[1]).serve() if argv[0] == "serve" else control(argv[0], argv[1])
    if len(argv) < 2 or argv[0] in ("-h", "--help"):
        print(__doc__)
        return 0 if argv and argv[0] in ("-h", "--help") else 2
    argv, secret_field, err = pop_opt(argv, "--secret-stdin")
    if not err:
        argv, out, err = pop_opt(argv, "--out")
    if err:
        print(err, file=sys.stderr)
        return 2
    if len(argv) < 2:
        print(__doc__, file=sys.stderr)
        return 2
    host, tool = argv[0], argv[1]
    if not known_host(host):
        return no_host(host)
    if tool == "record-fetch":
        return record_fetch(host, argv[2:])
    try:
        args = json.loads(argv[2]) if len(argv) > 2 else {}
    except ValueError as e:
        print("kraft-call: unreadable JSON: %s" % e, file=sys.stderr)
        return 2
    if tool == "batch":
        ok_list = isinstance(args, list) and all(isinstance(s, dict) and s.get("tool") for s in args)
        ok_obj = isinstance(args, dict) and isinstance(args.get("steps"), list)
        if not (ok_list or ok_obj):
            print('kraft-call: batch expects a list of {"tool":..,"args":{..}} or {"steps":[...], ...}', file=sys.stderr)
            return 2
    elif not isinstance(args, dict):
        print("kraft-call: arguments must be a JSON object", file=sys.stderr)
        return 2
    secret = None
    if secret_field:
        secret = sys.stdin.read().rstrip("\r\n")
        if not secret:
            print("kraft-call: stdin empty", file=sys.stderr)
            return 2
        SECRETS.append(secret)
    t0 = time.time()
    status, rc, via, note = "ok", 0, "direct", None
    conn, results = None, []
    try:
        if os.environ.get("KRAFT_CALL_DAEMON", "1") != "0":
            try:
                conn = ViaDaemon(host)
                via = "daemon"
                rc, status, text = execute(conn, host, tool, args, out, secret, secret_field, results)
            except Unavailable as e:
                note = "daemon: %s" % e
                if conn:
                    conn.close()
                conn, results = None, []
        if conn is None:
            via = "direct"
            conn = Direct(host)
            rc, status, text = execute(conn, host, tool, args, out, secret, secret_field, results)
        print(scrub(text if text is not None else render(tool, results, is_list=(tool == "batch" and isinstance(args, list)))))
        return rc
    except SystemExit as e:
        status, rc = scrub(str(e)), 1
        if results:   # do not lose the steps so far (IDs, files)
            print(scrub(render(tool, results, is_list=(tool == "batch" and isinstance(args, list)))))
        print(status, file=sys.stderr)
        return 1
    finally:
        if conn:
            conn.close()
        entry = {"ts": time.strftime("%Y-%m-%dT%H:%M:%S%z"), "host": host, "tool": tool,
                 "args": redact(args), "secret_stdin": bool(secret_field), "status": scrub(status),
                 "sec": round(time.time() - t0, 2), "via": via}
        if note:
            entry["note"] = note
        if conn is not None and conn.notes:
            entry["daemon_note"] = conn.notes
        # the call itself is done: a log that cannot be written must not turn its result into a failure
        try:
            os.makedirs(os.path.dirname(LOG), exist_ok=True)
            with open(LOG, "a") as f:
                f.write(scrub(json.dumps(entry, ensure_ascii=False)) + "\n")
        except OSError as e:
            print("kraft-call: log not written (%s): %s" % (LOG, e), file=sys.stderr)


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
