#!/usr/bin/env python3
"""Create a clean EAgentX-tf source archive without local build artifacts."""

from __future__ import annotations

import argparse
import os
from pathlib import Path
import zipfile

EXCLUDED_DIRS = {
    ".git", ".idea", ".vs", ".vscode-server", "dist", "out", "bin", "obj",
    "__pycache__", ".compiler",
}
EXCLUDED_FILES = {
    "assets/tf.exe",
    "assets/tf.version",
    "tools/shoot/Shoot.exe",
    "tests/deep/Harness.exe",
    "tests/deep/ProviderDeep.exe",
    "tests/deep/UiCrashTest.exe",
    "tests/deep/report.txt",
}
EXCLUDED_SUFFIXES = {".log", ".pdb", ".ilk", ".obj", ".tmp", ".user", ".suo"}


def should_include(path: Path, root: Path, output: Path) -> bool:
    relative = path.relative_to(root)
    if any(part in EXCLUDED_DIRS for part in relative.parts):
        return False
    key = relative.as_posix()
    if key in EXCLUDED_FILES:
        return False
    if path.suffix.lower() in EXCLUDED_SUFFIXES:
        return False
    if path.resolve() == output:
        return False
    return path.is_file() and not path.is_symlink()


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, help="output ZIP (default: dist/EAgentX-tf-source.zip)")
    args = parser.parse_args()

    root = Path(__file__).resolve().parents[1]
    output = (args.output or (root / "dist" / "EAgentX-tf-source.zip")).resolve()
    output.parent.mkdir(parents=True, exist_ok=True)

    files = []
    for current, directories, names in os.walk(root, topdown=True):
        directories[:] = sorted(name for name in directories if name not in EXCLUDED_DIRS)
        base = Path(current)
        for name in names:
            path = base / name
            if should_include(path, root, output):
                files.append(path)
    files.sort(key=lambda item: item.relative_to(root).as_posix().lower())
    if not files:
        raise SystemExit("No source files found; refusing to create an empty archive.")

    with zipfile.ZipFile(output, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=9) as archive:
        for path in files:
            name = "EAgentX-tf/" + path.relative_to(root).as_posix()
            archive.write(path, name)

    with zipfile.ZipFile(output, "r") as archive:
        bad = archive.testzip()
        if bad:
            raise SystemExit("ZIP CRC verification failed: " + bad)
        names = archive.namelist()

    print("Source archive: " + str(output))
    print("Files: " + str(len(names)))
    print("Size: " + format(output.stat().st_size, ",") + " bytes")
    print("Excluded: .git/.idea/build outputs/generated tf.exe/test binaries/logs")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
