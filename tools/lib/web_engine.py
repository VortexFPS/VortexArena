"""Pinned browser engine identity shared by the builder and export verifier."""

import hashlib
from pathlib import Path


WEB_LOCK = Path(__file__).resolve().parents[1] / "engine-patches/web/web-engine.lock.json"


def build_marker(lock: dict) -> str:
    inputs = [lock["engine"]["revision"], lock["engine"]["patched_tree"], lock["emscripten"], *lock["scons"]]
    digest = hashlib.sha256("\0".join(inputs).encode("ascii")).hexdigest()
    return f"vortex-web-engine:{digest}"


def wasm_has_marker(blob: bytes, marker: bytes) -> bool:
    """Search the final module's data section, excluding names, metadata and trailing bytes."""
    if not blob.startswith(b"\0asm\x01\0\0\0"):
        return False
    offset = 8
    found = False
    while offset < len(blob):
        section_id = blob[offset]
        offset += 1
        size = 0
        for shift in range(0, 35, 7):
            if offset >= len(blob):
                return False
            byte = blob[offset]
            offset += 1
            size |= (byte & 0x7f) << shift
            if byte < 0x80:
                break
        else:
            return False
        end = offset + size
        if size > 0xffffffff or end > len(blob):
            return False
        if section_id == 11 and blob.find(marker + b"\0", offset, end) >= 0:
            found = True
        offset = end
    return found
