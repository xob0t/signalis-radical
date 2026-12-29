"""Regression checks for event-camera cursor and position recovery."""

import re
import unittest

from test_room_repairs import DUMP, RECOVERED, dump


@unittest.skipUnless(DUMP.is_file() and (RECOVERED / "il/Assembly-CSharp.dll").is_file(),
                     "requires port.py build repair")
class EventCameraRepairs(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.body = dump("Assembly-CSharp", "EventScreen3DCam::Update(")
        text = re.sub(r"\s+IL_\w+: ", " ", cls.body).replace(" nop", "").replace("loc.s ", "loc ")
        cls.code = re.sub(r"(?<=\d),(?=\d)", ".", text)

    def test_controller_and_mouse_edge_pan(self):
        self.assertNotIn("__Rewind::", self.body)
        self.assertNotIn("__undefined()", self.body)
        field = "System.Single EventScreen3DCam::edgeDragSpeed"
        self.assertEqual(self.code.count("ldfld " + field), 8)
        self.assertEqual(self.code.count("stfld " + field), 3)
        speed = re.findall(
            r"ldfld System.Single EventScreen3DCam::edgeDragSpeed stloc (V\d+) "
            r"(?:ldc.r4 (0\.\d+) )?ldsflda UnityEngine.Vector2 EventScreen3DCam::cursorPosition "
            r"ldfld System.Single UnityEngine.Vector2::([xy]) (?:ldc.r4 (0\.\d+) )?clt", self.code)
        self.assertEqual([(axis, high or low) for _, high, axis, low in speed],
                         [(axis, edge) for top, bottom in (("0.98", "0.02"), ("0.95", "0.05"))
                          for axis in "xy" for edge in (top, bottom)])
        for i in (3, 7):
            self.assertIn("ldloc " + speed[i][0] + " ldc.r4 0.6 call System.Single "
                          "UnityEngine.Time::get_unscaledDeltaTime() call System.Single "
                          "UnityEngine.Mathf::MoveTowards(", self.code)
        self.assertIn("EventScreen3DCam::GetInteractionUnderCursor()", self.code)

    def test_vector_results_stay_typed(self):
        values = re.findall(
            r"UnityEngine.Vector3::(MoveTowards|Lerp)\([^)]*\) stloc (V\d+) "
            r"ldloca \2 ldfld System.Single UnityEngine.Vector3::x "
            r"ldloca \2 ldfld System.Single UnityEngine.Vector3::y "
            r"(?:ldloca \2 ldfld System.Single UnityEngine.Vector3::z )?"
            r"newobj System.Void UnityEngine.Vector([23])::\.ctor", self.code)
        self.assertEqual([(name, dim) for name, _, dim in values],
                         [("MoveTowards", "2"), ("MoveTowards", "2"), ("Lerp", "3")])
        for _, local, _ in values:
            self.assertIn("local " + local + ": UnityEngine.Vector3", self.body)
        self.assertIn("UnityEngine.Transform::set_position(UnityEngine.Vector3)", self.code)
