"""Links to /static files that change with the file, so a browser fetches
the new copy after an update instead of running one it cached."""

from __future__ import annotations

import hashlib
from pathlib import Path

STATIC = Path(__file__).parent / "static"
_hashes: dict[str, tuple[float, str]] = {}


def asset(name: str) -> str:
    """/static/<name>?v=<first 12 hex of the file's sha256>."""
    path = STATIC / name
    try:
        mtime = path.stat().st_mtime
    except OSError:
        return f"/static/{name}"
    cached = _hashes.get(name)
    if not cached or cached[0] != mtime:
        cached = (mtime, hashlib.sha256(path.read_bytes()).hexdigest()[:12])
        _hashes[name] = cached
    return f"/static/{name}?v={cached[1]}"
