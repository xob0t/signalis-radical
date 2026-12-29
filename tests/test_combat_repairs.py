"""Check pulse arguments and the typed resupply flow after IL recovery."""
import re
import unittest

from test_room_repairs import DUMP, RECOVERED, dump


@unittest.skipUnless(DUMP.is_file() and (RECOVERED / "il/Assembly-CSharp.dll").is_file(),
                     "requires port.py build repair")
class CombatRepairs(unittest.TestCase):
    def instructions(self, method):
        body = dump("Assembly-CSharp", method)
        self.assertIn("== " + method, body)
        self.assertNotIn("__Rewind::", body)
        s = re.sub(r"\s+IL_\w+: ", " ", body).replace(" nop", "").replace("loc.s ", "loc ")
        return re.sub(r"(?<=\d),(?=\d)", ".", s)

    def test_damage_rate_scales_with_hp_before_fixed_critical_pulses(self):
        s = self.instructions("DamageCameraEffects::Update()")
        self.assertIn("Time::get_unscaledTime() ldc.r4 5 ldc.r4 10 ldsfld System.Int32 PlayerState::hp "
                      "ldc.r4 40 ldc.r4 25 ldc.r4 0 ldc.r4 1 call System.Single ExtensionMethods::Remap(", s)
        self.assertIn("Mathf::Lerp(System.Single,System.Single,System.Single) mul call System.Single "
                      "UnityEngine.Mathf::Sin(System.Single) ldc.r4 0.1 mul ldc.r4 0.1 add", s)
        rates = re.findall(r"Time::get_unscaledTime\(\) ldc.r4 (\d+) mul call System.Single "
                           r"UnityEngine.Mathf::Sin\(System.Single\) ldc.r4 ([\d.]+) mul ldc.r4 ([\d.]+) add", s)
        self.assertEqual(rates, [("10", "0.4", "0.2"), ("20", "0.6", "0.4")])
        self.assertEqual(s.count("ElsterSettings::photosensitiveMode"), 3)

    def test_game_over_prompt_uses_the_same_phase_twice_and_accepts_input(self):
        s = self.instructions("GameOverHandler/<GameOver>d__11::MoveNext()")
        self.assertRegex(s, r"Time::get_time\(\) ldc.r4 3\.14159\d* mul stloc (V\d+) ldloc V\d+ ldc.r4 0 "
                            r"ldloc \1 dup add call System.Single UnityEngine.Mathf::Sin\(System.Single\) clt "
                            r"callvirt System.Void UnityEngine.GameObject::SetActive\(System.Boolean\)")
        self.assertLess(s.index("::GetAnyButton()"), s.index("Mathf::Sin("))
        self.assertIn('ldstr "MainMenu" call System.Void NewApplication::LoadLevel(', s)

    def test_resupply_checks_ownership_then_matches_ammo_and_persists_result(self):
        s = self.instructions("DynamicResupplyPickup::OnEnable()")
        self.assertNotIn("cpblk", s)
        self.assertNotIn("::_items", s)
        self.assertIn("ldc.i4.m1 call System.Int32 SProgress::GetInt(", s)
        self.assertIn("ldc.i4 1000 beq ", s)
        self.assertIn("ldc.i4.m1 bne.un ", s)
        self.assertIn("AnWeapon::parentItem call System.Boolean InventoryManager::hasItem(AnItem) brfalse ", s)
        self.assertRegex(s, r"ItemPickup::_item ldloc V\d+ ldfld AnItem AnWeapon::ammoItem "
                            r"call System.Boolean UnityEngine.Object::op_Equality\(")
        self.assertIn("IndexOf(!0) call System.Void SProgress::SetInt(", s)
        self.assertIn("ldc.i4 1000 call System.Void SProgress::SetInt(", s)
        self.assertEqual(s.count("SProgress::SetInt("), 2)
