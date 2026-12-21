"""Minimal MCP client over stdio (newline-delimited JSON-RPC), the same for every server under test."""
import json
import queue
import subprocess
import threading
import time


class McpError(Exception):
    pass


class Mcp:
    def __init__(self, cmd, env=None, cwd=None):
        self.cmd = cmd
        self.p = subprocess.Popen(cmd, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                                  env=env, cwd=cwd)
        self.q = queue.Queue()
        self.stderr = []
        self.id = 0
        threading.Thread(target=self._read, daemon=True).start()
        threading.Thread(target=self._drain, daemon=True).start()
        t = time.perf_counter()
        self.init = self.request("initialize", {"protocolVersion": "2025-06-18", "capabilities": {},
                                                "clientInfo": {"name": "kraft-bench", "version": "1"}}, 60)
        self.init_s = time.perf_counter() - t
        self.notify("notifications/initialized")

    def _read(self):
        for line in self.p.stdout:
            try:
                self.q.put(json.loads(line))
            except ValueError:
                pass
        self.q.put(None)

    def _drain(self):
        for line in self.p.stderr:
            if len(self.stderr) < 200:
                self.stderr.append(line.decode("utf-8", "replace").rstrip())

    def _send(self, msg):
        self.p.stdin.write((json.dumps(msg) + "\n").encode("utf-8"))
        self.p.stdin.flush()

    def notify(self, method, params=None):
        self._send({"jsonrpc": "2.0", "method": method, **({"params": params} if params else {})})

    def request(self, method, params, timeout=120):
        self.id += 1
        rid = self.id
        self._send({"jsonrpc": "2.0", "id": rid, "method": method, "params": params})
        end = time.perf_counter() + timeout
        while True:
            left = end - time.perf_counter()
            if left <= 0:
                raise McpError("%s: no answer within %d s" % (method, timeout))
            try:
                msg = self.q.get(timeout=left)
            except queue.Empty:
                continue
            if msg is None:
                raise McpError("%s: server exited (%s)" % (method, " | ".join(self.stderr[-3:])))
            if msg.get("id") == rid and "method" not in msg:
                if "error" in msg:
                    raise McpError("%s: %s" % (method, msg["error"]))
                return msg["result"]

    def tools(self):
        return self.request("tools/list", {})["tools"]

    def call(self, name, args=None, timeout=120):
        """Returns (seconds, is_error, text, structured content)."""
        t = time.perf_counter()
        r = self.request("tools/call", {"name": name, "arguments": args or {}}, timeout)
        s = time.perf_counter() - t
        text = "\n".join(c.get("text", "") for c in r.get("content") or [] if c.get("type") == "text")
        return s, bool(r.get("isError")), text, r.get("structuredContent")

    def close(self, timeout=10):
        try:
            self.p.stdin.close()
            self.p.wait(timeout)
        except Exception:
            self.p.kill()
