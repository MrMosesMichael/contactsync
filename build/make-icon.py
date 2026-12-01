#!/usr/bin/env python3
"""Writes build/ContactSync.ico: the same contact-card design TrayIcons.cs draws, without the status dot.

Pure standard library (no Pillow) so it runs anywhere: shapes are rasterized with 8x8 supersampling,
each size is stored as a PNG inside the .ico (supported since Windows Vista).
Run again only if the design changes; the .ico is committed.
"""
import struct
import zlib
from pathlib import Path

CARD = (0x2B, 0x5C, 0xA8)
WHITE = (0xFF, 0xFF, 0xFF)
SIZES = [16, 20, 24, 32, 40, 48, 64, 128, 256]
SS = 8  # supersamples per axis


def in_round_rect(x, y, left, top, w, h, r):
    if not (left <= x <= left + w and top <= y <= top + h):
        return False
    cx = min(max(x, left + r), left + w - r)
    cy = min(max(y, top + r), top + h - r)
    return (x - cx) ** 2 + (y - cy) ** 2 <= r * r


def in_ellipse(x, y, left, top, w, h):
    rx, ry = w / 2, h / 2
    return ((x - left - rx) / rx) ** 2 + ((y - top - ry) / ry) ** 2 <= 1


def colour_at(x, y):
    """Colour at a point in TrayIcons' 32-unit design space, or None for transparent."""
    if not in_round_rect(x, y, 2, 3, 26, 26, 5):
        return None
    if in_ellipse(x, y, 10, 7, 10, 10):
        return WHITE
    if y <= 27 and in_ellipse(x, y, 6, 18, 18, 16):
        return WHITE
    return CARD


def render(size):
    scale = 32 / size
    rows = []
    for py in range(size):
        row = bytearray([0])  # PNG filter: none
        for px in range(size):
            r = g = b = a = 0
            for sy in range(SS):
                for sx in range(SS):
                    c = colour_at((px + (sx + 0.5) / SS) * scale, (py + (sy + 0.5) / SS) * scale)
                    if c:
                        r += c[0]; g += c[1]; b += c[2]; a += 1
            if a:
                row += bytes([r // a, g // a, b // a, round(255 * a / (SS * SS))])
            else:
                row += bytes(4)
        rows.append(bytes(row))
    return png(size, b"".join(rows))


def png(size, raw):
    def chunk(kind, data):
        return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data) & 0xFFFFFFFF)
    header = struct.pack(">IIBBBBB", size, size, 8, 6, 0, 0, 0)  # 8-bit RGBA
    return b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", header) + chunk(b"IDAT", zlib.compress(raw, 9)) + chunk(b"IEND", b"")


def main():
    images = [(s, render(s)) for s in SIZES]
    out = bytearray(struct.pack("<HHH", 0, 1, len(images)))
    offset = 6 + 16 * len(images)
    for size, data in images:
        dim = 0 if size >= 256 else size
        out += struct.pack("<BBBBHHII", dim, dim, 0, 0, 1, 32, len(data), offset)
        offset += len(data)
    for _, data in images:
        out += data
    target = Path(__file__).with_name("ContactSync.ico")
    target.write_bytes(out)
    print(f"wrote {target} ({len(out)} bytes, sizes {SIZES})")


if __name__ == "__main__":
    main()
