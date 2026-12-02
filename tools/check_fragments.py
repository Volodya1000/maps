"""Validate fragments and require a new fragment in the PR/staged branch."""

import argparse
import os
import re
import subprocess
import xml.etree.ElementTree as ElementTree
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
NAME = re.compile(r"\d+\.(feature|bugfix|refactor|doc)\.md$")


def git(*args: str) -> str:
    return subprocess.check_output(
        ["git", *args], cwd=ROOT, text=True, encoding="utf-8"
    ).strip()


def release_version(ref: str) -> tuple[int, ...]:
    root = ElementTree.fromstring(git("show", f"{ref}:Directory.Build.props"))
    version = root.findtext(".//ReleaseVersion", default="").strip()
    if re.fullmatch(r"\d+\.\d+\.\d+", version) is None:
        raise ValueError("A release must define ReleaseVersion as major.minor.patch.")
    return tuple(int(part) for part in version.split("."))


def check_release(ancestor: str, staged: bool) -> bool:
    comparison = ["--cached", ancestor] if staged else [f"{ancestor}...HEAD"]
    changed = git("diff", "--name-only", *comparison).splitlines()
    if not {"CHANGELOG.md", "Directory.Build.props"}.issubset(changed):
        return False
    deleted = git("diff", "--name-only", "--diff-filter=D", *comparison).splitlines()
    fragments = [
        name
        for name in deleted
        if name.startswith("changes/") and NAME.fullmatch(Path(name).name)
    ]
    # CI can check a synthetic PR merge or a follow-up commit. Find the
    # fragment-consuming commit rather than assuming HEAD is the release.
    release_commit = git(
        "log",
        "-1",
        "--format=%H",
        "--diff-filter=D",
        f"{ancestor}..HEAD",
        "--",
        "changes",
    )
    source_ref = "HEAD" if staged else f"{release_commit}^"
    if not staged and not release_commit:
        return False
    source_fragments = [
        name
        for name in git(
            "ls-tree", "-r", "--name-only", source_ref, "changes"
        ).splitlines()
        if NAME.fullmatch(Path(name).name)
    ]
    fragment_refs = dict.fromkeys(fragments, ancestor)
    fragment_refs.update(dict.fromkeys(source_fragments, source_ref))
    if not fragment_refs:
        return False
    ref = "" if staged else "HEAD"
    remaining = (
        git("ls-files", "--cached", "changes")
        if staged
        else git("ls-tree", "-r", "--name-only", "HEAD", "changes")
    ).splitlines()
    if any(name != "changes/README.md" for name in remaining):
        raise ValueError("A release must consume all pending changelog fragments.")
    version = release_version(ref)
    if version <= release_version(ancestor):
        raise ValueError("ReleaseVersion must increase for a release.")
    marker = "<!-- towncrier release notes start -->"
    previous = git("show", f"{ancestor}:CHANGELOG.md")
    current = git("show", f"{ref}:CHANGELOG.md")
    old_header, separator, old_notes = previous.partition(marker)
    new_header, new_separator, new_notes = current.partition(marker)
    old_notes = old_notes.strip()
    new_notes = new_notes.strip()
    if (
        not separator
        or not new_separator
        or old_header != new_header
        or not old_notes
        or not new_notes.endswith(old_notes)
    ):
        raise ValueError("A release must preserve the published changelog history.")
    added_notes = new_notes[: -len(old_notes)].strip()
    title = re.match(r"## (\d+\.\d+\.\d+) — \d{4}-\d{2}-\d{2}\n", added_notes)
    if title is None or tuple(int(part) for part in title[1].split(".")) != version:
        raise ValueError("The new changelog heading must match ReleaseVersion.")
    normalized_notes = " ".join(added_notes.split())
    for fragment, fragment_ref in fragment_refs.items():
        content = git("show", f"{fragment_ref}:{fragment}")
        if not content or " ".join(content.split()) not in normalized_notes:
            raise ValueError(f"Released changelog is missing content from {fragment}.")
    print(f"Changelog: release consumes {len(fragment_refs)} fragment(s).")
    return True


def check(base: str, staged: bool) -> None:
    ancestor = git("merge-base", base, "HEAD")
    args = ["diff", "--name-only", "--diff-filter=ACMR"]
    args.extend(["--cached", ancestor] if staged else [f"{ancestor}...HEAD"])
    changed = git(*args).splitlines()
    comparison = ["--cached", ancestor] if staged else [f"{ancestor}...HEAD"]
    if git("diff", "--name-only", "--no-renames", *comparison, "--", "CHANGELOG.md"):
        if check_release(ancestor, staged):
            return
        raise ValueError("CHANGELOG.md may only change in a complete release snapshot.")
    fragments = [
        name
        for name in changed
        if name.startswith("changes/") and NAME.fullmatch(Path(name).name)
    ]
    if not fragments:
        raise ValueError(
            "Add changes/<issue-or-PR-number>.<feature|bugfix|refactor|doc>.md to this branch."
        )
    for path in (ROOT / "changes").iterdir():
        if path.name == "README.md":
            continue
        if (
            not path.is_file()
            or not NAME.fullmatch(path.name)
            or not path.read_text(encoding="utf-8").strip()
        ):
            raise ValueError(f"Invalid or empty fragment: {path.relative_to(ROOT)}")
    for fragment in fragments:
        text = (
            git("show", f":{fragment}") if staged else git("show", f"HEAD:{fragment}")
        )
        if not text.strip():
            raise ValueError(
                f"Empty fragment in {'index' if staged else 'HEAD'}: {fragment}"
            )
    print(
        f"Changelog: {len(fragments)} fragment(s) added or updated relative to {base}."
    )


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--base", default=os.environ.get("CHANGELOG_BASE", "origin/main")
    )
    parser.add_argument("--staged", action="store_true")
    options = parser.parse_args()
    try:
        check(options.base, options.staged)
    except (ValueError, ElementTree.ParseError, subprocess.CalledProcessError) as error:
        parser.exit(1, f"Changelog check failed: {error}\n")
