"""FastAPI app: health, branding image normalization (ADR 0007), job card images (ADR 0017) and CV extraction (doc 03 §4, ADR 0010)."""

import asyncio
import json
import os
import shutil

from fastapi import FastAPI, Request
from fastapi.concurrency import run_in_threadpool
from fastapi.responses import JSONResponse, Response

from . import __version__, cards, extract, images, isolate

isolate.make_undumpable()  # review M1: extraction children (same UID) cannot ptrace or read this process

app = FastAPI(title="talent-reservoir-extractor", version=__version__, docs_url=None, redoc_url=None, openapi_url=None)

# External tools the extraction pipeline needs inside the container.
REQUIRED_TOOLS = {"libreoffice": "soffice", "tesseract": "tesseract"}


def _tool_status() -> dict[str, bool]:
    return {name: shutil.which(binary) is not None for name, binary in REQUIRED_TOOLS.items()}


MIN_FREE_PIDS = 32


def _free_pids() -> int | None:
    """PIDs left in this container's cgroup (pids_limit), or None when unlimited or unknown (review M2)."""
    try:
        with open("/sys/fs/cgroup/pids.max") as f:
            limit = f.read().strip()
        with open("/sys/fs/cgroup/pids.current") as f:
            current = int(f.read().strip())
    except (OSError, ValueError):
        return None
    return None if limit == "max" else int(limit) - current


@app.get("/health")
def health() -> JSONResponse:
    tools = _tool_status()
    free = _free_pids()
    ok = all(tools.values()) and (free is None or free >= MIN_FREE_PIDS)
    status = "ok" if ok else ("missing-tools" if not all(tools.values()) else "low-pids")
    return JSONResponse(
        status_code=200 if ok else 503,
        content={"status": status, "version": __version__, "tools": tools},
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


MAX_CARD_REQUEST_BYTES = 6 * 1024 * 1024  # the logo (at most 4 MB) as base64, plus short texts


@app.post("/images/job-card")
async def job_card(request: Request) -> Response:
    """JSON (texts, colours, size, the organization's clean logo PNG) in; the social post card PNG out (ADR 0017)."""
    declared = request.headers.get("content-length")
    if declared is not None and (not declared.isdigit() or int(declared) > MAX_CARD_REQUEST_BYTES):
        return JSONResponse(status_code=413, content={"detail": "The request is too large."})
    body = bytearray()
    async for chunk in request.stream():
        body.extend(chunk)
        if len(body) > MAX_CARD_REQUEST_BYTES:
            return JSONResponse(status_code=413, content={"detail": "The request is too large."})
    try:
        payload = json.loads(body)
    except (ValueError, RecursionError):
        return JSONResponse(status_code=400, content={"detail": "The request is not valid JSON."})
    try:
        async with _image_slot:
            png = await run_in_threadpool(cards.from_request, payload)
    except cards.CardRejected as e:
        return JSONResponse(status_code=422, content={"detail": str(e)})
    return Response(
        content=png,
        media_type="image/png",
        headers={"X-Image-Width": str(payload["width"]), "X-Image-Height": str(payload["height"])},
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
