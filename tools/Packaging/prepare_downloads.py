"""Prepare verified installers for the GitHub Releases per-asset size limit."""

import hashlib
import json
import os
import subprocess
from pathlib import Path

ASSET_LIMIT = 2 * 1024**3
VOLUME_MIB = 1900
BLOCK_SIZE = 1024**2


def digest(path):
    with path.open("rb") as stream:
        checksum = hashlib.sha256()
        for block in iter(lambda: stream.read(BLOCK_SIZE), b""):
            checksum.update(block)
        return checksum.hexdigest()


def package(path, *, limit=ASSET_LIMIT, volume_mib=VOLUME_MIB):
    if path.stat().st_size < limit:
        return [path]
    archive = path.name + ".7z"
    subprocess.run(
        ["7z", "a", "-mx=0", f"-v{volume_mib}m", archive, path.name],
        cwd=path.parent,
        check=True,
    )
    volumes = sorted(path.parent.glob(archive + ".[0-9][0-9][0-9]"))
    if not volumes or any(part.stat().st_size >= limit for part in volumes):
        raise ValueError(f"Missing or oversized volumes for {path.name}")
    checksum = hashlib.sha256()
    with subprocess.Popen(
        ["7z", "x", "-so", volumes[0].name], cwd=path.parent, stdout=subprocess.PIPE
    ) as extract:
        for block in iter(lambda: extract.stdout.read(BLOCK_SIZE), b""):
            checksum.update(block)
        if extract.wait() or checksum.hexdigest() != digest(path):
            raise ValueError(f"Reassembled installer differs from {path.name}")
    return volumes


def main():
    root = Path("artifacts/release")
    (installer,) = root.glob("*.exe")
    (country,) = root.glob("*-Belarus.apk")
    (light,) = root.glob("*-Minsk.apk")
    run = int(os.environ["REQUESTED_RUN"])
    repo = os.environ["GITHUB_REPOSITORY"]
    artifacts = json.loads(
        subprocess.check_output(
            ["gh", "api", f"repos/{repo}/actions/runs/{run}/artifacts?per_page=100"]
        )
    )["artifacts"]
    (windows,) = [
        item
        for item in artifacts
        if item["name"] == "full-belarus-windows-installer" and not item["expired"]
    ]
    url = f"https://github.com/{repo}/actions/runs/{run}/artifacts/{windows['id']}"
    notes = Path("tools/Packaging/release-notes.md").read_text(encoding="utf-8")
    assets = []
    checksums = []
    for file in (installer, country, light):
        checksums.append(f"{digest(file)}  {file.name}")
        parts = package(file)
        if parts != [file]:
            checksums.extend(f"{digest(part)}  {part.name}" for part in parts)
            # Only remove the disposable runner copy after verifying extraction.
            file.unlink()
        assets.extend(parts)
    if any(part.suffix == ".001" for part in assets):
        notes = (
            f"**[Windows x64 · вся Беларусь одним ZIP]({url})** "
            f"до {windows['expires_at'][:10]} с входом в GitHub. "
            "Распакуйте ZIP и запустите установщик.\n\n"
            "**Постоянные файлы ниже.** Для Windows скачайте все части "
            "`setup.exe.7z.001`, `.002` и далее с тем же именем в одну папку. "
            "Откройте первую часть в 7-Zip и извлеките EXE. "
            "Для Android аналогично извлеките APK из частей `Belarus.apk.7z.*`. "
            "Объединять файлы Windows и Android между собой не нужно.\n\n" + notes
        )
    Path("artifacts/notes.md").write_text(notes, encoding="utf-8")
    (root / "SHA256SUMS.txt").write_text("\n".join(checksums) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
