"""Re-encodes uploaded branding images to clean PNGs (ADR 0007).

Untrusted bytes are opened only here, in the sandbox (CLAUDE.md rule 1). The output is a freshly drawn
RGBA PNG: no metadata, no extra chunks, no animation, nothing of the original container survives.
"""

from __future__ import annotations

import io
import warnings
from dataclasses import dataclass

from PIL import Image, ImageOps

MAX_INPUT_BYTES = 5 * 1024 * 1024
MAX_PIXELS = 16_000_000  # checked from the header before any pixel data is decoded (logos never need more)
ALLOWED_FORMATS = {"PNG", "JPEG", "WEBP"}

# Output bounds: logos fit a wide box (header and sign-in page, up to 4x on high-DPI screens);
# icons become a square with transparent padding.
LOGO_BOX = (1200, 400)
ICON_SIZE = 512

# Pillow's own bomb guard as a second line of defence.
Image.MAX_IMAGE_PIXELS = MAX_PIXELS


class ImageRejected(Exception):
    """A definite refusal. The message is shown to the admin who uploaded the file."""


@dataclass(frozen=True)
class Normalized:
    png: bytes
    width: int
    height: int


def normalize(data: bytes, kind: str) -> Normalized:
    if kind not in ("logo", "icon"):
        raise ValueError("kind must be 'logo' or 'icon'")
    if not data:
        raise ImageRejected("The file is empty.")
    if len(data) > MAX_INPUT_BYTES:
        raise ImageRejected("The image must be 5 MB or smaller.")

    try:
        with Image.open(io.BytesIO(data), formats=sorted(ALLOWED_FORMATS)) as src:
            if src.format not in ALLOWED_FORMATS:
                raise ImageRejected("Upload a PNG, JPEG or WebP image.")
            width, height = src.size
            if width < 1 or height < 1 or width * height > MAX_PIXELS:
                raise ImageRejected("The image dimensions are too large.")
            src.seek(0)  # first frame only (animated PNG/WebP)
            # Shrink while decoding (JPEG draft mode) and before any full-size copies, to bound memory.
            work_box = (LOGO_BOX[0] * 2, LOGO_BOX[0] * 2)
            if src.format == "JPEG":
                src.draft("RGB", work_box)
            with warnings.catch_warnings():
                warnings.simplefilter("error", Image.DecompressionBombWarning)
                src.thumbnail(work_box, Image.Resampling.BILINEAR)
            img = ImageOps.exif_transpose(src.convert("RGBA"))
    except ImageRejected:
        raise
    except (Image.DecompressionBombError, Image.DecompressionBombWarning):
        raise ImageRejected("The image dimensions are too large.") from None
    except Exception:  # noqa: BLE001 - any decoder failure means "not a usable image"
        raise ImageRejected("The file is not a readable PNG, JPEG or WebP image.") from None

    if kind == "logo":
        img = _trim_transparent(img)
        img.thumbnail(LOGO_BOX, Image.Resampling.LANCZOS)
        out = img
    else:
        img.thumbnail((ICON_SIZE, ICON_SIZE), Image.Resampling.LANCZOS)
        out = Image.new("RGBA", (ICON_SIZE, ICON_SIZE), (0, 0, 0, 0))
        out.paste(img, ((ICON_SIZE - img.width) // 2, (ICON_SIZE - img.height) // 2), img)

    # Redraw onto a fresh canvas so nothing but pixels is carried over.
    clean = Image.new("RGBA", out.size)
    clean.paste(out)
    buf = io.BytesIO()
    clean.save(buf, format="PNG", optimize=True)
    return Normalized(buf.getvalue(), clean.width, clean.height)


def _trim_transparent(img: Image.Image) -> Image.Image:
    """Drops fully transparent margins so logos line up in the header."""
    bbox = img.getchannel("A").getbbox()
    if bbox is None:
        raise ImageRejected("The image is fully transparent.")
    return img.crop(bbox)
