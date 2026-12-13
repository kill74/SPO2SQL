#!/usr/bin/env python3
"""Render docs/assets/demo.gif — an animated terminal demo of a SPO2SQL run.

Storyboard (~14s loop):
  1. `./SPO2SQL.Console --validate-only` pre-flight succeeds (no writes).
  2. `./SPO2SQL.Console` incremental sync streams lists into SQL Server.
  3. Summary + exit code 0, then a SharePoint -> SPO2SQL -> SQL end card.

Palette matches docs/assets/demo.svg. Requires Pillow only:
  python3 tools/make-demo-gif.py
Output: docs/assets/demo.gif (800x450, ~15fps, palette-optimised).
"""

from pathlib import Path

from PIL import Image, ImageDraw, ImageFont

ROOT = Path(__file__).resolve().parent.parent
OUT = ROOT / "docs" / "assets" / "demo.gif"

W, H = 800, 450
BG = (11, 18, 32)  # #0b1220
HEADER = (17, 24, 39)  # #111827
BORDER = (30, 41, 59)  # #1e293b
TEXT = (226, 232, 240)  # #e2e8f0
SKY = (125, 211, 252)  # #7dd3fc
GREEN = (74, 222, 128)  # #4ade80
SLATE = (148, 163, 184)  # #94a3b8
DIM = (100, 116, 139)  # #64748b
RED = (248, 113, 113)
AMBER = (251, 191, 36)
TEAL = (45, 212, 191)

FONT_CANDIDATES = [
    "/usr/share/fonts/TTF/JetBrainsMonoNerdFont-Regular.ttf",
    "/usr/share/fonts/truetype/dejavu/DejaVuSansMono.ttf",
    "/usr/share/fonts/noto/NotoSansMono-Regular.ttf",
    "/usr/share/fonts/liberation/LiberationMono-Regular.ttf",
]
BOLD_CANDIDATES = [
    "/usr/share/fonts/TTF/JetBrainsMonoNerdFont-Bold.ttf",
    "/usr/share/fonts/noto/NotoSansMono-Bold.ttf",
    "/usr/share/fonts/liberation/LiberationMono-Bold.ttf",
]


def load_font(size: int, bold: bool = False) -> ImageFont.FreeTypeFont:
    candidates = (BOLD_CANDIDATES if bold else []) + FONT_CANDIDATES
    for path in candidates:
        if Path(path).exists():
            return ImageFont.truetype(path, size)
    return ImageFont.load_default()


FONT = load_font(19)
FONT_BOLD = load_font(19, bold=True)
FONT_SMALL = load_font(15)
FONT_TITLE = load_font(17)
FONT_BIG = load_font(30, bold=True)
FONT_CARD = load_font(21, bold=True)


def new_frame() -> Image.Image:
    img = Image.new("RGB", (W, H), BG)
    d = ImageDraw.Draw(img)
    d.rounded_rectangle([1, 1, W - 2, H - 2], radius=14, outline=BORDER, width=2)
    d.rectangle([1, 1, W - 1, 44], fill=HEADER)
    d.rectangle([1, 30, W - 1, 44], fill=HEADER)
    for cx, color in ((28, RED), (52, AMBER), (76, GREEN)):
        d.ellipse([cx - 6, 16, cx + 6, 28], fill=color)
    d.text(
        (W // 2, 30),
        "scheduled run — spo2sql",
        font=FONT_TITLE,
        fill=SLATE,
        anchor="mm",
    )
    return img


def draw_lines(
    img: Image.Image,
    lines: list[tuple[str, tuple, ImageFont.FreeTypeFont]],
    top: int = 66,
    leading: int = 34,
) -> None:
    d = ImageDraw.Draw(img)
    y = top
    for text, color, font in lines:
        d.text((26, y), text, font=font, fill=color)
        y += leading


PROMPT = [("$ ", GREEN, FONT_BOLD)]


# (text, color-key, bold) — colors resolved in render()
def C(key: str, text: str, bold: bool = False):
    colors = {
        "text": TEXT,
        "sky": SKY,
        "green": GREEN,
        "slate": SLATE,
        "dim": DIM,
        "teal": TEAL,
        "amber": AMBER,
    }
    return (text, colors[key], FONT_BOLD if bold else FONT)


SCENES: list[list[tuple[str, tuple, ImageFont.FreeTypeFont]]] = [
    # --- validate-only ---
    [C("text", "$ ./SPO2SQL.Console --validate-only")],
    [
        C("text", "$ ./SPO2SQL.Console --validate-only"),
        C("sky", "✓ Health checks passed (SharePoint, SQL)"),
    ],
    [
        C("text", "$ ./SPO2SQL.Console --validate-only"),
        C("sky", "✓ Health checks passed (SharePoint, SQL)"),
        C("sky", "✓ 12 lists accessible — no data written"),
    ],
    [
        C("text", "$ ./SPO2SQL.Console --validate-only"),
        C("sky", "✓ Health checks passed (SharePoint, SQL)"),
        C("sky", "✓ 12 lists accessible — no data written"),
        C("dim", ""),
        C("text", "$ ./SPO2SQL.Console"),
    ],
    # --- sync ---
    [
        C("text", "$ ./SPO2SQL.Console --validate-only"),
        C("sky", "✓ Health checks passed (SharePoint, SQL)"),
        C("sky", "✓ 12 lists accessible — no data written"),
        C("dim", ""),
        C("text", "$ ./SPO2SQL.Console"),
        C("sky", "[info] Incremental sync · 12 lists · parallel 8"),
    ],
    [
        C("text", "$ ./SPO2SQL.Console --validate-only"),
        C("sky", "✓ Health checks passed (SharePoint, SQL)"),
        C("sky", "✓ 12 lists accessible — no data written"),
        C("dim", ""),
        C("text", "$ ./SPO2SQL.Console"),
        C("sky", "[info] Incremental sync · 12 lists · parallel 8"),
        C("green", "  [ ok ] Invoices     →    316 rows"),
    ],
    [
        C("text", "$ ./SPO2SQL.Console --validate-only"),
        C("sky", "✓ Health checks passed (SharePoint, SQL)"),
        C("sky", "✓ 12 lists accessible — no data written"),
        C("dim", ""),
        C("text", "$ ./SPO2SQL.Console"),
        C("sky", "[info] Incremental sync · 12 lists · parallel 8"),
        C("green", "  [ ok ] Invoices     →    316 rows"),
        C("green", "  [ ok ] Activities   →  4,902 rows"),
    ],
    [
        C("text", "$ ./SPO2SQL.Console --validate-only"),
        C("sky", "✓ Health checks passed (SharePoint, SQL)"),
        C("sky", "✓ 12 lists accessible — no data written"),
        C("dim", ""),
        C("text", "$ ./SPO2SQL.Console"),
        C("sky", "[info] Incremental sync · 12 lists · parallel 8"),
        C("green", "  [ ok ] Invoices     →    316 rows"),
        C("green", "  [ ok ] Activities   →  4,902 rows"),
        C("green", "  [ ok ] Tasks        →  1,248 rows"),
        C("sky", "[info] Sync summary: 12/12 succeeded, 0 failed"),
    ],
    [
        C("text", "$ ./SPO2SQL.Console --validate-only"),
        C("sky", "✓ Health checks passed (SharePoint, SQL)"),
        C("sky", "✓ 12 lists accessible — no data written"),
        C("dim", ""),
        C("text", "$ ./SPO2SQL.Console"),
        C("sky", "[info] Incremental sync · 12 lists · parallel 8"),
        C("green", "  [ ok ] Invoices     →    316 rows"),
        C("green", "  [ ok ] Activities   →  4,902 rows"),
        C("green", "  [ ok ] Tasks        →  1,248 rows"),
        C("sky", "[info] Sync summary: 12/12 succeeded, 0 failed"),
        C("green", "[done] exit 0  ·  checkpoint committed", bold=True),
    ],
]


def typing_frames() -> list[Image.Image]:
    """Type the two commands character by character over the first scene lines."""
    frames: list[Image.Image] = []
    base = [C("text", "$ ./SPO2SQL.Console --validate-only")]
    cmd1 = "./SPO2SQL.Console --validate-only"
    for i in range(1, len(cmd1) + 1):
        img = new_frame()
        draw_lines(img, [C("text", "$ " + cmd1[:i])])
        frames.append(img)
    # hold, then reveal result lines step by step
    for scene in SCENES[1:4]:
        img = new_frame()
        draw_lines(img, scene)
        frames += [img] * 6
    # type second command on its line
    cmd2 = "./SPO2SQL.Console"
    prefix = SCENES[3]
    for i in range(1, len(cmd2) + 1):
        img = new_frame()
        lines = prefix[:-1] + [C("text", "$ " + cmd2[:i])]
        draw_lines(img, lines)
        frames.append(img)
    for scene in SCENES[4:]:
        img = new_frame()
        draw_lines(img, scene)
        frames += [img] * 7
    # cursor blink on final line
    for _ in range(4):
        img = new_frame()
        draw_lines(img, SCENES[-1])
        frames.append(img)
        img2 = new_frame()
        draw_lines(img2, SCENES[-1] + [C("text", "$ ▊")])
        frames.append(img2)
    return frames


def end_card() -> Image.Image:
    img = new_frame()
    d = ImageDraw.Draw(img)
    d.text((W // 2, 120), "SPO2SQL", font=FONT_BIG, fill=SKY, anchor="mm")
    d.text(
        (W // 2, 158),
        "SharePoint lists, replicated to SQL Server",
        font=FONT_CARD,
        fill=TEXT,
        anchor="mm",
    )
    boxes = [
        ("SharePoint\nOnline", SKY),
        ("SPO2SQL\nsync", GREEN),
        ("SQL\nServer", TEAL),
    ]
    bw, bh, gap, y0 = 190, 96, 36, 210
    x0 = (W - (bw * 3 + gap * 2)) // 2
    for idx, (label, color) in enumerate(boxes):
        x = x0 + idx * (bw + gap)
        d.rounded_rectangle([x, y0, x + bw, y0 + bh], radius=12, outline=color, width=3)
        d.multiline_text(
            (x + bw // 2, y0 + bh // 2),
            label,
            font=FONT_CARD,
            fill=TEXT,
            anchor="mm",
            align="center",
        )
        if idx < 2:
            ax = x + bw + 6
            ay = y0 + bh // 2
            d.line([ax, ay, ax + gap - 12, ay], fill=GREEN, width=4)
            d.polygon(
                [(ax + gap - 12, ay - 8), (ax + gap - 12, ay + 8), (ax + gap, ay)],
                fill=GREEN,
            )
    d.text(
        (W // 2, 368),
        "transactional  ·  checkpointed  ·  exit-code aware",
        font=FONT_SMALL,
        fill=SLATE,
        anchor="mm",
    )
    d.text(
        (W // 2, 398),
        "github.com/kill74/SPO2SQL",
        font=FONT_CARD,
        fill=SKY,
        anchor="mm",
    )
    return img


def main() -> None:
    frames = typing_frames()
    card = end_card()
    frames += [card] * 18  # ~1.2s end-card hold at 15fps
    OUT.parent.mkdir(parents=True, exist_ok=True)
    frames[0].save(
        OUT,
        save_all=True,
        append_images=frames[1:],
        duration=67,  # ~15fps
        loop=0,
        optimize=True,
    )
    size_kb = OUT.stat().st_size // 1024
    print(f"wrote {OUT} ({len(frames)} frames, {size_kb} KiB)")


if __name__ == "__main__":
    main()
