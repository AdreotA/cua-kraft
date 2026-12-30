#!/usr/bin/env python3
"""Stand-in for `kraft.exe bridge` (MCP over stdin/stdout, one JSON line per message). Tests only.

State lives in the process (like the MCP session of the real bridge): counter, IDs, number of calls.
Tools (name: behavior):
  counter           counts up, response {"n","pid"}                       (not idempotent)
  mkid              creates an ID e<N> in this session, {"id"}             (not idempotent)
  useid {id}        isError if the ID does not belong to this session
  peek              {"n","pid","calls","secret_sha256","secret_len"}       (readOnlyHint)
  ro_probe          text JSON                                              (readOnlyHint, not a kraft read tool)
  windows, read, find, wait   text JSON echoing the arguments              (kraft read tools)
  verify            {"ok": args.ok (default true), "failed", "checks"}     (kraft read tool; ok:false is a normal result)
  act               text JSON echoing the arguments                        (not idempotent)
  screenshot        image (PNG) + text JSON
  get_window_state  text + image + text, plus structuredContent
  multi             two images (PNG, JPEG type) + text
  iserr             isError:true with text JSON {"code":"not_allowed"}
  rpcerr            JSON-RPC error -32602
  secret_set {text} stores the SHA-256 of the value, response only {"len"} (never returns the value)
  arm {after}       the after-th tools/call from then on ends the process WITHOUT a response (1 = the next one)
"""
import base64, hashlib, json, os, struct, sys, zlib


def png(w=2, h=2, rgb=(200, 30, 30)):
    raw = b"".join(b"\x00" + bytes(rgb) * w for _ in range(h))

    def chunk(t, d):
        return struct.pack(">I", len(d)) + t + d + struct.pack(">I", zlib.crc32(t + d) & 0xFFFFFFFF)
    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 8, 2, 0, 0, 0))
            + chunk(b"IDAT", zlib.compress(raw)) + chunk(b"IEND", b""))


def b64(b):
    return base64.b64encode(b).decode()


TOOLS = [
    ("counter", "counter (session state)", False), ("mkid", "create ID", False), ("useid", "use ID", False),
    ("peek", "read state", True), ("ro_probe", "read tool with hint", True),
    ("windows", "windows", False), ("read", "read", False), ("find", "find", False), ("wait", "wait", False),
    ("verify", "verify", False), ("act", "act", False), ("screenshot", "image", False), ("get_window_state", "window state", False),
    ("multi", "two images", False), ("iserr", "tool error", False), ("rpcerr", "protocol error", False),
    ("secret_set", "set secret", False), ("arm", "prepare crash", False),
]


class State:
    n = 0
    calls = 0
    ids = set()
    secret = None
    die_in = None


def text(o):
    return {"type": "text", "text": json.dumps(o)}


def call(name, a):
    S = State
    pid = os.getpid()
    if name == "counter":
        S.n += 1
        return {"content": [text({"n": S.n, "pid": pid})]}
    if name == "mkid":
        i = "e%d" % (len(S.ids) + 1)
        S.ids.add(i)
        return {"content": [text({"id": i, "pid": pid})]}
    if name == "useid":
        if a.get("id") in S.ids:
            return {"content": [text({"ok": True, "id": a["id"], "pid": pid})]}
        return {"content": [text({"code": "unknown_id", "error": "ID not in this session"})], "isError": True}
    if name == "peek":
        sec = S.secret
        return {"content": [text({"n": S.n, "pid": pid, "calls": S.calls, "ids": sorted(S.ids),
                                  "secret_sha256": sec[0] if sec else None, "secret_len": sec[1] if sec else None})]}
    if name == "read" and a.get("visual") == "auto":
        return {"content": [
            {"type": "image", "mimeType": "image/jpeg", "data": b64(b"\xff\xd8\xff\xe0fakejpeg\xff\xd9")},
            text({"tool": name, "pid": pid, "visual_fallback": True, "visual_reason": "no_readable_controls",
                  "screenshot": {"capture_id": "c1", "rect": [10, 20, 400, 300], "scale": 1.0, "width": 400, "height": 300}}),
        ]}
    if name == "read" and a.get("note"):
        return {"content": [text({"tool": name, "args": a}), {"type": "text", "text": "cua-kraft: configuration changed but cannot be read"}]}
    if name in ("ro_probe", "windows", "read", "find", "wait", "act", "batch"):
        return {"content": [text({"tool": name, "pid": pid, "calls": S.calls, "args": a})]}
    if name == "verify":
        ok = a.get("ok", True)
        return {"content": [text({"ok": ok, "failed": 0 if ok else 1, "checks": [{"index": 0, "ok": ok}]})]}
    if name == "screenshot":
        fmt = a.get("format") or "jpeg"       # like the real agent: JPEG unless png is requested
        img = ({"type": "image", "mimeType": "image/png", "data": b64(png())} if fmt == "png" else
               {"type": "image", "mimeType": "image/jpeg", "data": b64(b"\xff\xd8\xff\xe0fakejpeg\xff\xd9")})
        return {"content": [img, text({"rect": [0, 0, 2, 2], "width": 2, "height": 2, "scale": 1.0, "pid": pid,
                                       "format": fmt})]}
    if name == "get_window_state":
        return {"content": [text({"window": "window"}),
                            {"type": "image", "mimeType": "image/png", "data": b64(png(3, 3, (10, 120, 10)))},
                            text({"tree": "..."})],
                "structuredContent": {"elements": 3, "pid": pid}}
    if name == "multi":
        return {"content": [{"type": "image", "mimeType": "image/png", "data": b64(png(2, 2, (1, 2, 3)))},
                            {"type": "image", "mimeType": "image/jpeg", "data": b64(b"\xff\xd8\xff\xe0fakejpeg\xff\xd9")},
                            text({"n_images": 2})]}
    if name == "iserr":
        return {"content": [text({"code": "not_allowed", "error": "not allowed"})], "isError": True}
    if name == "secret_set":
        v = a.get("text") or ""
        S.secret = (hashlib.sha256(v.encode()).hexdigest(), len(v))
        return {"content": [text({"len": len(v)})]}
    if name == "arm":
        S.die_in = int(a.get("after", 1))
        return {"content": [text({"armed": S.die_in})]}
    return None


def reply(mid, res=None, err=None):
    m = {"jsonrpc": "2.0", "id": mid}
    m["error" if err else "result"] = err or res
    sys.stdout.write(json.dumps(m) + "\n")
    sys.stdout.flush()


def main():
    for line in sys.stdin:
        try:
            m = json.loads(line)
        except ValueError:
            continue
        mid, method, p = m.get("id"), m.get("method"), m.get("params") or {}
        if mid is None:
            continue
        if method == "initialize":
            reply(mid, {"protocolVersion": "2025-06-18", "capabilities": {"tools": {}},
                        "serverInfo": {"name": "fake-bridge", "version": "0"}})
        elif method == "tools/list":
            reply(mid, {"tools": [dict({"name": n, "description": d, "inputSchema": {"type": "object"}},
                                       **({"annotations": {"readOnlyHint": True}} if ro else {}))
                                  for n, d, ro in TOOLS]})
        elif method == "tools/call":
            State.calls += 1
            if State.die_in is not None:
                State.die_in -= 1
                if State.die_in <= 0:
                    os._exit(3)
            name = p.get("name")
            if name == "rpcerr":
                reply(mid, err={"code": -32602, "message": "invalid arguments (fake)"})
                continue
            res = call(name, p.get("arguments") or {})
            if res is None:
                reply(mid, err={"code": -32601, "message": "unknown tool %s" % name})
            else:
                reply(mid, res)
        else:
            reply(mid, err={"code": -32601, "message": "method"})


if __name__ == "__main__":
    main()
