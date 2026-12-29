// Rewind emits the native side effect separately from each read of its result.
// Match the complete sequence before editing, keeping the recovered consumers.
using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using IL = Mono.Cecil.Cil.Instruction;

sealed class RuntimeMathFixes
{
    const string Tag = "RUNTIMEMATH";
    const string Sin = "0x180256030", Cos = "0x180257270", Tan = "0x180257B20";
    const string Atan2 = "0x180258308", Floor = "0x180257770";
    const float Deg2Rad = 0.0174532924f;
    readonly MethodDefinition method;
    readonly IList<IL> code;
    readonly Queue<int> markers = new Queue<int>();
    readonly List<Action> edits = new List<Action>();

    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        var changed = new List<MethodDefinition>();
        Action<string, string, Action<RuntimeMathFixes>> repair = (owner, name, plan) =>
        {
            try
            {
                var type = module.GetType(owner);
                Require(type != null, "missing type");
                var target = type.Methods.Single(m => m.Name == name && m.HasBody);
                var fix = new RuntimeMathFixes(target);
                plan(fix);
                Require(fix.markers.Count == 0, "unexpected extra Rewind markers");
                Repairs.Cleanup.LongBranches(target.Body);
                for (int i = fix.edits.Count - 1; i >= 0; --i) fix.edits[i]();
                Repairs.Cleanup.RemoveNotes(target);
                changed.Add(target);
                log.Add(Tag + " restored " + target.FullName);
            }
            catch (InvalidOperationException e)
            {
                errors.Add(Tag + ": " + owner + "::" + name + ": " + e.Message);
            }
        };
        switch (module.Assembly.Name.Name)
        {
            case "Assembly-CSharp":
                repair("InventoryThumbs", "ItemViewHandling", f => f.Inventory());
                repair("RadioUI", "Update", f => f.Radio());
                repair("ikSidestepFootPlacer", "LateUpdate", f => f.Sidestep());
                break;
            case "Assembly-CSharp-firstpass":
                repair("Cable_Procedural_Simple", "Animate", f => f.Cable(true));
                repair("Cable_Procedural_Static", "Animate", f => f.Cable(false));
                repair("VLB.VolumetricLightBeam", "GetInsideBeamFactorFromObjectSpacePos", f => f.Beam());
                break;
        }
        foreach (var m in changed)
        {
            string error = Repairs.StackCheck.Check(m);
            if (error != null) errors.Add(Tag + ": " + m.FullName + ": " + error);
        }
        return changed.Count;
    }

    void Inventory()
    {
        foreach (int rate in new[] { 10, 5, 5 })
        {
            Require(Effect(Sin) == "__native_" + Sin + "((Time.get_unscaledTime() * " + rate + "f))",
                    "unexpected inventory pulse rate");
            Result(Call("get_unscaledTime", 0, "Time"), Float(rate), IL.Create(OpCodes.Mul), Call("Sin"));
        }
    }

    void Sidestep()
    {
        // The two foot targets keep their existing distance and height scaling.
        var time = method.DeclaringType.Fields.Single(f => f.Name == "t" &&
            !f.IsStatic && f.FieldType.MetadataType == MetadataType.Single);
        foreach (string foot in new[] { "Left", "Right" })
        {
            Require(markers.Count >= 2, "missing sidestep markers");
            int i = markers.Peek();
            string input = Effect(Sin);
            Require(input.StartsWith("__native_" + Sin +
                    "(BitConverter.Int64BitsToDouble((conv.u8(conv.u4(*&(this.t * 3.1415927f))) | (0L << 32))),",
                    StringComparison.Ordinal), "unexpected sidestep phase");
            Require(i + 19 < code.Count && markers.Peek() == i + 6 &&
                    Convert.ToString(code[i + 2].Operand) == "UnityEngine.Transform ikSidestepFootPlacer::" + foot &&
                    Convert.ToString(code[i + 12].Operand) == "System.Single ikSidestepFootPlacer::stepHeight" &&
                    Convert.ToString(code[i + 15].Operand) == "System.Single ikSidestepFootPlacer::predefinedStepLength" &&
                    code[i + 19].OpCode == OpCodes.Stfld &&
                    Convert.ToString(code[i + 19].Operand) == "System.Single UnityEngine.Vector3::z",
                    "unexpected " + foot + " foot lift");
            Result(IL.Create(OpCodes.Ldarg_0), IL.Create(OpCodes.Ldfld, time),
                   Float(3.1415927f), IL.Create(OpCodes.Mul), Call("Sin"));
        }
    }

    void Radio()
    {
        // Each direction stores the new accumulated time before testing the threshold.
        var stores = code.Where(i => i.OpCode == OpCodes.Stfld &&
            Convert.ToString(i.Operand) == "System.Single RadioUI::accumulated" &&
            (i.Previous.OpCode == OpCodes.Ldloc_S || i.Previous.OpCode == OpCodes.Ldloc)).ToArray();
        Require(stores.Length == 2, "expected two accumulated time stores");
        foreach (var store in stores)
        {
            Effect(Floor);
            Result(Load(Local(store.Previous)), Float(10f), IL.Create(OpCodes.Mul), Call("Floor"));
        }
    }

    void Cable(bool animated)
    {
        if (animated)
        {
            var sway = StoredAfter(code.Last(i => i.OpCode == OpCodes.Ldfld &&
                Convert.ToString(i.Operand) == "System.Single Cable_Procedural_Simple::swayValue"));
            Effect(Sin);
            Effect(Cos);
            Result(Load(sway), Call("Sin"));
            Result(Load(sway), Load(sway), IL.Create(OpCodes.Add), Float(3.1415927f),
                   IL.Create(OpCodes.Add), Call("Cos"));
        }

        // In both pinned Animate bodies the register holding index/(count-1)
        // is multiplied by pi before sinf. Rewind's t44/t28 refer to stale
        // register contents. The one sine scales all three displacements.
        var fraction = StoredAfter(code.Single(i => i.OpCode == OpCodes.Div));
        var sag = new VariableDefinition(method.Module.TypeSystem.Single);
        Effect(Sin, Load(fraction), Float(3.1415927f), IL.Create(OpCodes.Mul),
               Call("Sin"), IL.Create(OpCodes.Stloc, sag));
        for (int axis = 0; axis < 3; ++axis) Result(Load(sag));
        edits.Add(() => method.Body.Variables.Add(sag));
    }

    void Beam()
    {
        var fields = method.DeclaringType.Fields.Where(f => f.FieldType.MetadataType == MetadataType.Single);
        var spot = fields.Single(f => f.Name == "spotAngle");
        var start = fields.Single(f => f.Name == "coneRadiusStart");
        var fade = StoredAfter(code.Last(i => i.OpCode == OpCodes.Ldfld &&
            Convert.ToString(i.Operand) == "System.Single VLB.VolumetricLightBeam::fadeEnd"));
        var degrees = StoredAfter(code.Single(i => i.OpCode == OpCodes.Mul &&
            i.Previous.OpCode == OpCodes.Ldc_R4 && (float)i.Previous.Operand == 57.29578f));
        var abs = (MethodReference)code.Single(i =>
            Convert.ToString(i.Operand) == "System.Single System.Math::Abs(System.Single)").Operand;

        // The first tangent feeds the existing apex ratio. The second feeds
        // atan2(radiusEnd - radiusStart, fadeEnd) before the degree conversion.
        Effect(Tan);
        Result(IL.Create(OpCodes.Ldarg_0), IL.Create(OpCodes.Ldfld, spot), Float(Deg2Rad),
               IL.Create(OpCodes.Mul), Float(0.5f), IL.Create(OpCodes.Mul), Call("Tan"));
        Effect(Tan);
        Effect(Atan2);
        Result(IL.Create(OpCodes.Ldarg_0), IL.Create(OpCodes.Ldfld, spot), Float(Deg2Rad),
               IL.Create(OpCodes.Mul), Float(0.5f), IL.Create(OpCodes.Mul), Call("Tan"),
               Load(fade), IL.Create(OpCodes.Mul), IL.Create(OpCodes.Ldarg_0),
               IL.Create(OpCodes.Ldfld, start), IL.Create(OpCodes.Sub), Load(fade), Call("Atan2", 2));
        Effect(Sin);
        // The original clears the sign bit on both sin(halfAngle) and normalized.x.
        ReadResult(true, Load(degrees), Load(degrees), IL.Create(OpCodes.Add), Float(Deg2Rad),
                   IL.Create(OpCodes.Mul), Float(0.5f), IL.Create(OpCodes.Mul), Call("Sin"),
                   IL.Create(OpCodes.Call, abs));
    }

    RuntimeMathFixes(MethodDefinition target)
    {
        method = target;
        code = target.Body.Instructions;
        for (int i = 0; i < code.Count; ++i)
        {
            var call = code[i].Operand as MethodReference;
            if (call != null && call.DeclaringType.FullName == "__Rewind" && call.Name != "Note")
                markers.Enqueue(i);
        }
    }

    static void Require(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException(reason);
    }

    static VariableDefinition Local(IL instruction)
    {
        var v = instruction.Operand as VariableDefinition;
        Require(v != null && v.VariableType.MetadataType == MetadataType.Single, "expected float local");
        return v;
    }

    static VariableDefinition StoredAfter(IL instruction)
    {
        var store = instruction.Next;
        Require(store != null && (store.OpCode == OpCodes.Stloc || store.OpCode == OpCodes.Stloc_S),
                "expected local store");
        return Local(store);
    }

    static IL Load(VariableDefinition v) { return IL.Create(OpCodes.Ldloc, v); }
    static IL Float(float value) { return IL.Create(OpCodes.Ldc_R4, value); }

    IL Call(string name, int arity = 1, string owner = "Mathf")
    {
        var m = method.Module;
        var core = m.AssemblyReferences.Single(a => a.Name == "UnityEngine.CoreModule");
        var type = new TypeReference("UnityEngine", owner, m, core);
        var call = new MethodReference(name, m.TypeSystem.Single, type);
        for (int i = 0; i < arity; ++i) call.Parameters.Add(new ParameterDefinition(m.TypeSystem.Single));
        return IL.Create(OpCodes.Call, call);
    }

    int Next(string name)
    {
        Require(markers.Count != 0, "missing " + name);
        int i = markers.Dequeue();
        Require(i > 0 && code[i - 1].OpCode == OpCodes.Ldstr && code[i].OpCode == OpCodes.Call &&
                ((MethodReference)code[i].Operand).Name == name, "expected " + name);
        return i;
    }

    string Effect(string native, params IL[] replacement)
    {
        int i = Next("Effect");
        string text = (string)code[i - 1].Operand;
        Require(text.StartsWith("__native_" + native + "(", StringComparison.Ordinal), "expected " + native);
        edits.Add(() => Repairs.Edit.ReplaceRange(method.Body, i - 1, i, replacement, method.FullName));
        return text;
    }

    void Result(params IL[] replacement) { ReadResult(false, replacement); }

    void ReadResult(bool absolute, params IL[] replacement)
    {
        int i = Next("Opaque");
        int cast = i + (absolute ? 3 : 1);
        Require(cast + 2 < code.Count && (string)code[i - 1].Operand == "__undefined()" &&
                Convert.ToString(code[i].Operand) == "T __Rewind::Opaque<System.Int32>(System.String)",
                "expected undefined Int32");
        if (absolute)
            Require(code[i + 1].OpCode == OpCodes.Ldc_I4 && (int)code[i + 1].Operand == int.MaxValue &&
                    code[i + 2].OpCode == OpCodes.And, "expected sign mask");
        // BootFixes runs before BclCompat folds GetBytes/ToSingle into Int32BitsToSingle.
        bool raw = Convert.ToString(code[cast].Operand) == "System.Byte[] System.BitConverter::GetBytes(System.Int32)" &&
                   code[cast + 1].OpCode == OpCodes.Ldc_I4_0 &&
                   Convert.ToString(code[cast + 2].Operand) == "System.Single System.BitConverter::ToSingle(System.Byte[],System.Int32)";
        bool folded = Convert.ToString(code[cast].Operand) == "System.Single System.BitConverter::Int32BitsToSingle(System.Int32)" &&
                      code[cast + 1].OpCode == OpCodes.Nop && code[cast + 2].OpCode == OpCodes.Nop;
        Require(raw || folded, "expected float bit cast");
        edits.Add(() => Repairs.Edit.ReplaceRange(method.Body, i - 1, cast + 2, replacement, method.FullName));
    }
}
