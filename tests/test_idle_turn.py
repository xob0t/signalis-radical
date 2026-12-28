"""Regression coverage for the recovered third-person idle turn."""
import unittest

from test_room_repairs import DUMP, RECOVERED, dump


@unittest.skipUnless(DUMP.is_file() and (RECOVERED / "il/Assembly-CSharp.dll").is_file(),
                     "requires port.py build repair")
class IdleTurn(unittest.TestCase):
    def test_zero_direction_skips_atan2_only_when_both_axes_are_zero(self):
        body = dump("Assembly-CSharp", "ThirdPersonCharacter::Move(")
        # Either nonzero component must jump to the original Atan2(x, z).
        # Comparing floats to zero also covers -0.0, unlike inspecting the sign bit.
        self.assertRegex(
            body,
            r"ldarga move\s+IL_\w+: ldfld System.Single UnityEngine.Vector3::x"
            r"\s+IL_\w+: ldc.r4 0\s+IL_\w+: bne.un(?:\.s)? (IL_\w+)"
            r"\s+IL_\w+: ldarga move\s+IL_\w+: ldfld System.Single UnityEngine.Vector3::z"
            r"\s+IL_\w+: ldc.r4 0\s+IL_\w+: bne.un(?:\.s)? \1"
            r"\s+IL_\w+: ldc.r4 0\s+IL_\w+: br(?:\.s)? (IL_\w+)"
            r"\s+\1: ldarga move\s+IL_\w+: ldfld System.Single UnityEngine.Vector3::x"
            r"\s+IL_\w+: ldarga move\s+IL_\w+: ldfld System.Single UnityEngine.Vector3::z"
            r"\s+IL_\w+: call System.Single UnityEngine.Mathf::Atan2\(System.Single,System.Single\)"
            r"\s+\2: nop(?:\s+IL_\w+: nop)*\s+IL_\w+: stfld System.Single ThirdPersonCharacter::m_TurnAmount",
        )
