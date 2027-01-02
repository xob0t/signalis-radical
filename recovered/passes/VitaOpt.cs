// Vita-only runtime hooks pass for SIGNALIS (C# 5 + Mono.Cecil 0.10.0-beta6).
//
// All Vita-only hooks are runtime-guarded by Signalis.VitaRuntime.IsVita() (Radical.Runtime.Target() == "vita"),
// leaving PC behavior untouched:
//   1. Rewired_Core:
//      - Redirects UnityEngine.Input::GetJoystickNames() to Signalis.VitaRuntime.GetJoystickNames() so "PS Vita"
//        matches Rewired's MicrosoftXbox360 fallback_Windows map (1:1 with Radical's input_vita.cpp).
//      - Returns true from Rewired.Data.ConfigVars::GetPlatformVar_disableKeyboard() on Vita (skips 123-key poll).
//      - Early-returns mouse updaters (UnityUnifiedMouseSource::UpdateInputData & ThreadSafeUnityInput/Mouse::Update)
//        on Vita (saves CPU and avoids front-touch mouse interference).
//      - Short-circuits Rewired.UnityInputHelper joystick axis/button getters via VitaRuntime.TryGetAxis/TryGetButton
//        (rear-touch L2/R2 on axes 8/9, filters Vita D-pad button 8..11 collision, skips unused axes).
//   2. Assembly-CSharp:
//      - Guards InputControl::OnGUI() on Vita so front-touch mouse simulation never flips out of controller mode.
//      - Sets InputGlyphs.desiredIconType = ds (1, PlayStation glyphs) in InputGlyphs::.cctor() on Vita.
//      - Forces ControllerConnectEvent.controllerType = PS4 (1) in ControllerConnectEvent::OnControllerConnected()
//        before LayoutSwitcher::SetupCurrentLayoutOnJoystick so PS icons stay active with the Xbox 360 pad map.
//      - Guards DisableBlurBuffer::OnEnter and CommandBufferBlur::{Initialize,OnPreRender} on Vita.
//   3. Assembly-CSharp-firstpass:
//      - Guards Kino.DigitalGlitchMesh::Update, Kino.DigitalGlitch::Update, StylizedWater.EnableDepthBuffer::{OnEnable,Set},
//        and StylizedWater.StylizedWater::OnWillRenderObject on Vita.

using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class VitaOpt
{
    const string Tag = "VITAOPT";
    const string CompatAsm = "FmodCompat";
    const string CompatNs = "Signalis";
    const string CompatType = "VitaRuntime";

    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        if (module == null) return 0;
        var changed = new HashSet<MethodDefinition>();
        int n = 0;
        string asm = module.Assembly.Name.Name;

        if (asm == "Rewired_Core")
        {
            n += RedirectGetJoystickNames(module, changed, log, errors);
            n += HookRewiredDisableKeyboard(module, changed, log, errors);
            n += HookRewiredMouseSkip(module, changed, log, errors);
            n += GuardVoidOnVita(module, "Rewired.InputManager_Base", "FixedUpdate", 0, changed, log, errors);
            n += GuardVoidOnVita(module, "Rewired.InputManager_Base", "LateUpdate", 0, changed, log, errors);
            n += HookRewiredUnityInputHelper(module, changed, log, errors);
            n += HookRewiredHotPaths(module, changed, log, errors);
            n += StripUnusedRewiredMapPlatforms(module, log);
        }
        else if (asm == "Assembly-CSharp")
        {
            n += HookPlayerStateConsoleMode(module, changed, log, errors);
            n += HookEnterRoomDoorGc(module, changed, log, errors);
            n += HookVitaScaling(module, changed, log, errors);
            n += HookCharacterActionVita(module, changed, log, errors);
            n += HookOptionsMenuVita(module, changed, log, errors);
            n += HookOptionsHintsVita(module, changed, log, errors);
            n += GuardFogAndPlatformFpsOnVita(module, changed, log, errors);
            n += GuardVoidOnVita(module, "FogVolume", "OnEnable", 0, changed, log, errors);
            n += GuardVoidOnVita(module, "FogVolume", "Update", 0, changed, log, errors);
            n += GuardVoidOnVita(module, "FogVolume", "OnWillRenderObject", 0, changed, log, errors);
            n += GuardVoidOnVita(module, "ShadowCamera", "OnEnable", 0, changed, log, errors);
            n += GuardVoidOnVita(module, "ShadowCamera", "Update", 0, changed, log, errors);
            n += GuardVoidOnVita(module, "ShadowCamera", "OnDisable", 0, changed, log, errors);
            n += HookVitaControlsAndRebind(module, changed, log, errors);
            n += GuardVoidOnVita(module, "Rumble", "rumbleAllMotors", 2, changed, log, errors);
            n += GuardVoidOnVita(module, "Rumble", "rumbleMotor", 3, changed, log, errors);
            n += GuardVoidOnVita(module, "Rumble", "rumble", 2, changed, log, errors);
            n += GuardVoidOnVita(module, "Rumble", "rumble", 3, changed, log, errors);
            n += GuardVoidOnVita(module, "Rumble", "rumblePulse", 4, changed, log, errors);
            n += HookInputControlOnGui(module, changed, log, errors);
            n += HookPromptBindings(module, changed, log, errors);
            n += HookInputGlyphsCctor(module, changed, log, errors);
            n += HookControllerConnectEventPs4(module, changed, log, errors);
            n += GuardVoidOnVita(module, "DisableBlurBuffer", "OnEnter", 1, changed, log, errors);
            n += GuardVoidOnVita(module, "CommandBufferBlur", "Initialize", 0, changed, log, errors);
            n += GuardVoidOnVita(module, "CommandBufferBlur", "OnPreRender", 0, changed, log, errors);
            n += GuardVoidOnVita(module, "NoRotation", "Update", 0, changed, log, errors);
            n += GuardVoidOnVita(module, "NoRotation", "LateUpdate", 0, changed, log, errors);
            n += GuardVoidOnVita(module, "PixelPerfectRounding", "Update", 0, changed, log, errors);
            n += FinishSetupOnVita(module, "NoRotation", changed, log, errors);
            n += FinishSetupOnVita(module, "PixelPerfectRounding", changed, log, errors);
            n += FinishSetupOnVita(module, "EnemyProceduralWalk", changed, log, errors);
            n += OptimizeInventorySlides(module, changed, log, errors);
            n += GuardVoidOnVita(module, "DamageCameraInventory", "Update", 0, changed, log, errors);
            n += ScopeVitaMirrors(module, changed, log, errors);
            n += GuardVoidOnVita(module, "postVHSPro", "CreateTextures", 1, changed, log, errors);
            n += GuardOnRenderImagePassthroughOnVita(module, "postVHSPro", changed, log, errors);
            n += GuardOnRenderImagePassthroughOnVita(module, "GlitchEffect", changed, log, errors);
            n += GuardOnRenderImagePassthroughOnVita(module, "VolumetricFogAndMist.VolumetricFogPreT", changed, log, errors);
            n += GuardOnRenderImagePassthroughOnVita(module, "VolumetricFogAndMist.VolumetricFogPosT", changed, log, errors);
            n += GuardVoidOnVita(module, "VolumetricFogAndMist.VolumetricFog", "OnEnable", 0, changed, log, errors);
            n += GuardVoidOnVita(module, "VolumetricFogAndMist.VolumetricFog", "Start", 0, changed, log, errors);
            n += GuardVoidOnVita(module, "VolumetricFogAndMist.VolumetricFog", "Update", 0, changed, log, errors);
            n += GuardPeriodicOnVita(module, "OobChecker", "Update", 0, 6, changed, log, errors);
            n += GuardPeriodicOnVita(module, "ElsterFinder", "Update", 0, 4, changed, log, errors);
            n += OptimizeHotUpdates(module, changed, log, errors);
            n += OptimizeSignalFlare(module, changed, log, errors);
            n += OptimizeEnemyController(module, changed, log, errors);
            n += OptimizeAutoRotate(module, changed, log, errors);
            n += OptimizeAnchorsAndAraLid(module, changed, log, errors);
            n += OptimizeAudioDistanceBased(module, changed, log, errors);
            n += OptimizeKolibriNetworkManager(module, changed, log, errors);
            n += OptimizeInteractor(module, changed, log, errors);
            n += OptimizeCachedTransforms(module, changed, log, errors);
            n += OptimizeDeltaTimeCalls(module, changed, log, errors);
            n += GuardPeriodicOnVita(module, "ParanoidCamera", "LateUpdate", 0, 3, changed, log, errors);
            n += OptimizeConnectedDoors(module, changed, log, errors);
            n += OptimizeDoorInteractionPopup(module, changed, log, errors);
            n += OptimizeInteractionPopup(module, changed, log, errors);
            n += OptimizeFixAtZeroUpdate(module, changed, log, errors);
            n += OptimizeThirdPersonCharacter(module, changed, log, errors);
            n += HookFaderSyncOverlay(module, changed, log, errors);
            n += HookDirectScreenOverlayWriters(module, changed, log, errors);
            n += HookAirlockSnowEmit(module, changed, log, errors);
            n += HookLightFlicker(module, changed, log, errors);
        }
        else if (asm == "FMODUnity")
        {
            n += OptimizeFmodUpdate(module, changed, log, errors);
            n += OptimizeFmodAttachedInstances(module, changed, log, errors);
        }
        else if (asm == "AstarPathfindingProject")
        {
            n += OptimizeAstarOnVita(module, changed, log, errors);
        }
        else if (asm == "Assembly-CSharp-firstpass")
        {
            n += GuardVoidOnVita(module, "Kino.DigitalGlitchMesh", "Update", 0, changed, log, errors);
            n += GuardVoidOnVita(module, "Kino.DigitalGlitch", "Update", 0, changed, log, errors);
            n += GuardOnRenderImagePassthroughOnVita(module, "Kino.DigitalGlitch", changed, log, errors);
            n += GuardOnRenderImagePassthroughOnVita(module, "Kino.AnalogGlitch", changed, log, errors);
            n += GuardVoidOnVita(module, "StylizedWater.EnableDepthBuffer", "OnEnable", 0, changed, log, errors);
            n += GuardVoidOnVita(module, "StylizedWater.EnableDepthBuffer", "Set", 0, changed, log, errors);
            n += GuardVoidOnVita(module, "StylizedWater.StylizedWater", "OnWillRenderObject", 0, changed, log, errors);
            n += GuardVoidOnVita(module, "LlockhamIndustries.Decals.DynamicDecals", "OnEnable", 0, changed, log, errors);
            n += GuardVoidOnVita(module, "LlockhamIndustries.Decals.DynamicDecals", "LateUpdate", 0, changed, log, errors);
            n += GuardVoidOnVita(module, "LlockhamIndustries.Decals.ProjectionRenderer", "OnEnable", 0, changed, log, errors);
            n += GuardVoidOnVita(module, "LlockhamIndustries.Misc.VSyncDisable", "Start", 0, changed, log, errors);
        }
        else if (asm == "ch.sycoforge.Decal")
        {
            // Vita never registers the camera callback or installs decal command buffers.
            n += GuardVoidOnVita(module, "ch.sycoforge.Decal.DecalRoot", "OnEnable", 0, changed, log, errors);
            n += GuardVoidOnVita(module, "ch.sycoforge.Decal.DecalRoot", "OnDisable", 0, changed, log, errors);
            n += GuardVoidOnVita(module, "ch.sycoforge.Decal.DecalRoot", "OnRenderCamera", 1, changed, log, errors);
        }

        PlatformStubs.CheckStacks(changed, Tag, errors);
        return n;
    }

    static TypeReference MakeVitaRuntimeRef(ModuleDefinition module)
    {
        return MakeCompatTypeRef(module, CompatType);
    }

    static TypeReference MakeVitaControlsRef(ModuleDefinition module)
    {
        return MakeCompatTypeRef(module, "VitaControls");
    }

    internal static TypeReference MakeCompatTypeRef(ModuleDefinition module, string typeName)
    {
        AssemblyNameReference asmRef = module.AssemblyReferences.FirstOrDefault(
            r => string.Equals(r.Name, CompatAsm, StringComparison.OrdinalIgnoreCase));
        if (asmRef == null)
        {
            asmRef = new AssemblyNameReference(CompatAsm, new Version(0, 0, 0, 0));
            module.AssemblyReferences.Add(asmRef);
        }
        return new TypeReference(CompatNs, typeName, module, asmRef);
    }

    static MethodReference MakeIsVitaRef(ModuleDefinition module)
    {
        return new MethodReference("IsVita", module.TypeSystem.Boolean, MakeVitaRuntimeRef(module)) { HasThis = false };
    }

    static MethodReference FindImportedMethod(ModuleDefinition module, string typeFullName, string methodName, int paramCount)
    {
        foreach (TypeDefinition t in AssemblyRefs.AllTypes(module.Types))
        {
            foreach (MethodDefinition m in t.Methods)
            {
                if (!m.HasBody) continue;
                foreach (Instruction ins in m.Body.Instructions)
                {
                    var mr = ins.Operand as MethodReference;
                    if (mr != null && mr.DeclaringType != null &&
                        mr.DeclaringType.FullName == typeFullName &&
                        mr.Name == methodName && mr.Parameters.Count == paramCount)
                        return mr;
                }
            }
        }
        return null;
    }

    static MethodReference VitaRuntimeCall(ModuleDefinition module, string name, TypeReference result,
        params TypeReference[] arguments)
    {
        var call = new MethodReference(name, result, MakeVitaRuntimeRef(module)) { HasThis = false };
        foreach (var argument in arguments) call.Parameters.Add(new ParameterDefinition(argument));
        return call;
    }

    // Preserve the game's visible-surface callback, reflected view, clip plane, layer mask
    // and recursion guard. A single camera serves every pane of a multi-sink mirror.
    static int ScopeVitaMirrors(
        ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        TypeDefinition camera = module.GetType("MirrorCameraScript");
        TypeDefinition manager = module.GetType("FogMirrorManager");
        if (camera == null || manager == null)
        {
            errors.Add(Tag + ": missing mirror controller or manager");
            return 0;
        }
        var start = camera.Methods.First(m => m.Name == "Start");
        var create = camera.Methods.First(m => m.Name == "CreateRenderTexture");
        var render = camera.Methods.First(m => m.Name == "RenderMirror");
        var disable = camera.Methods.First(m => m.Name == "OnDisable");
        var toggle = manager.Methods.First(m => m.Name == "setMirrors");
        var surface = camera.Fields.First(f => f.Name == "MirrorObject");
        var auxiliary = camera.Fields.First(f => f.Name == "cameraObject");
        var material = camera.Fields.First(f => f.Name == "mirrorMaterial");
        var renderer = camera.Fields.First(f => f.Name == "mirrorRenderer");
        var texture = camera.Fields.First(f => f.Name == "reflectionTexture");
        var setter = toggle.Body.Instructions.FirstOrDefault(i => i.OpCode == OpCodes.Callvirt &&
            ((MethodReference)i.Operand).FullName == "System.Void UnityEngine.Behaviour::set_enabled(System.Boolean)");
        var width = create.Body.Instructions.FirstOrDefault(i => i.OpCode == OpCodes.Ldc_I4 && (int)i.Operand == 640);
        var current = render.Body.Instructions.FirstOrDefault(i => i.OpCode == OpCodes.Call &&
            ((MethodReference)i.Operand).FullName == "UnityEngine.Camera UnityEngine.Camera::get_current()");
        var recursion = render.Body.Instructions.FirstOrDefault(i => i.OpCode == OpCodes.Ldfld &&
            ((FieldReference)i.Operand).FullName == "System.Boolean MirrorScript::MirrorRecursion");
        var draws = render.Body.Instructions.Where(i => i.OpCode == OpCodes.Callvirt &&
            ((MethodReference)i.Operand).FullName == "System.Void UnityEngine.Camera::Render()").ToArray();
        var lights = render.Body.Instructions.FirstOrDefault(i => i.OpCode == OpCodes.Ldfld &&
            ((FieldReference)i.Operand).FullName == "System.Int32 MirrorScript::MaximumPerPixelLights");
        var enter = render.Body.Instructions.FirstOrDefault(i => i.OpCode == OpCodes.Stsfld &&
            ((FieldReference)i.Operand).FullName == "System.Boolean MirrorCameraScript::renderingMirror");
        var cleanup = render.Body.ExceptionHandlers.FirstOrDefault(h => h.HandlerType == ExceptionHandlerType.Finally);
        if (setter == null || setter.Previous.OpCode != OpCodes.Ldsfld ||
            ((FieldReference)setter.Previous.Operand).Name != "mirrorsEnabled" ||
            width == null || width.Next.OpCode != OpCodes.Ldc_I4 || (int)width.Next.Operand != 360 ||
            current == null || recursion == null || draws.Length != 2 || lights == null || enter == null ||
            enter.Previous.OpCode != OpCodes.Ldc_I4_1 || cleanup == null || cleanup.TryEnd != cleanup.HandlerStart)
        {
            errors.Add(Tag + ": unexpected mirror switch, texture size or render path");
            return 0;
        }
        foreach (var method in new[] { start, toggle, create, render, disable })
        {
            Repairs.Cleanup.LongBranches(method.Body);
            changed.Add(method);
        }

        // Replace just the boolean argument of each controller's enabled setter.
        var enabled = VitaRuntimeCall(module, "MirrorEnabled", module.TypeSystem.Boolean,
            surface.FieldType, module.TypeSystem.Boolean);
        ILProcessor il = toggle.Body.GetILProcessor();
        var flag = setter.Previous;
        il.InsertBefore(flag, il.Create(OpCodes.Dup));
        il.InsertBefore(flag, il.Create(OpCodes.Ldfld, surface));
        il.InsertBefore(setter, il.Create(OpCodes.Call, enabled));

        // Some controllers are absent from the manager's serialized list. Filter those
        // before Start clones a material, and prevent LateUpdate recreating the target.
        il = start.Body.GetILProcessor();
        var first = start.Body.Instructions[0];
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(first, il.Create(OpCodes.Ldfld, surface));
        il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_1));
        il.InsertBefore(first, il.Create(OpCodes.Call, enabled));
        il.InsertBefore(first, il.Create(OpCodes.Brtrue, first));
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_0));
        il.InsertBefore(first, il.Create(OpCodes.Callvirt, (MethodReference)setter.Operand));
        il.InsertBefore(first, il.Create(OpCodes.Ret));

        var dimension = VitaRuntimeCall(module, "MirrorDimension", module.TypeSystem.Int32, module.TypeSystem.Int32);
        il = create.Body.GetILProcessor();
        il.InsertAfter(width.Next, il.Create(OpCodes.Call, dimension));
        il.InsertAfter(width, il.Create(OpCodes.Call, dimension));

        il = render.Body.GetILProcessor();
        var resume = current.Next;
        il.InsertBefore(resume, il.Create(OpCodes.Dup));
        il.InsertBefore(resume, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(resume, il.Create(OpCodes.Ldfld, auxiliary));
        il.InsertBefore(resume, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(resume, il.Create(OpCodes.Ldfld, texture));
        il.InsertBefore(resume, il.Create(OpCodes.Call, VitaRuntimeCall(module, "CanRenderMirror",
            module.TypeSystem.Boolean, auxiliary.FieldType, auxiliary.FieldType, texture.FieldType)));
        il.InsertBefore(resume, il.Create(OpCodes.Brtrue, resume));
        il.InsertBefore(resume, il.Create(OpCodes.Pop));
        il.InsertBefore(resume, il.Create(OpCodes.Ret));
        il.InsertAfter(recursion, il.Create(OpCodes.Call, VitaRuntimeCall(module, "MirrorRecursion",
            module.TypeSystem.Boolean, module.TypeSystem.Boolean)));
        var drawMirror = VitaRuntimeCall(module, "DrawMirror", module.TypeSystem.Void,
            auxiliary.FieldType, renderer.FieldType);
        foreach (var draw in draws)
        {
            il.InsertBefore(draw, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(draw, il.Create(OpCodes.Ldfld, renderer));
            draw.OpCode = OpCodes.Call;
            draw.Operand = drawMirror;
        }

        il.InsertAfter(lights, il.Create(OpCodes.Call, VitaRuntimeCall(module, "MirrorLightLimit",
            module.TypeSystem.Int32, module.TypeSystem.Int32)));

        // The stock finally resets recursion and light count. Extend it to restore the
        // original plane position and winding even if the nested render throws.
        var vector = render.Body.Variables.First(v => v.VariableType.FullName == "UnityEngine.Vector3").VariableType;
        var position = new VariableDefinition(vector);
        var inverted = new VariableDefinition(module.TypeSystem.Boolean);
        render.Body.Variables.Add(position);
        render.Body.Variables.Add(inverted);
        var begin = enter.Previous;
        il.InsertBefore(begin, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(begin, il.Create(OpCodes.Ldfld, auxiliary));
        il.InsertBefore(begin, il.Create(OpCodes.Ldloca, position));
        il.InsertBefore(begin, il.Create(OpCodes.Ldloca, inverted));
        il.InsertBefore(begin, il.Create(OpCodes.Call, VitaRuntimeCall(module, "CaptureMirrorState",
            module.TypeSystem.Void, auxiliary.FieldType, new ByReferenceType(vector),
            new ByReferenceType(module.TypeSystem.Boolean))));
        var handler = cleanup.HandlerStart;
        cleanup.HandlerStart = il.Create(OpCodes.Ldarg_0);
        il.InsertBefore(handler, cleanup.HandlerStart);
        il.InsertBefore(handler, il.Create(OpCodes.Ldfld, auxiliary));
        il.InsertBefore(handler, il.Create(OpCodes.Ldloc, position));
        il.InsertBefore(handler, il.Create(OpCodes.Ldloc, inverted));
        il.InsertBefore(handler, il.Create(OpCodes.Call, VitaRuntimeCall(module, "RestoreMirrorState",
            module.TypeSystem.Void, auxiliary.FieldType, vector, module.TypeSystem.Boolean)));
        cleanup.TryEnd = cleanup.HandlerStart;

        il = disable.Body.GetILProcessor();
        first = disable.Body.Instructions[0];
        foreach (var field in new[] { auxiliary, material, texture })
        {
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, field));
        }
        il.InsertBefore(first, il.Create(OpCodes.Call, VitaRuntimeCall(module, "UnbindMirror",
            module.TypeSystem.Void, auxiliary.FieldType, material.FieldType, texture.FieldType)));
        log.Add(Tag + " scoped planar reflections to opaque Vita mirrors at 320x180");
        return 5;
    }

    static int HookVitaControlsAndRebind(
        ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        TypeDefinition om = module.GetType("OptionsMenu");
        TypeDefinition ls = module.GetType("LayoutSwitcher");
        TypeDefinition rm = module.GetType("RebindMenu");
        TypeDefinition vc = module.GetType("VolumeController");
        if (om == null || ls == null || rm == null || vc == null)
        {
            errors.Add(Tag + ": OptionsMenu, LayoutSwitcher, RebindMenu, or VolumeController missing");
            return 0;
        }

        AssemblyNameReference coreRef = module.AssemblyReferences.FirstOrDefault(
            r => string.Equals(r.Name, "UnityEngine.CoreModule", StringComparison.OrdinalIgnoreCase));
        AssemblyNameReference rcRef = module.AssemblyReferences.FirstOrDefault(
            r => string.Equals(r.Name, "Rewired_Core", StringComparison.OrdinalIgnoreCase));
        AssemblyNameReference fpRef = module.AssemblyReferences.FirstOrDefault(
            r => string.Equals(r.Name, "Assembly-CSharp-firstpass", StringComparison.OrdinalIgnoreCase));
        if (coreRef == null || rcRef == null || fpRef == null)
        {
            errors.Add(Tag + ": missing CoreModule, Rewired_Core, or Assembly-CSharp-firstpass reference");
            return 0;
        }

        MethodReference isVita = MakeIsVitaRef(module);
        TypeReference vitaCtrlRef = MakeVitaControlsRef(module);
        TypeReference vitaRtRef = MakeVitaRuntimeRef(module);
        var goRef = new TypeReference("UnityEngine", "GameObject", module, coreRef);
        var compRef = new TypeReference("UnityEngine", "Component", module, coreRef);
        var trRef = new TypeReference("UnityEngine", "Transform", module, coreRef);
        var tmpTextRef = new TypeReference("TMPro", "TMP_Text", module, fpRef);

        MethodReference tmpSetText = FindImportedMethod(module, "TMPro.TMP_Text", "set_text", 1);
        if (tmpSetText == null)
        {
            tmpSetText = new MethodReference("set_text", module.TypeSystem.Void, tmpTextRef) { HasThis = true };
            tmpSetText.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));
        }

        int hits = 0;

        // 1. Direct typed TMPro.TMP_Text.set_text delegate injected into OptionsMenu (zero reflection
        //    on TMPro.TMP_Text under dn2cpp --trim-reflection) and registered before PatchOptionsMenu.
        MethodReference goGetCompType = FindImportedMethod(module, "UnityEngine.GameObject", "GetComponent", 1);
        MethodReference getTypeFromHandle = FindImportedMethod(module, "System.Type", "GetTypeFromHandle", 1);
        if (goGetCompType != null && getTypeFromHandle != null)
        {
            var setTmpMethod = new MethodDefinition(
                "__VitaSetTmpText",
                MethodAttributes.Assembly | MethodAttributes.Static,
                module.TypeSystem.Boolean);
            setTmpMethod.Parameters.Add(new ParameterDefinition("go", ParameterAttributes.None, goRef));
            setTmpMethod.Parameters.Add(new ParameterDefinition("text", ParameterAttributes.None, module.TypeSystem.String));
            var vTmp = new VariableDefinition(tmpTextRef);
            setTmpMethod.Body.Variables.Add(vTmp);
            setTmpMethod.Body.InitLocals = true;
            ILProcessor il = setTmpMethod.Body.GetILProcessor();
            Instruction lblFalse = il.Create(OpCodes.Ldc_I4_0);
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Brfalse, lblFalse));
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Ldtoken, tmpTextRef));
            il.Append(il.Create(OpCodes.Call, getTypeFromHandle));
            il.Append(il.Create(OpCodes.Callvirt, goGetCompType));
            il.Append(il.Create(OpCodes.Isinst, tmpTextRef));
            il.Append(il.Create(OpCodes.Stloc, vTmp));
            il.Append(il.Create(OpCodes.Ldloc, vTmp));
            il.Append(il.Create(OpCodes.Brfalse, lblFalse));
            il.Append(il.Create(OpCodes.Ldloc, vTmp));
            il.Append(il.Create(OpCodes.Ldarg_1));
            il.Append(il.Create(OpCodes.Callvirt, tmpSetText));
            il.Append(il.Create(OpCodes.Ldc_I4_1));
            il.Append(il.Create(OpCodes.Ret));
            il.Append(lblFalse);
            il.Append(il.Create(OpCodes.Ret));
            om.Methods.Add(setTmpMethod);
            changed.Add(setTmpMethod);

            MethodDefinition optEnable = om.Methods.FirstOrDefault(m => m.Name == "OnEnable" && m.HasBody && !m.IsStatic);
            AssemblyNameReference mscorlibRef = module.AssemblyReferences.FirstOrDefault(r => r.Name == "mscorlib");
            if (optEnable != null && mscorlibRef != null)
            {
                var funcOpen = new TypeReference("System", "Func`3", module, mscorlibRef);
                funcOpen.GenericParameters.Add(new GenericParameter("T1", funcOpen));
                funcOpen.GenericParameters.Add(new GenericParameter("T2", funcOpen));
                funcOpen.GenericParameters.Add(new GenericParameter("TResult", funcOpen));
                var funcClosed = new GenericInstanceType(funcOpen);
                funcClosed.GenericArguments.Add(goRef);
                funcClosed.GenericArguments.Add(module.TypeSystem.String);
                funcClosed.GenericArguments.Add(module.TypeSystem.Boolean);
                var funcCtor = new MethodReference(".ctor", module.TypeSystem.Void, funcClosed) { HasThis = true };
                funcCtor.Parameters.Add(new ParameterDefinition(module.TypeSystem.Object));
                funcCtor.Parameters.Add(new ParameterDefinition(module.TypeSystem.IntPtr));
                var setDirectField = new FieldReference("SetTmpTextDirect", funcClosed, vitaCtrlRef);

                Repairs.Cleanup.LongBranches(optEnable.Body);
                Instruction first = optEnable.Body.Instructions[0];
                ILProcessor ilE = optEnable.Body.GetILProcessor();
                ilE.InsertBefore(first, ilE.Create(OpCodes.Call, isVita));
                ilE.InsertBefore(first, ilE.Create(OpCodes.Brfalse, first));
                ilE.InsertBefore(first, ilE.Create(OpCodes.Ldsfld, setDirectField));
                ilE.InsertBefore(first, ilE.Create(OpCodes.Brtrue, first));
                ilE.InsertBefore(first, ilE.Create(OpCodes.Ldnull));
                ilE.InsertBefore(first, ilE.Create(OpCodes.Ldftn, setTmpMethod));
                ilE.InsertBefore(first, ilE.Create(OpCodes.Newobj, funcCtor));
                ilE.InsertBefore(first, ilE.Create(OpCodes.Stsfld, setDirectField));
                changed.Add(optEnable);
                log.Add(Tag + " wired typed OptionsMenu::__VitaSetTmpText delegate for reflection-free TMP labels");
                hits++;
            }
        }

        // 2. Inject direct typed LayoutSwitcher::__VitaApplyJoystickControls(int joystickId, bool allowSavedXml)
        //    using Rewired_Core typed APIs (zero reflection on Rewired_Core).
        var gameplayMapApplied = new FieldDefinition("__vitaGameplayMapApplied",
            FieldAttributes.Assembly | FieldAttributes.Static, module.TypeSystem.Boolean);
        ls.Fields.Add(gameplayMapApplied);
        MethodDefinition applyJoyControls = InjectVitaApplyJoystickControls(module, ls, rcRef, vitaCtrlRef,
            gameplayMapApplied, changed, log, errors);
        if (applyJoyControls != null)
            hits++;

        // 3. LayoutSwitcher::SetupCurrentLayoutOnJoystick(int) postfix -> __VitaApplyJoystickControls(joystickId, true)
        MethodDefinition setupJoy = ls.Methods.FirstOrDefault(
            m => m.Name == "SetupCurrentLayoutOnJoystick" && m.Parameters.Count == 1 && m.HasBody);
        if (setupJoy != null && applyJoyControls != null)
        {
            if (AppendVitaBeforeRet(setupJoy, isVita, il => new[]
                {
                    il.Create(OpCodes.Ldarg_0),
                    il.Create(OpCodes.Ldc_I4_1),
                    il.Create(OpCodes.Call, applyJoyControls),
                }))
            {
                changed.Add(setupJoy);
                log.Add(Tag + " hooked LayoutSwitcher::SetupCurrentLayoutOnJoystick -> Vita saved XML / gameplay defaults");
                hits++;
            }
        }

        // 4. LayoutSwitcher::SwitchLayoutController(int) postfix -> preserve & reapply saved controls.xml
        //    (OptionsMenu::ReapplyControllerLayouts invokes this on reconnect and startup init; only
        //    explicit RebindMenu::setDefaults deletes controls.xml). Falls back to Vita gameplay defaults
        //    when no valid controls.xml is loaded.
        MethodDefinition applyAllJoys = InjectVitaApplyAllJoysticks(module, ls, rcRef, applyJoyControls, changed, errors);
        MethodDefinition switchCtrl = ls.Methods.FirstOrDefault(
            m => m.Name == "SwitchLayoutController" && m.IsStatic && m.HasBody &&
                 m.Parameters.Count == 1 && m.Parameters[0].ParameterType.MetadataType == MetadataType.Int32);
        if (switchCtrl != null && applyAllJoys != null)
        {
            if (AppendVitaBeforeRet(switchCtrl, isVita, il => new[]
                {
                    il.Create(OpCodes.Ldc_I4_1),
                    il.Create(OpCodes.Call, applyAllJoys),
                }))
            {
                changed.Add(switchCtrl);
                log.Add(Tag + " hooked LayoutSwitcher::SwitchLayoutController -> preserve controls.xml / Vita gameplay defaults");
                hits++;
            }
        }

        // A built-in pad can connect before the game's listeners subscribe. The
        // default layout (c == 0) also skips SwitchLayoutController at startup.
        // Fill this gap once after the startup yield, when options and Rewired
        // are ready, without replacing a map already applied by either path.
        var startupMethods = new List<MethodDefinition>();
        AddNestedMoveNextIfFound(startupMethods, module.GetType("StartupInitializer"), "<Start>d__");
        var startup = startupMethods.FirstOrDefault();
        var opening = startup == null ? null : startup.Body.Instructions.FirstOrDefault(i =>
            i.OpCode == OpCodes.Ldstr && (string)i.Operand == "OpeningCard" &&
            i.Next != null && Uses(i.Next, "NewApplication", "LoadLevel"));
        if (opening == null || applyAllJoys == null)
            errors.Add(Tag + ": missing StartupInitializer opening transition or joystick importer");
        else
        {
            Repairs.Cleanup.LongBranches(startup.Body);
            var il = startup.Body.GetILProcessor();
            var ready = new MethodReference("get_isReady", module.TypeSystem.Boolean,
                new TypeReference("Rewired", "ReInput", module, rcRef)) { HasThis = false };
            var nextScene = il.Create(OpCodes.Ldstr, (string)opening.Operand);
            opening.OpCode = OpCodes.Call;
            opening.Operand = isVita;
            Insert(startup, opening.Next,
                il.Create(OpCodes.Brfalse, nextScene),
                il.Create(OpCodes.Ldsfld, gameplayMapApplied),
                il.Create(OpCodes.Brtrue, nextScene),
                il.Create(OpCodes.Call, ready),
                il.Create(OpCodes.Brfalse, nextScene),
                il.Create(OpCodes.Ldc_I4_1),
                il.Create(OpCodes.Call, applyAllJoys),
                nextScene);
            changed.Add(startup);
            log.Add(Tag + " hooked StartupInitializer::Start -> apply initial Vita joystick maps");
            hits++;
        }

        // 5-10. OptionsMenu Controls tab hooks (Rear Deadzone slider on Mouse Aim Sens + Remap Controls on KBLayout).
        FieldDefinition fSenseSel = om.Fields.FirstOrDefault(f => f.Name == "senseSelector");
        FieldDefinition fSenseAmt = om.Fields.FirstOrDefault(f => f.Name == "senseAmount");
        FieldDefinition fUnsaved = om.Fields.FirstOrDefault(f => f.Name == "unsavedChanges");
        FieldDefinition fKbText = om.Fields.FirstOrDefault(f => f.Name == "KBLayoutText");
        FieldDefinition fTabCtrl = om.Fields.FirstOrDefault(f => f.Name == "tabController");
        FieldDefinition fVolume = vc.Fields.FirstOrDefault(f => f.Name == "Volume");
        MethodReference getTransform = FindImportedMethod(module, "UnityEngine.Component", "get_transform", 0);
        if (getTransform == null)
            getTransform = new MethodReference("get_transform", trRef, compRef) { HasThis = true };

        var stepDeadzone = new MethodReference("StepRearDeadzone", module.TypeSystem.Boolean, vitaCtrlRef) { HasThis = false };
        stepDeadzone.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
        var getDzNorm = new MethodReference("GetRearDeadzoneSliderNorm", module.TypeSystem.Single, vitaCtrlRef) { HasThis = false };
        var getDzLabel = new MethodReference("GetRearDeadzoneLabel", module.TypeSystem.String, vitaCtrlRef) { HasThis = false };
        var openRebind = new MethodReference("OpenVitaRebindMenu", module.TypeSystem.Void, vitaCtrlRef) { HasThis = false };
        openRebind.Parameters.Add(new ParameterDefinition(trRef));
        var reloadDz = new MethodReference("ReloadRearDeadzoneFromPrefs", module.TypeSystem.Void, vitaRtRef) { HasThis = false };

        // 5. OptionsMenu::ScrollMouseSense(float) -> step Vita Rear Deadzone cleanly
        MethodDefinition scrollSense = om.Methods.FirstOrDefault(
            m => m.Name == "ScrollMouseSense" && m.Parameters.Count == 1 && m.HasBody && !m.IsStatic);
        if (scrollSense != null && fSenseSel != null && fSenseAmt != null && fUnsaved != null && fVolume != null)
        {
            Repairs.Cleanup.LongBranches(scrollSense.Body);
            Instruction first = scrollSense.Body.Instructions[0];
            ILProcessor il = scrollSense.Body.GetILProcessor();
            Instruction lblDone = il.Create(OpCodes.Ret);
            il.InsertBefore(first, il.Create(OpCodes.Call, isVita));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_1));
            il.InsertBefore(first, il.Create(OpCodes.Call, stepDeadzone));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, lblDone));
            Instruction lblAmt = il.Create(OpCodes.Ldarg_0);
            Instruction lblUnsaved = il.Create(OpCodes.Ldarg_0);
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, fSenseSel));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, lblAmt));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, fSenseSel));
            il.InsertBefore(first, il.Create(OpCodes.Call, getDzNorm));
            il.InsertBefore(first, il.Create(OpCodes.Stfld, fVolume));
            il.InsertBefore(first, lblAmt);
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, fSenseAmt));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, lblUnsaved));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, fSenseAmt));
            il.InsertBefore(first, il.Create(OpCodes.Call, getDzLabel));
            il.InsertBefore(first, il.Create(OpCodes.Callvirt, tmpSetText));
            il.InsertBefore(first, lblUnsaved);
            il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_1));
            il.InsertBefore(first, il.Create(OpCodes.Stfld, fUnsaved));
            il.InsertBefore(first, lblDone);
            changed.Add(scrollSense);
            log.Add(Tag + " hooked OptionsMenu::ScrollMouseSense -> Vita Rear Deadzone stepper");
            hits++;
        }

        // 6. OptionsMenu::SetMouseSense(float) -> sync Rear Deadzone slider/label without modifying PlayerState.sensitivity
        MethodDefinition setSense = om.Methods.FirstOrDefault(
            m => m.Name == "SetMouseSense" && m.Parameters.Count == 1 && m.HasBody && !m.IsStatic);
        if (setSense != null && fSenseSel != null && fSenseAmt != null && fVolume != null)
        {
            Repairs.Cleanup.LongBranches(setSense.Body);
            Instruction first = setSense.Body.Instructions[0];
            ILProcessor il = setSense.Body.GetILProcessor();
            il.InsertBefore(first, il.Create(OpCodes.Call, isVita));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            Instruction lblAmt2 = il.Create(OpCodes.Ldarg_0);
            Instruction lblRet2 = il.Create(OpCodes.Ret);
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, fSenseSel));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, lblAmt2));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, fSenseSel));
            il.InsertBefore(first, il.Create(OpCodes.Call, getDzNorm));
            il.InsertBefore(first, il.Create(OpCodes.Stfld, fVolume));
            il.InsertBefore(first, lblAmt2);
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, fSenseAmt));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, lblRet2));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, fSenseAmt));
            il.InsertBefore(first, il.Create(OpCodes.Call, getDzLabel));
            il.InsertBefore(first, il.Create(OpCodes.Callvirt, tmpSetText));
            il.InsertBefore(first, lblRet2);
            changed.Add(setSense);
            log.Add(Tag + " hooked OptionsMenu::SetMouseSense -> Vita Rear Deadzone display sync");
            hits++;
        }

        // 7-9. OptionsMenu::{NextKBLayout, LastKBLayout, ToggleKBLayout} -> open native MenuOptions/Binds on Vita
        foreach (string kbMethod in new[] { "NextKBLayout", "LastKBLayout", "ToggleKBLayout" })
        {
            MethodDefinition km = om.Methods.FirstOrDefault(
                m => m.Name == kbMethod && m.Parameters.Count == 0 && m.HasBody && !m.IsStatic);
            if (km == null || fTabCtrl == null) continue;
            Repairs.Cleanup.LongBranches(km.Body);
            Instruction first = km.Body.Instructions[0];
            ILProcessor il = km.Body.GetILProcessor();
            il.InsertBefore(first, il.Create(OpCodes.Call, isVita));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            Instruction lblRetKb = il.Create(OpCodes.Ret);
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, fTabCtrl));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, lblRetKb));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, fTabCtrl));
            il.InsertBefore(first, il.Create(OpCodes.Callvirt, getTransform));
            il.InsertBefore(first, il.Create(OpCodes.Call, openRebind));
            il.InsertBefore(first, lblRetKb);
            changed.Add(km);
            log.Add(Tag + " hooked OptionsMenu::" + kbMethod + " -> VitaControls.OpenVitaRebindMenu");
            hits++;
        }

        // 10. OptionsMenu::refreshLabels() postfix -> set KBLayoutText="Customize" and sync Rear Deadzone slider/label
        MethodDefinition refreshLabels = om.Methods.FirstOrDefault(
            m => m.Name == "refreshLabels" && m.Parameters.Count == 0 && m.HasBody && !m.IsStatic);
        if (refreshLabels != null && fKbText != null && fSenseSel != null && fSenseAmt != null && fVolume != null)
        {
            if (AppendVitaBeforeRet(refreshLabels, isVita, il =>
                {
                    Instruction lblS1 = il.Create(OpCodes.Ldarg_0);
                    Instruction lblS2 = il.Create(OpCodes.Ldarg_0);
                    Instruction lblDoneR = il.Create(OpCodes.Nop);
                    return new[]
                    {
                        il.Create(OpCodes.Ldarg_0),
                        il.Create(OpCodes.Ldfld, fKbText),
                        il.Create(OpCodes.Brfalse, lblS1),
                        il.Create(OpCodes.Ldarg_0),
                        il.Create(OpCodes.Ldfld, fKbText),
                        il.Create(OpCodes.Ldstr, "Customize"),
                        il.Create(OpCodes.Callvirt, tmpSetText),
                        lblS1,
                        il.Create(OpCodes.Ldfld, fSenseSel),
                        il.Create(OpCodes.Brfalse, lblS2),
                        il.Create(OpCodes.Ldarg_0),
                        il.Create(OpCodes.Ldfld, fSenseSel),
                        il.Create(OpCodes.Call, getDzNorm),
                        il.Create(OpCodes.Stfld, fVolume),
                        lblS2,
                        il.Create(OpCodes.Ldfld, fSenseAmt),
                        il.Create(OpCodes.Brfalse, lblDoneR),
                        il.Create(OpCodes.Ldarg_0),
                        il.Create(OpCodes.Ldfld, fSenseAmt),
                        il.Create(OpCodes.Call, getDzLabel),
                        il.Create(OpCodes.Callvirt, tmpSetText),
                        lblDoneR,
                    };
                }))
            {
                changed.Add(refreshLabels);
                log.Add(Tag + " hooked OptionsMenu::refreshLabels postfix -> Vita Rear Deadzone & Remap Controls labels");
                hits++;
            }
        }

        // 11. OptionsMenu::OnDisable() postfix -> revert unsaved Rear Deadzone preview on Vita
        MethodDefinition optDisable = om.Methods.FirstOrDefault(
            m => m.Name == "OnDisable" && m.Parameters.Count == 0 && m.HasBody && !m.IsStatic);
        if (optDisable != null)
        {
            if (AppendVitaBeforeRet(optDisable, isVita, il => new[] { il.Create(OpCodes.Call, reloadDz) }))
            {
                changed.Add(optDisable);
                log.Add(Tag + " hooked OptionsMenu::OnDisable postfix -> VitaRuntime.ReloadRearDeadzoneFromPrefs");
                hits++;
            }
        }

        // 12-21. RebindMenu Vita hooks (OnEnable, OnDisable, SaveAllMaps, LoadAllMaps, setDefaults,
        //        OnInputFieldClicked, OnInputMapped, OnStopped, OnIsElementAllowed, RedrawUI labels,
        //        and WaitForSeconds -> WaitForSecondsRealtime in StartListeningDelayed/checkForCancel).
        MethodDefinition saveJoyControls = InjectVitaSaveJoystickControls(module, ls, rcRef, vitaCtrlRef, changed, log, errors);
        hits += HookRebindMenuVita(module, rm, ls, rcRef, coreRef, vitaCtrlRef, vitaRtRef, applyAllJoys, saveJoyControls, switchCtrl, changed, log, errors);

        // Guard unused desktop Rewired.Data.UserDataStore_PlayerPrefs::LoadControllerMap(int, ...) on Vita
        // so Vita never routes into PlayerPrefs / Rewired XML deserialization (uses VitaControls controls.xml).
        TypeDefinition udsTd = module.GetType("Rewired.Data.UserDataStore_PlayerPrefs");
        if (udsTd != null)
        {
            MethodDefinition udsLoad = udsTd.Methods.FirstOrDefault(m =>
                m.Name == "LoadControllerMap" && m.HasBody && m.Parameters.Count == 4 &&
                m.Parameters[0].ParameterType.FullName == "System.Int32");
            if (udsLoad != null)
            {
                Repairs.Cleanup.LongBranches(udsLoad.Body);
                Instruction firstU = udsLoad.Body.Instructions[0];
                ILProcessor ilU = udsLoad.Body.GetILProcessor();
                ilU.InsertBefore(firstU, ilU.Create(OpCodes.Call, isVita));
                ilU.InsertBefore(firstU, ilU.Create(OpCodes.Brfalse, firstU));
                ilU.InsertBefore(firstU, ilU.Create(OpCodes.Ldnull));
                ilU.InsertBefore(firstU, ilU.Create(OpCodes.Ret));
                changed.Add(udsLoad);
                log.Add(Tag + " guarded UserDataStore_PlayerPrefs::LoadControllerMap -> return null on Vita");
            }
        }

        if (hits < 21)
            errors.Add(Tag + ": expected at least 21 Vita controls/rebind hooks, patched " + hits);
        return hits;
    }

    static MethodDefinition InjectVitaApplyJoystickControls(
        ModuleDefinition module, TypeDefinition ls, AssemblyNameReference rcRef, TypeReference vitaCtrlRef,
        FieldDefinition gameplayMapApplied, ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        AssemblyNameReference mscorlibRef = module.AssemblyReferences.FirstOrDefault(r => r.Name == "mscorlib");
        FieldDefinition fLsC = ls.Fields.FirstOrDefault(f => f.Name == "c" && f.IsStatic);
        if (mscorlibRef == null || fLsC == null) { errors.Add(Tag + ": no mscorlib ref or LayoutSwitcher.c"); return null; }

        var reInputRef = new TypeReference("Rewired", "ReInput", module, rcRef);
        var playerHelperRef = new TypeReference("", "PlayerHelper", module, rcRef) { DeclaringType = reInputRef };
        var playerRef = new TypeReference("Rewired", "Player", module, rcRef);
        var ctrlHelperRef = new TypeReference("", "ControllerHelper", module, rcRef) { DeclaringType = playerRef };
        var mapHelperRef = new TypeReference("", "MapHelper", module, rcRef) { DeclaringType = ctrlHelperRef };
        var ctrlMapRef = new TypeReference("Rewired", "ControllerMap", module, rcRef);
        var aemRef = new TypeReference("Rewired", "ActionElementMap", module, rcRef);
        var ctrlTypeRef = new TypeReference("Rewired", "ControllerType", module, rcRef) { IsValueType = true };
        var poleRef = new TypeReference("Rewired", "Pole", module, rcRef) { IsValueType = true };
        var elemTypeRef = new TypeReference("Rewired", "ControllerElementType", module, rcRef) { IsValueType = true };
        var axisRangeRef = new TypeReference("Rewired", "AxisRange", module, rcRef) { IsValueType = true };

        var iListOpen = new TypeReference("System.Collections.Generic", "IList`1", module, mscorlibRef);
        iListOpen.GenericParameters.Add(new GenericParameter("T", iListOpen));
        var iCollOpen = new TypeReference("System.Collections.Generic", "ICollection`1", module, mscorlibRef);
        iCollOpen.GenericParameters.Add(new GenericParameter("T", iCollOpen));

        var iListMap = new GenericInstanceType(iListOpen); iListMap.GenericArguments.Add(ctrlMapRef);
        var iCollMap = new GenericInstanceType(iCollOpen); iCollMap.GenericArguments.Add(ctrlMapRef);
        var iListAem = new GenericInstanceType(iListOpen); iListAem.GenericArguments.Add(aemRef);
        var iCollAem = new GenericInstanceType(iCollOpen); iCollAem.GenericArguments.Add(aemRef);

        var getPlayers = new MethodReference("get_players", playerHelperRef, reInputRef) { HasThis = false };
        var getPlayer = new MethodReference("GetPlayer", playerRef, playerHelperRef) { HasThis = true };
        getPlayer.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        var fControllers = new FieldReference("controllers", ctrlHelperRef, playerRef);
        var fMaps = new FieldReference("maps", mapHelperRef, ctrlHelperRef);

        var getMaps = new MethodReference("GetMaps", iListMap, mapHelperRef) { HasThis = true };
        getMaps.Parameters.Add(new ParameterDefinition(ctrlTypeRef));
        getMaps.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));

        var getCountMap = new MethodReference("get_Count", module.TypeSystem.Int32, iCollMap) { HasThis = true };
        var getItemMap = new MethodReference("get_Item", iListOpen.GenericParameters[0], iListMap) { HasThis = true };
        getItemMap.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));

        var mapGetCat = new MethodReference("get_categoryId", module.TypeSystem.Int32, ctrlMapRef) { HasThis = true };
        var mapGetLay = new MethodReference("get_layoutId", module.TypeSystem.Int32, ctrlMapRef) { HasThis = true };
        var mapClear = new MethodReference("ClearElementMaps", module.TypeSystem.Void, ctrlMapRef) { HasThis = true };

        var getAllMaps = new MethodReference("get_AllMaps", iListAem, ctrlMapRef) { HasThis = true };
        var getCountAem = new MethodReference("get_Count", module.TypeSystem.Int32, iCollAem) { HasThis = true };
        var getItemAem = new MethodReference("get_Item", iListOpen.GenericParameters[0], iListAem) { HasThis = true };
        getItemAem.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));

        var aemId = new MethodReference("get_id", module.TypeSystem.Int32, aemRef) { HasThis = true };
        var aemActId = new MethodReference("get_actionId", module.TypeSystem.Int32, aemRef) { HasThis = true };
        var aemPole = new MethodReference("get_axisContribution", poleRef, aemRef) { HasThis = true };
        var aemElemId = new MethodReference("get_elementIdentifierId", module.TypeSystem.Int32, aemRef) { HasThis = true };
        var aemElemType = new MethodReference("get_elementType", elemTypeRef, aemRef) { HasThis = true };
        var aemAxisRange = new MethodReference("get_axisRange", axisRangeRef, aemRef) { HasThis = true };
        var aemInvert = new MethodReference("get_invert", module.TypeSystem.Boolean, aemRef) { HasThis = true };

        var delElemMap = new MethodReference("DeleteElementMap", module.TypeSystem.Boolean, ctrlMapRef) { HasThis = true };
        delElemMap.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));

        var creElemMap = new MethodReference("CreateElementMap", module.TypeSystem.Boolean, ctrlMapRef) { HasThis = true };
        creElemMap.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        creElemMap.Parameters.Add(new ParameterDefinition(poleRef));
        creElemMap.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        creElemMap.Parameters.Add(new ParameterDefinition(elemTypeRef));
        creElemMap.Parameters.Add(new ParameterDefinition(axisRangeRef));
        creElemMap.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));

        var intArr = new ArrayType(module.TypeSystem.Int32);
        var intArrByRef = new ByReferenceType(intArr);
        var tryLoadMap = new MethodReference("TryLoadVitaMapBindings", module.TypeSystem.Boolean, vitaCtrlRef) { HasThis = false };
        tryLoadMap.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        tryLoadMap.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        for (int pIdx = 0; pIdx < 6; pIdx++)
            tryLoadMap.Parameters.Add(new ParameterDefinition(intArrByRef));

        var planRemovals = new MethodReference("PlanVitaDefaultRemovals", module.TypeSystem.Int32, vitaCtrlRef) { HasThis = false };
        for (int pIdx = 0; pIdx < 4; pIdx++)
            planRemovals.Parameters.Add(new ParameterDefinition(intArr));

        var logApplyFail = new MethodReference("LogBindingApplyFailure", module.TypeSystem.Void, vitaCtrlRef) { HasThis = false };
        logApplyFail.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        logApplyFail.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        logApplyFail.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        logApplyFail.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));

        var m = new MethodDefinition(
            "__VitaApplyJoystickControls",
            MethodAttributes.Assembly | MethodAttributes.Static,
            module.TypeSystem.Void);
        m.Parameters.Add(new ParameterDefinition("joystickId", ParameterAttributes.None, module.TypeSystem.Int32));
        m.Parameters.Add(new ParameterDefinition("allowSavedXml", ParameterAttributes.None, module.TypeSystem.Boolean));
        m.Body.InitLocals = true;

        var vPlayer = new VariableDefinition(playerRef);
        var vMaps = new VariableDefinition(mapHelperRef);
        var vI = new VariableDefinition(module.TypeSystem.Int32);
        var vMapList = new VariableDefinition(iListMap);
        var vMap = new VariableDefinition(ctrlMapRef);
        var vCat = new VariableDefinition(module.TypeSystem.Int32);
        var vLay = new VariableDefinition(module.TypeSystem.Int32);
        var vSActs = new VariableDefinition(intArr);
        var vSPoles = new VariableDefinition(intArr);
        var vSEids = new VariableDefinition(intArr);
        var vSEtypes = new VariableDefinition(intArr);
        var vSRanges = new VariableDefinition(intArr);
        var vSInvs = new VariableDefinition(intArr);
        var vOActs = new VariableDefinition(intArr);
        var vOPoles = new VariableDefinition(intArr);
        var vOEids = new VariableDefinition(intArr);
        var vOEtypes = new VariableDefinition(intArr);
        var vORanges = new VariableDefinition(intArr);
        var vOInvs = new VariableDefinition(intArr);
        var vOCnt = new VariableDefinition(module.TypeSystem.Int32);
        var vCreated = new VariableDefinition(module.TypeSystem.Int32);
        var vFailN = new VariableDefinition(module.TypeSystem.Int32);
        var vAems = new VariableDefinition(iListAem);
        var vCnt = new VariableDefinition(module.TypeSystem.Int32);
        var vK = new VariableDefinition(module.TypeSystem.Int32);
        var vAem = new VariableDefinition(aemRef);
        var vIds = new VariableDefinition(intArr);
        var vActs = new VariableDefinition(intArr);
        var vEids = new VariableDefinition(intArr);
        var vDelIds = new VariableDefinition(intArr);
        var vDelN = new VariableDefinition(module.TypeSystem.Int32);
        foreach (var v in new[] {
            vPlayer, vMaps, vI, vMapList, vMap, vCat, vLay,
            vSActs, vSPoles, vSEids, vSEtypes, vSRanges, vSInvs,
            vOActs, vOPoles, vOEids, vOEtypes, vORanges, vOInvs, vOCnt, vCreated, vFailN,
            vAems, vCnt, vK, vAem,
            vIds, vActs, vEids, vDelIds, vDelN })
            m.Body.Variables.Add(v);

        ILProcessor il = m.Body.GetILProcessor();
        Instruction lblRet = il.Create(OpCodes.Ret);
        Instruction lblMapLoop = il.Create(OpCodes.Nop);
        Instruction lblCheckSaved = il.Create(OpCodes.Nop);
        Instruction lblSnapLoop = il.Create(OpCodes.Nop);
        Instruction lblSnapCheck = il.Create(OpCodes.Nop);
        Instruction lblSnapDone = il.Create(OpCodes.Nop);
        Instruction lblRestoreLoop = il.Create(OpCodes.Nop);
        Instruction lblRestoreCheck = il.Create(OpCodes.Nop);
        Instruction lblRestoreFail = il.Create(OpCodes.Nop);
        Instruction lblRollbackLoop = il.Create(OpCodes.Nop);
        Instruction lblRollbackOk = il.Create(OpCodes.Nop);
        Instruction lblRollbackCheck = il.Create(OpCodes.Nop);
        Instruction lblDefaults = il.Create(OpCodes.Nop);
        Instruction lblMapNext = il.Create(OpCodes.Nop);
        Instruction lblMapCheck = il.Create(OpCodes.Nop);
        Instruction lblFillLoop = il.Create(OpCodes.Nop);
        Instruction lblFillCheck = il.Create(OpCodes.Nop);
        Instruction lblDelLoop = il.Create(OpCodes.Nop);
        Instruction lblDelCheck = il.Create(OpCodes.Nop);
        Instruction lblDelOk = il.Create(OpCodes.Nop);

        // player = ReInput.players.GetPlayer(0); if (player == null) return; maps = player.controllers.maps;
        il.Append(il.Create(OpCodes.Call, getPlayers));
        il.Append(il.Create(OpCodes.Ldc_I4_0));
        il.Append(il.Create(OpCodes.Callvirt, getPlayer));
        il.Append(il.Create(OpCodes.Stloc, vPlayer));
        il.Append(il.Create(OpCodes.Ldloc, vPlayer));
        il.Append(il.Create(OpCodes.Brfalse, lblRet));
        il.Append(il.Create(OpCodes.Ldloc, vPlayer));
        il.Append(il.Create(OpCodes.Ldfld, fControllers));
        il.Append(il.Create(OpCodes.Ldfld, fMaps));
        il.Append(il.Create(OpCodes.Stloc, vMaps));
        il.Append(il.Create(OpCodes.Ldloc, vMaps));
        il.Append(il.Create(OpCodes.Brfalse, lblRet));

        // Iterate loaded ControllerMaps for this joystick; filter gameplay maps by active LayoutSwitcher.c
        // so saved bindings for inactive layouts are NEVER imported onto a newly selected layout.
        il.Append(il.Create(OpCodes.Ldloc, vMaps));
        il.Append(il.Create(OpCodes.Ldc_I4_2)); // ControllerType.Joystick
        il.Append(il.Create(OpCodes.Ldarg_0));
        il.Append(il.Create(OpCodes.Callvirt, getMaps));
        il.Append(il.Create(OpCodes.Stloc, vMapList));
        il.Append(il.Create(OpCodes.Ldloc, vMapList));
        il.Append(il.Create(OpCodes.Brfalse, lblRet));
        il.Append(il.Create(OpCodes.Ldc_I4_0));
        il.Append(il.Create(OpCodes.Stloc, vI));
        il.Append(il.Create(OpCodes.Br, lblMapCheck));

        il.Append(lblMapLoop);
        il.Append(il.Create(OpCodes.Ldloc, vMapList));
        il.Append(il.Create(OpCodes.Ldloc, vI));
        il.Append(il.Create(OpCodes.Callvirt, getItemMap));
        il.Append(il.Create(OpCodes.Stloc, vMap));
        il.Append(il.Create(OpCodes.Ldloc, vMap));
        il.Append(il.Create(OpCodes.Brfalse, lblMapNext));

        il.Append(il.Create(OpCodes.Ldloc, vMap));
        il.Append(il.Create(OpCodes.Callvirt, mapGetCat));
        il.Append(il.Create(OpCodes.Stloc, vCat));
        il.Append(il.Create(OpCodes.Ldloc, vMap));
        il.Append(il.Create(OpCodes.Callvirt, mapGetLay));
        il.Append(il.Create(OpCodes.Stloc, vLay));

        // If allowSavedXml: skip inactive gameplay maps (cat == 0 && lay != LayoutSwitcher.c)
        // and restore saved bindings matching exact (cat, lay) directly via ClearElementMaps + CreateElementMap.
        il.Append(il.Create(OpCodes.Ldarg_1));
        il.Append(il.Create(OpCodes.Brfalse, lblDefaults));
        il.Append(il.Create(OpCodes.Ldloc, vCat));
        il.Append(il.Create(OpCodes.Brtrue, lblCheckSaved));
        il.Append(il.Create(OpCodes.Ldloc, vLay));
        il.Append(il.Create(OpCodes.Ldsfld, fLsC));
        il.Append(il.Create(OpCodes.Bne_Un, lblMapNext));
        il.Append(il.Create(OpCodes.Ldc_I4_1));
        il.Append(il.Create(OpCodes.Stsfld, gameplayMapApplied));

        il.Append(lblCheckSaved);
        il.Append(il.Create(OpCodes.Ldloc, vCat));
        il.Append(il.Create(OpCodes.Ldloc, vLay));
        il.Append(il.Create(OpCodes.Ldloca, vSActs));
        il.Append(il.Create(OpCodes.Ldloca, vSPoles));
        il.Append(il.Create(OpCodes.Ldloca, vSEids));
        il.Append(il.Create(OpCodes.Ldloca, vSEtypes));
        il.Append(il.Create(OpCodes.Ldloca, vSRanges));
        il.Append(il.Create(OpCodes.Ldloca, vSInvs));
        il.Append(il.Create(OpCodes.Call, tryLoadMap));
        il.Append(il.Create(OpCodes.Brfalse, lblDefaults));

        // Snapshot existing map bindings before ClearElementMaps() so any CreateElementMap failure
        // rolls back cleanly to the Vita defaults instead of leaving half-cleared binds.
        il.Append(il.Create(OpCodes.Ldc_I4_0));
        il.Append(il.Create(OpCodes.Stloc, vOCnt));
        il.Append(il.Create(OpCodes.Ldloc, vMap));
        il.Append(il.Create(OpCodes.Callvirt, getAllMaps));
        il.Append(il.Create(OpCodes.Stloc, vAems));
        il.Append(il.Create(OpCodes.Ldloc, vAems));
        il.Append(il.Create(OpCodes.Brfalse, lblSnapDone));
        il.Append(il.Create(OpCodes.Ldloc, vAems));
        il.Append(il.Create(OpCodes.Callvirt, getCountAem));
        il.Append(il.Create(OpCodes.Stloc, vOCnt));
        il.Append(il.Create(OpCodes.Ldloc, vOCnt));
        il.Append(il.Create(OpCodes.Ldc_I4_0));
        il.Append(il.Create(OpCodes.Ble, lblSnapDone));
        foreach (var arrV in new[] { vOActs, vOPoles, vOEids, vOEtypes, vORanges, vOInvs })
        {
            il.Append(il.Create(OpCodes.Ldloc, vOCnt));
            il.Append(il.Create(OpCodes.Newarr, module.TypeSystem.Int32));
            il.Append(il.Create(OpCodes.Stloc, arrV));
        }
        il.Append(il.Create(OpCodes.Ldc_I4_0));
        il.Append(il.Create(OpCodes.Stloc, vK));
        il.Append(il.Create(OpCodes.Br, lblSnapCheck));
        il.Append(lblSnapLoop);
        il.Append(il.Create(OpCodes.Ldloc, vAems));
        il.Append(il.Create(OpCodes.Ldloc, vK));
        il.Append(il.Create(OpCodes.Callvirt, getItemAem));
        il.Append(il.Create(OpCodes.Stloc, vAem));
        foreach (var pair in new[] {
            new KeyValuePair<VariableDefinition, MethodReference>(vOActs, aemActId),
            new KeyValuePair<VariableDefinition, MethodReference>(vOPoles, aemPole),
            new KeyValuePair<VariableDefinition, MethodReference>(vOEids, aemElemId),
            new KeyValuePair<VariableDefinition, MethodReference>(vOEtypes, aemElemType),
            new KeyValuePair<VariableDefinition, MethodReference>(vORanges, aemAxisRange),
            new KeyValuePair<VariableDefinition, MethodReference>(vOInvs, aemInvert),
        })
        {
            il.Append(il.Create(OpCodes.Ldloc, pair.Key));
            il.Append(il.Create(OpCodes.Ldloc, vK));
            il.Append(il.Create(OpCodes.Ldloc, vAem));
            il.Append(il.Create(OpCodes.Callvirt, pair.Value));
            il.Append(il.Create(OpCodes.Stelem_I4));
        }
        il.Append(il.Create(OpCodes.Ldloc, vK));
        il.Append(il.Create(OpCodes.Ldc_I4_1));
        il.Append(il.Create(OpCodes.Add));
        il.Append(il.Create(OpCodes.Stloc, vK));
        il.Append(lblSnapCheck);
        il.Append(il.Create(OpCodes.Ldloc, vK));
        il.Append(il.Create(OpCodes.Ldloc, vOCnt));
        il.Append(il.Create(OpCodes.Blt, lblSnapLoop));
        il.Append(lblSnapDone);

        // Zero-Rewind typed restore for this exact (cat, lay) map, verifying EVERY CreateElementMap return.
        il.Append(il.Create(OpCodes.Ldloc, vMap));
        il.Append(il.Create(OpCodes.Callvirt, mapClear));
        il.Append(il.Create(OpCodes.Ldc_I4_0));
        il.Append(il.Create(OpCodes.Stloc, vCreated));
        il.Append(il.Create(OpCodes.Ldc_I4_0));
        il.Append(il.Create(OpCodes.Stloc, vK));
        il.Append(il.Create(OpCodes.Br, lblRestoreCheck));
        il.Append(lblRestoreLoop);
        il.Append(il.Create(OpCodes.Ldloc, vMap));
        il.Append(il.Create(OpCodes.Ldloc, vSActs));
        il.Append(il.Create(OpCodes.Ldloc, vK));
        il.Append(il.Create(OpCodes.Ldelem_I4));
        il.Append(il.Create(OpCodes.Ldloc, vSPoles));
        il.Append(il.Create(OpCodes.Ldloc, vK));
        il.Append(il.Create(OpCodes.Ldelem_I4));
        il.Append(il.Create(OpCodes.Ldloc, vSEids));
        il.Append(il.Create(OpCodes.Ldloc, vK));
        il.Append(il.Create(OpCodes.Ldelem_I4));
        il.Append(il.Create(OpCodes.Ldloc, vSEtypes));
        il.Append(il.Create(OpCodes.Ldloc, vK));
        il.Append(il.Create(OpCodes.Ldelem_I4));
        il.Append(il.Create(OpCodes.Ldloc, vSRanges));
        il.Append(il.Create(OpCodes.Ldloc, vK));
        il.Append(il.Create(OpCodes.Ldelem_I4));
        il.Append(il.Create(OpCodes.Ldloc, vSInvs));
        il.Append(il.Create(OpCodes.Ldloc, vK));
        il.Append(il.Create(OpCodes.Ldelem_I4));
        il.Append(il.Create(OpCodes.Ldc_I4_0));
        il.Append(il.Create(OpCodes.Cgt_Un));
        il.Append(il.Create(OpCodes.Callvirt, creElemMap));
        il.Append(il.Create(OpCodes.Brfalse, lblRestoreFail));
        il.Append(il.Create(OpCodes.Ldloc, vCreated));
        il.Append(il.Create(OpCodes.Ldc_I4_1));
        il.Append(il.Create(OpCodes.Add));
        il.Append(il.Create(OpCodes.Stloc, vCreated));
        il.Append(il.Create(OpCodes.Ldloc, vK));
        il.Append(il.Create(OpCodes.Ldc_I4_1));
        il.Append(il.Create(OpCodes.Add));
        il.Append(il.Create(OpCodes.Stloc, vK));
        il.Append(lblRestoreCheck);
        il.Append(il.Create(OpCodes.Ldloc, vK));
        il.Append(il.Create(OpCodes.Ldloc, vSActs));
        il.Append(il.Create(OpCodes.Ldlen));
        il.Append(il.Create(OpCodes.Conv_I4));
        il.Append(il.Create(OpCodes.Blt, lblRestoreLoop));
        il.Append(il.Create(OpCodes.Ldloc, vCreated));
        il.Append(il.Create(OpCodes.Ldc_I4_0));
        il.Append(il.Create(OpCodes.Ble, lblRestoreFail));
        il.Append(il.Create(OpCodes.Br, lblMapNext));

        // Failure recovery: clear half-populated map, roll back original snapshot (counting/logging any
        // CreateElementMap failures without aborting remaining bindings), and fall through to the Vita defaults.
        il.Append(lblRestoreFail);
        il.Append(il.Create(OpCodes.Ldloc, vMap));
        il.Append(il.Create(OpCodes.Callvirt, mapClear));
        il.Append(il.Create(OpCodes.Ldloc, vOCnt));
        il.Append(il.Create(OpCodes.Ldc_I4_0));
        il.Append(il.Create(OpCodes.Ble, lblDefaults));
        il.Append(il.Create(OpCodes.Ldc_I4_0));
        il.Append(il.Create(OpCodes.Stloc, vFailN));
        il.Append(il.Create(OpCodes.Ldc_I4_0));
        il.Append(il.Create(OpCodes.Stloc, vK));
        il.Append(il.Create(OpCodes.Br, lblRollbackCheck));
        il.Append(lblRollbackLoop);
        il.Append(il.Create(OpCodes.Ldloc, vMap));
        il.Append(il.Create(OpCodes.Ldloc, vOActs));
        il.Append(il.Create(OpCodes.Ldloc, vK));
        il.Append(il.Create(OpCodes.Ldelem_I4));
        il.Append(il.Create(OpCodes.Ldloc, vOPoles));
        il.Append(il.Create(OpCodes.Ldloc, vK));
        il.Append(il.Create(OpCodes.Ldelem_I4));
        il.Append(il.Create(OpCodes.Ldloc, vOEids));
        il.Append(il.Create(OpCodes.Ldloc, vK));
        il.Append(il.Create(OpCodes.Ldelem_I4));
        il.Append(il.Create(OpCodes.Ldloc, vOEtypes));
        il.Append(il.Create(OpCodes.Ldloc, vK));
        il.Append(il.Create(OpCodes.Ldelem_I4));
        il.Append(il.Create(OpCodes.Ldloc, vORanges));
        il.Append(il.Create(OpCodes.Ldloc, vK));
        il.Append(il.Create(OpCodes.Ldelem_I4));
        il.Append(il.Create(OpCodes.Ldloc, vOInvs));
        il.Append(il.Create(OpCodes.Ldloc, vK));
        il.Append(il.Create(OpCodes.Ldelem_I4));
        il.Append(il.Create(OpCodes.Ldc_I4_0));
        il.Append(il.Create(OpCodes.Cgt_Un));
        il.Append(il.Create(OpCodes.Callvirt, creElemMap));
        il.Append(il.Create(OpCodes.Brtrue, lblRollbackOk));
        il.Append(il.Create(OpCodes.Ldloc, vFailN));
        il.Append(il.Create(OpCodes.Ldc_I4_1));
        il.Append(il.Create(OpCodes.Add));
        il.Append(il.Create(OpCodes.Stloc, vFailN));
        il.Append(lblRollbackOk);
        il.Append(il.Create(OpCodes.Ldloc, vK));
        il.Append(il.Create(OpCodes.Ldc_I4_1));
        il.Append(il.Create(OpCodes.Add));
        il.Append(il.Create(OpCodes.Stloc, vK));
        il.Append(lblRollbackCheck);
        il.Append(il.Create(OpCodes.Ldloc, vK));
        il.Append(il.Create(OpCodes.Ldloc, vOCnt));
        il.Append(il.Create(OpCodes.Blt, lblRollbackLoop));
        il.Append(il.Create(OpCodes.Ldloc, vFailN));
        il.Append(il.Create(OpCodes.Ldc_I4_0));
        il.Append(il.Create(OpCodes.Ble, lblDefaults));
        il.Append(il.Create(OpCodes.Ldloc, vCat));
        il.Append(il.Create(OpCodes.Ldloc, vLay));
        il.Append(il.Create(OpCodes.Ldloc, vFailN));
        il.Append(il.Create(OpCodes.Ldc_I4_1));
        il.Append(il.Create(OpCodes.Call, logApplyFail));

        // Fallback: no saved map for this (cat, lay) (or explicit reset) -> remove redundant secondary bindings on gameplay maps.
        il.Append(lblDefaults);
        il.Append(il.Create(OpCodes.Ldloc, vCat));
        il.Append(il.Create(OpCodes.Brtrue, lblMapNext));
        il.Append(il.Create(OpCodes.Ldloc, vMap));
        il.Append(il.Create(OpCodes.Callvirt, getAllMaps));
        il.Append(il.Create(OpCodes.Stloc, vAems));
        il.Append(il.Create(OpCodes.Ldloc, vAems));
        il.Append(il.Create(OpCodes.Brfalse, lblMapNext));
        il.Append(il.Create(OpCodes.Ldloc, vAems));
        il.Append(il.Create(OpCodes.Callvirt, getCountAem));
        il.Append(il.Create(OpCodes.Stloc, vCnt));
        il.Append(il.Create(OpCodes.Ldloc, vCnt));
        il.Append(il.Create(OpCodes.Ldc_I4_0));
        il.Append(il.Create(OpCodes.Ble, lblMapNext));

        // Keep the live Rewired entries, including the original trigger metadata.
        foreach (var arrV in new[] { vIds, vActs, vEids, vDelIds })
        {
            il.Append(il.Create(OpCodes.Ldloc, vCnt));
            il.Append(il.Create(OpCodes.Newarr, module.TypeSystem.Int32));
            il.Append(il.Create(OpCodes.Stloc, arrV));
        }

        // Fill input arrays from aems[0..cnt-1].
        il.Append(il.Create(OpCodes.Ldc_I4_0));
        il.Append(il.Create(OpCodes.Stloc, vK));
        il.Append(il.Create(OpCodes.Br, lblFillCheck));
        il.Append(lblFillLoop);
        il.Append(il.Create(OpCodes.Ldloc, vAems));
        il.Append(il.Create(OpCodes.Ldloc, vK));
        il.Append(il.Create(OpCodes.Callvirt, getItemAem));
        il.Append(il.Create(OpCodes.Stloc, vAem));
        foreach (var pair in new[] {
            new KeyValuePair<VariableDefinition, MethodReference>(vIds, aemId),
            new KeyValuePair<VariableDefinition, MethodReference>(vActs, aemActId),
            new KeyValuePair<VariableDefinition, MethodReference>(vEids, aemElemId),
        })
        {
            il.Append(il.Create(OpCodes.Ldloc, pair.Key));
            il.Append(il.Create(OpCodes.Ldloc, vK));
            il.Append(il.Create(OpCodes.Ldloc, vAem));
            il.Append(il.Create(OpCodes.Callvirt, pair.Value));
            il.Append(il.Create(OpCodes.Stelem_I4));
        }
        il.Append(il.Create(OpCodes.Ldloc, vK));
        il.Append(il.Create(OpCodes.Ldc_I4_1));
        il.Append(il.Create(OpCodes.Add));
        il.Append(il.Create(OpCodes.Stloc, vK));
        il.Append(lblFillCheck);
        il.Append(il.Create(OpCodes.Ldloc, vK));
        il.Append(il.Create(OpCodes.Ldloc, vCnt));
        il.Append(il.Create(OpCodes.Blt, lblFillLoop));

        foreach (var argV in new[] { vIds, vActs, vEids, vDelIds })
            il.Append(il.Create(OpCodes.Ldloc, argV));
        il.Append(il.Create(OpCodes.Call, planRemovals));
        il.Append(il.Create(OpCodes.Stloc, vDelN));
        il.Append(il.Create(OpCodes.Ldc_I4_0));
        il.Append(il.Create(OpCodes.Stloc, vFailN));

        // Delete loop
        il.Append(il.Create(OpCodes.Ldc_I4_0));
        il.Append(il.Create(OpCodes.Stloc, vK));
        il.Append(il.Create(OpCodes.Br, lblDelCheck));
        il.Append(lblDelLoop);
        il.Append(il.Create(OpCodes.Ldloc, vMap));
        il.Append(il.Create(OpCodes.Ldloc, vDelIds));
        il.Append(il.Create(OpCodes.Ldloc, vK));
        il.Append(il.Create(OpCodes.Ldelem_I4));
        il.Append(il.Create(OpCodes.Callvirt, delElemMap));
        il.Append(il.Create(OpCodes.Brtrue, lblDelOk));
        il.Append(il.Create(OpCodes.Ldloc, vFailN));
        il.Append(il.Create(OpCodes.Ldc_I4_1));
        il.Append(il.Create(OpCodes.Add));
        il.Append(il.Create(OpCodes.Stloc, vFailN));
        il.Append(lblDelOk);
        il.Append(il.Create(OpCodes.Ldloc, vK));
        il.Append(il.Create(OpCodes.Ldc_I4_1));
        il.Append(il.Create(OpCodes.Add));
        il.Append(il.Create(OpCodes.Stloc, vK));
        il.Append(lblDelCheck);
        il.Append(il.Create(OpCodes.Ldloc, vK));
        il.Append(il.Create(OpCodes.Ldloc, vDelN));
        il.Append(il.Create(OpCodes.Blt, lblDelLoop));
        il.Append(il.Create(OpCodes.Ldloc, vFailN));
        il.Append(il.Create(OpCodes.Ldc_I4_0));
        il.Append(il.Create(OpCodes.Ble, lblMapNext));
        il.Append(il.Create(OpCodes.Ldloc, vCat));
        il.Append(il.Create(OpCodes.Ldloc, vLay));
        il.Append(il.Create(OpCodes.Ldloc, vFailN));
        il.Append(il.Create(OpCodes.Ldc_I4_0));
        il.Append(il.Create(OpCodes.Call, logApplyFail));

        il.Append(lblMapNext);
        il.Append(il.Create(OpCodes.Ldloc, vI));
        il.Append(il.Create(OpCodes.Ldc_I4_1));
        il.Append(il.Create(OpCodes.Add));
        il.Append(il.Create(OpCodes.Stloc, vI));
        il.Append(lblMapCheck);
        il.Append(il.Create(OpCodes.Ldloc, vI));
        il.Append(il.Create(OpCodes.Ldloc, vMapList));
        il.Append(il.Create(OpCodes.Callvirt, getCountMap));
        il.Append(il.Create(OpCodes.Blt, lblMapLoop));

        il.Append(lblRet);
        ls.Methods.Add(m);
        changed.Add(m);
        log.Add(Tag + " injected typed LayoutSwitcher::__VitaApplyJoystickControls (zero reflection)");
        return m;
    }

    static MethodDefinition InjectVitaApplyAllJoysticks(
        ModuleDefinition module, TypeDefinition ls, AssemblyNameReference rcRef,
        MethodDefinition applyJoyControls, ISet<MethodDefinition> changed, List<string> errors)
    {
        AssemblyNameReference mscorlibRef = module.AssemblyReferences.FirstOrDefault(r => r.Name == "mscorlib");
        if (mscorlibRef == null || applyJoyControls == null) return null;

        var reInputRef = new TypeReference("Rewired", "ReInput", module, rcRef);
        var playerHelperRef = new TypeReference("", "PlayerHelper", module, rcRef) { DeclaringType = reInputRef };
        var playerRef = new TypeReference("Rewired", "Player", module, rcRef);
        var ctrlHelperRef = new TypeReference("", "ControllerHelper", module, rcRef) { DeclaringType = playerRef };
        var joyRef = new TypeReference("Rewired", "Joystick", module, rcRef);
        var ctrlBaseRef = new TypeReference("Rewired", "Controller", module, rcRef);

        var iListOpen = new TypeReference("System.Collections.Generic", "IList`1", module, mscorlibRef);
        iListOpen.GenericParameters.Add(new GenericParameter("T", iListOpen));
        var iCollOpen = new TypeReference("System.Collections.Generic", "ICollection`1", module, mscorlibRef);
        iCollOpen.GenericParameters.Add(new GenericParameter("T", iCollOpen));
        var iListJoy = new GenericInstanceType(iListOpen); iListJoy.GenericArguments.Add(joyRef);
        var iCollJoy = new GenericInstanceType(iCollOpen); iCollJoy.GenericArguments.Add(joyRef);

        var getPlayers = new MethodReference("get_players", playerHelperRef, reInputRef) { HasThis = false };
        var getPlayer = new MethodReference("GetPlayer", playerRef, playerHelperRef) { HasThis = true };
        getPlayer.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        var fControllers = new FieldReference("controllers", ctrlHelperRef, playerRef);
        var getJoys = new MethodReference("get_Joysticks", iListJoy, ctrlHelperRef) { HasThis = true };
        var getCount = new MethodReference("get_Count", module.TypeSystem.Int32, iCollJoy) { HasThis = true };
        var getItem = new MethodReference("get_Item", iListOpen.GenericParameters[0], iListJoy) { HasThis = true };
        getItem.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        var fCtrlId = new FieldReference("id", module.TypeSystem.Int32, ctrlBaseRef);

        var m = new MethodDefinition(
            "__VitaApplyAllJoysticks",
            MethodAttributes.Assembly | MethodAttributes.Static,
            module.TypeSystem.Void);
        m.Parameters.Add(new ParameterDefinition("allowSavedXml", ParameterAttributes.None, module.TypeSystem.Boolean));
        m.Body.InitLocals = true;
        var vPlayer = new VariableDefinition(playerRef);
        var vJoys = new VariableDefinition(iListJoy);
        var vI = new VariableDefinition(module.TypeSystem.Int32);
        var vJoy = new VariableDefinition(joyRef);
        m.Body.Variables.Add(vPlayer);
        m.Body.Variables.Add(vJoys);
        m.Body.Variables.Add(vI);
        m.Body.Variables.Add(vJoy);

        ILProcessor il = m.Body.GetILProcessor();
        Instruction lblRet = il.Create(OpCodes.Ret);
        Instruction lblLoop = il.Create(OpCodes.Nop);
        Instruction lblNext = il.Create(OpCodes.Nop);
        Instruction lblCheck = il.Create(OpCodes.Nop);

        il.Append(il.Create(OpCodes.Call, getPlayers));
        il.Append(il.Create(OpCodes.Ldc_I4_0));
        il.Append(il.Create(OpCodes.Callvirt, getPlayer));
        il.Append(il.Create(OpCodes.Stloc, vPlayer));
        il.Append(il.Create(OpCodes.Ldloc, vPlayer));
        il.Append(il.Create(OpCodes.Brfalse, lblRet));
        il.Append(il.Create(OpCodes.Ldloc, vPlayer));
        il.Append(il.Create(OpCodes.Ldfld, fControllers));
        il.Append(il.Create(OpCodes.Callvirt, getJoys));
        il.Append(il.Create(OpCodes.Stloc, vJoys));
        il.Append(il.Create(OpCodes.Ldloc, vJoys));
        il.Append(il.Create(OpCodes.Brfalse, lblRet));
        il.Append(il.Create(OpCodes.Ldc_I4_0));
        il.Append(il.Create(OpCodes.Stloc, vI));
        il.Append(il.Create(OpCodes.Br, lblCheck));
        il.Append(lblLoop);
        il.Append(il.Create(OpCodes.Ldloc, vJoys));
        il.Append(il.Create(OpCodes.Ldloc, vI));
        il.Append(il.Create(OpCodes.Callvirt, getItem));
        il.Append(il.Create(OpCodes.Stloc, vJoy));
        il.Append(il.Create(OpCodes.Ldloc, vJoy));
        il.Append(il.Create(OpCodes.Brfalse, lblNext));
        il.Append(il.Create(OpCodes.Ldloc, vJoy));
        il.Append(il.Create(OpCodes.Ldfld, fCtrlId));
        il.Append(il.Create(OpCodes.Ldarg_0));
        il.Append(il.Create(OpCodes.Call, applyJoyControls));
        il.Append(lblNext);
        il.Append(il.Create(OpCodes.Ldloc, vI));
        il.Append(il.Create(OpCodes.Ldc_I4_1));
        il.Append(il.Create(OpCodes.Add));
        il.Append(il.Create(OpCodes.Stloc, vI));
        il.Append(lblCheck);
        il.Append(il.Create(OpCodes.Ldloc, vI));
        il.Append(il.Create(OpCodes.Ldloc, vJoys));
        il.Append(il.Create(OpCodes.Callvirt, getCount));
        il.Append(il.Create(OpCodes.Blt, lblLoop));
        il.Append(lblRet);
        ls.Methods.Add(m);
        changed.Add(m);
        return m;
    }

    static MethodDefinition InjectVitaSaveJoystickControls(
        ModuleDefinition module, TypeDefinition ls, AssemblyNameReference rcRef, TypeReference vitaCtrlRef,
        ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        AssemblyNameReference mscorlibRef = module.AssemblyReferences.FirstOrDefault(r => r.Name == "mscorlib");
        FieldDefinition fLsC = ls.Fields.FirstOrDefault(f => f.Name == "c" && f.IsStatic);
        if (mscorlibRef == null || fLsC == null) { errors.Add(Tag + ": no mscorlib ref or LayoutSwitcher.c for save"); return null; }

        var reInputRef = new TypeReference("Rewired", "ReInput", module, rcRef);
        var playerHelperRef = new TypeReference("", "PlayerHelper", module, rcRef) { DeclaringType = reInputRef };
        var playerRef = new TypeReference("Rewired", "Player", module, rcRef);
        var ctrlHelperRef = new TypeReference("", "ControllerHelper", module, rcRef) { DeclaringType = playerRef };
        var mapHelperRef = new TypeReference("", "MapHelper", module, rcRef) { DeclaringType = ctrlHelperRef };
        var joyRef = new TypeReference("Rewired", "Joystick", module, rcRef);
        var ctrlBaseRef = new TypeReference("Rewired", "Controller", module, rcRef);
        var ctrlMapRef = new TypeReference("Rewired", "ControllerMap", module, rcRef);
        var aemRef = new TypeReference("Rewired", "ActionElementMap", module, rcRef);
        var ctrlTypeRef = new TypeReference("Rewired", "ControllerType", module, rcRef) { IsValueType = true };
        var poleRef = new TypeReference("Rewired", "Pole", module, rcRef) { IsValueType = true };
        var elemTypeRef = new TypeReference("Rewired", "ControllerElementType", module, rcRef) { IsValueType = true };
        var axisRangeRef = new TypeReference("Rewired", "AxisRange", module, rcRef) { IsValueType = true };

        var iListOpen = new TypeReference("System.Collections.Generic", "IList`1", module, mscorlibRef);
        iListOpen.GenericParameters.Add(new GenericParameter("T", iListOpen));
        var iCollOpen = new TypeReference("System.Collections.Generic", "ICollection`1", module, mscorlibRef);
        iCollOpen.GenericParameters.Add(new GenericParameter("T", iCollOpen));

        var iListJoy = new GenericInstanceType(iListOpen); iListJoy.GenericArguments.Add(joyRef);
        var iCollJoy = new GenericInstanceType(iCollOpen); iCollJoy.GenericArguments.Add(joyRef);
        var iListMap = new GenericInstanceType(iListOpen); iListMap.GenericArguments.Add(ctrlMapRef);
        var iCollMap = new GenericInstanceType(iCollOpen); iCollMap.GenericArguments.Add(ctrlMapRef);
        var iListAem = new GenericInstanceType(iListOpen); iListAem.GenericArguments.Add(aemRef);
        var iCollAem = new GenericInstanceType(iCollOpen); iCollAem.GenericArguments.Add(aemRef);

        var getIsReady = new MethodReference("get_isReady", module.TypeSystem.Boolean, reInputRef) { HasThis = false };
        var getPlayers = new MethodReference("get_players", playerHelperRef, reInputRef) { HasThis = false };
        var getPlayer = new MethodReference("GetPlayer", playerRef, playerHelperRef) { HasThis = true };
        getPlayer.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        var fControllers = new FieldReference("controllers", ctrlHelperRef, playerRef);
        var fMaps = new FieldReference("maps", mapHelperRef, ctrlHelperRef);
        var getJoys = new MethodReference("get_Joysticks", iListJoy, ctrlHelperRef) { HasThis = true };
        var getCountJoy = new MethodReference("get_Count", module.TypeSystem.Int32, iCollJoy) { HasThis = true };
        var getItemJoy = new MethodReference("get_Item", iListOpen.GenericParameters[0], iListJoy) { HasThis = true };
        getItemJoy.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        var fCtrlId = new FieldReference("id", module.TypeSystem.Int32, ctrlBaseRef);

        var getMaps = new MethodReference("GetMaps", iListMap, mapHelperRef) { HasThis = true };
        getMaps.Parameters.Add(new ParameterDefinition(ctrlTypeRef));
        getMaps.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        var getCountMap = new MethodReference("get_Count", module.TypeSystem.Int32, iCollMap) { HasThis = true };
        var getItemMap = new MethodReference("get_Item", iListOpen.GenericParameters[0], iListMap) { HasThis = true };
        getItemMap.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        var mapGetCat = new MethodReference("get_categoryId", module.TypeSystem.Int32, ctrlMapRef) { HasThis = true };
        var mapGetLay = new MethodReference("get_layoutId", module.TypeSystem.Int32, ctrlMapRef) { HasThis = true };
        var getAllMaps = new MethodReference("get_AllMaps", iListAem, ctrlMapRef) { HasThis = true };
        var getCountAem = new MethodReference("get_Count", module.TypeSystem.Int32, iCollAem) { HasThis = true };
        var getItemAem = new MethodReference("get_Item", iListOpen.GenericParameters[0], iListAem) { HasThis = true };
        getItemAem.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));

        var aemActId = new MethodReference("get_actionId", module.TypeSystem.Int32, aemRef) { HasThis = true };
        var aemPole = new MethodReference("get_axisContribution", poleRef, aemRef) { HasThis = true };
        var aemElemId = new MethodReference("get_elementIdentifierId", module.TypeSystem.Int32, aemRef) { HasThis = true };
        var aemElemType = new MethodReference("get_elementType", elemTypeRef, aemRef) { HasThis = true };
        var aemAxisRange = new MethodReference("get_axisRange", axisRangeRef, aemRef) { HasThis = true };
        var aemInvert = new MethodReference("get_invert", module.TypeSystem.Boolean, aemRef) { HasThis = true };

        var intArr = new ArrayType(module.TypeSystem.Int32);
        var beginSave = new MethodReference("BeginVitaControlsSave", module.TypeSystem.Void, vitaCtrlRef) { HasThis = false };
        var stageMap = new MethodReference("StageVitaMapBindings", module.TypeSystem.Void, vitaCtrlRef) { HasThis = false };
        stageMap.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        stageMap.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        for (int pIdx = 0; pIdx < 6; pIdx++)
            stageMap.Parameters.Add(new ParameterDefinition(intArr));
        var commitSave = new MethodReference("CommitVitaControlsSave", module.TypeSystem.Void, vitaCtrlRef) { HasThis = false };

        var m = new MethodDefinition(
            "__VitaSaveJoystickControls",
            MethodAttributes.Assembly | MethodAttributes.Static,
            module.TypeSystem.Void);
        m.Body.InitLocals = true;

        var vPlayer = new VariableDefinition(playerRef);
        var vCh = new VariableDefinition(ctrlHelperRef);
        var vJoys = new VariableDefinition(iListJoy);
        var vJ = new VariableDefinition(module.TypeSystem.Int32);
        var vJoy = new VariableDefinition(joyRef);
        var vMaps = new VariableDefinition(iListMap);
        var vI = new VariableDefinition(module.TypeSystem.Int32);
        var vMap = new VariableDefinition(ctrlMapRef);
        var vCat = new VariableDefinition(module.TypeSystem.Int32);
        var vLay = new VariableDefinition(module.TypeSystem.Int32);
        var vAems = new VariableDefinition(iListAem);
        var vCnt = new VariableDefinition(module.TypeSystem.Int32);
        var vK = new VariableDefinition(module.TypeSystem.Int32);
        var vAem = new VariableDefinition(aemRef);
        var vActs = new VariableDefinition(intArr);
        var vPoles = new VariableDefinition(intArr);
        var vEids = new VariableDefinition(intArr);
        var vEtypes = new VariableDefinition(intArr);
        var vRanges = new VariableDefinition(intArr);
        var vInvs = new VariableDefinition(intArr);
        foreach (var v in new[] {
            vPlayer, vCh, vJoys, vJ, vJoy, vMaps, vI, vMap, vCat, vLay, vAems, vCnt, vK, vAem,
            vActs, vPoles, vEids, vEtypes, vRanges, vInvs })
            m.Body.Variables.Add(v);

        ILProcessor il = m.Body.GetILProcessor();
        Instruction lblRet = il.Create(OpCodes.Ret);
        Instruction lblJoyLoop = il.Create(OpCodes.Nop);
        Instruction lblJoyNext = il.Create(OpCodes.Nop);
        Instruction lblJoyCheck = il.Create(OpCodes.Nop);
        Instruction lblMapLoop = il.Create(OpCodes.Nop);
        Instruction lblStageMap = il.Create(OpCodes.Nop);
        Instruction lblMapNext = il.Create(OpCodes.Nop);
        Instruction lblMapCheck = il.Create(OpCodes.Nop);
        Instruction lblFillLoop = il.Create(OpCodes.Nop);
        Instruction lblFillCheck = il.Create(OpCodes.Nop);

        il.Append(il.Create(OpCodes.Call, getIsReady));
        il.Append(il.Create(OpCodes.Brfalse, lblRet));
        il.Append(il.Create(OpCodes.Call, getPlayers));
        il.Append(il.Create(OpCodes.Ldc_I4_0));
        il.Append(il.Create(OpCodes.Callvirt, getPlayer));
        il.Append(il.Create(OpCodes.Stloc, vPlayer));
        il.Append(il.Create(OpCodes.Ldloc, vPlayer));
        il.Append(il.Create(OpCodes.Brfalse, lblRet));
        il.Append(il.Create(OpCodes.Ldloc, vPlayer));
        il.Append(il.Create(OpCodes.Ldfld, fControllers));
        il.Append(il.Create(OpCodes.Stloc, vCh));
        il.Append(il.Create(OpCodes.Ldloc, vCh));
        il.Append(il.Create(OpCodes.Brfalse, lblRet));
        il.Append(il.Create(OpCodes.Ldloc, vCh));
        il.Append(il.Create(OpCodes.Callvirt, getJoys));
        il.Append(il.Create(OpCodes.Stloc, vJoys));
        il.Append(il.Create(OpCodes.Ldloc, vJoys));
        il.Append(il.Create(OpCodes.Brfalse, lblRet));
        il.Append(il.Create(OpCodes.Ldloc, vJoys));
        il.Append(il.Create(OpCodes.Callvirt, getCountJoy));
        il.Append(il.Create(OpCodes.Ldc_I4_0));
        il.Append(il.Create(OpCodes.Ble, lblRet));

        il.Append(il.Create(OpCodes.Call, beginSave));
        il.Append(il.Create(OpCodes.Ldc_I4_0));
        il.Append(il.Create(OpCodes.Stloc, vJ));
        il.Append(il.Create(OpCodes.Br, lblJoyCheck));

        il.Append(lblJoyLoop);
        il.Append(il.Create(OpCodes.Ldloc, vJoys));
        il.Append(il.Create(OpCodes.Ldloc, vJ));
        il.Append(il.Create(OpCodes.Callvirt, getItemJoy));
        il.Append(il.Create(OpCodes.Stloc, vJoy));
        il.Append(il.Create(OpCodes.Ldloc, vJoy));
        il.Append(il.Create(OpCodes.Brfalse, lblJoyNext));
        il.Append(il.Create(OpCodes.Ldloc, vCh));
        il.Append(il.Create(OpCodes.Ldfld, fMaps));
        il.Append(il.Create(OpCodes.Ldc_I4_2));
        il.Append(il.Create(OpCodes.Ldloc, vJoy));
        il.Append(il.Create(OpCodes.Ldfld, fCtrlId));
        il.Append(il.Create(OpCodes.Callvirt, getMaps));
        il.Append(il.Create(OpCodes.Stloc, vMaps));
        il.Append(il.Create(OpCodes.Ldloc, vMaps));
        il.Append(il.Create(OpCodes.Brfalse, lblJoyNext));
        il.Append(il.Create(OpCodes.Ldc_I4_0));
        il.Append(il.Create(OpCodes.Stloc, vI));
        il.Append(il.Create(OpCodes.Br, lblMapCheck));

        il.Append(lblMapLoop);
        il.Append(il.Create(OpCodes.Ldloc, vMaps));
        il.Append(il.Create(OpCodes.Ldloc, vI));
        il.Append(il.Create(OpCodes.Callvirt, getItemMap));
        il.Append(il.Create(OpCodes.Stloc, vMap));
        il.Append(il.Create(OpCodes.Ldloc, vMap));
        il.Append(il.Create(OpCodes.Brfalse, lblMapNext));
        il.Append(il.Create(OpCodes.Ldloc, vMap));
        il.Append(il.Create(OpCodes.Callvirt, mapGetCat));
        il.Append(il.Create(OpCodes.Stloc, vCat));
        il.Append(il.Create(OpCodes.Ldloc, vMap));
        il.Append(il.Create(OpCodes.Callvirt, mapGetLay));
        il.Append(il.Create(OpCodes.Stloc, vLay));

        // Only save active gameplay layout (cat == 0 && lay == LayoutSwitcher.c) or UI map (cat == 1).
        il.Append(il.Create(OpCodes.Ldloc, vCat));
        il.Append(il.Create(OpCodes.Ldc_I4_1));
        il.Append(il.Create(OpCodes.Beq, lblStageMap));
        il.Append(il.Create(OpCodes.Ldloc, vCat));
        il.Append(il.Create(OpCodes.Brtrue, lblMapNext));
        il.Append(il.Create(OpCodes.Ldloc, vLay));
        il.Append(il.Create(OpCodes.Ldsfld, fLsC));
        il.Append(il.Create(OpCodes.Bne_Un, lblMapNext));

        il.Append(lblStageMap);
        il.Append(il.Create(OpCodes.Ldloc, vMap));
        il.Append(il.Create(OpCodes.Callvirt, getAllMaps));
        il.Append(il.Create(OpCodes.Stloc, vAems));
        il.Append(il.Create(OpCodes.Ldloc, vAems));
        il.Append(il.Create(OpCodes.Brfalse, lblMapNext));
        il.Append(il.Create(OpCodes.Ldloc, vAems));
        il.Append(il.Create(OpCodes.Callvirt, getCountAem));
        il.Append(il.Create(OpCodes.Stloc, vCnt));
        il.Append(il.Create(OpCodes.Ldloc, vCnt));
        il.Append(il.Create(OpCodes.Ldc_I4_0));
        il.Append(il.Create(OpCodes.Ble, lblMapNext));

        foreach (var arrV in new[] { vActs, vPoles, vEids, vEtypes, vRanges, vInvs })
        {
            il.Append(il.Create(OpCodes.Ldloc, vCnt));
            il.Append(il.Create(OpCodes.Newarr, module.TypeSystem.Int32));
            il.Append(il.Create(OpCodes.Stloc, arrV));
        }

        il.Append(il.Create(OpCodes.Ldc_I4_0));
        il.Append(il.Create(OpCodes.Stloc, vK));
        il.Append(il.Create(OpCodes.Br, lblFillCheck));
        il.Append(lblFillLoop);
        il.Append(il.Create(OpCodes.Ldloc, vAems));
        il.Append(il.Create(OpCodes.Ldloc, vK));
        il.Append(il.Create(OpCodes.Callvirt, getItemAem));
        il.Append(il.Create(OpCodes.Stloc, vAem));
        foreach (var pair in new[] {
            new KeyValuePair<VariableDefinition, MethodReference>(vActs, aemActId),
            new KeyValuePair<VariableDefinition, MethodReference>(vPoles, aemPole),
            new KeyValuePair<VariableDefinition, MethodReference>(vEids, aemElemId),
            new KeyValuePair<VariableDefinition, MethodReference>(vEtypes, aemElemType),
            new KeyValuePair<VariableDefinition, MethodReference>(vRanges, aemAxisRange),
            new KeyValuePair<VariableDefinition, MethodReference>(vInvs, aemInvert),
        })
        {
            il.Append(il.Create(OpCodes.Ldloc, pair.Key));
            il.Append(il.Create(OpCodes.Ldloc, vK));
            il.Append(il.Create(OpCodes.Ldloc, vAem));
            il.Append(il.Create(OpCodes.Callvirt, pair.Value));
            il.Append(il.Create(OpCodes.Stelem_I4));
        }
        il.Append(il.Create(OpCodes.Ldloc, vK));
        il.Append(il.Create(OpCodes.Ldc_I4_1));
        il.Append(il.Create(OpCodes.Add));
        il.Append(il.Create(OpCodes.Stloc, vK));
        il.Append(lblFillCheck);
        il.Append(il.Create(OpCodes.Ldloc, vK));
        il.Append(il.Create(OpCodes.Ldloc, vCnt));
        il.Append(il.Create(OpCodes.Blt, lblFillLoop));

        il.Append(il.Create(OpCodes.Ldloc, vCat));
        il.Append(il.Create(OpCodes.Ldloc, vLay));
        foreach (var arrV in new[] { vActs, vPoles, vEids, vEtypes, vRanges, vInvs })
            il.Append(il.Create(OpCodes.Ldloc, arrV));
        il.Append(il.Create(OpCodes.Call, stageMap));

        il.Append(lblMapNext);
        il.Append(il.Create(OpCodes.Ldloc, vI));
        il.Append(il.Create(OpCodes.Ldc_I4_1));
        il.Append(il.Create(OpCodes.Add));
        il.Append(il.Create(OpCodes.Stloc, vI));
        il.Append(lblMapCheck);
        il.Append(il.Create(OpCodes.Ldloc, vI));
        il.Append(il.Create(OpCodes.Ldloc, vMaps));
        il.Append(il.Create(OpCodes.Callvirt, getCountMap));
        il.Append(il.Create(OpCodes.Blt, lblMapLoop));

        il.Append(lblJoyNext);
        il.Append(il.Create(OpCodes.Ldloc, vJ));
        il.Append(il.Create(OpCodes.Ldc_I4_1));
        il.Append(il.Create(OpCodes.Add));
        il.Append(il.Create(OpCodes.Stloc, vJ));
        il.Append(lblJoyCheck);
        il.Append(il.Create(OpCodes.Ldloc, vJ));
        il.Append(il.Create(OpCodes.Ldloc, vJoys));
        il.Append(il.Create(OpCodes.Callvirt, getCountJoy));
        il.Append(il.Create(OpCodes.Blt, lblJoyLoop));

        il.Append(il.Create(OpCodes.Call, commitSave));
        il.Append(lblRet);
        ls.Methods.Add(m);
        changed.Add(m);
        log.Add(Tag + " injected typed LayoutSwitcher::__VitaSaveJoystickControls (zero-Rewind per-layout save)");
        return m;
    }

    static int HookRebindMenuVita(
        ModuleDefinition module, TypeDefinition rm, TypeDefinition ls,
        AssemblyNameReference rcRef, AssemblyNameReference coreRef,
        TypeReference vitaCtrlRef, TypeReference vitaRtRef,
        MethodDefinition applyAllJoys, MethodDefinition saveJoyControls, MethodDefinition switchCtrl,
        ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        AssemblyNameReference mscorlibRef = module.AssemblyReferences.FirstOrDefault(r => r.Name == "mscorlib");
        if (mscorlibRef == null) { errors.Add(Tag + ": no mscorlib ref in HookRebindMenuVita"); return 0; }

        MethodReference isVita = MakeIsVitaRef(module);
        var compRef = new TypeReference("UnityEngine", "Component", module, coreRef);
        var goRef = new TypeReference("UnityEngine", "GameObject", module, coreRef);
        var behRef = new TypeReference("UnityEngine", "Behaviour", module, coreRef);
        var mbRef = new TypeReference("UnityEngine", "MonoBehaviour", module, coreRef);
        var coroRef = new TypeReference("UnityEngine", "Coroutine", module, coreRef);
        var objRef = new TypeReference("UnityEngine", "Object", module, coreRef);
        var ienumRef = new TypeReference("System.Collections", "IEnumerator", module, mscorlibRef);

        var reInputRef = new TypeReference("Rewired", "ReInput", module, rcRef);
        var playerHelperRef = new TypeReference("", "PlayerHelper", module, rcRef) { DeclaringType = reInputRef };
        var playerRef = new TypeReference("Rewired", "Player", module, rcRef);
        var ctrlHelperRef = new TypeReference("", "ControllerHelper", module, rcRef) { DeclaringType = playerRef };
        var mapHelperRef = new TypeReference("", "MapHelper", module, rcRef) { DeclaringType = ctrlHelperRef };
        var ctrlBaseRef = new TypeReference("Rewired", "Controller", module, rcRef);
        var ctrlMapRef = new TypeReference("Rewired", "ControllerMap", module, rcRef);
        var ctrlTypeRef = new TypeReference("Rewired", "ControllerType", module, rcRef) { IsValueType = true };
        var aemRef = new TypeReference("Rewired", "ActionElementMap", module, rcRef);
        var imRef = new TypeReference("Rewired", "InputMapper", module, rcRef);
        var imCtxRef = new TypeReference("", "Context", module, rcRef) { DeclaringType = imRef };

        var getIsReady = new MethodReference("get_isReady", module.TypeSystem.Boolean, reInputRef) { HasThis = false };
        var getPlayers = new MethodReference("get_players", playerHelperRef, reInputRef) { HasThis = false };
        var getPlayer = new MethodReference("GetPlayer", playerRef, playerHelperRef) { HasThis = true };
        getPlayer.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        var fControllers = new FieldReference("controllers", ctrlHelperRef, playerRef);
        var fMaps = new FieldReference("maps", mapHelperRef, ctrlHelperRef);
        var setMapsEnabled = new MethodReference("SetMapsEnabled", module.TypeSystem.Int32, mapHelperRef) { HasThis = true };
        setMapsEnabled.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));
        setMapsEnabled.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));
        var getMapInt = new MethodReference("GetMap", ctrlMapRef, mapHelperRef) { HasThis = true };
        getMapInt.Parameters.Add(new ParameterDefinition(ctrlTypeRef));
        getMapInt.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        getMapInt.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        getMapInt.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));

        var iListOpen = new TypeReference("System.Collections.Generic", "IList`1", module, mscorlibRef);
        iListOpen.GenericParameters.Add(new GenericParameter("T", iListOpen));
        var iCollOpen = new TypeReference("System.Collections.Generic", "ICollection`1", module, mscorlibRef);
        iCollOpen.GenericParameters.Add(new GenericParameter("T", iCollOpen));
        var iListMap = new GenericInstanceType(iListOpen); iListMap.GenericArguments.Add(ctrlMapRef);
        var iCollMap = new GenericInstanceType(iCollOpen); iCollMap.GenericArguments.Add(ctrlMapRef);
        var getMaps = new MethodReference("GetMaps", iListMap, mapHelperRef) { HasThis = true };
        getMaps.Parameters.Add(new ParameterDefinition(ctrlTypeRef));
        getMaps.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        var getCountMap = new MethodReference("get_Count", module.TypeSystem.Int32, iCollMap) { HasThis = true };
        var getItemMap = new MethodReference("get_Item", iListOpen.GenericParameters[0], iListMap) { HasThis = true };
        getItemMap.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));

        var ctrlGetType = new MethodReference("get_type", ctrlTypeRef, ctrlBaseRef) { HasThis = true };
        var fCtrlId = new FieldReference("id", module.TypeSystem.Int32, ctrlBaseRef);
        var getElemMap = new MethodReference("GetElementMap", aemRef, ctrlMapRef) { HasThis = true };
        getElemMap.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));

        var startCoro = new MethodReference("StartCoroutine", coroRef, mbRef) { HasThis = true };
        startCoro.Parameters.Add(new ParameterDefinition(ienumRef));
        var stopCoro = new MethodReference("StopCoroutine", module.TypeSystem.Void, mbRef) { HasThis = true };
        stopCoro.Parameters.Add(new ParameterDefinition(coroRef));
        var getIsActive = new MethodReference("get_isActiveAndEnabled", module.TypeSystem.Boolean, behRef) { HasThis = true };
        var goSetActive = new MethodReference("SetActive", module.TypeSystem.Void, goRef) { HasThis = true };
        goSetActive.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));
        var compGetGo = new MethodReference("get_gameObject", goRef, compRef) { HasThis = true };
        var objNeq = new MethodReference("op_Inequality", module.TypeSystem.Boolean, objRef) { HasThis = false };
        objNeq.Parameters.Add(new ParameterDefinition(objRef));
        objNeq.Parameters.Add(new ParameterDefinition(objRef));

        int hits = 0;

        MethodDefinition onCtrlSel = rm.Methods.FirstOrDefault(m => m.Name == "OnControllerSelected" && m.Parameters.Count == 0);
        MethodDefinition getCtrl = rm.Methods.FirstOrDefault(m => m.Name == "get_controller" && m.Parameters.Count == 0);
        MethodDefinition getCtrlMap = rm.Methods.FirstOrDefault(m => m.Name == "get_controllerMap" && m.Parameters.Count == 0 && m.HasBody);
        MethodDefinition getRmPlayer = rm.Methods.FirstOrDefault(m => m.Name == "get_player" && m.Parameters.Count == 0);
        MethodDefinition initUi = rm.Methods.FirstOrDefault(m => m.Name == "InitializeUI" && m.Parameters.Count == 0 && m.HasBody);
        MethodDefinition saveAll = rm.Methods.FirstOrDefault(m => m.Name == "SaveAllMaps" && m.Parameters.Count == 0 && m.HasBody);
        MethodDefinition loadAll = rm.Methods.FirstOrDefault(m => m.Name == "LoadAllMaps" && m.Parameters.Count == 0 && m.HasBody);
        MethodDefinition redrawUi = rm.Methods.FirstOrDefault(m => m.Name == "RedrawUI" && m.Parameters.Count == 0 && m.HasBody);
        MethodDefinition startDelayM = rm.Methods.FirstOrDefault(m => m.Name == "StartListeningDelayed" && m.Parameters.Count == 2);
        MethodDefinition checkCancelM = rm.Methods.FirstOrDefault(m => m.Name == "checkForCancel" && m.Parameters.Count == 0);

        FieldDefinition fCancel = rm.Fields.FirstOrDefault(f => f.Name == "cancel");
        FieldDefinition fChecking = rm.Fields.FirstOrDefault(f => f.Name == "checking");
        FieldDefinition fOverlay = rm.Fields.FirstOrDefault(f => f.Name == "pollingOverlay");
        FieldDefinition fPollText = rm.Fields.FirstOrDefault(f => f.Name == "pollingText");
        FieldDefinition fInputMapper = rm.Fields.FirstOrDefault(f => f.Name == "inputMapper");
        FieldDefinition fRows = rm.Fields.FirstOrDefault(f => f.Name == "rows");
        FieldDefinition fNav = rm.Fields.FirstOrDefault(f => f.Name == "navigation");
        FieldDefinition fKeyBtn = rm.Fields.FirstOrDefault(f => f.Name == "keyButton");
        FieldDefinition fIconTog = rm.Fields.FirstOrDefault(f => f.Name == "iconToggle");
        FieldDefinition fLastPort = rm.Fields.FirstOrDefault(f => f.Name == "lastPort");
        FieldDefinition fNextPort = rm.Fields.FirstOrDefault(f => f.Name == "nextPort");
        FieldDefinition fCycleBtns = rm.Fields.FirstOrDefault(f => f.Name == "cycleControllerButtons");
        FieldDefinition fLsC = ls.Fields.FirstOrDefault(f => f.Name == "c" && f.IsStatic);

        var onOpened = new MethodReference("OnRebindMenuOpened", module.TypeSystem.Void, vitaCtrlRef) { HasThis = false };
        onOpened.Parameters.Add(new ParameterDefinition(compRef));
        var onClosed = new MethodReference("OnRebindMenuClosed", module.TypeSystem.Void, vitaCtrlRef) { HasThis = false };
        onClosed.Parameters.Add(new ParameterDefinition(compRef));
        var setListening = new MethodReference("SetRebindListening", module.TypeSystem.Void, vitaRtRef) { HasThis = false };
        setListening.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));
        var delXml = new MethodReference("DeleteVitaControlsXml", module.TypeSystem.Void, vitaCtrlRef) { HasThis = false };
        var fmtLabel = new MethodReference("FormatVitaElementLabel", module.TypeSystem.String, vitaCtrlRef) { HasThis = false };
        fmtLabel.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));
        var isCancel = new MethodReference("IsVitaRebindCancelInput", module.TypeSystem.Boolean, vitaCtrlRef) { HasThis = false };
        isCancel.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        isCancel.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        isCancel.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));

        // Add stored Coroutine handles on RebindMenu so StopCoroutine uses exact handle identity.
        FieldDefinition fStartCo = GetOrAddNonSerializedField(rm, "__vitaStartCo", coroRef);
        FieldDefinition fCancelCo = GetOrAddNonSerializedField(rm, "__vitaCancelCo", coroRef);

        // Centralized listening cleanup: resets cancel/checking, clears VitaRuntime listening, stops
        // stored start/cancel Coroutine handles, re-enables UI maps, hides pollingOverlay.
        MethodDefinition endListening = new MethodDefinition(
            "__VitaEndListening",
            MethodAttributes.Assembly,
            module.TypeSystem.Void);
        endListening.Body.InitLocals = true;
        if (fCancel != null && fChecking != null && fOverlay != null && getRmPlayer != null)
        {
            var vPlayer = new VariableDefinition(playerRef);
            var vCo = new VariableDefinition(coroRef);
            endListening.Body.Variables.Add(vPlayer);
            endListening.Body.Variables.Add(vCo);
            ILProcessor il = endListening.Body.GetILProcessor();
            Instruction lblNoCancelCo = il.Create(OpCodes.Nop);
            Instruction lblNoStartCo = il.Create(OpCodes.Nop);
            Instruction lblOverlay = il.Create(OpCodes.Nop);
            Instruction lblDone = il.Create(OpCodes.Ret);

            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Ldc_I4_0));
            il.Append(il.Create(OpCodes.Stfld, fCancel));
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Ldc_I4_0));
            il.Append(il.Create(OpCodes.Stfld, fChecking));
            il.Append(il.Create(OpCodes.Ldc_I4_0));
            il.Append(il.Create(OpCodes.Call, setListening));

            // Stop stored cancel coroutine handle
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Ldfld, fCancelCo));
            il.Append(il.Create(OpCodes.Stloc, vCo));
            il.Append(il.Create(OpCodes.Ldloc, vCo));
            il.Append(il.Create(OpCodes.Brfalse, lblNoCancelCo));
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Ldnull));
            il.Append(il.Create(OpCodes.Stfld, fCancelCo));
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Ldloc, vCo));
            il.Append(il.Create(OpCodes.Callvirt, stopCoro));
            il.Append(lblNoCancelCo);

            // Stop stored start coroutine handle
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Ldfld, fStartCo));
            il.Append(il.Create(OpCodes.Stloc, vCo));
            il.Append(il.Create(OpCodes.Ldloc, vCo));
            il.Append(il.Create(OpCodes.Brfalse, lblNoStartCo));
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Ldnull));
            il.Append(il.Create(OpCodes.Stfld, fStartCo));
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Ldloc, vCo));
            il.Append(il.Create(OpCodes.Callvirt, stopCoro));
            il.Append(lblNoStartCo);

            // Re-enable UI maps when ReInput is ready
            il.Append(il.Create(OpCodes.Call, getIsReady));
            il.Append(il.Create(OpCodes.Brfalse, lblOverlay));
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Callvirt, getRmPlayer));
            il.Append(il.Create(OpCodes.Stloc, vPlayer));
            il.Append(il.Create(OpCodes.Ldloc, vPlayer));
            il.Append(il.Create(OpCodes.Brfalse, lblOverlay));
            il.Append(il.Create(OpCodes.Ldloc, vPlayer));
            il.Append(il.Create(OpCodes.Ldfld, fControllers));
            il.Append(il.Create(OpCodes.Ldfld, fMaps));
            il.Append(il.Create(OpCodes.Ldc_I4_1));
            il.Append(il.Create(OpCodes.Ldstr, "UI"));
            il.Append(il.Create(OpCodes.Callvirt, setMapsEnabled));
            il.Append(il.Create(OpCodes.Pop));

            // Hide pollingOverlay
            il.Append(lblOverlay);
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Ldfld, fOverlay));
            il.Append(il.Create(OpCodes.Ldnull));
            il.Append(il.Create(OpCodes.Call, objNeq));
            il.Append(il.Create(OpCodes.Brfalse, lblDone));
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Ldfld, fOverlay));
            il.Append(il.Create(OpCodes.Ldc_I4_0));
            il.Append(il.Create(OpCodes.Callvirt, goSetActive));
            il.Append(lblDone);
            rm.Methods.Add(endListening);
            changed.Add(endListening);
        }
        else
        {
            errors.Add(Tag + ": RebindMenu missing fields for __VitaEndListening");
            endListening = null;
        }

        // Typed navigation pruner: hides keyButton/iconToggle/cycleControllerButtons, strips them
        // (and lastPort/nextPort) from MenuNavigation.MenuObjects, and repairs current/currentInt.
        MethodDefinition pruneNav = null;
        TypeDefinition mnTd = module.GetType("MenuNavigation");
        TypeDefinition interTd = module.GetType("Interaction");
        FieldDefinition fMnObjs = mnTd == null ? null : mnTd.Fields.FirstOrDefault(f => f.Name == "MenuObjects");
        FieldDefinition fMnCur = mnTd == null ? null : mnTd.Fields.FirstOrDefault(f => f.Name == "current");
        FieldDefinition fMnCurInt = mnTd == null ? null : mnTd.Fields.FirstOrDefault(f => f.Name == "currentInt");
        MethodDefinition mMnOverride = mnTd == null ? null : mnTd.Methods.FirstOrDefault(m => m.Name == "Override" && m.Parameters.Count == 1);
        if (fNav != null && fMnObjs != null && fMnCur != null && fMnCurInt != null && mMnOverride != null && interTd != null)
        {
            var listGit = (GenericInstanceType)fMnObjs.FieldType;
            var listRemove = new MethodReference("Remove", module.TypeSystem.Boolean, listGit) { HasThis = true };
            listRemove.Parameters.Add(new ParameterDefinition(listGit.ElementType.GenericParameters[0]));
            var listContains = new MethodReference("Contains", module.TypeSystem.Boolean, listGit) { HasThis = true };
            listContains.Parameters.Add(new ParameterDefinition(listGit.ElementType.GenericParameters[0]));
            var listCount = new MethodReference("get_Count", module.TypeSystem.Int32, listGit) { HasThis = true };
            var listItem = new MethodReference("get_Item", listGit.ElementType.GenericParameters[0], listGit) { HasThis = true };
            listItem.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));

            pruneNav = new MethodDefinition("__VitaPruneNav", MethodAttributes.Assembly, module.TypeSystem.Void);
            pruneNav.Body.InitLocals = true;
            var vNav = new VariableDefinition(mnTd);
            var vObjs = new VariableDefinition(listGit);
            var vCnt = new VariableDefinition(module.TypeSystem.Int32);
            var vIdx = new VariableDefinition(module.TypeSystem.Int32);
            pruneNav.Body.Variables.Add(vNav);
            pruneNav.Body.Variables.Add(vObjs);
            pruneNav.Body.Variables.Add(vCnt);
            pruneNav.Body.Variables.Add(vIdx);
            ILProcessor il = pruneNav.Body.GetILProcessor();
            Instruction lblRet = il.Create(OpCodes.Ret);

            // Hide keyButton, iconToggle, cycleControllerButtons GameObjects if present
            foreach (FieldDefinition hideComp in new[] { fKeyBtn, fIconTog })
            {
                if (hideComp == null) continue;
                Instruction lblSkip = il.Create(OpCodes.Nop);
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Ldfld, hideComp));
                il.Append(il.Create(OpCodes.Ldnull));
                il.Append(il.Create(OpCodes.Call, objNeq));
                il.Append(il.Create(OpCodes.Brfalse, lblSkip));
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Ldfld, hideComp));
                il.Append(il.Create(OpCodes.Callvirt, compGetGo));
                il.Append(il.Create(OpCodes.Ldc_I4_0));
                il.Append(il.Create(OpCodes.Callvirt, goSetActive));
                il.Append(lblSkip);
            }
            if (fCycleBtns != null)
            {
                Instruction lblSkipCyc = il.Create(OpCodes.Nop);
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Ldfld, fCycleBtns));
                il.Append(il.Create(OpCodes.Ldnull));
                il.Append(il.Create(OpCodes.Call, objNeq));
                il.Append(il.Create(OpCodes.Brfalse, lblSkipCyc));
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Ldfld, fCycleBtns));
                il.Append(il.Create(OpCodes.Ldc_I4_0));
                il.Append(il.Create(OpCodes.Callvirt, goSetActive));
                il.Append(lblSkipCyc);
            }

            // Strip hidden items from navigation.MenuObjects
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Ldfld, fNav));
            il.Append(il.Create(OpCodes.Stloc, vNav));
            il.Append(il.Create(OpCodes.Ldloc, vNav));
            il.Append(il.Create(OpCodes.Ldnull));
            il.Append(il.Create(OpCodes.Call, objNeq));
            il.Append(il.Create(OpCodes.Brfalse, lblRet));
            il.Append(il.Create(OpCodes.Ldloc, vNav));
            il.Append(il.Create(OpCodes.Ldfld, fMnObjs));
            il.Append(il.Create(OpCodes.Stloc, vObjs));
            il.Append(il.Create(OpCodes.Ldloc, vObjs));
            il.Append(il.Create(OpCodes.Brfalse, lblRet));

            foreach (FieldDefinition remF in new[] { fKeyBtn, fIconTog, fLastPort, fNextPort })
            {
                if (remF == null) continue;
                Instruction lblSkipR = il.Create(OpCodes.Nop);
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Ldfld, remF));
                il.Append(il.Create(OpCodes.Brfalse, lblSkipR));
                il.Append(il.Create(OpCodes.Ldloc, vObjs));
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Ldfld, remF));
                il.Append(il.Create(OpCodes.Callvirt, listRemove));
                il.Append(il.Create(OpCodes.Pop));
                il.Append(lblSkipR);
            }

            // Repair selection if MenuObjects non-empty and current/currentInt is missing or out of bounds
            il.Append(il.Create(OpCodes.Ldloc, vObjs));
            il.Append(il.Create(OpCodes.Callvirt, listCount));
            il.Append(il.Create(OpCodes.Stloc, vCnt));
            il.Append(il.Create(OpCodes.Ldloc, vCnt));
            il.Append(il.Create(OpCodes.Ldc_I4_0));
            il.Append(il.Create(OpCodes.Ble, lblRet));

            Instruction lblRepair = il.Create(OpCodes.Nop);
            Instruction lblCheckHi = il.Create(OpCodes.Nop);
            Instruction lblDoOverride = il.Create(OpCodes.Nop);

            il.Append(il.Create(OpCodes.Ldloc, vNav));
            il.Append(il.Create(OpCodes.Ldfld, fMnCur));
            il.Append(il.Create(OpCodes.Brfalse, lblRepair));
            il.Append(il.Create(OpCodes.Ldloc, vObjs));
            il.Append(il.Create(OpCodes.Ldloc, vNav));
            il.Append(il.Create(OpCodes.Ldfld, fMnCur));
            il.Append(il.Create(OpCodes.Callvirt, listContains));
            il.Append(il.Create(OpCodes.Brfalse, lblRepair));
            il.Append(il.Create(OpCodes.Ldloc, vNav));
            il.Append(il.Create(OpCodes.Ldfld, fMnCurInt));
            il.Append(il.Create(OpCodes.Stloc, vIdx));
            il.Append(il.Create(OpCodes.Ldloc, vIdx));
            il.Append(il.Create(OpCodes.Ldc_I4_0));
            il.Append(il.Create(OpCodes.Blt, lblRepair));
            il.Append(il.Create(OpCodes.Ldloc, vIdx));
            il.Append(il.Create(OpCodes.Ldloc, vCnt));
            il.Append(il.Create(OpCodes.Bge, lblRepair));
            il.Append(il.Create(OpCodes.Ret));

            il.Append(lblRepair);
            il.Append(il.Create(OpCodes.Ldloc, vNav));
            il.Append(il.Create(OpCodes.Ldfld, fMnCurInt));
            il.Append(il.Create(OpCodes.Stloc, vIdx));
            il.Append(il.Create(OpCodes.Ldloc, vIdx));
            il.Append(il.Create(OpCodes.Ldc_I4_0));
            il.Append(il.Create(OpCodes.Bge, lblCheckHi));
            il.Append(il.Create(OpCodes.Ldc_I4_0));
            il.Append(il.Create(OpCodes.Stloc, vIdx));
            il.Append(lblCheckHi);
            il.Append(il.Create(OpCodes.Ldloc, vIdx));
            il.Append(il.Create(OpCodes.Ldloc, vCnt));
            il.Append(il.Create(OpCodes.Blt, lblDoOverride));
            il.Append(il.Create(OpCodes.Ldloc, vCnt));
            il.Append(il.Create(OpCodes.Ldc_I4_1));
            il.Append(il.Create(OpCodes.Sub));
            il.Append(il.Create(OpCodes.Stloc, vIdx));
            il.Append(lblDoOverride);
            il.Append(il.Create(OpCodes.Ldloc, vNav));
            il.Append(il.Create(OpCodes.Ldloc, vObjs));
            il.Append(il.Create(OpCodes.Ldloc, vIdx));
            il.Append(il.Create(OpCodes.Callvirt, listItem));
            il.Append(il.Create(OpCodes.Callvirt, mMnOverride));
            il.Append(lblRet);
            rm.Methods.Add(pruneNav);
            changed.Add(pruneNav);
        }
        else errors.Add(Tag + ": RebindMenu/MenuNavigation fields missing for __VitaPruneNav");

        // 0. RebindMenu::get_controllerMap() prefix -> resolve active joystick layout (LayoutSwitcher.c)
        //    with fallback to layout 0 and first loaded joystick map (fixes Alternate & East layouts).
        if (getCtrlMap != null && getCtrl != null && fLsC != null)
        {
            Repairs.Cleanup.LongBranches(getCtrlMap.Body);
            getCtrlMap.Body.InitLocals = true;
            var vCtrl = new VariableDefinition(ctrlBaseRef);
            var vMaps = new VariableDefinition(mapHelperRef);
            var vRes = new VariableDefinition(ctrlMapRef);
            var vList = new VariableDefinition(iListMap);
            getCtrlMap.Body.Variables.Add(vCtrl);
            getCtrlMap.Body.Variables.Add(vMaps);
            getCtrlMap.Body.Variables.Add(vRes);
            getCtrlMap.Body.Variables.Add(vList);

            Instruction first = getCtrlMap.Body.Instructions[0];
            ILProcessor il = getCtrlMap.Body.GetILProcessor();
            Instruction lblRetNull = il.Create(OpCodes.Ldnull);
            Instruction lblRetRes = il.Create(OpCodes.Ldloc, vRes);
            Instruction lblTryDef = il.Create(OpCodes.Nop);
            Instruction lblTryFirst = il.Create(OpCodes.Nop);

            foreach (Instruction ins in new[]
                {
                    il.Create(OpCodes.Call, isVita),
                    il.Create(OpCodes.Brfalse, first),
                    il.Create(OpCodes.Ldarg_0),
                    il.Create(OpCodes.Callvirt, getCtrl),
                    il.Create(OpCodes.Stloc, vCtrl),
                    il.Create(OpCodes.Ldloc, vCtrl),
                    il.Create(OpCodes.Brfalse, lblRetNull),
                    il.Create(OpCodes.Ldloc, vCtrl),
                    il.Create(OpCodes.Callvirt, ctrlGetType),
                    il.Create(OpCodes.Ldc_I4_2), // ControllerType.Joystick
                    il.Create(OpCodes.Bne_Un, first),
                    il.Create(OpCodes.Call, getPlayers),
                    il.Create(OpCodes.Ldc_I4_0),
                    il.Create(OpCodes.Callvirt, getPlayer),
                    il.Create(OpCodes.Ldfld, fControllers),
                    il.Create(OpCodes.Ldfld, fMaps),
                    il.Create(OpCodes.Stloc, vMaps),
                    // 1. Try active layout (category 0, layout LayoutSwitcher.c)
                    il.Create(OpCodes.Ldloc, vMaps),
                    il.Create(OpCodes.Ldc_I4_2),
                    il.Create(OpCodes.Ldloc, vCtrl),
                    il.Create(OpCodes.Ldfld, fCtrlId),
                    il.Create(OpCodes.Ldc_I4_0),
                    il.Create(OpCodes.Ldsfld, fLsC),
                    il.Create(OpCodes.Callvirt, getMapInt),
                    il.Create(OpCodes.Stloc, vRes),
                    il.Create(OpCodes.Ldloc, vRes),
                    il.Create(OpCodes.Brtrue, lblRetRes),
                    // 2. Fallback to category 0, layout 0
                    lblTryDef,
                    il.Create(OpCodes.Ldloc, vMaps),
                    il.Create(OpCodes.Ldc_I4_2),
                    il.Create(OpCodes.Ldloc, vCtrl),
                    il.Create(OpCodes.Ldfld, fCtrlId),
                    il.Create(OpCodes.Ldc_I4_0),
                    il.Create(OpCodes.Ldc_I4_0),
                    il.Create(OpCodes.Callvirt, getMapInt),
                    il.Create(OpCodes.Stloc, vRes),
                    il.Create(OpCodes.Ldloc, vRes),
                    il.Create(OpCodes.Brtrue, lblRetRes),
                    // 3. Fallback to first loaded joystick map
                    lblTryFirst,
                    il.Create(OpCodes.Ldloc, vMaps),
                    il.Create(OpCodes.Ldc_I4_2),
                    il.Create(OpCodes.Ldloc, vCtrl),
                    il.Create(OpCodes.Ldfld, fCtrlId),
                    il.Create(OpCodes.Callvirt, getMaps),
                    il.Create(OpCodes.Stloc, vList),
                    il.Create(OpCodes.Ldloc, vList),
                    il.Create(OpCodes.Brfalse, lblRetNull),
                    il.Create(OpCodes.Ldloc, vList),
                    il.Create(OpCodes.Callvirt, getCountMap),
                    il.Create(OpCodes.Ldc_I4_0),
                    il.Create(OpCodes.Ble, lblRetNull),
                    il.Create(OpCodes.Ldloc, vList),
                    il.Create(OpCodes.Ldc_I4_0),
                    il.Create(OpCodes.Callvirt, getItemMap),
                    il.Create(OpCodes.Ret),
                    lblRetRes,
                    il.Create(OpCodes.Ret),
                    lblRetNull,
                    il.Create(OpCodes.Ret),
                })
            {
                il.InsertBefore(first, ins);
            }
            changed.Add(getCtrlMap);
            log.Add(Tag + " hooked RebindMenu::get_controllerMap -> active LayoutSwitcher.c joystick layout");
            hits++;
        }

        // 1. RebindMenu::OnEnable() postfix -> VitaControls.OnRebindMenuOpened(this) + this.OnControllerSelected()
        MethodDefinition rmEnable = rm.Methods.FirstOrDefault(m => m.Name == "OnEnable" && m.Parameters.Count == 0 && m.HasBody);
        if (rmEnable != null && onCtrlSel != null && fInputMapper != null)
        {
            // Rewired otherwise lets a single button replace an entire stick axis.
            // The separate positive and negative direction rows still accept buttons.
            var optionsRef = new TypeReference("", "Options", module, rcRef) { DeclaringType = imRef };
            var getOptions = new MethodReference("get_options", optionsRef, imRef) { HasThis = true };
            var allowFullAxisButtons = new MethodReference("set_allowButtonsOnFullAxisAssignment",
                module.TypeSystem.Void, optionsRef) { HasThis = true };
            allowFullAxisButtons.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));
            if (AppendVitaBeforeRet(rmEnable, isVita, il => new[]
                {
                    il.Create(OpCodes.Ldarg_0),
                    il.Create(OpCodes.Ldfld, fInputMapper),
                    il.Create(OpCodes.Callvirt, getOptions),
                    il.Create(OpCodes.Ldc_I4_0),
                    il.Create(OpCodes.Callvirt, allowFullAxisButtons),
                    il.Create(OpCodes.Ldarg_0),
                    il.Create(OpCodes.Call, onOpened),
                    il.Create(OpCodes.Ldarg_0),
                    il.Create(OpCodes.Call, onCtrlSel),
                }))
            {
                changed.Add(rmEnable);
                log.Add(Tag + " hooked RebindMenu::OnEnable -> Vita controller-only UI");
                hits++;
            }
        }

        // 2. RebindMenu::OnDisable() prefix (__VitaEndListening) + postfix (OnRebindMenuClosed)
        MethodDefinition rmDisable = rm.Methods.FirstOrDefault(m => m.Name == "OnDisable" && m.Parameters.Count == 0 && m.HasBody);
        if (rmDisable != null && endListening != null)
        {
            Repairs.Cleanup.LongBranches(rmDisable.Body);
            Instruction firstD = rmDisable.Body.Instructions[0];
            ILProcessor ilD = rmDisable.Body.GetILProcessor();
            ilD.InsertBefore(firstD, ilD.Create(OpCodes.Call, isVita));
            ilD.InsertBefore(firstD, ilD.Create(OpCodes.Brfalse, firstD));
            ilD.InsertBefore(firstD, ilD.Create(OpCodes.Ldarg_0));
            ilD.InsertBefore(firstD, ilD.Create(OpCodes.Call, endListening));

            if (AppendVitaBeforeRet(rmDisable, isVita, il => new[]
                {
                    il.Create(OpCodes.Ldarg_0),
                    il.Create(OpCodes.Call, onClosed),
                }))
            {
                changed.Add(rmDisable);
                log.Add(Tag + " hooked RebindMenu::OnDisable -> __VitaEndListening + VitaControls.OnRebindMenuClosed");
                hits++;
            }
        }

        // AutomaticPopup collapses Binds vertically during OnEnable. The scene
        // template has unit local scale but Instantiate plus SetParent preserves
        // zero world height. Restore the row before its local layout is applied.
        var create = rm.Methods.FirstOrDefault(m => m.Name == "CreateUIRow" && m.HasBody);
        var sibling = create == null ? null : create.Body.Instructions.FirstOrDefault(i =>
            Uses(i, "UnityEngine.Transform", "SetAsLastSibling"));
        if (sibling == null || !create.Body.Instructions.TakeWhile(i => i != sibling)
                .Any(i => Uses(i, "UnityEngine.Transform", "SetParent")))
            errors.Add(Tag + ": missing RebindMenu::CreateUIRow parenting sequence");
        else
        {
            var prepare = new MethodReference("RestoreRebindRowScale", module.TypeSystem.Void, vitaCtrlRef);
            prepare.Parameters.Add(new ParameterDefinition(new TypeReference("UnityEngine", "Transform", module, coreRef)));
            Repairs.Cleanup.LongBranches(create.Body);
            Insert(create, sibling, Instruction.Create(OpCodes.Dup), Instruction.Create(OpCodes.Call, prepare));
            changed.Add(create);
            hits++;
        }

        // 2b. RebindMenu::InitializeUI() postfix -> __VitaPruneNav()
        if (initUi != null && pruneNav != null)
        {
            if (AppendVitaBeforeRet(initUi, isVita, il => new[]
                {
                    il.Create(OpCodes.Ldarg_0),
                    il.Create(OpCodes.Call, pruneNav),
                }))
            {
                changed.Add(initUi);
                log.Add(Tag + " hooked RebindMenu::InitializeUI -> __VitaPruneNav");
                hits++;
            }
        }

        // 3. RebindMenu::SaveAllMaps() prefix -> zero-Rewind typed per-layout save to persistentDataPath/save/controls.xml
        if (saveAll != null && saveJoyControls != null)
        {
            Repairs.Cleanup.LongBranches(saveAll.Body);
            Instruction first = saveAll.Body.Instructions[0];
            ILProcessor il = saveAll.Body.GetILProcessor();
            il.InsertBefore(first, il.Create(OpCodes.Call, isVita));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            il.InsertBefore(first, il.Create(OpCodes.Call, saveJoyControls));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
            changed.Add(saveAll);
            log.Add(Tag + " hooked RebindMenu::SaveAllMaps -> LayoutSwitcher::__VitaSaveJoystickControls");
            hits++;
        }

        // 4. RebindMenu::LoadAllMaps() prefix -> load saved controls.xml (or apply Vita gameplay defaults) + RedrawUI()
        if (loadAll != null && applyAllJoys != null && redrawUi != null)
        {
            Repairs.Cleanup.LongBranches(loadAll.Body);
            Instruction first = loadAll.Body.Instructions[0];
            ILProcessor il = loadAll.Body.GetILProcessor();
            il.InsertBefore(first, il.Create(OpCodes.Call, isVita));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_1));
            il.InsertBefore(first, il.Create(OpCodes.Call, applyAllJoys));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Call, redrawUi));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
            changed.Add(loadAll);
            log.Add(Tag + " hooked RebindMenu::LoadAllMaps -> Vita persistentDataPath loader");
            hits++;
        }

        // 5. LoadDefaultMaps rebuilds the configured layout, which can differ from
        // LayoutSwitcher.c. Reselect it before saving so Alternate and East stay editable.
        // With the XML removed, the switch hook applies the Vita gameplay defaults.
        MethodDefinition setDef = rm.Methods.FirstOrDefault(m => m.Name == "setDefaults" && m.Parameters.Count == 0 && m.HasBody);
        if (setDef != null && switchCtrl != null && fLsC != null && applyAllJoys != null && saveAll != null && redrawUi != null)
        {
            if (AppendVitaBeforeRet(setDef, isVita, il => new[]
                {
                    il.Create(OpCodes.Call, delXml),
                    il.Create(OpCodes.Ldsfld, fLsC),
                    il.Create(OpCodes.Call, switchCtrl),
                    il.Create(OpCodes.Ldarg_0),
                    il.Create(OpCodes.Call, saveAll),
                    il.Create(OpCodes.Ldarg_0),
                    il.Create(OpCodes.Call, redrawUi),
                }))
            {
                changed.Add(setDef);
                log.Add(Tag + " hooked RebindMenu::setDefaults -> reselect active layout + Vita gameplay defaults + save");
                hits++;
            }
        }

        // 6. RebindMenu::OnInputFieldClicked(int, int) prefix on Vita -> reset cancel, guard null map,
        //    stop any stale coroutines, store __vitaStartCo handle (do NOT set listening until Start() succeeds).
        MethodDefinition clicked = rm.Methods.FirstOrDefault(m => m.Name == "OnInputFieldClicked" && m.Parameters.Count == 2 && m.HasBody);
        if (clicked != null && fRows != null && fCancel != null && getCtrl != null && getCtrlMap != null && startDelayM != null && endListening != null)
        {
            var rowsGit = (GenericInstanceType)fRows.FieldType;
            var rowsCount = new MethodReference("get_Count", module.TypeSystem.Int32, rowsGit) { HasThis = true };
            Repairs.Cleanup.LongBranches(clicked.Body);
            Instruction first = clicked.Body.Instructions[0];
            ILProcessor il = clicked.Body.GetILProcessor();
            Instruction lblRetC = il.Create(OpCodes.Ret);

            foreach (Instruction ins in new[]
                {
                    il.Create(OpCodes.Call, isVita),
                    il.Create(OpCodes.Brfalse, first),
                    // Don't reset a pending cancellation before the mapper has stopped.
                    il.Create(OpCodes.Ldarg_0),
                    il.Create(OpCodes.Ldfld, fCancel),
                    il.Create(OpCodes.Brtrue, lblRetC),
                    il.Create(OpCodes.Ldarg_1),
                    il.Create(OpCodes.Ldc_I4_0),
                    il.Create(OpCodes.Blt, lblRetC),
                    il.Create(OpCodes.Ldarg_0),
                    il.Create(OpCodes.Ldfld, fRows),
                    il.Create(OpCodes.Brfalse, lblRetC),
                    il.Create(OpCodes.Ldarg_1),
                    il.Create(OpCodes.Ldarg_0),
                    il.Create(OpCodes.Ldfld, fRows),
                    il.Create(OpCodes.Callvirt, rowsCount),
                    il.Create(OpCodes.Bge, lblRetC),
                    il.Create(OpCodes.Ldarg_0),
                    il.Create(OpCodes.Callvirt, getCtrl),
                    il.Create(OpCodes.Brfalse, lblRetC),
                    il.Create(OpCodes.Ldarg_0),
                    il.Create(OpCodes.Callvirt, getCtrlMap),
                    il.Create(OpCodes.Brfalse, lblRetC),
                    // Clean any stale listening/coroutines and reset cancel = false
                    il.Create(OpCodes.Ldarg_0),
                    il.Create(OpCodes.Call, endListening),
                    // __vitaStartCo = StartCoroutine(StartListeningDelayed(index, replaceId))
                    il.Create(OpCodes.Ldarg_0),
                    il.Create(OpCodes.Ldarg_0),
                    il.Create(OpCodes.Ldarg_0),
                    il.Create(OpCodes.Ldarg_1),
                    il.Create(OpCodes.Ldarg_2),
                    il.Create(OpCodes.Callvirt, startDelayM),
                    il.Create(OpCodes.Callvirt, startCoro),
                    il.Create(OpCodes.Stfld, fStartCo),
                    lblRetC,
                })
            {
                il.InsertBefore(first, ins);
            }
            changed.Add(clicked);
            log.Add(Tag + " hooked RebindMenu::OnInputFieldClicked -> null-map guard + reset cancel + stored __vitaStartCo");
            hits++;
        }

        // 7. RebindMenu::OnInputMapped prefix on Vita -> centralized __VitaEndListening + SaveAllMaps + RedrawUI
        MethodDefinition mapped = rm.Methods.FirstOrDefault(m => m.Name == "OnInputMapped" && m.HasBody);
        if (mapped != null && saveAll != null && redrawUi != null && endListening != null && fCancel != null)
        {
            Repairs.Cleanup.LongBranches(mapped.Body);
            Instruction first = mapped.Body.Instructions[0];
            ILProcessor il = mapped.Body.GetILProcessor();
            Instruction done = il.Create(OpCodes.Ret);
            il.InsertBefore(first, il.Create(OpCodes.Call, isVita));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            // A queued callback must not save or clear cancel before checkForCancel stops the mapper.
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, fCancel));
            il.InsertBefore(first, il.Create(OpCodes.Brtrue, done));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Call, endListening));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Call, saveAll));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Call, redrawUi));
            il.InsertBefore(first, done);
            changed.Add(mapped);
            log.Add(Tag + " hooked RebindMenu::OnInputMapped -> __VitaEndListening + SaveAllMaps + RedrawUI");
            hits++;
        }

        // 8. RebindMenu::OnStopped prefix on Vita -> centralized __VitaEndListening (handles cancel, timeout & Stop)
        MethodDefinition stopped = rm.Methods.FirstOrDefault(m => m.Name == "OnStopped" && m.HasBody);
        if (stopped != null && endListening != null)
        {
            Repairs.Cleanup.LongBranches(stopped.Body);
            Instruction first = stopped.Body.Instructions[0];
            ILProcessor il = stopped.Body.GetILProcessor();
            il.InsertBefore(first, il.Create(OpCodes.Call, isVita));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Call, endListening));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
            changed.Add(stopped);
            log.Add(Tag + " hooked RebindMenu::OnStopped -> __VitaEndListening");
            hits++;
        }

        // 9. RebindMenu::OnIsElementAllowed(ControllerPollingInfo) -> cancel on Start button on Vita
        MethodDefinition allowed = rm.Methods.FirstOrDefault(
            m => m.Name == "OnIsElementAllowed" && m.Parameters.Count == 1 && m.HasBody);
        if (allowed != null && fCancel != null)
        {
            var pollInfoRef = allowed.Parameters[0].ParameterType;
            var keyCodeRef = new TypeReference("UnityEngine", "KeyCode", module, coreRef) { IsValueType = true };
            var getCtrlType = new MethodReference("get_controllerType", ctrlTypeRef, pollInfoRef) { HasThis = true };
            var getKey = new MethodReference("get_keyboardKey", keyCodeRef, pollInfoRef) { HasThis = true };
            var getElemName = new MethodReference("get_elementIdentifierName", module.TypeSystem.String, pollInfoRef) { HasThis = true };

            Repairs.Cleanup.LongBranches(allowed.Body);
            Instruction first = allowed.Body.Instructions[0];
            ILProcessor il = allowed.Body.GetILProcessor();
            Instruction reject = il.Create(OpCodes.Ldc_I4_0);
            il.InsertBefore(first, il.Create(OpCodes.Call, isVita));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            // Rewired keeps polling other candidates after a rejection. START vetoes
            // the whole poll and all later polls until checkForCancel runs Stop().
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, fCancel));
            il.InsertBefore(first, il.Create(OpCodes.Brtrue, reject));
            il.InsertBefore(first, il.Create(OpCodes.Ldarga_S, allowed.Parameters[0]));
            il.InsertBefore(first, il.Create(OpCodes.Call, getCtrlType));
            il.InsertBefore(first, il.Create(OpCodes.Ldarga_S, allowed.Parameters[0]));
            il.InsertBefore(first, il.Create(OpCodes.Call, getKey));
            il.InsertBefore(first, il.Create(OpCodes.Ldarga_S, allowed.Parameters[0]));
            il.InsertBefore(first, il.Create(OpCodes.Call, getElemName));
            il.InsertBefore(first, il.Create(OpCodes.Call, isCancel));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_1));
            il.InsertBefore(first, il.Create(OpCodes.Stfld, fCancel));
            il.InsertBefore(first, reject);
            il.InsertBefore(first, il.Create(OpCodes.Ret));
            changed.Add(allowed);
            log.Add(Tag + " hooked RebindMenu::OnIsElementAllowed -> Start cancels listening on Vita");
            hits++;
        }

        // 10. RebindMenu::RedrawUI() -> use get_controllerMap() (Alternate/East layouts), guard null map,
        //     format elementIdentifierName via FormatVitaElementLabel, and prune hidden nav items.
        if (redrawUi != null && getCtrlMap != null && pruneNav != null)
        {
            Repairs.Cleanup.LongBranches(redrawUi.Body);
            ILProcessor il = redrawUi.Body.GetILProcessor();
            var code = redrawUi.Body.Instructions;

            // 10a. Redirect hardcoded GetMap(type, id, "Default", "Default") -> this.get_controllerMap() on Vita
            Instruction inlineGetMap = code.FirstOrDefault(i =>
                i.Operand is MethodReference &&
                ((MethodReference)i.Operand).Name == "GetMap" &&
                ((MethodReference)i.Operand).Parameters.Count == 4);
            if (inlineGetMap != null && inlineGetMap.Next != null)
            {
                // Walk back to `call ReInput::get_players()` that begins the inline GetMap sequence.
                Instruction seqStart = inlineGetMap;
                while (seqStart.Previous != null)
                {
                    var mr = seqStart.Operand as MethodReference;
                    if (mr != null && mr.DeclaringType.FullName == "Rewired.ReInput" && mr.Name == "get_players")
                        break;
                    seqStart = seqStart.Previous;
                }
                if (seqStart.Operand is MethodReference && ((MethodReference)seqStart.Operand).Name == "get_players")
                {
                    Instruction afterGetMap = inlineGetMap.Next;
                    il.InsertBefore(seqStart, il.Create(OpCodes.Call, isVita));
                    il.InsertBefore(seqStart, il.Create(OpCodes.Brfalse, seqStart));
                    il.InsertBefore(seqStart, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(seqStart, il.Create(OpCodes.Callvirt, getCtrlMap));
                    il.InsertBefore(seqStart, il.Create(OpCodes.Br, afterGetMap));
                }
                else errors.Add(Tag + ": RebindMenu::RedrawUI inline GetMap start not found");
            }
            else errors.Add(Tag + ": RebindMenu::RedrawUI inline GetMap call not found");

            // 10b. Null-guard ControllerMap (V3) before ElementMapsWithAction so missing maps don't throw NRE.
            Instruction callElemMaps = code.FirstOrDefault(i =>
                i.Operand is MethodReference && ((MethodReference)i.Operand).Name == "ElementMapsWithAction");
            Instruction callGlyph = code.FirstOrDefault(i =>
                i.Operand is MethodReference && ((MethodReference)i.Operand).Name == "getGlyphForButtonRewired");
            if (callElemMaps != null && callElemMaps.Previous != null &&
                callElemMaps.Previous.Previous != null && callElemMaps.Previous.Previous.Previous != null &&
                callGlyph != null)
            {
                // Sequence: ldloc.3 (map); ldloc V20; callvirt get_id; callvirt ElementMapsWithAction
                Instruction ldMapIns = callElemMaps.Previous.Previous.Previous;
                // Find the label-name local (V7) and post-catch target (IL_03da: ldloc.1; ldc.i4.s 14 or row.text load).
                // Walk back from getGlyphForButtonRewired to find `ldloc V7` right after `ldloc V30`.
                Instruction findRowText = callGlyph;
                while (findRowText.Previous != null &&
                       !(findRowText.Operand is FieldReference && ((FieldReference)findRowText.Operand).Name == "text"))
                    findRowText = findRowText.Previous;
                // Walk back from ldloc V19 (before ldfld text) to find the throw-skip branch target (`ldloc.1; ldc.i4.s 14`).
                Instruction rowTextStart = findRowText.Previous;
                Instruction glyphLabelLoad = null;
                for (Instruction cur = findRowText.Next; cur != null && cur != callGlyph; cur = cur.Next)
                {
                    if ((cur.OpCode == OpCodes.Ldloc || cur.OpCode == OpCodes.Ldloc_S) &&
                        cur.Operand is VariableDefinition &&
                        ((VariableDefinition)cur.Operand).VariableType.FullName == "System.String")
                    {
                        glyphLabelLoad = cur;
                        break;
                    }
                }
                var emptyField = new FieldReference("Empty", module.TypeSystem.String, module.TypeSystem.String);
                if (rowTextStart != null && glyphLabelLoad != null && glyphLabelLoad.Operand is VariableDefinition)
                {
                    var vLabel = (VariableDefinition)glyphLabelLoad.Operand;
                    Instruction lblHaveMap = il.Create(OpCodes.Nop);
                    Instruction dupMap = (ldMapIns.Operand != null)
                        ? il.Create(ldMapIns.OpCode, (VariableDefinition)ldMapIns.Operand)
                        : il.Create(ldMapIns.OpCode);
                    il.InsertBefore(ldMapIns, dupMap);
                    il.InsertBefore(ldMapIns, il.Create(OpCodes.Brtrue, lblHaveMap));
                    il.InsertBefore(ldMapIns, il.Create(OpCodes.Ldsfld, emptyField));
                    il.InsertBefore(ldMapIns, il.Create(OpCodes.Stloc, vLabel));
                    il.InsertBefore(ldMapIns, il.Create(OpCodes.Br, rowTextStart));
                    il.InsertBefore(ldMapIns, lblHaveMap);
                }
                else errors.Add(Tag + ": RebindMenu::RedrawUI null-map skip target not found");
            }

            // 10c. FormatVitaElementLabel after get_elementIdentifierName
            var targets = code
                .Where(i => (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt) &&
                            i.Operand is MethodReference &&
                            ((MethodReference)i.Operand).Name == "get_elementIdentifierName")
                .ToList();
            foreach (Instruction ins in targets)
                il.InsertAfter(ins, il.Create(OpCodes.Call, fmtLabel));

            // 10d. Postfix __VitaPruneNav() on Vita so re-inserted iconToggle/CyclePad are stripped
            AppendVitaBeforeRet(redrawUi, isVita, il2 => new[]
            {
                il2.Create(OpCodes.Ldarg_0),
                il2.Create(OpCodes.Call, pruneNav),
            });

            changed.Add(redrawUi);
            log.Add(Tag + " hooked RebindMenu::RedrawUI -> active layout, null-map guard, Vita labels & __VitaPruneNav (" + targets.Count + " label site(s))");
            hits++;
        }

        // 11. RebindMenu coroutines (<StartListeningDelayed>d__60 & <checkForCancel>d__61):
        //     - Upgrade WaitForSeconds -> WaitForSecondsRealtime so paused remapping never hangs.
        //     - In StartListeningDelayed on Vita: let VitaRuntime suppress held touches independently,
        //       guard null map, check InputMapper.Start() bool return BEFORE disabling UI maps/showing overlay,
        //       and store the returned checkForCancel() Coroutine handle in __vitaCancelCo.
        //     - In checkForCancel on Vita: centralize cancel cleanup via __VitaEndListening.
        var wfsRtType = new TypeReference("UnityEngine", "WaitForSecondsRealtime", module, coreRef);
        var wfsRtCtor = new MethodReference(".ctor", module.TypeSystem.Void, wfsRtType) { HasThis = true };
        wfsRtCtor.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
        int wfsFixed = 0;

        foreach (TypeDefinition nt in rm.NestedTypes)
        {
            bool isStartCo = nt.Name.Contains("StartListeningDelayed");
            bool isCancelCo = nt.Name.Contains("checkForCancel");
            if (!isStartCo && !isCancelCo) continue;
            MethodDefinition mv = nt.Methods.FirstOrDefault(m => m.Name == "MoveNext" && m.HasBody);
            if (mv == null) continue;

            Repairs.Cleanup.LongBranches(mv.Body);
            bool touched = false;
            foreach (VariableDefinition v in mv.Body.Variables)
                if (v.VariableType.FullName == "UnityEngine.WaitForSeconds")
                    v.VariableType = wfsRtType;
            foreach (Instruction ins in mv.Body.Instructions)
            {
                if (ins.OpCode == OpCodes.Newobj && ins.Operand is MethodReference)
                {
                    var mr = (MethodReference)ins.Operand;
                    if (mr.DeclaringType.FullName == "UnityEngine.WaitForSeconds" && mr.Name == ".ctor" && mr.Parameters.Count == 1)
                    {
                        ins.Operand = wfsRtCtor;
                        touched = true;
                        wfsFixed++;
                    }
                }
            }

            FieldDefinition fThis = nt.Fields.FirstOrDefault(f => f.Name == "<>4__this");
            FieldDefinition fState = nt.Fields.FirstOrDefault(f => f.Name == "<>1__state");
            FieldDefinition fCurrent = nt.Fields.FirstOrDefault(f => f.Name == "<>2__current");
            ILProcessor il = mv.Body.GetILProcessor();

            if (isStartCo && fThis != null && fState != null && fCurrent != null &&
                endListening != null && getCtrlMap != null && fCancel != null && fInputMapper != null &&
                fOverlay != null && fPollText != null && fRows != null && checkCancelM != null)
            {
                Instruction prompt = mv.Body.Instructions.FirstOrDefault(i =>
                    i.OpCode == OpCodes.Ldstr && (string)i.Operand == "Rebind AssignPrompt");
                if (prompt == null || prompt.Next == null || !Uses(prompt.Next, "Localizer", "Get"))
                    errors.Add(Tag + ": missing controller assignment prompt");
                else
                {
                    var formatPrompt = new MethodReference("FormatRebindPrompt", module.TypeSystem.String, vitaCtrlRef);
                    formatPrompt.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));
                    il.InsertAfter(prompt.Next, il.Create(OpCodes.Call, formatPrompt));
                }
                FieldDefinition fIdx = nt.Fields.FirstOrDefault(f => f.Name == "index");
                FieldDefinition fRepId = nt.Fields.FirstOrDefault(f => f.Name == "actionElementMapToReplaceId");
                // Anchor right after state-1 transition (`stfld <>1__state` just before `ldloc.1; ldfld inputMapper`).
                Instruction ldIm = mv.Body.Instructions.FirstOrDefault(i =>
                    i.OpCode == OpCodes.Ldfld && i.Operand is FieldReference && ((FieldReference)i.Operand).Name == "inputMapper");
                Instruction imStartCall = mv.Body.Instructions.FirstOrDefault(i =>
                    i.Operand is MethodReference && ((MethodReference)i.Operand).Name == "Start" &&
                    ((MethodReference)i.Operand).DeclaringType.FullName == "Rewired.InputMapper");
                Instruction startCoroCancel = mv.Body.Instructions.FirstOrDefault(i =>
                    i.Operand is MethodReference && ((MethodReference)i.Operand).Name == "StartCoroutine");
                if (ldIm != null && ldIm.Previous != null && imStartCall != null && imStartCall.Next != null &&
                    startCoroCancel != null && startCoroCancel.Next != null && fIdx != null && fRepId != null)
                {
                    // 11a. Before building Context on Vita: abort if canceled/inactive or missing a map.
                    // VitaRuntime keeps touch neutral outside listening and masks already-held
                    // zones while listening. Waiting here would leave no prompt or START cancel.
                    Instruction state1Start = ldIm.Previous; // ldloc.1
                    Instruction lblAbort = il.Create(OpCodes.Nop);
                    Instruction lblProceed = il.Create(OpCodes.Nop);

                    il.InsertBefore(state1Start, il.Create(OpCodes.Call, isVita));
                    il.InsertBefore(state1Start, il.Create(OpCodes.Brfalse, state1Start));
                    // Abort if canceled or RebindMenu disabled
                    il.InsertBefore(state1Start, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(state1Start, il.Create(OpCodes.Ldfld, fThis));
                    il.InsertBefore(state1Start, il.Create(OpCodes.Ldfld, fCancel));
                    il.InsertBefore(state1Start, il.Create(OpCodes.Brtrue, lblAbort));
                    il.InsertBefore(state1Start, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(state1Start, il.Create(OpCodes.Ldfld, fThis));
                    il.InsertBefore(state1Start, il.Create(OpCodes.Callvirt, getIsActive));
                    il.InsertBefore(state1Start, il.Create(OpCodes.Brfalse, lblAbort));
                    // Guard null controllerMap before Context setup
                    il.InsertBefore(state1Start, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(state1Start, il.Create(OpCodes.Ldfld, fThis));
                    il.InsertBefore(state1Start, il.Create(OpCodes.Callvirt, getCtrlMap));
                    il.InsertBefore(state1Start, il.Create(OpCodes.Brfalse, lblAbort));
                    il.InsertBefore(state1Start, il.Create(OpCodes.Br, lblProceed));

                    il.InsertBefore(state1Start, lblAbort);
                    il.InsertBefore(state1Start, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(state1Start, il.Create(OpCodes.Ldfld, fThis));
                    il.InsertBefore(state1Start, il.Create(OpCodes.Call, endListening));
                    il.InsertBefore(state1Start, il.Create(OpCodes.Ldc_I4_0));
                    il.InsertBefore(state1Start, il.Create(OpCodes.Ret));

                    il.InsertBefore(state1Start, lblProceed);

                    // 11b. Check bool return of InputMapper.Start(context) BEFORE setting listening state,
                    //      disabling UI maps, showing pollingOverlay, or starting checkForCancel!
                    //      Original: `callvirt InputMapper::Start(Context); pop`.
                    Instruction popIns = imStartCall.Next;
                    if (popIns.OpCode == OpCodes.Pop)
                    {
                        Instruction lblStartOk = il.Create(OpCodes.Nop);
                        Instruction lblAfterSetListen = il.Create(OpCodes.Nop);
                        popIns.OpCode = OpCodes.Brtrue;
                        popIns.Operand = lblStartOk;
                        Instruction cur = popIns;
                        Instruction[] failSeq = {
                            il.Create(OpCodes.Call, isVita),
                            il.Create(OpCodes.Brfalse, lblAfterSetListen),
                            il.Create(OpCodes.Ldarg_0),
                            il.Create(OpCodes.Ldfld, fThis),
                            il.Create(OpCodes.Call, endListening),
                            il.Create(OpCodes.Ldc_I4_0),
                            il.Create(OpCodes.Ret),
                            lblStartOk,
                            il.Create(OpCodes.Call, isVita),
                            il.Create(OpCodes.Brfalse, lblAfterSetListen),
                            il.Create(OpCodes.Ldc_I4_1),
                            il.Create(OpCodes.Call, setListening),
                            lblAfterSetListen,
                        };
                        foreach (Instruction s in failSeq) { il.InsertAfter(cur, s); cur = s; }
                    }
                    else errors.Add(Tag + ": StartListeningDelayed missing pop after InputMapper.Start");

                    // 11c. Store the Coroutine handle returned by StartCoroutine(checkForCancel()) into __vitaCancelCo
                    //      and clear __vitaStartCo now that start completed.
                    Instruction popCoro = startCoroCancel.Next;
                    if (popCoro.OpCode == OpCodes.Pop)
                    {
                        var vNewCo = new VariableDefinition(coroRef);
                        mv.Body.Variables.Add(vNewCo);
                        popCoro.OpCode = OpCodes.Stloc;
                        popCoro.Operand = vNewCo;
                        Instruction cur = popCoro;
                        Instruction[] storeSeq = {
                            il.Create(OpCodes.Ldarg_0),
                            il.Create(OpCodes.Ldfld, fThis),
                            il.Create(OpCodes.Ldloc, vNewCo),
                            il.Create(OpCodes.Stfld, fCancelCo),
                            il.Create(OpCodes.Ldarg_0),
                            il.Create(OpCodes.Ldfld, fThis),
                            il.Create(OpCodes.Ldnull),
                            il.Create(OpCodes.Stfld, fStartCo),
                        };
                        foreach (Instruction s in storeSeq) { il.InsertAfter(cur, s); cur = s; }
                    }
                    else errors.Add(Tag + ": StartListeningDelayed missing pop after StartCoroutine(checkForCancel)");
                    touched = true;
                }
                else errors.Add(Tag + ": StartListeningDelayed expected IL anchors not found");
            }
            else if (isCancelCo && fThis != null && endListening != null)
            {
                // In checkForCancel: after `inputMapper.Stop()` on cancel, call __VitaEndListening() on Vita.
                Instruction stopCall = mv.Body.Instructions.FirstOrDefault(i =>
                    i.Operand is MethodReference && ((MethodReference)i.Operand).Name == "Stop" &&
                    ((MethodReference)i.Operand).DeclaringType.FullName == "Rewired.InputMapper");
                if (stopCall != null && stopCall.Next != null)
                {
                    Instruction afterStop = stopCall.Next;
                    il.InsertBefore(afterStop, il.Create(OpCodes.Call, isVita));
                    il.InsertBefore(afterStop, il.Create(OpCodes.Brfalse, afterStop));
                    il.InsertBefore(afterStop, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(afterStop, il.Create(OpCodes.Ldfld, fThis));
                    il.InsertBefore(afterStop, il.Create(OpCodes.Call, endListening));
                    il.InsertBefore(afterStop, il.Create(OpCodes.Ldc_I4_0));
                    il.InsertBefore(afterStop, il.Create(OpCodes.Ret));
                    touched = true;
                }
            }

            if (touched) changed.Add(mv);
        }
        if (wfsFixed > 0)
        {
            log.Add(Tag + " upgraded " + wfsFixed + " WaitForSeconds -> WaitForSecondsRealtime + start guard and handle cleanup in RebindMenu coroutines");
            hits++;
        }

        return hits;
    }

    static int HookEnterRoomDoorGc(
        ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        TypeDefinition ps = module.GetType("PlayerState");
        if (ps == null) { errors.Add(Tag + ": no type PlayerState for EnterRoom door GC gate"); return 0; }

        MethodDefinition enterRoom = ps.Methods.FirstOrDefault(
            m => m.Name == "EnterRoom" && m.Parameters.Count == 1 && m.HasBody);
        if (enterRoom == null)
        {
            errors.Add(Tag + ": no method PlayerState::EnterRoom(Room)");
            return 0;
        }

        var maybeCollect = new MethodReference(
            "MaybeCollectOnEnterRoom", module.TypeSystem.Void, MakeVitaRuntimeRef(module))
        { HasThis = false };

        int replaced = 0;
        foreach (Instruction ins in enterRoom.Body.Instructions)
        {
            if (ins.OpCode != OpCodes.Call) continue;
            var mr = ins.Operand as MethodReference;
            if (mr != null && mr.DeclaringType != null &&
                mr.DeclaringType.FullName == "System.GC" &&
                mr.Name == "Collect" && mr.Parameters.Count == 0)
            {
                ins.Operand = maybeCollect;
                replaced++;
            }
        }

        if (replaced != 1)
        {
            errors.Add(Tag + ": expected 1 System.GC::Collect() call in PlayerState::EnterRoom(Room), replaced " + replaced);
            return 0;
        }

        changed.Add(enterRoom);
        log.Add(Tag + " gated PlayerState::EnterRoom(Room) GC.Collect() -> VitaRuntime.MaybeCollectOnEnterRoom()");
        return 1;
    }

    internal static int HookLightFlicker(
        ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        TypeDefinition lf = module.GetType("LightFlicker");
        TypeDefinition ps = module.GetType("PlayerState");
        TypeDefinition es = module.GetType("ElsterSettings");
        if (lf == null || ps == null || es == null)
        {
            errors.Add(Tag + ": missing LightFlicker, PlayerState, or ElsterSettings for Vita lamp flicker");
            return 0;
        }

        FieldDefinition fLamp = lf.Fields.FirstOrDefault(f => f.Name == "lamp" && !f.IsStatic);
        FieldDefinition fComplex = lf.Fields.FirstOrDefault(f => f.Name == "complex" && !f.IsStatic);
        FieldDefinition fHertz = lf.Fields.FirstOrDefault(f => f.Name == "flickerHertz" && !f.IsStatic);
        FieldDefinition fHertzInt = lf.Fields.FirstOrDefault(f => f.Name == "HertzIntensity" && !f.IsStatic);
        FieldDefinition fCurve = lf.Fields.FirstOrDefault(f => f.Name == "chanceCurve" && !f.IsStatic);
        FieldDefinition fChanceTime = lf.Fields.FirstOrDefault(f => f.Name == "chanceTime" && !f.IsStatic);
        FieldDefinition fRange = lf.Fields.FirstOrDefault(f => f.Name == "intensityRange" && !f.IsStatic);
        FieldDefinition fModifier = lf.Fields.FirstOrDefault(f => f.Name == "modifier" && !f.IsStatic);
        FieldDefinition fSettings = ps.Fields.FirstOrDefault(f => f.Name == "settings" && f.IsStatic);
        FieldDefinition fPhoto = es.Fields.FirstOrDefault(f => f.Name == "photosensitiveMode" && !f.IsStatic);
        AssemblyNameReference mscorlibRef = module.AssemblyReferences.FirstOrDefault(r => r.Name == "mscorlib");
        if (fLamp == null || fComplex == null || fHertz == null || fHertzInt == null ||
            fCurve == null || fChanceTime == null || fRange == null || fModifier == null ||
            fSettings == null || fPhoto == null || mscorlibRef == null)
        {
            errors.Add(Tag + ": missing expected LightFlicker/PlayerState/ElsterSettings fields for Vita lamp flicker");
            return 0;
        }

        MethodReference isVita = MakeIsVitaRef(module);
        TypeReference vitaRtRef = MakeVitaRuntimeRef(module);
        int hits = 0;

        // 1-2. Guard stock LightFlicker::Start() and Update() on Vita so 60 Hz per-lamp updates and
        //      UnityEngine.Random calls never run on Vita even if a script re-enables LightFlicker.
        foreach (string methodName in new[] { "Start", "Update" })
        {
            MethodDefinition m = lf.Methods.FirstOrDefault(
                x => x.Name == methodName && x.Parameters.Count == 0 && x.HasBody && !x.IsStatic);
            if (m == null) continue;
            PrependVoidGuard(module, m);
            changed.Add(m);
            log.Add(Tag + " guarded LightFlicker::" + methodName + "() on Vita");
            hits++;
        }

        // 3. Implement Signalis.IVitaLightFlicker on LightFlicker so VitaRuntime reads all 8 authored
        //    fields into a reusable class instance with zero reflection under dn2cpp --trim-reflection
        //    (and no external value-type loads that would trigger StructBits.Resolve on FmodCompat).
        TypeReference ifaceRef = MakeCompatTypeRef(module, "IVitaLightFlicker");
        TypeReference cfgRef = MakeCompatTypeRef(module, "VitaFlickerConfig");
        if (!lf.Interfaces.Any(ii => ii.InterfaceType.FullName == ifaceRef.FullName))
            lf.Interfaces.Add(new InterfaceImplementation(ifaceRef));

        if (!lf.Methods.Any(m => m.Name == "FillVitaFlickerConfig" && m.Parameters.Count == 1))
        {
            var filler = new MethodDefinition(
                "FillVitaFlickerConfig",
                MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final |
                MethodAttributes.NewSlot | MethodAttributes.HideBySig,
                module.TypeSystem.Void);
            filler.Parameters.Add(new ParameterDefinition("dst", ParameterAttributes.None, cfgRef));
            ILProcessor il = filler.Body.GetILProcessor();
            Instruction retInst = il.Create(OpCodes.Ret);
            il.Append(il.Create(OpCodes.Ldarg_1));
            il.Append(il.Create(OpCodes.Brfalse, retInst));

            var pairs = new[]
            {
                new KeyValuePair<string, FieldDefinition>("Lamp", fLamp),
                new KeyValuePair<string, FieldDefinition>("Complex", fComplex),
                new KeyValuePair<string, FieldDefinition>("Hertz", fHertz),
                new KeyValuePair<string, FieldDefinition>("HertzIntensity", fHertzInt),
                new KeyValuePair<string, FieldDefinition>("ChanceCurve", fCurve),
                new KeyValuePair<string, FieldDefinition>("ChanceTime", fChanceTime),
                new KeyValuePair<string, FieldDefinition>("IntensityRange", fRange),
                new KeyValuePair<string, FieldDefinition>("Modifier", fModifier),
            };
            for (int i = 0; i < pairs.Length; i++)
            {
                var dstField = new FieldReference(pairs[i].Key, pairs[i].Value.FieldType, cfgRef);
                il.Append(il.Create(OpCodes.Ldarg_1));
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Ldfld, pairs[i].Value));
                il.Append(il.Create(OpCodes.Stfld, dstField));
            }
            il.Append(retInst);

            lf.Methods.Add(filler);
            changed.Add(filler);
            log.Add(Tag + " implemented IVitaLightFlicker.FillVitaFlickerConfig() on LightFlicker");
            hits++;
        }

        // 4. Inject zero-reflection PlayerState::__VitaIsPhotosensitive() and register it on
        //    VitaRuntime.PhotosensitiveModeProvider in PlayerState::Awake().
        MethodDefinition psAwake = ps.Methods.FirstOrDefault(
            m => m.Name == "Awake" && m.Parameters.Count == 0 && m.HasBody && !m.IsStatic);
        if (psAwake != null)
        {
            MethodDefinition isPhoto = ps.Methods.FirstOrDefault(
                m => m.Name == "__VitaIsPhotosensitive" && m.Parameters.Count == 0 && m.IsStatic);
            if (isPhoto == null)
            {
                isPhoto = new MethodDefinition(
                    "__VitaIsPhotosensitive",
                    MethodAttributes.Assembly | MethodAttributes.Static,
                    module.TypeSystem.Boolean);
                ILProcessor ilP = isPhoto.Body.GetILProcessor();
                Instruction lblHas = ilP.Create(OpCodes.Ldfld, fPhoto);
                bool isUnityObj = es.BaseType != null && (
                    es.BaseType.FullName == "UnityEngine.ScriptableObject" ||
                    es.BaseType.FullName == "UnityEngine.Object" ||
                    es.BaseType.FullName == "UnityEngine.MonoBehaviour");
                ilP.Append(ilP.Create(OpCodes.Ldsfld, fSettings));
                ilP.Append(ilP.Create(OpCodes.Dup));
                if (isUnityObj)
                {
                    IMetadataScope uobjScope = es.BaseType.Scope ?? lf.BaseType.Scope;
                    var uobjRef = new TypeReference("UnityEngine", "Object", module, uobjScope);
                    var uobjEq = new MethodReference("op_Equality", module.TypeSystem.Boolean, uobjRef) { HasThis = false };
                    uobjEq.Parameters.Add(new ParameterDefinition(uobjRef));
                    uobjEq.Parameters.Add(new ParameterDefinition(uobjRef));
                    ilP.Append(ilP.Create(OpCodes.Ldnull));
                    ilP.Append(ilP.Create(OpCodes.Call, uobjEq));
                    ilP.Append(ilP.Create(OpCodes.Brfalse, lblHas));
                }
                else
                {
                    ilP.Append(ilP.Create(OpCodes.Brtrue, lblHas));
                }
                ilP.Append(ilP.Create(OpCodes.Pop));
                ilP.Append(ilP.Create(OpCodes.Ldc_I4_1));
                ilP.Append(ilP.Create(OpCodes.Ret));
                ilP.Append(lblHas);
                ilP.Append(ilP.Create(OpCodes.Ret));
                ps.Methods.Add(isPhoto);
                changed.Add(isPhoto);
            }

            var funcOpen = new TypeReference("System", "Func`1", module, mscorlibRef);
            funcOpen.GenericParameters.Add(new GenericParameter("TResult", funcOpen));
            var funcClosed = new GenericInstanceType(funcOpen);
            funcClosed.GenericArguments.Add(module.TypeSystem.Boolean);
            var funcCtor = new MethodReference(".ctor", module.TypeSystem.Void, funcClosed) { HasThis = true };
            funcCtor.Parameters.Add(new ParameterDefinition(module.TypeSystem.Object));
            funcCtor.Parameters.Add(new ParameterDefinition(module.TypeSystem.IntPtr));
            var providerField = new FieldReference("PhotosensitiveModeProvider", funcClosed, vitaRtRef);

            Repairs.Cleanup.LongBranches(psAwake.Body);
            Instruction first = psAwake.Body.Instructions[0];
            ILProcessor ilA = psAwake.Body.GetILProcessor();
            ilA.InsertBefore(first, ilA.Create(OpCodes.Call, isVita));
            ilA.InsertBefore(first, ilA.Create(OpCodes.Brfalse, first));
            ilA.InsertBefore(first, ilA.Create(OpCodes.Ldsfld, providerField));
            ilA.InsertBefore(first, ilA.Create(OpCodes.Brtrue, first));
            ilA.InsertBefore(first, ilA.Create(OpCodes.Ldnull));
            ilA.InsertBefore(first, ilA.Create(OpCodes.Ldftn, isPhoto));
            ilA.InsertBefore(first, ilA.Create(OpCodes.Newobj, funcCtor));
            ilA.InsertBefore(first, ilA.Create(OpCodes.Stsfld, providerField));
            changed.Add(psAwake);
            log.Add(Tag + " wired PlayerState::__VitaIsPhotosensitive -> VitaRuntime.PhotosensitiveModeProvider");
            hits++;
        }

        // 5. Notify VitaRuntime.OnRoomEntered() from PlayerState::EnterRoom(Room) so room transitions
        //    immediately refresh visible flickering lamps on Vita.
        MethodDefinition enterRoom = ps.Methods.FirstOrDefault(
            m => m.Name == "EnterRoom" && m.Parameters.Count == 1 && m.HasBody);
        if (enterRoom != null)
        {
            var onRoomEntered = new MethodReference("OnRoomEntered", module.TypeSystem.Void, vitaRtRef)
            { HasThis = false };
            if (AppendVitaBeforeRet(enterRoom, isVita, il => new[] { il.Create(OpCodes.Call, onRoomEntered) }))
            {
                changed.Add(enterRoom);
                log.Add(Tag + " hooked PlayerState::EnterRoom(Room) -> VitaRuntime.OnRoomEntered()");
                hits++;
            }
        }

        if (hits != 5)
            errors.Add(Tag + ": expected 5 Vita lamp flicker hooks (Start+Update+IVitaLightFlicker+Photosensitive+EnterRoom), patched " + hits);
        return hits;
    }

    static int HookPlayerStateConsoleMode(
        ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        TypeDefinition ps = module.GetType("PlayerState");
        if (ps == null) { errors.Add(Tag + ": no type PlayerState"); return 0; }

        MethodReference isVita = MakeIsVitaRef(module);
        var applyConsole = new MethodReference(
            "ApplyConsolePlatformSettings", module.TypeSystem.Void, MakeVitaControlsRef(module))
        { HasThis = false };

        int hits = 0;

        // 1. PlayerState::Awake() initializes PlayerState.settings.consoleMode = false; override right after that store.
        MethodDefinition awake = ps.Methods.FirstOrDefault(m => m.Name == "Awake" && m.Parameters.Count == 0 && m.HasBody);
        if (awake != null)
        {
            Repairs.Cleanup.LongBranches(awake.Body);
            Instruction stConsole = awake.Body.Instructions.FirstOrDefault(
                i => i.OpCode == OpCodes.Stfld && i.Operand is FieldReference &&
                     ((FieldReference)i.Operand).Name == "consoleMode");
            Instruction anchor = (stConsole != null && stConsole.Next != null)
                ? stConsole.Next
                : awake.Body.Instructions.LastOrDefault(i => i.OpCode == OpCodes.Ret);
            if (anchor != null)
            {
                ILProcessor il = awake.Body.GetILProcessor();
                il.InsertBefore(anchor, il.Create(OpCodes.Call, isVita));
                il.InsertBefore(anchor, il.Create(OpCodes.Brfalse, anchor));
                il.InsertBefore(anchor, il.Create(OpCodes.Call, applyConsole));
                changed.Add(awake);
                log.Add(Tag + " hooked PlayerState::Awake() -> VitaControls.ApplyConsolePlatformSettings()");
                hits++;
            }
        }

        // 2. PlayerState::Reset() also re-applies console/PS4 platform settings on Vita.
        MethodDefinition reset = ps.Methods.FirstOrDefault(m => m.Name == "Reset" && m.Parameters.Count == 0 && m.HasBody);
        if (reset != null)
        {
            Repairs.Cleanup.LongBranches(reset.Body);
            Instruction ret = reset.Body.Instructions.LastOrDefault(i => i.OpCode == OpCodes.Ret);
            if (ret != null)
            {
                ILProcessor il = reset.Body.GetILProcessor();
                il.InsertBefore(ret, il.Create(OpCodes.Call, isVita));
                il.InsertBefore(ret, il.Create(OpCodes.Brfalse, ret));
                il.InsertBefore(ret, il.Create(OpCodes.Call, applyConsole));
                changed.Add(reset);
                log.Add(Tag + " hooked PlayerState::Reset() -> VitaControls.ApplyConsolePlatformSettings()");
                hits++;
            }
        }

        if (hits != 2)
            errors.Add(Tag + ": expected 2 PlayerState console-mode hooks (Awake+Reset), patched " + hits);
        return hits;
    }

    static int HookCharacterActionVita(
        ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        TypeDefinition ca = module.GetType("CharacterAction");
        TypeDefinition cce = module.GetType("ControllerConnectEvent");
        if (ca == null || cce == null)
        {
            errors.Add(Tag + ": CharacterAction or ControllerConnectEvent missing");
            return 0;
        }

        FieldDefinition fLastActive = ca.Fields.FirstOrDefault(f => f.Name == "lastActiveController");
        FieldDefinition fOldLastActive = ca.Fields.FirstOrDefault(f => f.Name == "oldLastActiveController");
        FieldDefinition fCtrlType = cce.Fields.FirstOrDefault(f => f.Name == "controllerType");
        if (fLastActive == null || fOldLastActive == null || fCtrlType == null)
        {
            errors.Add(Tag + ": CharacterAction/ControllerConnectEvent missing expected fields");
            return 0;
        }

        MethodReference isVita = MakeIsVitaRef(module);
        int hits = 0;

        // 1. CharacterAction::Awake(): force lastActiveController = 1 (Controller) on Vita so initial screens
        //    never display keyboard prompts before the first button press.
        MethodDefinition awake = ca.Methods.FirstOrDefault(m => m.Name == "Awake" && m.Parameters.Count == 0 && m.HasBody);
        if (awake != null)
        {
            Repairs.Cleanup.LongBranches(awake.Body);
            Instruction ret = awake.Body.Instructions.LastOrDefault(i => i.OpCode == OpCodes.Ret);
            if (ret != null)
            {
                ILProcessor il = awake.Body.GetILProcessor();
                il.InsertBefore(ret, il.Create(OpCodes.Call, isVita));
                il.InsertBefore(ret, il.Create(OpCodes.Brfalse, ret));
                il.InsertBefore(ret, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(ret, il.Create(OpCodes.Ldc_I4_1));
                il.InsertBefore(ret, il.Create(OpCodes.Stfld, fLastActive));
                il.InsertBefore(ret, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(ret, il.Create(OpCodes.Ldc_I4_1));
                il.InsertBefore(ret, il.Create(OpCodes.Stfld, fOldLastActive));
                changed.Add(awake);
                log.Add(Tag + " hooked CharacterAction::Awake() -> lastActiveController = Controller (1) on Vita");
                hits++;
            }
        }

        // 2. CharacterAction::Update(): force ControllerConnectEvent.controllerType = PS4 (1) on Vita after every
        //    controllerType assignment so "Xbox 360 Controller" never flips glyphs back to Generic (Xbox), and
        //    keep lastActiveController locked to Controller (1).
        MethodDefinition upd = ca.Methods.FirstOrDefault(m => m.Name == "Update" && m.Parameters.Count == 0 && m.HasBody);
        if (upd != null)
        {
            Repairs.Cleanup.LongBranches(upd.Body);
            ILProcessor il = upd.Body.GetILProcessor();

            List<Instruction> ctrlStores = upd.Body.Instructions
                .Where(i => i.OpCode == OpCodes.Stsfld && i.Operand == fCtrlType).ToList();
            foreach (Instruction st in ctrlStores)
            {
                Instruction next = st.Next;
                if (next == null) continue;
                il.InsertAfter(st, il.Create(OpCodes.Stsfld, fCtrlType));
                il.InsertAfter(st, il.Create(OpCodes.Ldc_I4_1));
                il.InsertAfter(st, il.Create(OpCodes.Brfalse, next));
                il.InsertAfter(st, il.Create(OpCodes.Call, isVita));
            }

            List<Instruction> kbStores = upd.Body.Instructions
                .Where(i => i.OpCode == OpCodes.Stfld && i.Operand == fLastActive &&
                            i.Previous != null && i.Previous.OpCode == OpCodes.Ldc_I4_0).ToList();
            foreach (Instruction st in kbStores)
            {
                Instruction next = st.Next;
                if (next == null) continue;
                il.InsertAfter(st, il.Create(OpCodes.Stfld, fLastActive));
                il.InsertAfter(st, il.Create(OpCodes.Ldc_I4_1));
                il.InsertAfter(st, il.Create(OpCodes.Ldarg_0));
                il.InsertAfter(st, il.Create(OpCodes.Brfalse, next));
                il.InsertAfter(st, il.Create(OpCodes.Call, isVita));
            }

            if (ctrlStores.Count > 0)
            {
                changed.Add(upd);
                log.Add(Tag + " hooked CharacterAction::Update() -> PS4 controllerType (" + ctrlStores.Count +
                        " store(s)) & controller mode lock (" + kbStores.Count + " store(s)) on Vita");
                hits++;
            }
        }

        if (hits != 2)
            errors.Add(Tag + ": expected 2 CharacterAction hooks (Awake+Update), patched " + hits);
        return hits;
    }

    static int HookOptionsMenuVita(
        ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        TypeDefinition om = module.GetType("OptionsMenu");
        if (om == null) { errors.Add(Tag + ": no type OptionsMenu"); return 0; }

        AssemblyNameReference coreRef = module.AssemblyReferences.FirstOrDefault(
            r => string.Equals(r.Name, "UnityEngine.CoreModule", StringComparison.OrdinalIgnoreCase));
        if (coreRef == null) { errors.Add(Tag + ": no UnityEngine.CoreModule ref for OptionsMenu"); return 0; }

        MethodReference isVita = MakeIsVitaRef(module);
        int hits = 0;

        // 1. OptionsMenu::ApplySettings(): on Vita, delegate to VitaControls.ApplyVitaOptions(this) to skip
        //    Screen.SetResolution, QualitySettings.set_vSyncCount, and KeepSettingsTimer bailout popup.
        MethodDefinition apply = om.Methods.FirstOrDefault(m => m.Name == "ApplySettings" && m.Parameters.Count == 0 && m.HasBody);
        if (apply != null)
        {
            var compRef = new TypeReference("UnityEngine", "Component", module, coreRef);
            var applyVita = new MethodReference("ApplyVitaOptions", module.TypeSystem.Void, MakeVitaControlsRef(module))
            { HasThis = false };
            applyVita.Parameters.Add(new ParameterDefinition(compRef));

            Repairs.Cleanup.LongBranches(apply.Body);
            Instruction first = apply.Body.Instructions[0];
            ILProcessor il = apply.Body.GetILProcessor();
            il.InsertBefore(first, il.Create(OpCodes.Call, isVita));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Call, applyVita));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
            changed.Add(apply);
            log.Add(Tag + " hooked OptionsMenu::ApplySettings() -> VitaControls.ApplyVitaOptions on Vita");
            hits++;
        }

        // 2. OptionsMenu::Setup(): skip steamDeckDelayed coroutine on Vita.
        MethodDefinition setup = om.Methods.FirstOrDefault(m => m.Name == "Setup" && m.Parameters.Count == 0 && m.HasBody);
        if (setup != null)
        {
            Repairs.Cleanup.LongBranches(setup.Body);
            var insns = setup.Body.Instructions;
            int sdIdx = -1;
            for (int i = 0; i < insns.Count; i++)
            {
                var mr = insns[i].Operand as MethodReference;
                if (mr != null && mr.Name == "steamDeckDelayed")
                {
                    sdIdx = i;
                    break;
                }
            }
            int isEdIdx = -1;
            for (int i = sdIdx - 1; i >= 0 && i >= sdIdx - 10; i--)
            {
                var mr = insns[i].Operand as MethodReference;
                if (mr != null && mr.DeclaringType.FullName == "UnityEngine.Application" && mr.Name == "get_isEditor")
                {
                    isEdIdx = i;
                    break;
                }
            }
            if (isEdIdx >= 0 && isEdIdx + 1 < insns.Count && insns[isEdIdx + 1].Operand is Instruction)
            {
                Instruction isEdIns = insns[isEdIdx];
                Instruction skipTarget = (Instruction)insns[isEdIdx + 1].Operand;
                ILProcessor il = setup.Body.GetILProcessor();
                il.InsertBefore(isEdIns, il.Create(OpCodes.Call, isVita));
                il.InsertBefore(isEdIns, il.Create(OpCodes.Brtrue, skipTarget));
                changed.Add(setup);
                log.Add(Tag + " guarded OptionsMenu::Setup() to skip steamDeckDelayed on Vita");
                hits++;
            }
        }

        // The script lives on OptionsManager. Its serialized tabController owns MenuOptions.
        MethodDefinition enable = om.Methods.FirstOrDefault(m => m.Name == "OnEnable" && m.HasBody && !m.IsStatic);
        if (enable != null)
        {
            Repairs.Cleanup.LongBranches(enable.Body);
            var patch = new MethodReference("PatchOptionsMenu", module.TypeSystem.Void, MakeVitaControlsRef(module));
            patch.Parameters.Add(new ParameterDefinition(new TypeReference("UnityEngine", "Component", module, coreRef)));
            ILProcessor il = enable.Body.GetILProcessor();
            Instruction first = enable.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Call, isVita));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Call, patch));
            changed.Add(enable);
            log.Add(Tag + " hooked OptionsMenu::OnEnable() -> VitaControls.PatchOptionsMenu");
            hits++;
        }

        // 4. OptionsMenu::OnDisable(): resync ScalingManager.scalingType from saved SettingsFile.fit so
        //    closing Options without Apply reverts any unsaved live scaling preview.
        MethodDefinition disable = om.Methods.FirstOrDefault(m => m.Name == "OnDisable" && m.Parameters.Count == 0 && m.HasBody && !m.IsStatic);
        if (disable != null)
        {
            var syncScaling = new MethodReference("SyncScalingFromSettings", module.TypeSystem.Void, MakeVitaControlsRef(module))
            { HasThis = false };
            if (AppendVitaBeforeRet(disable, isVita, il => new[] { il.Create(OpCodes.Call, syncScaling) }))
            {
                changed.Add(disable);
                log.Add(Tag + " hooked OptionsMenu::OnDisable() -> VitaControls.SyncScalingFromSettings on Vita");
                hits++;
            }
        }

        // 5. OptionsMenu::UpdateScale(): avoid indexing empty Screen.resolutions on Vita when Graphics tab enables.
        MethodDefinition updateScale = om.Methods.FirstOrDefault(m => m.Name == "UpdateScale" && m.Parameters.Count == 0 && m.HasBody && !m.IsStatic);
        if (updateScale != null)
        {
            var compRef = new TypeReference("UnityEngine", "Component", module, coreRef);
            var updateVita = new MethodReference("UpdateVitaScale", module.TypeSystem.Void, MakeVitaControlsRef(module))
            { HasThis = false };
            updateVita.Parameters.Add(new ParameterDefinition(compRef));

            Repairs.Cleanup.LongBranches(updateScale.Body);
            Instruction first = updateScale.Body.Instructions[0];
            ILProcessor il = updateScale.Body.GetILProcessor();
            il.InsertBefore(first, il.Create(OpCodes.Call, isVita));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Call, updateVita));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
            changed.Add(updateScale);
            log.Add(Tag + " hooked OptionsMenu::UpdateScale() -> VitaControls.UpdateVitaScale on Vita");
            hits++;
        }

        // 6. OptionsMenu::Defaults(): restore Vita's Fit=1 default and low-spec toggles right before ApplySettings().
        MethodDefinition defaults = om.Methods.FirstOrDefault(m => m.Name == "Defaults" && m.Parameters.Count == 0 && m.HasBody && !m.IsStatic);
        if (defaults != null)
        {
            Repairs.Cleanup.LongBranches(defaults.Body);
            Instruction callApply = defaults.Body.Instructions.LastOrDefault(
                i => (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt) &&
                     i.Operand is MethodReference && ((MethodReference)i.Operand).Name == "ApplySettings");
            Instruction anchor = (callApply != null && callApply.Previous != null && callApply.Previous.OpCode == OpCodes.Ldarg_0)
                ? callApply.Previous
                : null;
            if (anchor != null)
            {
                var compRef = new TypeReference("UnityEngine", "Component", module, coreRef);
                var applyDefaults = new MethodReference("ApplyVitaDefaults", module.TypeSystem.Void, MakeVitaControlsRef(module))
                { HasThis = false };
                applyDefaults.Parameters.Add(new ParameterDefinition(compRef));

                ILProcessor il = defaults.Body.GetILProcessor();
                il.InsertBefore(anchor, il.Create(OpCodes.Call, isVita));
                il.InsertBefore(anchor, il.Create(OpCodes.Brfalse, anchor));
                il.InsertBefore(anchor, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(anchor, il.Create(OpCodes.Call, applyDefaults));
                changed.Add(defaults);
                log.Add(Tag + " hooked OptionsMenu::Defaults() -> VitaControls.ApplyVitaDefaults on Vita");
                hits++;
            }
        }

        // 7-8. OptionsMenu::Load() and OptionsMenu::Defaults(): immediately after native Screen.get_resolutions()
        //      enumeration finishes, seed 960x544 and clamp selectedRes if empty on Vita so subsequent list
        //      indexing never throws ArgumentOutOfRangeException.
        var compRefRes = new TypeReference("UnityEngine", "Component", module, coreRef);
        var ensureRes = new MethodReference("EnsureVitaResolutions", module.TypeSystem.Void, MakeVitaControlsRef(module))
        { HasThis = false };
        ensureRes.Parameters.Add(new ParameterDefinition(compRefRes));

        foreach (string resMethodName in new[] { "Load", "Defaults" })
        {
            MethodDefinition rm = om.Methods.FirstOrDefault(
                m => m.Name == resMethodName && m.Parameters.Count == 0 && m.HasBody && !m.IsStatic);
            if (rm == null) continue;
            Repairs.Cleanup.LongBranches(rm.Body);
            var insns = rm.Body.Instructions;
            int getResIdx = -1;
            for (int i = 0; i < insns.Count; i++)
            {
                var mr = insns[i].Operand as MethodReference;
                if (mr != null && mr.DeclaringType.FullName == "UnityEngine.Screen" && mr.Name == "get_resolutions")
                {
                    getResIdx = i;
                    break;
                }
            }
            Instruction loopExit = null;
            if (getResIdx >= 0)
            {
                for (int i = getResIdx + 1; i < insns.Count && i < getResIdx + 20; i++)
                {
                    if ((insns[i].OpCode == OpCodes.Brtrue || insns[i].OpCode == OpCodes.Brtrue_S ||
                         insns[i].OpCode == OpCodes.Brfalse || insns[i].OpCode == OpCodes.Brfalse_S) &&
                        insns[i].Operand is Instruction)
                    {
                        loopExit = (Instruction)insns[i].Operand;
                        break;
                    }
                }
            }
            if (loopExit != null && loopExit.Next != null)
            {
                // Insert immediately AFTER the loop-exit landing nop so both the exit branch and
                // fallthrough execute EnsureVitaResolutions(this) before indexing resolutions[].
                Instruction afterExit = loopExit.Next;
                ILProcessor il = rm.Body.GetILProcessor();
                il.InsertBefore(afterExit, il.Create(OpCodes.Call, isVita));
                il.InsertBefore(afterExit, il.Create(OpCodes.Brfalse, afterExit));
                il.InsertBefore(afterExit, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(afterExit, il.Create(OpCodes.Call, ensureRes));
                changed.Add(rm);
                log.Add(Tag + " guarded OptionsMenu::" + resMethodName + "() -> VitaControls.EnsureVitaResolutions after Screen.resolutions");
                hits++;
            }
        }

        // 9. OptionsMenu::UpdateResBox(): guard resolutions[] / selectedRes at entry on Vita.
        MethodDefinition updateResBox = om.Methods.FirstOrDefault(
            m => m.Name == "UpdateResBox" && m.Parameters.Count == 0 && m.HasBody && !m.IsStatic);
        if (updateResBox != null)
        {
            Repairs.Cleanup.LongBranches(updateResBox.Body);
            Instruction first = updateResBox.Body.Instructions[0];
            ILProcessor il = updateResBox.Body.GetILProcessor();
            il.InsertBefore(first, il.Create(OpCodes.Call, isVita));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Call, ensureRes));
            changed.Add(updateResBox);
            log.Add(Tag + " guarded OptionsMenu::UpdateResBox() -> VitaControls.EnsureVitaResolutions on Vita");
            hits++;
        }

        // 10-11. OptionsMenu::nextScale() and lastScale(): cycle Vita 3D Resolution mode (0/2).
        var cycleScale = new MethodReference("CycleVitaRenderMode", module.TypeSystem.Void, MakeVitaControlsRef(module))
        { HasThis = false };
        cycleScale.Parameters.Add(new ParameterDefinition(compRefRes));
        cycleScale.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        foreach (KeyValuePair<string, int> kv in new[] { new KeyValuePair<string, int>("nextScale", 1), new KeyValuePair<string, int>("lastScale", -1) })
        {
            MethodDefinition sm = om.Methods.FirstOrDefault(
                m => m.Name == kv.Key && m.Parameters.Count == 0 && m.HasBody && !m.IsStatic);
            if (sm == null) continue;
            Repairs.Cleanup.LongBranches(sm.Body);
            Instruction first = sm.Body.Instructions[0];
            ILProcessor il = sm.Body.GetILProcessor();
            il.InsertBefore(first, il.Create(OpCodes.Call, isVita));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(kv.Value > 0 ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_M1));
            il.InsertBefore(first, il.Create(OpCodes.Call, cycleScale));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
            changed.Add(sm);
            log.Add(Tag + " hooked OptionsMenu::" + kv.Key + "() -> VitaControls.CycleVitaRenderMode(" + kv.Value + ") on Vita");
            hits++;
        }

        // 12. OptionsMenu::Load(): restore saved Vita fitMode and 3D Resolution mode IMMEDIATELY BEFORE
        //     OptionsMenu::ApplySettings() so Load()'s desktop resolution width >= scale*640 guard never
        //     clamps saved scale=2 back to 0 and clobbers settings.ini via ApplySettings()->SaveChanges().
        MethodDefinition loadOpt = om.Methods.FirstOrDefault(
            m => m.Name == "Load" && m.Parameters.Count == 0 && m.HasBody && !m.IsStatic);
        if (loadOpt != null)
        {
            Repairs.Cleanup.LongBranches(loadOpt.Body);
            var insns = loadOpt.Body.Instructions;
            Instruction applyAnchor = null;
            for (int i = 1; i < insns.Count; i++)
            {
                var mr = insns[i].Operand as MethodReference;
                if (mr != null && mr.Name == "ApplySettings" && insns[i - 1].OpCode == OpCodes.Ldarg_0)
                {
                    applyAnchor = insns[i - 1];
                    break;
                }
            }
            if (applyAnchor != null)
            {
                var onOptLoaded = new MethodReference("OnOptionsLoaded", module.TypeSystem.Void, MakeVitaControlsRef(module))
                { HasThis = false };
                onOptLoaded.Parameters.Add(new ParameterDefinition(compRefRes));

                // Mutate applyAnchor to Nop so any branch targeting it enters the Vita guard before ApplySettings().
                applyAnchor.OpCode = OpCodes.Nop;
                applyAnchor.Operand = null;

                ILProcessor il = loadOpt.Body.GetILProcessor();
                Instruction resumeApply = il.Create(OpCodes.Ldarg_0);
                Instruction cursor = applyAnchor;
                foreach (Instruction ins in new[]
                    {
                        il.Create(OpCodes.Call, isVita),
                        il.Create(OpCodes.Brfalse, resumeApply),
                        il.Create(OpCodes.Ldarg_0),
                        il.Create(OpCodes.Call, onOptLoaded),
                        resumeApply,
                    })
                {
                    il.InsertAfter(cursor, ins);
                    cursor = ins;
                }
                changed.Add(loadOpt);
                log.Add(Tag + " hooked OptionsMenu::Load() pre-ApplySettings -> VitaControls.OnOptionsLoaded on Vita");
                hits++;
            }
        }

        // 13. OptionsMenu::ToggleFog(): on Vita, toggle repurposed Row 2 "FPS Cap" (60 FPS <-> 30 FPS)
        //     instead of toggling Volumetric Fog.
        MethodDefinition toggleFog = om.Methods.FirstOrDefault(
            m => m.Name == "ToggleFog" && m.Parameters.Count == 0 && m.HasBody && !m.IsStatic);
        if (toggleFog != null)
        {
            var toggleFps = new MethodReference("ToggleVitaFpsCap", module.TypeSystem.Void, MakeVitaControlsRef(module))
            { HasThis = false };
            toggleFps.Parameters.Add(new ParameterDefinition(compRefRes));

            Repairs.Cleanup.LongBranches(toggleFog.Body);
            Instruction first = toggleFog.Body.Instructions[0];
            ILProcessor il = toggleFog.Body.GetILProcessor();
            il.InsertBefore(first, il.Create(OpCodes.Call, isVita));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Call, toggleFps));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
            changed.Add(toggleFog);
            log.Add(Tag + " hooked OptionsMenu::ToggleFog() -> VitaControls.ToggleVitaFpsCap on Vita");
            hits++;
        }

        // 14. Restore the Vita FPS cap and fog quality values after stock refreshLabels().
        MethodDefinition refreshLabels = om.Methods.FirstOrDefault(
            m => m.Name == "refreshLabels" && m.Parameters.Count == 0 && m.HasBody && !m.IsStatic);
        if (refreshLabels != null)
        {
            var refreshVita = new MethodReference("RefreshVitaGraphicsLabels", module.TypeSystem.Void, MakeVitaControlsRef(module))
            { HasThis = false };
            refreshVita.Parameters.Add(new ParameterDefinition(compRefRes));
            if (AppendVitaBeforeRet(refreshLabels, isVita, il => new[]
                {
                    il.Create(OpCodes.Ldarg_0),
                    il.Create(OpCodes.Call, refreshVita),
                }))
            {
                changed.Add(refreshLabels);
                log.Add(Tag + " hooked OptionsMenu::refreshLabels() -> VitaControls.RefreshVitaGraphicsLabels on Vita");
                hits++;
            }
        }

        // 15. Both arrows and confirm invoke ToggleMirrors on Graphics/Reflections. Match
        //     OptionsController's non-autofire left press, advancing on right or confirm.
        MethodDefinition toggleMirrors = om.Methods.FirstOrDefault(
            m => m.Name == "ToggleMirrors" && m.Parameters.Count == 0 && m.HasBody && !m.IsStatic);
        if (toggleMirrors != null)
        {
            FieldDefinition input = HotField(module.GetType("PlayerState"), "input");
            FieldDefinition left = HotField(module.GetType("CharacterAction"), "uiLeft");
            FieldDefinition pressed = HotField(module.GetType("CharacterAction/PlayerAction"), "WasPressed");
            if (!input.IsStatic || input.FieldType.FullName != left.DeclaringType.FullName ||
                left.IsStatic || left.FieldType.FullName != pressed.DeclaringType.FullName ||
                pressed.IsStatic || pressed.FieldType.MetadataType != MetadataType.Boolean)
            {
                errors.Add(Tag + ": unexpected PlayerState.input.uiLeft.WasPressed layout");
                return hits;
            }

            var cycleFog = new MethodReference("CycleVitaFogQuality", module.TypeSystem.Void, MakeVitaControlsRef(module))
            { HasThis = false };
            cycleFog.Parameters.Add(new ParameterDefinition(compRefRes));
            cycleFog.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));

            Repairs.Cleanup.LongBranches(toggleMirrors.Body);
            Instruction first = toggleMirrors.Body.Instructions[0];
            ILProcessor il = toggleMirrors.Body.GetILProcessor();
            Instruction forward = il.Create(OpCodes.Ldc_I4_1);
            Instruction cycle = il.Create(OpCodes.Call, cycleFog);
            il.InsertBefore(first, il.Create(OpCodes.Call, isVita));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldsfld, input));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, forward));
            il.InsertBefore(first, il.Create(OpCodes.Ldsfld, input));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, left));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, forward));
            il.InsertBefore(first, il.Create(OpCodes.Ldsfld, input));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, left));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, pressed));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, forward));
            il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_M1));
            il.InsertBefore(first, il.Create(OpCodes.Br, cycle));
            il.InsertBefore(first, forward);
            il.InsertBefore(first, cycle);
            il.InsertBefore(first, il.Create(OpCodes.Ret));
            changed.Add(toggleMirrors);
            log.Add(Tag + " hooked OptionsMenu::ToggleMirrors() -> VitaControls.CycleVitaFogQuality on Vita");
            hits++;
        }

        if (hits != 15)
            errors.Add(Tag + ": expected 15 OptionsMenu hooks (ApplySettings+Setup+OnEnable+OnDisable+UpdateScale+Defaults+LoadRes+DefaultsRes+UpdateResBox+nextScale+lastScale+LoadPreApply+ToggleFog+refreshLabels+ToggleMirrors), patched " + hits);
        return hits;
    }

    // Preserve the localization key alongside its translation for the repurposed Graphics rows.
    // Only OptionsHintBox should see these overrides. Leave the global Localizer untouched.
    static int HookOptionsHintsVita(
        ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        TypeDefinition box = module.GetType("OptionsHintBox");
        if (box == null) { errors.Add(Tag + ": no type OptionsHintBox"); return 0; }
        var format = new MethodReference("FormatGraphicsHint", module.TypeSystem.String, MakeVitaControlsRef(module))
        { HasThis = false };
        format.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));
        format.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));

        int hits = 0;
        // The rebind panel's optional hint box has navigation but no text
        // target. Skip its subscription and updates, leaving wired boxes intact.
        var text = box.Fields.FirstOrDefault(f => f.Name == "text" && f.FieldType.FullName == "TMPro.TextMeshPro");
        if (text == null) { errors.Add(Tag + ": missing OptionsHintBox::text"); return 0; }
        foreach (string name in new[] { "OnEnable", "Update" })
        {
            var method = box.Methods.FirstOrDefault(m => m.Name == name && m.HasBody && !m.IsStatic);
            if (method == null) { errors.Add(Tag + ": missing OptionsHintBox::" + name); continue; }
            var first = method.Body.Instructions[0];
            Insert(method, first, Instruction.Create(OpCodes.Call, MakeIsVitaRef(module)),
                Instruction.Create(OpCodes.Brfalse, first), Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Ldfld, text), Instruction.Create(OpCodes.Brtrue, first),
                Instruction.Create(OpCodes.Ret));
            changed.Add(method);
            hits++;
        }
        foreach (string name in new[] { "Update", "languageChanged" })
        {
            MethodDefinition method = box.Methods.FirstOrDefault(m => m.Name == name && m.HasBody && !m.IsStatic);
            if (method == null) { errors.Add(Tag + ": missing OptionsHintBox::" + name); continue; }
            var calls = method.Body.Instructions.Where(i => i.OpCode == OpCodes.Call &&
                i.Operand is MethodReference &&
                ((MethodReference)i.Operand).FullName == "System.String Localizer::Get(System.String)").ToArray();
            if (calls.Length != 2)
            {
                errors.Add(Tag + ": expected 2 Localizer.Get calls in OptionsHintBox::" + name + ", found " + calls.Length);
                continue;
            }
            Repairs.Cleanup.LongBranches(method.Body);
            ILProcessor il = method.Body.GetILProcessor();
            foreach (Instruction call in calls)
            {
                // Keep any branches to the original instruction pointing at the start of the sequence.
                Instruction lookup = il.Create(OpCodes.Call, (MethodReference)call.Operand);
                call.OpCode = OpCodes.Dup;
                call.Operand = null;
                il.InsertAfter(call, lookup);
                il.InsertAfter(lookup, il.Create(OpCodes.Call, format));
                hits++;
            }
            changed.Add(method);
            log.Add(Tag + " hooked OptionsHintBox::" + name + " -> VitaControls.FormatGraphicsHint");
        }
        return hits;
    }

    // 1) Force FogMirrorManager::setFog(bool) arg0 to false on Vita so OptionsMenu::Defaults() (which calls
    //    setFog(true) before ApplyVitaDefaults) can never momentarily enable volumetric fog or disable imposters.
    // 2) Short-circuit PlatformSpecificSettings/<SetFps>*::MoveNext() to return false on Vita so its coroutine
    //    can never overwrite QualitySettings.vSyncCount or call Screen.SetResolution.
    static int GuardFogAndPlatformFpsOnVita(
        ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        MethodReference isVita = MakeIsVitaRef(module);
        int hits = 0;

        TypeDefinition fmm = module.GetType("FogMirrorManager");
        MethodDefinition setFog = fmm == null ? null : fmm.Methods.FirstOrDefault(
            m => m.Name == "setFog" && m.IsStatic && m.Parameters.Count == 1 && m.HasBody);
        if (setFog != null)
        {
            Repairs.Cleanup.LongBranches(setFog.Body);
            Instruction first = setFog.Body.Instructions[0];
            ILProcessor il = setFog.Body.GetILProcessor();
            il.InsertBefore(first, il.Create(OpCodes.Call, isVita));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_0));
            il.InsertBefore(first, il.Create(OpCodes.Starg, setFog.Parameters[0]));
            // The first list gets fogEnabled and its fallback list gets !fogEnabled.
            // Leave the fallback visible unless its matching stack was replaced.
            var setters = setFog.Body.Instructions.Where(ins =>
                ins.OpCode == OpCodes.Callvirt &&
                Convert.ToString(ins.Operand) == "System.Void UnityEngine.GameObject::SetActive(System.Boolean)").ToArray();
            const string fogFlag = "System.Boolean FogMirrorManager::fogEnabled";
            if (setters.Length != 2 || setters[0].Previous.OpCode != OpCodes.Ldsfld ||
                Convert.ToString(setters[0].Previous.Operand) != fogFlag ||
                setters[1].Previous.OpCode != OpCodes.Ceq ||
                setters[1].Previous.Previous.OpCode != OpCodes.Ldc_I4_0 ||
                setters[1].Previous.Previous.Previous.OpCode != OpCodes.Ldsfld ||
                Convert.ToString(setters[1].Previous.Previous.Previous.Operand) != fogFlag)
                errors.Add(Tag + ": expected regular and inverse fog activations in FogMirrorManager.setFog");
            else
            {
                for (int i = 0; i < setters.Length; ++i)
                {
                    var setActive = (MethodReference)setters[i].Operand;
                    string name = i == 0 ? "SetHeightFogActive" : "SetFogImposterActive";
                    var hook = new MethodReference(name, module.TypeSystem.Void, isVita.DeclaringType);
                    hook.Parameters.Add(new ParameterDefinition(setActive.DeclaringType));
                    hook.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));
                    setters[i].OpCode = OpCodes.Call;
                    setters[i].Operand = hook;
                }
            }
            changed.Add(setFog);
            log.Add(Tag + " guarded FogMirrorManager::setFog(bool) to force false on Vita");
            hits++;
        }

        TypeDefinition pss = module.GetType("PlatformSpecificSettings");
        TypeDefinition setFpsState = pss == null ? null : pss.NestedTypes.FirstOrDefault(
            nt => nt.Name.StartsWith("<SetFps>", StringComparison.Ordinal));
        MethodDefinition moveNext = setFpsState == null ? null : setFpsState.Methods.FirstOrDefault(
            m => m.Name == "MoveNext" && m.Parameters.Count == 0 && m.HasBody &&
                 m.ReturnType.FullName == "System.Boolean");
        if (moveNext != null)
        {
            Repairs.Cleanup.LongBranches(moveNext.Body);
            Instruction first = moveNext.Body.Instructions[0];
            ILProcessor il = moveNext.Body.GetILProcessor();
            il.InsertBefore(first, il.Create(OpCodes.Call, isVita));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_0));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
            changed.Add(moveNext);
            log.Add(Tag + " guarded " + setFpsState.FullName + "::MoveNext() on Vita");
            hits++;
        }

        if (hits != 2)
            errors.Add(Tag + ": expected 2 fog/platform-fps guards (FogMirrorManager.setFog + PlatformSpecificSettings.<SetFps>.MoveNext), patched " + hits);
        return hits;
    }

    static bool AppendVitaBeforeRet(
        MethodDefinition method, MethodReference isVita, Func<ILProcessor, Instruction[]> emitBody)
    {
        if (method == null || !method.HasBody) return false;
        Repairs.Cleanup.LongBranches(method.Body);
        List<Instruction> rets = method.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToList();
        if (rets.Count == 0) return false;

        ILProcessor il = method.Body.GetILProcessor();
        foreach (Instruction ret in rets)
        {
            // Keep the original Ret instruction object as a Nop so every incoming branch
            // targeting Ret flows through the Vita guard before returning.
            ret.OpCode = OpCodes.Nop;
            ret.Operand = null;

            Instruction newRet = il.Create(OpCodes.Ret);
            Instruction[] bodyInsns = emitBody(il);
            Instruction cursor = ret;

            Instruction callVita = il.Create(OpCodes.Call, isVita);
            il.InsertAfter(cursor, callVita);
            cursor = callVita;

            Instruction brSkip = il.Create(OpCodes.Brfalse, newRet);
            il.InsertAfter(cursor, brSkip);
            cursor = brSkip;

            for (int i = 0; i < bodyInsns.Length; i++)
            {
                il.InsertAfter(cursor, bodyInsns[i]);
                cursor = bodyInsns[i];
            }
            il.InsertAfter(cursor, newRet);
        }
        return true;
    }

    static int HookVitaScaling(
        ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        TypeDefinition sf = module.GetType("SettingsFile");
        TypeDefinition sm = module.GetType("ScalingManager");
        TypeDefinition spp = module.GetType("ScalePPCamera");
        if (sf == null || sm == null || spp == null)
        {
            errors.Add(Tag + ": SettingsFile, ScalingManager, or ScalePPCamera missing");
            return 0;
        }

        AssemblyNameReference coreRef = module.AssemblyReferences.FirstOrDefault(
            r => string.Equals(r.Name, "UnityEngine.CoreModule", StringComparison.OrdinalIgnoreCase));
        if (coreRef == null)
        {
            errors.Add(Tag + ": no UnityEngine.CoreModule ref for ScalePPCamera");
            return 0;
        }

        FieldDefinition fFit = sf.Fields.FirstOrDefault(f => f.Name == "fit" && f.IsStatic);
        FieldDefinition fScale = sf.Fields.FirstOrDefault(f => f.Name == "scale" && f.IsStatic);
        FieldDefinition fScalingType = sm.Fields.FirstOrDefault(f => f.Name == "scalingType" && f.IsStatic);
        FieldDefinition fScaleMode = sm.Fields.FirstOrDefault(f => f.Name == "scaleMode" && f.IsStatic);
        if (fFit == null || fScale == null || fScalingType == null || fScaleMode == null)
        {
            errors.Add(Tag + ": SettingsFile.{fit,scale} or ScalingManager.{scalingType,scaleMode} missing");
            return 0;
        }

        MethodReference isVita = MakeIsVitaRef(module);
        int hits = 0;

        // 1. SettingsFile::.cctor(): default SettingsFile.fit = 1 (Letterboxed) and scale = 0 (640x360) on Vita
        //    before settings.ini is created or read; LoadSettings() still overwrites them with saved values.
        MethodDefinition sfCctor = sf.Methods.FirstOrDefault(m => m.Name == ".cctor" && m.HasBody);
        if (AppendVitaBeforeRet(sfCctor, isVita, il => new[]
            {
                il.Create(OpCodes.Ldc_I4_1),
                il.Create(OpCodes.Stsfld, fFit),
                il.Create(OpCodes.Ldc_I4_0),
                il.Create(OpCodes.Stsfld, fScale),
            }))
        {
            changed.Add(sfCctor);
            log.Add(Tag + " hooked SettingsFile::.cctor() -> default fit = 1, scale = 0 on Vita");
            hits++;
        }

        // 2. ScalingManager::.cctor(): default ScalingManager.scalingType = 1 (Letterboxed) and scaleMode = 0 on Vita.
        MethodDefinition smCctor = sm.Methods.FirstOrDefault(m => m.Name == ".cctor" && m.HasBody);
        if (AppendVitaBeforeRet(smCctor, isVita, il => new[]
            {
                il.Create(OpCodes.Ldc_I4_1),
                il.Create(OpCodes.Stsfld, fScalingType),
                il.Create(OpCodes.Ldc_I4_0),
                il.Create(OpCodes.Stsfld, fScaleMode),
            }))
        {
            changed.Add(smCctor);
            log.Add(Tag + " hooked ScalingManager::.cctor() -> default scalingType = 1, scaleMode = 0 on Vita");
            hits++;
        }

        // 3. SettingsFile::LoadSettings(): seed SettingsFile.fit = 1 and scale = 0 at entry on Vita so profile
        //    switches or missing keys never inherit another profile's mode, then on exit apply loaded values
        //    and enforce Vita low-spec graphics toggles.
        MethodDefinition loadSettings = sf.Methods.FirstOrDefault(
            m => m.Name == "LoadSettings" && m.Parameters.Count == 0 && m.HasBody);
        var onLoaded = new MethodReference("OnSettingsLoaded", module.TypeSystem.Void, MakeVitaControlsRef(module))
        { HasThis = false };
        if (loadSettings != null && loadSettings.HasBody && loadSettings.Body.Instructions.Count > 0)
        {
            Repairs.Cleanup.LongBranches(loadSettings.Body);
            Instruction first = loadSettings.Body.Instructions[0];
            ILProcessor il = loadSettings.Body.GetILProcessor();
            il.InsertBefore(first, il.Create(OpCodes.Call, isVita));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_1));
            il.InsertBefore(first, il.Create(OpCodes.Stsfld, fFit));
            il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_0));
            il.InsertBefore(first, il.Create(OpCodes.Stsfld, fScale));
            if (AppendVitaBeforeRet(loadSettings, isVita, il2 => new[] { il2.Create(OpCodes.Call, onLoaded) }))
            {
                changed.Add(loadSettings);
                log.Add(Tag + " hooked SettingsFile::LoadSettings() -> seed fit=1/scale=0 on entry + VitaControls.OnSettingsLoaded on exit");
                hits++;
            }
        }

        // 4. ScalePPCamera::Update(): on Vita, intercept right before the tail `if (tex.filterMode != Point)
        //    tex.filterMode = Point` block so Vita avoids resetting MainScreen to Point every frame (which would
        //    bump texture_state_generation() twice per frame when Sharp-Bilinear uses Bilinear), and delegate
        //    final presentation (Sharp-Bilinear / Point) to VitaControls.ApplyScalePPCameraPost.
        MethodDefinition sppUpdate = spp.Methods.FirstOrDefault(
            m => m.Name == "Update" && m.Parameters.Count == 0 && m.HasBody && !m.IsStatic);
        if (sppUpdate != null)
        {
            Repairs.Cleanup.LongBranches(sppUpdate.Body);
            var insns = sppUpdate.Body.Instructions;
            Instruction filterAnchor = null;
            for (int i = 2; i < insns.Count; i++)
            {
                var mr = insns[i].Operand as MethodReference;
                if (mr != null && mr.Name == "get_filterMode" &&
                    insns[i - 1].OpCode == OpCodes.Ldfld &&
                    insns[i - 2].OpCode == OpCodes.Ldarg_0)
                {
                    filterAnchor = insns[i - 2];
                    break;
                }
            }
            if (filterAnchor != null)
            {
                var compRef = new TypeReference("UnityEngine", "Component", module, coreRef);
                var postScalePP = new MethodReference("ApplyScalePPCameraPost", module.TypeSystem.Void, MakeVitaControlsRef(module))
                { HasThis = false };
                postScalePP.Parameters.Add(new ParameterDefinition(compRef));

                // Mutate filterAnchor (target of the skip-scale branch) to Nop so both fallthrough and
                // branch-taken paths enter the Vita guard, while PC falls straight into the recreated Ldarg_0.
                filterAnchor.OpCode = OpCodes.Nop;
                filterAnchor.Operand = null;

                ILProcessor il = sppUpdate.Body.GetILProcessor();
                Instruction pcResume = il.Create(OpCodes.Ldarg_0);
                Instruction cursor = filterAnchor;
                foreach (Instruction ins in new[]
                    {
                        il.Create(OpCodes.Call, isVita),
                        il.Create(OpCodes.Brfalse, pcResume),
                        il.Create(OpCodes.Ldarg_0),
                        il.Create(OpCodes.Call, postScalePP),
                        il.Create(OpCodes.Ret),
                        pcResume,
                    })
                {
                    il.InsertAfter(cursor, ins);
                    cursor = ins;
                }
                changed.Add(sppUpdate);
                log.Add(Tag + " hooked ScalePPCamera::Update() filter tail -> VitaControls.ApplyScalePPCameraPost on Vita");
                hits++;
            }
        }

        if (hits != 4)
            errors.Add(Tag + ": expected 4 Vita scaling hooks (SettingsFile..cctor+ScalingManager..cctor+LoadSettings+ScalePPCamera.Update), patched " + hits);
        return hits;
    }

    static int RedirectGetJoystickNames(
        ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        var getNames = new MethodReference(
            "GetJoystickNames", new ArrayType(module.TypeSystem.String), MakeVitaRuntimeRef(module))
        { HasThis = false };

        int hits = 0;
        foreach (TypeDefinition t in AssemblyRefs.AllTypes(module.Types))
        {
            foreach (MethodDefinition m in t.Methods)
            {
                if (!m.HasBody) continue;
                bool touched = false;
                foreach (Instruction ins in m.Body.Instructions)
                {
                    if (ins.OpCode != OpCodes.Call && ins.OpCode != OpCodes.Callvirt) continue;
                    var mr = ins.Operand as MethodReference;
                    if (mr != null && mr.DeclaringType.FullName == "UnityEngine.Input" &&
                        mr.Name == "GetJoystickNames" && mr.Parameters.Count == 0)
                    {
                        ins.OpCode = OpCodes.Call;
                        ins.Operand = getNames;
                        hits++;
                        touched = true;
                    }
                }
                if (touched) changed.Add(m);
            }
        }
        if (hits == 0)
            errors.Add(Tag + ": no UnityEngine.Input::GetJoystickNames calls found in Rewired_Core");
        else
            log.Add(Tag + " redirected " + hits + " Input.GetJoystickNames() call(s) to VitaRuntime.GetJoystickNames()");
        return hits;
    }

    static int HookRewiredDisableKeyboard(
        ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        TypeDefinition cfg = module.GetType("Rewired.Data.ConfigVars");
        MethodDefinition m = cfg == null ? null : cfg.Methods.FirstOrDefault(
            x => x.Name == "GetPlatformVar_disableKeyboard" && !x.HasParameters && x.HasBody);
        if (m == null) { errors.Add(Tag + ": no ConfigVars::GetPlatformVar_disableKeyboard"); return 0; }

        MethodReference isVita = MakeIsVitaRef(module);
        Repairs.Cleanup.LongBranches(m.Body);
        Instruction first = m.Body.Instructions[0];
        ILProcessor il = m.Body.GetILProcessor();
        il.InsertBefore(first, il.Create(OpCodes.Call, isVita));
        il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
        il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_1));
        il.InsertBefore(first, il.Create(OpCodes.Ret));
        changed.Add(m);
        log.Add(Tag + " hooked ConfigVars::GetPlatformVar_disableKeyboard -> true on Vita");
        return 1;
    }

    static int HookRewiredMouseSkip(
        ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        int n = 0;
        n += GuardVoidOnVita(module, "Rewired.UnityUnifiedMouseSource", "UpdateInputData", 1, changed, log, errors);
        n += GuardVoidOnVita(module, "Rewired.ThreadSafeUnityInput", "Update", 0, changed, log, errors);
        TypeDefinition tsui = module.GetType("Rewired.ThreadSafeUnityInput");
        TypeDefinition mouseTd = tsui == null ? null : tsui.NestedTypes.FirstOrDefault(t => t.Name == "Mouse");
        MethodDefinition mUpd = mouseTd == null ? null : mouseTd.Methods.FirstOrDefault(
            x => x.Name == "Update" && x.Parameters.Count == 0 && x.HasBody);
        if (mUpd != null)
        {
            PrependVoidGuard(module, mUpd);
            changed.Add(mUpd);
            log.Add(Tag + " guarded Rewired.ThreadSafeUnityInput/Mouse::Update() on Vita");
            n++;
        }
        TypeDefinition kbTd = tsui == null ? null : tsui.NestedTypes.FirstOrDefault(t => t.Name == "Keyboard");
        MethodDefinition kbUpd = kbTd == null ? null : kbTd.Methods.FirstOrDefault(
            x => x.Name == "Update" && x.Parameters.Count == 0 && x.HasBody);
        if (kbUpd != null)
        {
            PrependVoidGuard(module, kbUpd);
            changed.Add(kbUpd);
            log.Add(Tag + " guarded Rewired.ThreadSafeUnityInput/Keyboard::Update() on Vita");
            n++;
        }
        TypeDefinition ctrlTd = module.GetType("Rewired.Controller");
        MethodDefinition getEn = ctrlTd == null ? null : ctrlTd.Methods.FirstOrDefault(
            x => x.Name == "get_enabled" && !x.IsStatic && x.Parameters.Count == 0 && x.HasBody);
        FieldDefinition fType = ctrlTd == null ? null : ctrlTd.Fields.FirstOrDefault(f => f.Name == "_type");
        if (getEn != null && fType != null)
        {
            MethodReference isVita = MakeIsVitaRef(module);
            Repairs.Cleanup.LongBranches(getEn.Body);
            Instruction first = getEn.Body.Instructions[0];
            ILProcessor il = getEn.Body.GetILProcessor();
            il.InsertBefore(first, il.Create(OpCodes.Call, isVita));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, fType));
            il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_1)); // ControllerType.Mouse == 1
            il.InsertBefore(first, il.Create(OpCodes.Bne_Un, first));
            il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_0));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
            changed.Add(getEn);
            log.Add(Tag + " disabled Rewired.Mouse in Controller::get_enabled() on Vita");
            n++;
        }
        return n;
    }

    static int HookRewiredUnityInputHelper(
        ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        TypeDefinition helper = module.GetType("Rewired.UnityInputHelper");
        if (helper == null)
        {
            errors.Add(Tag + ": no type Rewired.UnityInputHelper");
            return 0;
        }

        TypeReference vrType = MakeVitaRuntimeRef(module);

        var tryGetAxis = new MethodReference("TryGetAxis", module.TypeSystem.Boolean, vrType) { HasThis = false };
        tryGetAxis.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        tryGetAxis.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        tryGetAxis.Parameters.Add(new ParameterDefinition(new ByReferenceType(module.TypeSystem.Single)));

        var tryGetButton = new MethodReference("TryGetButton", module.TypeSystem.Boolean, vrType) { HasThis = false };
        tryGetButton.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        tryGetButton.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        tryGetButton.Parameters.Add(new ParameterDefinition(new ByReferenceType(module.TypeSystem.Boolean)));

        int hits = 0;
        hits += PrependTryHook(helper, "GetJoystickAxisValueByJoystickId", true, tryGetAxis, module.TypeSystem.Single, changed);
        hits += PrependTryHook(helper, "GetJoystickAxisRawValueByJoystickId", true, tryGetAxis, module.TypeSystem.Single, changed);
        hits += PrependTryHook(helper, "GetJoystickAxisValueByJoystickIndex", false, tryGetAxis, module.TypeSystem.Single, changed);
        hits += PrependTryHook(helper, "GetJoystickAxisRawValueByJoystickIndex", false, tryGetAxis, module.TypeSystem.Single, changed);
        hits += PrependTryHook(helper, "GetJoystickButtonValueByJoystickId", true, tryGetButton, module.TypeSystem.Boolean, changed);
        hits += PrependTryHook(helper, "GetJoystickButtonValueByJoystickIndex", false, tryGetButton, module.TypeSystem.Boolean, changed);

        if (hits != 6)
            errors.Add(Tag + ": expected 6 UnityInputHelper hooks, patched " + hits);
        else
            log.Add(Tag + " hooked 6 Rewired.UnityInputHelper joystick getters via VitaRuntime.TryGet{Axis,Button}");
        return hits;
    }

    // Trims per-frame managed overhead inside Rewired.InputManager.Update on Vita while preserving
    // 100% of gamepad, rear-touch L2/R2, long/timed-press, layout-switch, and ControlMapper behavior:
    //   1. Replaces the 29-axis UnityJoystick raw polling loop with VitaRuntime.PollVitaJoystickRawAxes
    //      (6 physical Vita axes + 2 rear-touch axes).
    //   2. Guards Player/ControllerHelper custom-controller map updates (SIGNALIS uses 0 CustomControllers).
    //   3. Guards the 371-IL double-press state machine (0 GetButtonDoublePress* callers in SIGNALIS).
    //   4. Settled-idle CoreInputManager::Update fast-out on Vita (keeps ActionData static time/frame synced).
    //      Note: ActionData::HcSucfwIrCvxYMiQJPHNbjVGaGW(false) is intentionally NOT early-returned:
    //      stock transitions state 2->1 and prevState 2->1 while stamping lastUpdateFrame before its own
    //      immediate `if (!hasInput) return;`. Skipping that stamp causes EndUpdate (KHYtcb...) to call
    //      roAugCmsv...(false) -> state = 2, making prevState == 2 set clearDown and eat the first press!
    static int HookRewiredHotPaths(
        ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        int n = 0;

        // 1. UnityJoystick 29-axis raw poller + selective axis/button map update fast path.
        TypeDefinition uisTd = module.GetType("ZpmijvYLlfoeyrwRFxAigEqvAXD");
        TypeDefinition joyTd = uisTd == null ? null : uisTd.NestedTypes.FirstOrDefault(
            t => t.Name == "SLKbGxbefIoyxmTrdMqskCIkfAEg");
        MethodDefinition joyUpd = joyTd == null ? null : joyTd.Methods.FirstOrDefault(
            x => x.Name == "Update" && !x.IsStatic && !x.HasParameters && x.HasBody);
        FieldDefinition fJoyId = joyTd == null ? null : joyTd.Fields.FirstOrDefault(
            f => f.Name == "pqTtSCngKtHengXqufyfMylPsXx" && f.FieldType.MetadataType == MetadataType.Int32);
        FieldDefinition fRawAxes = joyTd == null ? null : joyTd.Fields.FirstOrDefault(
            f => f.Name == "rWiAWVoJTMblSocoQCxNUicQsuo" && f.FieldType.IsArray);
        FieldDefinition fAxisCal = joyTd == null ? null : joyTd.Fields.FirstOrDefault(
            f => f.Name == "QiTJClSjNxhpvsohfEtfXmPbhMjA" && f.FieldType.IsArray);
        if (joyUpd != null && fJoyId != null && fRawAxes != null && fAxisCal != null)
        {
            Repairs.Cleanup.LongBranches(joyUpd.Body);
            MethodReference axisMapCall = null;
            MethodReference btnMapCall = null;
            var instrs = joyUpd.Body.Instructions;
            for (int i = 0; i < instrs.Count; i++)
            {
                var mr = instrs[i].Operand as MethodReference;
                if (mr == null) continue;
                if (mr.Name == "zxqRxkJsyHvgUlYXlmVgsyIPGmZ") axisMapCall = mr;
                else if (mr.Name == "QLZdJmwnUkddZisUnLmixtMACSh") btnMapCall = mr;
            }
            if (axisMapCall != null && btnMapCall != null)
            {
                TypeReference vrType = MakeVitaRuntimeRef(module);
                var pollFast = new MethodReference("PollVitaJoystickFast", module.TypeSystem.Int32, vrType)
                {
                    HasThis = false
                };
                pollFast.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
                pollFast.Parameters.Add(new ParameterDefinition(new ArrayType(module.TypeSystem.Single)));
                pollFast.Parameters.Add(new ParameterDefinition(new ArrayType(module.TypeSystem.Boolean)));

                joyUpd.Body.InitLocals = true;
                var vFlags = new VariableDefinition(module.TypeSystem.Int32);
                joyUpd.Body.Variables.Add(vFlags);

                MethodReference isVita = MakeIsVitaRef(module);
                Instruction first = instrs[0];
                Instruction checkBtns = Instruction.Create(OpCodes.Ldloc, vFlags);
                Instruction vitaRet = Instruction.Create(OpCodes.Ret);
                ILProcessor il = joyUpd.Body.GetILProcessor();
                il.InsertBefore(first, il.Create(OpCodes.Call, isVita));
                il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(first, il.Create(OpCodes.Ldfld, fJoyId));
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(first, il.Create(OpCodes.Ldfld, fRawAxes));
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(first, il.Create(OpCodes.Ldfld, fAxisCal));
                il.InsertBefore(first, il.Create(OpCodes.Call, pollFast));
                il.InsertBefore(first, il.Create(OpCodes.Stloc, vFlags));
                il.InsertBefore(first, il.Create(OpCodes.Ldloc, vFlags));
                il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_1));
                il.InsertBefore(first, il.Create(OpCodes.And));
                il.InsertBefore(first, il.Create(OpCodes.Brfalse, checkBtns));
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(first, il.Create(OpCodes.Call, axisMapCall));
                il.InsertBefore(first, checkBtns);
                il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_2));
                il.InsertBefore(first, il.Create(OpCodes.And));
                il.InsertBefore(first, il.Create(OpCodes.Brfalse, vitaRet));
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(first, il.Create(OpCodes.Call, btnMapCall));
                il.InsertBefore(first, vitaRet);
                changed.Add(joyUpd);
                log.Add(Tag + " fast-pathed UnityJoystick::Update axis+button poll via VitaRuntime.PollVitaJoystickFast");
                n++;
            }
            else
            {
                errors.Add(Tag + ": missing zxqRxkJsyHvgUlYXlmVgsyIPGmZ / QLZdJmwnUkddZisUnLmixtMACSh in UnityJoystick::Update");
            }
        }
        else
        {
            errors.Add(Tag + ": missing UnityJoystick::Update members for Vita fast path");
        }

        // 1b. Invalidate Vita joystick poll cache whenever mapped arrays are cleared or joystick IDs change.
        var resetIdle = new MethodReference("ResetRewiredIdle", module.TypeSystem.Void, MakeVitaRuntimeRef(module))
        {
            HasThis = false
        };
        MethodDefinition joyClear = joyTd == null ? null : joyTd.Methods.FirstOrDefault(
            x => x.Name == "tBKrLfYPPsCTkwPzdLrcQWDVbK" && !x.IsStatic && !x.HasParameters && x.HasBody);
        MethodDefinition setJoyId = uisTd == null ? null : uisTd.Methods.FirstOrDefault(
            x => x.Name == "SetUnityJoystickId" && !x.IsStatic && x.Parameters.Count == 2 && x.HasBody);
        MethodDefinition setUnityId = joyTd == null ? null : joyTd.Methods.FirstOrDefault(
            x => x.Name == "set_unityId" && !x.IsStatic && x.Parameters.Count == 1 && x.HasBody);
        MethodDefinition[] resetTargets = { joyClear, setJoyId, setUnityId };
        int resetHits = 0;
        foreach (MethodDefinition rm in resetTargets)
        {
            if (rm == null) continue;
            Repairs.Cleanup.LongBranches(rm.Body);
            Instruction first = rm.Body.Instructions[0];
            Insert(rm, first,
                Instruction.Create(OpCodes.Call, MakeIsVitaRef(module)),
                Instruction.Create(OpCodes.Brfalse, first),
                Instruction.Create(OpCodes.Call, resetIdle));
            changed.Add(rm);
            resetHits++;
        }
        if (resetHits == 3)
        {
            log.Add(Tag + " hooked ResetRewiredIdle on UnityJoystick clear + SetUnityJoystickId + set_unityId");
            n += resetHits;
        }
        else
        {
            errors.Add(Tag + ": expected 3 Rewired reset hooks, patched " + resetHits);
        }

        // 2. Skip CustomController map evaluation per player on Vita (0 CustomControllers in SIGNALIS).
        TypeDefinition playerTd = module.GetType("Rewired.Player");
        TypeDefinition chTd = playerTd == null ? null : playerTd.NestedTypes.FirstOrDefault(
            t => t.Name == "ControllerHelper");
        MethodDefinition updCustom = chTd == null ? null : chTd.Methods.FirstOrDefault(
            x => x.Name == "INeSoLUJWFDoTUtbhkwwNjvgNuB" && !x.IsStatic && x.Parameters.Count == 1 && x.HasBody);
        if (updCustom != null)
        {
            PrependVoidGuard(module, updCustom);
            changed.Add(updCustom);
            log.Add(Tag + " guarded Player/ControllerHelper::INeSoLUJWFDoTUtbhkwwNjvgNuB (CustomControllers) on Vita");
            n++;
        }
        else
        {
            errors.Add(Tag + ": missing Player/ControllerHelper::INeSoLUJWFDoTUtbhkwwNjvgNuB");
        }

        // 3. Skip double-press detector state machine on Vita (0 GetButtonDoublePress* callers in game).
        n += GuardVoidOnVita(module, "AYsdKyoSdUZuLebsxarNdnEZZsG", "xozDTcGUrsCTUDmjINWIvPSceAOJ", 3, changed, log, errors);

        // 4. Settled-idle CoreInputManager::Update fast-out on Vita (keeps ActionData static time/frame synced).
        // Do NOT early-return ActionData::HcSucfwIrCvxYMiQJPHNbjVGaGW(false): stock already returns
        // immediately after updating lastUpdateFrame and settling state/prevState 2->1, whereas skipping
        // that stamp causes EndUpdate (KHYtcb...) to reset state = 2 and silently eat first button presses.
        TypeDefinition actTd = module.GetType("GPleNSRyMITftFHQfeXocMLFaCN");
        TypeDefinition coreMgrTd = module.GetType("rPqDGiaNrBrSNDKPFWLaHekLakh");
        MethodDefinition coreUpd = coreMgrTd == null ? null : coreMgrTd.Methods.FirstOrDefault(
            x => x.Name == "xozDTcGUrsCTUDmjINWIvPSceAOJ" && !x.IsStatic && x.Parameters.Count == 1 && x.HasBody);
        MethodDefinition syncActTime = actTd == null ? null : actTd.Methods.FirstOrDefault(
            x => x.Name == "HjRlhUiliGBbcJVqdBFyOCpEbevt" && x.IsStatic && x.Parameters.Count == 1 && x.HasBody);
        if (coreUpd != null && syncActTime != null)
        {
            var canSkip = new MethodReference("CanSkipIdleRewiredCore", module.TypeSystem.Boolean, MakeVitaRuntimeRef(module))
            {
                HasThis = false
            };
            canSkip.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));

            Repairs.Cleanup.LongBranches(coreUpd.Body);
            Instruction first = coreUpd.Body.Instructions[0];
            ILProcessor il = coreUpd.Body.GetILProcessor();
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_1));
            il.InsertBefore(first, il.Create(OpCodes.Call, canSkip));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_1));
            il.InsertBefore(first, il.Create(OpCodes.Call, syncActTime));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
            changed.Add(coreUpd);
            log.Add(Tag + " added Vita settled-idle fast-out to CoreInputManager::Update");
            n++;
        }
        else
        {
            errors.Add(Tag + ": missing CoreInputManager::Update or ActionData::HjRlhUiliGBbcJVqdBFyOCpEbevt");
        }

        return n;
    }

    static int PrependTryHook(
        TypeDefinition type, string methodName, bool oneBasedId,
        MethodReference tryMethod, TypeReference valType, ISet<MethodDefinition> changed)
    {
        MethodDefinition m = type.Methods.FirstOrDefault(
            x => x.Name == methodName && x.IsStatic && x.HasBody && x.Parameters.Count == 2);
        if (m == null) return 0;

        MethodBody body = m.Body;
        Repairs.Cleanup.LongBranches(body);
        body.InitLocals = true;
        var vRes = new VariableDefinition(valType);
        body.Variables.Add(vRes);

        Instruction first = body.Instructions[0];
        ILProcessor il = body.GetILProcessor();

        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
        if (oneBasedId)
        {
            il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_1));
            il.InsertBefore(first, il.Create(OpCodes.Sub));
        }
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_1));
        il.InsertBefore(first, il.Create(OpCodes.Ldloca, vRes));
        il.InsertBefore(first, il.Create(OpCodes.Call, tryMethod));
        il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
        il.InsertBefore(first, il.Create(OpCodes.Ldloc, vRes));
        il.InsertBefore(first, il.Create(OpCodes.Ret));

        changed.Add(m);
        return 1;
    }

    static int HookInputControlOnGui(
        ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        TypeDefinition ic = module.GetType("InputControl");
        if (ic == null) { errors.Add(Tag + ": no type InputControl"); return 0; }
        MethodDefinition onGui = ic.Methods.FirstOrDefault(m => m.Name == "OnGUI" && m.HasBody && m.Parameters.Count == 0);
        FieldDefinition fState = ic.Fields.FirstOrDefault(f => f.Name == "m_State");
        FieldDefinition fUsing = ic.Fields.FirstOrDefault(f => f.Name == "usingController");
        if (onGui == null || fState == null || fUsing == null)
        {
            errors.Add(Tag + ": InputControl missing OnGUI/m_State/usingController");
            return 0;
        }

        MethodReference isVita = MakeIsVitaRef(module);
        MethodBody body = onGui.Body;
        Repairs.Cleanup.LongBranches(body);
        Instruction origFirst = body.Instructions[0];
        ILProcessor il = body.GetILProcessor();

        il.InsertBefore(origFirst, il.Create(OpCodes.Call, isVita));
        il.InsertBefore(origFirst, il.Create(OpCodes.Brfalse, origFirst));
        il.InsertBefore(origFirst, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(origFirst, il.Create(OpCodes.Ldc_I4_1));
        il.InsertBefore(origFirst, il.Create(OpCodes.Stfld, fState));
        il.InsertBefore(origFirst, il.Create(OpCodes.Ldc_I4_1));
        il.InsertBefore(origFirst, il.Create(OpCodes.Stsfld, fUsing));
        il.InsertBefore(origFirst, il.Create(OpCodes.Ret));

        changed.Add(onGui);
        log.Add(Tag + " guarded InputControl::OnGUI for Vita controller mode");
        return 1;
    }

    // Keep the active Rewired layout for buttons. Axis prompts need the polarity
    // discarded by the button-only lookup in BootFixes, including its empty return.
    static int HookPromptBindings(
        ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        TypeDefinition layout = module.GetType("LayoutSwitcher");
        MethodDefinition binding = layout == null ? null : layout.Methods.FirstOrDefault(m =>
            m.Name == "GetBinding" && m.IsStatic && m.HasBody && m.Parameters.Count == 3 &&
            m.Parameters[1].ParameterType.MetadataType == MetadataType.Int32);
        if (binding == null)
        {
            errors.Add(Tag + ": missing LayoutSwitcher::GetBinding(bool, int, bool)");
            return 0;
        }

        var resolve = new MethodReference("PromptBinding", module.TypeSystem.String, MakeVitaControlsRef(module));
        resolve.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));
        foreach (var p in binding.Parameters) resolve.Parameters.Add(new ParameterDefinition(p.ParameterType));
        Repairs.Cleanup.LongBranches(binding.Body);
        ILProcessor il = binding.Body.GetILProcessor();
        var returns = binding.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToArray();
        foreach (Instruction ret in returns)
        {
            // Keep incoming branch targets on the first instruction of the replacement.
            ret.OpCode = OpCodes.Ldarg_0;
            Instruction positive = il.Create(OpCodes.Ldarg_2);
            Instruction action = il.Create(OpCodes.Ldarg_1);
            Instruction call = il.Create(OpCodes.Call, resolve);
            il.InsertAfter(ret, action);
            il.InsertAfter(action, positive);
            il.InsertAfter(positive, call);
            il.InsertAfter(call, il.Create(OpCodes.Ret));
        }
        changed.Add(binding);
        log.Add(Tag + " hooked LayoutSwitcher::GetBinding -> VitaControls.PromptBinding");
        return 1;
    }

    static int HookInputGlyphsCctor(
        ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        TypeDefinition ig = module.GetType("InputGlyphs");
        if (ig == null) { errors.Add(Tag + ": no type InputGlyphs"); return 0; }
        MethodDefinition cctor = ig.Methods.FirstOrDefault(m => m.IsConstructor && m.IsStatic && m.HasBody);
        FieldDefinition fIcon = ig.Fields.FirstOrDefault(f => f.Name == "desiredIconType");
        if (cctor == null || fIcon == null)
        {
            errors.Add(Tag + ": InputGlyphs missing .cctor or desiredIconType");
            return 0;
        }

        MethodReference isVita = MakeIsVitaRef(module);
        MethodBody body = cctor.Body;
        Repairs.Cleanup.LongBranches(body);
        Instruction ret = body.Instructions.LastOrDefault(i => i.OpCode == OpCodes.Ret);
        if (ret == null) return 0;

        ILProcessor il = body.GetILProcessor();
        il.InsertBefore(ret, il.Create(OpCodes.Call, isVita));
        il.InsertBefore(ret, il.Create(OpCodes.Brfalse, ret));
        il.InsertBefore(ret, il.Create(OpCodes.Ldc_I4_1));
        il.InsertBefore(ret, il.Create(OpCodes.Stsfld, fIcon));

        changed.Add(cctor);
        log.Add(Tag + " hooked InputGlyphs::.cctor to default to PlayStation glyphs on Vita");
        return 1;
    }

    static int HookControllerConnectEventPs4(
        ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        TypeDefinition cce = module.GetType("ControllerConnectEvent");
        if (cce == null) return 0;
        MethodDefinition onConn = cce.Methods.FirstOrDefault(m => m.Name == "OnControllerConnected" && m.HasBody);
        FieldDefinition fType = cce.Fields.FirstOrDefault(f => f.Name == "controllerType");
        if (onConn == null || fType == null) return 0;

        MethodReference isVita = MakeIsVitaRef(module);
        Repairs.Cleanup.LongBranches(onConn.Body);
        ILProcessor il = onConn.Body.GetILProcessor();

        // Insert `if (VitaRuntime.IsVita()) ControllerConnectEvent.controllerType = 1;` right before
        // LayoutSwitcher::SetupCurrentLayoutOnJoystick (or before every Ret if not found).
        Instruction target = null;
        foreach (Instruction ins in onConn.Body.Instructions)
        {
            var mr = ins.Operand as MethodReference;
            if (mr != null && mr.Name == "SetupCurrentLayoutOnJoystick")
            {
                // Walk back past `ldloc/ldarg` pushing the joystickId arg, or insert before the stsfld after name check.
                // Safest: insert right before `call RefreshControllerType` OR right after every `stsfld controllerType`!
                target = ins;
                break;
            }
        }

        // Insert right after every `stsfld ControllerConnectEvent.controllerType` so any assignment in
        // OnControllerConnected is immediately overridden to PS4 (1) on Vita before layout/icon refresh runs.
        List<Instruction> stores = onConn.Body.Instructions
            .Where(i => i.OpCode == OpCodes.Stsfld && i.Operand == fType).ToList();
        if (stores.Count == 0 && target == null) return 0;

        foreach (Instruction st in stores)
        {
            Instruction next = st.Next;
            if (next == null) continue;
            il.InsertAfter(st, il.Create(OpCodes.Stsfld, fType));
            il.InsertAfter(st, il.Create(OpCodes.Ldc_I4_1));
            il.InsertAfter(st, il.Create(OpCodes.Brfalse, next));
            il.InsertAfter(st, il.Create(OpCodes.Call, isVita));
        }

        changed.Add(onConn);
        log.Add(Tag + " forced ControllerConnectEvent.controllerType = PS4 (1) on Vita (" + stores.Count + " store(s))");
        return stores.Count;
    }

    static int HookFaderSyncOverlay(
        ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        AssemblyNameReference coreRef = module.AssemblyReferences.FirstOrDefault(
            r => string.Equals(r.Name, "UnityEngine.CoreModule", StringComparison.OrdinalIgnoreCase));
        if (coreRef == null) { errors.Add(Tag + ": no UnityEngine.CoreModule ref for SyncOverlayEnabled"); return 0; }
        var behaviourRef = new TypeReference("UnityEngine", "Behaviour", module, coreRef);
        var syncMethod = new MethodReference("SyncOverlayEnabled", module.TypeSystem.Void, MakeVitaRuntimeRef(module)) { HasThis = false };
        syncMethod.Parameters.Add(new ParameterDefinition(behaviourRef));
        syncMethod.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
        MethodReference isVita = MakeIsVitaRef(module);

        int hits = 0;

        // 1. SlaveFader::Update(): sync this.so.enabled with this.so.intensity on Vita.
        TypeDefinition slaveTd = module.GetType("SlaveFader");
        MethodDefinition slaveUpd = slaveTd == null ? null : slaveTd.Methods.FirstOrDefault(m => m.Name == "Update" && m.Parameters.Count == 0 && m.HasBody);
        FieldDefinition fSlaveSo = slaveTd == null ? null : slaveTd.Fields.FirstOrDefault(f => f.Name == "so");
        if (slaveUpd != null && fSlaveSo != null)
        {
            Instruction stIntensity = slaveUpd.Body.Instructions.FirstOrDefault(
                i => i.OpCode == OpCodes.Stfld && i.Operand is FieldReference && ((FieldReference)i.Operand).Name == "intensity");
            if (stIntensity != null && stIntensity.Next != null)
            {
                var fInt = (FieldReference)stIntensity.Operand;
                Repairs.Cleanup.LongBranches(slaveUpd.Body);
                Instruction next = stIntensity.Next;
                ILProcessor il = slaveUpd.Body.GetILProcessor();
                il.InsertBefore(next, il.Create(OpCodes.Call, isVita));
                il.InsertBefore(next, il.Create(OpCodes.Brfalse, next));
                il.InsertBefore(next, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(next, il.Create(OpCodes.Ldfld, fSlaveSo));
                il.InsertBefore(next, il.Create(OpCodes.Dup));
                il.InsertBefore(next, il.Create(OpCodes.Ldfld, fInt));
                il.InsertBefore(next, il.Create(OpCodes.Call, syncMethod));
                changed.Add(slaveUpd);
                log.Add(Tag + " hooked SlaveFader::Update -> VitaRuntime.SyncOverlayEnabled");
                hits++;
            }
        }

        // 2. DuplicateFader::Update(): sync this.slave.so.enabled with its intensity on Vita.
        TypeDefinition dupTd = module.GetType("DuplicateFader");
        MethodDefinition dupUpd = dupTd == null ? null : dupTd.Methods.FirstOrDefault(m => m.Name == "Update" && m.Parameters.Count == 0 && m.HasBody);
        FieldDefinition fDupSlave = dupTd == null ? null : dupTd.Fields.FirstOrDefault(f => f.Name == "slave");
        TypeDefinition mainFaderTd = module.GetType("MainFader");
        FieldDefinition fMainSo = mainFaderTd == null ? null : mainFaderTd.Fields.FirstOrDefault(f => f.Name == "so");
        if (dupUpd != null && fDupSlave != null && fMainSo != null)
        {
            Instruction stIntensity = dupUpd.Body.Instructions.FirstOrDefault(
                i => i.OpCode == OpCodes.Stfld && i.Operand is FieldReference && ((FieldReference)i.Operand).Name == "intensity");
            if (stIntensity != null && stIntensity.Next != null)
            {
                var fInt = (FieldReference)stIntensity.Operand;
                Repairs.Cleanup.LongBranches(dupUpd.Body);
                Instruction next = stIntensity.Next;
                ILProcessor il = dupUpd.Body.GetILProcessor();
                il.InsertBefore(next, il.Create(OpCodes.Call, isVita));
                il.InsertBefore(next, il.Create(OpCodes.Brfalse, next));
                il.InsertBefore(next, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(next, il.Create(OpCodes.Ldfld, fDupSlave));
                il.InsertBefore(next, il.Create(OpCodes.Ldfld, fMainSo));
                il.InsertBefore(next, il.Create(OpCodes.Dup));
                il.InsertBefore(next, il.Create(OpCodes.Ldfld, fInt));
                il.InsertBefore(next, il.Create(OpCodes.Call, syncMethod));
                changed.Add(dupUpd);
                log.Add(Tag + " hooked DuplicateFader::Update -> VitaRuntime.SyncOverlayEnabled");
                hits++;
            }
        }

        if (hits != 2)
            errors.Add(Tag + ": expected 2 fader ScreenOverlay hooks, patched " + hits);
        return hits;
    }

    // Re-sync ScreenOverlay.enabled on Vita after direct intensity field writes in cutscenes/events
    // (PEN_Airlock lift whiteout, EventOnlyRoom door fades, BookScreen open/close, PEN_HoleSnowblind).
    static int HookDirectScreenOverlayWriters(
        ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        var coreRef = module.AssemblyReferences.FirstOrDefault(a => a.Name == "UnityEngine.CoreModule");
        if (coreRef == null) return 0;

        MethodReference isVita = MakeIsVitaRef(module);
        TypeReference behaviourRef = new TypeReference("UnityEngine", "Behaviour", module, coreRef);
        var syncMethod = new MethodReference("SyncOverlayEnabled", module.TypeSystem.Void, isVita.DeclaringType);
        syncMethod.Parameters.Add(new ParameterDefinition(behaviourRef));
        syncMethod.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));

        var targets = new List<MethodDefinition>();
        AddMethodIfFound(targets, module.GetType("PEN_Airlock"), "Update", 0);
        AddMethodIfFound(targets, module.GetType("EventOnlyRoom"), "TraversedDoor", 1);
        AddNestedMoveNextIfFound(targets, module.GetType("BookScreen"), "<Open>");
        AddNestedMoveNextIfFound(targets, module.GetType("BookScreen"), "<Close>");
        AddNestedMoveNextIfFound(targets, module.GetType("PEN_HoleSnowblind"), "<Event>");

        int patchedSites = 0;
        for (int ti = 0; ti < targets.Count; ti++)
        {
            MethodDefinition m = targets[ti];
            var stflds = m.Body.Instructions.Where(ins =>
                ins.OpCode == OpCodes.Stfld &&
                ins.Operand is FieldReference &&
                ((FieldReference)ins.Operand).Name == "intensity" &&
                ((FieldReference)ins.Operand).DeclaringType.Name == "ScreenOverlay").ToList();
            if (stflds.Count == 0) continue;

            TypeReference overlayType = ((FieldReference)stflds[0].Operand).DeclaringType;
            var soLocal = new VariableDefinition(overlayType);
            var valLocal = new VariableDefinition(module.TypeSystem.Single);
            m.Body.InitLocals = true;
            m.Body.Variables.Add(soLocal);
            m.Body.Variables.Add(valLocal);
            Repairs.Cleanup.LongBranches(m.Body);
            ILProcessor il = m.Body.GetILProcessor();

            for (int si = 0; si < stflds.Count; si++)
            {
                Instruction st = stflds[si];
                Instruction next = st.Next;
                if (next == null) continue;
                // Before stfld (stack: [overlay, float]): stash both into locals and restore stack.
                il.InsertBefore(st, il.Create(OpCodes.Stloc, valLocal));
                il.InsertBefore(st, il.Create(OpCodes.Stloc, soLocal));
                il.InsertBefore(st, il.Create(OpCodes.Ldloc, soLocal));
                il.InsertBefore(st, il.Create(OpCodes.Ldloc, valLocal));
                // After stfld: if (IsVita()) VitaRuntime.SyncOverlayEnabled(soLocal, valLocal);
                il.InsertBefore(next, il.Create(OpCodes.Call, isVita));
                il.InsertBefore(next, il.Create(OpCodes.Brfalse, next));
                il.InsertBefore(next, il.Create(OpCodes.Ldloc, soLocal));
                il.InsertBefore(next, il.Create(OpCodes.Ldloc, valLocal));
                il.InsertBefore(next, il.Create(OpCodes.Call, syncMethod));
                patchedSites++;
            }
            changed.Add(m);
            log.Add(Tag + " hooked " + m.DeclaringType.FullName + "::" + m.Name + " (" + stflds.Count + " ScreenOverlay.intensity write(s))");
        }

        if (patchedSites != 6)
            errors.Add(Tag + ": expected 6 direct ScreenOverlay.intensity hooks, patched " + patchedSites);
        return patchedSites;
    }

    static void AddMethodIfFound(List<MethodDefinition> list, TypeDefinition td, string name, int paramCount)
    {
        if (td == null) return;
        MethodDefinition m = td.Methods.FirstOrDefault(x => x.Name == name && x.Parameters.Count == paramCount && x.HasBody);
        if (m != null) list.Add(m);
    }

    static void AddNestedMoveNextIfFound(List<MethodDefinition> list, TypeDefinition td, string nestedPrefix)
    {
        if (td == null) return;
        TypeDefinition nt = td.NestedTypes.FirstOrDefault(x => x.Name.StartsWith(nestedPrefix, StringComparison.Ordinal));
        if (nt == null) return;
        MethodDefinition m = nt.Methods.FirstOrDefault(x => x.Name == "MoveNext" && x.Parameters.Count == 0 && x.HasBody);
        if (m != null) list.Add(m);
    }

    // Redirect PEN_Airlock::Update()'s Snow.Emit(400) to VitaRuntime.EmitAirlockSnow so Vita scales
    // per-frame snow bursts smoothly into the capped particle pool without stalling.
    static int HookAirlockSnowEmit(
        ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType("PEN_Airlock");
        MethodDefinition upd = td == null ? null : td.Methods.FirstOrDefault(
            m => m.Name == "Update" && m.Parameters.Count == 0 && m.HasBody);
        if (upd == null)
        {
            errors.Add(Tag + ": missing PEN_Airlock::Update for snow emit hook");
            return 0;
        }
        Instruction emitCall = upd.Body.Instructions.FirstOrDefault(ins =>
            (ins.OpCode == OpCodes.Callvirt || ins.OpCode == OpCodes.Call) &&
            ins.Operand is MethodReference &&
            ((MethodReference)ins.Operand).Name == "Emit" &&
            ((MethodReference)ins.Operand).DeclaringType.FullName == "UnityEngine.ParticleSystem" &&
            ((MethodReference)ins.Operand).Parameters.Count == 1 &&
            ((MethodReference)ins.Operand).Parameters[0].ParameterType.MetadataType == MetadataType.Int32);
        if (emitCall == null)
        {
            errors.Add(Tag + ": missing ParticleSystem.Emit(int) in PEN_Airlock::Update");
            return 0;
        }
        var origMethod = (MethodReference)emitCall.Operand;
        var hook = new MethodReference("EmitAirlockSnow", module.TypeSystem.Void, MakeVitaRuntimeRef(module));
        hook.Parameters.Add(new ParameterDefinition(origMethod.DeclaringType));
        hook.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        emitCall.OpCode = OpCodes.Call;
        emitCall.Operand = hook;
        changed.Add(upd);
        log.Add(Tag + " hooked PEN_Airlock::Update -> VitaRuntime.EmitAirlockSnow");
        return 1;
    }

    // Keep Start (including initial rounding, rotation and IK reset), then
    // retire these components instead of dispatching idle messages every frame.
    static int FinishSetupOnVita(ModuleDefinition module, string name,
        ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        TypeDefinition type = module.GetType(name);
        MethodDefinition start = type == null ? null : type.Methods.FirstOrDefault(
            m => m.Name == "Start" && !m.IsStatic && m.HasBody && m.Parameters.Count == 0 &&
                 m.ReturnType.FullName == "System.Void");
        var core = module.AssemblyReferences.FirstOrDefault(a => a.Name == "UnityEngine.CoreModule");
        if (start == null || core == null || start.Body.Instructions.Count(i => i.OpCode == OpCodes.Ret) != 1)
        {
            errors.Add(Tag + ": unexpected " + name + "::Start");
            return 0;
        }
        var finish = new MethodReference("FinishVitaSetup", module.TypeSystem.Void, MakeVitaRuntimeRef(module));
        finish.Parameters.Add(new ParameterDefinition(new TypeReference("UnityEngine", "Behaviour", module, core)));
        finish.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));
        ILProcessor il = start.Body.GetILProcessor();
        Instruction exit = start.Body.Instructions.Single(i => i.OpCode == OpCodes.Ret);
        exit.OpCode = OpCodes.Ldarg_0;
        var flag = il.Create(name == "EnemyProceduralWalk" ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
        var call = il.Create(OpCodes.Call, finish);
        il.InsertAfter(exit, flag);
        il.InsertAfter(flag, call);
        il.InsertAfter(call, il.Create(OpCodes.Ret));
        changed.Add(start);
        log.Add(Tag + " hooked " + name + "::Start -> FinishVitaSetup");
        return 1;
    }

    static int OptimizeInventorySlides(ModuleDefinition module,
        ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        TypeDefinition type = module.GetType("SlidingInventoryScreens");
        MethodDefinition update = type == null ? null : type.Methods.FirstOrDefault(
            m => m.Name == "Update" && m.HasBody && m.Parameters.Count == 0);
        if (update == null) { errors.Add(Tag + ": missing SlidingInventoryScreens::Update"); return 0; }

        // All eight transforms in each tab use a read/MoveTowards/write pair.
        // The last write is shared across branches. Carry the actual source
        // vector through those branches without an extra Transform icall.
        var accesses = update.Body.Instructions.Where(i => {
            var method = i.Operand as MethodReference;
            return method != null && method.DeclaringType.FullName == "UnityEngine.Transform" &&
                   (method.Name == "get_localPosition" || method.Name == "set_localPosition");
        }).ToArray();
        if (accesses.Count(i => ((MethodReference)i.Operand).Name == "get_localPosition") != 32 ||
            accesses.Length != 61)
        {
            errors.Add(Tag + ": unexpected inventory slide layout");
            return 0;
        }
        var getter = (MethodReference)accesses[0].Operand;
        var previous = new VariableDefinition(getter.ReturnType);
        update.Body.Variables.Add(previous);
        var set = new MethodReference("SetSlidePosition", module.TypeSystem.Void, MakeVitaRuntimeRef(module));
        set.Parameters.Add(new ParameterDefinition(getter.DeclaringType));
        set.Parameters.Add(new ParameterDefinition(getter.ReturnType));
        set.Parameters.Add(new ParameterDefinition(getter.ReturnType));
        Repairs.Cleanup.LongBranches(update.Body);
        ILProcessor il = update.Body.GetILProcessor();
        foreach (Instruction access in accesses)
        {
            if (((MethodReference)access.Operand).Name == "get_localPosition")
            {
                var dup = il.Create(OpCodes.Dup);
                il.InsertAfter(access, dup);
                il.InsertAfter(dup, il.Create(OpCodes.Stloc, previous));
            }
            else
            {
                access.OpCode = OpCodes.Ldloc;
                access.Operand = previous;
                il.InsertAfter(access, il.Create(OpCodes.Call, set));
            }
        }
        changed.Add(update);
        log.Add(Tag + " guarded unchanged SlidingInventoryScreens positions on Vita");
        return 1;
    }

    static int GuardOnRenderImagePassthroughOnVita(
        ModuleDefinition module, string typeName,
        ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType(typeName);
        if (td == null) { errors.Add(Tag + ": no type " + typeName); return 0; }
        MethodDefinition m = td.Methods.FirstOrDefault(
            x => x.Name == "OnRenderImage" && x.Parameters.Count == 2 && x.HasBody);
        if (m == null) { errors.Add(Tag + ": no method " + typeName + "::OnRenderImage(2)"); return 0; }

        AssemblyNameReference coreRef = module.AssemblyReferences.FirstOrDefault(
            r => string.Equals(r.Name, "UnityEngine.CoreModule", StringComparison.OrdinalIgnoreCase));
        if (coreRef == null) { errors.Add(Tag + ": no UnityEngine.CoreModule ref for PassthroughAndDisable"); return 0; }
        var behaviourRef = new TypeReference("UnityEngine", "Behaviour", module, coreRef);
        var rtRef = new TypeReference("UnityEngine", "RenderTexture", module, coreRef);
        var passthrough = new MethodReference("PassthroughAndDisable", module.TypeSystem.Void, MakeVitaRuntimeRef(module)) { HasThis = false };
        passthrough.Parameters.Add(new ParameterDefinition(behaviourRef));
        passthrough.Parameters.Add(new ParameterDefinition(rtRef));
        passthrough.Parameters.Add(new ParameterDefinition(rtRef));
        MethodReference isVita = MakeIsVitaRef(module);

        Repairs.Cleanup.LongBranches(m.Body);
        Instruction first = m.Body.Instructions[0];
        ILProcessor il = m.Body.GetILProcessor();
        il.InsertBefore(first, il.Create(OpCodes.Call, isVita));
        il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_1));
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_2));
        il.InsertBefore(first, il.Create(OpCodes.Call, passthrough));
        il.InsertBefore(first, il.Create(OpCodes.Ret));

        changed.Add(m);
        log.Add(Tag + " guarded " + typeName + "::OnRenderImage -> VitaRuntime.PassthroughAndDisable");
        return 1;
    }

    static MethodReference RuntimeCall(ModuleDefinition module, string name, TypeReference result,
                                       params TypeReference[] args)
    {
        var method = new MethodReference(name, result, MakeVitaRuntimeRef(module));
        foreach (var arg in args) method.Parameters.Add(new ParameterDefinition(arg));
        return method;
    }

    static MethodDefinition HotMethod(ModuleDefinition module, string owner, string name = "Update")
    {
        var type = module.GetType(owner);
        var method = type == null ? null : type.Methods.FirstOrDefault(m =>
            m.Name == name && m.HasBody && !m.IsStatic && m.Parameters.Count == 0);
        if (method == null) throw new InvalidOperationException("missing " + owner + "::" + name);
        Repairs.Cleanup.LongBranches(method.Body);
        return method;
    }

    static FieldDefinition HotField(TypeDefinition type, string name)
    {
        var field = type == null ? null : type.Fields.FirstOrDefault(f => f.Name == name);
        if (field == null) throw new InvalidOperationException("missing field " + name);
        return field;
    }

    static bool Uses(Instruction ins, string owner, string name)
    {
        var member = ins.Operand as MemberReference;
        return member != null && member.Name == name && member.DeclaringType.FullName == owner;
    }

    static void Insert(MethodDefinition method, Instruction before, params Instruction[] code)
    {
        var il = method.Body.GetILProcessor();
        foreach (var ins in code) il.InsertBefore(before, ins);
    }

    static int OptimizeHotUpdates(ModuleDefinition module, ISet<MethodDefinition> changed,
                                  List<string> log, List<string> errors)
    {
        int count = changed.Count;
        try
        {
            var ts = module.TypeSystem;
            var core = module.AssemblyReferences.First(r => r.Name == "UnityEngine.CoreModule");
            var time = new TypeReference("UnityEngine", "Time", module, core);
            var update = HotMethod(module, "EnemyController");
            var first = update.Body.Instructions[0];
            Insert(update, first,
                Instruction.Create(OpCodes.Call, MakeIsVitaRef(module)),
                Instruction.Create(OpCodes.Brfalse, first),
                Instruction.Create(OpCodes.Call, new MethodReference("get_timeScale", ts.Single, time)),
                Instruction.Create(OpCodes.Ldc_R4, 0f),
                Instruction.Create(OpCodes.Bne_Un, first),
                Instruction.Create(OpCodes.Ret));
            changed.Add(update);
            OptimizeSight(module, changed);
            OptimizeEnemyStopBoxCast(module, changed);
            OptimizeFootprints(module, changed);
            OptimizeDuplicateBars(module, changed);

            // Keep the existing four-frame cadence for animation. Reuse only
            // the assist calculation, so icon visibility and flicker still run.
            var finder = HotMethod(module, "ElsterFinder");
            var code = finder.Body.Instructions;
            var pos = code.First(i => Uses(i, "UnityEngine.Transform", "get_position"));
            var icon = code.First(i => Uses(i, "ElsterFinder", "icon")).Previous;
            if (pos.Next.OpCode != OpCodes.Stloc_1 || icon.OpCode != OpCodes.Ldarg_0 ||
                !Uses(pos.Previous.Previous, "PlayerState", "player") ||
                !code.SkipWhile(i => i != pos).TakeWhile(i => i != icon).Any(i => Uses(i, "UnityEngine.Physics", "Raycast")))
                throw new InvalidOperationException("unexpected ElsterFinder raycast");
            Insert(finder, pos.Next.Next,
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldloc_1),
                Instruction.Create(OpCodes.Call, RuntimeCall(module, "ReuseWallCheck", ts.Boolean,
                    ts.Object, ((MethodReference)pos.Operand).ReturnType)),
                Instruction.Create(OpCodes.Brtrue, icon));
            changed.Add(finder);
            OptimizeMap(module, changed);
            ThrottleTimers(module, HotMethod(module, "KolibriManager"), false, changed);
            ThrottleTimers(module, HotMethod(module, "TimedTrailRenderer"), true, changed);
            log.Add(Tag + " guarded enemy, footprint, finder, radio, minimap, trail and Kolibri updates");
        }
        catch (InvalidOperationException e) { errors.Add(Tag + " hot updates: " + e.Message); }
        return changed.Count - count;
    }

    // The footprint ring is painted in full inside a loop over its length.
    // Check that the counter never selects a sprite, that every temporary
    // is assigned on this pass, and that each pass only writes sprite colors.
    static bool RepeatedSpritePass(IEnumerable<Instruction> body, TypeDefinition owner)
    {
        var initialized = new HashSet<int> { 0 }; // the array read before the loop
        int writes = 0;
        foreach (var i in body)
        {
            var local = i.Operand as VariableDefinition;
            switch (i.OpCode.Code)
            {
                case Code.Nop: case Code.Ldarg_0: case Code.Ldloc_0:
                case Code.Ldc_I4_M1: case Code.Ldc_I4_S: case Code.Ldc_R4:
                case Code.Add: case Code.Mul: case Code.Conv_R4: case Code.Conv_I4:
                case Code.Ldelem_Any:
                    break;
                case Code.Ldfld:
                    var field = (FieldReference)i.Operand;
                    if (field.DeclaringType.FullName != owner.FullName) return false;
                    break;
                case Code.Stloc_2: case Code.Stloc_3: case Code.Stloc_S: case Code.Stloc:
                    int slot = local != null ? local.Index : i.OpCode == OpCodes.Stloc_2 ? 2 : 3;
                    if (slot < 2) return false;
                    initialized.Add(slot);
                    break;
                case Code.Ldloc_2: case Code.Ldloc_3: case Code.Ldloc_S: case Code.Ldloc:
                    if (!initialized.Contains(local != null ? local.Index : i.OpCode == OpCodes.Ldloc_2 ? 2 : 3))
                        return false;
                    break;
                case Code.Call:
                    if (!Uses(i, "UnityEngine.Mathf", "Repeat")) return false;
                    break;
                case Code.Newobj:
                    if (!Uses(i, "UnityEngine.Color", ".ctor")) return false;
                    break;
                case Code.Callvirt:
                    if (!Uses(i, "UnityEngine.SpriteRenderer", "set_color")) return false;
                    writes++;
                    break;
                default: return false;
            }
        }
        return writes > 0;
    }

    static Instruction FootprintTarget(Instruction branch)
    {
        var target = (Instruction)branch.Operand;
        while (target != null && target.OpCode == OpCodes.Nop) target = target.Next;
        return target;
    }

    static void OptimizeFootprints(ModuleDefinition module, ISet<MethodDefinition> changed)
    {
        var update = HotMethod(module, "StepSoundClass");
        var code = update.Body.Instructions.Where(i => i.OpCode != OpCodes.Nop).ToArray();
        var prefix = new[] {
            Code.Ldarg_0, Code.Ldfld, Code.Ldc_I4_0, Code.Ceq, Code.Brtrue,
            Code.Ldarg_0, Code.Ldfld, Code.Stloc_0, Code.Ldc_I4_0, Code.Stloc_1,
            Code.Ldloc_0, Code.Ldlen, Code.Conv_I4, Code.Ldloc_1, Code.Cgt, Code.Ldc_I4_0, Code.Ceq, Code.Brtrue
        };
        var tail = new[] {
            Code.Ldarg_0, Code.Ldfld, Code.Stloc_0, Code.Ldloc_1, Code.Ldc_I4_1, Code.Add, Code.Stloc_1, Code.Br, Code.Ret
        };
        int end = code.Length - tail.Length;
        if (update.Body.HasExceptionHandlers || end <= prefix.Length ||
            !code.Take(prefix.Length).Select(i => i.OpCode.Code).SequenceEqual(prefix) ||
            !code.Skip(end).Select(i => i.OpCode.Code).SequenceEqual(tail) ||
            !Uses(code[1], "StepSoundClass", "createStepsOnGround") ||
            !Uses(code[6], "StepSoundClass", "steps") || !Uses(code[end + 1], "StepSoundClass", "steps") ||
            !RepeatedSpritePass(code.Skip(prefix.Length).Take(end - prefix.Length), update.DeclaringType))
            throw new InvalidOperationException("unexpected footprint color loop");
        var back = code[code.Length - 2];
        var exit = code[code.Length - 1];
        if (FootprintTarget(back) != code[10] || FootprintTarget(code[4]) != exit ||
            FootprintTarget(code[prefix.Length - 1]) != exit)
            throw new InvalidOperationException("unexpected footprint loop targets");

        // The first pass preserves the empty-array guard, indexing, write order
        // and exceptions. PC retains the original loop and its call counts.
        Insert(update, back, Instruction.Create(OpCodes.Call, MakeIsVitaRef(module)),
            Instruction.Create(OpCodes.Brtrue, exit));
        changed.Add(update);
    }

    static void OptimizeSight(ModuleDefinition module, ISet<MethodDefinition> changed)
    {
        var ts = module.TypeSystem;
        var los = HotMethod(module, "EnemyController", "LOS");
        var disable = HotMethod(module, "EnemyController", "OnDisable");
        var code = los.Body.Instructions;
        // The pinned LOS is a pure Linecast + FOV/hearing test. Its only
        // writes construct local vectors. Refuse a different recovered shape.
        var reads = new HashSet<string> {
            "UnityEngine.Component::get_transform", "UnityEngine.GameObject::get_transform",
            "UnityEngine.Transform::get_forward", "UnityEngine.Transform::get_position",
            "UnityEngine.Vector2::.ctor", "UnityEngine.Vector3::.ctor",
            "UnityEngine.Vector2::Distance", "UnityEngine.Vector3::Angle",
            "UnityEngine.LayerMask::op_Implicit", "UnityEngine.Physics::Linecast"
        };
        if (los.ReturnType.MetadataType != MetadataType.Boolean || los.Body.ExceptionHandlers.Count != 0 ||
            code.Count(i => Uses(i, "UnityEngine.Physics", "Linecast")) != 1 ||
            code.Select(i => i.Operand).OfType<MethodReference>().Any(m =>
                !reads.Contains(m.DeclaringType.FullName + "::" + m.Name)) ||
            code.Any(i => i.OpCode == OpCodes.Stsfld || (i.OpCode == OpCodes.Stfld &&
                ((FieldReference)i.Operand).DeclaringType.FullName != "UnityEngine.Vector3")))
            throw new InvalidOperationException("unexpected EnemyController::LOS effects");
        var ret = code.Single(i => i.OpCode == OpCodes.Ret);
        var core = module.AssemblyReferences.First(r => r.Name == "UnityEngine.CoreModule");
        var getId = new MethodReference("GetInstanceID", ts.Int32,
            new TypeReference("UnityEngine", "Object", module, core)) { HasThis = true };
        var id = new VariableDefinition(ts.Int32);
        var visible = new VariableDefinition(ts.Boolean);
        los.Body.InitLocals = true;
        los.Body.Variables.Add(id);
        los.Body.Variables.Add(visible);
        var first = code[0];
        Insert(los, first,
            Instruction.Create(OpCodes.Call, MakeIsVitaRef(module)),
            Instruction.Create(OpCodes.Brfalse, first),
            Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Call, getId),
            Instruction.Create(OpCodes.Stloc, id), Instruction.Create(OpCodes.Ldloc, id),
            Instruction.Create(OpCodes.Ldloca, visible),
            Instruction.Create(OpCodes.Call, RuntimeCall(module, "TrySight", ts.Boolean,
                ts.Int32, new ByReferenceType(ts.Boolean))),
            Instruction.Create(OpCodes.Brfalse, first),
            Instruction.Create(OpCodes.Ldloc, visible), Instruction.Create(OpCodes.Ret));
        Insert(los, ret,
            Instruction.Create(OpCodes.Call, MakeIsVitaRef(module)),
            Instruction.Create(OpCodes.Brfalse, ret),
            Instruction.Create(OpCodes.Ldloc, id),
            Instruction.Create(OpCodes.Call, RuntimeCall(module, "StoreSight", ts.Boolean, ts.Boolean, ts.Int32)));
        first = disable.Body.Instructions[0];
        Insert(disable, first,
            Instruction.Create(OpCodes.Call, MakeIsVitaRef(module)),
            Instruction.Create(OpCodes.Brfalse, first),
            Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Call, getId),
            Instruction.Create(OpCodes.Call, RuntimeCall(module, "ForgetSight", ts.Void, ts.Int32)));
        changed.Add(los);
        changed.Add(disable);
    }

    static void OptimizeEnemyStopBoxCast(ModuleDefinition module, ISet<MethodDefinition> changed)
    {
        var ts = module.TypeSystem;
        var move = HotMethod(module, "EnemyController", "Movement");
        var calls = move.Body.Instructions.Where(i =>
            (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt) &&
            Uses(i, "UnityEngine.Physics", "BoxCast") &&
            ((MethodReference)i.Operand).Parameters.Count == 6).ToArray();
        if (calls.Length != 1)
            throw new InvalidOperationException("expected 1 6-arg Physics.BoxCast in EnemyController::Movement, found " + calls.Length);
        var boxCall = calls[0];
        var origMr = (MethodReference)boxCall.Operand;
        var core = module.AssemblyReferences.First(r => r.Name == "UnityEngine.CoreModule");
        var getId = new MethodReference("GetInstanceID", ts.Int32,
            new TypeReference("UnityEngine", "Object", module, core)) { HasThis = true };
        var vec3Type = origMr.Parameters[0].ParameterType;
        var tryCast = RuntimeCall(module, "TryStopBoxCast", ts.Boolean,
            ts.Int32, vec3Type, new ByReferenceType(ts.Boolean));
        var storeCast = RuntimeCall(module, "StoreStopBoxCast", ts.Boolean,
            ts.Boolean, ts.Int32, vec3Type);
        move.Body.InitLocals = true;
        var vCenter = new VariableDefinition(origMr.Parameters[0].ParameterType);
        var vHalf = new VariableDefinition(origMr.Parameters[1].ParameterType);
        var vDir = new VariableDefinition(origMr.Parameters[2].ParameterType);
        var vRot = new VariableDefinition(origMr.Parameters[3].ParameterType);
        var vDist = new VariableDefinition(origMr.Parameters[4].ParameterType);
        var vMask = new VariableDefinition(origMr.Parameters[5].ParameterType);
        var vId = new VariableDefinition(ts.Int32);
        var vBlocked = new VariableDefinition(ts.Boolean);
        move.Body.Variables.Add(vCenter);
        move.Body.Variables.Add(vHalf);
        move.Body.Variables.Add(vDir);
        move.Body.Variables.Add(vRot);
        move.Body.Variables.Add(vDist);
        move.Body.Variables.Add(vMask);
        move.Body.Variables.Add(vId);
        move.Body.Variables.Add(vBlocked);
        var after = boxCall.Next;
        var doCast = Instruction.Create(OpCodes.Ldloc, vCenter);
        var done = Instruction.Create(OpCodes.Ldloc, vBlocked);
        // Stack at boxCall: [center, halfExtents, dir, rot, dist, mask]
        // On PC (!IsVita()): jump directly to boxCall with original stack untouched.
        // On Vita: spill args, check cache, otherwise call BoxCast and store result.
        Insert(move, boxCall,
            Instruction.Create(OpCodes.Call, MakeIsVitaRef(module)),
            Instruction.Create(OpCodes.Brfalse, boxCall),
            Instruction.Create(OpCodes.Stloc, vMask),
            Instruction.Create(OpCodes.Stloc, vDist),
            Instruction.Create(OpCodes.Stloc, vRot),
            Instruction.Create(OpCodes.Stloc, vDir),
            Instruction.Create(OpCodes.Stloc, vHalf),
            Instruction.Create(OpCodes.Stloc, vCenter),
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Call, getId),
            Instruction.Create(OpCodes.Stloc, vId),
            Instruction.Create(OpCodes.Ldloc, vId),
            Instruction.Create(OpCodes.Ldloc, vCenter),
            Instruction.Create(OpCodes.Ldloca, vBlocked),
            Instruction.Create(OpCodes.Call, tryCast),
            Instruction.Create(OpCodes.Brtrue, done),
            doCast,
            Instruction.Create(OpCodes.Ldloc, vHalf),
            Instruction.Create(OpCodes.Ldloc, vDir),
            Instruction.Create(OpCodes.Ldloc, vRot),
            Instruction.Create(OpCodes.Ldloc, vDist),
            Instruction.Create(OpCodes.Ldloc, vMask),
            Instruction.Create(OpCodes.Call, origMr),
            Instruction.Create(OpCodes.Ldloc, vId),
            Instruction.Create(OpCodes.Ldloc, vCenter),
            Instruction.Create(OpCodes.Call, storeCast),
            Instruction.Create(OpCodes.Br, after),
            done,
            Instruction.Create(OpCodes.Br, after));
        changed.Add(move);
    }

    static void OptimizeDuplicateBars(ModuleDefinition module, ISet<MethodDefinition> changed)
    {
        // RadioManager.quickRadio is the OptionsMenu toggle (defaults to true), not whether the
        // quick-radio HUD is currently open. DuplicateBars is only visible while RadioManager.tuner
        // is true (Quick Radio or active tuner) or while viewing the Inventory Radio screen (Screen == 2).
        var ts = module.TypeSystem;
        var bars = HotMethod(module, "DuplicateBars");
        var dupType = bars.DeclaringType;
        var radio = module.GetType("RadioManager");
        var inv = module.GetType("InventoryBase");
        var tuner = HotField(radio, "tuner");
        var screen = HotField(inv, "Screen");
        var fRm = HotField(dupType, "radioManager");
        var fBars = HotField(dupType, "bars");
        var fGhosts = HotField(dupType, "ghosts");
        var fScale = HotField(dupType, "scale");
        var fGhostSpeed = HotField(dupType, "ghostSpeed");
        var fSrcBars = HotField(radio, "bars");
        if (!tuner.IsStatic || tuner.FieldType.MetadataType != MetadataType.Boolean ||
            !screen.IsStatic || screen.FieldType.MetadataType != MetadataType.Int32)
            throw new InvalidOperationException("unexpected RadioManager/InventoryBase flags");
        var helper = RuntimeCall(module, "UpdateDuplicateBars", ts.Void,
            fBars.FieldType, fGhosts.FieldType, fSrcBars.FieldType, ts.Single, ts.Single);
        var first = bars.Body.Instructions[0];
        var doFast = Instruction.Create(OpCodes.Ldarg_0);
        var done = Instruction.Create(OpCodes.Ret);
        Insert(bars, first,
            Instruction.Create(OpCodes.Call, MakeIsVitaRef(module)),
            Instruction.Create(OpCodes.Brfalse, first),
            Instruction.Create(OpCodes.Ldsfld, tuner),
            Instruction.Create(OpCodes.Brtrue, doFast),
            Instruction.Create(OpCodes.Ldsfld, screen),
            Instruction.Create(OpCodes.Ldc_I4_2),
            Instruction.Create(OpCodes.Beq, doFast),
            Instruction.Create(OpCodes.Ret),
            doFast,
            Instruction.Create(OpCodes.Ldfld, fRm),
            Instruction.Create(OpCodes.Brfalse, done),
            Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, fBars),
            Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, fGhosts),
            Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, fRm),
            Instruction.Create(OpCodes.Ldfld, fSrcBars),
            Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, fScale),
            Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, fGhostSpeed),
            Instruction.Create(OpCodes.Call, helper),
            done);
        changed.Add(bars);
    }

    static void OptimizeMap(ModuleDefinition module, ISet<MethodDefinition> changed)
    {
        var ts = module.TypeSystem;
        var manager = HotMethod(module, "PersistentMinimapManager");
        var type = manager.DeclaringType;
        var code = manager.Body.Instructions;
        // Enter after initialization of the highlight loop's cursor. On an
        // idle map go straight to the original floor count and tab tests.
        var start = code.First(i => Uses(i, type.Name, "currentRoom")).Previous;
        var tabs = code.First(i => Uses(i, type.Name, "SetName"));
        while (!Uses(tabs, "TMPro.TMP_Text", "set_text") && tabs.Next != null) tabs = tabs.Next;
        tabs = tabs.Next;
        if (start.OpCode != OpCodes.Ldarg_0 || start.Previous.OpCode != OpCodes.Stloc_3 ||
            tabs == null || tabs.OpCode != OpCodes.Ldarg_0 || !Uses(tabs.Next, type.Name, "discoveredFloorManagers") ||
            !code.SkipWhile(i => i != tabs).Take(16).Any(i => Uses(i, "CharacterAction", "tabRight")))
            throw new InvalidOperationException("unexpected minimap tab block");
        var camera = HotField(type, "_camera");
        var unityObject = new TypeReference("UnityEngine", "Object", module, camera.FieldType.Scope);
        Insert(manager, start,
            Instruction.Create(OpCodes.Call, MakeIsVitaRef(module)),
            Instruction.Create(OpCodes.Brfalse, start),
            Instruction.Create(OpCodes.Ldsfld, HotField(module.GetType("InventoryBase"), "Screen")),
            Instruction.Create(OpCodes.Ldsfld, HotField(module.GetType("PlayerState"), "gameState")),
            Instruction.Create(OpCodes.Ldsfld, HotField(type, "nowhere")),
            Instruction.Create(OpCodes.Ldsfld, HotField(module.GetType("MinimapScroller"), "noData")),
            Instruction.Create(OpCodes.Or),
            Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, camera),
            Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, HotField(type, "currentRoom")),
            Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, HotField(type, "currentSet")),
            Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, HotField(type, "currentFloorManager")),
            Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, HotField(type, "selectedFloor")),
            Instruction.Create(OpCodes.Call, RuntimeCall(module, "MapIdle", ts.Boolean,
                ts.Int32, ts.Int32, ts.Boolean, camera.FieldType, unityObject, camera.FieldType, unityObject, ts.Int32)),
            Instruction.Create(OpCodes.Brtrue, tabs));
        changed.Add(manager);

        var map = HotMethod(module, "MinimapCamera");
        code = map.Body.Instructions;
        var rounded = code.Where(i => Uses(i, "UnityEngine.Mathf", "RoundToInt")).ToArray();
        var coord = code.First(i => Uses(i, "MinimapCamera", "coord"));
        var force = code.Single(i => Uses(i, "TMPro.TMP_Text", "ForceMeshUpdate"));
        if (rounded.Length != 2 || rounded.Any(i => i.Next.OpCode != OpCodes.Conv_R4 ||
            !(i.Next.Next.Operand is VariableDefinition)) || rounded[1].Next.Next.Next != coord.Previous ||
            coord.Previous.OpCode != OpCodes.Ldarg_0 || force.Next.OpCode != OpCodes.Nop ||
            force.Next.Next.OpCode != OpCodes.Ret)
            throw new InvalidOperationException("unexpected minimap coordinates");
        Insert(map, coord.Previous,
            Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, (FieldReference)coord.Operand),
            Instruction.Create(OpCodes.Ldloc, (VariableDefinition)rounded[0].Next.Next.Operand),
            Instruction.Create(OpCodes.Ldloc, (VariableDefinition)rounded[1].Next.Next.Operand),
            Instruction.Create(OpCodes.Call, RuntimeCall(module, "CoordinatesUnchanged", ts.Boolean,
                ts.Object, ts.Single, ts.Single)),
            Instruction.Create(OpCodes.Brtrue, force.Next));
        changed.Add(map);
    }

    static void ThrottleTimers(ModuleDefinition module, MethodDefinition method, bool trail,
                               ISet<MethodDefinition> changed)
    {
        var ts = module.TypeSystem;
        var type = method.DeclaringType;
        var code = method.Body.Instructions;
        var scaled = code.Where(i => trail ? Uses(i, "rTime", "deltaTime") :
            Uses(i, "UnityEngine.Time", "get_deltaTime")).ToArray();
        var unscaled = code.Where(i => Uses(i, "UnityEngine.Time", "get_unscaledDeltaTime")).ToArray();
        if (scaled.Length == 0 || (!trail && unscaled.Length != 1))
            throw new InvalidOperationException("unexpected timer reads in " + type.Name);

        const FieldAttributes flags = FieldAttributes.Private | FieldAttributes.NotSerialized;
        var tick = new FieldDefinition("__vitaTick", flags, ts.Int32);
        var pending = new FieldDefinition("__vitaDelta", flags, ts.Single);
        var pendingReal = new FieldDefinition("__vitaRealDelta", flags, ts.Single);
        type.Fields.Add(tick);
        type.Fields.Add(pending);
        type.Fields.Add(pendingReal);
        var dt = new VariableDefinition(ts.Single);
        var real = new VariableDefinition(ts.Single);
        method.Body.InitLocals = true;
        method.Body.Variables.Add(dt);
        method.Body.Variables.Add(real);
        var first = code[0];
        var done = Instruction.Create(OpCodes.Ret);
        if (trail)
        {
            var camera = HotField(type, "Cameramain");
            var sample = Instruction.Create(OpCodes.Nop);
            Insert(method, first,
                Instruction.Create(OpCodes.Call, MakeIsVitaRef(module)),
                Instruction.Create(OpCodes.Brfalse, sample),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, camera),
                Instruction.Create(OpCodes.Call, RuntimeCall(module, "TrailHidden", ts.Boolean, camera.FieldType)),
                Instruction.Create(OpCodes.Brtrue, done), sample);
        }
        Insert(method, first,
            trail ? Instruction.Create(OpCodes.Ldsfld, (FieldReference)scaled[0].Operand) :
                    Instruction.Create(OpCodes.Call, (MethodReference)scaled[0].Operand),
            Instruction.Create(OpCodes.Stloc, dt),
            trail ? Instruction.Create(OpCodes.Ldc_R4, 0f) :
                    Instruction.Create(OpCodes.Call, (MethodReference)unscaled[0].Operand),
            Instruction.Create(OpCodes.Stloc, real),
            Instruction.Create(OpCodes.Call, MakeIsVitaRef(module)),
            Instruction.Create(OpCodes.Brfalse, first),
            Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldflda, tick),
            Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldflda, pending),
            Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldflda, pendingReal),
            Instruction.Create(OpCodes.Ldloca, dt), Instruction.Create(OpCodes.Ldloca, real),
            Instruction.Create(OpCodes.Call, RuntimeCall(module, "HalfRate", ts.Boolean,
                new ByReferenceType(ts.Int32), new ByReferenceType(ts.Single), new ByReferenceType(ts.Single),
                new ByReferenceType(ts.Single), new ByReferenceType(ts.Single))),
            Instruction.Create(OpCodes.Brfalse, first), done);
        foreach (var i in scaled) { i.OpCode = OpCodes.Ldloc; i.Operand = dt; }
        foreach (var i in unscaled) { i.OpCode = OpCodes.Ldloc; i.Operand = real; }
        changed.Add(method);
    }

    static int OptimizeFmodUpdate(ModuleDefinition module, ISet<MethodDefinition> changed,
                                  List<string> log, List<string> errors)
    {
        // Throttle distance-cull emitter checks (1/4 frames, 15 Hz) and attached-instance
        // 3D-attribute polling (1/2 frames, 30 Hz) on Vita. Keep studioSystem.update() every frame.
        const string owner = "FMODUnity.RuntimeManager";
        var update = HotMethod(module, owner);
        var code = update.Body.Instructions;
        var emStart = code.FirstOrDefault(i => Uses(i, owner, "activeEmitters"));
        var start = code.FirstOrDefault(i => Uses(i, owner, "attachedInstances"));
        var finish = code.FirstOrDefault(i => Uses(i, owner, "overlayDrawer"));
        if (emStart == null || start == null || finish == null ||
            emStart.Previous.OpCode != OpCodes.Ldarg_0 ||
            start.Previous.OpCode != OpCodes.Ldarg_0 ||
            finish.Previous.OpCode != OpCodes.Ldarg_0 ||
            code.IndexOf(emStart) >= code.IndexOf(start) ||
            code.IndexOf(start) >= code.IndexOf(finish) ||
            !code.SkipWhile(i => i != emStart).TakeWhile(i => i != start).Any(i =>
                Uses(i, owner, "UpdateActiveEmitter")) ||
            code.SkipWhile(i => i != emStart).TakeWhile(i => i != finish).Any(i =>
                Uses(i, "FMOD.Studio.System", "update")) ||
            code.SkipWhile(i => i != start).TakeWhile(i => i != finish).Any(i =>
                Uses(i, owner, "UpdateActiveEmitter")))
        {
            errors.Add(Tag + ": unexpected FMOD update loop layout");
            return 0;
        }
        var skipPeriodic = RuntimeCall(module, "ShouldSkipPeriodic",
            module.TypeSystem.Boolean, module.TypeSystem.Int32);
        var il = update.Body.GetILProcessor();
        var attEntry = start.Previous;
        attEntry.OpCode = OpCodes.Ldc_I4_2;
        attEntry.Operand = null;
        var attCall = il.Create(OpCodes.Call, skipPeriodic);
        var attBr = il.Create(OpCodes.Brtrue, finish.Previous);
        var attLd = il.Create(OpCodes.Ldarg_0);
        il.InsertAfter(attEntry, attCall);
        il.InsertAfter(attCall, attBr);
        il.InsertAfter(attBr, attLd);
        var emEntry = emStart.Previous;
        emEntry.OpCode = OpCodes.Ldc_I4_4;
        emEntry.Operand = null;
        var emCall = il.Create(OpCodes.Call, skipPeriodic);
        var emBr = il.Create(OpCodes.Brtrue, attEntry);
        var emLd = il.Create(OpCodes.Ldarg_0);
        il.InsertAfter(emEntry, emCall);
        il.InsertAfter(emCall, emBr);
        il.InsertAfter(emBr, emLd);
        // Skip overlayDrawer null/activeSelf checks on Vita (DrawDebugOverlay is disabled).
        // Mutate finish.Previous in-place so BOTH attBr and the attachedInstances loop exit
        // target the IsVita() overlay guard before falling through to overlayDrawer or studioSystem.update().
        var studioUpd = code.SkipWhile(i => i != finish).LastOrDefault(i => Uses(i, "FMOD.Studio.System", "update"));
        if (studioUpd != null && studioUpd.Previous != null && studioUpd.Previous.Previous != null &&
            studioUpd.Previous.Previous.OpCode == OpCodes.Ldarg_0)
        {
            Instruction ovEntry = finish.Previous;
            Instruction updEntry = studioUpd.Previous.Previous;
            ovEntry.OpCode = OpCodes.Call;
            ovEntry.Operand = MakeIsVitaRef(module);
            var ovBr = il.Create(OpCodes.Brtrue, updEntry);
            var ovLd = il.Create(OpCodes.Ldarg_0);
            il.InsertAfter(ovEntry, ovBr);
            il.InsertAfter(ovBr, ovLd);
        }
        changed.Add(update);
        log.Add(Tag + " throttled FMOD active-emitter (1/4), attached-instance (1/2), and skipped overlayDrawer on Vita");
        return 1;
    }

    static int GuardPeriodicOnVita(
        ModuleDefinition module, string typeName, string methodName, int paramCount, int period,
        ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType(typeName);
        MethodDefinition m = td == null ? null : td.Methods.FirstOrDefault(
            x => x.Name == methodName && x.Parameters.Count == paramCount && x.HasBody &&
                 x.ReturnType.FullName == "System.Void");
        if (m == null) { errors.Add(Tag + ": no method " + typeName + "::" + methodName); return 0; }

        var skipPeriodic = new MethodReference("ShouldSkipPeriodic", module.TypeSystem.Boolean, MakeVitaRuntimeRef(module)) { HasThis = false };
        skipPeriodic.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        Repairs.Cleanup.LongBranches(m.Body);
        Instruction first = m.Body.Instructions[0];
        ILProcessor il = m.Body.GetILProcessor();
        il.InsertBefore(first, il.Create(OpCodes.Ldc_I4, period));
        il.InsertBefore(first, il.Create(OpCodes.Call, skipPeriodic));
        il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
        il.InsertBefore(first, il.Create(OpCodes.Ret));
        changed.Add(m);
        log.Add(Tag + " throttled " + typeName + "::" + methodName + " to 1/" + period + " frames on Vita");
        return 1;
    }

    static int OptimizeDoorInteractionPopup(
        ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType("DoorInteractionPopup");
        TypeDefinition ilsTd = module.GetType("InteractiveLockSingle");
        TypeDefinition ddTd = module.GetType("Doorway_Double");
        TypeDefinition interTd = module.GetType("Interaction");
        if (td == null || ilsTd == null || ddTd == null || interTd == null)
        {
            errors.Add(Tag + ": DoorInteractionPopup or related types missing");
            return 0;
        }
        MethodDefinition m = td.Methods.FirstOrDefault(x => x.Name == "Update" && x.Parameters.Count == 0 && x.HasBody);
        FieldDefinition fDoor = td.Fields.FirstOrDefault(f => f.Name == "door");
        FieldDefinition fBlock = td.Fields.FirstOrDefault(f => f.Name == "block");
        FieldDefinition fWasTrig = td.Fields.FirstOrDefault(f => f.Name == "wasTriggered");
        FieldDefinition fLocked = td.Fields.FirstOrDefault(f => f.Name == "locked");
        FieldDefinition fIlsDoor = ilsTd.Fields.FirstOrDefault(f => f.Name == "door");
        FieldDefinition fDdInter = ddTd.Fields.FirstOrDefault(f => f.Name == "inter");
        FieldDefinition fDdCool = ddTd.Fields.FirstOrDefault(f => f.Name == "coolTimer");
        FieldDefinition fDdLocked = ddTd.Fields.FirstOrDefault(f => f.Name == "locked");
        FieldDefinition fInRange = interTd.Fields.FirstOrDefault(f => f.Name == "inRange");
        if (m == null || fDoor == null || fBlock == null || fWasTrig == null || fLocked == null ||
            fIlsDoor == null || fDdInter == null || fDdCool == null || fDdLocked == null || fInRange == null)
        {
            errors.Add(Tag + ": DoorInteractionPopup missing expected fields/methods");
            return 0;
        }

        AssemblyNameReference coreRef = module.AssemblyReferences.FirstOrDefault(
            r => string.Equals(r.Name, "UnityEngine.CoreModule", StringComparison.OrdinalIgnoreCase));
        if (coreRef == null) return 0;
        var rendererRef = new TypeReference("UnityEngine", "Renderer", module, coreRef);
        var getEnabled = new MethodReference("get_enabled", module.TypeSystem.Boolean, rendererRef) { HasThis = true };
        MethodReference isVita = MakeIsVitaRef(module);

        // On Vita, early-out when completely idle and hidden:
        //   if (VitaRuntime.IsVita() && door != null && door.door != null && door.door.inter != null &&
        //       !door.door.inter.inRange && door.door.coolTimer <= 0f && !wasTriggered &&
        //       locked == door.door.locked && block != null && !block.enabled) return;
        MethodBody body = m.Body;
        Repairs.Cleanup.LongBranches(body);
        body.InitLocals = true;
        var vIls = new VariableDefinition(ilsTd);
        var vDd = new VariableDefinition(ddTd);
        var vInter = new VariableDefinition(interTd);
        var vBlock = new VariableDefinition(fBlock.FieldType);
        body.Variables.Add(vIls);
        body.Variables.Add(vDd);
        body.Variables.Add(vInter);
        body.Variables.Add(vBlock);

        Instruction first = body.Instructions[0];
        ILProcessor il = body.GetILProcessor();

        il.InsertBefore(first, il.Create(OpCodes.Call, isVita));
        il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));

        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(first, il.Create(OpCodes.Ldfld, fDoor));
        il.InsertBefore(first, il.Create(OpCodes.Stloc, vIls));
        il.InsertBefore(first, il.Create(OpCodes.Ldloc, vIls));
        il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));

        il.InsertBefore(first, il.Create(OpCodes.Ldloc, vIls));
        il.InsertBefore(first, il.Create(OpCodes.Ldfld, fIlsDoor));
        il.InsertBefore(first, il.Create(OpCodes.Stloc, vDd));
        il.InsertBefore(first, il.Create(OpCodes.Ldloc, vDd));
        il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));

        il.InsertBefore(first, il.Create(OpCodes.Ldloc, vDd));
        il.InsertBefore(first, il.Create(OpCodes.Ldfld, fDdInter));
        il.InsertBefore(first, il.Create(OpCodes.Stloc, vInter));
        il.InsertBefore(first, il.Create(OpCodes.Ldloc, vInter));
        il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));

        il.InsertBefore(first, il.Create(OpCodes.Ldloc, vInter));
        il.InsertBefore(first, il.Create(OpCodes.Ldfld, fInRange));
        il.InsertBefore(first, il.Create(OpCodes.Brtrue, first));

        il.InsertBefore(first, il.Create(OpCodes.Ldloc, vDd));
        il.InsertBefore(first, il.Create(OpCodes.Ldfld, fDdCool));
        il.InsertBefore(first, il.Create(OpCodes.Ldc_R4, 0f));
        il.InsertBefore(first, il.Create(OpCodes.Bgt_Un, first));

        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(first, il.Create(OpCodes.Ldfld, fWasTrig));
        il.InsertBefore(first, il.Create(OpCodes.Brtrue, first));

        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(first, il.Create(OpCodes.Ldfld, fLocked));
        il.InsertBefore(first, il.Create(OpCodes.Ldloc, vDd));
        il.InsertBefore(first, il.Create(OpCodes.Ldfld, fDdLocked));
        il.InsertBefore(first, il.Create(OpCodes.Bne_Un, first));

        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(first, il.Create(OpCodes.Ldfld, fBlock));
        il.InsertBefore(first, il.Create(OpCodes.Stloc, vBlock));
        il.InsertBefore(first, il.Create(OpCodes.Ldloc, vBlock));
        il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
        il.InsertBefore(first, il.Create(OpCodes.Ldloc, vBlock));
        il.InsertBefore(first, il.Create(OpCodes.Callvirt, getEnabled));
        il.InsertBefore(first, il.Create(OpCodes.Brtrue, first));

        il.InsertBefore(first, il.Create(OpCodes.Ret));

        changed.Add(m);
        log.Add(Tag + " added idle early-out to DoorInteractionPopup::Update() on Vita");
        return 1;
    }

    static int OptimizeInteractionPopup(
        ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType("interactionPopup");
        TypeDefinition interTd = module.GetType("Interaction");
        if (td == null || interTd == null)
        {
            errors.Add(Tag + ": interactionPopup or Interaction missing");
            return 0;
        }
        MethodDefinition m = td.Methods.FirstOrDefault(x => x.Name == "Update" && x.Parameters.Count == 0 && x.HasBody);
        FieldDefinition fInter = td.Fields.FirstOrDefault(f => f.Name == "inter");
        FieldDefinition fSr = td.Fields.FirstOrDefault(f => f.Name == "SR");
        FieldDefinition fWasTrig = td.Fields.FirstOrDefault(f => f.Name == "wasTriggered");
        FieldDefinition fForceOn = td.Fields.FirstOrDefault(f => f.Name == "forceOn");
        FieldDefinition fInRange = interTd.Fields.FirstOrDefault(f => f.Name == "inRange");
        if (m == null || fInter == null || fSr == null || fWasTrig == null || fForceOn == null || fInRange == null)
        {
            errors.Add(Tag + ": interactionPopup missing expected fields/methods");
            return 0;
        }

        AssemblyNameReference coreRef = module.AssemblyReferences.FirstOrDefault(
            r => string.Equals(r.Name, "UnityEngine.CoreModule", StringComparison.OrdinalIgnoreCase));
        if (coreRef == null) return 0;
        var rendererRef = new TypeReference("UnityEngine", "Renderer", module, coreRef);
        var getEnabled = new MethodReference("get_enabled", module.TypeSystem.Boolean, rendererRef) { HasThis = true };
        MethodReference isVita = MakeIsVitaRef(module);

        // On Vita, early-out when completely idle and hidden:
        //   if (VitaRuntime.IsVita() && inter != null && !inter.inRange && !forceOn &&
        //       !wasTriggered && SR != null && !SR.enabled) return;
        MethodBody body = m.Body;
        Repairs.Cleanup.LongBranches(body);
        body.InitLocals = true;
        var vInter = new VariableDefinition(interTd);
        var vSr = new VariableDefinition(fSr.FieldType);
        body.Variables.Add(vInter);
        body.Variables.Add(vSr);

        Instruction first = body.Instructions[0];
        ILProcessor il = body.GetILProcessor();

        il.InsertBefore(first, il.Create(OpCodes.Call, isVita));
        il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));

        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(first, il.Create(OpCodes.Ldfld, fInter));
        il.InsertBefore(first, il.Create(OpCodes.Stloc, vInter));
        il.InsertBefore(first, il.Create(OpCodes.Ldloc, vInter));
        il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
        il.InsertBefore(first, il.Create(OpCodes.Ldloc, vInter));
        il.InsertBefore(first, il.Create(OpCodes.Ldfld, fInRange));
        il.InsertBefore(first, il.Create(OpCodes.Brtrue, first));

        il.InsertBefore(first, il.Create(OpCodes.Ldsfld, fForceOn));
        il.InsertBefore(first, il.Create(OpCodes.Brtrue, first));

        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(first, il.Create(OpCodes.Ldfld, fWasTrig));
        il.InsertBefore(first, il.Create(OpCodes.Brtrue, first));

        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(first, il.Create(OpCodes.Ldfld, fSr));
        il.InsertBefore(first, il.Create(OpCodes.Stloc, vSr));
        il.InsertBefore(first, il.Create(OpCodes.Ldloc, vSr));
        il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
        il.InsertBefore(first, il.Create(OpCodes.Ldloc, vSr));
        il.InsertBefore(first, il.Create(OpCodes.Callvirt, getEnabled));
        il.InsertBefore(first, il.Create(OpCodes.Brtrue, first));

        il.InsertBefore(first, il.Create(OpCodes.Ret));

        changed.Add(m);
        log.Add(Tag + " added idle early-out to interactionPopup::Update() on Vita");
        return 1;
    }

    static int OptimizeFixAtZeroUpdate(
        ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType("FixAtZero");
        MethodDefinition m = td == null ? null : td.Methods.FirstOrDefault(x => x.Name == "Update" && x.Parameters.Count == 0 && x.HasBody);
        FieldDefinition fZ = td == null ? null : td.Fields.FirstOrDefault(f => f.Name == "z");
        if (m == null || fZ == null) { errors.Add(Tag + ": no FixAtZero::Update/z"); return 0; }

        AssemblyNameReference coreRef = module.AssemblyReferences.FirstOrDefault(
            r => string.Equals(r.Name, "UnityEngine.CoreModule", StringComparison.OrdinalIgnoreCase));
        if (coreRef == null) return 0;
        var compRef = new TypeReference("UnityEngine", "Component", module, coreRef);
        var helper = new MethodReference("FixAtZeroUpdate", module.TypeSystem.Void, MakeVitaRuntimeRef(module)) { HasThis = false };
        helper.Parameters.Add(new ParameterDefinition(compRef));
        helper.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));

        m.Body = new MethodBody(m) { InitLocals = true };
        ILProcessor il = m.Body.GetILProcessor();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fZ);
        il.Emit(OpCodes.Call, helper);
        il.Emit(OpCodes.Ret);
        changed.Add(m);
        log.Add(Tag + " optimized FixAtZero::Update() with dirty check");
        return 1;
    }

    static int OptimizeThirdPersonCharacter(
        ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType("ThirdPersonCharacter");
        if (td == null) { errors.Add(Tag + ": no type ThirdPersonCharacter"); return 0; }
        FieldDefinition fPlayer = td.Fields.FirstOrDefault(f => f.Name == "Player");
        FieldDefinition fForward = td.Fields.FirstOrDefault(f => f.Name == "m_ForwardAmount");
        FieldDefinition fTurn = td.Fields.FirstOrDefault(f => f.Name == "m_TurnAmount");
        FieldDefinition fAnim = td.Fields.FirstOrDefault(f => f.Name == "m_Animator");
        FieldDefinition fStatSpeed = td.Fields.FirstOrDefault(f => f.Name == "m_StationaryTurnSpeed");
        FieldDefinition fMovSpeed = td.Fields.FirstOrDefault(f => f.Name == "m_MovingTurnSpeed");
        FieldDefinition fTr = td.Fields.FirstOrDefault(f => f.Name == "_transform");
        int n = 0;

        // 1. CollisionDetection: on Vita, skip 9x Raycast + Vector3[9] alloc for A*-driven enemies (!Player) or when idle.
        MethodDefinition mColl = td.Methods.FirstOrDefault(x => x.Name == "CollisionDetection" && x.Parameters.Count == 0 && x.HasBody);
        if (mColl != null && fPlayer != null && fForward != null)
        {
            MethodReference isVita = MakeIsVitaRef(module);
            Repairs.Cleanup.LongBranches(mColl.Body);
            Instruction first = mColl.Body.Instructions[0];
            ILProcessor il = mColl.Body.GetILProcessor();
            Instruction retFalse = il.Create(OpCodes.Ldc_I4_0);
            il.InsertBefore(first, il.Create(OpCodes.Call, isVita));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, fPlayer));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, retFalse));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, fForward));
            il.InsertBefore(first, il.Create(OpCodes.Ldc_R4, 0.001f));
            il.InsertBefore(first, il.Create(OpCodes.Bgt, first));
            il.InsertBefore(first, retFalse);
            il.InsertBefore(first, il.Create(OpCodes.Ret));
            changed.Add(mColl);
            log.Add(Tag + " optimized ThirdPersonCharacter::CollisionDetection() on Vita");
            n++;
        }

        // 2. ApplyExtraTurnRotation: eliminate 36x String.Concat + GetCurrentAnimatorStateInfo + StringToHash/frame!
        MethodDefinition mTurn = td.Methods.FirstOrDefault(x => x.Name == "ApplyExtraTurnRotation" && x.Parameters.Count == 0 && x.HasBody);
        TypeDefinition psTd = module.GetType("PlayerState");
        FieldDefinition fSettings = psTd == null ? null : psTd.Fields.FirstOrDefault(f => f.Name == "settings");
        TypeDefinition esTd = module.GetType("ElsterSettings");
        FieldDefinition fNoRot = esTd == null ? null : esTd.Fields.FirstOrDefault(f => f.Name == "noRotationPlayerAnims");
        if (mTurn != null && fPlayer != null && fTurn != null && fAnim != null && fStatSpeed != null &&
            fMovSpeed != null && fForward != null && fTr != null && fSettings != null && fNoRot != null)
        {
            MethodReference lerpRef = null, dtRef = null, rotateRef = null;
            foreach (Instruction ins in mTurn.Body.Instructions)
            {
                var mr = ins.Operand as MethodReference;
                if (mr == null) continue;
                if (mr.Name == "Lerp" && mr.DeclaringType.Name == "Mathf") lerpRef = mr;
                else if (mr.Name == "get_deltaTime" && mr.DeclaringType.Name == "Time") dtRef = mr;
                else if (mr.Name == "Rotate" && mr.DeclaringType.Name == "Transform") rotateRef = mr;
            }
            if (lerpRef != null && dtRef != null && rotateRef != null)
            {
                var checkAnim = new MethodReference("IsNoRotationPlayerAnim", module.TypeSystem.Boolean, MakeVitaRuntimeRef(module)) { HasThis = false };
                checkAnim.Parameters.Add(new ParameterDefinition(fAnim.FieldType));
                checkAnim.Parameters.Add(new ParameterDefinition(fNoRot.FieldType));

                mTurn.Body = new MethodBody(mTurn) { InitLocals = true };
                var vSpeed = new VariableDefinition(module.TypeSystem.Single);
                mTurn.Body.Variables.Add(vSpeed);
                ILProcessor il = mTurn.Body.GetILProcessor();
                Instruction doTurn = il.Create(OpCodes.Ldarg_0);
                Instruction retEnd = il.Create(OpCodes.Ret);

                // if (m_TurnAmount == 0f) return;
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fTurn);
                il.Emit(OpCodes.Ldc_R4, 0f);
                il.Emit(OpCodes.Beq, retEnd);

                // if (Player && VitaRuntime.IsNoRotationPlayerAnim(m_Animator, PlayerState.settings.noRotationPlayerAnims)) return;
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fPlayer);
                il.Emit(OpCodes.Brfalse, doTurn);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fAnim);
                il.Emit(OpCodes.Ldsfld, fSettings);
                il.Emit(OpCodes.Ldfld, fNoRot);
                il.Emit(OpCodes.Call, checkAnim);
                il.Emit(OpCodes.Brtrue, retEnd);

                // float turnSpeed = Mathf.Lerp(m_StationaryTurnSpeed, m_MovingTurnSpeed, m_ForwardAmount);
                // _transform.Rotate(0f, m_TurnAmount * turnSpeed * Time.deltaTime, 0f);
                il.Append(doTurn);
                il.Emit(OpCodes.Ldfld, fStatSpeed);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fMovSpeed);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fForward);
                il.Emit(OpCodes.Call, lerpRef);
                il.Emit(OpCodes.Stloc, vSpeed);

                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fTr);
                il.Emit(OpCodes.Ldc_R4, 0f);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fTurn);
                il.Emit(OpCodes.Ldloc, vSpeed);
                il.Emit(OpCodes.Mul);
                il.Emit(OpCodes.Call, dtRef);
                il.Emit(OpCodes.Mul);
                il.Emit(OpCodes.Ldc_R4, 0f);
                il.Emit(OpCodes.Callvirt, rotateRef);
                il.Append(retEnd);

                changed.Add(mTurn);
                log.Add(Tag + " optimized ThirdPersonCharacter::ApplyExtraTurnRotation() with cached hashes");
                n++;
            }
        }
        return n;
    }

    static int GuardVoidOnVita(
        ModuleDefinition module, string typeName, string methodName, int paramCount,
        ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType(typeName);
        if (td == null)
        {
            errors.Add(Tag + ": no type " + typeName);
            return 0;
        }
        MethodDefinition m = td.Methods.FirstOrDefault(
            x => x.Name == methodName && x.Parameters.Count == paramCount && x.HasBody &&
                 x.ReturnType.FullName == "System.Void");
        if (m == null)
        {
            errors.Add(Tag + ": no method " + typeName + "::" + methodName + "(" + paramCount + ")");
            return 0;
        }
        PrependVoidGuard(module, m);
        changed.Add(m);
        log.Add(Tag + " guarded " + typeName + "::" + methodName + " on Vita");
        return 1;
    }

    // Marks trailing non-Windows platform fields after fallback_Windows on Rewired's
    // HardwareJoystickMap as NotSerialized. Unity's MonoBehaviour/ScriptableObject deserializer
    // reads fields sequentially, so skipping only trailing fields avoids any stream desync while
    // eliminating ~5,000 unused platform sub-objects (~8-12 MiB GC heap) across 167 maps.
    static int StripUnusedRewiredMapPlatforms(ModuleDefinition module, List<string> log)
    {
        TypeDefinition td = module.GetType("Rewired.Data.Mapping.HardwareJoystickMap");
        if (td == null) return 0;
        bool seenWindowsFallback = false;
        int stripped = 0;
        for (int i = 0; i < td.Fields.Count; i++)
        {
            FieldDefinition f = td.Fields[i];
            if (f.IsStatic) continue;
            if (!seenWindowsFallback)
            {
                if (f.Name == "fallback_Windows") seenWindowsFallback = true;
                continue;
            }
            if ((f.Attributes & FieldAttributes.NotSerialized) == 0)
            {
                f.Attributes |= FieldAttributes.NotSerialized;
                stripped++;
            }
        }
        if (stripped > 0)
            log.Add(Tag + " marked " + stripped + " trailing non-Windows HardwareJoystickMap fields NotSerialized");
        return stripped;
    }

    static void PrependVoidGuard(ModuleDefinition module, MethodDefinition m)
    {
        MethodReference isVita = MakeIsVitaRef(module);
        Repairs.Cleanup.LongBranches(m.Body);
        Instruction first = m.Body.Instructions[0];
        ILProcessor il = m.Body.GetILProcessor();
        il.InsertBefore(first, il.Create(OpCodes.Call, isVita));
        il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
        il.InsertBefore(first, il.Create(OpCodes.Ret));
    }

    static FieldDefinition GetOrAddNonSerializedField(TypeDefinition td, string name, TypeReference type, bool isStatic = false)
    {
        FieldDefinition existing = td.Fields.FirstOrDefault(f => f.Name == name);
        if (existing != null) return existing;
        FieldAttributes attrs = FieldAttributes.Private | FieldAttributes.NotSerialized;
        if (isStatic) attrs |= FieldAttributes.Static;
        var fNew = new FieldDefinition(name, attrs, type);
        td.Fields.Add(fNew);
        return fNew;
    }

    // 1. SignalFlare: 63+ unlit flares stay enabled in Metro running `if (!burning) return;`.
    // On Vita, disable non-main idle flares on first idle Update (coroutines still run on active
    // GameObjects regardless of Behaviour.enabled) and re-enable dropped lit clones when burning=true.
    static int OptimizeSignalFlare(
        ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType("SignalFlare");
        MethodDefinition upd = td == null ? null : td.Methods.FirstOrDefault(
            x => x.Name == "Update" && x.Parameters.Count == 0 && x.HasBody);
        FieldDefinition fBurning = td == null ? null : td.Fields.FirstOrDefault(f => f.Name == "burning");
        FieldDefinition fMain = td == null ? null : td.Fields.FirstOrDefault(f => f.Name == "mainFlare");
        AssemblyNameReference core = module.AssemblyReferences.FirstOrDefault(
            r => string.Equals(r.Name, "UnityEngine.CoreModule", StringComparison.OrdinalIgnoreCase));
        if (upd == null || fBurning == null || fMain == null || core == null)
        {
            errors.Add(Tag + ": SignalFlare::Update/burning/mainFlare missing");
            return 0;
        }
        var ts = module.TypeSystem;
        var behavRef = new TypeReference("UnityEngine", "Behaviour", module, core);
        var setEnabled = new MethodReference("set_enabled", ts.Void, behavRef) { HasThis = true };
        setEnabled.Parameters.Add(new ParameterDefinition(ts.Boolean));
        MethodReference isVita = MakeIsVitaRef(module);

        Repairs.Cleanup.LongBranches(upd.Body);
        Instruction first = upd.Body.Instructions[0];
        Insert(upd, first,
            Instruction.Create(OpCodes.Call, isVita),
            Instruction.Create(OpCodes.Brfalse, first),
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Ldfld, fBurning),
            Instruction.Create(OpCodes.Brtrue, first),
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Ldfld, fMain),
            Instruction.Create(OpCodes.Brtrue, first),
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Ldc_I4_0),
            Instruction.Create(OpCodes.Callvirt, setEnabled),
            Instruction.Create(OpCodes.Ret));

        // Re-enable newly cloned dropFlareOn right after `loc8.burning = true`.
        Instruction stTrue = upd.Body.Instructions.FirstOrDefault(i =>
            i.OpCode == OpCodes.Stfld && Uses(i, "SignalFlare", "burning") &&
            i.Previous != null && i.Previous.OpCode == OpCodes.Ldc_I4_1 &&
            i.Previous.Previous != null &&
            (i.Previous.Previous.OpCode == OpCodes.Ldloc || i.Previous.Previous.OpCode == OpCodes.Ldloc_S) &&
            i.Previous.Previous.Operand is VariableDefinition);
        if (stTrue != null && stTrue.Next != null)
        {
            var vClone = (VariableDefinition)stTrue.Previous.Previous.Operand;
            Instruction after = stTrue.Next;
            Insert(upd, after,
                Instruction.Create(OpCodes.Call, isVita),
                Instruction.Create(OpCodes.Brfalse, after),
                Instruction.Create(OpCodes.Ldloc, vClone),
                Instruction.Create(OpCodes.Ldc_I4_1),
                Instruction.Create(OpCodes.Callvirt, setEnabled));
        }

        changed.Add(upd);
        log.Add(Tag + " disabled idle non-main SignalFlare::Update() on Vita");
        return 1;
    }

    // 2. EnemyController: eliminate per-frame debugHP.SetActive(false) + TMP_Text.set_text("") when
    // !Cheats.scouter, plus SnapLocalYZero, cached hurtbox/downedHitbox SetActive, cached
    // anim_Pursuit SetBool, and state/stagger pre-check before WeaponHurtboxObject.activeSelf.
    static int OptimizeEnemyController(
        ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        TypeDefinition ec = module.GetType("EnemyController");
        TypeDefinition cheats = module.GetType("Cheats");
        AssemblyNameReference core = module.AssemblyReferences.FirstOrDefault(
            r => string.Equals(r.Name, "UnityEngine.CoreModule", StringComparison.OrdinalIgnoreCase));
        if (ec == null || cheats == null || core == null)
        {
            errors.Add(Tag + ": EnemyController or Cheats missing");
            return 0;
        }
        var ts = module.TypeSystem;
        var trRef = new TypeReference("UnityEngine", "Transform", module, core);
        var compRef = new TypeReference("UnityEngine", "Component", module, core);
        var goRef = new TypeReference("UnityEngine", "GameObject", module, core);

        FieldDefinition fDbgHidden = GetOrAddNonSerializedField(ec, "__vitaDebugHpHidden", ts.Byte);
        FieldDefinition fHurtState = GetOrAddNonSerializedField(ec, "__vitaHurtboxState", ts.Byte);
        FieldDefinition fDownState = GetOrAddNonSerializedField(ec, "__vitaDownedState", ts.Byte);
        FieldDefinition fPursState = GetOrAddNonSerializedField(ec, "__vitaPursuitState", ts.Byte);
        FieldDefinition fTr = GetOrAddNonSerializedField(ec, "__vitaTr", trRef);

        MethodReference isVita = MakeIsVitaRef(module);
        int patched = 0;

        // Reset cached state bytes on OnEnable / OnDisable so re-enabled enemies always resync.
        foreach (string hookName in new[] { "OnEnable", "OnDisable" })
        {
            MethodDefinition hm = ec.Methods.FirstOrDefault(x => x.Name == hookName && x.Parameters.Count == 0 && x.HasBody);
            if (hm != null)
            {
                Repairs.Cleanup.LongBranches(hm.Body);
                Instruction first = hm.Body.Instructions[0];
                Insert(hm, first,
                    Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldc_I4_0), Instruction.Create(OpCodes.Stfld, fDbgHidden),
                    Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldc_I4_0), Instruction.Create(OpCodes.Stfld, fHurtState),
                    Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldc_I4_0), Instruction.Create(OpCodes.Stfld, fDownState),
                    Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldc_I4_0), Instruction.Create(OpCodes.Stfld, fPursState));
                changed.Add(hm);
            }
        }

        // 2a. EnemyController::Update: skip debugHP.gameObject.SetActive(false) + TMP_Text.set_text("") when already hidden.
        MethodDefinition upd = ec.Methods.FirstOrDefault(x => x.Name == "Update" && x.Parameters.Count == 0 && x.HasBody);
        FieldDefinition fScouter = cheats.Fields.FirstOrDefault(f => f.Name == "scouter" && f.IsStatic);
        if (upd != null && fScouter != null)
        {
            Repairs.Cleanup.LongBranches(upd.Body);
            var code = upd.Body.Instructions;
            Instruction scIns = code.FirstOrDefault(i => i.OpCode == OpCodes.Ldsfld && Uses(i, "Cheats", "scouter"));
            if (scIns != null)
            {
                Instruction dbgStart = scIns;
                while (dbgStart != null && !(dbgStart.OpCode == OpCodes.Ldfld && Uses(dbgStart, "EnemyController", "debugHP")))
                    dbgStart = dbgStart.Previous;
                if (dbgStart != null && dbgStart.Previous != null && dbgStart.Previous.OpCode == OpCodes.Ldarg_0)
                    dbgStart = dbgStart.Previous;
                else
                    dbgStart = null;
                Instruction setText = scIns;
                while (setText != null && !Uses(setText, "TMPro.TMP_Text", "set_text"))
                    setText = setText.Next;
                if (dbgStart != null && setText != null && setText.Next != null)
                {
                    Instruction afterText = setText.Next;
                    Instruction resetFlag = Instruction.Create(OpCodes.Ldarg_0);
                    Insert(upd, dbgStart,
                        Instruction.Create(OpCodes.Call, isVita),
                        Instruction.Create(OpCodes.Brfalse, dbgStart),
                        Instruction.Create(OpCodes.Ldsfld, fScouter),
                        Instruction.Create(OpCodes.Brtrue, resetFlag),
                        Instruction.Create(OpCodes.Ldarg_0),
                        Instruction.Create(OpCodes.Ldfld, fDbgHidden),
                        Instruction.Create(OpCodes.Brtrue, afterText),
                        Instruction.Create(OpCodes.Ldarg_0),
                        Instruction.Create(OpCodes.Ldc_I4_1),
                        Instruction.Create(OpCodes.Stfld, fDbgHidden),
                        Instruction.Create(OpCodes.Br, dbgStart),
                        resetFlag,
                        Instruction.Create(OpCodes.Ldc_I4_0),
                        Instruction.Create(OpCodes.Stfld, fDbgHidden));
                    changed.Add(upd);
                    patched++;
                }
            }
        }

        // 2b. EnemyController::UpdateDataBlock optimizations.
        MethodDefinition udb = ec.Methods.FirstOrDefault(x => x.Name == "UpdateDataBlock" && x.Parameters.Count == 0 && x.HasBody);
        FieldDefinition fState = ec.Fields.FirstOrDefault(f => f.Name == "state");
        FieldDefinition fStagger = ec.Fields.FirstOrDefault(f => f.Name == "staggerType");
        FieldDefinition fAnim = ec.Fields.FirstOrDefault(f => f.Name == "animator");
        if (udb != null && fState != null && fStagger != null && fAnim != null)
        {
            Repairs.Cleanup.LongBranches(udb.Body);
            var code = udb.Body.Instructions;

            // (i) SnapLocalYZero: replace 3x get_transform() + 2x get_localPosition() + set_localPosition() on Vita.
            Instruction stUpdTimer = code.FirstOrDefault(i =>
                i.OpCode == OpCodes.Stfld && Uses(i, "EnemyController", "updateTimer") &&
                i.Previous != null && i.Previous.OpCode == OpCodes.Ldc_R4);
            if (stUpdTimer != null && stUpdTimer.Next != null)
            {
                Instruction snapStart = stUpdTimer.Next;
                Instruction setLp = snapStart;
                int steps = 0;
                while (setLp != null && steps < 40 && !Uses(setLp, "UnityEngine.Transform", "set_localPosition"))
                {
                    setLp = setLp.Next;
                    steps++;
                }
                if (setLp != null && setLp.Next != null && Uses(setLp, "UnityEngine.Transform", "set_localPosition"))
                {
                    var snapHelper = RuntimeCall(module, "SnapLocalYZero", ts.Void, new ByReferenceType(trRef), compRef);
                    Insert(udb, snapStart,
                        Instruction.Create(OpCodes.Call, isVita),
                        Instruction.Create(OpCodes.Brfalse, snapStart),
                        Instruction.Create(OpCodes.Ldarg_0),
                        Instruction.Create(OpCodes.Ldflda, fTr),
                        Instruction.Create(OpCodes.Ldarg_0),
                        Instruction.Create(OpCodes.Call, snapHelper),
                        Instruction.Create(OpCodes.Br, setLp.Next));
                    patched++;
                }
            }

            // (ii) Cached hurtbox.SetActive, animator.SetBool(anim_Pursuit), downedHitbox.SetActive.
            var setActCached = RuntimeCall(module, "SetActiveCached", ts.Void, goRef, ts.Boolean, new ByReferenceType(ts.Byte));
            var setBoolCached = RuntimeCall(module, "SetBoolCached", ts.Void, fAnim.FieldType, ts.Int32, ts.Boolean, new ByReferenceType(ts.Byte));

            // Find the 1st GameObject::SetActive (hurtbox), Animator::SetBool (anim_Pursuit), and 2nd GameObject::SetActive (downedHitbox).
            Instruction[] setActs = code.Where(i => Uses(i, "UnityEngine.GameObject", "SetActive")).ToArray();
            Instruction setBool = code.FirstOrDefault(i => Uses(i, "UnityEngine.Animator", "SetBool"));
            if (setActs.Length >= 2 && setBool != null)
            {
                // hurtbox.SetActive (setActs[0])
                Instruction a0 = setActs[0];
                if (a0.Next != null)
                {
                    Insert(udb, a0,
                        Instruction.Create(OpCodes.Call, isVita),
                        Instruction.Create(OpCodes.Brfalse, a0),
                        Instruction.Create(OpCodes.Ldarg_0),
                        Instruction.Create(OpCodes.Ldflda, fHurtState),
                        Instruction.Create(OpCodes.Call, setActCached),
                        Instruction.Create(OpCodes.Br, a0.Next));
                    patched++;
                }
                // animator.SetBool(anim_Pursuit, bool)
                if (setBool.Next != null)
                {
                    Insert(udb, setBool,
                        Instruction.Create(OpCodes.Call, isVita),
                        Instruction.Create(OpCodes.Brfalse, setBool),
                        Instruction.Create(OpCodes.Ldarg_0),
                        Instruction.Create(OpCodes.Ldflda, fPursState),
                        Instruction.Create(OpCodes.Call, setBoolCached),
                        Instruction.Create(OpCodes.Br, setBool.Next));
                    patched++;
                }
                // downedHitbox.SetActive (setActs[1])
                Instruction a1 = setActs[1];
                if (a1.Next != null)
                {
                    Insert(udb, a1,
                        Instruction.Create(OpCodes.Call, isVita),
                        Instruction.Create(OpCodes.Brfalse, a1),
                        Instruction.Create(OpCodes.Ldarg_0),
                        Instruction.Create(OpCodes.Ldflda, fDownState),
                        Instruction.Create(OpCodes.Call, setActCached),
                        Instruction.Create(OpCodes.Br, a1.Next));
                    patched++;
                }
            }

            // (iii) Pre-check (state == 2 || (uint)staggerType <= 1u) before WeaponHurtbox & WeaponHurtboxAlt activeSelf checks.
            Instruction whLoad = code.FirstOrDefault(i => i.OpCode == OpCodes.Ldfld && Uses(i, "EnemyController", "WeaponHurtbox"));
            Instruction whAltSet = code.LastOrDefault(i => Uses(i, "UnityEngine.GameObject", "SetActive"));
            if (whLoad != null && whLoad.Previous != null && whLoad.Previous.OpCode == OpCodes.Ldarg_0 &&
                whAltSet != null && whAltSet.Next != null && code.IndexOf(whLoad) < code.IndexOf(whAltSet))
            {
                Instruction whStart = whLoad.Previous;
                Instruction afterBoth = whAltSet.Next;
                Insert(udb, whStart,
                    Instruction.Create(OpCodes.Call, isVita),
                    Instruction.Create(OpCodes.Brfalse, whStart),
                    Instruction.Create(OpCodes.Ldarg_0),
                    Instruction.Create(OpCodes.Ldfld, fState),
                    Instruction.Create(OpCodes.Ldc_I4_2),
                    Instruction.Create(OpCodes.Beq, afterBoth),
                    Instruction.Create(OpCodes.Ldarg_0),
                    Instruction.Create(OpCodes.Ldfld, fStagger),
                    Instruction.Create(OpCodes.Ldc_I4_1),
                    Instruction.Create(OpCodes.Ble_Un, afterBoth));
                patched++;
            }

            changed.Add(udb);
        }

        if (patched > 0)
            log.Add(Tag + " optimized EnemyController::Update/UpdateDataBlock on Vita (" + patched + " hooks)");
        else
            errors.Add(Tag + ": EnemyController optimization matched 0 sites");
        return patched > 0 ? 1 : 0;
    }

    // 3. AutoRotate: cache Transform + per-frame deltaTime + pure-managed Euler quaternion on Vita.
    static int OptimizeAutoRotate(
        ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType("AutoRotate");
        MethodDefinition upd = td == null ? null : td.Methods.FirstOrDefault(
            x => x.Name == "Update" && x.Parameters.Count == 0 && x.HasBody);
        FieldDefinition fRot = td == null ? null : td.Fields.FirstOrDefault(f => f.Name == "rotation");
        FieldDefinition fWorld = td == null ? null : td.Fields.FirstOrDefault(f => f.Name == "world");
        AssemblyNameReference core = module.AssemblyReferences.FirstOrDefault(
            r => string.Equals(r.Name, "UnityEngine.CoreModule", StringComparison.OrdinalIgnoreCase));
        if (upd == null || fRot == null || fWorld == null || core == null)
        {
            errors.Add(Tag + ": AutoRotate::Update/rotation/world missing");
            return 0;
        }
        var ts = module.TypeSystem;
        var trRef = new TypeReference("UnityEngine", "Transform", module, core);
        var compRef = new TypeReference("UnityEngine", "Component", module, core);
        FieldDefinition fTr = GetOrAddNonSerializedField(td, "__vitaTr", trRef);
        var helper = RuntimeCall(module, "AutoRotateUpdate", ts.Void,
            new ByReferenceType(trRef), compRef, fRot.FieldType, ts.Boolean);

        Repairs.Cleanup.LongBranches(upd.Body);
        Instruction first = upd.Body.Instructions[0];
        Insert(upd, first,
            Instruction.Create(OpCodes.Call, MakeIsVitaRef(module)),
            Instruction.Create(OpCodes.Brfalse, first),
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Ldflda, fTr),
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Ldfld, fRot),
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Ldfld, fWorld),
            Instruction.Create(OpCodes.Call, helper),
            Instruction.Create(OpCodes.Ret));
        changed.Add(upd);
        log.Add(Tag + " optimized AutoRotate::Update() on Vita");
        return 1;
    }

    // 4. ImprovedAnchor, Anchor, and AraNestLidUndistort: cached Transform & dirty-checked writes on Vita.
    static int OptimizeAnchorsAndAraLid(
        ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        AssemblyNameReference core = module.AssemblyReferences.FirstOrDefault(
            r => string.Equals(r.Name, "UnityEngine.CoreModule", StringComparison.OrdinalIgnoreCase));
        if (core == null) return 0;
        var ts = module.TypeSystem;
        var trRef = new TypeReference("UnityEngine", "Transform", module, core);
        var compRef = new TypeReference("UnityEngine", "Component", module, core);
        var quatRef = new TypeReference("UnityEngine", "Quaternion", module, core) { IsValueType = true };
        MethodReference isVita = MakeIsVitaRef(module);
        int hits = 0;

        // ImprovedAnchor::Update
        TypeDefinition ia = module.GetType("ImprovedAnchor");
        MethodDefinition iaUpd = ia == null ? null : ia.Methods.FirstOrDefault(x => x.Name == "Update" && x.Parameters.Count == 0 && x.HasBody);
        FieldDefinition fOff = ia == null ? null : ia.Fields.FirstOrDefault(f => f.Name == "offset");
        FieldDefinition fLx = ia == null ? null : ia.Fields.FirstOrDefault(f => f.Name == "LockX");
        FieldDefinition fLy = ia == null ? null : ia.Fields.FirstOrDefault(f => f.Name == "LockY");
        FieldDefinition fLz = ia == null ? null : ia.Fields.FirstOrDefault(f => f.Name == "LockZ");
        if (iaUpd != null && fOff != null && fLx != null && fLy != null && fLz != null)
        {
            FieldDefinition fTr = GetOrAddNonSerializedField(ia, "__vitaTr", trRef);
            var helper = RuntimeCall(module, "ImprovedAnchorUpdate", ts.Void,
                new ByReferenceType(trRef), compRef, fOff.FieldType, ts.Boolean, ts.Boolean, ts.Boolean);
            Repairs.Cleanup.LongBranches(iaUpd.Body);
            Instruction first = iaUpd.Body.Instructions[0];
            Insert(iaUpd, first,
                Instruction.Create(OpCodes.Call, isVita),
                Instruction.Create(OpCodes.Brfalse, first),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldflda, fTr),
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, fOff),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, fLx),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, fLy),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, fLz),
                Instruction.Create(OpCodes.Call, helper),
                Instruction.Create(OpCodes.Ret));
            changed.Add(iaUpd);
            hits++;
        }

        // Anchor::Update
        TypeDefinition an = module.GetType("Anchor");
        MethodDefinition anUpd = an == null ? null : an.Methods.FirstOrDefault(x => x.Name == "Update" && x.Parameters.Count == 0 && x.HasBody);
        FieldDefinition fAnc = an == null ? null : an.Fields.FirstOrDefault(f => f.Name == "anchored");
        FieldDefinition fPos = an == null ? null : an.Fields.FirstOrDefault(f => f.Name == "anchor");
        if (anUpd != null && fAnc != null && fPos != null)
        {
            FieldDefinition fTr = GetOrAddNonSerializedField(an, "__vitaTr", trRef);
            var helper = RuntimeCall(module, "AnchorUpdate", ts.Void,
                new ByReferenceType(trRef), compRef, ts.Boolean, new ByReferenceType(fPos.FieldType));
            Repairs.Cleanup.LongBranches(anUpd.Body);
            Instruction first = anUpd.Body.Instructions[0];
            Insert(anUpd, first,
                Instruction.Create(OpCodes.Call, isVita),
                Instruction.Create(OpCodes.Brfalse, first),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldflda, fTr),
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, fAnc),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldflda, fPos),
                Instruction.Create(OpCodes.Call, helper),
                Instruction.Create(OpCodes.Ret));
            changed.Add(anUpd);
            hits++;
        }

        // AraNestLidUndistort::Update
        TypeDefinition ara = module.GetType("AraNestLidUndistort");
        MethodDefinition araUpd = ara == null ? null : ara.Methods.FirstOrDefault(x => x.Name == "Update" && x.Parameters.Count == 0 && x.HasBody);
        FieldDefinition fRef = ara == null ? null : ara.Fields.FirstOrDefault(f => f.Name == "reference");
        if (araUpd != null && fRef != null)
        {
            FieldDefinition fValid = GetOrAddNonSerializedField(ara, "__vitaRotValid", ts.Byte);
            FieldDefinition fLast = GetOrAddNonSerializedField(ara, "__vitaLastRot", quatRef);
            var helper = RuntimeCall(module, "IsLocalRotUnchanged", ts.Boolean,
                new ByReferenceType(ts.Byte), new ByReferenceType(quatRef), trRef);
            Repairs.Cleanup.LongBranches(araUpd.Body);
            Instruction first = araUpd.Body.Instructions[0];
            Insert(araUpd, first,
                Instruction.Create(OpCodes.Call, isVita),
                Instruction.Create(OpCodes.Brfalse, first),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldflda, fValid),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldflda, fLast),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, fRef),
                Instruction.Create(OpCodes.Call, helper),
                Instruction.Create(OpCodes.Brfalse, first),
                Instruction.Create(OpCodes.Ret));
            changed.Add(araUpd);
            hits++;
        }

        if (hits == 3)
            log.Add(Tag + " optimized ImprovedAnchor, Anchor, and AraNestLidUndistort on Vita");
        else
            errors.Add(Tag + ": expected 3 anchor/lid hooks, patched " + hits);
        return hits;
    }

    // 5. AudioDistanceBased: staggered 1/6 cadence (spreads 32 instances across 6 frames),
    // per-frame cached player.position, and dirty-checked FMOD SetParameter / AudioSource.volume.
    static int OptimizeAudioDistanceBased(
        ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType("AudioDistanceBased");
        MethodDefinition upd = td == null ? null : td.Methods.FirstOrDefault(
            x => x.Name == "Update" && x.Parameters.Count == 0 && x.HasBody);
        AssemblyNameReference core = module.AssemblyReferences.FirstOrDefault(
            r => string.Equals(r.Name, "UnityEngine.CoreModule", StringComparison.OrdinalIgnoreCase));
        if (upd == null || core == null)
        {
            errors.Add(Tag + ": AudioDistanceBased::Update missing");
            return 0;
        }
        var ts = module.TypeSystem;
        var objRef = new TypeReference("UnityEngine", "Object", module, core);
        var trRef = new TypeReference("UnityEngine", "Transform", module, core);
        var vec3Ref = new TypeReference("UnityEngine", "Vector3", module, core) { IsValueType = true };
        MethodReference isVita = MakeIsVitaRef(module);

        FieldDefinition fSent = GetOrAddNonSerializedField(td, "__vitaVolSent", ts.Byte);
        FieldDefinition fLast = GetOrAddNonSerializedField(td, "__vitaLastVol", ts.Single);

        Repairs.Cleanup.LongBranches(upd.Body);

        // Replace `player.position` icalls with VitaRuntime.GetCachedTransformPos(player) on Vita.
        var getCachedPos = RuntimeCall(module, "GetCachedTransformPos", vec3Ref, trRef);
        Instruction[] playerPosCalls = upd.Body.Instructions.Where(i =>
            Uses(i, "UnityEngine.Transform", "get_position") &&
            i.Previous != null && Uses(i.Previous, "AudioDistanceBased", "player")).ToArray();
        foreach (Instruction posCall in playerPosCalls)
        {
            if (posCall.Next == null) continue;
            Insert(upd, posCall,
                Instruction.Create(OpCodes.Call, isVita),
                Instruction.Create(OpCodes.Brfalse, posCall),
                Instruction.Create(OpCodes.Call, getCachedPos),
                Instruction.Create(OpCodes.Br, posCall.Next));
        }

        // Dirty-check FMOD StudioEventEmitter::SetParameter("DistanceVolume", loc0, false).
        Instruction setParam = upd.Body.Instructions.FirstOrDefault(i =>
            Uses(i, "FMODUnity.StudioEventEmitter", "SetParameter"));
        if (setParam != null && setParam.Previous != null && setParam.Previous.Previous != null &&
            setParam.Previous.Previous.Previous != null && setParam.Previous.Previous.Previous.Previous != null)
        {
            Instruction loadEmitter = setParam.Previous.Previous.Previous.Previous; // ldloc.s V_10
            Instruction loadVol = setParam.Previous.Previous; // ldloc.0
            if (loadVol.OpCode == OpCodes.Ldloc_0)
            {
                var isUnchanged = RuntimeCall(module, "IsFloatUnchanged", ts.Boolean,
                    new ByReferenceType(ts.Byte), new ByReferenceType(ts.Single), ts.Single);
                Insert(upd, loadEmitter,
                    Instruction.Create(OpCodes.Call, isVita),
                    Instruction.Create(OpCodes.Brfalse, loadEmitter),
                    Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldflda, fSent),
                    Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldflda, fLast),
                    Instruction.Create(OpCodes.Ldloc_0),
                    Instruction.Create(OpCodes.Call, isUnchanged),
                    Instruction.Create(OpCodes.Brfalse, loadEmitter),
                    Instruction.Create(OpCodes.Ret));
            }
        }

        // Dirty-check AudioSource::set_volume(float).
        FieldDefinition fAs = td.Fields.FirstOrDefault(f => f.Name == "_as");
        if (fAs != null)
        {
            var setVolCached = RuntimeCall(module, "SetAudioVolumeCached", ts.Void,
                fAs.FieldType, ts.Single, new ByReferenceType(ts.Byte), new ByReferenceType(ts.Single));
            Instruction[] setVols = upd.Body.Instructions.Where(i =>
                Uses(i, "UnityEngine.AudioSource", "set_volume")).ToArray();
            foreach (Instruction sv in setVols)
            {
                if (sv.Next == null) continue;
                Insert(upd, sv,
                    Instruction.Create(OpCodes.Call, isVita),
                    Instruction.Create(OpCodes.Brfalse, sv),
                    Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldflda, fSent),
                    Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldflda, fLast),
                    Instruction.Create(OpCodes.Call, setVolCached),
                    Instruction.Create(OpCodes.Br, sv.Next));
            }
        }

        // Prepend staggered 1/6 cadence guard with cached per-instance GetInstanceID() (1 icall per instance).
        FieldDefinition fStaggerId = GetOrAddNonSerializedField(td, "__vitaStaggerId", ts.Int64);
        var skipStag = RuntimeCall(module, "ShouldSkipStaggeredCached", ts.Boolean,
            new ByReferenceType(ts.Int64), objRef, ts.Int32);
        Instruction first = upd.Body.Instructions[0];
        Insert(upd, first,
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Ldflda, fStaggerId),
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Ldc_I4_6),
            Instruction.Create(OpCodes.Call, skipStag),
            Instruction.Create(OpCodes.Brfalse, first),
            Instruction.Create(OpCodes.Ret));

        changed.Add(upd);
        log.Add(Tag + " optimized AudioDistanceBased::Update() (staggered 1/6, cached player pos, dirty-checked volume) on Vita");
        return 1;
    }

    // 6. FMODUnity.RuntimeManager: skip To3DAttributes + EventInstance.set3DAttributes for
    // stationary attachedInstances on Vita (also avoids dirtying FmodInstance for LateTick).
    static int OptimizeFmodAttachedInstances(
        ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        TypeDefinition rm = module.GetType("FMODUnity.RuntimeManager");
        TypeDefinition ai = rm == null ? null : rm.NestedTypes.FirstOrDefault(t => t.Name == "AttachedInstance");
        MethodDefinition upd = rm == null ? null : rm.Methods.FirstOrDefault(
            x => x.Name == "Update" && x.Parameters.Count == 0 && x.HasBody);
        AssemblyNameReference core = module.AssemblyReferences.FirstOrDefault(
            r => string.Equals(r.Name, "UnityEngine.CoreModule", StringComparison.OrdinalIgnoreCase));
        if (rm == null || ai == null || upd == null || core == null)
        {
            errors.Add(Tag + ": FMODUnity.RuntimeManager/AttachedInstance missing");
            return 0;
        }
        FieldDefinition fAttList = rm.Fields.FirstOrDefault(f => f.Name == "attachedInstances");
        FieldDefinition fTr = ai.Fields.FirstOrDefault(f => f.Name == "transform");
        FieldDefinition fRb = ai.Fields.FirstOrDefault(f => f.Name == "rigidBody");
        FieldDefinition fRb2 = ai.Fields.FirstOrDefault(f => f.Name == "rigidBody2D");
        if (fAttList == null || fTr == null || fRb == null || fRb2 == null)
        {
            errors.Add(Tag + ": AttachedInstance fields missing");
            return 0;
        }

        var ts = module.TypeSystem;
        var vec3Ref = new TypeReference("UnityEngine", "Vector3", module, core) { IsValueType = true };
        var quatRef = new TypeReference("UnityEngine", "Quaternion", module, core) { IsValueType = true };
        FieldDefinition fValid = GetOrAddNonSerializedField(ai, "__vitaPoseValid", ts.Byte);
        FieldDefinition fLastPos = GetOrAddNonSerializedField(ai, "__vitaLastPos", vec3Ref);
        FieldDefinition fLastRot = GetOrAddNonSerializedField(ai, "__vitaLastRot", quatRef);
        FieldDefinition fLastVel = GetOrAddNonSerializedField(ai, "__vitaLastVel", vec3Ref);

        Repairs.Cleanup.LongBranches(upd.Body);
        var code = upd.Body.Instructions;
        // Anchor: right before `attachedInstances[loc4].rigidBody` check (`ldfld rigidBody`).
        Instruction rbLoad = code.FirstOrDefault(i => i.OpCode == OpCodes.Ldfld && Uses(i, ai.FullName, "rigidBody"));
        Instruction set3d = code.FirstOrDefault(i => Uses(i, "FMOD.Studio.EventInstance", "set3DAttributes"));
        if (rbLoad == null || set3d == null || set3d.Next == null || set3d.Next.Next == null)
        {
            errors.Add(Tag + ": unexpected RuntimeManager attachedInstances layout");
            return 0;
        }
        // Walk back from rbLoad to `ldarg.0; ldfld attachedInstances; ldloc.s idx; callvirt get_Item`.
        Instruction getItem = rbLoad.Previous;
        Instruction ldIdx = getItem == null ? null : getItem.Previous;
        Instruction ldAtt = ldIdx == null ? null : ldIdx.Previous;
        Instruction ldThis = ldAtt == null ? null : ldAtt.Previous;
        if (ldThis == null || ldThis.OpCode != OpCodes.Ldarg_0 ||
            !Uses(ldAtt, rm.FullName, "attachedInstances") ||
            !(ldIdx.Operand is VariableDefinition) ||
            !(getItem.Operand is MethodReference))
        {
            errors.Add(Tag + ": unexpected attachedInstances[i].rigidBody sequence");
            return 0;
        }
        // After `set3DAttributes; pop`, next instruction is `ldloc.3; stloc.s V_5; ...; br IL_028E`.
        Instruction skipTarget = set3d.Next.Next;
        var idxVar = (VariableDefinition)ldIdx.Operand;
        var getItemRef = (MethodReference)getItem.Operand;
        var vAi = new VariableDefinition(ai);
        upd.Body.InitLocals = true;
        upd.Body.Variables.Add(vAi);

        var poseCheck = RuntimeCall(module, "IsAttachedPoseUnchanged", ts.Boolean,
            new ByReferenceType(ts.Byte), new ByReferenceType(vec3Ref), new ByReferenceType(quatRef),
            new ByReferenceType(vec3Ref), fTr.FieldType, fRb.FieldType, fRb2.FieldType);

        Insert(upd, ldThis,
            Instruction.Create(OpCodes.Call, MakeIsVitaRef(module)),
            Instruction.Create(OpCodes.Brfalse, ldThis),
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Ldfld, fAttList),
            Instruction.Create(OpCodes.Ldloc, idxVar),
            Instruction.Create(OpCodes.Callvirt, getItemRef),
            Instruction.Create(OpCodes.Stloc, vAi),
            Instruction.Create(OpCodes.Ldloc, vAi), Instruction.Create(OpCodes.Ldflda, fValid),
            Instruction.Create(OpCodes.Ldloc, vAi), Instruction.Create(OpCodes.Ldflda, fLastPos),
            Instruction.Create(OpCodes.Ldloc, vAi), Instruction.Create(OpCodes.Ldflda, fLastRot),
            Instruction.Create(OpCodes.Ldloc, vAi), Instruction.Create(OpCodes.Ldflda, fLastVel),
            Instruction.Create(OpCodes.Ldloc, vAi), Instruction.Create(OpCodes.Ldfld, fTr),
            Instruction.Create(OpCodes.Ldloc, vAi), Instruction.Create(OpCodes.Ldfld, fRb),
            Instruction.Create(OpCodes.Ldloc, vAi), Instruction.Create(OpCodes.Ldfld, fRb2),
            Instruction.Create(OpCodes.Call, poseCheck),
            Instruction.Create(OpCodes.Brtrue, skipTarget));

        changed.Add(upd);
        log.Add(Tag + " added pose dirty-check to FMODUnity.RuntimeManager attachedInstances loop on Vita");
        return 1;
    }

    // 7. AstarPathfindingProject: skip NavmeshUpdates::Update when zero NavmeshClippers have ever
    // been enabled (SIGNALIS uses 0 NavmeshCut/NavmeshAdd) and skip PathReturnQueue::ReturnPaths
    // DateTime.UtcNow RTC syscall + Monitor.Enter when pathReturnQueue.Count == 0 on single-threaded Vita.
    static int OptimizeAstarOnVita(
        ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        var ts = module.TypeSystem;
        MethodReference isVita = MakeIsVitaRef(module);
        int hits = 0;

        // 7a. Pathfinding.NavmeshUpdates::Update
        TypeDefinition nu = module.GetType("Pathfinding.NavmeshUpdates");
        TypeDefinition nc = module.GetType("Pathfinding.NavmeshClipper");
        MethodDefinition nuUpd = nu == null ? null : nu.Methods.FirstOrDefault(
            x => x.Name == "Update" && x.Parameters.Count == 0 && x.HasBody);
        MethodDefinition getAll = nc == null ? null : nc.Methods.FirstOrDefault(
            x => x.Name == "get_allEnabled" && x.IsStatic && x.Parameters.Count == 0);
        if (nuUpd != null && getAll != null)
        {
            var listGit = getAll.ReturnType as GenericInstanceType;
            if (listGit != null)
            {
                var getCount = new MethodReference("get_Count", ts.Int32, listGit) { HasThis = true };
                FieldDefinition fSaw = GetOrAddNonSerializedField(nu, "__vitaSawClipper", ts.Byte, isStatic: true);
                Repairs.Cleanup.LongBranches(nuUpd.Body);
                Instruction first = nuUpd.Body.Instructions[0];
                Instruction retIns = Instruction.Create(OpCodes.Ret);
                Insert(nuUpd, first,
                    Instruction.Create(OpCodes.Call, isVita),
                    Instruction.Create(OpCodes.Brfalse, first),
                    Instruction.Create(OpCodes.Ldsfld, fSaw),
                    Instruction.Create(OpCodes.Brtrue, first),
                    Instruction.Create(OpCodes.Call, getAll),
                    Instruction.Create(OpCodes.Callvirt, getCount),
                    Instruction.Create(OpCodes.Brfalse, retIns),
                    Instruction.Create(OpCodes.Ldc_I4_1),
                    Instruction.Create(OpCodes.Stsfld, fSaw),
                    Instruction.Create(OpCodes.Br, first),
                    retIns);
                changed.Add(nuUpd);
                MethodDefinition nuEnable = nu.Methods.FirstOrDefault(
                    x => x.Name == "HandleOnEnableCallback" && x.Parameters.Count == 1 && x.HasBody);
                if (nuEnable != null)
                {
                    Repairs.Cleanup.LongBranches(nuEnable.Body);
                    Instruction enFirst = nuEnable.Body.Instructions[0];
                    Insert(nuEnable, enFirst,
                        Instruction.Create(OpCodes.Ldc_I4_1),
                        Instruction.Create(OpCodes.Stsfld, fSaw));
                    changed.Add(nuEnable);
                }
                else
                {
                    errors.Add(Tag + ": Pathfinding.NavmeshUpdates::HandleOnEnableCallback missing");
                }
                log.Add(Tag + " guarded Pathfinding.NavmeshUpdates::Update() + HandleOnEnableCallback on Vita");
                hits++;
            }
        }
        else
        {
            errors.Add(Tag + ": Pathfinding.NavmeshUpdates::Update or NavmeshClipper::get_allEnabled missing");
        }

        // 7b. Pathfinding.PathReturnQueue::ReturnPaths(bool)
        TypeDefinition prq = module.GetType("Pathfinding.PathReturnQueue");
        MethodDefinition retPaths = prq == null ? null : prq.Methods.FirstOrDefault(
            x => x.Name == "ReturnPaths" && x.Parameters.Count == 1 && x.HasBody);
        FieldDefinition fQueue = prq == null ? null : prq.Fields.FirstOrDefault(f => f.Name == "pathReturnQueue");
        if (retPaths != null && fQueue != null)
        {
            var qGit = fQueue.FieldType as GenericInstanceType;
            if (qGit != null)
            {
                var getCount = new MethodReference("get_Count", ts.Int32, qGit) { HasThis = true };
                Repairs.Cleanup.LongBranches(retPaths.Body);
                Instruction first = retPaths.Body.Instructions[0];
                Instruction retIns = Instruction.Create(OpCodes.Ret);
                Insert(retPaths, first,
                    Instruction.Create(OpCodes.Call, isVita),
                    Instruction.Create(OpCodes.Brfalse, first),
                    Instruction.Create(OpCodes.Ldarg_0),
                    Instruction.Create(OpCodes.Ldfld, fQueue),
                    Instruction.Create(OpCodes.Callvirt, getCount),
                    Instruction.Create(OpCodes.Brtrue, first),
                    retIns);
                changed.Add(retPaths);
                log.Add(Tag + " added empty-queue fast-out to Pathfinding.PathReturnQueue::ReturnPaths() on Vita");
                hits++;
            }
        }
        else
        {
            errors.Add(Tag + ": Pathfinding.PathReturnQueue::ReturnPaths or pathReturnQueue missing");
        }

        // 7c. Pathfinding.PathProcessor::TickNonMultithreaded() empty-queue idle fast-out (platform-independent).
        // When threadCoroutine is <CalculatePaths>d__36 in state 1 (already blockedBefore && starving) and
        // queue.head == null && !queue.terminate, PopNoBlock(true) is a pure Monitor+EventReset no-op.
        TypeDefinition pp = module.GetType("Pathfinding.PathProcessor");
        TypeDefinition tcq = module.GetType("Pathfinding.ThreadControlQueue");
        MethodDefinition tickNm = pp == null ? null : pp.Methods.FirstOrDefault(
            x => x.Name == "TickNonMultithreaded" && x.Parameters.Count == 0 && x.HasBody);
        FieldDefinition fPpQ = pp == null ? null : pp.Fields.FirstOrDefault(f => f.Name == "queue");
        FieldDefinition fPpCoro = pp == null ? null : pp.Fields.FirstOrDefault(f => f.Name == "threadCoroutine");
        TypeDefinition calcStateTd = pp == null ? null : pp.NestedTypes.FirstOrDefault(
            t => t.Name.StartsWith("<CalculatePaths>d__", StringComparison.Ordinal));
        FieldDefinition fState = calcStateTd == null ? null : calcStateTd.Fields.FirstOrDefault(f => f.Name == "<>1__state");
        FieldDefinition fBlockedBefore = calcStateTd == null ? null : calcStateTd.Fields.FirstOrDefault(
            f => f.Name.StartsWith("<blockedBefore>", StringComparison.Ordinal));
        FieldDefinition fHead = tcq == null ? null : tcq.Fields.FirstOrDefault(f => f.Name == "head");
        FieldDefinition fStarving = tcq == null ? null : tcq.Fields.FirstOrDefault(f => f.Name == "starving");
        FieldDefinition fTerminate = tcq == null ? null : tcq.Fields.FirstOrDefault(f => f.Name == "terminate");
        if (tickNm != null && fPpQ != null && fPpCoro != null && calcStateTd != null &&
            fState != null && fBlockedBefore != null && fHead != null && fStarving != null && fTerminate != null)
        {
            // Promote cross-type accessed private fields to internal (Assembly) so strict runtimes never throw FieldAccessException.
            FieldDefinition[] promoted = { fState, fBlockedBefore, fHead, fStarving, fTerminate };
            foreach (FieldDefinition pf in promoted)
                pf.Attributes = (pf.Attributes & ~FieldAttributes.FieldAccessMask) | FieldAttributes.Assembly;
            Repairs.Cleanup.LongBranches(tickNm.Body);
            tickNm.Body.InitLocals = true;
            var vCoro = new VariableDefinition(calcStateTd);
            var vQ = new VariableDefinition(tcq);
            tickNm.Body.Variables.Add(vCoro);
            tickNm.Body.Variables.Add(vQ);
            Instruction first = tickNm.Body.Instructions[0];
            Insert(tickNm, first,
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Ldfld, fPpCoro),
                Instruction.Create(OpCodes.Isinst, calcStateTd),
                Instruction.Create(OpCodes.Stloc, vCoro),
                Instruction.Create(OpCodes.Ldloc, vCoro),
                Instruction.Create(OpCodes.Brfalse, first),
                Instruction.Create(OpCodes.Ldloc, vCoro),
                Instruction.Create(OpCodes.Ldfld, fState),
                Instruction.Create(OpCodes.Ldc_I4_1),
                Instruction.Create(OpCodes.Bne_Un, first),
                Instruction.Create(OpCodes.Ldloc, vCoro),
                Instruction.Create(OpCodes.Ldfld, fBlockedBefore),
                Instruction.Create(OpCodes.Brfalse, first),
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Ldfld, fPpQ),
                Instruction.Create(OpCodes.Stloc, vQ),
                Instruction.Create(OpCodes.Ldloc, vQ),
                Instruction.Create(OpCodes.Brfalse, first),
                Instruction.Create(OpCodes.Ldloc, vQ),
                Instruction.Create(OpCodes.Ldfld, fHead),
                Instruction.Create(OpCodes.Brtrue, first),
                Instruction.Create(OpCodes.Ldloc, vQ),
                Instruction.Create(OpCodes.Ldfld, fStarving),
                Instruction.Create(OpCodes.Brfalse, first),
                Instruction.Create(OpCodes.Ldloc, vQ),
                Instruction.Create(OpCodes.Ldfld, fTerminate),
                Instruction.Create(OpCodes.Brtrue, first),
                Instruction.Create(OpCodes.Ret));
            changed.Add(tickNm);
            log.Add(Tag + " added empty-queue idle fast-out to Pathfinding.PathProcessor::TickNonMultithreaded()");
            hits++;
        }
        else
        {
            errors.Add(Tag + ": Pathfinding.PathProcessor::TickNonMultithreaded members missing");
        }

        // 7d. AstarPath::Update: skip Application.get_isPlaying() icall on Vita (always true in built player).
        TypeDefinition ap = module.GetType("AstarPath");
        MethodDefinition apUpd = ap == null ? null : ap.Methods.FirstOrDefault(
            x => x.Name == "Update" && x.Parameters.Count == 0 && x.HasBody);
        if (apUpd != null && ReplaceIsPlayingOnVita(module, apUpd))
        {
            changed.Add(apUpd);
            log.Add(Tag + " skipped Application.get_isPlaying() icall in AstarPath::Update() on Vita");
            hits++;
        }

        return hits;
    }

    static bool ReplaceIsPlayingOnVita(ModuleDefinition module, MethodDefinition m)
    {
        Repairs.Cleanup.LongBranches(m.Body);
        var calls = m.Body.Instructions.Where(i => Uses(i, "UnityEngine.Application", "get_isPlaying")).ToArray();
        if (calls.Length == 0) return false;
        MethodReference isVita = MakeIsVitaRef(module);
        ILProcessor il = m.Body.GetILProcessor();
        foreach (Instruction callIns in calls)
        {
            var origRef = (MethodReference)callIns.Operand;
            Instruction doOrig = Instruction.Create(OpCodes.Call, origRef);
            Instruction done = Instruction.Create(OpCodes.Nop);
            // Mutate callIns in-place to `call IsVita` so any incoming branch target stays valid.
            callIns.OpCode = OpCodes.Call;
            callIns.Operand = isVita;
            Instruction brFalse = Instruction.Create(OpCodes.Brfalse, doOrig);
            Instruction pushTrue = Instruction.Create(OpCodes.Ldc_I4_1);
            Instruction brDone = Instruction.Create(OpCodes.Br, done);
            il.InsertAfter(callIns, brFalse);
            il.InsertAfter(brFalse, pushTrue);
            il.InsertAfter(pushTrue, brDone);
            il.InsertAfter(brDone, doOrig);
            il.InsertAfter(doOrig, done);
        }
        return true;
    }

    // 8. KolibriNetworkManager + EnemyController::Update: dirty-checked SetActive & localScale
    // (platform-independent, 100% bit-exact).
    static int OptimizeKolibriNetworkManager(
        ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        AssemblyNameReference core = module.AssemblyReferences.FirstOrDefault(
            r => string.Equals(r.Name, "UnityEngine.CoreModule", StringComparison.OrdinalIgnoreCase));
        if (core == null) return 0;
        var ts = module.TypeSystem;
        var goRef = new TypeReference("UnityEngine", "GameObject", module, core);
        var trRef = new TypeReference("UnityEngine", "Transform", module, core);
        var vec3Ref = new TypeReference("UnityEngine", "Vector3", module, core) { IsValueType = true };
        var setActSafe = RuntimeCall(module, "SetActiveIfChanged", ts.Void, goRef, ts.Boolean);
        var setScaleSafe = RuntimeCall(module, "SetLocalScaleIfChanged", ts.Void, trRef, vec3Ref);

        int sites = 0;
        TypeDefinition knm = module.GetType("KolibriNetworkManager");
        MethodDefinition knmUpd = knm == null ? null : knm.Methods.FirstOrDefault(
            x => x.Name == "Update" && x.Parameters.Count == 0 && x.HasBody);
        if (knmUpd != null)
        {
            int local = 0;
            foreach (Instruction ins in knmUpd.Body.Instructions)
            {
                if (Uses(ins, "UnityEngine.GameObject", "SetActive"))
                {
                    ins.OpCode = OpCodes.Call;
                    ins.Operand = setActSafe;
                    local++;
                }
                else if (Uses(ins, "UnityEngine.Transform", "set_localScale"))
                {
                    ins.OpCode = OpCodes.Call;
                    ins.Operand = setScaleSafe;
                    local++;
                }
            }
            if (local > 0)
            {
                changed.Add(knmUpd);
                sites += local;
            }
        }
        else
        {
            errors.Add(Tag + ": KolibriNetworkManager::Update missing");
        }

        // Also dirty-check GameObject.SetActive inside EnemyController::Update (skips redundant agent.SetActive).
        TypeDefinition ec = module.GetType("EnemyController");
        MethodDefinition ecUpd = ec == null ? null : ec.Methods.FirstOrDefault(
            x => x.Name == "Update" && x.Parameters.Count == 0 && x.HasBody);
        if (ecUpd != null)
        {
            int ecLocal = 0;
            foreach (Instruction ins in ecUpd.Body.Instructions)
            {
                if (Uses(ins, "UnityEngine.GameObject", "SetActive"))
                {
                    ins.OpCode = OpCodes.Call;
                    ins.Operand = setActSafe;
                    ecLocal++;
                }
            }
            if (ecLocal > 0)
            {
                changed.Add(ecUpd);
                sites += ecLocal;
            }
        }

        if (sites > 0)
            log.Add(Tag + " dirty-checked SetActive/localScale in KolibriNetworkManager & EnemyController (" + sites + " sites)");
        return sites > 0 ? 1 : 0;
    }

    // 9. Interactor::Update: cache Comparison<Interaction> delegate (0 GC alloc/frame) and
    // cache Collider2D -> Interaction lookups via VitaRuntime (platform-independent, 100% bit-exact).
    static int OptimizeInteractor(
        ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType("Interactor");
        MethodDefinition upd = td == null ? null : td.Methods.FirstOrDefault(
            x => x.Name == "Update" && x.Parameters.Count == 0 && x.HasBody);
        AssemblyNameReference core = module.AssemblyReferences.FirstOrDefault(
            r => string.Equals(r.Name, "UnityEngine.CoreModule", StringComparison.OrdinalIgnoreCase));
        if (td == null || upd == null || core == null)
        {
            errors.Add(Tag + ": Interactor::Update missing");
            return 0;
        }
        var ts = module.TypeSystem;
        var compRef = new TypeReference("UnityEngine", "Component", module, core);
        Repairs.Cleanup.LongBranches(upd.Body);
        ILProcessor il = upd.Body.GetILProcessor();
        int hits = 0;

        // 9a. Cache `new Comparison<Interaction>(this.SortInteractions)` in a [NonSerialized] field.
        Instruction newCmp = upd.Body.Instructions.FirstOrDefault(i =>
        {
            MethodReference mr = i.Operand as MethodReference;
            return i.OpCode == OpCodes.Newobj &&
                mr != null &&
                mr.DeclaringType.Name.StartsWith("Comparison`1", StringComparison.Ordinal) &&
                i.Previous != null && i.Previous.OpCode == OpCodes.Ldftn &&
                i.Previous.Previous != null && i.Previous.Previous.OpCode == OpCodes.Ldarg_0;
        });
        if (newCmp != null)
        {
            var cmpCtor = (MethodReference)newCmp.Operand;
            var ldftn = newCmp.Previous;
            var ldThis = ldftn.Previous;
            FieldDefinition fCmp = GetOrAddNonSerializedField(td, "__vitaSortCmp", cmpCtor.DeclaringType);
            upd.Body.InitLocals = true;
            var vCmp = new VariableDefinition(cmpCtor.DeclaringType);
            upd.Body.Variables.Add(vCmp);

            // Insert before ldThis: if (__vitaSortCmp != null) goto L_have;
            // Original ldThis; ldftn; newobj creates it; then stloc; ldarg.0; ldloc; stfld; ldloc; L_have:
            Instruction afterNew = newCmp.Next;
            Instruction haveCmp = Instruction.Create(OpCodes.Ldloc, vCmp);
            Insert(upd, ldThis,
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Ldfld, fCmp),
                Instruction.Create(OpCodes.Stloc, vCmp),
                Instruction.Create(OpCodes.Ldloc, vCmp),
                Instruction.Create(OpCodes.Brtrue, haveCmp));
            Insert(upd, afterNew,
                Instruction.Create(OpCodes.Stloc, vCmp),
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Ldloc, vCmp),
                Instruction.Create(OpCodes.Stfld, fCmp),
                haveCmp);
            hits++;
        }

        // 9b. Cache Collider2D.GetComponent<Interaction>() inside hit loop.
        Instruction getComp = upd.Body.Instructions.FirstOrDefault(i =>
        {
            GenericInstanceMethod gim = i.Operand as GenericInstanceMethod;
            return (i.OpCode == OpCodes.Callvirt || i.OpCode == OpCodes.Call) &&
                gim != null &&
                gim.Name == "GetComponent" &&
                gim.DeclaringType.FullName == "UnityEngine.Component" &&
                gim.GenericArguments.Count == 1 &&
                gim.GenericArguments[0].Name == "Interaction";
        });
        if (getComp != null)
        {
            var origGim = (GenericInstanceMethod)getComp.Operand;
            TypeReference interType = origGim.GenericArguments[0];
            var tryGet = RuntimeCall(module, "TryGetCachedInteraction", ts.Boolean, compRef, new ByReferenceType(compRef));
            var store = RuntimeCall(module, "StoreCachedInteraction", ts.Void, compRef, compRef);
            upd.Body.InitLocals = true;
            var vCol = new VariableDefinition(compRef);
            var vRaw = new VariableDefinition(compRef);
            var vInter = new VariableDefinition(interType);
            upd.Body.Variables.Add(vCol);
            upd.Body.Variables.Add(vRaw);
            upd.Body.Variables.Add(vInter);

            Instruction miss = Instruction.Create(OpCodes.Ldloc, vCol);
            Instruction done = Instruction.Create(OpCodes.Ldloc, vInter);
            // Mutate getComp in-place to `stloc vCol` (preserves any incoming branch).
            getComp.OpCode = OpCodes.Stloc;
            getComp.Operand = vCol;
            Instruction[] seq = {
                Instruction.Create(OpCodes.Ldloc, vCol),
                Instruction.Create(OpCodes.Ldloca, vRaw),
                Instruction.Create(OpCodes.Call, tryGet),
                Instruction.Create(OpCodes.Brfalse, miss),
                Instruction.Create(OpCodes.Ldloc, vRaw),
                Instruction.Create(OpCodes.Castclass, interType),
                Instruction.Create(OpCodes.Stloc, vInter),
                Instruction.Create(OpCodes.Br, done),
                miss,
                Instruction.Create(OpCodes.Callvirt, origGim),
                Instruction.Create(OpCodes.Stloc, vInter),
                Instruction.Create(OpCodes.Ldloc, vCol),
                Instruction.Create(OpCodes.Ldloc, vInter),
                Instruction.Create(OpCodes.Call, store),
                done
            };
            Instruction cur = getComp;
            foreach (Instruction s in seq) { il.InsertAfter(cur, s); cur = s; }
            hits++;
        }

        if (hits > 0)
        {
            changed.Add(upd);
            log.Add(Tag + " optimized Interactor::Update (cached sort delegate + Collider2D->Interaction cache, " + hits + " hooks)");
        }
        else
        {
            errors.Add(Tag + ": Interactor::Update matched 0 hooks");
        }
        return hits > 0 ? 1 : 0;
    }

    // 10. Cache immutable Component.transform (`this.transform`) and singleton `PlayerState.player.transform`
    // in hot Update/LateUpdate methods (platform-independent, 100% bit-exact).
    static int OptimizeCachedTransforms(
        ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        AssemblyNameReference core = module.AssemblyReferences.FirstOrDefault(
            r => string.Equals(r.Name, "UnityEngine.CoreModule", StringComparison.OrdinalIgnoreCase));
        if (core == null) return 0;
        var trRef = new TypeReference("UnityEngine", "Transform", module, core);
        var compRef = new TypeReference("UnityEngine", "Component", module, core);
        var goRef = new TypeReference("UnityEngine", "GameObject", module, core);
        var getCachedTr = RuntimeCall(module, "GetCachedTransform", trRef, new ByReferenceType(trRef), compRef);
        var getCachedGoTr = RuntimeCall(module, "GetCachedGoTransform", trRef, goRef);

        var thisTargets = new[] {
            new { Type = "EnemyController", Methods = new[] { "Update", "UpdateDataBlock", "Movement", "LOS" } },
            new { Type = "Interactor", Methods = new[] { "Update", "SortInteractions" } },
            new { Type = "AlternatePlayerController", Methods = new[] { "Update", "UpdateDataBlock" } },
            new { Type = "ParanoidCamera", Methods = new[] { "LateUpdate" } },
            new { Type = "AudioDistanceBased", Methods = new[] { "Update" } },
        };
        int thisSites = 0;
        int playerSites = 0;

        foreach (var entry in thisTargets)
        {
            TypeDefinition td = module.GetType(entry.Type);
            if (td == null) continue;
            FieldDefinition fTr = GetOrAddNonSerializedField(td, "__vitaTr", trRef);
            foreach (string mName in entry.Methods)
            {
                MethodDefinition m = td.Methods.FirstOrDefault(x => x.Name == mName && x.HasBody);
                if (m == null) continue;
                var targets = CollectBranchTargets(m.Body);
                var calls = m.Body.Instructions.Where(i =>
                    Uses(i, "UnityEngine.Component", "get_transform") &&
                    i.Previous != null && i.Previous.OpCode == OpCodes.Ldarg_0 &&
                    !targets.Contains(i)).ToArray();
                if (calls.Length == 0) continue;
                Repairs.Cleanup.LongBranches(m.Body);
                ILProcessor il = m.Body.GetILProcessor();
                foreach (Instruction c in calls)
                {
                    // `ldarg.0; call Component::get_transform()` -> `ldarg.0; ldflda __vitaTr; ldarg.0; call GetCachedTransform`
                    c.OpCode = OpCodes.Ldflda;
                    c.Operand = fTr;
                    Instruction ldThis2 = Instruction.Create(OpCodes.Ldarg_0);
                    Instruction callHelper = Instruction.Create(OpCodes.Call, getCachedTr);
                    il.InsertAfter(c, ldThis2);
                    il.InsertAfter(ldThis2, callHelper);
                    thisSites++;
                }
                changed.Add(m);
            }
        }

        // Replace `ldsfld PlayerState::player; callvirt GameObject::get_transform()` with cached helper.
        var playerTargets = new[] {
            new { Type = "EnemyController", Methods = new[] { "Update", "UpdateDataBlock", "Movement", "LOS" } },
            new { Type = "KolibriManager", Methods = new[] { "Update" } },
        };
        foreach (var entry in playerTargets)
        {
            TypeDefinition td = module.GetType(entry.Type);
            if (td == null) continue;
            foreach (string mName in entry.Methods)
            {
                MethodDefinition m = td.Methods.FirstOrDefault(x => x.Name == mName && x.HasBody);
                if (m == null) continue;
                int local = 0;
                foreach (Instruction ins in m.Body.Instructions)
                {
                    if (Uses(ins, "UnityEngine.GameObject", "get_transform") &&
                        ins.Previous != null && ins.Previous.OpCode == OpCodes.Ldsfld &&
                        Uses(ins.Previous, "PlayerState", "player"))
                    {
                        ins.OpCode = OpCodes.Call;
                        ins.Operand = getCachedGoTr;
                        local++;
                    }
                }
                if (local > 0)
                {
                    changed.Add(m);
                    playerSites += local;
                }
            }
        }

        if (thisSites + playerSites > 0)
            log.Add(Tag + " cached Component.transform (" + thisSites + " sites) and PlayerState.player.transform (" + playerSites + " sites)");
        return (thisSites + playerSites) > 0 ? 1 : 0;
    }

    static HashSet<Instruction> CollectBranchTargets(MethodBody body)
    {
        var set = new HashSet<Instruction>();
        foreach (Instruction i in body.Instructions)
        {
            Instruction t = i.Operand as Instruction;
            if (t != null) set.Add(t);
            else
            {
                Instruction[] arr = i.Operand as Instruction[];
                if (arr != null)
                    foreach (Instruction a in arr) set.Add(a);
            }
        }
        foreach (ExceptionHandler eh in body.ExceptionHandlers)
        {
            if (eh.TryStart != null) set.Add(eh.TryStart);
            if (eh.TryEnd != null) set.Add(eh.TryEnd);
            if (eh.HandlerStart != null) set.Add(eh.HandlerStart);
            if (eh.HandlerEnd != null) set.Add(eh.HandlerEnd);
            if (eh.FilterStart != null) set.Add(eh.FilterStart);
        }
        return set;
    }

    // 11. Lazy per-method Time.deltaTime deduplication in hot Update/LateUpdate methods
    // (0 calls if early-return, 1 call if read 1..19 times; platform-independent, 100% bit-exact).
    static int OptimizeDeltaTimeCalls(
        ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        var ts = module.TypeSystem;
        var targets = new[] {
            new { Type = "EnemyController", Method = "Update" },
            new { Type = "EnemyController", Method = "UpdateDataBlock" },
            new { Type = "EnemyController", Method = "Movement" },
            new { Type = "ThirdPersonCharacter", Method = "UpdateAnimator" },
            new { Type = "PlayerState", Method = "Update" },
            new { Type = "PlayerAttack", Method = "Update" },
            new { Type = "AlternatePlayerController", Method = "Update" },
            new { Type = "PlayerAim", Method = "Update" },
            new { Type = "ParanoidCamera", Method = "LateUpdate" },
            new { Type = "Doorway_Double", Method = "openDoors" },
            new { Type = "Doorway_Double", Method = "closeDoors" },
        };
        int methodsPatched = 0;
        int totalSites = 0;
        foreach (var entry in targets)
        {
            TypeDefinition td = module.GetType(entry.Type);
            MethodDefinition m = td == null ? null : td.Methods.FirstOrDefault(
                x => x.Name == entry.Method && x.HasBody);
            if (m == null) continue;
            var calls = m.Body.Instructions.Where(i => Uses(i, "UnityEngine.Time", "get_deltaTime")).ToArray();
            if (calls.Length < 2) continue;

            Repairs.Cleanup.LongBranches(m.Body);
            m.Body.InitLocals = true;
            var vDt = new VariableDefinition(ts.Single);
            var vHasDt = new VariableDefinition(ts.Boolean);
            m.Body.Variables.Add(vDt);
            m.Body.Variables.Add(vHasDt);
            ILProcessor il = m.Body.GetILProcessor();

            foreach (Instruction ins in calls)
            {
                var origRef = (MethodReference)ins.Operand;
                Instruction useDt = Instruction.Create(OpCodes.Ldloc, vDt);
                // Mutate ins in-place so incoming branches remain valid.
                ins.OpCode = OpCodes.Ldloc;
                ins.Operand = vHasDt;
                Instruction[] seq = {
                    Instruction.Create(OpCodes.Brtrue, useDt),
                    Instruction.Create(OpCodes.Call, origRef),
                    Instruction.Create(OpCodes.Stloc, vDt),
                    Instruction.Create(OpCodes.Ldc_I4_1),
                    Instruction.Create(OpCodes.Stloc, vHasDt),
                    useDt
                };
                Instruction cur = ins;
                foreach (Instruction s in seq) { il.InsertAfter(cur, s); cur = s; }
                totalSites++;
            }
            changed.Add(m);
            methodsPatched++;
        }
        if (methodsPatched > 0)
            log.Add(Tag + " deduplicated Time.deltaTime in " + methodsPatched + " hot methods (" + totalSites + " sites)");
        return methodsPatched > 0 ? 1 : 0;
    }

    // 12. ConnectedDoors::Update: 1/4 throttle on Vita + skip Application.get_isPlaying() icall on Vita.
    static int OptimizeConnectedDoors(
        ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        int n = GuardPeriodicOnVita(module, "ConnectedDoors", "Update", 0, 4, changed, log, errors);
        TypeDefinition td = module.GetType("ConnectedDoors");
        MethodDefinition upd = td == null ? null : td.Methods.FirstOrDefault(
            x => x.Name == "Update" && x.Parameters.Count == 0 && x.HasBody);
        if (upd != null && ReplaceIsPlayingOnVita(module, upd))
        {
            changed.Add(upd);
            log.Add(Tag + " skipped Application.get_isPlaying() icall in ConnectedDoors::Update() on Vita");
        }
        return n;
    }
}
