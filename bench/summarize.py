"""Markdown table from results.jsonl: per task and tool the successful runs, median and range of their times.

  python summarize.py out/results.jsonl
"""
import json
import statistics
import sys
from collections import OrderedDict

ORDER = ["cua-kraft", "agent-desktop", "cua-driver"]


def main(path):
    head, runs = {}, OrderedDict()
    for line in open(path, encoding="utf-8"):
        r = json.loads(line)
        if "task" not in r:
            head[r["tool"]] = r
            continue
        runs.setdefault(r["task"], {}).setdefault(r["tool"], []).append(r)
    tools = [t for t in ORDER if t in head]
    print("| Task | " + " | ".join("%s %s" % (t, head[t]["server"].get("version", "")) for t in tools) + " |")
    print("|---|" + "---|" * len(tools))
    for task, by in runs.items():
        cells = []
        for t in tools:
            rs = by.get(t, [])
            ok = [r["seconds"] for r in rs if r.get("ok")]
            if ok:
                cell = "%d/%d, %.2f s" % (len(ok), len(rs), statistics.median(ok))
                if len(ok) > 1:
                    cell += " (%.2f–%.2f)" % (min(ok), max(ok))
            else:
                fails = [r for r in rs if not r.get("ok")]
                code = (fails[0].get("info") or fails[0].get("step") or "").split(":")[0] if fails else ""
                cell = "0/%d (%s)" % (len(rs), code[:40]) if rs else "–"
            cells.append(cell)
        print("| %s | %s |" % (task, " | ".join(cells)))
    print()
    for t in tools:
        h = head[t]
        print("- %s %s: `tools/list` %d bytes, initialize %.3f s" % (t, h["server"].get("version", ""), h["tools_list_bytes"], h["init_s"]))
    env = next(iter(head.values()))["env"]
    print("- machine: " + ", ".join("%s %s" % (k, v) for k, v in env.items()))


if __name__ == "__main__":
    main(sys.argv[1] if len(sys.argv) > 1 else "out/results.jsonl")
