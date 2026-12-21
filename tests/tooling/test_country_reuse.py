"""Packaging retries may reuse only equivalent, successfully prepared national data."""

import copy
import json
import os
import subprocess
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import yaml

from tools.reuse_country_package import validate_source


class CountryReuseTests(unittest.TestCase):
    def setUp(self):
        # A hook in a linked worktree exports Git paths pointing at the caller.
        # Isolate both the fixture commands and the Git calls inside validate_source.
        environment = {
            key: value
            for key, value in os.environ.items()
            if not key.startswith("GIT_")
        }
        isolated = patch.dict(os.environ, environment, clear=True)
        isolated.start()
        self.addCleanup(isolated.stop)
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.git("init", "-q")
        self.git("config", "user.name", "Fixture")
        self.git("config", "user.email", "fixture@example.test")
        self.workflow = self.root / ".github/workflows/offline-packages.yml"
        self.workflow.parent.mkdir(parents=True)
        self.recipe = {
            "env": {"DATA_VERSION": "1"},
            "jobs": {
                "geodata": {
                    "runs-on": "ubuntu-22.04",
                    "steps": [
                        {"uses": "./.github/actions/country-data"},
                        {
                            "name": "Add measured forest density from every Belarus CHMv2 source tile",
                            "if": "inputs.include_forest",
                            "run": "prepare forest",
                        },
                        {"uses": "./.github/actions/country-elevation"},
                        {"uses": "actions/upload-artifact@v7"},
                    ],
                }
            },
        }
        self.workflow.write_text(yaml.safe_dump(self.recipe))
        source = self.root / "research/chmv2/config.json"
        source.parent.mkdir(parents=True)
        source.write_text("{}")
        self.commit()
        self.source = self.git("rev-parse", "HEAD").strip()
        self.run = {
            "head_sha": self.source,
            "path": ".github/workflows/offline-packages.yml",
            "event": "workflow_dispatch",
            "conclusion": "failure",
        }
        self.jobs = {
            "jobs": [
                {
                    "name": "geodata",
                    "conclusion": "success",
                    "steps": [
                        {
                            "name": "Add measured forest density from every Belarus CHMv2 source tile",
                            "conclusion": "success",
                        }
                    ],
                }
            ]
        }

    def git(self, *args):
        return subprocess.check_output(
            ["git", *args], cwd=self.root, text=True, stderr=subprocess.PIPE
        )

    def commit(self):
        self.git("add", ".")
        self.git("commit", "-qm", "fixture")

    def test_packaging_failure_does_not_invalidate_successful_equivalent_data(self):
        (self.root / "README.md").write_text("application-only change")
        self.commit()
        validate_source(self.run, self.jobs, self.root)

    def test_new_reuse_steps_do_not_change_the_original_preparation_recipe(self):
        updated = copy.deepcopy(self.recipe)
        updated["jobs"]["geodata"]["steps"].insert(
            0, {"id": "reuse-uv", "uses": "astral-sh/setup-uv@v10.3.3"}
        )
        updated["jobs"]["geodata"]["steps"].insert(
            1, {"id": "reuse-country-data", "run": "restore verified data"}
        )
        updated["jobs"]["geodata"]["steps"][3]["if"] = (
            "inputs.include_forest && inputs.country_data_run_id == ''"
        )
        self.workflow.write_text(yaml.safe_dump(updated))
        self.commit()
        validate_source(self.run, self.jobs, self.root)

    def test_changed_measurement_inputs_require_a_new_preparation(self):
        (self.root / "research/chmv2/config.json").write_text(
            json.dumps({"changed": True})
        )
        self.commit()
        with self.assertRaises(ValueError):
            validate_source(self.run, self.jobs, self.root)

    def test_additional_data_mutation_cannot_reuse_old_artifact(self):
        self.recipe["jobs"]["geodata"]["steps"].append({"run": "change database"})
        self.workflow.write_text(yaml.safe_dump(self.recipe))
        self.commit()
        with self.assertRaises(ValueError):
            validate_source(self.run, self.jobs, self.root)

    def test_changed_license_cannot_reuse_old_notices(self):
        notice = self.root / "samples/real-geodata-fixtures/minsk/licenses/NOTICE.txt"
        notice.parent.mkdir(parents=True)
        notice.write_text("Corrected source attribution")
        self.commit()
        with self.assertRaises(ValueError):
            validate_source(self.run, self.jobs, self.root)

    def test_plain_or_failed_preparation_is_not_a_forest_source(self):
        self.jobs["jobs"][0]["steps"][0]["conclusion"] = "skipped"
        with self.assertRaises(ValueError):
            validate_source(self.run, self.jobs, self.root)

    def test_different_workflow_cannot_supply_country_data(self):
        self.run["path"] = ".github/workflows/other.yml"
        with self.assertRaises(ValueError):
            validate_source(self.run, self.jobs, self.root)
