// Restore the typed values lost where native stack slots held different structs.
using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Repairs;

static class BookFixes
{
    const string Image = "UnityEngine.UI.Image BookSlot::backdrop";
    const string SetColor = "System.Void UnityEngine.UI.Graphic::set_color(UnityEngine.Color)";
    const string Slots = "System.Collections.Generic.List`1<BookSlot> BookManager::";
    const string Lerp = "UnityEngine.Color UnityEngine.Color::Lerp(UnityEngine.Color,UnityEngine.Color,System.Single)";
    const string Delta = "System.Single UnityEngine.Time::get_unscaledDeltaTime()";

    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        if (module.Assembly.Name.Name != "Assembly-CSharp") return 0;
        int changed = 0;
        Action<string, string, Action<MethodBody>> fix = (type, name, repair) =>
        {
            string key = type + "::" + name;
            var owner = module.GetType(type);
            var method = owner == null ? null : owner.Methods.FirstOrDefault(m =>
                m.Name == name && m.HasBody && !m.IsStatic && !m.HasParameters && m.ReturnType.MetadataType == MetadataType.Void);
            try
            {
                if (method == null) throw new RepairException("missing method");
                Cleanup.LongBranches(method.Body);
                repair(method.Body);
                Cleanup.RemoveNotes(method);
                if (method.Body.Instructions.Any(i => i.OpCode == OpCodes.Cpblk || i.OpCode == OpCodes.Localloc ||
                    (i.Operand is MethodReference && ((MethodReference)i.Operand).DeclaringType.FullName == "__Rewind")))
                    throw new RepairException("unresolved stack access");
                string error = StackCheck.Check(method);
                if (error != null) throw new RepairException(error);
                log.Add("BOOK repaired " + key);
                ++changed;
            }
            catch (RepairException e) { errors.Add("BOOK " + key + ": " + e.Message); }
        };
        fix("BookManager", "Update", Update);
        fix("BookManager", "SetBackdrops", Backdrops);
        fix("FadeUILayer", "Update", Layer);
        return changed;
    }

    static Instruction[] Sites(MethodBody body, string signature, int count)
    {
        var hits = body.Instructions.Where(i => i.Operand is MemberReference &&
            ((MemberReference)i.Operand).FullName == signature).ToArray();
        if (hits.Length != count) throw new RepairException("unexpected uses of " + signature);
        return hits;
    }

    static void Replace(MethodBody body, Instruction first, Instruction last, params Instruction[] code)
    {
        Edit.ReplaceRange(body, body.Instructions.IndexOf(first), body.Instructions.IndexOf(last), code, body.Method.FullName);
    }

    // The receiver is on the stack. Use the complete Color for both operands
    // and the result, including the alpha lost by the Vector3 and byte copies.
    static void Fade(MethodBody body, Instruction first, Instruction last, string target,
                     Instruction exit = null, VariableDefinition receiver = null)
    {
        bool tint = body.Method.DeclaringType.Name == "FadeUILayer";
        string property = tint ? "BlendModes.BlendModeEffect::get_TintColor()" : "UnityEngine.UI.Graphic::get_color()";
        string setter = tint ? "System.Void BlendModes.BlendModeEffect::set_TintColor(UnityEngine.Color)" : SetColor;
        var il = body.GetILProcessor();
        var code = new List<Instruction>();
        var range = body.Instructions.Skip(body.Instructions.IndexOf(first))
            .Take(body.Instructions.IndexOf(last) - body.Instructions.IndexOf(first) + 1).ToArray();
        if (!range.Any(i => Convert.ToString(i.Operand) == Delta))
            throw new RepairException("missing fade time for " + target);
        if (receiver != null) code.Add(il.Create(OpCodes.Ldloc, receiver));
        code.Add(il.Create(OpCodes.Dup));
        code.Add(il.Create(OpCodes.Callvirt, Call(body, "UnityEngine.Color " + property)));
        string targetName = "UnityEngine.Color " + (tint ? "UnityEngine.Color::get_" + target + "()" : "BookManager::" + target);
        var source = range.FirstOrDefault(i => Convert.ToString(i.Operand) == targetName);
        if (source == null) throw new RepairException("missing " + targetName);
        if (tint) code.Add(il.Create(OpCodes.Call, (MethodReference)source.Operand));
        else
        {
            code.Add(il.Create(OpCodes.Ldarg_0));
            code.Add(il.Create(OpCodes.Ldfld, (FieldReference)source.Operand));
        }
        code.Add(il.Create(OpCodes.Call, Call(body, Delta)));
        code.Add(il.Create(OpCodes.Ldarg_0));
        var speed = body.Method.DeclaringType.Fields.FirstOrDefault(f => f.Name == "fadeSpeed" && f.FieldType.MetadataType == MetadataType.Single);
        if (speed == null) throw new RepairException("missing fadeSpeed");
        code.Add(il.Create(OpCodes.Ldfld, speed));
        code.Add(il.Create(OpCodes.Mul));
        code.Add(il.Create(OpCodes.Call, Call(body, Lerp)));
        code.Add(il.Create(OpCodes.Callvirt, Call(body, setter)));
        if (exit != null) code.Add(il.Create(OpCodes.Br, exit));
        Replace(body, first, last, code.ToArray());
    }

    static MethodReference Call(MethodBody body, string signature)
    {
        var method = body.Instructions.Select(i => i.Operand as MethodReference)
            .FirstOrDefault(m => m != null && m.FullName == signature);
        if (method == null) throw new RepairException("missing " + signature);
        return method;
    }

    static void Update(MethodBody body)
    {
        var images = Sites(body, Image, 5);
        var setters = Sites(body, SetColor, 4);
        var bottom = Sites(body, Slots + "BottomDarkSlots", 1)[0];
        var top = Sites(body, Slots + "TopDarkSlots", 1)[0];
        var dark = Sites(body, "UnityEngine.Color BookManager::darkColor", 3)[0];
        var unselected = Sites(body, "UnityEngine.Color BookManager::unselectedColor", 9)[0];
        var handlers = body.ExceptionHandlers;
        var move = Sites(body, "System.Boolean System.Collections.Generic.List`1/Enumerator<BookSlot>::MoveNext()", 2);
        var choose = body.Instructions.Take(body.Instructions.IndexOf(bottom)).LastOrDefault(i => i.OpCode == OpCodes.Brtrue);
        if (handlers.Count != 2 || handlers[0].HandlerType != ExceptionHandlerType.Catch ||
            handlers[1].HandlerType != ExceptionHandlerType.Finally ||
            choose == null || choose.Operand != top.Previous.Previous || top.Previous.OpCode != OpCodes.Ldarg_0 ||
            bottom.Next.OpCode != OpCodes.Callvirt || top.Next.OpCode != OpCodes.Callvirt ||
            Convert.ToString(top.Next.Operand) != Convert.ToString(bottom.Next.Operand) ||
            ((MethodReference)top.Next.Operand).Name != "GetEnumerator" ||
            !body.Instructions.Any(i => Markers.ConstI4(i) == 0x360))
            throw new RepairException("unexpected wrap loops");
        var iterator = move[1].Previous.Operand as VariableDefinition;
        if (iterator == null || iterator.VariableType.FullName != "System.Collections.Generic.List`1/Enumerator<BookSlot>")
            throw new RepairException("missing wrap iterator");
        var il = body.GetILProcessor();
        Fade(body, images[0].Next, setters[0], "unselectedColor");
        Replace(body, images[2].Next, setters[1].Previous, il.Create(OpCodes.Ldarg_0),
            il.Create(OpCodes.Ldfld, (FieldReference)dark.Operand));

        // Selection zero uses BottomDarkSlots, otherwise TopDarkSlots. The
        // native 0x360 continuation after bottom.Dispose jumps directly to
        // SetBackdrops. Both choices can use the same foreach and finally.
        handlers.RemoveAt(0);
        Replace(body, bottom.Next, ((Instruction)choose.Operand).Previous, il.Create(OpCodes.Br, top.Next));
        Replace(body, top.Next.Next, handlers[0].TryStart.Previous, il.Create(OpCodes.Stloc, iterator));
        Replace(body, images[4].Next, setters[3].Previous, il.Create(OpCodes.Ldarg_0),
            il.Create(OpCodes.Ldfld, (FieldReference)unselected.Operand));
    }

    static void Backdrops(MethodBody body)
    {
        var images = Sites(body, Image, 6);
        var setters = Sites(body, SetColor, 3);
        var slots = Sites(body, Slots + "slots", 4)[0];
        var selection = Sites(body, "System.Int32 BookManager::selection", 1)[0];
        var branch = body.Instructions.Skip(body.Instructions.IndexOf(selection)).FirstOrDefault(i => i.OpCode == OpCodes.Brtrue);
        if (branch == null || body.Instructions.Count(i => i.OpCode == OpCodes.Localloc) != 3 ||
            body.Instructions.Count(i => i.Operand as string == "__frame()") != 5)
            throw new RepairException("unexpected backdrop branches");
        Replace(body, body.Instructions[0], slots.Previous.Previous);
        // Native code swaps the two scratch buffers between branches. In
        // either case the current backdrop is the first argument to Lerp.
        Fade(body, images[0].Next, ((Instruction)branch.Operand).Previous, "selectedColor", setters[0].Next);
        Fade(body, images[2].Next, setters[0], "unselectedColor");
        Fade(body, images[4].Next, setters[1], "darkColor");
        Fade(body, images[5].Next, setters[2], "darkColor");
    }

    static void Layer(MethodBody body)
    {
        var faders = Sites(body, "BlendModes.BlendModeEffect FadeUILayer::UI_Fader", 4);
        var white = Sites(body, "UnityEngine.Color UnityEngine.Color::get_white()", 3);
        var reads = Sites(body, "UnityEngine.Color BlendModes.BlendModeEffect::get_TintColor()", 14);
        var code = body.Instructions;
        var join = code.Skip(code.IndexOf(faders[0])).FirstOrDefault(i => i.OpCode == OpCodes.Br);
        var done = code.FirstOrDefault(i => i.OpCode == OpCodes.Ret);
        var receiver = faders[1].Next.Operand as VariableDefinition;
        var sharedSetter = white[2].Next.Next.Operand as Instruction;
        if (join == null || done == null || receiver == null || receiver != reads[8].Previous.Operand ||
            sharedSetter == null || sharedSetter.OpCode != OpCodes.Nop ||
            code.Count(i => i.Operand as string == "__frame()") != 4)
            throw new RepairException("unexpected UI fade merge");
        // No interaction fades out. A paused interaction below the alpha
        // threshold fades back in. Leave the immediate white and pause paths intact.
        Fade(body, faders[0].Next, join, "clear", done);
        // The four channel temporaries are dead once the fade reads a typed Color.
        Replace(body, reads[4].Previous, reads[8].Previous.Previous);
        Fade(body, white[1], sharedSetter.Previous, "white", done, receiver);
    }
}
