#!/usr/bin/env python3
"""Make the country flag pictures and the list of countries from the flag-icons package.

    curl -LO https://registry.npmjs.org/flag-icons/-/flag-icons-7.3.2.tgz && tar -xzf flag-icons-7.3.2.tgz
    python3 tools/make-country-flags.py package

Writes data/core.pk3dir/gfx/flags/<code>.png and the table in src/VortexArena.Common/Gameplay/Countries.cs.
Needs PyGObject with librsvg and pycairo (Debian: python3-gi python3-gi-cairo gir1.2-rsvg-2.0) and Pillow.
"""
import io, json, re, sys
from pathlib import Path

import cairo, gi
gi.require_version("Rsvg", "2.0")
from gi.repository import Rsvg
from PIL import Image

W, H, OVER = 48, 36, 4      # as tall as the scoreboard draws them on a 4K screen; drawn larger, then shrunk
EXTRA = {"xk", "gb-eng", "gb-nir", "gb-sct", "gb-wls"}      # not in ISO 3166-1, but people play for them

root = Path(__file__).resolve().parent.parent
package = Path(sys.argv[1])
countries = sorted((c["name"], c["code"]) for c in json.loads((package / "country.json").read_text("utf-8"))
                   if c["iso"] or c["code"] in EXTRA)

out = root / "data/core.pk3dir/gfx/flags"
out.mkdir(parents=True, exist_ok=True)
for _, code in countries:
    surface = cairo.ImageSurface(cairo.FORMAT_ARGB32, W * OVER, H * OVER)
    box = Rsvg.Rectangle()
    box.x = box.y = 0
    box.width, box.height = W * OVER, H * OVER
    Rsvg.Handle.new_from_file(str(package / "flags/4x3" / f"{code}.svg")).render_document(cairo.Context(surface), box)
    png = io.BytesIO()
    surface.write_to_png(png)
    Image.open(png).convert("RGB").resize((W, H), Image.LANCZOS).save(out / f"{code}.png", optimize=True)

source = root / "src/VortexArena.Common/Gameplay/Countries.cs"
rows = "".join(f'        ("{code}", "{name}"),\n' for name, code in countries)
text = source.read_text("utf-8")
text = re.sub(r"(// <table>\n).*?( *// </table>)", lambda m: m[1] + rows + m[2], text, flags=re.S)
source.write_text(text, "utf-8", newline="\n")
print(f"{len(countries)} flags")
