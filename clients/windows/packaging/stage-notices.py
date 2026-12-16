"""Collect upstream notices from this build only. No downloads or license inference."""

import json
import os
import sys
from pathlib import Path

NOTICE_NAMES = ("license", "licence", "copying", "copyright", "notice", "third-party-notices")


def notices(folder: Path) -> list[Path]:
    files = sorted(p for p in folder.iterdir() if p.is_file() and p.name.lower().startswith(NOTICE_NAMES))
    if not files:
        raise SystemExit(f"No upstream notices found for {folder.name}")
    return files


def main(stage: Path, assets: Path, rust_docs: Path) -> None:
    # Cargo emits compiler-artifact for cached crates too. Do not include the
    # entire registry, unrelated workspace packages or a machine-specific path.
    crates = {
        Path(event["manifest_path"]).parent
        for event in map(json.loads, sys.stdin.buffer)
        if event["reason"] == "compiler-artifact" and event["package_id"].startswith("registry+")
    }
    if not crates:
        raise SystemExit("No registry crates in the Cargo build output")
    parts = [
        "Freefall for Windows: third-party notices\n"
        "The Freefall license is in LICENSE.txt. See brain/python/LICENSE.txt for CPython\n"
        "and brain/python/Lib/site-packages for the installed wheels' own license files.\n"
        "Below are notices from the build's Rust crates (including build tools) and .NET runtime packs."
    ]

    def add(label: str, path: Path) -> None:
        content = path.read_text(encoding="utf-8-sig")
        if not content.strip():
            raise SystemExit(f"Empty notice: {label} / {path.name}")
        parts.append(f"===== {label} / {path.name} =====\n{content}")

    for crate in sorted(crates, key=lambda p: p.name):
        for notice in notices(crate):
            add(f"Rust / {crate.name}", notice)
    # Keep the toolchain's library notices as inert text, not a browser launch.
    for path in sorted((rust_docs / "licenses").glob("*.txt")):
        add("Rust toolchain", path)
    library = rust_docs / "COPYRIGHT-library.html"
    if library.is_file():
        add("Rust standard library", library)

    # Use the runtime versions actually published, not the SDK version or
    # the newest global cache entry. WindowsDesktop ships LICENSE without .TXT.
    roots = [Path(folder) for folder in json.loads(assets.read_bytes())["packageFolders"]]
    if os.environ.get("DOTNET_ROOT"):
        roots.append(Path(os.environ["DOTNET_ROOT"]) / "packs")
    libraries = json.loads((stage / "desktop/Freefall.Desktop.deps.json").read_bytes())["libraries"]
    for key, entry in sorted(libraries.items()):
        if entry["type"] != "runtimepack":
            continue
        package, version = key.removeprefix("runtimepack.").split("/")
        candidates = (root / package.lower() / version for root in roots)
        pack = next((path for path in candidates if path.is_dir()), None)
        if not pack:
            raise SystemExit(f"Missing published runtime pack: {key}")
        for notice in notices(pack):
            add(f".NET / {package} {version}", notice)

    (stage / "THIRD-PARTY-NOTICES.txt").write_text("\n\n".join(parts) + "\n", encoding="utf-8", newline="\n")
    print(f"Staged notices from {len(crates)} Rust crates and published .NET runtime packs")


if __name__ == "__main__":
    main(*map(Path, sys.argv[1:]))
