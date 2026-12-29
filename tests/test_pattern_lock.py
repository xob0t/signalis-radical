# Run recovered pattern lock logic with isolated Unity and audio stand-ins.

import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest

from test_fmod_export import WORK, _find_cecil, _find_csc


class PatternLockBehavior(unittest.TestCase):
    def test_delayed_button_presses(self):
        assembly = WORK / "recovered/il/Assembly-CSharp.dll"
        if not assembly.is_file():
            self.skipTest("requires port.py build repair")
        csc = _find_csc()
        cecil = _find_cecil() or WORK / "recovered/bin/RecoveredRepairs/Mono.Cecil.dll"
        if csc is None or not cecil.is_file() or (os.name != "nt" and not shutil.which("mono")):
            self.skipTest("requires C# 5 compiler, runtime and Mono.Cecil")
        with tempfile.TemporaryDirectory(dir=WORK) as folder:
            tmp = Path(folder)
            shutil.copy2(cecil, tmp / "Mono.Cecil.dll")
            source = Path(__file__).with_name("PatternLockProbe.cs").resolve()
            build = subprocess.run(
                [str(csc), "-nologo", "-langversion:5", "-out:Probe.exe", "-r:Mono.Cecil.dll", str(source)],
                cwd=tmp, capture_output=True, text=True,
            )
            self.assertEqual(build.returncode, 0, build.stdout + build.stderr)
            command = [str(tmp / "Probe.exe"), str(assembly)]
            run = subprocess.run(
                command if os.name == "nt" else ["mono", *command],
                cwd=tmp, capture_output=True, text=True, timeout=30,
            )
            self.assertEqual(run.returncode, 0, run.stdout + run.stderr)
