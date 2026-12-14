"""A standalone PDF must contain searchable Russian results and embedded maps."""

import tempfile
import unittest
from pathlib import Path

from pypdf import PdfReader

from tools.expert_validation.report import create_synthetic_report


class SyntheticReportTests(unittest.TestCase):
    def test_pdf_keeps_cyrillic_metrics_and_two_local_map_figures(self):
        with tempfile.TemporaryDirectory() as directory:
            folder = Path(directory)
            document = create_synthetic_report(folder)
            self.assertEqual([document], list(folder.iterdir()))
            pdf = PdfReader(document)
            self.assertEqual(3, len(pdf.pages))
            text = [page.extract_text() for page in pdf.pages]
            self.assertTrue(all("Синтетический пример" in page for page in text))
            self.assertIn("Линия отсчёта", text[0])
            self.assertIn("Хаусдорф", text[1])
            self.assertIn("Фреше", text[1])
            self.assertIn("32,7", text[1])
            self.assertIn("Синтетические объекты", text[2])
            self.assertIn("synthetic/building/1", text[2])
            self.assertEqual([1, 0, 1], [len(page.images) for page in pdf.pages])
