import subprocess
import sys
import unittest
from pathlib import Path


ROOT = Path(__file__).resolve().parents[2]


class QuickstartCliTests(unittest.TestCase):
    def run_help(self, relative_path):
        script = ROOT / relative_path
        self.assertTrue(script.is_file(), f"missing demo entry: {relative_path}")
        result = subprocess.run(
            [sys.executable, str(script), "--help"],
            cwd=ROOT,
            text=True,
            capture_output=True,
            timeout=15,
        )
        self.assertEqual(0, result.returncode, result.stderr)
        return result.stdout

    def test_run_entry_help(self):
        output = self.run_help("examples/quickstart/run.py")
        self.assertIn("--once", output)
        self.assertIn("--keep-running", output)

    def test_demo_entry_help(self):
        output = self.run_help("examples/quickstart/demo.py")
        self.assertIn("--base-url", output)
        self.assertIn("--stage", output)


if __name__ == "__main__":
    unittest.main(verbosity=2)
