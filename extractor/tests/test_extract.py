"""Extraction tests (doc 03 §2, §4). All documents are generated here: synthetic, no real CVs (CLAUDE.md rule 8)."""

from __future__ import annotations

import base64
import io
import shutil
import zipfile

import pymupdf
import pytest
from fastapi.testclient import TestClient
from PIL import Image, ImageDraw, ImageFont

from talent_reservoir_extractor import extract
from talent_reservoir_extractor.main import app

needs_tesseract = pytest.mark.skipif(shutil.which("tesseract") is None, reason="tesseract not installed")
needs_soffice = pytest.mark.skipif(shutil.which("soffice") is None, reason="LibreOffice not installed")

CV_LINES = [
    "Avery Example",
    "Senior Accountant",
    "Experience",
    "2019-2025 Ledger Keeping at Sample Trading Company, monthly closing and reconciliation.",
    "2015-2019 Junior Accountant at Placeholder Industries, accounts payable and receivable.",
    "Education",
    "Bachelor of Commerce, Example University, 2015.",
    "Skills: budgeting, payroll, financial reporting, spreadsheets, auditing, tax filing.",
]


def text_pdf(lines: list[str] = CV_LINES) -> bytes:
    doc = pymupdf.open()
    page = doc.new_page()
    page.insert_text((50, 72), "\n".join(lines), fontsize=11)
    return doc.tobytes()


def crafted_pdf() -> bytes:
    """A text PDF carrying everything the sanitizer must strip: JavaScript, an embedded file, a link and a form field."""
    doc = pymupdf.open()
    page = doc.new_page()
    page.insert_text((50, 72), "\n".join(CV_LINES), fontsize=11)
    page.insert_link({"kind": pymupdf.LINK_URI, "from": pymupdf.Rect(50, 60, 200, 80), "uri": "https://attacker.invalid/x"})
    widget = pymupdf.Widget()
    widget.field_type = pymupdf.PDF_WIDGET_TYPE_TEXT
    widget.field_name = "stealme"
    widget.rect = pymupdf.Rect(50, 400, 250, 420)
    page.add_widget(widget)
    doc.embfile_add("payload.exe", b"MZ fake executable", filename="payload.exe")
    page.add_file_annot(pymupdf.Point(300, 300), b"attached", "note.txt")
    catalog = doc.pdf_catalog()
    js = doc.get_new_xref()
    doc.update_object(js, "<< /Type /Action /S /JavaScript /JS (app.alert\\('pwned'\\);) >>")
    doc.xref_set_key(catalog, "OpenAction", f"{js} 0 R")
    return doc.tobytes()


def scanned_pdf() -> bytes:
    """A PDF whose only content is a picture of text (no text layer): the OCR path."""
    img = Image.new("L", (1700, 2200), 255)
    draw = ImageDraw.Draw(img)
    font = ImageFont.load_default(size=40)
    for i, line in enumerate(CV_LINES):
        draw.text((100, 150 + i * 90), line, fill=0, font=font)
    buf = io.BytesIO()
    img.save(buf, format="PNG")
    doc = pymupdf.open()
    page = doc.new_page(width=612, height=792)
    page.insert_image(page.rect, stream=buf.getvalue())
    return doc.tobytes()


def ooxml(document_xml: str, macro: bool = False, part: str = "word/document.xml") -> bytes:
    main_type = "application/vnd.ms-word.document.macroEnabled.main+xml" if macro else \
        "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"
    content_types = (
        '<?xml version="1.0" encoding="UTF-8"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">'
        '<Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>'
        '<Default Extension="xml" ContentType="application/xml"/>'
        f'<Override PartName="/{part}" ContentType="{main_type}"/></Types>'
    )
    rels = (
        '<?xml version="1.0" encoding="UTF-8"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">'
        '<Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" '
        f'Target="{part}"/></Relationships>'
    )
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w") as z:
        z.writestr("[Content_Types].xml", content_types)
        z.writestr("_rels/.rels", rels)
        z.writestr(part, document_xml)
        if macro:
            z.writestr("word/vbaProject.bin", b"\xd0\xcf\x11\xe0 fake vba")
    return buf.getvalue()


def docx(lines: list[str] = CV_LINES, macro: bool = False) -> bytes:
    paragraphs = "".join(f"<w:p><w:r><w:t>{line}</w:t></w:r></w:p>" for line in lines)
    return ooxml(
        '<?xml version="1.0" encoding="UTF-8"?><w:document '
        'xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">'
        f"<w:body>{paragraphs}</w:body></w:document>",
        macro,
    )


def png_cv() -> bytes:
    img = Image.new("RGB", (1700, 2200), "white")
    draw = ImageDraw.Draw(img)
    font = ImageFont.load_default(size=40)
    for i, line in enumerate(CV_LINES):
        draw.text((100, 150 + i * 90), line, fill="black", font=font)
    buf = io.BytesIO()
    img.save(buf, format="PNG", dpi=(200, 200))
    return buf.getvalue()


# ---- classification ----


@pytest.mark.parametrize(
    ("data", "kind"),
    [
        (text_pdf(), "pdf"),
        (b"\n\n%PDF-1.7 junk before header", "pdf"),
        (docx(), "docx"),
        (b"{\\rtf1\\ansi Hello}", "rtf"),
        (png_cv(), "image"),
        ("Avery Example\nAccountant\n".encode(), "txt"),
        ("أفيري مثال\nمحاسب\n".encode("utf-16"), "txt"),
    ],
)
def test_classify_accepts_allowed_types(data: bytes, kind: str) -> None:
    assert extract.classify(data) == kind


@pytest.mark.parametrize(
    ("data", "reason"),
    [
        (b"", extract.EMPTY),
        (docx(macro=True), extract.MACRO_ENABLED),
        (b"MZ\x90\x00\x03\x00\x00\x00 an executable", extract.UNSUPPORTED),
        (b"\x00\x00\x00\x18ftypheic\x00\x00", extract.UNSUPPORTED),
        (b"PK\x03\x04 truncated zip", extract.CORRUPT),
    ],
)
def test_classify_rejects(data: bytes, reason: str) -> None:
    with pytest.raises(extract.Rejected) as e:
        extract.classify(data)
    assert e.value.reason == reason


def test_plain_zip_and_spreadsheet_are_rejected() -> None:
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w") as z:
        z.writestr("cv.pdf", text_pdf())
    with pytest.raises(extract.Rejected) as e:
        extract.classify(buf.getvalue())
    assert e.value.reason == extract.UNSUPPORTED

    with pytest.raises(extract.Rejected) as e:
        extract.classify(ooxml("<workbook/>", part="xl/workbook.xml"))
    assert e.value.reason == extract.UNSUPPORTED


def test_odt_with_basic_macros_is_rejected() -> None:
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w") as z:
        z.writestr("mimetype", "application/vnd.oasis.opendocument.text", compress_type=zipfile.ZIP_STORED)
        z.writestr("content.xml", "<office:document-content/>")
        z.writestr("Basic/Standard/Module1.xml", "<script:module>Sub Main</script:module>")
    with pytest.raises(extract.Rejected) as e:
        extract.classify(buf.getvalue())
    assert e.value.reason == extract.MACRO_ENABLED


def test_encrypted_pdf_needs_manual_review() -> None:
    doc = pymupdf.open(stream=text_pdf(), filetype="pdf")
    data = doc.tobytes(encryption=pymupdf.PDF_ENCRYPT_AES_256, user_pw="secret", owner_pw="owner")
    with pytest.raises(extract.Rejected) as e:
        extract.extract(data)
    assert e.value.reason == extract.ENCRYPTED


# ---- extraction ----


def test_text_pdf_keeps_text_without_ocr() -> None:
    r = extract.extract(text_pdf())
    assert r.kind == "pdf" and not r.ocr_used and r.pages == 1
    assert "Senior Accountant" in r.text
    assert r.language == "en"
    assert "senior accountant" in r.text_normalized and "," not in r.text_normalized


def test_sanitized_pdf_has_no_scripts_files_links_or_forms() -> None:
    original = crafted_pdf()
    with pymupdf.open(stream=original, filetype="pdf") as check:  # the fixture really carries the threats
        assert check.embfile_count() == 1 and b"/JavaScript" in original

    r = extract.extract(original)
    assert "Senior Accountant" in r.text
    raw = r.pdf
    for marker in (b"/JavaScript", b"/JS", b"/OpenAction", b"/AA", b"/EmbeddedFile", b"/FileAttachment",
                   b"/URI", b"/Launch", b"/AcroForm", b"/Widget", b"/RichMedia", b"/XFA", b"payload.exe"):
        assert marker not in raw, marker
    with pymupdf.open(stream=raw, filetype="pdf") as clean:
        assert clean.embfile_count() == 0
        assert not clean.is_form_pdf
        for page in clean:
            assert not page.get_links()
            assert not list(page.annots())
            assert not list(page.widgets())
        # The invisible text layer keeps the sanitized PDF searchable.
        assert "Senior Accountant" in " ".join(clean[0].get_text().split())


@needs_tesseract
def test_scanned_pdf_gets_ocr_text() -> None:
    r = extract.extract(scanned_pdf())
    assert r.ocr_used
    assert "accountant" in r.text_normalized
    with pymupdf.open(stream=r.pdf, filetype="pdf") as clean:
        assert "ccountant" in clean[0].get_text().lower()


@needs_tesseract
def test_image_cv_gets_ocr_text_and_a_pdf() -> None:
    r = extract.extract(png_cv())
    assert r.kind == "image" and r.ocr_used and r.pages_processed == 1
    assert "accountant" in r.text_normalized
    with pymupdf.open(stream=r.pdf, filetype="pdf") as clean:
        assert clean.page_count == 1


@needs_soffice
def test_docx_is_converted_by_libreoffice() -> None:
    r = extract.extract(docx())
    assert r.kind == "docx"
    assert "Senior Accountant" in r.text
    assert r.pdf.startswith(b"%PDF-")


def test_txt_becomes_a_pdf() -> None:
    r = extract.extract("\n".join(CV_LINES).encode())
    assert r.kind == "txt" and "Senior Accountant" in r.text
    with pymupdf.open(stream=r.pdf, filetype="pdf") as clean:
        assert "Senior Accountant" in " ".join(clean[0].get_text().split())


def test_page_limit_is_applied() -> None:
    doc = pymupdf.open()
    for i in range(5):
        doc.new_page().insert_text((50, 72), f"Page {i} " + " ".join(CV_LINES), fontsize=9)
    r = extract.extract(doc.tobytes(), max_pages=2)
    assert r.pages == 5 and r.pages_processed == 2
    assert any("first 2 of 5" in w for w in r.warnings)
    with pymupdf.open(stream=r.pdf, filetype="pdf") as clean:
        assert clean.page_count == 2


def test_two_column_layout_reads_left_column_first() -> None:
    doc = pymupdf.open()
    page = doc.new_page()  # 595 x 842: columns left of 260 and right of 330
    for i in range(6):
        page.insert_text((40, 100 + i * 40), f"LEFT{i} skills summary", fontsize=9)
        page.insert_text((40, 112 + i * 40), "budgeting and payroll", fontsize=9)
        page.insert_text((330, 100 + i * 40), f"RIGHT{i} experience history", fontsize=9)
        page.insert_text((330, 112 + i * 40), "at an example company", fontsize=9)
    r = extract.extract(doc.tobytes())
    assert not r.ocr_used
    assert r.text.index("LEFT5") < r.text.index("RIGHT0")


def test_normalize_and_language() -> None:
    assert extract.normalize_text("Ｓenior  ACCOUNTANT,\n— payroll!") == "senior accountant payroll"
    assert extract.detect_language("ئەزموونی کار لە کۆمپانیای نموونەیی بۆ ماوەی پێنج ساڵ") == "ckb"
    assert extract.detect_language("خبرة في المحاسبة لمدة خمس سنوات في شركة نموذجية") == "ar"
    assert extract.detect_language("x") == "und"


# ---- HTTP + isolation ----


def test_extract_endpoint_returns_text_and_pdf() -> None:
    with TestClient(app) as client:
        res = client.post("/extract", content=text_pdf())
    assert res.status_code == 200
    body = res.json()
    assert body["status"] == "ok" and "Senior Accountant" in body["text"]
    assert base64.b64decode(body["pdf_base64"]).startswith(b"%PDF-")


def test_extract_endpoint_reports_rejections() -> None:
    with TestClient(app) as client:
        res = client.post("/extract", content=docx(macro=True))
    assert res.status_code == 200
    assert res.json()["status"] == "rejected" and res.json()["reason"] == extract.MACRO_ENABLED


def test_extract_endpoint_refuses_oversized_input() -> None:
    with TestClient(app) as client:
        res = client.post("/extract", content=b"x" * (extract.MAX_INPUT_BYTES + 1))
    assert res.json()["reason"] == extract.TOO_LARGE


def test_child_timeout_is_a_definite_manual_review(monkeypatch: pytest.MonkeyPatch) -> None:
    from talent_reservoir_extractor import isolate

    monkeypatch.setattr(isolate, "TIMEOUT_S", 0.001)
    result = isolate.run(text_pdf(), 5)
    assert result["status"] == "rejected" and result["reason"] == extract.TOO_LARGE


def test_temp_files_are_removed_after_each_request(tmp_path, monkeypatch: pytest.MonkeyPatch) -> None:
    from talent_reservoir_extractor import isolate

    monkeypatch.setattr(isolate.tempfile, "tempdir", str(tmp_path))
    isolate.run(text_pdf(), 5)
    monkeypatch.setattr(isolate, "TIMEOUT_S", 0.001)
    isolate.run(text_pdf(), 5)
    assert list(tmp_path.iterdir()) == []


def test_polyglot_executable_is_never_a_pdf() -> None:
    with pytest.raises(extract.Rejected) as e:
        extract.classify(b"MZ\x90\x00" + b"\x00" * 60 + b"%PDF-1.7\n" + text_pdf())
    assert e.value.reason == extract.UNSUPPORTED


def test_renamed_vba_part_is_still_macro_enabled() -> None:
    data = ooxml("<w:document/>")
    buf = io.BytesIO()
    with zipfile.ZipFile(io.BytesIO(data)) as src, zipfile.ZipFile(buf, "w") as dst:
        for info in src.infolist():
            content = src.read(info.filename)
            if info.filename == "[Content_Types].xml":
                content = content.replace(b"</Types>", b'<Override PartName="/word/x.bin" ContentType="application/vnd.ms-office.vbaProject"/></Types>')
            dst.writestr(info.filename, content)
        dst.writestr("word/x.bin", b"\xd0\xcf\x11\xe0")
    with pytest.raises(extract.Rejected) as e:
        extract.classify(buf.getvalue())
    assert e.value.reason == extract.MACRO_ENABLED


def test_an_undumpable_process_is_closed_to_same_uid_readers() -> None:
    import subprocess
    import sys

    code = "from talent_reservoir_extractor import isolate; import sys, time; isolate.make_undumpable(); print('ready', flush=True); time.sleep(10)"
    with subprocess.Popen([sys.executable, "-c", code], stdout=subprocess.PIPE, text=True) as proc:
        try:
            assert proc.stdout is not None and proc.stdout.readline().strip() == "ready"
            with pytest.raises(PermissionError):
                open(f"/proc/{proc.pid}/environ", "rb").read()
        finally:
            proc.kill()
