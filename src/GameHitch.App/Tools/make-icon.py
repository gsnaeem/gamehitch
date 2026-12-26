"""Writes GameHitch.ico (the brand mark: dark rounded square, rising teal line). No dependencies.
   python make-icon.py  -> ../GameHitch.ico
"""
import os, struct, zlib

BG, LINE = (20, 23, 27, 255), (50, 199, 168, 255)
PTS = [(3, 16), (8, 10), (12, 14), (18, 6), (21, 9)]   # 24x24 design grid


def dist(px, py, ax, ay, bx, by):
    dx, dy = bx - ax, by - ay
    t = max(0.0, min(1.0, ((px - ax) * dx + (py - ay) * dy) / float(dx * dx + dy * dy)))
    return ((px - ax - t * dx) ** 2 + (py - ay - t * dy) ** 2) ** 0.5


def pixel(x, y, size, ss=4):
    acc = [0, 0, 0, 0]
    for i in range(ss):
        for j in range(ss):
            u = (x + (i + 0.5) / ss) / size * 24
            v = (y + (j + 0.5) / ss) / size * 24
            r = 6.0
            cx, cy = min(max(u, r), 24 - r), min(max(v, r), 24 - r)
            if (u - cx) ** 2 + (v - cy) ** 2 > r * r:
                continue
            gu, gv = (u - 12) / 0.82 + 12, (v - 12) / 0.82 + 12
            d = min(dist(gu, gv, *PTS[k], *PTS[k + 1]) for k in range(len(PTS) - 1))
            c = LINE if d <= 1.45 else BG
            acc = [acc[0] + c[0], acc[1] + c[1], acc[2] + c[2], acc[3] + 255]
    n = ss * ss
    a = acc[3] / n
    if a == 0:
        return (0, 0, 0, 0)
    covered = acc[3] / 255
    return (round(acc[0] / covered), round(acc[1] / covered), round(acc[2] / covered), round(a))


def png(size):
    raw = b"".join(b"\x00" + b"".join(bytes(pixel(x, y, size)) for x in range(size)) for y in range(size))
    def chunk(t, d):
        return struct.pack(">I", len(d)) + t + d + struct.pack(">I", zlib.crc32(t + d))
    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", size, size, 8, 6, 0, 0, 0))
            + chunk(b"IDAT", zlib.compress(raw, 9)) + chunk(b"IEND", b""))


sizes = [16, 20, 24, 32, 40, 48, 64, 256]
images = [png(s) for s in sizes]
offset = 6 + 16 * len(sizes)
head = struct.pack("<HHH", 0, 1, len(sizes))
for s, data in zip(sizes, images):
    head += struct.pack("<BBBBHHII", s % 256, s % 256, 0, 0, 1, 32, len(data), offset)
    offset += len(data)
with open(os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "GameHitch.ico"), "wb") as f:
    f.write(head + b"".join(images))
