// Offline platform pass for SIGNALIS (C# 5 + Mono.Cecil 0.10.0-beta6).
//
// Removes Steamworks, Rewired_Windows (falling back to Unity legacy Input), DualSense native P/Invokes,
// FrameCapturer native P/Invokes (fccore), Trello bug-reporter WWW calls, and Application.OpenURL links.
using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class Platform
{
    const string Steam = "com.rlabrecque.steamworks.net";
    const string RewiredWin = "Rewired_Windows";
    const string Tag = "PLATFORM";

    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        var changed = new HashSet<MethodDefinition>();
        int n = 0;
        string asmName = module.Assembly.Name.Name;

        if (asmName == "Assembly-CSharp")
        {
            n += PlatformStubs.StubType(module, "SteamManager", Tag, changed, log, errors);
            n += PlatformStubs.StubType(module, "SteamScript", Tag, changed, log, errors);
            n += PlatformStubs.StubType(module, "Trello.Trello", Tag, changed, log, errors);
            n += PlatformStubs.StubMethod(
                module,
                "System.Object Rewired.Utils.ExternalTools::GetPlatformInitializer()",
                Tag, changed, log, errors);
            n += StubCheatsGetAchievement(module, changed, log, errors);
            n += StubPInvokes(module, new[] { "DualSenseWindowsNative" }, changed, log, errors);
            n += StripOpenUrl(module, changed, log);
        }
        else if (asmName == "Assembly-CSharp-firstpass")
        {
            n += StubPInvokes(module, new[] { "fccore" }, changed, log, errors);
            n += StripOpenUrl(module, changed, log);
        }

        PlatformStubs.CheckStacks(changed, Tag, errors);
        if (errors.Count > 0) return n;

        if (asmName == "Assembly-CSharp")
        {
            n += PlatformStubs.Prune(module, Steam, Tag, log, errors);
            n += PlatformStubs.Prune(module, RewiredWin, Tag, log, errors);
            n += PlatformStubs.Drop(
                module,
                new[] { Steam, RewiredWin },
                new[] { "steam_api", "DualSenseWindowsNative", "Rewired_DirectInput", "fmodstudio", "fccore" },
                Tag, log, errors);
        }
        else if (asmName == "Assembly-CSharp-firstpass")
        {
            n += PlatformStubs.Drop(module, new string[0], new[] { "fccore" }, Tag, log, errors);
        }

        return n;
    }

    static int StubCheatsGetAchievement(ModuleDefinition module, ISet<MethodDefinition> changed,
                                        List<string> log, List<string> errors)
    {
        TypeDefinition cheats = module.GetType("Cheats");
        if (cheats == null) { errors.Add(Tag + ": no type Cheats"); return 0; }
        MethodDefinition method = cheats.Methods.FirstOrDefault(
            m => m.Name == "cheats" && m.HasBody && m.Parameters.Count == 1);
        if (method == null) { errors.Add(Tag + ": no Cheats::cheats(string)"); return 0; }

        int hits = 0;
        const string target = "System.Boolean Steamworks.SteamUserStats::GetAchievement(System.String,System.Boolean&)";
        foreach (Instruction ins in method.Body.Instructions.ToArray())
        {
            if (ins.OpCode != OpCodes.Call) continue;
            var callee = ins.Operand as MethodReference;
            if (callee == null || callee.FullName != target) continue;

            Repairs.Cleanup.LongBranches(method.Body);
            ILProcessor il = method.Body.GetILProcessor();
            // Stack before call: [string, bool&]
            // Replace with: ldc.i4.0; stind.i1; pop; ldc.i4.0 -> stack [bool(false)]
            ins.OpCode = OpCodes.Ldc_I4_0;
            ins.Operand = null;
            Instruction stind = il.Create(OpCodes.Stind_I1);
            Instruction pop = il.Create(OpCodes.Pop);
            Instruction retFalse = il.Create(OpCodes.Ldc_I4_0);
            il.InsertAfter(ins, stind);
            il.InsertAfter(stind, pop);
            il.InsertAfter(pop, retFalse);
            changed.Add(method);
            log.Add(Tag + " stub call in " + Repairs.Engine.Name(method) + " -> " + target);
            hits++;
        }
        if (hits != 1)
            errors.Add(Tag + ": expected 1 SteamUserStats::GetAchievement call in Cheats::cheats, found " + hits);
        return hits;
    }

    static int StubPInvokes(ModuleDefinition module, string[] nativePrefixes, ISet<MethodDefinition> changed,
                            List<string> log, List<string> errors)
    {
        int n = 0;
        foreach (TypeDefinition type in AssemblyRefs.AllTypes(module.Types))
        {
            foreach (MethodDefinition method in type.Methods)
            {
                if (!method.HasPInvokeInfo || method.PInvokeInfo.Module == null) continue;
                string modName = method.PInvokeInfo.Module.Name;
                if (!nativePrefixes.Any(p => modName.StartsWith(p, StringComparison.OrdinalIgnoreCase))) continue;

                method.PInvokeInfo = null;
                method.Attributes &= ~MethodAttributes.PInvokeImpl;
                method.ImplAttributes = MethodImplAttributes.IL | MethodImplAttributes.Managed;
                method.Body = new MethodBody(method) { InitLocals = true };
                string why = PlatformStubs.Stub(method);
                if (why != null)
                {
                    errors.Add(Tag + " pinvoke stub " + Repairs.Engine.Name(method) + ": " + why);
                    continue;
                }
                changed.Add(method);
                log.Add(Tag + " pinvoke stub " + Repairs.Engine.Name(method) + " (" + modName + ")");
                n++;
            }
        }
        return n;
    }

    static int StripOpenUrl(ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log)
    {
        int n = 0;
        const string openUrl = "System.Void UnityEngine.Application::OpenURL(System.String)";
        foreach (TypeDefinition type in AssemblyRefs.AllTypes(module.Types))
        {
            foreach (MethodDefinition method in type.Methods.Where(m => m.HasBody))
            {
                foreach (Instruction ins in method.Body.Instructions.ToArray())
                {
                    var callee = ins.Operand as MethodReference;
                    if (callee == null || callee.FullName != openUrl) continue;
                    ins.OpCode = OpCodes.Pop;
                    ins.Operand = null;
                    changed.Add(method);
                    log.Add(Tag + " strip OpenURL in " + Repairs.Engine.Name(method));
                    n++;
                }
            }
        }
        return n;
    }
}
