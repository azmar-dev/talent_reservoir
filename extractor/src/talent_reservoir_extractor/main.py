"""FastAPI app. Phase 0: health only. Phase 4 adds POST /extract (doc 03 §4)."""

import shutil

from fastapi import FastAPI
from fastapi.responses import JSONResponse

from . import __version__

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
