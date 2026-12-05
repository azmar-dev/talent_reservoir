"""Draws the job card image for social posts (doc 07 §2, ADR 0017).

Runs in the sandbox because the card shows the organization's logo, an image that was uploaded (CLAUDE.md rule 1):
the logo is already a clean PNG made by images.normalize, but it is still decoded only here. Text is shaped with
raqm (FriBiDi + HarfBuzz), so Arabic and Kurdish (Sorani) are joined and laid out right to left. The font is
Vazirmatn (SIL OFL 1.1, bundled in fonts/), which covers Latin, Arabic and Kurdish letters.
"""

from __future__ import annotations

import base64
import binascii
import io
import re
import warnings
from dataclasses import dataclass
from importlib import resources

from PIL import Image, ImageDraw, ImageFont, features

SIZES = {(1200, 630), (1200, 627)}
MAX_LOGO_BYTES = 4 * 1024 * 1024
MAX_LOGO_PIXELS = 1200 * 1200  # normalized logos are at most 1200x400
HEX = re.compile(r"^#[0-9a-fA-F]{6}$")
DEFAULT_BACKGROUND = "#1F2937"  # neutral slate when the organization set no primary colour (rule 15)
DEFAULT_ACCENT = "#F59E0B"
MARGIN = 72

_FONTS = resources.files(__package__).joinpath("fonts")


class CardRejected(Exception):
    """The request cannot be drawn (bad size, colour, text or logo). The message is safe to show."""


@dataclass(frozen=True)
class CardText:
    hiring: str
    title: str
    subtitle: str
    org_name: str
    code_label: str
    code: str
    apply_label: str
    apply: str


def raqm_available() -> bool:
    return bool(features.check("raqm"))


def _font(bold: bool, size: int) -> ImageFont.FreeTypeFont:
    name = "Vazirmatn-Bold.ttf" if bold else "Vazirmatn-Regular.ttf"
    with _FONTS.joinpath(name).open("rb") as f:
        return ImageFont.truetype(io.BytesIO(f.read()), size, layout_engine=ImageFont.Layout.RAQM)


def _rgb(hex_colour: str) -> tuple[int, int, int]:
    return int(hex_colour[1:3], 16), int(hex_colour[3:5], 16), int(hex_colour[5:7], 16)


def _luminance(rgb: tuple[int, int, int]) -> float:
    def channel(c: int) -> float:
        v = c / 255
        return v / 12.92 if v <= 0.03928 else ((v + 0.055) / 1.055) ** 2.4

    r, g, b = (channel(c) for c in rgb)
    return 0.2126 * r + 0.7152 * g + 0.0722 * b


def _contrast(a: tuple[int, int, int], b: tuple[int, int, int]) -> float:
    la, lb = sorted((_luminance(a), _luminance(b)), reverse=True)
    return (la + 0.05) / (lb + 0.05)


def _text_colour(background: tuple[int, int, int]) -> tuple[int, int, int]:
    white, ink = (255, 255, 255), (17, 24, 39)
    return white if _contrast(background, white) >= _contrast(background, ink) else ink


def _clean(text: str, limit: int, field: str) -> str:
    if not isinstance(text, str):
        raise CardRejected(f"{field} must be text.")
    text = " ".join(text.split())  # one line: no control characters or newlines
    if any(ord(c) < 32 or 0x7F <= ord(c) < 0xA0 for c in text):
        raise CardRejected(f"{field} contains control characters.")
    if len(text) > limit:
        raise CardRejected(f"{field} is longer than {limit} characters.")
    return text


def _logo(data_b64: str | None) -> Image.Image | None:
    if not data_b64:
        return None
    if not isinstance(data_b64, str):
        raise CardRejected("The logo must be a base64 string.")
    try:
        raw = base64.b64decode(data_b64, validate=True)
    except (binascii.Error, ValueError):
        raise CardRejected("The logo is not valid base64.") from None
    if len(raw) > MAX_LOGO_BYTES:
        raise CardRejected("The logo is too large.")
    try:
        with Image.open(io.BytesIO(raw), formats=["PNG"]) as src:
            if src.width * src.height > MAX_LOGO_PIXELS:
                raise CardRejected("The logo dimensions are too large.")
            with warnings.catch_warnings():
                warnings.simplefilter("error", Image.DecompressionBombWarning)
                return src.convert("RGBA")
    except CardRejected:
        raise
    except Exception:  # noqa: BLE001 - any decoder failure means "not a usable logo"
        raise CardRejected("The logo is not a readable PNG.") from None


def _wrap(text: str, font: ImageFont.FreeTypeFont, width: int, direction: str) -> list[str]:
    lines: list[str] = []
    current = ""
    for word in text.split(" "):
        candidate = f"{current} {word}".strip()
        if not current or font.getlength(candidate, direction=direction) <= width:
            current = candidate
        else:
            lines.append(current)
            current = word
    if current:
        lines.append(current)
    return lines


LINE = 1.2


def _fit_title(title: str, width: int, height: int, direction: str) -> tuple[ImageFont.FreeTypeFont, list[str]]:
    """The largest size at which the title fits the box (at most three lines); else the smallest size, shortened."""
    for size in (76, 68, 60, 54, 48, 44, 40, 36):
        font = _font(True, size)
        lines = _wrap(title, font, width, direction)
        if len(lines) <= 3 and len(lines) * size * LINE <= height:
            return font, lines
    keep = max(1, min(3, int(height // (font.size * LINE))))
    if len(lines) > keep:
        lines = lines[:keep]
        lines[-1] = lines[-1].rstrip(" .,") + "…"
    return font, lines


def render(text: CardText, *, width: int, height: int, rtl: bool, lang: str, background: str | None, accent: str | None,
           logo_png_b64: str | None) -> bytes:
    if (width, height) not in SIZES:
        raise CardRejected("Unsupported card size.")
    for value, name in ((background, "background"), (accent, "accent")):
        if value is not None and (not isinstance(value, str) or not HEX.match(value)):
            raise CardRejected(f"The {name} colour must look like #1A2B3C.")
    if not raqm_available():
        raise RuntimeError("Text shaping (raqm) is not available; Arabic text cannot be drawn correctly.")
    logo = _logo(logo_png_b64)

    bg = _rgb(background or DEFAULT_BACKGROUND)
    fg = _text_colour(bg)
    acc = _rgb(accent or DEFAULT_ACCENT)
    if _contrast(acc, bg) < 2.5:  # an accent that disappears on the background: use the text colour instead
        acc = fg
    muted = tuple(int(f * 0.78 + b * 0.22) for f, b in zip(fg, bg, strict=True))

    direction = "rtl" if rtl else "ltr"
    anchor = "ra" if rtl else "la"
    language = {"ar": "ar", "ckb": "ckb"}.get(lang, "en")
    x = width - MARGIN if rtl else MARGIN
    inner = width - 2 * MARGIN

    img = Image.new("RGB", (width, height), bg)
    draw = ImageDraw.Draw(img)

    def put(at_y: int, value: str, font: ImageFont.FreeTypeFont, colour, *, ltr: bool = False) -> None:
        d = "ltr" if ltr else direction
        draw.text((x, at_y), value, font=font, fill=colour, anchor=anchor, direction=d, language=None if ltr else language)

    # Header: the logo, or the organization's name.
    y = 56
    if logo is not None:
        logo.thumbnail((320, 80), Image.Resampling.LANCZOS)
        lx = width - MARGIN - logo.width if rtl else MARGIN
        img.paste(logo, (lx, y), logo)
        y += logo.height
    elif text.org_name:
        name_font = _font(True, 34)
        put(y, text.org_name, name_font, fg)
        y += 48

    # Accent bar and "We're hiring".
    y += 28
    bar_x = width - MARGIN - 64 if rtl else MARGIN
    draw.rectangle((bar_x, y, bar_x + 64, y + 6), fill=acc)
    y += 22
    put(y, text.hiring, _font(True, 30), acc)
    y += 52

    # Footer panel position first, so the title can use exactly the space above it.
    panel_h = 112
    top = height - MARGIN + 16 - panel_h
    subtitle_h = 46 if text.subtitle else 0
    title_font, title_lines = _fit_title(text.title, inner, top - 24 - subtitle_h - y, direction)
    line_height = int(title_font.size * LINE)
    for line in title_lines:
        put(y, line, title_font, fg)
        y += line_height
    if text.subtitle:
        put(y + 4, text.subtitle, _font(False, 30), muted)

    # Footer panel: Job ID (always left to right) and how to apply.
    panel = tuple(int(f * 0.12 + b * 0.88) for f, b in zip(fg, bg, strict=True))
    draw.rounded_rectangle((MARGIN - 24, top, width - MARGIN + 24, top + panel_h), radius=18, fill=panel)
    label_font, value_font = _font(False, 24), _font(True, 36)
    put(top + 16, text.code_label, label_font, muted)
    put(top + 50, text.code, value_font, fg, ltr=True)
    if text.apply:
        # The second column: on the far side from the Job ID.
        ax = MARGIN + inner // 2 if not rtl else width - MARGIN - inner // 2
        draw.text((ax, top + 16), text.apply_label, font=label_font, fill=muted, anchor=anchor, direction=direction, language=language)
        apply_font = _font(True, 30)
        while apply_font.size > 20 and apply_font.getlength(text.apply) > inner // 2:
            apply_font = _font(True, apply_font.size - 2)
        draw.text((ax, top + 54), text.apply, font=apply_font, fill=fg, anchor=anchor, direction="ltr")

    buf = io.BytesIO()
    img.save(buf, format="PNG", optimize=True)
    return buf.getvalue()


def from_request(body: dict) -> bytes:
    """Validates the Worker's JSON and draws the card."""
    if not isinstance(body, dict):
        raise CardRejected("Expected a JSON object.")
    lang = body.get("lang", "en")
    if lang not in ("en", "ar", "ckb"):
        raise CardRejected("Unsupported language.")
    t = body.get("text") or {}
    if not isinstance(t, dict):
        raise CardRejected("text must be an object.")
    text = CardText(
        hiring=_clean(t.get("hiring", ""), 60, "hiring"),
        title=_clean(t.get("title", ""), 200, "title"),
        subtitle=_clean(t.get("subtitle", ""), 200, "subtitle"),
        org_name=_clean(t.get("org_name", ""), 120, "org_name"),
        code_label=_clean(t.get("code_label", ""), 40, "code_label"),
        code=_clean(t.get("code", ""), 40, "code"),
        apply_label=_clean(t.get("apply_label", ""), 40, "apply_label"),
        apply=_clean(t.get("apply", ""), 120, "apply"),
    )
    if not text.title or not text.code:
        raise CardRejected("A card needs a title and a Job ID.")
    width, height = body.get("width"), body.get("height")
    if not isinstance(width, int) or not isinstance(height, int):
        raise CardRejected("width and height must be numbers.")
    return render(
        text, width=width, height=height, rtl=lang in ("ar", "ckb"), lang=lang,
        background=body.get("background"), accent=body.get("accent"), logo_png_b64=body.get("logo_png"),
    )
