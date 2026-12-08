"""Clicky Claude's mark: an original eight-ray spark (long and short rays, rounded tips).

Writes clicky-mark.svg (the mark), clicky-app.svg (the app tile), clicky.ico (app and tray icon)
and prints the XAML path data for Themes/Clicky.xaml. Run: python make_mark.py
"""
import math
from PIL import Image, ImageDraw

ACCENT = (0xD9, 0x77, 0x57)
TILE_TOP = (0x33, 0x31, 0x2D)
TILE_BOTTOM = (0x1C, 0x1B, 0x19)
C = 12.0  # centre of the 24x24 box
ROTATE = -8.0  # a slight turn, so the spark reads as moving rather than a plus/cross
RAYS = [(11.3, 1.05), (7.8, 0.85)] * 4  # (length, tip radius): long and short alternate
BASE_HALF = 1.45  # half width of each ray at the centre: wider than the tip, so rays taper


def ray_outline(angle_deg, length, tip_r, steps=10):
    """One tapered ray as a polygon: base edge, then a half-circle tip."""
    a = math.radians(angle_deg)
    ux, uy = math.cos(a), math.sin(a)
    px, py = -uy, ux
    tip_c = (C + ux * (length - tip_r), C + uy * (length - tip_r))
    pts = [(C + px * BASE_HALF - ux * 1.0, C + py * BASE_HALF - uy * 1.0)]
    for i in range(steps + 1):
        t = math.pi / 2 - math.pi * i / steps  # from +perp round the tip to -perp
        pts.append((tip_c[0] + (px * math.sin(t) + ux * math.cos(t)) * tip_r,
                    tip_c[1] + (py * math.sin(t) + uy * math.cos(t)) * tip_r))
    pts.append((C - px * BASE_HALF - ux * 1.0, C - py * BASE_HALF - uy * 1.0))
    return pts, (ux, uy, px, py, tip_c)


def svg_ray(angle_deg, length, tip_r):
    _, (ux, uy, px, py, tc) = ray_outline(angle_deg, length, tip_r)
    b1 = (C + px * BASE_HALF - ux, C + py * BASE_HALF - uy)
    t1 = (tc[0] + px * tip_r, tc[1] + py * tip_r)
    t2 = (tc[0] - px * tip_r, tc[1] - py * tip_r)
    b2 = (C - px * BASE_HALF - ux, C - py * BASE_HALF - uy)
    f = lambda p: f"{p[0]:.2f},{p[1]:.2f}"
    return f"M{f(b1)} L{f(t1)} A{tip_r:.2f},{tip_r:.2f} 0 0 1 {f(t2)} L{f(b2)} Z"


def rays():
    for i, (length, tip) in enumerate(RAYS):
        yield ROTATE + i * 360 / len(RAYS) - 90, length, tip


path = " ".join(svg_ray(a, l, t) for a, l, t in rays())

with open("clicky-mark.svg", "w", encoding="utf-8") as f:
    f.write(f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" width="240" height="240">\n'
            f'  <title>Clicky Claude</title>\n'
            f'  <path fill="#D97757" fill-rule="nonzero" d="{path}"/>\n</svg>\n')

with open("clicky-app.svg", "w", encoding="utf-8") as f:
    f.write('<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 256 256" width="256" height="256">\n'
            '  <title>Clicky Claude</title>\n'
            '  <defs><linearGradient id="tile" x1="0" y1="0" x2="0" y2="1">'
            '<stop offset="0" stop-color="#33312D"/><stop offset="1" stop-color="#1C1B19"/></linearGradient></defs>\n'
            '  <rect x="8" y="8" width="240" height="240" rx="56" fill="url(#tile)"/>\n'
            '  <rect x="8.5" y="8.5" width="239" height="239" rx="55.5" fill="none" stroke="#FFF6EC" stroke-opacity="0.18"/>\n'
            f'  <g transform="translate(44 44) scale(7)"><path fill="#D97757" d="{path}"/></g>\n</svg>\n')


def render(size, tile):
    big = size * 8
    img = Image.new("RGBA", (big, big), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    if tile:
        pad = big * 8 / 256
        grad = Image.new("RGBA", (big, big))
        gd = ImageDraw.Draw(grad)
        for y in range(big):
            t = y / big
            gd.line([(0, y), (big, y)], fill=tuple(int(TILE_TOP[i] + (TILE_BOTTOM[i] - TILE_TOP[i]) * t) for i in range(3)) + (255,))
        mask = Image.new("L", (big, big), 0)
        ImageDraw.Draw(mask).rounded_rectangle([pad, pad, big - pad, big - pad], radius=big * 56 / 256, fill=255)
        img.paste(grad, (0, 0), mask)
        d.rounded_rectangle([pad, pad, big - pad, big - pad], radius=big * 56 / 256, outline=(255, 246, 236, 46), width=max(1, big // 256))
        scale, off = big * 7 / 256, big * 44 / 256
    else:
        # Tray sizes: the mark alone, filling the square (a tile would shrink it to a dot).
        scale, off = big / 24 * 1.0, 0
    for a, l, t in rays():
        pts, _ = ray_outline(a, l, t, steps=24)
        d.polygon([(off + x * scale, off + y * scale) for x, y in pts], fill=ACCENT + (255,))
    return img.resize((size, size), Image.LANCZOS)


app_sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256]
# The app icon is the tile; small sizes (taskbar, tray, Explorer lists) are the bare mark, which stays legible.
frames = [render(s, tile=s >= 32) for s in app_sizes]
frames[-1].save("clicky.ico", format="ICO", sizes=[(s, s) for s in app_sizes], append_images=frames[:-1])
mark = [render(s, tile=False) for s in (16, 20, 24, 32, 48, 64)]
mark[-1].save("clicky-tray.ico", format="ICO", sizes=[(s, s) for s in (16, 20, 24, 32, 48, 64)], append_images=mark[:-1])
render(256, tile=True).save("clicky-app.png")
print("F1 " + path)
