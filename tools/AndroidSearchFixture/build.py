"""Build a signed, isolated APK from pinned app code plus the test-only probe."""

import argparse
import hashlib
import json
import os
import shutil
import subprocess
from pathlib import Path

from tools.AndroidSearchFixture.prepare import APP_ID, APP_SHA, prepare


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--app", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    app, output = args.app.resolve(), args.output.resolve()
    key = Path(os.environ["ANDROID_SIGNING_KEYSTORE"]).resolve()
    if not key.is_file():
        raise ValueError("An ephemeral fixture signing key is required")
    harness = Path(__file__).resolve().parents[2]
    if (harness / ".editorconfig").read_bytes() != (app / ".editorconfig").read_bytes():
        raise ValueError(
            "Fixture and pinned application must use identical analyzer policy"
        )
    prepare(app, output / "package")
    project = app / "src/CableRoutePlanner.Android"
    sdk = os.environ["ANDROID_HOME"]
    subprocess.run(
        ["dotnet", "restore", str(project), "--locked-mode"], cwd=app, check=True
    )
    subprocess.run(
        [
            "dotnet",
            "publish",
            str(project),
            "-c",
            "Release",
            "--no-restore",
            f"-p:AndroidSdkDirectory={sdk}",
            f"-p:ApplicationId={APP_ID}",
            "-p:AndroidSearchFixture=true",
            f"-p:CustomAfterMicrosoftCommonTargets={Path(__file__).with_name('Fixture.targets').resolve()}",
            f"-p:GeodataDirectory={output / 'package'}",
            "-p:AndroidKeyStore=true",
            f"-p:AndroidSigningKeyStore={key}",
            "-p:AndroidSigningKeyAlias=androiddebugkey",
            "-p:AndroidSigningKeyPass=android",
            "-p:AndroidSigningStorePass=android",
        ],
        cwd=app,
        check=True,
    )
    apks = list(
        (project / "bin/Release/net8.0-android/publish").glob(f"{APP_ID}-Signed.apk")
    )
    if len(apks) != 1:
        raise ValueError("Expected exactly one signed fixture APK in a fresh checkout")
    apk = output / "fixture.apk"
    shutil.copyfile(apks[0], apk)
    report = {
        "appSourceSha": APP_SHA,
        "appId": APP_ID,
        "apkBytes": apk.stat().st_size,
        "apkSha256": hashlib.sha256(apk.read_bytes()).hexdigest(),
        "harnessHeadSha": subprocess.check_output(
            ["git", "rev-parse", "HEAD"], cwd=harness, text=True
        ).strip(),
        "harnessDirty": bool(
            subprocess.check_output(
                ["git", "status", "--porcelain", "--untracked-files=all"],
                cwd=harness,
                text=True,
            )
        ),
        "harnessFilesSha256": {
            path.relative_to(harness).as_posix(): hashlib.sha256(
                path.read_bytes()
            ).hexdigest()
            for path in sorted((harness / "tools/AndroidSearchFixture").iterdir())
            if path.is_file()
        },
        "productionAcceptance": False,
    }
    (output / "build.json").write_text(
        json.dumps(report, indent=2) + "\n", encoding="utf-8"
    )


if __name__ == "__main__":
    main()
