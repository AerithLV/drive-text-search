#!/usr/bin/env python3
"""Draws the app icon (USB stick + magnifying glass) and writes app.ico.

No dependencies: shapes are signed-distance functions, rendered with 4x4
supersampling at every icon size, then packed into a multi-size .ico.

    python3 tools/make_icon.py            # writes app.ico (+ icon-256.png preview)
"""
import math
import os
import struct
import sys
import zlib

SIZES = [16, 20, 24, 32, 40, 48, 64, 128, 256]
SS = 4  # supersampling per axis

# ---------------------------------------------------------------- shapes (in a 256x256 design space)


def rrect(x0, y0, x1, y1, r):
    cx, cy, hx, hy = (x0 + x1) / 2, (y0 + y1) / 2, (x1 - x0) / 2, (y1 - y0) / 2

    def d(px, py):
        qx, qy = abs(px - cx) - (hx - r), abs(py - cy) - (hy - r)
        return math.hypot(max(qx, 0), max(qy, 0)) + min(max(qx, qy), 0) - r
    return d


def circle(cx, cy, r):
    return lambda px, py: math.hypot(px - cx, py - cy) - r


def ring(cx, cy, r, width):
    return lambda px, py: abs(math.hypot(px - cx, py - cy) - r) - width / 2


def capsule(ax, ay, bx, by, width):
    dx, dy = bx - ax, by - ay
    ll = dx * dx + dy * dy

    def d(px, py):
        t = max(0.0, min(1.0, ((px - ax) * dx + (py - ay) * dy) / ll))
        return math.hypot(px - (ax + t * dx), py - (ay + t * dy)) - width / 2
    return d


def intersect(a, b):
    return lambda px, py: max(a(px, py), b(px, py))


def rgb(h, a=1.0):
    h = h.lstrip("#")
    return (int(h[0:2], 16) / 255, int(h[2:4], 16) / 255, int(h[4:6], 16) / 255, a)


LENS_C, LENS_R = (163, 158), 56
lens_inside = circle(*LENS_C, LENS_R - 6)

# Painted in order (back to front).
LAYERS = [
    # USB stick: metal connector with two holes
    (rrect(60, 14, 126, 78, 6), rgb("#B8C2CF")),
    (rrect(60, 14, 126, 30, 6), rgb("#D5DCE5")),
    (rrect(73, 38, 87, 52, 2), rgb("#5B6676")),
    (rrect(99, 38, 113, 52, 2), rgb("#5B6676")),
    # body
    (rrect(36, 66, 150, 244, 20), rgb("#1E5FD8")),
    (rrect(36, 66, 150, 92, 14), rgb("#3B7BEF")),
    # document label with text lines
    (rrect(52, 104, 134, 228, 8), rgb("#FFFFFF")),
    (rrect(64, 120, 122, 130, 5), rgb("#8E9AAD")),
    (rrect(64, 142, 114, 152, 5), rgb("#8E9AAD")),
    (rrect(64, 164, 122, 174, 5), rgb("#8E9AAD")),
    (rrect(64, 186, 104, 196, 5), rgb("#8E9AAD")),
    (rrect(64, 208, 116, 218, 5), rgb("#8E9AAD")),
    # magnifier: glass, magnified highlighted text inside, rim, handle
    (lens_inside, rgb("#EAF3FF", 0.93)),
    (intersect(rrect(112, 142, 214, 176, 7), lens_inside), rgb("#FFD43B")),
    (intersect(rrect(122, 151, 204, 167, 8), lens_inside), rgb("#334155")),
    (intersect(rrect(112, 190, 190, 202, 6), lens_inside), rgb("#A6B1C2")),
    (capsule(203, 198, 236, 232, 30), rgb("#1F2937")),
    (capsule(206, 201, 234, 230, 18), rgb("#3A4657")),
    (ring(*LENS_C, LENS_R, 15), rgb("#1F2937")),
]


def render(size):
    """Returns RGBA bytes (top-down rows) for one icon size."""
    scale = 256 / size
    offsets = [(i + 0.5) / SS for i in range(SS)]
    out = bytearray()
    for y in range(size):
        for x in range(size):
            acc = [0.0, 0.0, 0.0, 0.0]  # premultiplied
            for oy in offsets:
                for ox in offsets:
                    px, py = (x + ox) * scale, (y + oy) * scale
                    r = g = b = a = 0.0
                    for shape, (cr, cg, cb, ca) in LAYERS:
                        if shape(px, py) <= 0:
                            # "over" compositing, premultiplied
                            r = cr * ca + r * (1 - ca)
                            g = cg * ca + g * (1 - ca)
                            b = cb * ca + b * (1 - ca)
                            a = ca + a * (1 - ca)
                    acc[0] += r; acc[1] += g; acc[2] += b; acc[3] += a
            n = SS * SS
            a = acc[3] / n
            if a > 0:
                out += bytes((round(acc[0] / n / a * 255), round(acc[1] / n / a * 255),
                              round(acc[2] / n / a * 255), round(a * 255)))
            else:
                out += b"\0\0\0\0"
    return bytes(out)


# ---------------------------------------------------------------- encoders


def png(size, rgba):
    def chunk(tag, data):
        return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", zlib.crc32(tag + data) & 0xFFFFFFFF)
    rows = b"".join(b"\0" + rgba[y * size * 4:(y + 1) * size * 4] for y in range(size))
    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", size, size, 8, 6, 0, 0, 0))
            + chunk(b"IDAT", zlib.compress(rows, 9)) + chunk(b"IEND", b""))


def dib(size, rgba):
    """Classic 32-bit BMP icon image (bottom-up BGRA + 1-bit AND mask)."""
    header = struct.pack("<IiiHHIIiiII", 40, size, size * 2, 1, 32, 0, 0, 0, 0, 0, 0)
    pixels = bytearray()
    for y in reversed(range(size)):
        for x in range(size):
            i = (y * size + x) * 4
            pixels += bytes((rgba[i + 2], rgba[i + 1], rgba[i], rgba[i + 3]))
    mask_row = ((size + 31) // 32) * 4
    return header + bytes(pixels) + b"\0" * (mask_row * size)


def ico(images):
    head = struct.pack("<HHH", 0, 1, len(images))
    offset = 6 + 16 * len(images)
    entries, blobs = b"", b""
    for size, data in images:
        entries += struct.pack("<BBBBHHII", size % 256, size % 256, 0, 0, 1, 32, len(data), offset)
        blobs += data
        offset += len(data)
    return head + entries + blobs


def main():
    root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
    images = []
    for s in SIZES:
        rgba = render(s)
        images.append((s, png(s, rgba) if s >= 256 else dib(s, rgba)))
        if s == 256:
            preview = png(s, rgba)
        print(f"rendered {s}x{s}", file=sys.stderr)
    with open(os.path.join(root, "app.ico"), "wb") as f:
        f.write(ico(images))
    out_dir = sys.argv[1] if len(sys.argv) > 1 else root
    with open(os.path.join(out_dir, "icon-256.png"), "wb") as f:
        f.write(preview)


if __name__ == "__main__":
    main()
