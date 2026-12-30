// Inventory both script assemblies, including nested iterators and methods
// invoked only through serialized events. No dependency on a call graph.
using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class GameplayAudit
{
    // Region scripts and the shared controls on their progression paths.
    // Keep coverage independent of compiler-generated coroutine suffixes.
    static readonly HashSet<string> Shared = new HashSet<string>(StringComparer.Ordinal) {
        "CentralElevatorControl", "ElevatorCallButton", "InventoryThumbs", "RadioUI",
        "BookScreen", "BookManager", "FadeUILayer", "Cable_Procedural_Simple", "Cable_Procedural_Static",
        "PersistentMinimapManager", "GameOverHandler", "DamageCameraEffects", "DynamicResupplyPickup",
        "PlayerAttack", "CombineRecipes", "RibbonScript", "EventScreen3DCam", "ikSidestepFootPlacer",
        "OptionsMenu", "Cutscene_Typo_Timer", "MakeReport", "Splits", "SchoolPotato",
        "SProgress", "BlackSleekGuiSubs", "postVHSPro", "FogVolume",
        "TMPro.TMP_Text",
        "UnityEngine.PostProcessing.DepthOfFieldComponent",
        "UnityEngine.PostProcessing.EyeAdaptationComponent",
        "UnityEngine.PostProcessing.MotionBlurComponent",
        "UnityEngine.PostProcessing.TaaComponent",
        "UnityEngine.PostProcessing.ScreenSpaceReflectionComponent",
        "UnityEngine.PostProcessing.UserLutComponent",
        "RootMotion.Interp", "RootMotion.FinalIK.IKSolverLookAt",
        "ColorSuite", "Kino.Fog", "LlockhamIndustries.Decals.Projection",
        "StylizedWater.StylizedWater"
    };

    static bool Protected(MethodDefinition m)
    {
        string root = m.DeclaringType.FullName.Split('/')[0];
        if (root == "VLB.VolumetricLightBeam")
            return m.Name == "GetInsideBeamFactorFromObjectSpacePos";
        if (root == "Cheats") return m.Name == "LinearToDecibel";
        if (root == "DialogueriTween")
            return m.Name == "RetrieveArgs" || m.Name == "ConflictCheck";
        if (root == "Rewired.Data.UserDataStore_PlayerPrefs")
            return m.Name == "LoadControllerAssignmentsNow" ||
                   m.Name == "LoadKeyboardAndMouseAssignmentsNow" ||
                   m.Name == "LoadControllerAssignmentData" ||
                   m.Name == "SaveControllerAssignments";
        return Shared.Contains(root) || (root.Length > 4 && root[3] == '_' &&
            root.Take(3).All(c => c >= 'A' && c <= 'Z'));
    }

    static bool Trivial(MethodDefinition m)
    {
        var code = m.Body.Instructions.Where(i => i.OpCode != OpCodes.Nop).Take(5).ToArray();
        if (code.Length == 0) return true;
        if (code.Last().OpCode != OpCodes.Ret) return false;
        if (code.Length == 1) return true;
        if (code.Length == 2) return code[0].OpCode == OpCodes.Ldnull ||
            code[0].OpCode.Name.StartsWith("ldc.", StringComparison.Ordinal);
        if (code.Length == 3) return code[0].OpCode == OpCodes.Ldc_I4_0 &&
            (code[1].OpCode == OpCodes.Conv_I8 || code[1].OpCode == OpCodes.Conv_I ||
             code[1].OpCode == OpCodes.Conv_U);
        return code.Length == 4 && (code[0].OpCode == OpCodes.Ldloca || code[0].OpCode == OpCodes.Ldloca_S) &&
            code[1].OpCode == OpCodes.Initobj && code[2].OpCode.Name.StartsWith("ldloc", StringComparison.Ordinal);
    }

    // Record pre-pass behavior so ordinary empty Unity callbacks aren't
    // mistaken for a port pass silently discarding an implementation.
    static readonly HashSet<string> Implemented = new HashSet<string>(StringComparer.Ordinal);
    static string Key(MethodDefinition m) { return m.Module.Name + ":" + m.FullName; }
    internal static void Remember(ModuleDefinition module)
    {
        foreach (var m in module.GetTypes().SelectMany(t => t.Methods))
            if (m.HasBody && !Trivial(m)) Implemented.Add(Key(m));
    }

    static string Category(Instruction i, MethodReference call)
    {
        if (call.Name == "Note") return "note";
        if (call.Name == "Reference") return "unknown-reference";
        string reason = i.Previous == null ? null : i.Previous.Operand as string;
        if (reason != null)
        {
            if (reason.StartsWith("__native_")) return "unknown-native";
            if (reason.StartsWith("__store")) return "unknown-write";
            if (reason.StartsWith("__load")) return "unknown-read";
            if (reason.StartsWith("__undefined")) return "undefined-value";
        }
        return "rewind-" + call.Name;
    }

    internal static IEnumerable<string> Findings(MethodDefinition m)
    {
        if (m.IsAbstract || m.IsRuntime) yield break;
        if (!m.HasBody)
        {
            yield return m.IsPInvokeImpl ? "pinvoke" : "missing-body";
            yield break;
        }
        if (Trivial(m))
        {
            if (Implemented.Contains(Key(m)) || m.Name == "MoveNext") yield return "stub";
            yield break;
        }
        bool returns = false, throws = false;
        foreach (var i in m.Body.Instructions)
        {
            if (i.OpCode == OpCodes.Ret) returns = true;
            if (i.OpCode == OpCodes.Throw) throws = true;
            var call = i.Operand as MethodReference;
            if (call == null) continue;
            string type = call.DeclaringType.FullName;
            if (type == "__Rewind")
                yield return Category(i, call);
            if (i.OpCode == OpCodes.Newobj &&
                (type == "System.NotImplementedException" || type == "System.PlatformNotSupportedException" ||
                 type == "System.MissingMethodException" || type == "System.EntryPointNotFoundException"))
                yield return type.Substring(7);
        }
        // Iterator Reset throwing NotSupportedException is standard C#.
        if (throws && !returns && m.Name != "System.Collections.IEnumerator.Reset")
            yield return "throw-only";
    }

    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        int checkedMethods = 0, risks = 0, notes = 0;
        foreach (var m in module.GetTypes().SelectMany(t => t.Methods))
        {
            if (m.DeclaringType.FullName == "__Rewind") continue;
            ++checkedMethods;
            var findings = Findings(m).Distinct().ToList();
            if (findings.Count == 0) continue;
            string message = "GAMEPLAY " + m.FullName + " [" + string.Join(", ", findings) + "]";
            if (findings.Remove("note")) ++notes;
            if (findings.Count != 0)
            {
                ++risks;
                if (Protected(m)) errors.Add(message);
            }
            log.Add(message);
        }
        Implemented.Clear();
        log.Add("GAMEPLAY scanned " + checkedMethods + " methods, " + risks +
            " with risk indicators, " + notes + " with recovery notes (can overlap)");
        return 0;
    }
}

static class GameplayBefore
{
    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        GameplayAudit.Remember(module);
        return 0;
    }
}
