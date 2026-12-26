"""Composes the README's pictures (assets/readme/hero.png and compact.png) and the 1280x640 social preview
(assets/social-preview.png) from the mark and two real pictures of the panel, which the tray's own picture tests make from
invented accounts, windows and commands:

    $env:FLY_SHOT_DIR="$PWD\\shots"
    dotnet test dock/Shiftbar.Tests/Shiftbar.Tests.csproj -c Release --filter FullyQualifiedName~AgentsPaneTests
    uv run --with pillow dock/tools/make-readme-art.py shots"""
import importlib.util
import sys
from pathlib import Path

from PIL import Image, ImageDraw, ImageFilter

ROOT = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location("make_icon", Path(__file__).with_name("make-icon.py"))
icon = importlib.util.module_from_spec(spec)
spec.loader.exec_module(icon)

GROUND, TEXT, SOFT, LINE = (10, 10, 11), (240, 240, 242), (164, 164, 172), (62, 62, 67)  # the panel's own, a little darker behind it
CLIS = [("Claude Code", (232, 137, 99)), ("Codex", (243, 143, 193)), ("Grok", (180, 150, 255)), ("Antigravity", (110, 165, 255))]
SAYS = "All your coding agents, one glance."


def font(weight, size):
    return icon.font([f"C:/Windows/Fonts/{weight}.ttf", "DejaVuSans-Bold.ttf" if weight != "segoeui" else "DejaVuSans.ttf"], size)


def panel(name, width, rows=None):
    """A picture of the panel `width` wide; `rows`: only so much of its height (of the 2x picture)."""
    im = Image.open(Path(sys.argv[1]) / f"dark-{name}@2.png").convert("RGBA")
    if rows:
        im = im.crop((0, 0, im.width, rows))
    return im.resize((width, round(im.height * width / im.width)), Image.LANCZOS)


def place(img, im, xy, radius):
    """Pastes `im` with rounded corners, a hairline and a soft shadow; what goes past the picture's edge is cut."""
    x, y = xy
    mask = Image.new("L", (im.width * 4, im.height * 4), 0)
    ImageDraw.Draw(mask).rounded_rectangle((0, 0, mask.width - 1, mask.height - 1), radius * 4, fill=255)
    mask = mask.resize(im.size, Image.LANCZOS)
    shadow = Image.new("RGBA", (im.width + 160, im.height + 160), (0, 0, 0, 0))
    ImageDraw.Draw(shadow).rounded_rectangle((80, 96, 80 + im.width, 96 + im.height), radius, fill=(0, 0, 0, 200))
    shadow = shadow.filter(ImageFilter.GaussianBlur(28))
    img.paste(shadow, (x - 80, y - 80), shadow)
    img.paste(im, (x, y), mask)
    ImageDraw.Draw(img).rounded_rectangle((x, y, x + im.width - 1, y + im.height - 1), radius, outline=LINE, width=2)


def words(img, middle, top, size):
    """The mark and the name, what it is, and for which CLIs; centred on `middle`. `size`: the name's letters."""
    d = ImageDraw.Draw(img)
    name, line, small = font("segoeuib", size), font("seguisb", round(size * 0.68)), font("seguisb", round(size * 0.42))
    tile = icon.mark(round(size * 1.06))
    x = round(middle - (tile.width + size * 0.34 + d.textlength("Shiftbar", font=name)) / 2)
    img.paste(tile, (x, top), tile)
    d.text((x + tile.width + size * 0.34, top + tile.height / 2), "Shiftbar", font=name, fill=TEXT, anchor="lm")
    d.text((middle, top + size * 1.95), SAYS, font=line, fill=TEXT, anchor="mm")
    gap = size * 0.55
    x = middle - (sum(d.textlength(n, font=small) + gap for n, _ in CLIS) - gap) / 2
    for n, colour in CLIS:
        d.text((x, top + size * 2.95), n, font=small, fill=colour, anchor="lm")
        x += d.textlength(n, font=small) + gap


def hero(path):
    img = Image.new("RGB", (1600, 1182), GROUND)  # the edge cuts through the last cards: there is more
    words(img, 800, 40, 64)
    place(img, panel("readme", 1440), (80, 290), 18)
    img.save(path, optimize=True)


def compact(path):
    im = panel("readme-compact", 892, 1128)  # as far below its last card as beside it
    img = Image.new("RGB", (1600, im.height + 128), GROUND)
    place(img, im, (354, 64), 18)
    img.save(path, optimize=True)


def social(path):
    img = Image.new("RGB", (1280, 640), GROUND)
    words(img, 640, 62, 56)
    place(img, panel("readme", 1000), (140, 316), 14)
    img.save(path, optimize=True)


if __name__ == "__main__":
    hero(ROOT / "assets" / "readme" / "hero.png")
    compact(ROOT / "assets" / "readme" / "compact.png")
    social(ROOT / "assets" / "social-preview.png")
    print("wrote assets/readme/hero.png, assets/readme/compact.png, assets/social-preview.png")
