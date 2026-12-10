"""
Makes the app's icons, for browser tabs and for a phone's home screen, from the stamp logo beside this script: a postage
stamp with the mail train on it, on pine green. stamp.png is take 1b of the project's logo, generated with Scenario and
shared under the project's MIT licence; the public site uses the same picture.

Every file is cut from that one image with Pillow (pip install pillow), so running it again gives the same files:

    python make-icons.py

They go to ../wwwroot, which HQ serves at the site root:

    favicon.ico                  16, 32 and 48 px with rounded corners, for browser tabs
    icons/icon-192.png           rounded corners, for the pages and the manifest
    icons/icon-512.png           the same at 512 px, for the manifest
    icons/icon-maskable-512.png  the whole stamp inside the safe zone on its own green, for Android's shaped icons
    icons/apple-touch-icon.png   180 px and square: iOS rounds it itself
"""
import math
import statistics
from pathlib import Path

from PIL import Image, ImageDraw

HERE = Path(__file__).resolve().parent
WWWROOT = HERE.parent / "wwwroot"

MARGIN = 88 / 1024  # cut from each side, as the public site's icons are: the stamp fills the icon with a strip of green
CORNER = 96 / 512  # the rounded icons' corner radius, as a share of their side
SUPERSAMPLE = 8  # corner masks are drawn this much bigger, then shrunk, for smooth edges

# A phone may crop a maskable icon to any shape that holds the circle of radius 0.4 × the side round its middle. The
# whole picture is shrunk to 0.8 × the side, which puts the stamp's furthest tip 0.38 × the side from the middle, then
# fades into flat green between 0.385 and 0.396, so everything outside the circle is plain ground.
STAMP_SCALE = 0.8
FADE = (0.385, 0.396)


def ground(image):
    """The picture's own green: the median of its outermost pixels, channel by channel."""
    w, h = image.size
    px = image.load()
    edge = [px[x, y] for x in range(w) for y in (0, h - 1)] + [px[x, y] for y in range(1, h - 1) for x in (0, w - 1)]
    return tuple(statistics.median_low(c[i] for c in edge) for i in range(3))


def cropped(source, size):
    """The stamp cut like the public site's icons, at `size` px: square and opaque."""
    m = round(source.width * MARGIN)
    return source.crop((m, m, source.width - m, source.height - m)).resize((size, size), Image.Resampling.LANCZOS)


def rounded(source, size):
    """The cut stamp at `size` px, with transparent rounded corners."""
    big = size * SUPERSAMPLE
    mask = Image.new("L", (big, big), 0)
    ImageDraw.Draw(mask).rounded_rectangle((0, 0, big - 1, big - 1), radius=round(CORNER * big), fill=255)
    icon = cropped(source, size).convert("RGBA")
    icon.putalpha(mask.resize((size, size), Image.Resampling.BOX))
    return icon


def maskable(source, size):
    """The whole picture shrunk inside the safe zone and faded into its own flat green, at `size` px."""
    colour = ground(source)
    inner = round(size * STAMP_SCALE)
    picture = Image.new("RGB", (size, size), colour)
    picture.paste(source.resize((inner, inner), Image.Resampling.LANCZOS), ((size - inner) // 2, (size - inner) // 2))
    solid, clear, middle = FADE[0] * size, FADE[1] * size, size / 2
    fade = Image.new("L", (size, size))
    fade.putdata([round(255 * min(1, max(0, (clear - math.hypot(x + 0.5 - middle, y + 0.5 - middle)) / (clear - solid))))
                  for y in range(size) for x in range(size)])
    return Image.composite(picture, Image.new("RGB", (size, size), colour), fade)


source = Image.open(HERE / "stamp.png").convert("RGB")
(WWWROOT / "icons").mkdir(parents=True, exist_ok=True)

icons = {
    "icons/icon-192.png": rounded(source, 192),
    "icons/icon-512.png": rounded(source, 512),
    "icons/icon-maskable-512.png": maskable(source, 512),
    "icons/apple-touch-icon.png": cropped(source, 180),
}
for name, icon in icons.items():
    icon.save(WWWROOT / name, optimize=True)
    print(f"{name}: {icon.width} × {icon.height}")

tabs = [rounded(source, size) for size in (48, 32, 16)]
tabs[0].save(WWWROOT / "favicon.ico", sizes=[t.size for t in tabs], append_images=tabs[1:])
print("favicon.ico: 16, 32 and 48")
