"""Generates the SYNTHETIC CV fixtures used by the .NET integration tests (CLAUDE.md rule 8: no real CVs).

Run from the extractor environment (it has PyMuPDF and Pillow):
    cd extractor && uv run python ../tests/fixtures/cvs/generate.py

The EICAR test string is not stored here: tests build it at run time, so no file in the repo trips a scanner.
"""

from __future__ import annotations

import io
import pathlib
import zipfile

import pymupdf
from PIL import Image, ImageDraw, ImageFont

OUT = pathlib.Path(__file__).parent
LINES = [
    "Robin Sample",
    "Senior Accountant",
    "Experience",
    "2018-2025 Accountant at Example Trading Company: monthly closing, reconciliation and reporting.",
    "2014-2018 Assistant Accountant at Placeholder Industries: payables and receivables.",
    "Education",
    "Bachelor of Accounting, Example University, 2014.",
    "Skills: budgeting, payroll, financial reporting, spreadsheets, auditing, tax filing.",
]


def text_pdf() -> bytes:
    doc = pymupdf.open()
    doc.new_page().insert_text((50, 72), "\n".join(LINES), fontsize=11)
    doc.set_metadata({"producer": "fixture", "creator": "fixture"})
    return doc.tobytes(no_new_id=True)


def crafted_pdf() -> bytes:
    doc = pymupdf.open(stream=text_pdf(), filetype="pdf")
    page = doc[0]
    page.insert_link({"kind": pymupdf.LINK_URI, "from": pymupdf.Rect(50, 60, 200, 80), "uri": "https://attacker.invalid/x"})
    doc.embfile_add("payload.bin", b"not really a payload", filename="payload.bin")
    js = doc.get_new_xref()
    doc.update_object(js, "<< /Type /Action /S /JavaScript /JS (app.alert\\('fixture'\\);) >>")
    doc.xref_set_key(doc.pdf_catalog(), "OpenAction", f"{js} 0 R")
    return doc.tobytes(no_new_id=True)


def scanned_pdf() -> bytes:
    img = Image.new("L", (1700, 2200), 255)
    draw = ImageDraw.Draw(img)
    font = ImageFont.load_default(size=40)
    for i, line in enumerate(LINES):
        draw.text((100, 150 + i * 90), line[:70], fill=0, font=font)
    buf = io.BytesIO()
    img.save(buf, format="JPEG", quality=60)
    doc = pymupdf.open()
    page = doc.new_page(width=612, height=792)
    page.insert_image(page.rect, stream=buf.getvalue())
    return doc.tobytes(no_new_id=True)


def locked_pdf(user_pw: str) -> bytes:
    doc = pymupdf.open(stream=text_pdf(), filetype="pdf")
    return doc.tobytes(encryption=pymupdf.PDF_ENCRYPT_AES_256, user_pw=user_pw, owner_pw="fixture-owner",
                       permissions=pymupdf.PDF_PERM_PRINT, no_new_id=True)


def ooxml(macro: bool) -> bytes:
    main = "application/vnd.ms-word.document.macroEnabled.main+xml" if macro else \
        "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"
    body = "".join(f"<w:p><w:r><w:t>{line}</w:t></w:r></w:p>" for line in LINES)
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w", zipfile.ZIP_DEFLATED) as z:
        for name, data in [
            ("[Content_Types].xml",
             '<?xml version="1.0" encoding="UTF-8"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">'
             '<Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>'
             '<Default Extension="xml" ContentType="application/xml"/>'
             f'<Override PartName="/word/document.xml" ContentType="{main}"/></Types>'),
            ("_rels/.rels",
             '<?xml version="1.0" encoding="UTF-8"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">'
             '<Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" '
             'Target="word/document.xml"/></Relationships>'),
            ("word/document.xml",
             '<?xml version="1.0" encoding="UTF-8"?><w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">'
             f"<w:body>{body}</w:body></w:document>"),
        ]:
            info = zipfile.ZipInfo(name, date_time=(2026, 1, 1, 0, 0, 0))
            z.writestr(info, data, compress_type=zipfile.ZIP_DEFLATED)
        if macro:
            info = zipfile.ZipInfo("word/vbaProject.bin", date_time=(2026, 1, 1, 0, 0, 0))
            z.writestr(info, b"\xd0\xcf\x11\xe0\xa1\xb1\x1a\xe1 synthetic placeholder, not a real VBA project")
    return buf.getvalue()


FILES = {
    "cv-text.pdf": text_pdf,
    "cv-crafted.pdf": crafted_pdf,
    "cv-scanned.pdf": scanned_pdf,
    "cv-owner-locked.pdf": lambda: locked_pdf(""),
    "cv-user-locked.pdf": lambda: locked_pdf("fixture-user"),
    "cv.docx": lambda: ooxml(False),
    "cv.docm": lambda: ooxml(True),
}

if __name__ == "__main__":
    for name, make in FILES.items():
        (OUT / name).write_bytes(make())
        print(name)
