# Sandboxed extractor: parses untrusted files. Runs with no egress, non-root, read-only root fs (doc 03 §4).
ARG PYTHON_IMAGE=python:3.12-slim-bookworm@sha256:44cf1793efa7c7a476bb0f2cff81443f4a072c90c1cb127e2924933daa3e8c64
FROM ghcr.io/astral-sh/uv:0.13.13@sha256:b22461f453ec935bce4a4c3f81f6a0b108868936a28d19ba268187a561bb27af AS uv

FROM ${PYTHON_IMAGE} AS build
COPY --from=uv /uv /usr/local/bin/uv
ENV UV_COMPILE_BYTECODE=1 UV_LINK_MODE=copy UV_PYTHON_DOWNLOADS=never
WORKDIR /app
COPY pyproject.toml uv.lock .python-version ./
RUN uv sync --frozen --no-dev --no-install-project
COPY src ./src
RUN uv sync --frozen --no-dev

FROM ${PYTHON_IMAGE} AS runtime
# Pinned base image plus the OS security fixes published since (CI: Trivy).
RUN (for i in 1 2 3 4 5; do apt-get update && break; echo 'apt mirror not ready, retrying'; sleep 20; done) \
 && apt-get upgrade -y --no-install-recommends \
 && apt-get install -y --no-install-recommends \
      libreoffice-writer-nogui \
      tesseract-ocr tesseract-ocr-eng \
      fonts-dejavu-core fonts-liberation \
      libfribidi0 \
 && rm -rf /var/lib/apt/lists/* \
 && groupadd --gid 10002 extractor \
 && useradd --uid 10002 --gid 10002 --no-create-home --home-dir /tmp --shell /usr/sbin/nologin extractor
# Free software (ADR 0023): the license and third-party notices travel with the image.
LABEL org.opencontainers.image.licenses="AGPL-3.0-or-later" \
      org.opencontainers.image.title="talent-reservoir-extractor"
COPY LICENSE THIRD_PARTY_NOTICES.md /licenses/
WORKDIR /app
COPY --from=build /app /app
ENV PATH="/app/.venv/bin:$PATH" \
    HOME=/tmp \
    PYTHONDONTWRITEBYTECODE=1 \
    PYTHONUNBUFFERED=1
USER 10002:10002
EXPOSE 8000
HEALTHCHECK --interval=15s --timeout=5s --start-period=20s --retries=3 \
  CMD ["python", "-c", "import sys,urllib.request; sys.exit(0 if urllib.request.urlopen('http://127.0.0.1:8000/health', timeout=4).status == 200 else 1)"]
CMD ["uvicorn", "talent_reservoir_extractor.main:app", "--host", "0.0.0.0", "--port", "8000", "--no-access-log"]

# Test image: the runtime plus pytest, so tests that need LibreOffice and Tesseract run against the real tools.
#   docker build --target test -t talent-reservoir/extractor-test extractor && docker run --rm --network none talent-reservoir/extractor-test
FROM runtime AS test
USER root
COPY --from=uv /uv /usr/local/bin/uv
ENV UV_COMPILE_BYTECODE=1 UV_LINK_MODE=copy UV_PYTHON_DOWNLOADS=never
RUN uv sync --frozen && rm /usr/local/bin/uv
COPY tests ./tests
USER 10002:10002
CMD ["python", "-m", "pytest", "-p", "no:cacheprovider"]

# Default target (last stage): the runtime image.
FROM runtime
