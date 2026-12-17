"""Last Alive app icon: the one heart left, with a play button in it. Pixel art on a strict grid.
Run with /usr/bin/python3 (has Pillow). Writes icon.png and icon.ico into src/LastAlive/Assets."""
import os
from PIL import Image, ImageDraw

OUT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "src", "LastAlive", "Assets")
# r red, h highlight, s shadow, w play button
HEART = """
..rrrr...rrrr..
.rrrrrr.rrrrrr.
rrhhrrrrrrrrrrr
rrhrrrwrrrrrrrr
rrrrrrwwrrrrrrs
rrrrrrwwwrrrrrs
rrrrrrwwwwrrrrs
.rrrrrwwwrrrrs.
..rrrrwwrrrrs..
...rrrwrrrrs...
....rrrrrrs....
.....rrrrs.....
......rrs......
.......s.......
""".split()
COLOR = {"r": (243, 83, 112), "h": (255, 190, 203), "s": (168, 40, 78), "w": (255, 255, 255)}


def background(size, radius):
    top, bottom = (42, 42, 60), (20, 20, 31)
    im = Image.new("RGBA", (size, size))
    d = ImageDraw.Draw(im)
    for y in range(size):
        t = y / (size - 1)
        d.line([(0, y), (size, y)], fill=tuple(round(a + (b - a) * t) for a, b in zip(top, bottom)) + (255,))
    big = Image.new("L", (size * 4, size * 4), 0)
    ImageDraw.Draw(big).rounded_rectangle([0, 0, size * 4 - 1, size * 4 - 1], radius * 4, fill=255)
    im.putalpha(big.resize((size, size), Image.LANCZOS))
    return im


def icon(size):
    # Whole-pixel cells keep edges sharp at every size; small sizes fill more of the tile.
    w, h = len(HEART[0]), len(HEART)
    cell = max(1, int(size * (0.94 if size < 40 else 0.8) / w))
    im = background(size, round(size * 0.2))
    d = ImageDraw.Draw(im)
    ox, oy = (size - w * cell) // 2, (size - h * cell + cell // 2) // 2
    for y, row in enumerate(HEART):
        for x, c in enumerate(row):
            if c in COLOR:
                d.rectangle([ox + x * cell, oy + y * cell, ox + (x + 1) * cell - 1, oy + (y + 1) * cell - 1], fill=COLOR[c])
    return im


sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256]
images = [icon(s) for s in sizes]
images[-1].save(os.path.join(OUT, "icon.png"))
images[-1].save(os.path.join(OUT, "icon.ico"), sizes=[(s, s) for s in sizes], append_images=images[:-1])
