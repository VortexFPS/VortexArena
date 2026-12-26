#!/usr/bin/env python3
"""Draw the "vortex" menu skin: data/core.pk3dir/gfx/menu/vortex/.

The Vortex menu (game/menu/vortex) draws its own pages. The older dialogs that still open over it - the player
profile, mutators, key binding, the cvar list - are painted from a Xonotic skin folder, and this one puts them in the
same colours and shapes. Pictures not drawn here (cursor, game type icons, ...) come from luma, the game's own
fallback.

    python tools/make-menu-skin.py            # rewrite the pictures (needs Pillow)

The slicing is Xonotic's: a button is cut into quarters across (square ends, stretched middle), the dialog border into
quarters both ways, and a scroll bar into quarters down.
"""
import os

from PIL import Image, ImageDraw

OUT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "data", "core.pk3dir", "gfx", "menu", "vortex")
SS = 4                                          # drawn this much larger, then reduced

INK, FROST, BLUE, MUTED = (11, 14, 19), (241, 245, 249), (29, 155, 240), (169, 181, 194)
GREY = (226, 234, 242)


def rgba(c, a=1.0):
    return tuple(c) + (round(255 * a),)


def mix(c, d, t):
    return tuple(round(x + (y - x) * t) for x, y in zip(c, d))


class Pic:
    def __init__(self, w, h):
        self.w, self.h = w, h
        self.im = Image.new("RGBA", (w * SS, h * SS), (0, 0, 0, 0))

    def poly(self, pts, fill):
        """Lay a shape over the picture (blended, not replacing what is there)."""
        top = Image.new("RGBA", self.im.size, fill[:3] + (0,))
        ImageDraw.Draw(top).polygon([(x * SS, y * SS) for x, y in pts], fill=fill)
        # polygon() includes its far edge; the reduction hides that extra quarter pixel.
        self.im = Image.alpha_composite(self.im, top)

    def rect(self, x, y, w, h, fill):
        top = Image.new("RGBA", self.im.size, fill[:3] + (0,))
        ImageDraw.Draw(top).rectangle([x * SS, y * SS, (x + w) * SS - 1, (y + h) * SS - 1], fill=fill)
        self.im = Image.alpha_composite(self.im, top)

    def frame(self, x, y, w, h, t, fill):
        self.rect(x, y, w, t, fill)
        self.rect(x, y + h - t, w, t, fill)
        self.rect(x, y + t, t, h - 2 * t, fill)
        self.rect(x + w - t, y + t, t, h - 2 * t, fill)

    def cut(self, x, y, w, h, c, fill):
        """A box without its bottom right corner, the shape of every Vortex button and panel."""
        self.poly([(x, y), (x + w, y), (x + w, y + h - c), (x + w - c, y + h), (x, y + h)], fill)

    def line(self, pts, t, fill):
        top = Image.new("RGBA", self.im.size, fill[:3] + (0,))
        ImageDraw.Draw(top).line([(x * SS, y * SS) for x, y in pts], fill=fill, width=round(t * SS), joint="curve")
        self.im = Image.alpha_composite(self.im, top)

    def disc(self, cx, cy, r, fill):
        top = Image.new("RGBA", self.im.size, fill[:3] + (0,))
        ImageDraw.Draw(top).ellipse([(cx - r) * SS, (cy - r) * SS, (cx + r) * SS, (cy + r) * SS], fill=fill)
        self.im = Image.alpha_composite(self.im, top)

    def save(self, name):
        self.im.resize((self.w, self.h), Image.BOX).save(os.path.join(OUT, name + ".png"), optimize=True)


def buttons():
    # n(ormal), f(ocused), c(licked, also the tab that is open), d(isabled). The grey set is multiplied by a colour.
    look = {"n": rgba(mix(INK, GREY, 0.19), 0.95), "f": rgba(mix(INK, GREY, 0.32), 0.97), "c": rgba(mix(BLUE, INK, 0.28)),
            "d": rgba(mix(INK, GREY, 0.14), 0.9)}
    grey = {"n": rgba((108, 108, 108), 0.95), "f": rgba((150, 150, 150), 0.97), "c": rgba((190, 190, 190)), "d": rgba((80, 80, 80), 0.8)}
    for prefix, k in (("", 1), ("big", 2)):
        for name, set_ in (("button", look), ("buttongray", grey)):
            for state, fill in set_.items():
                p = Pic(256 * k, 64 * k)
                p.cut(3 * k, 5 * k, 250 * k, 54 * k, 14 * k, fill)
                p.save(prefix + name + "_" + state)


def boxes():
    for state, edge, fill in (("n", rgba(GREY, 0.62), rgba(INK, 0.6)), ("f", rgba(FROST), rgba(mix(INK, GREY, 0.2), 0.8)),
                              ("c", rgba(BLUE), rgba(mix(INK, BLUE, 0.4), 0.9)), ("d", rgba(GREY, 0.4), rgba(INK, 0.4))):
        on = rgba(MUTED, 0.7) if state == "d" else rgba(mix(BLUE, FROST, 0.18 if state == "f" else 0))
        for checked in (0, 1):
            p = Pic(48, 48)
            if checked:
                p.rect(7, 7, 34, 34, on)
                p.line([(14, 24), (21, 31), (34, 17)], 5, rgba(INK if state != "d" else GREY))
            else:
                p.rect(7, 7, 34, 34, fill)
                p.frame(7, 7, 34, 34, 2.5, edge)
            p.save(f"checkbox_{state}{checked}")
            p = Pic(48, 48)
            p.disc(24, 24, 17, edge if not checked else on)
            p.disc(24, 24, 14.5, rgba(mix(INK, GREY, 0.08)))
            if checked:
                p.disc(24, 24, 8.5, on)
            p.save(f"radiobutton_{state}{checked}")


def swatches():
    # Multiplied by the player colour each one stands for.
    for state, a, inset in (("n", 0.72, 16), ("f", 1.0, 13), ("c", 1.0, 16)):
        p = Pic(64, 64)
        p.rect(inset, inset, 64 - 2 * inset, 64 - 2 * inset, rgba((255, 255, 255), a))
        if state == "c":
            p.frame(7, 7, 50, 50, 4, rgba((255, 255, 255)))
        p.save("colorbutton_" + state)


def fields():
    for state in "nf":
        p = Pic(256, 64)
        p.rect(3, 6, 250, 52, rgba(mix(INK, GREY, 0.03 if state == "n" else 0.08), 0.85))
        p.frame(3, 6, 250, 52, 2, rgba(GREY, 0.2 if state == "n" else 0.35))
        p.rect(3, 55, 250, 3, rgba(BLUE) if state == "f" else rgba(GREY, 0.4))
        p.save("inputbox_" + state)
    p = Pic(256, 64)
    p.rect(6, 28, 244, 8, rgba(GREY, 0.24))
    p.save("slider_s")
    for state, c in (("n", rgba(FROST)), ("f", rgba(mix(BLUE, FROST, 0.35))), ("c", rgba(BLUE)), ("d", rgba(MUTED, 0.6))):
        p = Pic(64, 64)
        p.rect(22, 9, 20, 46, c)
        p.save("slider_" + state)
        p = Pic(64, 256)
        p.rect(22, 6, 20, 244, c if state in "fc" else rgba(GREY, 0.42))
        p.save("scrollbar_" + state) if state != "d" else None
    p = Pic(64, 256)
    p.rect(22, 0, 20, 256, rgba(GREY, 0.1))
    p.save("scrollbar_s")


def crosses():
    for state, c in (("n", rgba(MUTED)), ("f", rgba(FROST)), ("c", rgba(BLUE))):
        p = Pic(96, 96)
        p.line([(35, 35), (61, 61)], 5, c)
        p.line([(61, 35), (35, 61)], 5, c)
        p.save("closebutton_" + state)
        p = Pic(64, 64)
        p.line([(22, 22), (42, 42)], 4.5, c)
        p.line([(42, 22), (22, 42)], 4.5, c)
        p.save("clearbutton_" + state)
    p = Pic(128, 128)
    p.line([(28, 66), (54, 92), (102, 38)], 14, rgba(FROST))
    p.save("checkmark")


def panels():
    # The top quarter is the title bar. The blue part of the top line lies in the corner, so its length does not stretch.
    p = Pic(384, 384)
    p.cut(0, 0, 384, 384, 28, rgba(INK, 0.95))
    p.rect(0, 0, 384, 96, rgba(GREY, 0.05))
    p.rect(0, 94, 384, 2, rgba(GREY, 0.17))
    p.rect(0, 0, 384, 5, rgba(GREY, 0.2))
    p.rect(0, 0, 80, 5, rgba(BLUE))
    p.save("border")
    p = Pic(256, 256)
    p.rect(8, 8, 240, 240, rgba(INK, 1))
    p.frame(8, 8, 240, 240, 3, rgba(GREY, 0.3))
    p.save("tooltip")
    Image.new("RGBA", (1, 1), rgba(INK, 0.8)).save(os.path.join(OUT, "background_ingame.png"))


VALUES = {
    "COLOR_CREDITS_FUNCTION": "'0.66 0.71 0.76'", "COLOR_CREDITS_TITLE": "'0.11 0.61 0.94'",
    "COLOR_KEYGRABBER_TITLES": "'0.45 0.75 0.98'", "COLOR_LISTBOX_SELECTED": "'0.08 0.42 0.68'",
    "COLOR_LISTBOX_FOCUSED": "'0.55 0.62 0.7'", "ALPHA_LISTBOX_FOCUSED": "0.3", "FADEALPHA_LISTBOX_FOCUSED": "0.18",
    "COLOR_LISTBOX_WAITING": "'0.66 0.71 0.76'", "ALPHA_LISTBOX_BACKGROUND": "0.35",
    "COLOR_MAPLIST_AUTHOR": "'0.66 0.71 0.76'", "COLOR_MAPLIST_INCLUDEDBG": "'0.08 0.42 0.68'",
    "COLOR_SKINLIST_AUTHOR": "'0.66 0.71 0.76'", "COLOR_SERVERINFO_NAME": "'0.45 0.75 0.98'",
    "COLOR_SERVERLIST_CATEGORY": "'0.45 0.75 0.98'", "COLOR_TOOLTIP": "'1 1 1'", "ALPHA_TOOLTIP": "0.97",
    "ALPHA_HEADER": "0.7", "ALPHA_TEXT": "0.95", "ALPHA_BEHIND": "0.35", "ALPHA_DISABLED": "0.4",
    "COLOR_TEXT": "'0.93 0.95 0.98'", "COLOR_HEADER": "'0.93 0.95 0.98'",
}


def values():
    out = ["title Vortex", "author Vortex Arena"]
    with open(os.path.join(OUT, "..", "luma", "skinvalues.txt"), encoding="utf-8") as f:
        for line in f.read().splitlines():
            key = line.split(None, 1)[0] if line.strip() else ""
            if key in ("title", "author"):
                continue
            out.append(f"{key:<29} {VALUES[key]}" if key in VALUES else line)
    with open(os.path.join(OUT, "skinvalues.txt"), "w", encoding="utf-8", newline="\n") as f:
        f.write("\n".join(out) + "\n")


if __name__ == "__main__":
    os.makedirs(OUT, exist_ok=True)
    for draw in (buttons, boxes, swatches, fields, crosses, panels, values):
        draw()
    print(f"{len(os.listdir(OUT))} files in {os.path.normpath(OUT)}")
