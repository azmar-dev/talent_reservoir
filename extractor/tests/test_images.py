import io
import struct
import zlib

import pytest
from fastapi.testclient import TestClient
from PIL import Image, PngImagePlugin

from talent_reservoir_extractor import images, main

client = TestClient(main.app)


def _image(fmt: str, size=(300, 100), color=(20, 33, 61, 255), margin=0, **save) -> bytes:
    img = Image.new("RGBA", (size[0] + 2 * margin, size[1] + 2 * margin), (0, 0, 0, 0))
    img.paste(Image.new("RGBA", size, color), (margin, margin))
    if fmt == "JPEG":
        img = img.convert("RGB")
    buf = io.BytesIO()
    img.save(buf, format=fmt, **save)
    return buf.getvalue()


def _open(png: bytes) -> Image.Image:
    img = Image.open(io.BytesIO(png))
    assert img.format == "PNG"
    return img


@pytest.mark.parametrize("fmt", ["PNG", "JPEG", "WEBP"])
def test_accepts_png_jpeg_webp_and_returns_png(fmt):
    r = client.post("/images/normalize?kind=logo", content=_image(fmt))
    assert r.status_code == 200
    assert r.headers["content-type"] == "image/png"
    img = _open(r.content)
    assert (img.width, img.height) == (int(r.headers["x-image-width"]), int(r.headers["x-image-height"]))
    assert img.mode == "RGBA"


def test_logo_is_trimmed_and_bounded():
    out = images.normalize(_image("PNG", size=(4000, 1000), margin=200), "logo")
    assert out.width <= images.LOGO_BOX[0] and out.height <= images.LOGO_BOX[1]
    assert out.width / out.height == pytest.approx(4.0, rel=0.01)  # transparent margin removed, aspect kept


def test_icon_is_square_with_padding():
    out = images.normalize(_image("PNG", size=(1000, 500)), "icon")
    assert (out.width, out.height) == (images.ICON_SIZE, images.ICON_SIZE)
    assert _open(out.png).getpixel((0, 0))[3] == 0


def test_metadata_is_not_carried_over():
    info = PngImagePlugin.PngInfo()
    info.add_text("Comment", "<script>alert(1)</script>")
    out = images.normalize(_image("PNG", pnginfo=info), "logo")
    assert b"script" not in out.png
    assert not _open(out.png).text


def test_rejects_non_images_and_svg():
    for data in [b"%PDF-1.7 not an image", b"<svg xmlns='http://www.w3.org/2000/svg'><script/></svg>", b"GIF89a" + b"\0" * 20]:
        r = client.post("/images/normalize?kind=logo", content=data)
        assert r.status_code == 422, data[:10]
        assert "PNG, JPEG or WebP" in r.json()["detail"]


def test_rejects_decompression_bomb_from_header():
    # A tiny PNG whose header claims 50 000 x 50 000 pixels: refused before decoding.
    def chunk(kind: bytes, data: bytes) -> bytes:
        return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data))

    png = b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", 50_000, 50_000, 8, 6, 0, 0, 0))
    png += chunk(b"IDAT", zlib.compress(b"\0" * 64)) + chunk(b"IEND", b"")
    r = client.post("/images/normalize?kind=icon", content=png)
    assert r.status_code == 422
    assert "too large" in r.json()["detail"]


def test_rejects_fully_transparent_logo():
    r = client.post("/images/normalize?kind=logo", content=_image("PNG", color=(0, 0, 0, 0)))
    assert r.status_code == 422


def test_rejects_oversized_body_and_unknown_kind():
    assert client.post("/images/normalize?kind=logo", content=b"\0" * (images.MAX_INPUT_BYTES + 1)).status_code == 413
    assert client.post("/images/normalize?kind=banner", content=_image("PNG")).status_code == 400
