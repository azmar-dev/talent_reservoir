"""Job card images for social posts (ADR 0017)."""

import base64
import io

import pytest
from fastapi.testclient import TestClient
from PIL import Image

from talent_reservoir_extractor import cards, main

client = TestClient(main.app)

TEXT = {
    "hiring": "We're hiring", "title": "Senior Accountant", "subtitle": "Erbil · Full time", "org_name": "Example Group",
    "code_label": "Job ID", "code": "HR-2026-0014-B", "apply_label": "Apply", "apply": "careers@example.com",
}


def _logo(fmt="PNG", size=(400, 120)) -> str:
    buf = io.BytesIO()
    Image.new("RGBA", size, (255, 255, 255, 255)).convert("RGB" if fmt == "JPEG" else "RGBA").save(buf, format=fmt)
    return base64.b64encode(buf.getvalue()).decode()


def _req(**over):
    body = {"lang": "en", "width": 1200, "height": 630, "background": "#0B6E4F", "accent": "#F59E0B", "logo_png": _logo(), "text": dict(TEXT)}
    body.update(over)
    return body


@pytest.mark.parametrize("width,height", [(1200, 630), (1200, 627)])
def test_draws_a_png_of_the_requested_size(width, height):
    r = client.post("/images/job-card", json=_req(width=width, height=height))
    assert r.status_code == 200
    assert r.headers["content-type"] == "image/png"
    assert (r.headers["x-image-width"], r.headers["x-image-height"]) == (str(width), str(height))
    with Image.open(io.BytesIO(r.content)) as img:
        assert img.format == "PNG" and img.size == (width, height)
        assert not set(img.info) - {"dpi"}  # no text chunks carried over


def test_arabic_and_kurdish_are_drawn_right_to_left():
    assert cards.raqm_available()  # without raqm, Arabic letters would not join
    text = dict(TEXT, title="محاسب أول", hiring="نحن نوظّف", subtitle="أربيل", code_label="رقم الوظيفة", apply_label="للتقديم")
    for lang in ("ar", "ckb"):
        png = cards.from_request(_req(lang=lang, logo_png=None, text=text))
        with Image.open(io.BytesIO(png)) as img:
            rgb = img.convert("RGB")
            # The title is right-aligned: ink in the right part of the title band, none on the far left.
            band = rgb.crop((0, 230, 1200, 320))
            bg = rgb.getpixel((5, 5))
            columns = [x for x in range(0, 1200, 4) if any(band.getpixel((x, y)) != bg for y in range(0, 90, 3))]
            assert columns and min(columns) > 500 and max(columns) > 1000


def test_long_titles_fit_above_the_footer():
    png = cards.from_request(_req(text=dict(TEXT, title="Very long title " * 12)))
    assert Image.open(io.BytesIO(png)).size == (1200, 630)


@pytest.mark.parametrize("change,detail", [
    ({"width": 4000}, "size"),
    ({"background": "red"}, "colour"),
    ({"accent": "#12345"}, "colour"),
    ({"lang": "fr"}, "language"),
    ({"logo_png": "not base64!"}, "base64"),
    ({"logo_png": _logo("JPEG")}, "PNG"),
    ({"logo_png": _logo(size=(4000, 4000))}, "too large"),
    ({"text": dict(TEXT, title="")}, "title"),
    ({"text": dict(TEXT, code="")}, "Job ID"),
    ({"text": dict(TEXT, title="x" * 201)}, "longer"),
    ({"text": dict(TEXT, apply="a\u0080b")}, "control"),
    ({"background": 123}, "colour"),
    ({"logo_png": ["x"]}, "base64 string"),
    ({"lang": ["en"]}, "language"),
])
def test_rejects_bad_requests(change, detail):
    r = client.post("/images/job-card", json=_req(**change))
    assert r.status_code == 422
    assert detail in r.json()["detail"]


def test_rejects_bodies_that_are_not_json_or_too_large():
    assert client.post("/images/job-card", content=b"{nope", headers={"content-type": "application/json"}).status_code == 400
    deep = b"[" * 100_000 + b"]" * 100_000
    assert client.post("/images/job-card", content=deep, headers={"content-type": "application/json"}).status_code == 400
    assert client.post("/images/job-card", content=b"x" * (main.MAX_CARD_REQUEST_BYTES + 1)).status_code == 413


def test_a_light_background_gets_dark_text():
    png = cards.from_request(_req(background="#FFFFFF", accent="#FFFF00", logo_png=None))
    with Image.open(io.BytesIO(png)) as img:
        dark = sum(img.convert("L").histogram()[:60])
        assert dark > 2000  # dark ink on white; a pale-yellow accent falls back to the text colour


# ---- layouts (ADR 0025) -------------------------------------------------------------------------------------------

HIGHLIGHTS = [{"icon": "target", "label": "Meaningful work"}, {"icon": "trending-up", "label": "Growth"}, {"icon": "users", "label": "Team"}]
FULL = dict(TEXT, tagline="Join our team! We grow together.", button="Apply now")


@pytest.mark.parametrize("layout", cards.LAYOUTS)
@pytest.mark.parametrize("width,height", [(1200, 630), (1200, 627), (1080, 1080), (1080, 1350)])
@pytest.mark.parametrize("lang", ["en", "ckb"])
def test_every_layout_draws_every_size_in_both_directions(layout, width, height, lang):
    text = FULL if lang == "en" else dict(FULL, title="ژمێریاری باڵا", hiring="کارمەند دادەمەزرێنین", tagline="ببە بە بەشێک لە تیمەکەمان!")
    r = client.post("/images/job-card", json=_req(layout=layout, width=width, height=height, lang=lang, text=text, highlights=HIGHLIGHTS))
    assert r.status_code == 200, r.text
    with Image.open(io.BytesIO(r.content)) as img:
        assert img.size == (width, height)


def test_a_very_long_title_and_every_part_still_fit_a_landscape_card():
    text = dict(FULL, title="Very long title " * 12, tagline="Join our team! " + "We grow together. " * 8)
    for layout in cards.LAYOUTS:
        assert Image.open(io.BytesIO(cards.from_request(_req(layout=layout, text=text, highlights=HIGHLIGHTS)))).size == (1200, 630)


def test_the_banner_puts_the_brand_side_at_the_reading_start():
    """English: ribbons (accent red) in the left half; Arabic: in the right half."""
    def red_columns(lang):
        png = cards.from_request(_req(layout="banner", lang=lang, background="#1D4ED8", accent="#DC2626", logo_png=None,
                                      text=dict(FULL, hiring="We're hiring now!" if lang == "en" else "نحن نوظّف الآن!"), highlights=HIGHLIGHTS))
        rgb = Image.open(io.BytesIO(png)).convert("RGB")
        return [x for x in range(0, 1200, 6) for y in range(0, 400, 6) if rgb.getpixel((x, y)) == (220, 38, 38)]
    en, ar = red_columns("en"), red_columns("ar")
    assert en and max(en) < 600
    assert ar and min(ar) > 600


@pytest.mark.parametrize("layout", cards.LAYOUTS)
def test_a_hidden_part_is_drawn_as_if_it_were_not_given(layout):
    """Hidden parts are left out and the rest uses their space: the same card as one without them."""
    hidden = cards.from_request(_req(layout=layout, logo_png=None, text=FULL, highlights=HIGHLIGHTS,
                                     show={"tagline": False, "highlights": False, "apply": False}))
    absent = cards.from_request(_req(layout=layout, logo_png=None, text=dict(FULL, tagline="", apply=""), highlights=[]))
    assert hidden == absent
    assert hidden != cards.from_request(_req(layout=layout, logo_png=None, text=FULL, highlights=HIGHLIGHTS))


@pytest.mark.parametrize("change,detail", [
    ({"layout": "fancy"}, "layout"),
    ({"layout": ["banner"]}, "layout"),
    ({"highlights": [{"icon": "skull", "label": "x"}]}, "icon"),
    ({"highlights": [{"icon": "megaphone", "label": "x"}]}, "icon"),
    ({"highlights": [{"icon": "star", "label": "x"}] * 4}, "at most 3"),
    ({"highlights": [{"icon": "star", "label": "x" * 41}]}, "longer"),
    ({"highlights": "star"}, "list"),
    ({"show": {"logo": "yes"}}, "true or false"),
    ({"show": []}, "object"),
    ({"text": dict(TEXT, tagline="x" * 161)}, "longer"),
    ({"text": dict(TEXT, button="x" * 31)}, "longer"),
])
def test_rejects_bad_layout_requests(change, detail):
    r = client.post("/images/job-card", json=_req(**change))
    assert r.status_code == 422
    assert detail in r.json()["detail"]


@pytest.mark.parametrize("bad", ["‮evil", "zero​width", "⁦isolate⁩", "﻿bom"])
def test_rejects_invisible_formatting_characters(bad):
    r = client.post("/images/job-card", json=_req(text=dict(FULL, tagline=bad)))
    assert r.status_code == 422
    assert "invisible" in r.json()["detail"]


@pytest.mark.parametrize("layout", cards.LAYOUTS)
def test_words_without_spaces_stay_inside_the_card(layout):
    """A title or label with no spaces is broken across lines instead of running past the edge."""
    text = dict(FULL, title="X" * 200, tagline="Y" * 160, hiring="Z" * 60)
    highlights = [{"icon": "star", "label": "W" * 40}] * 3
    png = cards.from_request(_req(layout=layout, size=None, text=text, highlights=highlights, background="#FFFFFF", accent="#000000", logo_png=None))
    img = Image.open(io.BytesIO(png)).convert("L")
    # The outer 8 pixels on the left and right stay clear of text (minimal draws its coloured edge there on one side).
    w, h = img.size
    for x in (*range(24, 32), *range(w - 32, w - 24)):
        column = [img.getpixel((x, y)) for y in range(0, h, 2)]
        assert min(column) > 60 or layout == "minimal", (layout, x)
