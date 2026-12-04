"""Runs one extraction in a fresh child process with a hard timeout and resource limits.

A malicious or broken document can crash, hang or exhaust a parser. Doing the work in a child process (its own
session, so LibreOffice and Tesseract helpers die with it) keeps the server itself healthy: the request fails, the
next one starts clean.
"""

from __future__ import annotations

import ctypes
import json
import os
import resource
import signal
import subprocess
import shutil
import sys
import tempfile

from . import extract

TIMEOUT_S = int(os.environ.get("TALENT_RESERVOIR_EXTRACT_TIMEOUT_S", "60"))
MEMORY_LIMIT_BYTES = int(os.environ.get("TALENT_RESERVOIR_EXTRACT_MEMORY_MB", "1024")) * 1024 * 1024
MAX_RESULT_BYTES = 96 * 1024 * 1024


class ExtractionFailed(Exception):
    """A transient or unexplained failure (timeout, crash): the caller may retry."""


TIMED_OUT = {
    "status": "rejected",
    "reason": extract.TOO_LARGE,
    "message": "The file took too long to process. It needs manual review.",
}


def run(data: bytes, max_pages: int) -> dict:
    """One extraction in a fresh child. A timeout is a definite answer (manual review), not a retry (review L3)."""
    cmd = [sys.executable, "-I", "-m", "talent_reservoir_extractor.isolate", str(max_pages)]
    # The parent owns the per-request temp dir, so the CV bytes and LibreOffice profile are removed even when the
    # child is killed (review L4).
    workdir = tempfile.mkdtemp(prefix="extract-")
    try:
        with subprocess.Popen(cmd, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                              start_new_session=True, env=_child_env(workdir)) as proc:
            try:
                out, _ = proc.communicate(data, timeout=TIMEOUT_S)
            except subprocess.TimeoutExpired:
                return dict(TIMED_OUT)
            finally:
                _kill(proc)  # the whole group: LibreOffice and Tesseract helpers too
    finally:
        shutil.rmtree(workdir, ignore_errors=True)
    if proc.returncode != 0 or not out or len(out) > MAX_RESULT_BYTES:
        raise ExtractionFailed("Extraction crashed.")
    try:
        result = json.loads(out)
    except ValueError:
        raise ExtractionFailed("Extraction returned an unreadable result.") from None
    if not isinstance(result, dict) or result.get("status") not in ("ok", "rejected"):
        raise ExtractionFailed("Extraction returned an unreadable result.")
    return result


def _child_env(workdir: str) -> dict[str, str]:
    keep = ("PATH", "LANG", "LC_ALL", "TALENT_RESERVOIR_OCR_LANGUAGES", "VIRTUAL_ENV", "PYTHONPATH")
    env = {k: v for k, v in os.environ.items() if k in keep}
    env["PYTHONPATH"] = os.pathsep.join(p for p in sys.path if p)  # -I drops it; keep the installed package importable
    env["TMPDIR"] = workdir
    env["HOME"] = workdir
    return env


_PR_SET_DUMPABLE = 4


def make_undumpable() -> None:
    """
    Same-UID processes cannot ptrace this process or read /proc/<pid>/mem once it is not dumpable (review M1): a
    parser exploited in one extraction cannot reach into the server or another extraction's Python process.
    """
    try:
        ctypes.CDLL(None, use_errno=True).prctl(_PR_SET_DUMPABLE, 0, 0, 0, 0)
    except (OSError, AttributeError):
        pass


def _kill(proc: subprocess.Popen) -> None:
    for pid in extract._descendants(proc.pid):  # anything that left the group
        try:
            os.kill(pid, signal.SIGKILL)
        except (ProcessLookupError, PermissionError):
            pass
    try:
        os.killpg(proc.pid, signal.SIGKILL)
    except (ProcessLookupError, PermissionError):
        pass
    try:
        proc.wait(timeout=5)
    except subprocess.TimeoutExpired:
        pass


def _child(max_pages: int) -> int:
    make_undumpable()
    try:  # if memory runs out, the kernel kills this child (and soffice, which inherits it), not the server (review L2)
        with open("/proc/self/oom_score_adj", "w") as f:
            f.write("1000")
    except OSError:
        pass
    # Limits for this process and everything it starts (LibreOffice, Tesseract).
    resource.setrlimit(resource.RLIMIT_AS, (MEMORY_LIMIT_BYTES * 4, MEMORY_LIMIT_BYTES * 4))  # soffice maps a lot of address space
    resource.setrlimit(resource.RLIMIT_CPU, (TIMEOUT_S * 2, TIMEOUT_S * 2))
    resource.setrlimit(resource.RLIMIT_CORE, (0, 0))
    resource.setrlimit(resource.RLIMIT_FSIZE, (256 * 1024 * 1024, 256 * 1024 * 1024))
    data = sys.stdin.buffer.read(extract.MAX_INPUT_BYTES + 1)
    try:
        result = extract.extract(data, max_pages).to_json()
    except extract.Rejected as e:
        result = {"status": "rejected", "reason": e.reason, "message": str(e)}
    sys.stdout.write(json.dumps(result))
    sys.stdout.flush()
    return 0


if __name__ == "__main__":
    sys.exit(_child(int(sys.argv[1]) if len(sys.argv) > 1 else extract.DEFAULT_MAX_PAGES))
