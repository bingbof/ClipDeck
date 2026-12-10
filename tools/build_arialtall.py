"""
ArialTall for ClipDeck: the bingbof.lol face, rebuilt from full Arimo so every
glyph the app can show (arrows, accented device names) has the same shape.

Same recipe as the site (DESIGN-NOTES section 3): every y coordinate and every
vertical metric scaled by SCALE, advance widths untouched -- plus one thing the
site does in CSS: the 0.07em letter-spacing token, baked into each advance,
because WPF has no letter-spacing property.

Arimo is SIL OFL 1.1 with no Reserved Font Name, so a renamed, modified build
may ship as long as OFL.txt ships beside it.

Usage: python tools/build_arialtall.py <folder with Arimo-Regular.ttf and Arimo-Bold.ttf>
(Arimo: https://github.com/googlefonts/arimo, SIL OFL 1.1)
"""
import os
import sys
from fontTools.ttLib import TTFont

SRC = sys.argv[1] if len(sys.argv) > 1 else "."   # folder holding Arimo-Regular.ttf and Arimo-Bold.ttf
OUT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "src", "ClipDeck", "Assets", "Fonts")
SCALE = 1.45        # the site's one knob
TRACKING = 0.07     # em, the site's --tracking token


def sy(v):
    return int(round(v * SCALE))


def scale_anchors(obj, seen):
    """Mark-attachment anchors are y positions too."""
    if obj is None or id(obj) in seen:
        return
    seen.add(id(obj))
    if hasattr(obj, "YCoordinate") and hasattr(obj, "XCoordinate"):
        obj.YCoordinate = sy(obj.YCoordinate)
        return
    if isinstance(obj, list):
        for x in obj:
            scale_anchors(x, seen)
        return
    if hasattr(obj, "__dict__"):
        for k, v in vars(obj).items():
            if k.startswith("_"):
                continue
            if isinstance(v, (list,)) or hasattr(v, "__dict__"):
                scale_anchors(v, seen)


def build(src_name, weight_name, out_name):
    f = TTFont(os.path.join(SRC, src_name))
    upm = f["head"].unitsPerEm
    track = int(round(TRACKING * upm))
    glyf = f["glyf"]

    # outlines
    for name in f.getGlyphOrder():
        g = glyf[name]
        if g.isComposite():
            for c in g.components:
                c.y = sy(c.y)
        elif g.numberOfContours > 0:
            coords = g.coordinates
            for i in range(len(coords)):
                x, y = coords[i]
                coords[i] = (x, sy(y))
        g.recalcBounds(glyf)

    # vertical metrics
    hhea = f["hhea"]
    hhea.ascent, hhea.descent, hhea.lineGap = sy(hhea.ascent), sy(hhea.descent), sy(hhea.lineGap)
    os2 = f["OS/2"]
    for attr in ("sTypoAscender", "sTypoDescender", "sTypoLineGap", "usWinAscent", "usWinDescent",
                 "sxHeight", "sCapHeight", "yStrikeoutPosition", "yStrikeoutSize",
                 "ySubscriptYSize", "ySubscriptYOffset", "ySuperscriptYSize", "ySuperscriptYOffset"):
        if hasattr(os2, attr):
            setattr(os2, attr, sy(getattr(os2, attr)))
    post = f["post"]
    post.underlinePosition = sy(post.underlinePosition)
    post.underlineThickness = sy(post.underlineThickness)
    if "GPOS" in f:
        scale_anchors(f["GPOS"].table, set())

    # tracking: CSS letter-spacing adds space after every character
    hmtx = f["hmtx"]
    for name, (adv, lsb) in list(hmtx.metrics.items()):
        if adv > 0:
            hmtx.metrics[name] = (adv + track, lsb)
    widths = [a for a, _ in hmtx.metrics.values() if a > 0]
    os2.xAvgCharWidth = int(round(sum(widths) / len(widths)))

    # names: a modified OFL font gets its own name
    name = f["name"]
    full = "ArialTall" if weight_name == "Regular" else f"ArialTall {weight_name}"
    ps = f"ArialTall-{weight_name}"
    for rec in list(name.names):
        if rec.nameID in (16, 17, 21, 22, 25):
            name.removeNames(nameID=rec.nameID)
    for pid, eid, lid in ((3, 1, 0x409), (1, 0, 0)):
        name.setName("ArialTall", 1, pid, eid, lid)
        name.setName(weight_name, 2, pid, eid, lid)
        name.setName(f"{ps};ClipDeck build", 3, pid, eid, lid)
        name.setName(full, 4, pid, eid, lid)
        name.setName(ps, 6, pid, eid, lid)
    copyright = name.getDebugName(0) or ""
    name.setName(copyright + ". Modified for ClipDeck (bingbof.lol's ArialTall): vertically stretched "
                 f"{int(SCALE * 100)}% and tracked +{TRACKING}em.", 0, 3, 1, 0x409)
    name.removeNames(nameID=7)   # Arimo's trademark line does not describe a renamed build
    if "STAT" in f:
        del f["STAT"]            # refers to Arimo's name records; not needed for two static faces

    os.makedirs(OUT, exist_ok=True)
    out = os.path.join(OUT, out_name)
    f.save(out)
    return out, track


for args in (("Arimo-Regular.ttf", "Regular", "ArialTall-Regular.ttf"),
             ("Arimo-Bold.ttf", "Bold", "ArialTall-Bold.ttf")):
    path, track = build(*args)
    t = TTFont(path)
    print(os.path.basename(path), os.path.getsize(path), "bytes; tracking", track,
          "units; hhea", t["hhea"].ascent, t["hhea"].descent, "; glyphs", len(t.getGlyphOrder()))
