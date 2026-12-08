import unittest

from tools.ci_policy import full_maps


class PreviewPolicyTests(unittest.TestCase):
    def test_each_pr_has_both_maps_by_default(self):
        self.assertTrue(full_maps("pull_request", []))

    def test_fast_label_omits_country_but_explicit_full_label_overrides_it(self):
        self.assertFalse(full_maps("pull_request", ["ci:skip-full-maps"]))
        self.assertTrue(
            full_maps("pull_request", ["ci:skip-full-maps", "ci:full-maps"])
        )

    def test_country_benchmark_keeps_its_data_preparation_enabled(self):
        for label in ("ci:routing-benchmark", "ci:first-install-benchmark"):
            with self.subTest(label=label):
                self.assertTrue(full_maps("pull_request", ["ci:skip-full-maps", label]))

    def test_main_push_does_not_publish_pr_previews(self):
        for labels in (
            [],
            ["ci:full-maps"],
            ["ci:routing-benchmark"],
            ["ci:first-install-benchmark"],
        ):
            with self.subTest(labels=labels):
                self.assertFalse(full_maps("push", labels))
