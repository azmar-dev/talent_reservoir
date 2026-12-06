"""Draws the job card image for social posts (doc 07 §2, ADR 0017, layouts ADR 0025).

Runs in the sandbox because the card shows the organization's logo, an image that was uploaded (CLAUDE.md rule 1):
the logo is already a clean PNG made by images.normalize, but it is still decoded only here. Text is shaped with
raqm (FriBiDi + HarfBuzz), so Arabic and Kurdish (Sorani) are joined and laid out right to left. The text font is
Vazirmatn (SIL OFL 1.1) and the icons come from a subset of Lucide (ISC), both bundled in fonts/.

Four built-in layouts, each in three sizes:
- classic: the brand colour as background, text aligned to the start, a footer panel with the Job ID and how to apply;
- banner: light and bold, centred: a two-colour headline ribbon, highlights with round icons, the title on a panel
  and an "apply" button;
- minimal: white, a coloured edge, a large title and quiet details;
- split: a brand-coloured panel with the logo and headline beside (or above) the job.
Every layout lays its parts out top to bottom; when they do not fit, everything shrinks a step, and below a limit
the optional parts are left out (tagline first, then highlights, details, the organization's name).
"""

from __future__ import annotations

import base64
import binascii
import io
import math
import re
import unicodedata
import warnings
from dataclasses import dataclass, field
from importlib import resources

from PIL import Image, ImageDraw, ImageFont, features

SIZES = {(1200, 630), (1200, 627), (1080, 1080), (1080, 1350)}
LAYOUTS = ("classic", "banner", "minimal", "split")
MAX_LOGO_BYTES = 4 * 1024 * 1024
MAX_LOGO_PIXELS = 1200 * 1200  # normalized logos are at most 1200x400
MAX_HIGHLIGHTS = 3
HEX = re.compile(r"^#[0-9a-fA-F]{6}$")
DEFAULT_BACKGROUND = "#1F2937"  # neutral slate when the organization set no primary colour (rule 15)
DEFAULT_ACCENT = "#F59E0B"
INK = (17, 24, 39)
WHITE = (255, 255, 255)
PAPER = (247, 249, 252)
LINE = 1.2

# Lucide code points (fonts/Lucide-Subset.ttf holds exactly these).
ICONS = {
    "target": 57728, "trending-up": 57745, "users": 57764, "heart": 57586, "star": 57718, "clock": 57479, "globe": 57576,
    "briefcase": 57442, "graduation-cap": 57908, "shield-check": 57855, "house": 57589, "rocket": 57990, "award": 57423,
    "lightbulb": 57794, "handshake": 58816, "wallet": 57860, "megaphone": 57909, "sparkles": 58386, "calendar": 57443,
    "map-pin": 57617, "mouse-pointer-click": 57632, "mail": 57615,
}
HIGHLIGHT_ICONS = set(ICONS) - {"megaphone", "mouse-pointer-click", "mail"}

_FONTS = resources.files(__package__).joinpath("fonts")
_font_cache: dict[tuple[str, int], ImageFont.FreeTypeFont] = {}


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
    tagline: str = ""
    button: str = ""


@dataclass(frozen=True)
class Show:
    logo: bool = True
    org_name: bool = True
    details: bool = True
    tagline: bool = True
    highlights: bool = True
    apply: bool = True


def raqm_available() -> bool:
    return bool(features.check("raqm"))


def _load(name: str, size: int) -> ImageFont.FreeTypeFont:
    key = (name, size)
    if key not in _font_cache:
        with _FONTS.joinpath(name).open("rb") as f:
            _font_cache[key] = ImageFont.truetype(io.BytesIO(f.read()), size, layout_engine=ImageFont.Layout.RAQM)
    return _font_cache[key]


def _font(bold: bool, size: int) -> ImageFont.FreeTypeFont:
    return _load("Vazirmatn-Bold.ttf" if bold else "Vazirmatn-Regular.ttf", max(8, int(size)))


def _icon_font(size: int) -> ImageFont.FreeTypeFont:
    return _load("Lucide-Subset.ttf", max(8, int(size)))


# ---- colours ------------------------------------------------------------------------------------------------------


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
    return WHITE if _contrast(background, WHITE) >= _contrast(background, INK) else INK


def _mix(a, b, t: float) -> tuple[int, int, int]:
    """a blended toward b by t (0..1)."""
    return tuple(int(x * (1 - t) + y * t) for x, y in zip(a, b, strict=True))


def _readable_on(colour, surface, fallback):
    """colour if it reads on surface (headings: 3:1), else fallback."""
    return colour if _contrast(colour, surface) >= 3 else fallback


# ---- input checks -------------------------------------------------------------------------------------------------


def _clean(text, limit: int, field_name: str) -> str:
    if not isinstance(text, str):
        raise CardRejected(f"{field_name} must be text.")
    text = " ".join(text.split())  # one line: no control characters or newlines
    if any(ord(c) < 32 or 0x7F <= ord(c) < 0xA0 for c in text):
        raise CardRejected(f"{field_name} contains control characters.")
    # Direction overrides and zero-width characters could make the image read differently from what was typed;
    # the direction comes from the language instead (review L2).
    if any(unicodedata.category(c) == "Cf" for c in text):
        raise CardRejected(f"{field_name} contains invisible formatting characters.")
    if len(text) > limit:
        raise CardRejected(f"{field_name} is longer than {limit} characters.")
    return text


def _logo(data_b64) -> Image.Image | None:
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


# ---- the canvas ---------------------------------------------------------------------------------------------------


@dataclass
class Canvas:
    img: Image.Image
    rtl: bool
    language: str

    def __post_init__(self) -> None:
        self.draw = ImageDraw.Draw(self.img)

    @property
    def direction(self) -> str:
        return "rtl" if self.rtl else "ltr"

    def text(self, xy, value: str, font, fill, anchor: str, *, ltr: bool = False) -> None:
        self.draw.text(xy, value, font=font, fill=fill, anchor=anchor, direction="ltr" if ltr else self.direction,
                       language=None if ltr else self.language)

    def length(self, value: str, font, *, ltr: bool = False) -> float:
        return font.getlength(value, direction="ltr" if ltr else self.direction)


def _split_long(c: Canvas, word: str, font, width: float) -> list[str]:
    """A word wider than the line (a long code or address, or text without spaces) is broken into pieces that fit."""
    if c.length(word, font) <= width:
        return [word]
    pieces, piece = [], ""
    for ch in word:
        if piece and c.length(piece + ch, font) > width:
            pieces.append(piece)
            piece = ch
        else:
            piece += ch
    return pieces + ([piece] if piece else [])


def _wrap(c: Canvas, text: str, font, width: float) -> list[str]:
    lines: list[str] = []
    current = ""
    for word in (p for w in text.split(" ") for p in _split_long(c, w, font, width)):
        candidate = f"{current} {word}".strip()
        if not current or c.length(candidate, font) <= width:
            current = candidate
        else:
            lines.append(current)
            current = word
    if current:
        lines.append(current)
    return lines


def _clip(c: Canvas, lines: list[str], font, width: float, max_lines: int) -> list[str]:
    if len(lines) <= max_lines:
        return lines
    kept = lines[:max_lines]
    last = kept[-1]
    while last and c.length(last + "…", font) > width:
        last = last[:-1]
    kept[-1] = last.rstrip(" .,،") + "…"
    return kept


@dataclass
class Box:
    """A column the parts are stacked in: x0..x1 wide, y0..y1 tall; align is "start" or "center"."""

    x0: int
    x1: int
    y0: int
    y1: int
    align: str = "start"

    @property
    def width(self) -> int:
        return self.x1 - self.x0

    def anchor_x(self, rtl: bool) -> tuple[float, str]:
        """x and the horizontal anchor letter for text in this box."""
        if self.align == "center":
            return (self.x0 + self.x1) / 2, "m"
        return (self.x1, "r") if rtl else (self.x0, "l")


# ---- parts ----------------------------------------------------------------------------------------------------------
# Each part answers how tall it is at a scale k (1.0 = designed size) and draws itself at a y.


@dataclass
class Part:
    optional: int = 0  # 0 = always; higher numbers are left out first when space runs short
    gap: float = 0  # space above, at scale 1

    def height(self, c: Canvas, box: Box, k: float) -> int:  # pragma: no cover - interface
        raise NotImplementedError

    def paint(self, c: Canvas, box: Box, y: int, k: float) -> None:  # pragma: no cover - interface
        raise NotImplementedError


@dataclass
class Text(Part):
    value: str = ""
    size: float = 30
    bold: bool = False
    colour: tuple = INK
    max_lines: int = 2
    ltr: bool = False
    caps: bool = False

    def _lines(self, c, box, k):
        font = _font(self.bold, self.size * k)
        value = self.value.upper() if self.caps and not c.rtl else self.value
        return font, _clip(c, _wrap(c, value, font, box.width), font, box.width, self.max_lines)

    def height(self, c, box, k):
        font, lines = self._lines(c, box, k)
        return int(len(lines) * font.size * LINE) if self.value else 0

    def paint(self, c, box, y, k):
        font, lines = self._lines(c, box, k)
        x, h = box.anchor_x(c.rtl)
        for line in lines:
            c.text((x, y), line, font, self.colour, h + "a", ltr=self.ltr)
            y += int(font.size * LINE)


@dataclass
class Title(Part):
    """The job title: the largest size (of the steps) at which it fits in max_lines."""

    value: str = ""
    size: float = 76
    colour: tuple = INK
    max_lines: int = 3

    def _fit(self, c, box, k):
        for step in (1.0, 0.9, 0.8, 0.7, 0.62, 0.55):
            font = _font(True, self.size * k * step)
            lines = _wrap(c, self.value, font, box.width)
            if len(lines) <= self.max_lines:
                return font, lines
        return font, _clip(c, lines, font, box.width, self.max_lines)

    def height(self, c, box, k):
        font, lines = self._fit(c, box, k)
        return int(len(lines) * font.size * LINE)

    def paint(self, c, box, y, k):
        font, lines = self._fit(c, box, k)
        x, h = box.anchor_x(c.rtl)
        for line in lines:
            c.text((x, y), line, font, self.colour, h + "a")
            y += int(font.size * LINE)


@dataclass
class Logo(Part):
    logo: Image.Image | None = None
    max_w: float = 320
    max_h: float = 80

    def _scaled(self, k):
        img = self.logo.copy()
        img.thumbnail((max(1, int(self.max_w * k)), max(1, int(self.max_h * k))), Image.Resampling.LANCZOS)
        return img

    def height(self, c, box, k):
        return self._scaled(k).height if self.logo else 0

    def paint(self, c, box, y, k):
        img = self._scaled(k)
        if box.align == "center":
            x = int((box.x0 + box.x1 - img.width) / 2)
        else:
            x = box.x1 - img.width if c.rtl else box.x0
        c.img.paste(img, (x, y), img)


@dataclass
class Bar(Part):
    """A short accent bar (classic) or a full-width hairline (minimal)."""

    colour: tuple = INK
    width: float = 64
    thick: float = 6

    def height(self, c, box, k):
        return max(2, int(self.thick * k))

    def paint(self, c, box, y, k):
        w = box.width if self.width <= 0 else int(self.width * k)
        if box.align == "center":
            x0 = int((box.x0 + box.x1 - w) / 2)
        else:
            x0 = box.x1 - w if c.rtl else box.x0
        c.draw.rectangle((x0, y, x0 + w, y + self.height(c, box, k)), fill=self.colour)


@dataclass
class Ribbon(Part):
    """The bold banner headline: two tilted ribbons (brand colour, then accent) and a megaphone at the start."""

    value: str = ""
    size: float = 62
    first: tuple = INK
    second: tuple = INK
    icon_colour: tuple = INK

    def _split(self, c, font):
        words = self.value.split(" ")
        if len(words) == 1:
            return [self.value]
        best = min(range(1, len(words)), key=lambda i: abs(c.length(" ".join(words[:i]), font) - c.length(" ".join(words[i:]), font)))
        return [" ".join(words[:best]), " ".join(words[best:])]

    def _layout(self, c, box, k):
        for step in (1.0, 0.88, 0.76, 0.66, 0.58):
            font = _font(True, self.size * k * step)
            lines = self._split(c, font)
            pad = font.size * 0.45
            widths = [c.length(line, font) + 2 * pad for line in lines]
            if max(widths) + font.size * 1.8 <= box.width:
                return font, lines, widths, pad
        # Still too wide at the smallest size (a very long word): wrap it, breaking words, onto at most two ribbons.
        room = box.width - font.size * 1.8 - 2 * pad - font.size * 0.5
        lines = _clip(c, _wrap(c, self.value, font, room), font, room, 2)
        widths = [c.length(line, font) + 2 * pad for line in lines]
        return font, lines, widths, pad

    def height(self, c, box, k):
        font, lines, _, _ = self._layout(c, box, k)
        return int(len(lines) * font.size * 1.55 + font.size * 0.5)

    def paint(self, c, box, y, k):
        font, lines, widths, pad = self._layout(c, box, k)
        row = font.size * 1.55
        icon = font.size * 1.5
        total = max(widths) + icon * 0.9
        layer = Image.new("RGBA", (int(total + font.size * 2), int(len(lines) * row + font.size * 2)), (0, 0, 0, 0))
        d = ImageDraw.Draw(layer)
        ox = font.size  # inner offset, so the rotation does not cut corners
        oy = font.size
        # The megaphone on the start side, the ribbons after it (mirrored for right-to-left text).
        for i, line in enumerate(lines):
            colour = self.first if i == 0 else self.second
            w = widths[i]
            x0 = ox + icon * 0.75 + (i * font.size * 0.5)
            if c.rtl:
                x0 = layer.width - x0 - w
            top = oy + i * row
            d.rounded_rectangle((x0, top, x0 + w, top + row * 0.92), radius=int(font.size * 0.22), fill=colour)
            d.text((x0 + w / 2, top + row * 0.46), line, font=font, fill=_text_colour(colour), anchor="mm",
                   direction=c.direction, language=c.language)
        # The megaphone faces the words: drawn on its own layer, mirrored for right-to-left text.
        mega = Image.new("RGBA", (int(icon * 1.4), int(icon * 1.4)), (0, 0, 0, 0))
        ImageDraw.Draw(mega).text((mega.width / 2, mega.height / 2), chr(ICONS["megaphone"]), font=_icon_font(icon), fill=self.icon_colour, anchor="mm")
        if c.rtl:
            mega = mega.transpose(Image.Transpose.FLIP_LEFT_RIGHT)
        ix = ox + icon * 0.4 if not c.rtl else layer.width - ox - icon * 0.4
        layer.alpha_composite(mega, (int(ix - mega.width / 2), int(oy + len(lines) * row / 2 - mega.height / 2)))
        tilted = layer.rotate(4 if not c.rtl else -4, resample=Image.Resampling.BICUBIC, expand=False)
        x = int((box.x0 + box.x1 - tilted.width) / 2) if box.align == "center" else (box.x1 - tilted.width + int(font.size) if c.rtl else box.x0 - int(font.size))
        c.img.paste(tilted, (x, y - int(font.size * 0.75)), tilted)


@dataclass
class Tagline(Part):
    """A first sentence (bold, between two rules when centred) and the rest of the tagline below it."""

    value: str = ""
    size: float = 26
    colour: tuple = INK
    lead_colour: tuple = INK
    rule_colour: tuple = INK

    def _parts(self):
        m = re.search(r"[!.؟?]\s", self.value + " ")
        if m and m.end() < len(self.value):
            return self.value[: m.end()].strip(), self.value[m.end():].strip()
        return "", self.value

    def _rest(self, c, box, k):
        font = _font(False, self.size * k)
        _, rest = self._parts()
        return font, _clip(c, _wrap(c, rest, font, box.width), font, box.width, 2)

    def height(self, c, box, k):
        lead, _ = self._parts()
        font, lines = self._rest(c, box, k)
        return int((self.size * 1.35 * k * LINE if lead else 0) + len(lines) * font.size * LINE)

    def paint(self, c, box, y, k):
        lead, _ = self._parts()
        if lead:
            lf = _font(True, self.size * 1.35 * k)
            x, h = box.anchor_x(c.rtl)
            c.text((x, y), lead, lf, self.lead_colour, h + "a")
            if box.align == "center":
                half = c.length(lead, lf) / 2 + lf.size * 0.6
                mid = y + lf.size * 0.62
                length = min(box.width / 2 - half, lf.size * 4)
                if length > lf.size:
                    c.draw.line((x - half - length, mid, x - half, mid), fill=self.rule_colour, width=max(1, int(2 * k)))
                    c.draw.line((x + half, mid, x + half + length, mid), fill=self.rule_colour, width=max(1, int(2 * k)))
            y += int(lf.size * LINE)
        font, lines = self._rest(c, box, k)
        x, h = box.anchor_x(c.rtl)
        for line in lines:
            c.text((x, y), line, font, self.colour, h + "a")
            y += int(font.size * LINE)


@dataclass
class Highlights(Part):
    """Up to three highlights: round icons over labels in columns ("columns"), or icon + label rows ("rows")."""

    items: list = field(default_factory=list)
    mode: str = "columns"
    icon_colour: tuple = INK
    text_colour: tuple = INK
    rule_colour: tuple = INK
    size: float = 22

    def height(self, c, box, k):
        if not self.items:
            return 0
        if self.mode == "rows":
            return int(len(self.items) * self.size * 1.9 * k)
        label = _font(True, self.size * k)
        col = box.width / len(self.items)
        lines = max(len(_clip(c, _wrap(c, t, label, col - 16 * k), label, col, 2)) for _, t in self.items)
        return int(self.size * 4 * k + lines * label.size * LINE)

    def paint(self, c, box, y, k):
        if self.mode == "rows":
            font = _font(True, self.size * k)
            icon = _icon_font(self.size * 1.3 * k)
            step = self.size * 1.9 * k
            room = box.width - icon.size * 1.5
            for i, (name, text) in enumerate(self.items):
                cy = y + i * step + step / 2
                text = _clip(c, _wrap(c, text, font, room), font, room, 1)[0]
                if c.rtl:
                    c.draw.text((box.x1, cy), chr(ICONS[name]), font=icon, fill=self.icon_colour, anchor="rm")
                    c.text((box.x1 - icon.size * 1.5, cy), text, font, self.text_colour, "rm")
                else:
                    c.draw.text((box.x0, cy), chr(ICONS[name]), font=icon, fill=self.icon_colour, anchor="lm")
                    c.text((box.x0 + icon.size * 1.5, cy), text, font, self.text_colour, "lm")
            return
        items = list(reversed(self.items)) if c.rtl else self.items
        col = box.width / len(items)
        r = self.size * 1.6 * k
        label = _font(True, self.size * k)
        icon = _icon_font(r * 1.05)
        for i, (name, text) in enumerate(items):
            cx = box.x0 + col * (i + 0.5)
            c.draw.ellipse((cx - r, y, cx + r, y + 2 * r), outline=self.icon_colour, width=max(2, int(3 * k)))
            c.draw.text((cx, y + r), chr(ICONS[name]), font=icon, fill=self.icon_colour, anchor="mm")
            ly = y + 2 * r + self.size * 0.6 * k
            for line in _clip(c, _wrap(c, text, label, col - 16 * k), label, col, 2):
                c.text((cx, ly), line, label, self.text_colour, "ma")
                ly += int(label.size * LINE)
            if i:
                sx = box.x0 + col * i
                c.draw.line((sx, y + r * 0.2, sx, y + self.height(c, box, k)), fill=self.rule_colour, width=max(1, int(2 * k)))


@dataclass
class Panel(Part):
    """The job title and details on a filled, rounded panel (banner)."""

    title: str = ""
    details: str = ""
    fill: tuple = INK
    size: float = 44

    def _fonts(self, c, box, k):
        inner = box.width - 48 * k
        for step in (1.0, 0.88, 0.76, 0.66):
            tf = _font(True, self.size * k * step)
            lines = _wrap(c, self.title, tf, inner)
            if len(lines) <= 2:
                break
        return tf, _clip(c, lines, tf, inner, 2), _font(False, self.size * 0.55 * k)

    def height(self, c, box, k):
        tf, lines, df = self._fonts(c, box, k)
        return int(28 * k * 2 + len(lines) * tf.size * LINE + (df.size * LINE if self.details else 0))

    def paint(self, c, box, y, k):
        tf, lines, df = self._fonts(c, box, k)
        h = self.height(c, box, k)
        c.draw.rounded_rectangle((box.x0, y, box.x1, y + h), radius=int(22 * k), fill=self.fill)
        fg = _text_colour(self.fill)
        cx = (box.x0 + box.x1) / 2
        ty = y + 28 * k
        for line in lines:
            c.text((cx, ty), line, tf, fg, "ma")
            ty += int(tf.size * LINE)
        if self.details:
            c.text((cx, ty), self.details, df, _mix(fg, self.fill, 0.18), "ma")


@dataclass
class Button(Part):
    """A rounded "apply" button: a pointer icon, the button's words and the careers address under them."""

    label: str = ""
    apply: str = ""
    fill: tuple = INK
    size: float = 30

    def _fonts(self, k):
        return _font(True, self.size * k), _font(True, self.size * 0.95 * k)

    def height(self, c, box, k):
        lf, af = self._fonts(k)
        return int(lf.size * LINE + (af.size * LINE if self.apply else 0) + 30 * k)

    def paint(self, c, box, y, k):
        lf, af = self._fonts(k)
        h = self.height(c, box, k)
        icon = _icon_font(lf.size * 1.4)
        text_w = max(c.length(self.label, lf), c.length(self.apply, af, ltr=True) if self.apply else 0)
        while text_w + icon.size * 2.2 > box.width and af.size > 14:
            af = _font(True, af.size - 2)
            text_w = max(c.length(self.label, lf), c.length(self.apply, af, ltr=True) if self.apply else 0)
        w = min(box.width, text_w + icon.size * 2.4 + 40 * k)
        if box.align == "center":
            x0 = (box.x0 + box.x1 - w) / 2
        else:
            x0 = box.x1 - w if c.rtl else box.x0
        c.draw.rounded_rectangle((x0, y, x0 + w, y + h), radius=int(h / 2), fill=self.fill)
        fg = _text_colour(self.fill)
        ix = x0 + w - icon.size * 0.9 if c.rtl else x0 + icon.size * 0.9
        c.draw.text((ix, y + h / 2), chr(ICONS["mouse-pointer-click"]), font=icon, fill=fg, anchor="mm")
        tx = x0 + w / 2 + (-icon.size * 0.6 if c.rtl else icon.size * 0.6)
        ty = y + 15 * k
        c.text((tx, ty), self.label, lf, fg, "ma")
        if self.apply:
            c.text((tx, ty + lf.size * LINE), self.apply, af, fg, "ma", ltr=True)


@dataclass
class CodeLine(Part):
    """ "Job ID: CODE" on one line (the code always left to right)."""

    label: str = ""
    code: str = ""
    colour: tuple = INK
    code_colour: tuple = INK
    size: float = 26

    def height(self, c, box, k):
        return int(self.size * k * LINE)

    def paint(self, c, box, y, k):
        lf, cf = _font(False, self.size * k), _font(True, self.size * k)
        label = f"{self.label}:" if self.label else ""
        gap = self.size * 0.4 * k
        lw, cw = (c.length(label, lf) if label else 0), c.length(self.code, cf, ltr=True)
        total = lw + gap + cw
        if box.align == "center":
            start = (box.x0 + box.x1 - total) / 2
        else:
            start = box.x1 - total if c.rtl else box.x0
        if c.rtl:  # label on the right, code on its left
            c.text((start + total, y), label, lf, self.colour, "ra")
            c.text((start, y), self.code, cf, self.code_colour, "la", ltr=True)
        else:
            c.text((start, y), label, lf, self.colour, "la")
            c.text((start + lw + gap, y), self.code, cf, self.code_colour, "la", ltr=True)


@dataclass
class Footer(Part):
    """Classic footer panel: the Job ID and, on the far side, how to apply."""

    text: CardText | None = None
    fill: tuple = INK
    fg: tuple = INK
    muted: tuple = INK
    show_apply: bool = True

    def height(self, c, box, k):
        return int(112 * k)

    def paint(self, c, box, y, k):
        t = self.text
        h = self.height(c, box, k)
        c.draw.rounded_rectangle((box.x0 - 24 * k, y, box.x1 + 24 * k, y + h), radius=int(18 * k), fill=self.fill)
        label_font, value_font = _font(False, 24 * k), _font(True, 36 * k)
        x = box.x1 if c.rtl else box.x0
        a = "ra" if c.rtl else "la"
        c.text((x, y + 16 * k), t.code_label, label_font, self.muted, a)
        c.text((x, y + 50 * k), t.code, value_font, self.fg, a, ltr=True)
        if self.show_apply and t.apply:
            ax = box.x0 + box.width // 2 if not c.rtl else box.x1 - box.width // 2
            c.text((ax, y + 16 * k), t.apply_label, label_font, self.muted, a)
            apply_font = _font(True, 30 * k)
            while apply_font.size > 16 and c.length(t.apply, apply_font, ltr=True) > box.width // 2:
                apply_font = _font(True, apply_font.size - 2)
            c.text((ax, y + 54 * k), t.apply, apply_font, self.fg, a, ltr=True)


GROW = (1.5, 1.4, 1.3, 1.2, 1.1)
SHRINK = (1.0, 0.92, 0.85, 0.78, 0.7, 0.63)


def _place(c: Canvas, box: Box, parts: list[Part], k: float, valign: str, spread_cap: float) -> bool:
    heights = [p.height(c, box, k) for p in parts]
    gaps = [int(p.gap * k) if h else 0 for p, h in zip(parts, heights, strict=True)]
    spare = box.y1 - box.y0 - sum(heights) - sum(gaps)
    if spare < 0:
        return False
    shown = [i for i, h in enumerate(heights) if h]
    extra = 0
    if valign == "spread" and len(shown) > 1:
        extra = min(spare // (len(shown) - 1), int(spread_cap * k))
        spare -= extra * (len(shown) - 1)
    y = box.y0 + (spare // 2 if valign in ("middle", "spread") else 0)
    for n, (p, h, g) in enumerate(zip(parts, heights, gaps, strict=True)):
        if h:
            y += g + (extra if shown and n != shown[0] else 0)
            p.paint(c, box, y, k)
            y += h
    return True


def _stack(c: Canvas, box: Box, parts: list[Part], *, valign: str = "spread", scales=GROW + SHRINK, floor: float = 0.85,
           spread_cap: float = 48) -> None:
    """Lays the parts out in the box at the largest scale at which they fit.

    Below `floor` the optional parts go first (the highest `optional` number first), so the rest keeps a readable
    size; only when nothing is left to leave out does it shrink further. valign: "top", "middle", or "spread" (the
    space left over is shared between the gaps, up to spread_cap each, then the rest centres)."""
    parts = [p for p in parts if p is not None]
    comfortable = [k for k in scales if k >= floor] or [scales[0]]
    while True:
        if any(_place(c, box, parts, k, valign, spread_cap) for k in comfortable):
            return
        droppable = [p for p in parts if p.optional]
        if not droppable:
            break
        parts.remove(max(droppable, key=lambda p: p.optional))
    for k in [k for k in scales if k < floor]:
        if _place(c, box, parts, k, valign, spread_cap):
            return
    _place(c, Box(box.x0, box.x1, box.y0, 10**6, box.align), parts, scales[-1], "top", 0)  # last resort: may overflow


# ---- layouts --------------------------------------------------------------------------------------------------------


@dataclass
class Spec:
    text: CardText
    show: Show
    highlights: list
    logo: Image.Image | None
    primary: tuple
    accent: tuple
    width: int
    height: int

    @property
    def landscape(self) -> bool:
        return self.width / self.height > 1.5

    @property
    def s(self) -> float:
        """Scale of the design: 1.0 at 1200 wide."""
        return self.width / 1200


def _classic(c: Canvas, sp: Spec) -> None:
    bg = sp.primary
    fg = _text_colour(bg)
    acc = sp.accent if _contrast(sp.accent, bg) >= 2.5 else fg
    muted = _mix(fg, bg, 0.22)
    c.draw.rectangle((0, 0, sp.width, sp.height), fill=bg)
    m = int(72 * sp.s)
    footer_h = int(112 * sp.s)
    t = sp.text
    footer = Box(m, sp.width - m, sp.height - m + int(16 * sp.s) - footer_h, sp.height - m + int(16 * sp.s))
    Footer(text=t, fill=_mix(bg, fg, 0.12), fg=fg, muted=muted, show_apply=sp.show.apply).paint(c, footer, footer.y0, sp.s)
    head = []
    if sp.show.logo and sp.logo is not None:
        head.append(Logo(logo=sp.logo, max_w=320 * sp.s, max_h=80 * sp.s))
    elif sp.show.org_name and t.org_name:
        head.append(Text(value=t.org_name, size=34 * sp.s, bold=True, colour=fg, max_lines=1, optional=4))
    parts = head + [
        Bar(colour=acc, width=64 * sp.s, thick=6 * sp.s, gap=28 * sp.s),
        Text(value=t.hiring, size=30 * sp.s, bold=True, colour=acc, max_lines=1, gap=16 * sp.s),
        Title(value=t.title, size=(76 if sp.landscape else 84) * sp.s, colour=fg, gap=20 * sp.s),
        Text(value=t.subtitle, size=30 * sp.s, colour=muted, max_lines=1, gap=8 * sp.s, optional=3) if sp.show.details else None,
        Text(value=t.tagline, size=26 * sp.s, colour=muted, max_lines=3, gap=24 * sp.s, optional=5) if sp.show.tagline else None,
        Highlights(items=sp.highlights, mode="rows", icon_colour=acc, text_colour=fg, size=24 * sp.s, gap=24 * sp.s, optional=4)
        if sp.show.highlights and sp.highlights else None,
    ]
    _stack(c, Box(m, sp.width - m, int(56 * sp.s), footer.y0 - int(24 * sp.s)), parts, valign="top" if sp.landscape else "spread", spread_cap=90)


WAVE_RISE = 0.035  # how far above its base line a wave reaches, as a share of the card's height


def _paper_waves(c: Canvas, sp: Spec, top: float) -> None:
    """Soft waves in the brand colour along the bottom of a light card."""
    w, h = sp.width, sp.height
    for i, (shade, amp) in enumerate(((0.75, WAVE_RISE), (0.0, WAVE_RISE * 0.7))):
        colour = _mix(sp.primary, WHITE, shade)
        base = top + i * h * 0.03
        pts = [(x, base + math.sin(x / w * math.pi * 1.6 + i) * h * amp) for x in range(0, w + 10, 10)]
        c.draw.polygon(pts + [(w, h), (0, h)], fill=colour)


def _banner(c: Canvas, sp: Spec) -> None:
    c.draw.rectangle((0, 0, sp.width, sp.height), fill=PAPER)
    t = sp.text
    heading = _readable_on(sp.primary, PAPER, INK)
    muted = _mix(INK, PAPER, 0.35)
    second = sp.accent if _contrast(sp.accent, PAPER) >= 1.6 else _mix(sp.primary, INK, 0.4)
    button_fill = sp.primary if _contrast(sp.primary, PAPER) >= 1.6 else INK
    wave_top = sp.height * (0.93 if sp.landscape else 0.88)
    clear = int(wave_top - sp.height * WAVE_RISE) - int(12 * sp.s)  # content stays above the highest wave
    _paper_waves(c, sp, wave_top)
    s = sp.s
    logo = None
    if sp.show.logo and sp.logo is not None:
        logo = Logo(logo=sp.logo, max_w=360 * s, max_h=(110 if not sp.landscape else 80) * s)
    elif sp.show.org_name and t.org_name:
        logo = Text(value=t.org_name, size=44 * s, bold=True, colour=heading, max_lines=1, optional=4)
    ribbon = Ribbon(value=t.hiring, size=(56 if sp.landscape else 70) * s, first=sp.primary if _contrast(sp.primary, PAPER) >= 1.6 else INK,
                    second=second, icon_colour=heading, gap=30 * s)
    tagline = Tagline(value=t.tagline, size=24 * s, colour=muted, lead_colour=heading, rule_colour=heading, gap=26 * s, optional=5) if sp.show.tagline and t.tagline else None
    highlights = Highlights(items=sp.highlights, icon_colour=heading, text_colour=heading, rule_colour=_mix(heading, PAPER, 0.7),
                            size=21 * s, gap=28 * s, optional=4) if sp.show.highlights and sp.highlights else None
    panel = Panel(title=t.title, details=t.subtitle if sp.show.details else "", fill=button_fill, size=44 * s, gap=26 * s)
    code = CodeLine(label=t.code_label, code=t.code, colour=muted, code_colour=heading, gap=14 * s)
    button = Button(label=t.button or t.apply_label, apply=t.apply if sp.show.apply else "", fill=button_fill, size=28 * s, gap=18 * s)
    m = int(64 * s)
    if sp.landscape:
        mid = sp.width // 2
        start, end = (m, mid - m // 2), (mid + m // 2, sp.width - m)
        if c.rtl:  # the brand on the right (the reading start), the job on the left
            start, end = end, start
        _stack(c, Box(*start, int(40 * s), clear, align="center"), [logo, ribbon, tagline, highlights])
        _stack(c, Box(*end, int(40 * s), clear, align="center"), [panel, code, button], valign="middle")
        return
    _stack(c, Box(m, sp.width - m, int(56 * s), clear, align="center"),
           [logo, ribbon, tagline, highlights, panel, code, button])


def _minimal(c: Canvas, sp: Spec) -> None:
    c.draw.rectangle((0, 0, sp.width, sp.height), fill=WHITE)
    t = sp.text
    s = sp.s
    edge = int(18 * s)
    accent_line = sp.primary if _contrast(sp.primary, WHITE) >= 1.4 else sp.accent
    if c.rtl:
        c.draw.rectangle((sp.width - edge, 0, sp.width, sp.height), fill=accent_line)
    else:
        c.draw.rectangle((0, 0, edge, sp.height), fill=accent_line)
    heading = _readable_on(sp.primary, WHITE, INK)
    muted = (100, 116, 139)
    m = int(84 * s)
    head = []
    if sp.show.logo and sp.logo is not None:
        head.append(Logo(logo=sp.logo, max_w=260 * s, max_h=64 * s))
    elif sp.show.org_name and t.org_name:
        head.append(Text(value=t.org_name, size=26 * s, bold=True, colour=muted, max_lines=1, optional=4, caps=True))
    foot = 24 * s * (1.0 if sp.landscape else 1.25)
    bottom = [
        Bar(colour=(226, 232, 240), width=0, thick=2 * s, gap=28 * s),
        CodeLine(label=t.code_label, code=t.code, colour=muted, code_colour=INK, size=foot, gap=18 * s),
        Text(value=f"{t.apply_label}: {t.apply}" if t.apply_label else t.apply, size=foot, colour=INK, max_lines=1, gap=6 * s, ltr=not c.rtl)
        if sp.show.apply and t.apply else None,
    ]
    parts = head + [
        Text(value=t.hiring, size=26 * s, bold=True, colour=heading, max_lines=1, gap=30 * s, caps=True),
        Title(value=t.title, size=(80 if sp.landscape else 92) * s, colour=INK, gap=10 * s),
        Text(value=t.subtitle, size=30 * s, colour=muted, max_lines=1, gap=6 * s, optional=3) if sp.show.details else None,
        Text(value=t.tagline, size=26 * s, colour=muted, max_lines=3, gap=26 * s, optional=5) if sp.show.tagline else None,
        Highlights(items=sp.highlights, mode="rows", icon_colour=heading, text_colour=INK, size=24 * s, gap=22 * s, optional=4)
        if sp.show.highlights and sp.highlights else None,
    ]
    footer_h = sum(p.height(c, Box(m, sp.width - m, 0, 0), s) + int(p.gap * s) for p in bottom if p is not None)
    _stack(c, Box(m, sp.width - m, sp.height - m - footer_h + int(12 * s), sp.height - int(40 * s)), bottom, valign="top", scales=(1.0,))
    _stack(c, Box(m, sp.width - m, int(64 * s), sp.height - m - footer_h), parts, valign="top" if sp.landscape else "spread", spread_cap=90)


def _split(c: Canvas, sp: Spec) -> None:
    c.draw.rectangle((0, 0, sp.width, sp.height), fill=WHITE)
    t = sp.text
    s = sp.s
    panel_fg = _text_colour(sp.primary)
    accent_on_panel = sp.accent if _contrast(sp.accent, sp.primary) >= 2.5 else panel_fg
    heading = _readable_on(sp.primary, WHITE, INK)
    muted = (100, 116, 139)
    m = int(56 * s)
    if sp.landscape:
        pw = int(sp.width * 0.4)
        px0, px1 = (sp.width - pw, sp.width) if c.rtl else (0, pw)
        c.draw.rectangle((px0, 0, px1, sp.height), fill=sp.primary)
        brand_box = Box(px0 + m, px1 - m, m, sp.height - m)
        job_box = Box((m if c.rtl else pw + m), (sp.width - pw - m if c.rtl else sp.width - m), m, sp.height - m)
    else:
        ph = int(sp.height * 0.36)
        c.draw.rectangle((0, 0, sp.width, ph), fill=sp.primary)
        brand_box = Box(m + int(16 * s), sp.width - m - int(16 * s), m, ph - m)
        job_box = Box(m + int(16 * s), sp.width - m - int(16 * s), ph + m, sp.height - m)
    # A large, faint megaphone behind the brand side.
    big = _icon_font(int(min(brand_box.width, brand_box.y1 - brand_box.y0) * 0.55))
    corner = (brand_box.x0 + big.size * 0.35, brand_box.y1 - big.size * 0.3) if c.rtl else (brand_box.x1 - big.size * 0.35, brand_box.y1 - big.size * 0.3)
    c.draw.text(corner, chr(ICONS["megaphone"]), font=big, fill=_mix(sp.primary, panel_fg, 0.14), anchor="mm")
    brand = []
    if sp.show.logo and sp.logo is not None:
        brand.append(Logo(logo=sp.logo, max_w=280 * s, max_h=80 * s))
    elif sp.show.org_name and t.org_name:
        brand.append(Text(value=t.org_name, size=32 * s, bold=True, colour=panel_fg, max_lines=1, optional=4))
    brand += [
        Bar(colour=accent_on_panel, width=64 * s, thick=6 * s, gap=28 * s),
        Title(value=t.hiring, size=64 * s, colour=panel_fg, max_lines=3, gap=16 * s),
    ]
    _stack(c, brand_box, brand, valign="middle")
    parts = [
        Title(value=t.title, size=(60 if sp.landscape else 76) * s, colour=INK),
        Text(value=t.subtitle, size=28 * s, colour=muted, max_lines=1, gap=8 * s, optional=3) if sp.show.details else None,
        Text(value=t.tagline, size=24 * s, colour=muted, max_lines=3, gap=20 * s, optional=5) if sp.show.tagline else None,
        Highlights(items=sp.highlights, mode="rows", icon_colour=heading, text_colour=INK, size=22 * s, gap=18 * s, optional=4)
        if sp.show.highlights and sp.highlights else None,
        CodeLine(label=t.code_label, code=t.code, colour=muted, code_colour=INK, size=24 * s, gap=22 * s),
        Button(label=t.button or t.apply_label, apply=t.apply if sp.show.apply else "", fill=sp.primary if _contrast(sp.primary, WHITE) >= 1.6 else INK,
               size=24 * s, gap=16 * s),
    ]
    _stack(c, job_box, parts, valign="middle")


_DRAW = {"classic": _classic, "banner": _banner, "minimal": _minimal, "split": _split}


def render(text: CardText, *, width: int, height: int, rtl: bool, lang: str, background: str | None, accent: str | None,
           logo_png_b64: str | None, layout: str = "classic", show: Show | None = None, highlights: list | None = None) -> bytes:
    if (width, height) not in SIZES:
        raise CardRejected("Unsupported card size.")
    if layout not in LAYOUTS:
        raise CardRejected("Unknown layout.")
    for value, name in ((background, "background"), (accent, "accent")):
        if value is not None and (not isinstance(value, str) or not HEX.match(value)):
            raise CardRejected(f"The {name} colour must look like #1A2B3C.")
    if not raqm_available():
        raise RuntimeError("Text shaping (raqm) is not available; Arabic text cannot be drawn correctly.")
    spec = Spec(
        text=text, show=show or Show(), highlights=highlights or [], logo=_logo(logo_png_b64),
        primary=_rgb(background or DEFAULT_BACKGROUND), accent=_rgb(accent or DEFAULT_ACCENT), width=width, height=height,
    )
    canvas = Canvas(Image.new("RGB", (width, height), WHITE), rtl=rtl, language={"ar": "ar", "ckb": "ckb"}.get(lang, "en"))
    _DRAW[layout](canvas, spec)
    buf = io.BytesIO()
    canvas.img.save(buf, format="PNG", optimize=True)
    return buf.getvalue()


def _show(raw) -> Show:
    if raw is None:
        return Show()
    if not isinstance(raw, dict):
        raise CardRejected("show must be an object.")
    values = {}
    for name in Show.__dataclass_fields__:
        v = raw.get(name, True)
        if not isinstance(v, bool):
            raise CardRejected(f"show.{name} must be true or false.")
        values[name] = v
    return Show(**values)


def _highlights(raw) -> list:
    if raw is None:
        return []
    if not isinstance(raw, list) or len(raw) > MAX_HIGHLIGHTS:
        raise CardRejected(f"highlights must be a list of at most {MAX_HIGHLIGHTS}.")
    out = []
    for i, h in enumerate(raw):
        if not isinstance(h, dict) or h.get("icon") not in HIGHLIGHT_ICONS:
            raise CardRejected(f"highlights[{i}] needs a known icon.")
        label = _clean(h.get("label", ""), 40, f"highlights[{i}].label")
        if label:
            out.append((h["icon"], label))
    return out


def from_request(body: dict) -> bytes:
    """Validates the Worker's JSON and draws the card."""
    if not isinstance(body, dict):
        raise CardRejected("Expected a JSON object.")
    lang = body.get("lang", "en")
    if lang not in ("en", "ar", "ckb"):
        raise CardRejected("Unsupported language.")
    layout = body.get("layout", "classic")
    if layout not in LAYOUTS:
        raise CardRejected("Unknown layout.")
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
        tagline=_clean(t.get("tagline", ""), 160, "tagline"),
        button=_clean(t.get("button", ""), 30, "button"),
    )
    if not text.title or not text.code:
        raise CardRejected("A card needs a title and a Job ID.")
    width, height = body.get("width"), body.get("height")
    if not isinstance(width, int) or not isinstance(height, int):
        raise CardRejected("width and height must be numbers.")
    return render(
        text, width=width, height=height, rtl=lang in ("ar", "ckb"), lang=lang,
        background=body.get("background"), accent=body.get("accent"), logo_png_b64=body.get("logo_png"),
        layout=layout, show=_show(body.get("show")), highlights=_highlights(body.get("highlights")),
    )
