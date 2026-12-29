"""Check the repaired puzzle animation operands against Steam build 20243420."""

import re
import unittest

from test_room_repairs import DUMP, RECOVERED, dump


SIN = "call System.Single UnityEngine.Mathf::Sin(System.Single)"
LERP = "call System.Single UnityEngine.Mathf::Lerp(System.Single,System.Single,System.Single)"


@unittest.skipUnless(DUMP.is_file() and (RECOVERED / "il/Assembly-CSharp.dll").is_file(),
                     "requires port.py build repair")
class ProgressionRepairs(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        text = dump("Assembly-CSharp", "PEN_Cryo/<open>", "PEN_Cryo/<close>", "PEN_Codepad/<",
                    "PEN_Reaktor::Update()", "CentralElevatorControl::Update()", "CentralElevatorControl/<readCard>",
                    "ElevatorCallButton/<elevatorBroken>", "DET_ServiceLock/<FlipButton>",
                    "MED_CardWriter/<burner>", "MED_MultiLock/<rejectKey>", "SchoolPotato::Update()")
        cls.methods = {part.split()[0]: part for part in re.split(r"(?m)^== ", text)[1:]}

    def code(self, owner, count=1):
        name = owner + ("::MoveNext()" if "/" in owner else "::Update()")
        body = self.methods[name]
        self.assertNotIn("__Rewind::", body, name)
        self.assertNotIn("__undefined()", body, name)
        self.assertNotIn("__native_", body, name)
        self.assertEqual(body.count(SIN), count, name)
        # ILDump formats float operands with the host decimal separator.
        body = re.sub(r"(?<=\d),(?=\d)", ".", body)
        return " ".join(op for op in re.findall(r"IL_\w+: ([^\r\n]+)", body) if op != "nop")

    def test_school_zones_return_after_successful_visibility_updates(self):
        body = self.methods["SchoolPotato::Update()"]
        code = self.code("SchoolPotato", count=0)
        self.assertNotIn("__frame()", body)
        self.assertNotIn("ldc.i4 392", code)
        self.assertEqual(body.count("handler Finally"), 2)
        self.assertEqual(body.count("handler Catch"), 2)
        self.assertEqual(code.count("::Dispose()"), 4)
        self.assertEqual(code.count("Interaction::trigger()"), 1)
        self.assertEqual(re.findall(r"ldc.i4.([01]) callvirt System.Void UnityEngine.GameObject::SetActive", code),
                         ["1", "0", "1", "0"])
        exits = re.findall(r"ldc.i4.0 ceq brtrue(?:\.s)? IL_\w+ br(?:\.s)? (IL_\w+)", code)
        self.assertGreaterEqual(len(exits), 3)
        self.assertTrue(any(exits.count(target) >= 3 and
                            re.search(rf"{target}: (?:nop\s+IL_\w+: )?ret\b", body)
                            for target in set(exits)))

    def test_scanner_uses_forward_timer_in_both_directions(self):
        for owner in ("PEN_Cryo/<open>d__39", "PEN_Cryo/<close>d__42"):
            code = self.code(owner)
            self.assertIn("dup ldfld System.Int32 PEN_Cryo::flickerSpeed conv.r4 "
                          f"ldarg.0 ldfld System.Single {owner}::<t>5__2 mul {SIN} "
                          "stfld System.Single PEN_Cryo::brightness", code)

    def test_button_rotation_and_travel_are_separate(self):
        for owner, distance in (("PEN_Codepad/<UpdateDigitDiplay>d__13", "0.015"),
                                ("DET_ServiceLock/<FlipButton>d__40", "0.05")):
            code = self.code(owner, 2)
            factor = f"ldarg.0 ldfld System.Single {owner}::<t>5__4 {SIN} {LERP}"
            self.assertEqual(code.count(LERP), 2)
            self.assertIn(f"::<up>5__2 conv.r4 ldc.r4 15 mul {factor} ldc.r4 0 "
                          "newobj System.Void UnityEngine.Vector3::.ctor(System.Single,System.Single)", code)
            self.assertIn(f"ldc.r4 0 ldc.r4 {distance} {factor}", code)
            self.assertNotIn("shr.un", code)

    def test_buzzer_uses_unscaled_phase(self):
        owner = "PEN_Codepad/<Buzz>d__16"
        self.assertIn(f"ldc.r4 0 ldc.r4 20 ldarg.0 ldfld System.Single {owner}::<t>5__2 {SIN} {LERP} "
                      "callvirt System.Void UnityEngine.Light::set_intensity", self.code(owner))

    def test_continuous_lights_use_scaled_game_time(self):
        phase = f"call System.Single UnityEngine.Time::get_time() ldc.r4 10 mul {SIN}"
        self.assertIn(phase + " ldc.r4 1.2 add call UnityEngine.Color UnityEngine.Color::Lerp",
                      self.code("PEN_Reaktor"))
        self.assertRegex(self.code("CentralElevatorControl"),
                         re.escape(phase) + r" ldc\.r4 3\.14159\d* mul stloc")

    def test_coroutine_speeds_and_consumers(self):
        for owner, slot, speed, consumer in (
            ("CentralElevatorControl/<readCard>d__69", 2, 100, "clt callvirt System.Void UnityEngine.GameObject::SetActive"),
            ("MED_MultiLock/<rejectKey>d__49", 3, 60, "clt stloc"),
            ("ElevatorCallButton/<elevatorBroken>d__17", 2, 30,
             "call System.Void UnityEngine.Color::.ctor(System.Single,System.Single,System.Single,System.Single)"),
            ("MED_CardWriter/<burner>d__39", 3, 20, "ldc.r4 0.2 mul stfld System.Single UnityEngine.Vector3::x"),
        ):
            with self.subTest(owner=owner):
                prefix = "ldc.r4 0 " if consumer.startswith("clt") else ""
                self.assertIn(f"{prefix}ldarg.0 ldfld System.Single {owner}::<t>5__{slot} "
                              f"ldc.r4 {speed} mul {SIN} {consumer}", self.code(owner))
