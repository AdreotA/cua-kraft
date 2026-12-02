#!/usr/bin/env python3
"""Live test: window screenshots without black border lines (screenshot, both methods).

PrintWindow does not render the thin border DWM draws around classic windows; before 0.6.3 it came back as pure black
lines at the left, right and bottom edge. For every window given:
  - printwindow and (if the window is unobstructed and the screen unlocked) screen, PNG
  - no edge line (outermost 1..3 lines per side) that is more than 80 % black (channels <= 40, and separately exactly 0)
    and stands out from the line inside it
  - image size equals rect; printwindow rect lies inside the screen rect, at most 3 px smaller per side
    (= border_trimmed), so nothing of the window content is cut off
  - printwindow and screen image show the same pixels on their common area (alignment, mean difference)
  tests/live/window_border.py <kraft-host> <window> [<window> ...]     window = hwnd or JSON selector
  e.g. tests/live/window_border.py pc1 '{"process":"powershell.exe"}' '{"process":"msedge.exe"}'
Exit code = number of failed checks. Reads only, changes nothing. Stdlib only (own PNG decoder).
"""
import argparse, base64, json, os, struct, subprocess, sys, zlib

ap = argparse.ArgumentParser()
ap.add_argument("host")
ap.add_argument("windows", nargs="+")
ap.add_argument("--kraft", default=os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "vps", "kraft-call.py"))
ap.add_argument("--save", help="folder for the captured images")
args = ap.parse_args()
fails = 0


def check(name, ok, info=""):
    global fails
    if not ok: fails += 1
    print(("PASS " if ok else "FAIL ") + name + (" - " + info if info else ""))


def shot(window, method):
    a = {"window": window, "format": "png", "method": method}
    p = subprocess.run([sys.executable, args.kraft, args.host, "screenshot", json.dumps(a)], capture_output=True, text=True, timeout=120)
    try:
        d = json.loads(p.stdout)
    except ValueError:
        return None, {"error": (p.stdout + p.stderr).strip()[:300]}
    r = d.get("result")
    if d.get("isError") or not isinstance(r, list):
        return None, r if isinstance(r, dict) else {"error": str(r)[:300]}
    img = next((x for x in r if "data" in x), None)
    meta = next((x for x in r if "rect" in x), None)
    if meta is None:
        return None, {"error": "result without rect: " + json.dumps(r)[:200]}
    data = base64.b64decode(img["data"]) if img else None
    if data is None:   # client saved the image itself
        path = next((x.get("image_saved") for x in r if "image_saved" in x), None)
        data = open(path, "rb").read() if path else None
    return data, meta


def png(data):
    """8-bit RGB/RGBA PNG -> (w, h, rows of (r,g,b) tuples)"""
    assert data[:8] == b"\x89PNG\r\n\x1a\n"
    pos, idat, w = 8, b"", 0
    while pos < len(data):
        n, typ = struct.unpack(">I4s", data[pos:pos + 8])
        body = data[pos + 8:pos + 8 + n]
        if typ == b"IHDR":
            w, h, depth, ctype = struct.unpack(">IIBB", body[:10])
            assert depth == 8 and ctype in (2, 6), "only 8-bit RGB/RGBA"
            bpp = 3 if ctype == 2 else 4
        elif typ == b"IDAT":
            idat += body
        pos += 12 + n
    raw = zlib.decompress(idat)
    stride = w * bpp
    rows, prev, i = [], bytearray(stride), 0
    for _ in range(h):
        f, line = raw[i], bytearray(raw[i + 1:i + 1 + stride])
        i += 1 + stride
        for x in range(stride):
            a = line[x - bpp] if x >= bpp else 0
            b = prev[x]
            c = prev[x - bpp] if x >= bpp else 0
            if f == 1: line[x] = (line[x] + a) & 255
            elif f == 2: line[x] = (line[x] + b) & 255
            elif f == 3: line[x] = (line[x] + (a + b) // 2) & 255
            elif f == 4:
                pa, pb, pc = abs(b - c), abs(a - c), abs(a + b - 2 * c)
                line[x] = (line[x] + (a if pa <= pb and pa <= pc else b if pb <= pc else c)) & 255
        rows.append([tuple(line[x:x + 3]) for x in range(0, stride, bpp)])
        prev = line
    return w, h, rows


def black_share(px, side, i, black=40):
    h, w = len(px), len(px[0])
    line = [px[y][i] for y in range(h)] if side == 0 else px[i] if side == 1 else \
        [px[y][w - 1 - i] for y in range(h)] if side == 2 else px[h - 1 - i]
    return sum(1 for p in line if max(p) <= black) / len(line)


SIDES = ("left", "top", "right", "bottom")


def edge_ok(px):
    """No outer line (1..3 deep) that is > 80 % black and stands out from the line inside it; black = channels <= 40,
    and separately exactly 0 (PrintWindow's unpainted border next to dark content such as Windows Terminal, 12,12,12)"""
    bad = []
    for black in (40, 0):
        for s in range(4):
            for i in range(3):
                o, inner = black_share(px, s, i, black), black_share(px, s, i + 1, black)
                if o > 0.8 and inner < o / 2:
                    bad.append(f"{SIDES[s]}[{i}] {o:.0%} black (<= {black}), inside {inner:.0%}")
    return bad


for win in args.windows:
    sel = int(win) if win.isdigit() else json.loads(win)
    imgs = {}
    for method in ("printwindow", "screen"):
        data, meta = shot(sel, method)
        if data is None:
            code = (meta or {}).get("code", "")
            if method == "screen" and code in ("occluded", "screen_unavailable", "minimized"):
                print(f"SKIP {win} screen: {code} ({(meta or {}).get('error', '')[:80]})")
                continue
            check(f"{win} {method} capture", False, json.dumps(meta)[:200])
            continue
        w, h, px = png(data)
        name = f"{meta.get('process')} {method}"
        if args.save:
            os.makedirs(args.save, exist_ok=True)
            open(os.path.join(args.save, f"{meta.get('process')}-{method}.png"), "wb").write(data)
        rect = meta["rect"]
        check(f"{name}: image size = rect", [w, h] == rect[2:], f"image {w}x{h}, rect {rect}")
        bad = edge_ok(px)
        check(f"{name}: no black border line", not bad, "; ".join(bad) or f"{w}x{h}, border_trimmed {meta.get('border_trimmed')}")
        imgs[method] = (meta, px)
    if "printwindow" in imgs and "screen" in imgs:
        (pm, pp), (sm, sp) = imgs["printwindow"], imgs["screen"]
        pr, sr = pm["rect"], sm["rect"]
        d = [pr[0] - sr[0], pr[1] - sr[1], (sr[0] + sr[2]) - (pr[0] + pr[2]), (sr[1] + sr[3]) - (pr[1] + pr[3])]
        check(f"{pm['process']}: printwindow rect inside screen rect, at most 3 px per side",
              all(0 <= x <= 3 for x in d), f"printwindow {pr}, screen {sr}, difference l/t/r/b {d}")
        # Same pixels on the common area (the window must not change in between; a blinking caret costs little)
        dx, dy = pr[0] - sr[0], pr[1] - sr[1]
        diff = n = 0
        for y in range(0, pr[3], 3):
            for x in range(0, pr[2], 3):
                if 0 <= y + dy < len(sp) and 0 <= x + dx < len(sp[0]):
                    a, b = pp[y][x], sp[y + dy][x + dx]
                    diff += sum(abs(a[k] - b[k]) for k in range(3)) / 3
                    n += 1
        mean = diff / max(n, 1)
        check(f"{pm['process']}: printwindow and screen show the same window (alignment)", mean < 6, f"mean difference {mean:.2f} per channel")

print(f"{fails} failed")
sys.exit(fails)
