"""JSON package metadata remains UTF-8 under a non-UTF Windows-style locale."""

import json
import os
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path


class CanopyManifestEncodingTests(unittest.TestCase):
    def test_route_acceptance_reads_cyrillic_manifest_under_non_utf_locale(self):
        with tempfile.TemporaryDirectory() as temporary:
            package = Path(temporary)
            (package / "manifest.json").write_text(
                json.dumps(
                    {"canopy_grid_version": 3, "status": "Беларусь, густота леса"},
                    ensure_ascii=False,
                ),
                encoding="utf-8",
            )
            program = """
import json,locale,sys
from pathlib import Path
from unittest.mock import patch
from tools.verify_offline_demo import verify_routes
assert locale.getencoding().lower() not in ('utf8','utf-8')
root=Path(sys.argv[1])
def verifier(command,**kwargs):
    scenario=json.loads(Path(command[-2]).read_text(encoding='utf-8'))
    if 'volma-bridge' in command[-1]:
        result={'status':'success','alternatives':[{'geometry':scenario['points'],
            'metrics':{'ApprovedWaterCrossings':0,'PotentialBridgeCrossings':1,
                       'LengthMetres':40,'ForestMetres':25,'DenseForestMetres':10}}]}
    else:
        result={'status':'success','alternatives':[{'geometry':scenario['points'],
            'metrics':{'ApprovedWaterCrossings':0},'underpassPassages':[{'id':1}]}]}
    Path(command[-1]).write_text(json.dumps(result),encoding='utf-8')
with patch('tools.verify_offline_demo.subprocess.run',side_effect=verifier):
    verify_routes(root,root/'verify.dll',root/'evidence')
"""
            result = subprocess.run(
                [sys.executable, "-c", program, str(package)],
                env=os.environ
                | {
                    "LC_ALL": "C",
                    "LANG": "C",
                    "PYTHONUTF8": "0",
                    "PYTHONCOERCECLOCALE": "0",
                },
                capture_output=True,
                text=True,
                encoding="utf-8",
                check=False,
            )
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertEqual(3, len(list((package / "evidence").glob("*.result.json"))))
