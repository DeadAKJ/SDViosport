#!/usr/bin/env python3
"""
Prepares a user-supplied PC `Game_Files/` bundle for private LLVM Full-AOT compilation
with `SDViOS.csproj` (`-p:EnableLlvmAot=true -p:AotCoreAssembliesDir=...`).

Never commits or redistributes proprietary game binaries; outputs to `./aot_core_bundle/`
(which is gitignored) and optionally zips it for private GitHub Actions dispatch.
"""

import argparse
import shutil
import subprocess
import sys
import zipfile
from pathlib import Path

REQUIRED_CORE_DLLS = [
    "Stardew Valley.dll",
    "StardewModdingAPI.dll",
    "xTile.dll",
    "StardewValley.GameData.dll",
    "Lidgren.Network.dll",
    "BmFont.dll",
]

OPTIONAL_AOT_DLLS = [
    "CPExtBmFont.dll",
    "Stardew Valley.XmlSerializers.dll",
    "System.Data.HashFunction.Core.dll",
    "System.Data.HashFunction.Interfaces.dll",
    "System.Data.HashFunction.xxHash.dll",
    "TextCopy.dll",
]


def prepare_aot_bundle(
    game_files_dir: Path,
    out_dir: Path,
    mods_dir: Path | None = None,
    apply_netrect: bool = True,
    make_zip: bool = False,
) -> Path:
    if not game_files_dir.is_dir():
        raise FileNotFoundError(f"Game_Files directory not found: {game_files_dir}")

    for dll in REQUIRED_CORE_DLLS:
        if not (game_files_dir / dll).is_file():
            raise FileNotFoundError(f"Required core assembly missing: {game_files_dir / dll}")

    out_dir.mkdir(parents=True, exist_ok=True)
    for dll in REQUIRED_CORE_DLLS + OPTIONAL_AOT_DLLS:
        src = game_files_dir / dll
        if src.is_file():
            shutil.copy2(src, out_dir / dll)

    smapi_internal_src = game_files_dir / "smapi-internal"
    if smapi_internal_src.is_dir():
        shutil.copytree(smapi_internal_src, out_dir / "smapi-internal", dirs_exist_ok=True)

    # Optionally include heavy framework mod DLLs for AOT compilation (ContentPatcher, SpaceCore)
    if mods_dir and mods_dir.is_dir():
        for framework_name in ("ContentPatcher.dll", "SpaceCore.dll", "FarmTypeManager.dll"):
            for match in mods_dir.rglob(framework_name):
                if ".disabled_" not in str(match).lower():
                    shutil.copy2(match, out_dir / framework_name)
                    break

    if apply_netrect:
        repo_root = Path(__file__).resolve().parent.parent
        patcher_proj = repo_root / "tools" / "PatchMonoGame" / "PatchMonoGame.csproj"
        sdv_dll = out_dir / "Stardew Valley.dll"
        if patcher_proj.is_file():
            subprocess.run(
                ["dotnet", "run", "--project", str(patcher_proj), "--", "--apply-netrect-patch", str(sdv_dll)],
                check=True,
            )

    if make_zip:
        zip_path = out_dir.with_suffix(".zip")
        with zipfile.ZipFile(zip_path, "w", compression=zipfile.ZIP_DEFLATED) as zf:
            for item in out_dir.rglob("*"):
                if item.is_file():
                    zf.write(item, item.relative_to(out_dir))
        return zip_path

    return out_dir


def main() -> int:
    parser = argparse.ArgumentParser(description="Prepare user-supplied Game_Files for LLVM Full-AOT IPA build.")
    parser.add_argument(
        "--game-files",
        type=Path,
        default=Path(r"C:\Users\User\Desktop\SDVport Version\Game_Files"),
        help="Path to PC Game_Files folder",
    )
    parser.add_argument("--mods-dir", type=Path, default=None, help="Optional Mods dir to pull ContentPatcher/SpaceCore DLLs")
    parser.add_argument("--out-dir", type=Path, default=Path("aot_core_bundle"), help="Output bundle directory")
    parser.add_argument("--skip-netrect", action="store_true", help="Skip NetRectangle ARM64 IL patching")
    parser.add_argument("--zip", action="store_true", help="Also emit aot_core_bundle.zip")
    args = parser.parse_args()

    result = prepare_aot_bundle(
        args.game_files,
        args.out_dir,
        mods_dir=args.mods_dir,
        apply_netrect=not args.skip_netrect,
        make_zip=args.zip,
    )
    print(f"Prepared AOT core bundle at: {result}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
