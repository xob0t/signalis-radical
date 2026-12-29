"""Regression checks for managed values recovered from reused native slots."""

import re
import unittest

from test_room_repairs import DUMP, RECOVERED, dump


@unittest.skipUnless(DUMP.is_file() and (RECOVERED / "il/Assembly-CSharp.dll").is_file(),
                     "requires port.py build repair")
class GameplayReferences(unittest.TestCase):
    def instructions(self, method):
        body = dump("Assembly-CSharp", method)
        self.assertIn("== " + method, body)
        self.assertNotIn("__Rewind::", body)
        code = re.sub(r"\s+IL_\w+: ", " ", body).replace(" nop", "")
        return re.sub(r"\b(ldloca?|stloc)\.s ", r"\1 ", code)

    def test_shotgun_keeps_one_enumerator_through_damage_and_disposal(self):
        code = self.instructions("PlayerAttack::RaycastShot()")
        self.assertNotIn("cpblk", code)
        self.assertIn("handler Finally", code)
        self.assertEqual(code.count("::Dispose()"), 1)
        self.assertRegex(
            code, r"PlayerAttack::shotgunTargets callvirt [^ ]+ [^ ]+::GetEnumerator\(\) "
                  r"stloc (V\d+) ldloca \1 call System.Boolean [^ ]+::MoveNext\(\) .*?"
                  r"ldloca \1 call !0 [^ ]+::get_Current\(\) .*?EnemyController::TakeDamage\(\) .*?"
                  r"ldloca \1 call System.Void [^ ]+::Dispose\(\) endfinally .*?"
                  r"PlayerAttack::shotgunTargets callvirt System.Void [^ ]+::Clear\(\)")
        self.assertRegex(
            code, r"PlayerAttack::currentTarget callvirt UnityEngine.Vector3 UnityEngine.Transform::get_position\(\) "
                  r'ldstr "[^"]+" call UnityEngine.Color UnityEngine.Color::get_red\(\) '
                  r"call System.Void DebugPopup::Log\(UnityEngine.Vector3,System.String,UnityEngine.Color\)")

    def test_recipe_appends_localized_results_and_writes_back_the_boxed_enum(self):
        code = self.instructions("CombineRecipes::combine(AnItem,AnItem)")
        self.assertEqual(code.count("InventoryManager::RemoveItem("), 2)
        self.assertRegex(
            code, r"(?s)local (V\d+): System.String\b.*?InventoryManager::AddItem\(AnItem\) "
                  r"ldsfld System.String CombineRecipes::results stloc \1 .*?Localizer::Get\(System.String\) .*?"
                  r"AnItem::_item box Items/itemlist stloc (V\d+) ldloc \2 callvirt System.String "
                  r"System.Object::ToString\(\) .*?ldloc \2 unbox.any Items/itemlist "
                  r"stfld Items/itemlist AnItem::_item ldloc \1 ldloc V\d+ ldloc V\d+ "
                  r"call System.String Localizer::Get\(System.String\) "
                  r"call System.String System.String::Format\(System.String,System.Object\) "
                  r"call System.String System.String::Concat\(System.String,System.String\) "
                  r"stsfld System.String CombineRecipes::results")

    def test_ribbon_disposes_each_iterator_before_propagating_its_exception(self):
        code = self.instructions("RibbonScript::Start()")
        self.assertEqual(code.count("handler Catch"), 2)
        self.assertEqual(code.count("System.IDisposable::Dispose()"), 2)
        exceptions = set(re.findall(r"local (V\d+): System.Exception\b", code))
        checked = re.findall(r"System.IDisposable::Dispose\(\) ldloc (V\d+) ldnull ceq", code)
        self.assertEqual(len(set(checked)), 2)
        self.assertEqual(re.findall(r"ldloc (V\d+) throw\b", code), checked)
        self.assertTrue(exceptions.issuperset(checked))
        self.assertIn("local V3: System.Exception", code)
        self.assertEqual(code.count("ldnull stloc.3"), 2)
        sources = re.findall(r"ldloc (V\d+) stloc (V\d+)", code)
        pending = {dst for src, dst in sources if src in exceptions and dst in exceptions and dst not in checked}
        self.assertEqual(len(pending), 1)
        slot = pending.pop()
        self.assertIn("ldnull stloc " + slot, code)
        for target in checked:
            self.assertIn((slot, target), sources)
