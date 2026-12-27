import math
import os
import struct
import zlib

def make_png(width, height, rgba_bytes):
    def chunk(ctype, data):
        c = ctype + data
        return struct.pack(">I", len(data)) + c + struct.pack(">I", zlib.crc32(c) & 0xFFFFFFFF)
    raw = bytearray()
    stride = width * 4
    for y in range(height):
        raw.append(0)
        raw.extend(rgba_bytes[y * stride : (y + 1) * stride])
    ihdr = struct.pack(">IIBBBBB", width, height, 8, 6, 0, 0, 0)
    return (
        b"\x89PNG\r\n\x1a\n"
        + chunk(b"IHDR", ihdr)
        + chunk(b"IDAT", zlib.compress(bytes(raw), 9))
        + chunk(b"IEND", b"")
    )

def render_icon(size):
    buf = bytearray(size * size * 4)
    cx = (size - 1) / 2.0
    cy = (size - 1) / 2.0
    radius = size * 0.45

    for y in range(size):
        for x in range(size):
            dx = (x - cx) / radius
            dy = (y - cy) / radius
            dist = math.hypot(dx, dy)
            idx = (y * size + x) * 4

            if dist > 1.06:
                continue

            # Anti-aliased outer circle
            edge_alpha = max(0.0, min(1.0, (1.03 - dist) * radius * 0.65))

            # Deep space slate-navy base
            r, g, b = 12.0, 18.0, 30.0
            a = edge_alpha

            # Outer glowing cyan-emerald ring (angle gradient)
            angle = math.atan2(dy, dx)
            t = (math.sin(angle + 0.7) + 1.0) * 0.5
            ring_r = 16.0 * (1 - t) + 0.0 * t
            ring_g = 212.0 * (1 - t) + 235.0 * t
            ring_b = 255.0 * (1 - t) + 178.0 * t

            if 0.76 <= dist <= 1.0:
                ring_strength = 1.0 - abs(dist - 0.88) / 0.14
                ring_strength = max(0.0, min(1.0, ring_strength))
                r = r * (1 - ring_strength) + ring_r * ring_strength
                g = g * (1 - ring_strength) + ring_g * ring_strength
                b = b * (1 - ring_strength) + ring_b * ring_strength

            # Inner orbital arc + neural core nodes (original CB monogram abstract node)
            if 0.44 <= dist <= 0.54 and not (-0.55 < angle < 0.55):
                arc_s = 1.0 - abs(dist - 0.49) / 0.06
                arc_s = max(0.0, min(1.0, arc_s))
                r = r * (1 - arc_s) + 110.0 * arc_s
                g = g * (1 - arc_s) + 232.0 * arc_s
                b = b * (1 - arc_s) + 255.0 * arc_s

            # Central glowing core
            if dist < 0.28:
                core_s = max(0.0, min(1.0, (0.28 - dist) / 0.12))
                r = r * (1 - core_s) + 225.0 * core_s
                g = g * (1 - core_s) + 250.0 * core_s
                b = b * (1 - core_s) + 255.0 * core_s

            # Subtle radial sheen
            sheen = max(0.0, 1.0 - math.hypot(dx + 0.3, dy + 0.35) * 0.9) * 0.22
            r = min(255.0, r + 90.0 * sheen)
            g = min(255.0, g + 180.0 * sheen)
            b = min(255.0, b + 220.0 * sheen)

            buf[idx] = int(max(0, min(255, r)))
            buf[idx + 1] = int(max(0, min(255, g)))
            buf[idx + 2] = int(max(0, min(255, b)))
            buf[idx + 3] = int(max(0, min(255, a * 255)))
    return make_png(size, size, buf)

def build_ico(out_path):
    sizes = [16, 24, 32, 48, 64, 128, 256]
    pngs = [render_icon(s) for s in sizes]
    os.makedirs(os.path.dirname(out_path), exist_ok=True)
    header = struct.pack("<HHH", 0, 1, len(sizes))
    offset = 6 + 16 * len(sizes)
    entries = bytearray()
    for s, data in zip(sizes, pngs):
        w = 0 if s == 256 else s
        h = 0 if s == 256 else s
        entries.extend(struct.pack("<BBBBHHII", w, h, 0, 0, 1, 32, len(data), offset))
        offset += len(data)
    with open(out_path, "wb") as f:
        f.write(header)
        f.write(entries)
        for data in pngs:
            f.write(data)
    print(f"Generated {out_path} ({os.path.getsize(out_path)} bytes)")

if __name__ == "__main__":
    build_ico(os.path.join("src", "CBDesktopAgent.App", "Resources", "AppIcon.ico"))
