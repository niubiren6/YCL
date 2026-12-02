# -*- coding: utf-8 -*-
"""YCL 启动器应用图标生成器（零第三方依赖，手写 PNG / ICO）。

风格与程序当前的 shadcn 中性主题一致：
  深色圆角方底 + 由像素方块拼成的 "Y"（呼应 Minecraft 方块），
  中心方块用品牌蓝点缀。所有尺寸独立绘制，不是放大缩小，小尺寸依然清晰。

运行：python Assets/generate_icon.py
产出：Assets/YCL.ico（7 个尺寸）、Assets/YCL-Icon-256.png（预览）
"""
import os
import struct
import zlib

OUT = os.path.dirname(os.path.abspath(__file__))
SIZES = [16, 24, 32, 48, 64, 128, 256]
SS = 4  # 每像素 4x4 超采样，做抗锯齿

BG = (0x26, 0x26, 0x26)        # shadcn neutral 深色卡
FG = (0xFA, 0xFA, 0xFA)        # primary-foreground
ACCENT = (0x13, 0x70, 0xF3)    # 品牌蓝（原「天空蓝」主题色）

# 5x5 网格里的 Y：(row, col, color)
BLOCKS = [
    (0, 0, FG), (0, 4, FG),
    (1, 1, FG), (1, 3, FG),
    (2, 2, ACCENT),
    (3, 2, FG), (4, 2, FG),
]


def rounded(px, py, x, y, w, h, r):
    """点是否落在圆角矩形内（归一化坐标）。"""
    if px < x or px > x + w or py < y or py > y + h:
        return False
    cx = min(max(px, x + r), x + w - r)
    cy = min(max(py, y + r), y + h - r)
    dx, dy = px - cx, py - cy
    return dx * dx + dy * dy <= r * r


def sample(px, py):
    """返回该点的 RGB；透明处返回 None。"""
    if not rounded(px, py, 0.03, 0.03, 0.94, 0.94, 0.205):
        return None
    col = BG
    gx = gy = 0.20
    cell = 0.60 / 5.0
    sq = cell * 0.84
    pad = (cell - sq) / 2.0
    for row, c, color in BLOCKS:
        bx = gx + c * cell + pad
        by = gy + row * cell + pad
        if rounded(px, py, bx, by, sq, sq, sq * 0.12):
            col = color
    return col


def render(size):
    """渲染 RGBA（top-down）。"""
    w = h = size
    buf = bytearray(w * h * 4)
    n = SS * SS
    for y in range(h):
        for x in range(w):
            ar = ag = ab = hits = 0
            for sy in range(SS):
                py = (y + (sy + 0.5) / SS) / h
                for sx in range(SS):
                    px = (x + (sx + 0.5) / SS) / w
                    c = sample(px, py)
                    if c is None:
                        continue
                    ar += c[0]
                    ag += c[1]
                    ab += c[2]
                    hits += 1
            i = (y * w + x) * 4
            if hits:
                buf[i] = int(ar / hits + 0.5)
                buf[i + 1] = int(ag / hits + 0.5)
                buf[i + 2] = int(ab / hits + 0.5)
                buf[i + 3] = int(hits / n * 255 + 0.5)
    return bytes(buf)


def png_bytes(rgba, w, h):
    raw = bytearray()
    for y in range(h):
        raw.append(0)
        raw += rgba[y * w * 4:(y + 1) * w * 4]

    def chunk(tag, data):
        return (struct.pack(">I", len(data)) + tag + data +
                struct.pack(">I", zlib.crc32(tag + data) & 0xffffffff))

    return (b"\x89PNG\r\n\x1a\n" +
            chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 8, 6, 0, 0, 0)) +
            chunk(b"IDAT", zlib.compress(bytes(raw), 9)) +
            chunk(b"IEND", b""))


def dib_bytes(rgba, w, h):
    """ICO 里的 DIB 条目：BITMAPINFOHEADER + 32bpp XOR(BGRA, bottom-up) + 1bpp AND mask。"""
    hdr = struct.pack("<IiiHHIIiiII", 40, w, 2 * h, 1, 32, 0, 0, 0, 0, 0, 0)
    xor = bytearray()
    for y in range(h - 1, -1, -1):
        row = rgba[y * w * 4:(y + 1) * w * 4]
        for x in range(w):
            r, g, b, a = row[x * 4], row[x * 4 + 1], row[x * 4 + 2], row[x * 4 + 3]
            xor += bytes((b, g, r, a))
    stride = ((w + 31) // 32) * 4
    mask = bytearray()
    for y in range(h - 1, -1, -1):
        row = bytearray(stride)
        for x in range(w):
            if rgba[(y * w + x) * 4 + 3] < 128:
                row[x // 8] |= 0x80 >> (x % 8)
        mask += row
    return hdr + bytes(xor) + bytes(mask)


def main():
    images = []
    for s in SIZES:
        rgba = render(s)
        images.append(dib_bytes(rgba, s, s))
        if s == 256:
            with open(os.path.join(OUT, "YCL-Icon-256.png"), "wb") as f:
                f.write(png_bytes(rgba, s, s))

    count = len(SIZES)
    offset = 6 + 16 * count
    entries = bytearray()
    for s, img in zip(SIZES, images):
        dim = 0 if s >= 256 else s
        entries += struct.pack("<BBBBHHII", dim, dim, 0, 0, 1, 32, len(img), offset)
        offset += len(img)

    ico = struct.pack("<HHH", 0, 1, count) + bytes(entries) + b"".join(images)
    path = os.path.join(OUT, "YCL.ico")
    with open(path, "wb") as f:
        f.write(ico)
    print("generated", path, len(ico), "bytes |", ", ".join(str(s) for s in SIZES))
    print("preview", os.path.join(OUT, "YCL-Icon-256.png"))


if __name__ == "__main__":
    main()
