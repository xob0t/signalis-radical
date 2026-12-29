// Follow serialized Unity events through managed script code, including
// references to delegates and the state machines created by iterator methods.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class GameplayEvents
{
    static readonly Dictionary<MethodDefinition, MethodDefinition> From =
        new Dictionary<MethodDefinition, MethodDefinition>();
    static readonly Queue<MethodDefinition> Pending = new Queue<MethodDefinition>();

    // One reviewed offline Vita finding per entry. Recheck the source and
    // branch conditions before updating a pin, even if the flags are unchanged.
    static readonly HashSet<string> Vita = new HashSet<string>(StringComparer.Ordinal) {
        "Rewired.UI.ControlMapper.CalibrationWindow::SetJoystick DB21AA5CC4777A69A15EAC1E15E5B3FF975296C9F92E53D78733BBB775E7B09E",
        "Rewired.UI.ControlMapper.ControlMapper/GUIElement::SetInteractible 04589DDA54241D839DDF9AD7BC4F9E27129E19C119ED93177E72077A9780630D",
        "Rewired.UI.ControlMapper.ControlMapper::GetControllerMap 0D2D9881F555BE20625C937E9AB90831E9E52511774F14A70380F1E8B9F10F20",
        "Rewired.UI.ControlMapper.ControlMapper::RedrawControllerGroup 896190B5461DD3A2C76119272893AA095E6730B9CC938C58818992C4AB86264C",
        "Rewired.UI.ControlMapper.ControlMapper::ShowCalibrateAxisStep1Window 89EC8809F31FC130749DD67B343C43119FE074FBDA182AB944139D828A228AB1",
        "Rewired.UI.ControlMapper.ControlMapper::ShowCalibrateAxisStep2Window 5594792AF5C27BE22C905943BDCE0AAB4E732F1ADB480E5D610A35F8A8AC8A43",
        "Rewired.UI.ControlMapper.UIControlSet::GetControl EA6F06CE9290C2F38C23E35EA13BB8F05E2B13AF18B5976CD856721BCBDC4F8A",
        "SProgress::LoadSavedDataFile ED10AB53A6526DE4B6CAD40049A043333F9B62D2E208F677C4AD748DB5755DE7",
        "SProgress::SaveSlotToFile 623C33322312889D4B7137A929B8AD0F29D1F549D4E64DE7CEF3F2F08B881960",
        "SteamManager::get_Initialized 8AB6A85FF2DC85B94E8BF12CD1EFA21EDD9DC9C26C945FBCD9730C98D926841A",
        "Trello.Trello::newCard 58812F2656A85517472DC5CC5C6033BE6243E41908593B1D4ADA2227519B9D8A",
        "Trello.Trello::populateBoards 7BF01BDF54FC971007CEAF762E6826095FF1E6E30FFBA10C2F9338C5C85C2DC8",
        "Trello.Trello::populateLists BE5D78B4FB556B45876728ECA3D9F83E6D79B43AE04480FA324738A8BBA62394",
        "Trello.Trello::setCurrentBoard 985D41E03ECCB813141EB668E3319E2158EDA1D785AC4876E8EAB231EA52039A",
        "Trello.Trello::setCurrentList 2A26D938E9BDFFCF53923C2DE0998AADD3E0411DA971FA7FDE5340860A09A5C4",
        "Trello.Trello::uploadCard E86010F2BD512EB10BC443A246AB2C5F019C12655CCC79CE57554D0E31D5C24E",
    };

    static bool Reviewed(MethodDefinition m, string flags)
    {
        // Include the first caller chain with assembly-qualified signatures.
        // Hash the complete affected body so repeated operations of the same
        // kind still invalidate a review, even when Distinct coalesces flags.
        var identity = new System.Text.StringBuilder(flags);
        for (var step = m; step != null; step = From[step])
            identity.Append('\n').Append(step.Module.Name).Append(' ').Append(step.FullName);
        if (m.HasBody)
        {
            foreach (var v in m.Body.Variables) identity.Append('\n').Append(v.VariableType.FullName);
            foreach (var i in m.Body.Instructions) identity.Append('\n').Append(i.ToString());
            foreach (var h in m.Body.ExceptionHandlers)
                identity.Append('\n').Append(h.HandlerType).Append(h.CatchType)
                    .Append(h.TryStart).Append(h.TryEnd).Append(h.FilterStart)
                    .Append(h.HandlerStart).Append(h.HandlerEnd);
        }
        using (var hash = System.Security.Cryptography.SHA256.Create())
        {
            byte[] bytes = hash.ComputeHash(System.Text.Encoding.UTF8.GetBytes(identity.ToString()));
            string key = m.DeclaringType.FullName + "::" + m.Name + " " +
                BitConverter.ToString(bytes).Replace("-", "");
            if (Vita.Contains(key)) return true;
            Console.Error.WriteLine("Unreviewed Vita finding " + key);
            return false;
        }
    }

    static void Visit(MethodDefinition m, MethodDefinition caller)
    {
        if (m == null || From.ContainsKey(m)) return;
        From.Add(m, caller);
        Pending.Enqueue(m);
    }

    static string PathTo(MethodDefinition m)
    {
        var steps = new Stack<string>();
        for (; m != null; m = From[m]) steps.Push(m.DeclaringType.FullName + "::" + m.Name);
        return string.Join(" -> ", steps);
    }

    static int Main(string[] args)
    {
        System.Threading.Thread.CurrentThread.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(args[0]);
        var assemblies = new HashSet<string> { "Assembly-CSharp", "Assembly-CSharp-firstpass" };
        foreach (var name in assemblies)
            using (var original = ModuleDefinition.ReadModule(Path.Combine(args[2], name + ".dll")))
                GameplayAudit.Remember(original);
        bool checkVita = args.Length == 4 && args[3] == "--check-vita";
        int records = 0, inherited = 0, risks = 0, reviewed = 0;
        foreach (string line in File.ReadLines(args[1]))
        {
            if (line.StartsWith("#") || line.Length == 0) continue;
            string[] row = line.Split('\t');
            if (!assemblies.Contains(row[0])) continue;
            ++records;
            var asm = resolver.Resolve(new AssemblyNameReference(row[0], new Version(0, 0)));
            var t = asm.MainModule.GetType(row[1]);
            if (t == null) throw new InvalidDataException("Missing script " + row[1]);
            for (;;)
            {
                var methods = t.Methods.Where(m => m.Name == row[2]).ToArray();
                if (methods.Length != 0)
                {
                    foreach (var m in methods) Visit(m, null);
                    break;
                }
                if (t.BaseType == null) throw new InvalidDataException("Missing target " + row[1] + "::" + row[2]);
                if (t.BaseType.Scope != t.Module && !assemblies.Contains(t.BaseType.Scope.Name))
                {
                    ++inherited;
                    break;
                }
                t = t.BaseType.Resolve();
            }
        }
        if (records == 0 || Pending.Count == 0) throw new InvalidDataException("No script targets found");
        while (Pending.Count != 0)
        {
            var m = Pending.Dequeue();
            var flags = GameplayAudit.Findings(m).Where(f => f != "note").Distinct().ToArray();
            if (flags.Length != 0)
            {
                string reason = string.Join(", ", flags);
                bool known = checkVita && Reviewed(m, reason);
                if (known) ++reviewed;
                Console.WriteLine("{0}[{1}] {2}", known ? "reviewed " : "", reason, PathTo(m));
                ++risks;
            }
            if (!m.HasBody) continue;
            foreach (var i in m.Body.Instructions)
            {
                var call = i.Operand as MethodReference;
                if (call == null || call.DeclaringType is ArrayType || call.DeclaringType.FullName == "__Rewind")
                    continue;
                var scope = call.DeclaringType.Scope;
                if (scope != m.Module && !assemblies.Contains(scope.Name)) continue;
                var target = call.Resolve();
                if (target == null) throw new InvalidDataException("Unresolved script call " + call.FullName);
                Visit(target, m);
                if (i.OpCode == OpCodes.Newobj && target.DeclaringType.IsNested)
                    foreach (var step in target.DeclaringType.Methods.Where(s => s.Name == "MoveNext"))
                        Visit(step, m);
            }
        }
        Console.WriteLine("{0} serialized script targets, {1} external bases, {2} methods reached, {3} risk sites",
            records, inherited, From.Count, risks);
        if (checkVita)
        {
            Console.WriteLine("{0} reviewed, {1} unreviewed", reviewed, risks - reviewed);
            if (records != 278 || inherited != 6)
            {
                Console.Error.WriteLine("Unexpected Vita event inventory. Review serialized targets and external bases.");
                return 1;
            }
        }
        return risks == reviewed ? 0 : 1;
    }
}
