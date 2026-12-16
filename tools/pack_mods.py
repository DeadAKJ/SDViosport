#!/usr/bin/env python3
"""
Pack enabled Stardew Valley mod assets into a single 16 KB-aligned mmap-friendly
`.sdvpak` archive (`SDVP` v1) matching `src/Native/sdv_native/src/sdvpak.rs`.
"""

import argparse
import os
import shutil
import struct
import sys
import tempfile
from pathlib import Path

SDVP_MAGIC = 0x50564453  # "SDVP"
SDVP_VERSION = 1
HEADER_SIZE = 32
INDEX_ENTRY_SIZE = 32
PAYLOAD_ALIGN = 16384

EXCLUDED_FILES = {"config.json", "manifest.json", ".ds_store"}
EXCLUDED_EXTS = {".tmp", ".sdvpak", ".dll", ".pdb"}


def fnv1a_64(data: bytes) -> int:
    h = 0xCBF29CE484222325
    for b in data:
        h ^= b
        h = (h * 0x0100000001B3) & 0xFFFFFFFFFFFFFFFF
    return h


def normalize_key(rel_path: str) -> str:
    norm = rel_path.replace("\\", "/")
    while "//" in norm:
        norm = norm.replace("//", "/")
    norm = norm.lstrip("./").lstrip("/")
    return norm.lower()


def should_exclude(rel_norm: str, filename: str) -> bool:
    lower_name = filename.lower()
    if lower_name in EXCLUDED_FILES:
        return True
    if any(lower_name.endswith(ext) for ext in EXCLUDED_EXTS):
        return True
    for seg in rel_norm.split("/"):
        ls = seg.lower()
        if ls.startswith(".disabled_") or ls.startswith(".disabled-") or ls == ".git":
            return True
    return False


def align_up(v: int, align: int = PAYLOAD_ALIGN) -> int:
    return (v + align - 1) & ~(align - 1)


def build_sdvpak(mods_dir: Path, output_path: Path) -> tuple[int, int]:
    if not mods_dir.is_dir():
        raise FileNotFoundError(f"Mods directory not found: {mods_dir}")

    entries = []
    for root, dirs, files in os.walk(mods_dir):
        rel_dir = Path(root).relative_to(mods_dir)
        # Prune disabled/.git directories early
        pruned = []
        for d in dirs:
            d_lower = d.lower()
            if d_lower.startswith(".disabled_") or d_lower.startswith(".disabled-") or d_lower == ".git":
                continue
            pruned.append(d)
        dirs[:] = pruned

        for f in files:
            full = Path(root) / f
            rel = normalize_key(str(rel_dir / f) if str(rel_dir) != "." else f)
            if should_exclude(rel, f):
                continue
            key_bytes = rel.encode("utf-8")
            entries.append({
                "hash": fnv1a_64(key_bytes),
                "key": rel,
                "key_bytes": key_bytes,
                "path": full,
                "len": full.stat().st_size,
            })

    entries.sort(key=lambda e: (e["hash"], e["key"]))

    strings_blob = bytearray()
    for e in entries:
        e["path_offset"] = len(strings_blob)
        strings_blob.extend(e["key_bytes"])

    index_offset = HEADER_SIZE
    strings_offset = index_offset + len(entries) * INDEX_ENTRY_SIZE
    cursor = align_up(strings_offset + len(strings_blob))
    for e in entries:
        e["data_offset"] = cursor
        cursor = align_up(cursor + e["len"])

    output_path.parent.mkdir(parents=True, exist_ok=True)
    tmp_path = output_path.with_suffix(".sdvpak.tmp")
    with open(tmp_path, "wb") as out:
        header = struct.pack(
            "<IIIIQQ",
            SDVP_MAGIC,
            SDVP_VERSION,
            len(entries),
            0,
            index_offset,
            strings_offset,
        )
        out.write(header)

        for e in entries:
            rec = struct.pack(
                "<QIIQQ",
                e["hash"],
                e["path_offset"],
                len(e["key_bytes"]),
                e["data_offset"],
                e["len"],
            )
            out.write(rec)

        out.write(strings_blob)
        written = strings_offset + len(strings_blob)

        for e in entries:
            pad = e["data_offset"] - written
            if pad > 0:
                out.write(b"\x00" * pad)
                written += pad
            with open(e["path"], "rb") as src:
                while True:
                    chunk = src.read(65536)
                    if not chunk:
                        break
                    out.write(chunk)
                    written += len(chunk)

    os.replace(tmp_path, output_path)
    return len(entries), output_path.stat().st_size


def verify_sdvpak(pak_path: Path, sample_key: str | None = None) -> tuple[int, bytes | None]:
    with open(pak_path, "rb") as f:
        header = f.read(HEADER_SIZE)
        if len(header) < HEADER_SIZE:
            raise ValueError("Truncated SDVP header")
        magic, version, count, _, idx_off, str_off = struct.unpack("<IIIIQQ", header)
        if magic != SDVP_MAGIC or version != SDVP_VERSION:
            raise ValueError(f"Invalid SDVP magic/version: {hex(magic)} v{version}")

        f.seek(idx_off)
        raw_idx = f.read(count * INDEX_ENTRY_SIZE)
        records = []
        prev_hash = 0
        for i in range(count):
            h, poff, plen, doff, dlen = struct.unpack_from("<QIIQQ", raw_idx, i * INDEX_ENTRY_SIZE)
            if i > 0 and h < prev_hash:
                raise ValueError("Index is not sorted by hash")
            if doff % PAYLOAD_ALIGN != 0:
                raise ValueError(f"Unaligned payload offset {doff}")
            prev_hash = h
            records.append((h, poff, plen, doff, dlen))

        sample_data = None
        if sample_key is not None:
            norm = normalize_key(sample_key).encode("utf-8")
            target_hash = fnv1a_64(norm)
            for h, poff, plen, doff, dlen in records:
                if h == target_hash:
                    f.seek(str_off + poff)
                    if f.read(plen) == norm:
                        f.seek(doff)
                        sample_data = f.read(dlen)
                        break
        return count, sample_data


def run_self_test() -> int:
    tmp = Path(tempfile.mkdtemp(prefix="sdvpak_test_"))
    try:
        mods = tmp / "Mods"
        assets = mods / "DemoMod" / "assets"
        assets.mkdir(parents=True)
        (assets / "SpriteSheet.png").write_bytes(b"PNG_TEST_PAYLOAD")
        (mods / "DemoMod" / "config.json").write_text("{}", encoding="utf-8")
        (mods / "DemoMod" / "manifest.json").write_text("{}", encoding="utf-8")
        (mods / ".disabled_OldMod").mkdir()
        (mods / ".disabled_OldMod" / "old.json").write_text("{}", encoding="utf-8")

        pak = tmp / "mods.sdvpak"
        count, size = build_sdvpak(mods, pak)
        assert count == 1, f"Expected 1 asset, got {count}"
        verified_count, payload = verify_sdvpak(pak, "DemoMod\\assets\\SpriteSheet.png")
        assert verified_count == 1
        assert payload == b"PNG_TEST_PAYLOAD"
        print(f"[self-test] PASS: packed={count}, size={size} bytes, 16KB-aligned verified.")
        return 0
    finally:
        shutil.rmtree(tmp, ignore_errors=True)


def main() -> int:
    parser = argparse.ArgumentParser(description="Pack Stardew Valley mods into 16 KB-aligned .sdvpak archive.")
    parser.add_argument("--mods-dir", type=Path, help="Path to Mods directory")
    parser.add_argument("--output", type=Path, help="Output .sdvpak path (defaults to <mods-dir>/mods.sdvpak)")
    parser.add_argument("--verify", action="store_true", help="Verify archive after building")
    parser.add_argument("--self-test", action="store_true", help="Run built-in binary format self-test")
    args = parser.parse_args()

    if args.self_test:
        return run_self_test()

    if not args.mods_dir:
        parser.error("--mods-dir is required unless --self-test is specified")

    out = args.output or (args.mods_dir / "mods.sdvpak")
    count, size = build_sdvpak(args.mods_dir, out)
    print(f"Packed {count} mod asset(s) into {out} ({size / (1024 * 1024):.2f} MB).")
    if args.verify:
        v_count, _ = verify_sdvpak(out)
        print(f"Verified {v_count} sorted 16 KB-aligned entries.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
