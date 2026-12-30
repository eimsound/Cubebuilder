"""Run with uv run tools/BuiltinSmd/test_generate.py using the pinned Go module cache."""
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest


class GeneratorTests(unittest.TestCase):
    def test_both_uv_invocations_reproduce_checked_in_schema(self):
        root = Path(__file__).resolve().parents[2]
        script = Path("tools/BuiltinSmd/generate.py")
        schema = Path("KubeMachinery/StructuredMergeDiff/BuiltInSmdSchema.g.cs")
        with tempfile.TemporaryDirectory() as directory:
            work = Path(directory)
            (work / script).parent.mkdir(parents=True)
            (work / schema).parent.mkdir(parents=True)
            shutil.copyfile(root / script, work / script)
            for command in (["uv", "run"], ["uv", "run", "python"]):
                with self.subTest(command=command):
                    (work / schema).unlink(missing_ok=True)
                    subprocess.run([*command, script], cwd=work, check=True)
                    self.assertEqual((root / schema).read_bytes(), (work / schema).read_bytes())


if __name__ == "__main__":
    unittest.main()
