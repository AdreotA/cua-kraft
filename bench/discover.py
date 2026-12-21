"""Writes the tools/list answer of every server under test to <out>/tools-<name>.json (schema sizes and names)."""
import json
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from mcp_client import Mcp  # noqa: E402
from servers import SERVERS  # noqa: E402

out = sys.argv[1] if len(sys.argv) > 1 else "."
for name, cmd in SERVERS.items():
    try:
        m = Mcp(cmd())
        tools = m.tools()
        raw = json.dumps({"tools": tools}, separators=(",", ":"))
        with open(os.path.join(out, "tools-%s.json" % name), "w", encoding="utf-8") as f:
            json.dump({"server": m.init.get("serverInfo"), "init_s": round(m.init_s, 3), "bytes": len(raw.encode()),
                       "tools": tools}, f, indent=1)
        print(name, m.init.get("serverInfo"), len(tools), "tools", len(raw.encode()), "bytes")
        m.close()
    except Exception as e:  # report and go on with the next server
        print(name, "FAILED", e)
