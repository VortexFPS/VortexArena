"""Draws overview.png (every variation, large and at true icon sizes) and coverage.csv from the generated .ico files."""
import io, json, subprocess
from pathlib import Path
from PIL import Image, ImageDraw, ImageFont

here = Path(__file__).parent
root = here.parent.parent
items = json.loads((here / "variants.json").read_text())
# The icon these variations were made to replace. Read from history: branding/ has since moved on to V01 Bold.
BEFORE = "04cd6cc8:branding/vortex-arena.ico"
rows = [("NOW", "Before", None)]
rows += [(v["id"], v["name"], next(here.glob(v["id"] + "-*"))) for v in items]

before = subprocess.run(["git", "-C", root, "show", BEFORE], check=True, capture_output=True).stdout

def font(size, bold=False):
    for f in (("segoeuib.ttf" if bold else "segoeui.ttf"), "DejaVuSans.ttf"):
        try: return ImageFont.truetype(f, size)
        except OSError: pass
    return ImageFont.load_default()

def frame(folder, s):
    src = folder / "vortex-arena.ico" if folder else io.BytesIO(before)
    return Image.open(src).ico.getimage((s, s)).convert("RGBA")

def lit(im):
    """Share of the icon's pixels that are clearly bright (mark, not dark tile)."""
    px = im.tobytes(); n = len(px) // 4
    return sum(1 for i in range(n) if px[i*4+3] > 128 and .2126*px[i*4] + .7152*px[i*4+1] + .0722*px[i*4+2] > 90) / n

COLS, CW, CH = 7, 300, 392
sheet = Image.new("RGB", (COLS * CW, CH * -(-len(rows) // COLS)), "#2b2d31")
d = ImageDraw.Draw(sheet)
csv = ["id,name,lit_16px,lit_32px"]
for i, (vid, name, folder) in enumerate(rows):
    x, y = i % COLS * CW, i // COLS * CH
    d.text((x + 14, y + 8), f"{vid}  {name}", font=font(19, True), fill="white")
    big = frame(folder, 256).resize((200, 200), Image.LANCZOS); sheet.paste(big, (x + 14, y + 40), big)
    # 16 and 24 px enlarged with hard pixels, to see exactly what survives
    for s, yy in ((16, 40), (24, 116)):
        z = frame(folder, s).resize((68 if s == 16 else 72,) * 2, Image.NEAREST); sheet.paste(z, (x + 222, y + yy), z)
    for k, bg in enumerate(("#101216", "#f1f3f6")):
        yy = y + 250 + k * 64
        d.rectangle((x + 14, yy, x + CW - 14, yy + 60), fill=bg)
        xx = x + 24
        for s in (48, 32, 24, 16):
            f = frame(folder, s); sheet.paste(f, (xx, yy + (60 - s) // 2), f); xx += s + 18
    csv.append(f"{vid},{name},{lit(frame(folder,16)):.3f},{lit(frame(folder,32)):.3f}")
sheet.save(here / "overview.png", optimize=True)
(here / "coverage.csv").write_text("\n".join(csv) + "\n")
print("\n".join(csv))
