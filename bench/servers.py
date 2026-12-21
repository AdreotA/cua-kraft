"""How each server under test is started: all three as local stdio MCP servers. Paths come from bench/tools (setup.ps1)
or from the environment variables KRAFT_EXE, AGENT_DESKTOP_EXE, CUA_DRIVER_EXE."""
import glob
import os

HERE = os.path.dirname(os.path.abspath(__file__))
TOOLS = os.environ.get("BENCH_TOOLS", os.path.join(HERE, "tools"))


def _find(env, pattern):
    if os.environ.get(env):
        return os.environ[env]
    hits = glob.glob(os.path.join(TOOLS, pattern), recursive=True)
    if not hits:
        raise FileNotFoundError("%s not found under %s (run setup.ps1 or set %s)" % (pattern, TOOLS, env))
    return hits[0]


def kraft():
    # local unprivileged mode; the allowlist covers every program the tasks use (packaged apps such as Calculator
    # show their window through ApplicationFrameHost.exe)
    allow = "kraft-fixture.exe,notepad.exe,calculatorapp.exe,applicationframehost.exe,mmc.exe,explorer.exe"
    return [_find("KRAFT_EXE", "cua-kraft/kraft.exe"), "mcp", "--allow", allow,
            "--config-dir", os.path.join(TOOLS, "kraft-config")]


def agent_desktop():
    return [_find("AGENT_DESKTOP_EXE", "agent-desktop/agent-desktop.exe"), "mcp"]


def cua_driver():
    return [_find("CUA_DRIVER_EXE", "cua-driver/**/cua-driver.exe"), "mcp"]


SERVERS = {"cua-kraft": kraft, "agent-desktop": agent_desktop, "cua-driver": cua_driver}
