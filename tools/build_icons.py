"""
ClipDeck's icons in the bingbof.lol style: the record dot kept, but black and white,
square-cornered (the site's "no rounded corners"), with every state still telling
apart at 16 px in the tray.

    clipdeck.ico        armed, and the app icon   white ring + white dot on black
    clipdeck-idle.ico   not capturing             the same, dimmed
    clipdeck-rec.ico    recording                 inverted: black on white, like a
                                                  hovered button on the site
    clipdeck-error.ico  capture stopped           white ring, slashed, no dot

Each size is drawn on its own at 8x and downsampled, so the small ones stay crisp.
Usage: python tools/build_icons.py
"""
import os
from PIL import Image, ImageDraw

OUT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "src", "ClipDeck", "Assets")
SIZES = [16, 20, 24, 32, 40, 48, 64, 128, 256]
SS = 8  # supersampling

BLACK = (0, 0, 0, 255)
WHITE = (255, 255, 255, 255)
DIM = (125, 125, 125, 255)        # idle: white at ~.5 over black
EDGE = (77, 77, 77, 255)          # --line-soft over black: separates the tile from a dark taskbar


def draw(size, state):
    S = size * SS
    im = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    inverted = state == "rec"
    tile = WHITE if inverted else BLACK
    ink = BLACK if inverted else (DIM if state == "idle" else WHITE)

    # square tile with a hairline edge (one device pixel, whatever the size)
    edge = SS if size <= 48 else max(SS, S // 64)
    d.rectangle([0, 0, S - 1, S - 1], fill=EDGE if not inverted else WHITE)
    d.rectangle([edge, edge, S - 1 - edge, S - 1 - edge], fill=tile)

    c = S / 2
    ring_r = S * 0.34
    ring_w = max(S * 0.085, 1.6 * SS)       # never thinner than ~1.6 px at the target size
    dot_r = S * 0.17
    d.ellipse([c - ring_r, c - ring_r, c + ring_r, c + ring_r], outline=ink, width=int(round(ring_w)))
    if state == "error":
        # a slash through the ring: capture has stopped
        o = ring_r * 0.62
        d.line([c - o, c + o, c + o, c - o], fill=ink, width=int(round(ring_w)))
    else:
        d.ellipse([c - dot_r, c - dot_r, c + dot_r, c + dot_r], fill=ink)
    return im.resize((size, size), Image.LANCZOS)


def build(name, state):
    images = [draw(s, state) for s in SIZES]
    path = os.path.join(OUT, name)
    images[-1].save(path, format="ICO", sizes=[(s, s) for s in SIZES], append_images=images[:-1])
    print("wrote", os.path.normpath(path))


build("clipdeck.ico", "armed")
build("clipdeck-idle.ico", "idle")
build("clipdeck-rec.ico", "rec")
build("clipdeck-error.ico", "error")
