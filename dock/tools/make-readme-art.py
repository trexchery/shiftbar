"""Makes the README's films (assets/readme/*.webp), its two buttons and the 1280x640 social preview (assets/social-preview.png) from the mark and
real pictures of the panel. The tray's own tests film it, with invented accounts, windows and commands:

    $env:FLY_FILM_DIR="$PWD\\film"
    dotnet test dock/Shiftbar.Tests --filter FullyQualifiedName~Film_
    uv run --with pillow dock/tools/make-readme-art.py film"""
import importlib.util
import json
import os
import sys
from concurrent.futures import ProcessPoolExecutor
from pathlib import Path

from PIL import Image, ImageDraw, ImageFilter

ROOT = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location("make_icon", Path(__file__).with_name("make-icon.py"))
icon = importlib.util.module_from_spec(spec)
spec.loader.exec_module(icon)

GROUND, PANEL, TEXT, SOFT, LINE = (10, 10, 11), (18, 18, 19), (240, 240, 242), (164, 164, 172), (52, 52, 57)  # the panel's own, a little darker behind it
CLIS = [("Claude Code", (232, 137, 99)), ("Codex", (243, 143, 193)), ("Grok", (180, 150, 255)), ("Antigravity", (110, 165, 255))]
FPS = 30


def font(weight, size):
    return icon.font([f"C:/Windows/Fonts/{weight}.ttf", "DejaVuSans-Bold.ttf" if weight != "segoeui" else "DejaVuSans.ttf"], size)


def rounded(size, radius, corners=(True,) * 4):
    mask = Image.new("L", (size[0] * 4, size[1] * 4), 0)
    ImageDraw.Draw(mask).rounded_rectangle((0, 0, mask.width - 1, mask.height - 1), radius * 4, fill=255, corners=corners)
    return mask.resize(size, Image.LANCZOS)


def pointer(down):
    """The mouse, for a picture of the panel at twice its size; a little smaller while its button is down."""
    k, s = 8, 1.84 if down else 2
    im = Image.new("RGBA", (48 * k, 56 * k), (0, 0, 0, 0))
    q = [((6 + x * s) * k, (6 + y * s) * k) for x, y in ((0, 0), (0, 17), (4.2, 13.2), (7, 19.5), (9.8, 18.2), (7.1, 12.1), (12.6, 12.1))]
    d = ImageDraw.Draw(im)
    d.polygon(q, fill=(255, 255, 255, 255))
    d.line([*q, q[0], q[1]], fill=(20, 20, 22, 255), width=round(2.2 * k), joint="curve")
    im = im.resize((48, 56), Image.LANCZOS)
    dark = Image.new("RGBA", im.size, (0, 0, 0, 0))
    dark.putalpha(im.getchannel("A").point(lambda a: a * 0.45))
    under = Image.new("RGBA", im.size, (0, 0, 0, 0))
    under.alpha_composite(dark.filter(ImageFilter.GaussianBlur(2)), (1, 2))
    under.alpha_composite(im)
    return under


def frames(film, name, top, bottom, every=1):
    """The panel from `top` to `bottom` (in its own units) with the pointer over it: each picture once, and how long it stands."""
    arrows = pointer(False), pointer(True)
    where = json.loads((film / f"{name}.json").read_text())
    found, last = [], None
    for i in range(0, len(where), every):
        im = Image.open(film / f"{name}-{i:03}.png").convert("RGBA")
        ground = Image.new("RGBA", im.size, (*PANEL, 255))
        ground.alpha_composite(im)
        if p := where[i]:
            x, y = max(0, round(p[0] * 2) - 6), max(0, round(p[1] * 2) - 6)
            if x < im.width and y < im.height:
                ground.alpha_composite(arrows[int(p[2])], (x, y))
        im = ground.crop((0, top * 2, im.width, bottom * 2)).convert("RGB")
        if last is not None and im.tobytes() == last:
            found[-1][1] += every
        else:
            found.append([im, every])
            last = im.tobytes()
    return found


def save(path, pictures, quality=80):
    """`pictures`: each with the number of frames it stands. Whole milliseconds that add up."""
    ends, at = [0], 0
    for _, n in pictures:
        at += n
        ends.append(round(at * 1000 / FPS))
    first, *rest = [im for im, _ in pictures]
    first.save(path, save_all=True, append_images=rest, duration=[b - a for a, b in zip(ends, ends[1:])], loop=0, quality=quality, method=4)
    return f"{path.name}: {len(pictures)} pictures, {ends[-1] / 1000:.1f} s, {path.stat().st_size // 1024} KB, {first.size[0]}x{first.size[1]}"


def cut(film, name, top, bottom, every=1, width=880, still=None, under=0):
    """A part of the panel by itself, with round corners. Its end stands a while, so that it does not pull at the eye of who reads
    beside it. `still`: only the first picture, under this name; `under`: so much empty panel under it."""
    pictures = frames(film, name, top, bottom, every)
    for p in pictures if under else ():
        tall = Image.new("RGB", (p[0].width, p[0].height + under * 2), PANEL)
        tall.paste(p[0])
        p[0] = tall
    pictures[-1][1] += 3 * FPS
    if still:
        pictures = pictures[:1]
    mask = rounded(pictures[0][0].size, 20)
    for p in pictures:
        im = p[0].convert("RGBA")
        ImageDraw.Draw(im).rounded_rectangle((0, 0, im.width - 1, im.height - 1), 20, outline=LINE, width=2)
        im.putalpha(mask)
        p[0] = im.resize((width, round(im.height * width / im.width)), Image.LANCZOS)
    if still:
        path = ROOT / "assets" / "readme" / f"{still}.png"
        pictures[0][0].save(path, optimize=True)
        return f"{path.name}: {pictures[0][0].size}"
    return save(ROOT / "assets" / "readme" / f"{name}.webp", pictures)


def words(img, x, middle, size, line):
    """The mark, the name, what it is and for which CLIs, one under the other from `x`, about the height `middle`."""
    d = ImageDraw.Draw(img)
    big, name, small = font("segoeuib", size), font("segoeuib", round(size * 0.5)), font("seguisb", round(size * 0.36))
    step, tall = size * 1.16, size * (0.78 + 1.16 * len(line) + 0.77 + 1.2)
    y = middle - tall / 2
    tile = icon.mark(round(size * 0.62))
    img.paste(tile, (round(x), round(y)), tile)
    d.text((x + tile.width + size * 0.2, y + tile.height / 2), "Shiftbar", font=name, fill=TEXT, anchor="lm")
    y += size * 1.2
    for text in line:
        d.text((x - size * 0.05, y), text, font=big, fill=TEXT, anchor="la")
        y += step
    y += size * 0.72
    for row in (CLIS[:2], CLIS[2:]):
        at = x
        for n, colour in row:
            d.text((at, y), n, font=small, fill=colour, anchor="lm")
            at += d.textlength(n, font=small) + size * 0.4
        y += size * 0.56


def stage(size, words_at, panel_at, panel_size):
    """What stands still: the ground, the words and the panel's shadow."""
    img = Image.new("RGB", size, GROUND)
    x, y = panel_at
    shade = Image.new("RGBA", size, (0, 0, 0, 0))
    ImageDraw.Draw(shade).rounded_rectangle((x, y + 16, x + panel_size[0], y + panel_size[1]), 20, fill=(0, 0, 0, 210))
    img.paste(shade, (0, 0), shade.filter(ImageFilter.GaussianBlur(28)))
    words(img, *words_at)
    return img


def hero(film):
    """The words at the left; at the right the panel, whose foot goes on past the edge."""
    size, at = (1692, 1060), (752, 60)
    pictures = frames(film, "work", 0, 500)
    w, h = pictures[0][0].size
    ground = stage(size, (72, 530, 84, ("All your", "coding agents,", "one glance.")), at, (w, h))
    mask, outer = rounded((w, h), 20, (True, True, False, False)), rounded(size, 24)
    for p in pictures:
        img = ground.copy()
        panel = p[0]
        ImageDraw.Draw(panel).rounded_rectangle((0, 0, w - 1, h + 40), 20, outline=LINE, width=2)
        img.paste(panel, at, mask)
        img.putalpha(outer)
        p[0] = img
    return save(ROOT / "assets" / "readme" / "hero.webp", pictures)


def button(name, says):
    """A download button, at twice its size."""
    size, wide = 104, font("seguisb", 32)
    w = round(ImageDraw.Draw(Image.new("L", (1, 1))).textlength(says, font=wide)) + 164
    img = Image.new("RGBA", (w, size), (0, 0, 0, 0))
    img.paste((79, 91, 213, 255), (0, 0), rounded((w, size), 20))
    d = ImageDraw.Draw(img)
    x, y, ink = 62, size // 2, (255, 255, 255, 255)
    d.line([(x, y - 18), (x, y + 8)], fill=ink, width=5)
    d.line([(x - 12, y - 3), (x, y + 9), (x + 12, y - 3)], fill=ink, width=5, joint="curve")
    d.line([(x - 15, y + 19), (x + 15, y + 19)], fill=ink, width=5)
    d.text((102, y - 1), says, font=wide, fill=ink, anchor="lm")
    path = ROOT / "assets" / "readme" / f"{name}.png"
    img.save(path, optimize=True)
    return f"{path.name}: {w}x{size}"


def social(film):
    im = frames(film, "work", 0, 500)
    panel = im[len(im) // 2][0].resize((600, 682), Image.LANCZOS)
    img = stage((1280, 640), (56, 320, 62, ("All your", "coding agents,", "one glance.")), (632, 48), (600, 640))
    ImageDraw.Draw(panel).rounded_rectangle((0, 0, 599, 700), 14, outline=LINE, width=2)
    img.paste(panel, (632, 48), rounded(panel.size, 14))
    path = ROOT / "assets" / "social-preview.png"
    img.save(path, optimize=True)
    return f"{path.name}: {path.stat().st_size // 1024} KB"


if __name__ == "__main__":
    film = Path(sys.argv[1])
    jobs = [(hero, film), (social, film), (cut, film, "switch", 0, 190), (cut, film, "connect", 196, 389, 1, 880, None, 11), (cut, film, "drag", 0, 500, 2, 660), (cut, film, "drag", 280, 498, 1, 880, "agents"),
            (button, "windows", "Download for Windows 11"), (button, "mac", "Download for Mac (Apple Silicon)")]
    with ProcessPoolExecutor(min(len(jobs), int(os.environ.get("ANY_CHECK_JOBS", 3)))) as pool:
        for said in [pool.submit(*job) for job in jobs]:
            print(said.result())
