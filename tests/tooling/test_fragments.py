"""Exercise the hook against real isolated Git repositories and staged snapshots."""

import os
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

SOURCE = Path(__file__).resolve().parents[2] / "tools/check_fragments.py"


class FragmentChecks(unittest.TestCase):
    def setUp(self):
        # Hooks inherit the caller's Git directory/index/worktree. Child repos
        # must not use any of that state, including when running the checker.
        self.environment = {
            key: value
            for key, value in os.environ.items()
            if not key.startswith("GIT_")
        }
        self.directory = tempfile.TemporaryDirectory()
        self.addCleanup(self.directory.cleanup)
        self.root = Path(self.directory.name)
        (self.root / "tools").mkdir()
        (self.root / "changes").mkdir()
        shutil.copyfile(SOURCE, self.root / "tools/check_fragments.py")
        self.git("init", "-b", "main")
        self.git("config", "user.name", "Test")
        self.git("config", "user.email", "test@example.invalid")
        self.git("add", ".")
        self.git("commit", "-m", "baseline")
        self.git("branch", "base")

    def git(self, *args):
        return subprocess.check_output(
            ["git", *args],
            cwd=self.root,
            env=self.environment,
            text=True,
            stderr=subprocess.STDOUT,
        )

    def check(self, *args):
        return subprocess.run(
            [sys.executable, "tools/check_fragments.py", "--base", "base", *args],
            cwd=self.root,
            env=self.environment,
            text=True,
            capture_output=True,
        )

    def test_unstaged_fragment_cannot_satisfy_commit_check(self):
        (self.root / "changes/5.bugfix.md").write_text(
            "Fix visible behavior.\n", encoding="utf-8"
        )
        self.assertNotEqual(0, self.check("--staged").returncode)
        self.git("add", "changes/5.bugfix.md")
        self.assertEqual(0, self.check("--staged").returncode)

    def test_empty_index_is_not_hidden_by_nonempty_worktree(self):
        fragment = self.root / "changes/5.bugfix.md"
        fragment.write_text("", encoding="utf-8")
        self.git("add", ".")
        fragment.write_text("Only unstaged text.\n", encoding="utf-8")
        self.assertNotEqual(0, self.check("--staged").returncode)

    def test_committed_fragment_satisfies_pr_check_and_bad_name_fails(self):
        (self.root / "changes/5.feature.md").write_text(
            "New behavior.\n", encoding="utf-8"
        )
        self.git("add", ".")
        self.git("commit", "-m", "feature")
        self.assertEqual(0, self.check().returncode)
        (self.root / "changes/unknown.txt").write_text(
            "Wrong filename.\n", encoding="utf-8"
        )
        self.assertNotEqual(0, self.check().returncode)

    def prepare_release(self):
        (self.root / "changes/5.feature.md").write_text(
            "New behavior.\nSecond line.\n", encoding="utf-8"
        )
        (self.root / "CHANGELOG.md").write_text(
            "# Changes\n\n<!-- towncrier release notes start -->\n\n"
            "## 0.2.0 — 2026-10-23\n\nOld behavior.\n",
            encoding="utf-8",
        )
        (self.root / "Directory.Build.props").write_text(
            "<Project><PropertyGroup><ReleaseVersion>0.2.0</ReleaseVersion>"
            "</PropertyGroup></Project>\n",
            encoding="utf-8",
        )
        self.git("add", ".")
        self.git("commit", "-m", "pending feature")
        self.git("branch", "-f", "base")
        (self.root / "changes/5.feature.md").unlink()
        changelog = self.root / "CHANGELOG.md"
        changelog.write_text(
            changelog.read_text(encoding="utf-8").replace(
                "## 0.2.0",
                "## 0.3.0 — 2026-12-02\n\n### Features\n\n"
                "- New behavior.\n  Second line. ([#5](https://example.test/5))\n\n## 0.2.0",
            ),
            encoding="utf-8",
        )
        props = self.root / "Directory.Build.props"
        props.write_text(
            props.read_text(encoding="utf-8").replace("0.2.0", "0.3.0"),
            encoding="utf-8",
        )
        self.git("add", "-A")

    def test_towncrier_release_satisfies_staged_and_committed_checks(self):
        self.prepare_release()
        staged = self.check("--staged")
        self.assertEqual(0, staged.returncode, staged.stderr)
        self.git("commit", "-m", "release")
        committed = self.check()
        self.assertEqual(0, committed.returncode, committed.stderr)

    def test_release_requires_fragment_content_in_changelog(self):
        self.prepare_release()
        changelog = self.root / "CHANGELOG.md"
        changelog.write_text(
            changelog.read_text(encoding="utf-8").replace(
                "New behavior.", "Unrelated entry."
            ),
            encoding="utf-8",
        )
        self.git("add", "CHANGELOG.md")
        self.assertNotEqual(0, self.check("--staged").returncode)

    def test_release_requires_matching_increased_version(self):
        self.prepare_release()
        props = self.root / "Directory.Build.props"
        release_props = props.read_text(encoding="utf-8")
        for version in ("0.2.0", "0.1.0", "0.4.0", "next"):
            with self.subTest(version=version):
                props.write_text(
                    release_props.replace("0.3.0", version), encoding="utf-8"
                )
                self.git("add", "Directory.Build.props")
                self.assertNotEqual(0, self.check("--staged").returncode)

    def test_release_cannot_rewrite_published_history(self):
        self.prepare_release()
        changelog = self.root / "CHANGELOG.md"
        changelog.write_text(
            changelog.read_text(encoding="utf-8").replace(
                "Old behavior.", "Changed history."
            ),
            encoding="utf-8",
        )
        self.git("add", "CHANGELOG.md")
        self.assertNotEqual(0, self.check("--staged").returncode)

    def test_release_requires_consuming_all_pending_fragments(self):
        self.prepare_release()
        self.git(
            "restore", "--source=base", "--staged", "--worktree", "changes/5.feature.md"
        )
        self.assertNotEqual(0, self.check("--staged").returncode)

    def test_release_cannot_keep_a_new_fragment_to_bypass_validation(self):
        self.prepare_release()
        (self.root / "changes/6.bugfix.md").write_text(
            "Another fix.\n", encoding="utf-8"
        )
        self.git("add", "changes/6.bugfix.md")
        self.assertNotEqual(0, self.check("--staged").returncode)

    def test_release_checks_fragments_added_in_preparation_commit(self):
        self.prepare_release()
        release_files = {
            name: (self.root / name).read_text(encoding="utf-8")
            for name in ("CHANGELOG.md", "Directory.Build.props")
        }
        self.git("reset", "--hard", "base")
        (self.root / "changes/6.bugfix.md").write_text(
            "Preparation fix.\n", encoding="utf-8"
        )
        self.git("add", ".")
        self.git("commit", "-m", "prepare release")
        for name, content in release_files.items():
            (self.root / name).write_text(content, encoding="utf-8")
        (self.root / "changes/5.feature.md").unlink()
        (self.root / "changes/6.bugfix.md").unlink()
        self.git("add", "-A")
        self.assertNotEqual(0, self.check("--staged").returncode)
        self.git("commit", "-m", "incomplete release")
        self.assertNotEqual(0, self.check().returncode)
        self.git("branch", "release")
        self.git("checkout", "-B", "synthetic", "base")
        self.git("merge", "--no-ff", "release", "-m", "synthetic PR merge")
        self.assertNotEqual(0, self.check().returncode)

    def test_unstaged_notes_cannot_hide_missing_released_content(self):
        self.prepare_release()
        changelog = self.root / "CHANGELOG.md"
        valid = changelog.read_text(encoding="utf-8")
        changelog.write_text(
            valid.replace("Second line.", "Missing line."), encoding="utf-8"
        )
        self.git("add", "CHANGELOG.md")
        changelog.write_text(valid, encoding="utf-8")
        self.assertNotEqual(0, self.check("--staged").returncode)

    def test_unstaged_release_cannot_hide_missing_index_content(self):
        self.prepare_release()
        self.git("restore", "--staged", "CHANGELOG.md")
        self.assertNotEqual(0, self.check("--staged").returncode)

    def test_ordinary_change_cannot_delete_published_changelog(self):
        self.prepare_release()
        self.git("reset", "--hard", "base")
        self.git("rm", "CHANGELOG.md")
        (self.root / "changes/6.doc.md").write_text("Docs update.\n", encoding="utf-8")
        self.git("add", "changes/6.doc.md")
        self.assertNotEqual(0, self.check("--staged").returncode)

    def test_non_utf8_locale_accepts_utf8_staged_and_committed_fragments(self):
        self.environment.update(
            PYTHONUTF8="0",
            PYTHONCOERCECLOCALE="0",
            LC_ALL="C",
            PYTHONIOENCODING="utf-8",
        )
        (self.root / "changes/5.bugfix.md").write_text(
            "Исправлена ошибка кэша; воспроизводимая карта.\n", encoding="utf-8"
        )
        self.git("add", "changes/5.bugfix.md")
        staged = self.check("--staged")
        self.assertEqual(0, staged.returncode, staged.stderr)
        self.git("commit", "-m", "utf8 fragment")
        committed = self.check()
        self.assertEqual(0, committed.returncode, committed.stderr)


if __name__ == "__main__":
    unittest.main()
