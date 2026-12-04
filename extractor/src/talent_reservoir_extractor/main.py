"""FastAPI app: health, branding image normalization (ADR 0007) and CV extraction (doc 03 §4, ADR 0010)."""

import asyncio
import os
import shutil

from fastapi import FastAPI, Request
from fastapi.concurrency import run_in_threadpool
from fastapi.responses import JSONResponse, Response

from . import __version__, extract, images, isolate

app = FastAPI(title="talent-reservoir-extractor", version=__version__, docs_url=None, redoc_url=None, openapi_url=None)

# External tools the extraction pipeline needs inside the container.
REQUIRED_TOOLS = {"libreoffice": "soffice", "tesseract": "tesseract"}


def _tool_status() -> dict[str, bool]:
    return {name: shutil.which(binary) is not None for name, binary in REQUIRED_TOOLS.items()}


@app.get("/health")
def health() -> JSONResponse:
    tools = _tool_status()
    ok = all(tools.values())
    return JSONResponse(
        status_code=200 if ok else 503,
        content={"status": "ok" if ok else "missing-tools", "version": __version__, "tools": tools},
    )


# One image at a time, off the event loop, so a heavy image cannot stall /health or other requests.
_image_slot = asyncio.Semaphore(1)


@app.post("/images/normalize")
async def normalize_image(request: Request, kind: str) -> Response:
    """Raw image bytes in, a clean PNG out. Called by the Worker after ClamAV passed the file."""
    if kind not in ("logo", "icon"):
        return JSONResponse(status_code=400, content={"detail": "kind must be 'logo' or 'icon'."})
    declared = request.headers.get("content-length")
    if declared is not None and (not declared.isdigit() or int(declared) > images.MAX_INPUT_BYTES):
        return JSONResponse(status_code=413, content={"detail": "The image must be 5 MB or smaller."})

    body = bytearray()
    async for chunk in request.stream():
        body.extend(chunk)
        if len(body) > images.MAX_INPUT_BYTES:
            return JSONResponse(status_code=413, content={"detail": "The image must be 5 MB or smaller."})

    try:
        async with _image_slot:
            result = await run_in_threadpool(images.normalize, bytes(body), kind)
    except images.ImageRejected as e:
        return JSONResponse(status_code=422, content={"detail": str(e)})
    return Response(
        content=result.png,
        media_type="image/png",
        headers={"X-Image-Width": str(result.width), "X-Image-Height": str(result.height)},
    )


# Extraction is CPU-bound and runs in child processes; this bounds how many run at once.
_extract_slots = asyncio.Semaphore(max(1, int(os.environ.get("TALENT_RESERVOIR_EXTRACT_CONCURRENCY", "2"))))


@app.post("/extract")
async def extract_document(request: Request, max_pages: int = extract.DEFAULT_MAX_PAGES) -> Response:
    """Raw file bytes in (already scanned clean by ClamAV); JSON out with the text and the sanitized PDF (base64).

    200 {status: ok, ...} or {status: rejected, reason, message}: a definite verdict. 503: a transient failure
    (timeout, crash), the Worker retries.
    """
    if not 1 <= max_pages <= 500:
        return JSONResponse(status_code=400, content={"detail": "max_pages must be between 1 and 500."})
    too_large = {"status": "rejected", "reason": extract.TOO_LARGE, "message": "The file is larger than 25 MB."}
    declared = request.headers.get("content-length")
    if declared is not None and (not declared.isdigit() or int(declared) > extract.MAX_INPUT_BYTES):
        return JSONResponse(status_code=200, content=too_large)
    body = bytearray()
    async for chunk in request.stream():
        body.extend(chunk)
        if len(body) > extract.MAX_INPUT_BYTES:
            return JSONResponse(status_code=200, content=too_large)
    try:
        async with _extract_slots:
            result = await run_in_threadpool(isolate.run, bytes(body), max_pages)
    except isolate.ExtractionFailed as e:
        return JSONResponse(status_code=503, content={"detail": str(e)})
    return JSONResponse(status_code=200, content=result)
