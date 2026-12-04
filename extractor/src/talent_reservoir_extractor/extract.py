"""Document extraction (doc 03 §2, §4): untrusted CV files in, plain text plus a sanitized PDF out.

Everything here runs inside the sandbox (CLAUDE.md rule 1), in a child process per request (see isolate.py), so a
parser crash, hang or memory blow-up ends with that process. The sanitized PDF is rebuilt from rendered page
images plus an invisible text layer: no JavaScript, embedded files, forms, links or fonts of the original survive.
"""

from __future__ import annotations

import base64
import io
import os
import re
import shutil
import subprocess
import tempfile
import time
import unicodedata
import zipfile
from dataclasses import dataclass, field

import olefile
import pymupdf
from PIL import Image, ImageOps

MAX_INPUT_BYTES = 25 * 1024 * 1024
DEFAULT_MAX_PAGES = 50
MAX_TEXT_CHARS = 1_000_000

OCR_DPI = 300
SANITIZED_DPI = 150
JPEG_QUALITY = 80
MAX_RENDER_PIXELS = 40_000_000  # per page, before anything is rendered
MIN_TEXT_CHARS = 200
MAX_GARBAGE_RATIO = 0.30

OFFICE_TIMEOUT_S = 45
OCR_PAGE_TIMEOUT_S = 30
OCR_BUDGET_S = 35  # all OCR of one file; the whole request has 60 s

# ZIP containers (DOCX/ODT) are inspected before LibreOffice sees them.
MAX_ZIP_ENTRIES = 5000
MAX_ZIP_UNCOMPRESSED = 200 * 1024 * 1024

OCR_LANGUAGES = os.environ.get("TALENT_RESERVOIR_OCR_LANGUAGES", "eng")
TEXT_FONT_CANDIDATES = (
    "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf",
    "/usr/share/fonts/dejavu/DejaVuSans.ttf",
)

Image.MAX_IMAGE_PIXELS = MAX_RENDER_PIXELS


class Rejected(Exception):
    """A definite refusal: retrying will not help. ``reason`` is a stable code, the message is safe to show admins."""

    def __init__(self, reason: str, message: str):
        super().__init__(message)
        self.reason = reason


# Stable rejection codes (the Worker stores them on the attachment).
UNSUPPORTED = "UnsupportedType"
MACRO_ENABLED = "MacroEnabled"
ENCRYPTED = "Encrypted"
CORRUPT = "Corrupt"
TOO_LARGE = "TooLarge"
EMPTY = "Empty"


@dataclass
class Extraction:
    kind: str
    text: str
    text_normalized: str
    pages: int
    pages_processed: int
    language: str
    ocr_used: bool
    pdf: bytes
    warnings: list[str] = field(default_factory=list)
    metadata: dict[str, str] = field(default_factory=dict)

    def to_json(self) -> dict:
        return {
            "status": "ok",
            "kind": self.kind,
            "text": self.text,
            "text_normalized": self.text_normalized,
            "pages": self.pages,
            "pages_processed": self.pages_processed,
            "language": self.language,
            "ocr_used": self.ocr_used,
            "warnings": self.warnings,
            "metadata": self.metadata,
            "pdf_base64": base64.b64encode(self.pdf).decode("ascii"),
        }


# ---- classification (doc 03 §2) ---------------------------------------------------------------------------


def classify(data: bytes) -> str:
    """The real type from the bytes, never from a name or declared MIME. Raises Rejected for anything not allowed."""
    if not data:
        raise Rejected(EMPTY, "The file is empty.")
    # Executables and scripts first, so a polyglot (MZ... with %PDF- in its first KB) is never a PDF (review M4).
    if data.startswith((b"MZ", b"\x7fELF", b"#!", b"\xca\xfe\xba\xbe", b"\xcf\xfa\xed\xfe", b"GIF87a", b"GIF89a")):
        raise Rejected(UNSUPPORTED, "This file type is not accepted.")
    # Containers next: a stored ZIP can hold "%PDF-" near its start.
    if data.startswith(b"PK\x03\x04"):
        return _classify_zip(data)
    if data.startswith(b"\xd0\xcf\x11\xe0\xa1\xb1\x1a\xe1"):
        return _classify_ole(data)
    if b"%PDF-" in data[:1024]:  # PDF readers accept the header anywhere in the first 1 KB
        return "pdf"
    if data.startswith(b"{\\rtf"):
        return "rtf"
    if data.startswith(b"\xff\xd8\xff") or data.startswith(b"\x89PNG\r\n\x1a\n"):
        return "image"
    if data.startswith((b"II*\x00", b"MM\x00*")):
        return "image"
    if data[:4] == b"RIFF" and data[8:12] == b"WEBP":
        return "image"
    if data[4:8] == b"ftyp" and data[8:12] in (b"heic", b"heix", b"mif1", b"msf1", b"heim", b"heis", b"avif"):
        raise Rejected(UNSUPPORTED, "HEIC/AVIF images are not supported yet. Ask for a PDF or JPEG.")
    if _decode_text(data) is not None:
        return "txt"
    raise Rejected(UNSUPPORTED, "This file type is not accepted.")


def _classify_zip(data: bytes) -> str:
    try:
        with zipfile.ZipFile(io.BytesIO(data)) as z:
            infos = z.infolist()
            if len(infos) > MAX_ZIP_ENTRIES or sum(i.file_size for i in infos) > MAX_ZIP_UNCOMPRESSED:
                raise Rejected(TOO_LARGE, "The document unpacks to too much data.")
            names = {i.filename for i in infos}
            lower = {n.lower() for n in names}
            if "mimetype" in names:
                mimetype = _read_small(z, "mimetype", 200).decode("ascii", "replace").strip()
                if mimetype not in ("application/vnd.oasis.opendocument.text", "application/vnd.oasis.opendocument.text-template"):
                    raise Rejected(UNSUPPORTED, "Only text documents are accepted from OpenDocument files.")
                macro_files = [
                    n for n in lower
                    if (n.startswith("basic/") and n.endswith(".xml") and not n.endswith(("script-lc.xml", "script-lb.xml")))
                    or n.startswith("scripts/")
                ]
                if macro_files:
                    raise Rejected(MACRO_ENABLED, "Documents with macros are not accepted.")
                return "odt"
            if "[content_types].xml" in lower:
                ct_name = next(n for n in names if n.lower() == "[content_types].xml")
                content_types = _read_small(z, ct_name, 1024 * 1024).decode("utf-8", "replace").lower()
                rels = b"".join(_read_small(z, n, 1024 * 1024) for n in names if n.lower().endswith(".rels")).lower()
                if ("macroenabled" in content_types or "vbaproject" in content_types or b"vbaproject" in rels
                        or any(n.endswith("vbaproject.bin") for n in lower)):
                    raise Rejected(MACRO_ENABLED, "Documents with macros are not accepted.")
                if "word/document.xml" in lower:
                    return "docx"
                raise Rejected(UNSUPPORTED, "Only Word documents are accepted from Office files.")
    except Rejected:
        raise
    except (zipfile.BadZipFile, KeyError, OSError, RuntimeError, NotImplementedError, ValueError):
        raise Rejected(CORRUPT, "The document is damaged or could not be read.") from None
    raise Rejected(UNSUPPORTED, "ZIP archives are not accepted. Ask for the CV itself.")


def _read_small(z: zipfile.ZipFile, name: str, limit: int) -> bytes:
    with z.open(name) as f:
        data = f.read(limit + 1)
    if len(data) > limit:
        raise Rejected(CORRUPT, "The document is damaged or could not be read.")
    return data


def _classify_ole(data: bytes) -> str:
    try:
        with olefile.OleFileIO(io.BytesIO(data)) as ole:
            entries = {"/".join(path).lower() for path in ole.listdir(streams=True, storages=True)}
            if "encryptedpackage" in entries or "encryptioninfo" in entries:
                raise Rejected(ENCRYPTED, "The document is password-protected. It needs manual review.")
            if any(e == "macros" or e.startswith("macros/") or e.startswith("_vba_project_cur") or e.endswith("/vba") or e == "vba" for e in entries):
                raise Rejected(MACRO_ENABLED, "Documents with macros are not accepted.")
            if "worddocument" in entries:
                fib = ole.openstream("WordDocument").read(32)
                if len(fib) >= 12 and fib[11] & 0x01:  # FIB fEncrypted
                    raise Rejected(ENCRYPTED, "The document is password-protected. It needs manual review.")
                return "doc"
    except Rejected:
        raise
    except Exception:  # noqa: BLE001 - any OLE parsing failure means "not a usable document"
        raise Rejected(CORRUPT, "The document is damaged or could not be read.") from None
    raise Rejected(UNSUPPORTED, "Only Word documents are accepted from Office files.")


def _decode_text(data: bytes) -> str | None:
    sample = data[: 64 * 1024]
    if data.startswith((b"\xff\xfe", b"\xfe\xff")):
        encoding = "utf-16"
    else:
        if b"\x00" in sample:
            return None
        encoding = "utf-8-sig"
    try:
        text = data.decode(encoding)
    except UnicodeDecodeError:
        return None
    if not text.strip():
        return None
    printable = sum(1 for ch in text[:20000] if ch.isprintable() or ch in "\n\r\t")
    return text if printable / max(1, min(len(text), 20000)) > 0.95 else None


# ---- extraction --------------------------------------------------------------------------------------------


def extract(data: bytes, max_pages: int = DEFAULT_MAX_PAGES) -> Extraction:
    if len(data) > MAX_INPUT_BYTES:
        raise Rejected(TOO_LARGE, "The file is larger than 25 MB.")
    max_pages = max(1, min(max_pages, 500))
    kind = classify(data)
    if kind == "pdf":
        result = _extract_pdf(data, max_pages, kind)
    elif kind in ("docx", "doc", "odt", "rtf"):
        result = _extract_pdf(_office_to_pdf(data, kind), max_pages, kind)
    elif kind == "image":
        result = _extract_image(data, max_pages)
    else:
        result = _extract_text(data, max_pages)
    if not result.text.strip():
        result.warnings.append("No text was found.")
    return result


def _open_pdf(data: bytes) -> pymupdf.Document:
    try:
        doc = pymupdf.open(stream=data, filetype="pdf")
    except Exception:  # noqa: BLE001
        raise Rejected(CORRUPT, "The PDF is damaged or could not be read.") from None
    if doc.needs_pass and not doc.authenticate(""):
        doc.close()
        raise Rejected(ENCRYPTED, "The PDF is password-protected. It needs manual review.")
    if doc.page_count < 1:
        doc.close()
        raise Rejected(CORRUPT, "The PDF has no pages.")
    return doc


def _extract_pdf(data: bytes, max_pages: int, kind: str) -> Extraction:
    warnings: list[str] = []
    deadline = time.monotonic() + OCR_BUDGET_S
    with _open_pdf(data) as src:
        total = src.page_count
        n = min(total, max_pages)
        if total > n:
            warnings.append(f"Only the first {n} of {total} pages were processed.")
        metadata = {k: v[:200] for k, v in (("author", src.metadata.get("author") or ""), ("created", src.metadata.get("creationDate") or "")) if v}

        pages_text: list[str] = []
        pages_words: list[list[tuple[float, float, float, float, str]]] = []
        for i in range(n):
            page = src[i]
            pages_text.append(_page_text(page))
            pages_words.append([(w[0], w[1], w[2], w[3], w[4]) for w in page.get_text("words")])

        text = "\n\n".join(t for t in pages_text if t)
        ocr_used = False
        if _needs_ocr(text):
            ocr = []
            for i in range(n):
                if time.monotonic() > deadline:  # stay inside the request timeout: keep what was read (review L3)
                    warnings.append(f"OCR stopped after {i} of {n} pages (time limit).")
                    break
                ocr.append(_ocr_pdf_page(src[i]))
            ocr += [("", [])] * (n - len(ocr))
            ocr_text = "\n\n".join(t for t, _ in ocr if t)
            if len("".join(ocr_text.split())) > len("".join(text.split())):  # never trade text for less text
                ocr_used = True
                text = ocr_text
                pages_words = [w for _, w in ocr]
            elif not text.strip():
                warnings.append("OCR found no text.")

        out = pymupdf.open()
        for i in range(n):
            page = src[i]
            pix = _render(page, SANITIZED_DPI)
            _add_sanitized_page(out, page.rect.width, page.rect.height, pix.tobytes("jpeg", jpg_quality=JPEG_QUALITY), pages_words[i])
        pdf = _finish(out)

    text = _clean_text(text)
    return Extraction(kind, text, normalize_text(text), total, n, detect_language(text), ocr_used, pdf, warnings, metadata)


def _needs_ocr(text: str) -> bool:
    stripped = "".join(text.split())
    if len(stripped) < MIN_TEXT_CHARS:
        return True
    garbage = sum(1 for ch in stripped if ch == "�" or unicodedata.category(ch) in ("Co", "Cn", "Cc", "Cs"))
    return garbage / len(stripped) > MAX_GARBAGE_RATIO


def _page_text(page: pymupdf.Page) -> str:
    """Text in reading order: full-width blocks top to bottom, two-column bodies left column first."""
    blocks = [b for b in page.get_text("blocks", sort=True) if b[6] == 0 and b[4].strip()]
    if not blocks:
        return ""
    mid = page.rect.x0 + page.rect.width / 2
    left = [b for b in blocks if b[2] <= mid + 5]
    right = [b for b in blocks if b[0] >= mid - 5]
    two_columns = len(left) >= 3 and len(right) >= 3 and len(left) + len(right) >= 0.6 * len(blocks)
    if not two_columns:
        ordered = blocks
    else:
        ordered = []
        segment: list = []
        for b in blocks:  # sorted by top: a full-width block ends a two-column segment
            if b[0] < mid - 5 and b[2] > mid + 5:
                ordered.extend(_columns_first(segment, mid))
                segment = []
                ordered.append(b)
            else:
                segment.append(b)
        ordered.extend(_columns_first(segment, mid))
    return "\n".join(b[4].strip() for b in ordered)


def _columns_first(blocks: list, mid: float) -> list:
    return sorted([b for b in blocks if b[0] < mid], key=lambda b: (b[1], b[0])) + sorted(
        [b for b in blocks if b[0] >= mid], key=lambda b: (b[1], b[0])
    )


def _render(page: pymupdf.Page, dpi: int, gray: bool = False) -> pymupdf.Pixmap:
    area = max(1.0, page.rect.width * page.rect.height)
    zoom = min(dpi / 72, (MAX_RENDER_PIXELS / area) ** 0.5)
    return page.get_pixmap(matrix=pymupdf.Matrix(zoom, zoom), colorspace=pymupdf.csGRAY if gray else pymupdf.csRGB, alpha=False, annots=False)


def _ocr_pdf_page(page: pymupdf.Page) -> tuple[str, list[tuple[float, float, float, float, str]]]:
    pix = _render(page, OCR_DPI, gray=True)
    scale_x = page.rect.width / pix.width
    scale_y = page.rect.height / pix.height
    return _ocr_png(pix.tobytes("png"), scale_x, scale_y)


def _ocr_png(png: bytes, scale_x: float, scale_y: float) -> tuple[str, list[tuple[float, float, float, float, str]]]:
    """Tesseract (TSV output): the page text in reading order and word boxes in PDF points."""
    try:
        proc = subprocess.run(
            ["tesseract", "stdin", "stdout", "-l", OCR_LANGUAGES, "--psm", "3", "tsv"],
            input=png, capture_output=True, timeout=OCR_PAGE_TIMEOUT_S, check=False,
            env={"PATH": os.environ.get("PATH", "/usr/bin:/bin"), "OMP_THREAD_LIMIT": "1", "HOME": tempfile.gettempdir()},
        )
    except (subprocess.TimeoutExpired, OSError):
        return "", []
    if proc.returncode != 0:
        return "", []
    lines: dict[tuple[int, int, int], list[str]] = {}
    words: list[tuple[float, float, float, float, str]] = []
    for row in proc.stdout.decode("utf-8", "replace").splitlines()[1:]:
        cols = row.split("\t")
        if len(cols) < 12 or not cols[11].strip():
            continue
        try:
            block, par, line = int(cols[2]), int(cols[3]), int(cols[4])
            left, top, width, height, conf = int(cols[6]), int(cols[7]), int(cols[8]), int(cols[9]), float(cols[10])
        except ValueError:
            continue
        if conf < 0:
            continue
        word = cols[11].strip()
        lines.setdefault((block, par, line), []).append(word)
        words.append((left * scale_x, top * scale_y, (left + width) * scale_x, (top + height) * scale_y, word))
    text_lines: list[str] = []
    last_par = None
    for key in lines:  # TSV rows come in reading order; dicts keep insertion order
        if last_par is not None and key[:2] != last_par:
            text_lines.append("")
        text_lines.append(" ".join(lines[key]))
        last_par = key[:2]
    return "\n".join(text_lines), words


def _text_font() -> str | None:
    return next((p for p in TEXT_FONT_CANDIDATES if os.path.exists(p)), None)


def _add_sanitized_page(out: pymupdf.Document, width: float, height: float, jpeg: bytes,
                        words: list[tuple[float, float, float, float, str]]) -> None:
    page = out.new_page(width=width, height=height)
    page.insert_image(page.rect, stream=jpeg)
    if not words:
        return
    font_file = _text_font()
    font_name = "helv"
    if font_file:
        font_name = "F0"
        page.insert_font(fontname=font_name, fontfile=font_file)
    font = pymupdf.Font(fontfile=font_file) if font_file else pymupdf.Font("helv")
    for x0, y0, x1, y1, line in _lines(words):
        size = max(1.0, min(72.0, (y1 - y0) * 0.85))
        natural = font.text_length(line, fontsize=size)
        if natural <= 0:
            continue
        origin = pymupdf.Point(x0, y1 - (y1 - y0) * 0.2)
        stretch = max(0.2, min(5.0, (x1 - x0) / natural))
        try:
            # render_mode 3: invisible. The text is only there so it can be searched, selected and copied; each line is
            # stretched to the width of the words it covers in the picture.
            page.insert_text(origin, line, fontsize=size, fontname=font_name, render_mode=3,
                             morph=(origin, pymupdf.Matrix(stretch, 1)))
        except Exception:  # noqa: BLE001 - a line that cannot be placed is skipped, never fatal
            continue


def _lines(words: list[tuple[float, float, float, float, str]]) -> list[tuple[float, float, float, float, str]]:
    """Joins words that sit on one line (overlapping vertically, close horizontally, left to right)."""
    lines: list[list] = []
    for x0, y0, x1, y1, word in words:
        if lines:
            last = lines[-1]
            height = max(1.0, min(y1 - y0, last[3] - last[1]))
            overlap = min(y1, last[3]) - max(y0, last[1])
            if overlap > 0.5 * height and 0 <= x0 - last[2] < 3 * height:
                last[2], last[1], last[3] = x1, min(last[1], y0), max(last[3], y1)
                last[4].append(word)
                continue
        lines.append([x0, y0, x1, y1, [word]])
    return [(a, b, c, d, " ".join(w)) for a, b, c, d, w in lines]


def _finish(out: pymupdf.Document) -> bytes:
    if out.page_count == 0:
        out.new_page()
    try:
        out.subset_fonts()
    except Exception:  # noqa: BLE001 - subsetting only saves space
        pass
    out.set_metadata({})
    data = out.tobytes(garbage=4, deflate=True, clean=True, no_new_id=True)
    out.close()
    return data


def _office_to_pdf(data: bytes, kind: str) -> bytes:
    """LibreOffice headless in a fresh profile, macros off, no network (the container has none), with a timeout."""
    soffice = shutil.which("soffice") or shutil.which("libreoffice")
    if not soffice:
        raise RuntimeError("LibreOffice is not installed.")
    with tempfile.TemporaryDirectory(prefix="lo-") as tmp:
        profile = os.path.join(tmp, "profile")
        os.makedirs(os.path.join(profile, "user"))
        with open(os.path.join(profile, "user", "registrymodifications.xcu"), "w", encoding="utf-8") as f:
            f.write(_LO_SETTINGS)
        src = os.path.join(tmp, f"input.{kind}")
        with open(src, "wb") as f:
            f.write(data)
        outdir = os.path.join(tmp, "out")
        cmd = [
            soffice, f"-env:UserInstallation=file://{profile}", "--headless", "--invisible", "--norestore",
            "--nolockcheck", "--nodefault", "--nofirststartwizard", "--convert-to", "pdf", "--outdir", outdir, src,
        ]
        # No new session: soffice stays in the extraction child's process group, so killing that group on the outer
        # timeout ends LibreOffice too (review M2).
        proc = subprocess.Popen(cmd, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                                env={"PATH": os.environ.get("PATH", "/usr/bin:/bin"), "HOME": tmp, "SAL_USE_VCLPLUGIN": "svp"})
        try:
            proc.wait(timeout=OFFICE_TIMEOUT_S)
        except subprocess.TimeoutExpired:
            _kill_group(proc)
            raise TimeoutError("The document took too long to convert.") from None
        finally:
            _kill_group(proc)  # LibreOffice may leave helper processes behind
        result = os.path.join(outdir, "input.pdf")
        if not os.path.exists(result) or os.path.getsize(result) == 0:
            raise Rejected(CORRUPT, "The document is damaged or could not be converted.")
        with open(result, "rb") as f:
            return f.read()


def _kill_group(proc: subprocess.Popen) -> None:
    """Kills soffice and everything it started (soffice.bin, helpers), then reaps it."""
    for pid in [*_descendants(proc.pid), proc.pid]:
        try:
            os.kill(pid, 9)
        except (ProcessLookupError, PermissionError):
            pass
    try:
        proc.wait(timeout=5)
    except subprocess.TimeoutExpired:
        pass


def _descendants(root: int) -> list[int]:
    children: dict[int, list[int]] = {}
    for entry in os.listdir("/proc"):
        if not entry.isdigit():
            continue
        try:
            with open(f"/proc/{entry}/stat", "rb") as f:
                stat = f.read().decode("ascii", "replace")
            ppid = int(stat[stat.rindex(")") + 2:].split()[1])
        except (OSError, ValueError, IndexError):
            continue
        children.setdefault(ppid, []).append(int(entry))
    found, todo = [], [root]
    while todo:
        for child in children.get(todo.pop(), []):
            found.append(child)
            todo.append(child)
    return found


# Very high macro security (only trusted locations, none configured), macros off, links never updated (0), untrusted
# referer links blocked, active content (OLE/DDE) off where the LibreOffice version knows the setting.
_LO_SETTINGS = """<?xml version="1.0" encoding="UTF-8"?>
<oor:items xmlns:oor="http://openoffice.org/2001/registry" xmlns:xs="http://www.w3.org/2001/XMLSchema" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
<item oor:path="/org.openoffice.Office.Common/Security/Scripting"><prop oor:name="MacroSecurityLevel" oor:op="fuse"><value>3</value></prop></item>
<item oor:path="/org.openoffice.Office.Common/Security/Scripting"><prop oor:name="DisableMacrosExecution" oor:op="fuse"><value>true</value></prop></item>
<item oor:path="/org.openoffice.Office.Common/Misc"><prop oor:name="UseOpenCL" oor:op="fuse"><value>false</value></prop></item>
<item oor:path="/org.openoffice.Office.Writer/Content/Update"><prop oor:name="Link" oor:op="fuse"><value>0</value></prop></item>
<item oor:path="/org.openoffice.Office.Common/Security/Scripting"><prop oor:name="BlockUntrustedRefererLinks" oor:op="fuse"><value>true</value></prop></item>
<item oor:path="/org.openoffice.Office.Common/Security/Scripting"><prop oor:name="DisableActiveContent" oor:op="fuse"><value>true</value></prop></item>
</oor:items>
"""


def _extract_image(data: bytes, max_pages: int) -> Extraction:
    warnings: list[str] = []
    out = pymupdf.open()
    texts: list[str] = []
    frames = 0
    try:
        with Image.open(io.BytesIO(data), formats=["JPEG", "PNG", "TIFF", "WEBP"]) as img:
            total = getattr(img, "n_frames", 1)
            n = min(total, max_pages)
            if total > n:
                warnings.append(f"Only the first {n} of {total} images were processed.")
            for i in range(n):
                img.seek(i)
                frame = ImageOps.exif_transpose(img.convert("RGB"))
                dpi = img.info.get("dpi", (200, 200))[0] or 200
                dpi = dpi if 50 <= dpi <= 1200 else 200
                width_pt, height_pt = frame.width * 72 / dpi, frame.height * 72 / dpi
                ocr_png = io.BytesIO()
                frame.convert("L").save(ocr_png, format="PNG")
                page_text, words = _ocr_png(ocr_png.getvalue(), width_pt / frame.width, height_pt / frame.height)
                texts.append(page_text)
                shown = frame.copy()
                shown.thumbnail((int(width_pt / 72 * SANITIZED_DPI) or 1, int(height_pt / 72 * SANITIZED_DPI) or 1))
                jpeg = io.BytesIO()
                shown.save(jpeg, format="JPEG", quality=JPEG_QUALITY)
                _add_sanitized_page(out, width_pt, height_pt, jpeg.getvalue(), words)
                frames += 1
    except Rejected:
        raise
    except (Image.DecompressionBombError, Image.DecompressionBombWarning):
        raise Rejected(TOO_LARGE, "The image dimensions are too large.") from None
    except Exception:  # noqa: BLE001
        raise Rejected(CORRUPT, "The image is damaged or could not be read.") from None
    pdf = _finish(out)
    text = _clean_text("\n\n".join(t for t in texts if t))
    return Extraction("image", text, normalize_text(text), total, frames, detect_language(text), True, pdf, warnings, {})


def _extract_text(data: bytes, max_pages: int) -> Extraction:
    text = _clean_text(_decode_text(data) or "")
    out = pymupdf.open()
    lines: list[str] = []
    for paragraph in text.split("\n"):
        lines.extend(_wrap(paragraph, 95) or [""])
    per_page = 60
    pages = [lines[i:i + per_page] for i in range(0, len(lines), per_page)] or [[]]
    font_file = _text_font()
    for chunk in pages[:max_pages]:
        page = out.new_page(width=595, height=842)  # A4
        font_name = "helv"
        if font_file:
            font_name = "F0"
            page.insert_font(fontname=font_name, fontfile=font_file)
        page.insert_text((40, 50), "\n".join(chunk), fontsize=9, fontname=font_name, lineheight=1.3)
    warnings = [f"Only the first {max_pages} of {len(pages)} pages were processed."] if len(pages) > max_pages else []
    pdf = _finish(out)
    return Extraction("txt", text, normalize_text(text), len(pages), min(len(pages), max_pages), detect_language(text), False, pdf, warnings, {})


def _wrap(paragraph: str, width: int) -> list[str]:
    words, lines, current = paragraph.split(), [], ""
    for word in words:
        while len(word) > width:
            if current:
                lines.append(current)
                current = ""
            lines.append(word[:width])
            word = word[width:]
        if len(current) + len(word) + (1 if current else 0) > width:
            lines.append(current)
            current = word
        else:
            current = f"{current} {word}" if current else word
    if current:
        lines.append(current)
    return lines


# ---- text helpers --------------------------------------------------------------------------------------------

_CONTROL = re.compile(r"[\x00-\x08\x0b\x0c\x0e-\x1f\x7f]")
_BLANK_LINES = re.compile(r"\n{3,}")
_SPACES = re.compile(r"[ \t ]+")


def _clean_text(text: str) -> str:
    text = text.replace("\r\n", "\n").replace("\r", "\n").replace("﻿", "")
    text = _CONTROL.sub("", text)
    text = "\n".join(_SPACES.sub(" ", line).strip() for line in text.split("\n"))
    text = _BLANK_LINES.sub("\n\n", text).strip()
    return text[:MAX_TEXT_CHARS]


def normalize_text(text: str) -> str:
    """For hashing and near-duplicate detection (doc 03 §4): NFKC, case-folded, punctuation removed, one space."""
    text = unicodedata.normalize("NFKC", text).casefold()
    text = "".join(" " if unicodedata.category(ch)[0] in "PSZC" else ch for ch in text)
    return " ".join(text.split())


_KURDISH = set("ڕڵۆێەڤ")
_PERSIAN = set("پچژگ")


def detect_language(text: str) -> str:
    """Best effort from the script: en (Latin), ckb (Sorani letters), fa, ar; und when there is too little text."""
    letters = [ch for ch in text if ch.isalpha()]
    if len(letters) < 20:
        return "und"
    arabic = [ch for ch in letters if "؀" <= ch <= "ۿ" or "ݐ" <= ch <= "ݿ"]
    if len(arabic) < 0.3 * len(letters):
        return "en" if sum(1 for ch in letters if ch.isascii()) > 0.5 * len(letters) else "und"
    if any(ch in _KURDISH for ch in arabic):
        return "ckb"
    if any(ch in _PERSIAN for ch in arabic):
        return "fa"
    return "ar"
