// Repair live FinalIK, PostProcessing, Camera/Fog, Decal, and Water Rewind gaps
// identified by the scene-reachability sweep.
using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using IL = Mono.Cecil.Cil.Instruction;

static class SceneEffectsFixes
{
    const string Tag = "SCENEFX";
    const string Sin = "0x180256030", Cos = "0x180257270", Tan = "0x180257B20";
    const string Floor = "0x180257770", Ceil = "0x180254E18", Exp = "0x180254EB0";
    const float Deg2Rad = 0.0174532924f;
    const float HalfPi = 1.57079637f;
    const float Pi = 3.14159274f;
    const float TwoPi = 6.28318548f;

    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        int changed = 0;
        Action<string, string, Func<MethodDefinition, bool>> repair = (owner, name, apply) =>
        {
            var type = module.GetType(owner);
            var method = type == null ? null : type.Methods.FirstOrDefault(m => m.Name == name && m.HasBody);
            string key = owner + "::" + name;
            if (method == null)
            {
                errors.Add(Tag + ": unexpected recovery in " + key);
                return;
            }
            // Skip cleanly when an earlier pass (e.g. BootFixes) has already repaired this method.
            if (!method.Body.Instructions.Any(i => IsRewind(i) && !IsRewind(i, "Note")))
            {
                Repairs.Cleanup.RemoveNotes(method);
                log.Add(Tag + " already clean " + method.FullName);
                return;
            }
            if (!apply(method))
            {
                errors.Add(Tag + ": unexpected recovery in " + key);
                return;
            }
            Repairs.Cleanup.RemoveNotes(method);
            if (method.Body.Instructions.Any(i => IsRewind(i)))
            {
                errors.Add(Tag + ": remaining Rewind marker in " + method.FullName);
                return;
            }
            string stackErr = Repairs.StackCheck.Check(method);
            if (stackErr != null)
            {
                errors.Add(Tag + ": " + method.FullName + ": " + stackErr);
                return;
            }
            log.Add(Tag + " restored " + method.FullName);
            ++changed;
        };

        switch (module.Assembly.Name.Name)
        {
            case "Assembly-CSharp":
                repair("UnityEngine.PostProcessing.DepthOfFieldComponent", "Prepare", RepairDofTan);
                repair("UnityEngine.PostProcessing.DepthOfFieldComponent", "CalculateFocalLength", RepairDofTan);
                repair("UnityEngine.PostProcessing.EyeAdaptationComponent", "Prepare", RepairEyeAdaptationPrepare);
                repair("UnityEngine.PostProcessing.EyeAdaptationComponent", "GetHistogramScaleOffsetRes", RepairEyeAdaptationHistogramRes);
                repair("UnityEngine.PostProcessing.MotionBlurComponent/FrameBlendingFilter/Frame", "CalculateWeight", RepairMotionBlurWeight);
                repair("UnityEngine.PostProcessing.TaaComponent", "GetPerspectiveProjectionMatrix", RepairTaaProjection);
                repair("UnityEngine.PostProcessing.ScreenSpaceReflectionComponent", "PopulateCommandBuffer", RepairSsrPopulate);
                repair("UnityEngine.PostProcessing.UserLutComponent", "OnGUI", RepairUserLutOnGui);
                break;
            case "Assembly-CSharp-firstpass":
                repair("RootMotion.FinalIK.IKSolverLookAt", "OnInitiate", RepairLookAtOnInitiate);
                repair("RootMotion.FinalIK.IKSolverLookAt", "GetForwards", RepairLookAtGetForwards);
                repair("RootMotion.Interp", "Float", RepairInterpFloat);
                repair("RootMotion.Interp", "InSine", m => RepairInterpTrig(m, Cos, HalfPi));
                repair("RootMotion.Interp", "OutSine", m => RepairInterpTrig(m, Sin, HalfPi));
                repair("RootMotion.Interp", "InOutSine", m => RepairInterpTrig(m, Cos, Pi));
                repair("RootMotion.Interp", "InElastic", m => RepairInterpElastic(m, true));
                repair("RootMotion.Interp", "OutElastic", m => RepairInterpElastic(m, false));
                repair("ColorSuite", "UpdateLUT", RepairColorSuiteUpdateLut);
                repair("ColorSuite", "EncodeRGBM", RepairColorSuiteEncodeRgbm);
                repair("Kino.Fog", "OnRenderImage", RepairKinoFog);
                repair("LlockhamIndustries.Decals.Projection", "Apply", RepairProjectionApply);
                repair("StylizedWater.StylizedWater", "DisableShadowRendering", RepairStylizedWaterDisable);
                break;
        }
        return changed;
    }

    static bool IsRewind(IL i, string name = null)
    {
        var mr = i == null ? null : i.Operand as MethodReference;
        return mr != null && mr.DeclaringType != null && mr.DeclaringType.FullName == "__Rewind" &&
               (name == null || mr.Name == name);
    }

    static bool Uses(IL i, string type, string name)
    {
        var mr = i == null ? null : i.Operand as MemberReference;
        return mr != null && mr.Name == name && mr.DeclaringType != null &&
               mr.DeclaringType.FullName == type;
    }

    static MethodReference MathfCall(ModuleDefinition m, string name)
    {
        var core = m.AssemblyReferences.Single(a => a.Name == "UnityEngine.CoreModule");
        var mathf = new TypeReference("UnityEngine", "Mathf", m, core);
        var mr = new MethodReference(name, m.TypeSystem.Single, mathf);
        mr.Parameters.Add(new ParameterDefinition(m.TypeSystem.Single));
        return mr;
    }

    static bool IsFloatBitCast(IList<IL> code, int start)
    {
        if (start + 2 >= code.Count) return false;
        bool raw = Convert.ToString(code[start].Operand) == "System.Byte[] System.BitConverter::GetBytes(System.Int32)" &&
                   code[start + 1].OpCode == OpCodes.Ldc_I4_0 &&
                   Convert.ToString(code[start + 2].Operand) == "System.Single System.BitConverter::ToSingle(System.Byte[],System.Int32)";
        bool folded = Convert.ToString(code[start].Operand) == "System.Single System.BitConverter::Int32BitsToSingle(System.Int32)" &&
                      code[start + 1].OpCode == OpCodes.Nop && code[start + 2].OpCode == OpCodes.Nop;
        return raw || folded;
    }

    static bool MatchUndefinedFloat(IList<IL> code, int start)
    {
        return start + 4 < code.Count &&
               code[start].OpCode == OpCodes.Ldstr && (string)code[start].Operand == "__undefined()" &&
               IsRewind(code[start + 1], "Opaque") &&
               Convert.ToString(code[start + 1].Operand) == "T __Rewind::Opaque<System.Int32>(System.String)" &&
               IsFloatBitCast(code, start + 2);
    }

    static int FindEffect(IList<IL> code, string native, int fromIndex = 0)
    {
        string prefix = "__native_" + native + "(";
        for (int i = fromIndex; i < code.Count - 1; ++i)
            if (code[i].OpCode == OpCodes.Ldstr && ((string)code[i].Operand).StartsWith(prefix, StringComparison.Ordinal) &&
                IsRewind(code[i + 1], "Effect"))
                return i;
        return -1;
    }

    static int FindUndefinedFloat(IList<IL> code, int fromIndex = 0)
    {
        for (int i = fromIndex; i < code.Count - 4; ++i)
            if (MatchUndefinedFloat(code, i)) return i;
        return -1;
    }

    static void Replace(MethodBody body, int first, int last, params IL[] replacement)
    {
        Repairs.Edit.ReplaceRange(body, first, last, replacement, body.Method.FullName);
    }

    // --- Assembly-CSharp: PostProcessing ---

    static bool RepairDofTan(MethodDefinition method)
    {
        var body = method.Body;
        var code = body.Instructions;
        int eff = FindEffect(code, Tan);
        int res = eff < 0 ? -1 : FindUndefinedFloat(code, eff + 2);
        if (eff < 0 || res < 0) return false;
        var baseType = method.Module.GetType("UnityEngine.PostProcessing.PostProcessingComponentBase");
        var ctxType = method.Module.GetType("UnityEngine.PostProcessing.PostProcessingContext");
        var ctxField = baseType == null ? null : baseType.Fields.FirstOrDefault(f => f.Name == "context");
        var camField = ctxType == null ? null : ctxType.Fields.FirstOrDefault(f => f.Name == "camera");
        if (ctxField == null || camField == null) return false;
        var getFov = new MethodReference("get_fieldOfView", method.Module.TypeSystem.Single, camField.FieldType) { HasThis = true };

        Repairs.Cleanup.LongBranches(body);
        Replace(body, res, res + 4,
                IL.Create(OpCodes.Ldarg_0),
                IL.Create(OpCodes.Ldfld, ctxField),
                IL.Create(OpCodes.Ldfld, camField),
                IL.Create(OpCodes.Callvirt, getFov),
                IL.Create(OpCodes.Ldc_R4, Deg2Rad * 0.5f),
                IL.Create(OpCodes.Mul),
                IL.Create(OpCodes.Call, MathfCall(method.Module, "Tan")));
        Replace(body, eff, eff + 1);
        return true;
    }

    static bool RepairEyeAdaptationHistogramRes(MethodDefinition method)
    {
        var body = method.Body;
        var code = body.Instructions;
        int effW = FindEffect(code, Floor);
        int effH = effW < 0 ? -1 : FindEffect(code, Floor, effW + 2);
        int resW = effH < 0 ? -1 : FindUndefinedFloat(code, effH + 2);
        int resH = resW < 0 ? -1 : FindUndefinedFloat(code, resW + 5);
        if (resH < 0) return false;

        var baseType = method.Module.GetType("UnityEngine.PostProcessing.PostProcessingComponentBase");
        var ctxType = method.Module.GetType("UnityEngine.PostProcessing.PostProcessingContext");
        var ctxField = baseType == null ? null : baseType.Fields.FirstOrDefault(f => f.Name == "context");
        var getWidth = ctxType == null ? null : ctxType.Methods.FirstOrDefault(r => r.Name == "get_width" && !r.HasParameters);
        var getHeight = ctxType == null ? null : ctxType.Methods.FirstOrDefault(r => r.Name == "get_height" && !r.HasParameters);
        if (ctxField == null || getWidth == null || getHeight == null) return false;

        var floor = MathfCall(method.Module, "Floor");
        Repairs.Cleanup.LongBranches(body);
        Replace(body, resH, resH + 4,
                IL.Create(OpCodes.Ldarg_0), IL.Create(OpCodes.Ldfld, ctxField), IL.Create(OpCodes.Callvirt, getHeight),
                IL.Create(OpCodes.Conv_R4), IL.Create(OpCodes.Ldc_R4, 0.5f), IL.Create(OpCodes.Mul), IL.Create(OpCodes.Call, floor));
        Replace(body, resW, resW + 4,
                IL.Create(OpCodes.Ldarg_0), IL.Create(OpCodes.Ldfld, ctxField), IL.Create(OpCodes.Callvirt, getWidth),
                IL.Create(OpCodes.Conv_R4), IL.Create(OpCodes.Ldc_R4, 0.5f), IL.Create(OpCodes.Mul), IL.Create(OpCodes.Call, floor));
        Replace(body, effH, effH + 1);
        Replace(body, effW, effW + 1);
        return true;
    }

    static bool RepairSsrPopulate(MethodDefinition method)
    {
        var body = method.Body;
        var code = body.Instructions;
        int eff = FindEffect(code, Tan);
        int res = eff < 0 ? -1 : FindUndefinedFloat(code, eff + 2);
        int maskIdx = -1;
        for (int i = 0; i < code.Count - 1; ++i)
            if (code[i].OpCode == OpCodes.Ldstr && (string)code[i].Operand == "__struct_bits(t13)" &&
                IsRewind(code[i + 1], "Opaque"))
            {
                maskIdx = i;
                break;
            }
        if (eff < 0 || res < 0 || maskIdx < 0 || body.Variables.Count <= 22) return false;

        var vCam = body.Variables[22];
        var vMask = body.Variables[13];
        if (vCam.VariableType.FullName != "UnityEngine.Camera" ||
            vMask.VariableType.FullName != "UnityEngine.PostProcessing.ScreenSpaceReflectionModel/ScreenEdgeMask")
            return false;
        var maskDef = vMask.VariableType.Resolve();
        var intensityField = maskDef == null ? null : maskDef.Fields.FirstOrDefault(f => f.Name == "intensity");
        if (intensityField == null) return false;
        var getFov = new MethodReference("get_fieldOfView", method.Module.TypeSystem.Single, vCam.VariableType) { HasThis = true };

        Repairs.Cleanup.LongBranches(body);
        Replace(body, maskIdx, maskIdx + 1,
                IL.Create(OpCodes.Ldloca, vMask),
                IL.Create(OpCodes.Ldfld, intensityField));
        Replace(body, res, res + 4,
                IL.Create(OpCodes.Ldloc, vCam),
                IL.Create(OpCodes.Callvirt, getFov),
                IL.Create(OpCodes.Ldc_R4, 180f),
                IL.Create(OpCodes.Div),
                IL.Create(OpCodes.Ldc_R4, Pi * 0.5f),
                IL.Create(OpCodes.Mul),
                IL.Create(OpCodes.Call, MathfCall(method.Module, "Tan")));
        Replace(body, eff, eff + 1);
        return true;
    }

    static bool RepairUserLutOnGui(MethodDefinition method)
    {
        var m = method.Module;
        var orig = method.Body.Instructions;
        if (!orig.Any(i => IsRewind(i, "Reference") &&
            Convert.ToString(i.Operand) == "T __Rewind::Reference<UnityEngine.Texture>(System.Int64)"))
            return false;

        var getModel = orig.Select(i => i.Operand as MethodReference).FirstOrDefault(r => r != null && r.Name == "get_model");
        var getSettings = orig.Select(i => i.Operand as MethodReference).FirstOrDefault(r => r != null && r.Name == "get_settings");
        var lutField = orig.Select(i => i.Operand as FieldReference).FirstOrDefault(f => f != null && f.Name == "lut");
        var ctxField = orig.Select(i => i.Operand as FieldReference).FirstOrDefault(f => f != null && f.Name == "context");
        var getViewport = orig.Select(i => i.Operand as MethodReference).FirstOrDefault(r => r != null && r.Name == "get_viewport");
        var getRectX = orig.Select(i => i.Operand as MethodReference).FirstOrDefault(r => r != null && r.Name == "get_x");
        var getScreenW = orig.Select(i => i.Operand as MethodReference).FirstOrDefault(r => r != null && r.Name == "get_width" &&
            r.DeclaringType != null && r.DeclaringType.FullName == "UnityEngine.Screen");
        var rectCtor = orig.Select(i => i.Operand as MethodReference).FirstOrDefault(r => r != null &&
            r.FullName == "System.Void UnityEngine.Rect::.ctor(System.Single,System.Single,System.Single,System.Single)");
        var drawTex = orig.Select(i => i.Operand as MethodReference).FirstOrDefault(r => r != null && r.Name == "DrawTexture");
        if (getModel == null || getSettings == null || lutField == null || ctxField == null ||
            getViewport == null || getRectX == null || getScreenW == null || rectCtor == null || drawTex == null)
            return false;

        var texBase = drawTex.Parameters[1].ParameterType;
        var getTexW = new MethodReference("get_width", m.TypeSystem.Int32, texBase) { HasThis = true };
        var getTexH = new MethodReference("get_height", m.TypeSystem.Int32, texBase) { HasThis = true };

        var b = new MethodBody(method) { InitLocals = true };
        var vLut = new VariableDefinition(lutField.FieldType);
        var vVp = new VariableDefinition(getViewport.ReturnType);
        b.Variables.Add(vLut);
        b.Variables.Add(vVp);

        var il = b.GetILProcessor();
        // var lut = this.model.settings.lut;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, getModel);
        il.Emit(OpCodes.Callvirt, getSettings);
        il.Emit(OpCodes.Ldfld, lutField);
        il.Emit(OpCodes.Stloc, vLut);
        // var vp = this.context.viewport;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, ctxField);
        il.Emit(OpCodes.Callvirt, getViewport);
        il.Emit(OpCodes.Stloc, vVp);
        // GUI.DrawTexture(new Rect(vp.x * Screen.width + 8f, 8f, lut.width, lut.height), lut);
        il.Emit(OpCodes.Ldloca, vVp);
        il.Emit(OpCodes.Call, getRectX);
        il.Emit(OpCodes.Call, getScreenW);
        il.Emit(OpCodes.Conv_R4);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Ldc_R4, 8f);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldc_R4, 8f);
        il.Emit(OpCodes.Ldloc, vLut);
        il.Emit(OpCodes.Callvirt, getTexW);
        il.Emit(OpCodes.Conv_R4);
        il.Emit(OpCodes.Ldloc, vLut);
        il.Emit(OpCodes.Callvirt, getTexH);
        il.Emit(OpCodes.Conv_R4);
        il.Emit(OpCodes.Newobj, rectCtor);
        il.Emit(OpCodes.Ldloc, vLut);
        il.Emit(OpCodes.Call, drawTex);
        il.Emit(OpCodes.Ret);

        method.Body = b;
        return true;
    }

    static bool RepairEyeAdaptationPrepare(MethodDefinition method)
    {
        var body = method.Body;
        var code = body.Instructions;
        int effW = FindEffect(code, Floor);
        int effH = effW < 0 ? -1 : FindEffect(code, Floor, effW + 2);
        int resW = effH < 0 ? -1 : FindUndefinedFloat(code, effH + 2);
        int resH = resW < 0 ? -1 : FindUndefinedFloat(code, resW + 5);
        int effMin = resH < 0 ? -1 : FindEffect(code, Exp, resH + 5);
        int effMax = effMin < 0 ? -1 : FindEffect(code, Exp, effMin + 2);
        int resMin = effMax < 0 ? -1 : FindUndefinedFloat(code, effMax + 2);
        int resMax = resMin < 0 ? -1 : FindUndefinedFloat(code, resMin + 5);
        if (resMax < 0) return false;

        var baseType = method.Module.GetType("UnityEngine.PostProcessing.PostProcessingComponentBase");
        var ctxType = method.Module.GetType("UnityEngine.PostProcessing.PostProcessingContext");
        var ctxField = baseType == null ? null : baseType.Fields.FirstOrDefault(f => f.Name == "context");
        var getWidth = ctxType == null ? null : ctxType.Methods.FirstOrDefault(r => r.Name == "get_width" && !r.HasParameters);
        var getHeight = ctxType == null ? null : ctxType.Methods.FirstOrDefault(r => r.Name == "get_height" && !r.HasParameters);
        var minStore = code.FirstOrDefault(i => Uses(i, "UnityEngine.PostProcessing.EyeAdaptationModel/Settings", "minLuminance"));
        var maxStore = code.FirstOrDefault(i => Uses(i, "UnityEngine.PostProcessing.EyeAdaptationModel/Settings", "maxLuminance"));
        var vMin = minStore == null ? null : minStore.Next.Operand as VariableDefinition;
        var vMax = maxStore == null ? null : maxStore.Next.Operand as VariableDefinition;
        if (ctxField == null || getWidth == null || getHeight == null || vMin == null || vMax == null)
            return false;

        var floor = MathfCall(method.Module, "Floor");
        var exp = MathfCall(method.Module, "Exp");
        const float Ln2 = 0.69314718f;

        Repairs.Cleanup.LongBranches(body);
        // Edit backwards so earlier indices stay valid.
        Replace(body, resMax, resMax + 4,
                IL.Create(OpCodes.Ldloc, vMax), IL.Create(OpCodes.Ldc_R4, Ln2), IL.Create(OpCodes.Mul), IL.Create(OpCodes.Call, exp));
        Replace(body, resMin, resMin + 4,
                IL.Create(OpCodes.Ldloc, vMin), IL.Create(OpCodes.Ldc_R4, Ln2), IL.Create(OpCodes.Mul), IL.Create(OpCodes.Call, exp));
        Replace(body, effMax, effMax + 1);
        Replace(body, effMin, effMin + 1);
        Replace(body, resH, resH + 4,
                IL.Create(OpCodes.Ldarg_0), IL.Create(OpCodes.Ldfld, ctxField), IL.Create(OpCodes.Callvirt, getHeight),
                IL.Create(OpCodes.Conv_R4), IL.Create(OpCodes.Ldc_R4, 0.5f), IL.Create(OpCodes.Mul), IL.Create(OpCodes.Call, floor));
        Replace(body, resW, resW + 4,
                IL.Create(OpCodes.Ldarg_0), IL.Create(OpCodes.Ldfld, ctxField), IL.Create(OpCodes.Callvirt, getWidth),
                IL.Create(OpCodes.Conv_R4), IL.Create(OpCodes.Ldc_R4, 0.5f), IL.Create(OpCodes.Mul), IL.Create(OpCodes.Call, floor));
        Replace(body, effH, effH + 1);
        Replace(body, effW, effW + 1);
        return true;
    }

    static bool RepairMotionBlurWeight(MethodDefinition method)
    {
        var body = method.Body;
        var code = body.Instructions;
        int op = -1;
        for (int i = 0; i < code.Count - 1; ++i)
        {
            if (code[i].OpCode == OpCodes.Ldstr && ((string)code[i].Operand).StartsWith("__native_" + Exp + "(", StringComparison.Ordinal) &&
                IsRewind(code[i + 1], "Opaque"))
            {
                op = i;
                break;
            }
        }
        if (op < 1 || code[op - 1].OpCode != OpCodes.Stloc_0) return false;
        Repairs.Cleanup.LongBranches(body);
        Replace(body, op, op + 1,
                IL.Create(OpCodes.Ldloc_0),
                IL.Create(OpCodes.Call, MathfCall(method.Module, "Exp")));
        return true;
    }

    static bool RepairTaaProjection(MethodDefinition method)
    {
        var body = method.Body;
        var code = body.Instructions;
        int eff = FindEffect(code, Tan);
        if (eff < 0) return false;
        var reads = new List<int>();
        for (int pos = eff + 2; ; )
        {
            int next = FindUndefinedFloat(code, pos);
            if (next < 0) break;
            reads.Add(next);
            pos = next + 5;
        }
        if (reads.Count != 4) return false;

        var ctxField = code.Select(i => i.Operand as FieldReference).FirstOrDefault(f => f != null && f.Name == "context");
        var camField = code.Select(i => i.Operand as FieldReference).FirstOrDefault(f => f != null && f.Name == "camera");
        if (ctxField == null || camField == null) return false;
        var getFov = new MethodReference("get_fieldOfView", method.Module.TypeSystem.Single, camField.FieldType) { HasThis = true };

        var tanVar = new VariableDefinition(method.Module.TypeSystem.Single);
        body.Variables.Add(tanVar);

        Repairs.Cleanup.LongBranches(body);
        for (int i = reads.Count - 1; i >= 0; --i)
            Replace(body, reads[i], reads[i] + 4, IL.Create(OpCodes.Ldloc, tanVar));
        Replace(body, eff, eff + 1,
                IL.Create(OpCodes.Ldarg_0),
                IL.Create(OpCodes.Ldfld, ctxField),
                IL.Create(OpCodes.Ldfld, camField),
                IL.Create(OpCodes.Callvirt, getFov),
                IL.Create(OpCodes.Ldc_R4, Deg2Rad * 0.5f),
                IL.Create(OpCodes.Mul),
                IL.Create(OpCodes.Call, MathfCall(method.Module, "Tan")),
                IL.Create(OpCodes.Stloc, tanVar));
        return true;
    }

    // --- Assembly-CSharp-firstpass: RootMotion / FinalIK ---

    // IKSolverLookAt::OnInitiate sets IKPosition = targetTransform.position + root.forward * 3f.
    // Rewind dropped get_position()'s Vector3 return value (pop + __load8/4(__undefined())).
    static bool RepairLookAtOnInitiate(MethodDefinition method)
    {
        var body = method.Body;
        var code = body.Instructions;
        var getPos = code.FirstOrDefault(i => Uses(i, "UnityEngine.Transform", "get_position"));
        var getFwd = code.FirstOrDefault(i => Uses(i, "UnityEngine.Transform", "get_forward"));
        var setIk = code.FirstOrDefault(i => i.OpCode == OpCodes.Stfld &&
            Uses(i, "RootMotion.FinalIK.IKSolver", "IKPosition"));
        if (getPos == null || getFwd == null || setIk == null || getPos.Next.OpCode != OpCodes.Pop)
            return false;

        var vec3 = getPos.Operand is MethodReference ? ((MethodReference)getPos.Operand).ReturnType : null;
        var rootField = getFwd.Previous.Operand as FieldReference;
        var vec3Ctor = code.Select(i => i.Operand as MethodReference)
            .FirstOrDefault(r => r != null && r.FullName == "System.Void UnityEngine.Vector3::.ctor(System.Single,System.Single,System.Single)");
        var fx = new FieldReference("x", method.Module.TypeSystem.Single, vec3);
        var fy = new FieldReference("y", method.Module.TypeSystem.Single, vec3);
        var fz = new FieldReference("z", method.Module.TypeSystem.Single, vec3);
        if (vec3 == null || rootField == null || vec3Ctor == null) return false;

        var vPos = new VariableDefinition(vec3);
        var vFwd = new VariableDefinition(vec3);
        body.Variables.Add(vPos);
        body.Variables.Add(vFwd);

        Repairs.Cleanup.LongBranches(body);
        int start = code.IndexOf(getPos) + 1;
        int end = code.IndexOf(setIk);
        Replace(body, start, end,
                IL.Create(OpCodes.Stloc, vPos),
                IL.Create(OpCodes.Ldarg_0),
                IL.Create(OpCodes.Ldfld, rootField),
                IL.Create(OpCodes.Callvirt, (MethodReference)getFwd.Operand),
                IL.Create(OpCodes.Stloc, vFwd),
                IL.Create(OpCodes.Ldarg_0),
                IL.Create(OpCodes.Ldloca, vPos), IL.Create(OpCodes.Ldfld, fx),
                IL.Create(OpCodes.Ldloca, vFwd), IL.Create(OpCodes.Ldfld, fx), IL.Create(OpCodes.Ldc_R4, 3f), IL.Create(OpCodes.Mul), IL.Create(OpCodes.Add),
                IL.Create(OpCodes.Ldloca, vPos), IL.Create(OpCodes.Ldfld, fy),
                IL.Create(OpCodes.Ldloca, vFwd), IL.Create(OpCodes.Ldfld, fy), IL.Create(OpCodes.Ldc_R4, 3f), IL.Create(OpCodes.Mul), IL.Create(OpCodes.Add),
                IL.Create(OpCodes.Ldloca, vPos), IL.Create(OpCodes.Ldfld, fz),
                IL.Create(OpCodes.Ldloca, vFwd), IL.Create(OpCodes.Ldfld, fz), IL.Create(OpCodes.Ldc_R4, 3f), IL.Create(OpCodes.Mul), IL.Create(OpCodes.Add),
                IL.Create(OpCodes.Newobj, vec3Ctor),
                IL.Create(OpCodes.Stfld, (FieldReference)setIk.Operand));
        return true;
    }

    // IKSolverLookAt::GetForwards smooths clampF (V2 -> V9) clampSmoothing times via:
    //   clampF = Mathf.Sin(clampF * Mathf.PI * 0.5f);
    // Rewind dropped the sinf call and never wrote V9 when clampSmoothing > 0 (leaving V9 == 0f!).
    static bool RepairLookAtGetForwards(MethodDefinition method)
    {
        var body = method.Body;
        var code = body.Instructions;
        int eff = FindEffect(code, Sin);
        var clampSmoothingFld = code.FirstOrDefault(i => Uses(i, "RootMotion.FinalIK.IKSolverLookAt", "clampSmoothing"));
        if (eff < 0 || clampSmoothingFld == null) return false;

        // V2 holds clampF before the smoothing loop; V9 holds the smoothed result consumed by Vector3.Slerp.
        var clampF = body.Variables[2];
        var smoothed = body.Variables[9];
        if (clampF.VariableType.MetadataType != MetadataType.Single ||
            smoothed.VariableType.MetadataType != MetadataType.Single)
            return false;

        // Verify loop entry: ldloc.s V21; conv.u8; stloc.s V4; ldloc.3; stloc.s V8; nop; ldstr "__native_0x180256030(...)"
        var countStore = code[eff - 4];
        var countVar = countStore.Operand as VariableDefinition;
        if (countVar == null || countVar.VariableType.MetadataType != MetadataType.UInt64)
            return false;

        // Verify V9 is initialized from V2 when clampSmoothing <= 0 (at IL_021f: ldloc.2; stloc.s V9)
        if (!code.Any(i => i.OpCode == OpCodes.Ldloc_2 && i.Next != null && i.Next.Operand == smoothed))
            return false;

        Repairs.Cleanup.LongBranches(body);
        // Before entering the loop (right before countStore), copy clampF (V2) into smoothed (V9).
        // Inside the loop, replace the Effect marker with: smoothed = Mathf.Sin(smoothed * HalfPi).
        Replace(body, eff, eff + 1,
                IL.Create(OpCodes.Ldloc, smoothed),
                IL.Create(OpCodes.Ldc_R4, HalfPi),
                IL.Create(OpCodes.Mul),
                IL.Create(OpCodes.Call, MathfCall(method.Module, "Sin")),
                IL.Create(OpCodes.Stloc, smoothed));
        var il = body.GetILProcessor();
        il.InsertBefore(countStore, IL.Create(OpCodes.Ldloc, clampF));
        il.InsertBefore(countStore, IL.Create(OpCodes.Stloc, smoothed));
        return true;
    }

    static bool RepairInterpFloat(MethodDefinition method)
    {
        var body = method.Body;
        var code = body.Instructions;
        // Three sites: cos(t * pi), cos(t * pi/2), sin(t * pi/2)
        var specs = new[] {
            Tuple.Create(Cos, "Cos", Pi),
            Tuple.Create(Cos, "Cos", HalfPi),
            Tuple.Create(Sin, "Sin", HalfPi),
        };
        var edits = new List<Tuple<int, int, string, float>>();
        int pos = 0;
        foreach (var s in specs)
        {
            int eff = FindEffect(code, s.Item1, pos);
            int res = eff < 0 ? -1 : FindUndefinedFloat(code, eff + 2);
            if (eff < 0 || res != eff + 2) return false;
            edits.Add(Tuple.Create(eff, res + 4, s.Item2, s.Item3));
            pos = res + 5;
        }
        Repairs.Cleanup.LongBranches(body);
        for (int i = edits.Count - 1; i >= 0; --i)
        {
            var e = edits[i];
            Replace(body, e.Item1, e.Item2,
                    IL.Create(OpCodes.Ldarg_0),
                    IL.Create(OpCodes.Ldc_R4, e.Item4),
                    IL.Create(OpCodes.Mul),
                    IL.Create(OpCodes.Call, MathfCall(method.Module, e.Item3)));
        }
        return true;
    }

    static bool RepairInterpTrig(MethodDefinition method, string native, float factor)
    {
        var body = method.Body;
        var code = body.Instructions;
        int eff = FindEffect(code, native);
        int res = eff < 0 ? -1 : FindUndefinedFloat(code, eff + 2);
        if (eff < 0 || res != eff + 2) return false;
        Repairs.Cleanup.LongBranches(body);
        Replace(body, eff, res + 4,
                IL.Create(OpCodes.Ldarg_0),
                IL.Create(OpCodes.Ldc_R4, factor),
                IL.Create(OpCodes.Mul),
                IL.Create(OpCodes.Call, MathfCall(method.Module, native == Sin ? "Sin" : "Cos")));
        return true;
    }

    static bool RepairInterpElastic(MethodDefinition method, bool isIn)
    {
        var body = method.Body;
        var code = body.Instructions;
        int eff = FindEffect(code, Sin);
        int res = eff < 0 ? -1 : FindUndefinedFloat(code, eff + 2);
        if (eff < 0 || res < 0) return false;
        // InElastic uses local V3 (t - 1); OutElastic uses arg 0 (t).
        IL loadT = isIn ? IL.Create(OpCodes.Ldloc_3) : IL.Create(OpCodes.Ldarg_0);
        if (isIn && (body.Variables.Count <= 3 || body.Variables[3].VariableType.MetadataType != MetadataType.Single))
            return false;
        Repairs.Cleanup.LongBranches(body);
        Replace(body, res, res + 4,
                loadT,
                IL.Create(OpCodes.Ldc_R4, 0.075f),
                IL.Create(OpCodes.Sub),
                IL.Create(OpCodes.Ldc_R4, TwoPi),
                IL.Create(OpCodes.Mul),
                IL.Create(OpCodes.Ldc_R4, 0.3f),
                IL.Create(OpCodes.Div),
                IL.Create(OpCodes.Call, MathfCall(method.Module, "Sin")));
        Replace(body, eff, eff + 1);
        return true;
    }

    // --- Assembly-CSharp-firstpass: ColorSuite / Kino.Fog / Decals / StylizedWater ---

    static bool RepairColorSuiteUpdateLut(MethodDefinition method)
    {
        var body = method.Body;
        var code = body.Instructions;
        int eff = FindEffect(code, Ceil);
        int res = eff < 0 ? -1 : FindUndefinedFloat(code, eff + 2);
        if (eff < 0 || res != eff + 2) return false;
        var maxCall = code.Select(i => i.Operand as MethodReference)
            .FirstOrDefault(r => r != null && r.FullName == "System.Single UnityEngine.Mathf::Max(System.Single,System.Single)");
        if (maxCall == null || body.Variables.Count < 15) return false;
        var vMaxRG = body.Variables[13];
        var vMaxB = body.Variables[14];
        if (vMaxRG.VariableType.MetadataType != MetadataType.Single || vMaxB.VariableType.MetadataType != MetadataType.Single)
            return false;

        Repairs.Cleanup.LongBranches(body);
        Replace(body, eff, res + 4,
                IL.Create(OpCodes.Ldloc, vMaxRG),
                IL.Create(OpCodes.Ldloc, vMaxB),
                IL.Create(OpCodes.Call, maxCall),
                IL.Create(OpCodes.Ldc_R4, 255f),
                IL.Create(OpCodes.Mul),
                IL.Create(OpCodes.Call, MathfCall(method.Module, "Ceil")));
        return true;
    }

    static bool RepairColorSuiteEncodeRgbm(MethodDefinition method)
    {
        var body = method.Body;
        var code = body.Instructions;
        int eff = FindEffect(code, Ceil);
        int res = eff < 0 ? -1 : FindUndefinedFloat(code, eff + 2);
        if (eff < 0 || res != eff + 2) return false;
        var maxCall = code.Select(i => i.Operand as MethodReference)
            .FirstOrDefault(r => r != null && r.FullName == "System.Single UnityEngine.Mathf::Max(System.Single,System.Single)");
        if (maxCall == null || body.Variables.Count < 2) return false;
        var vMaxB = body.Variables[1];
        if (vMaxB.VariableType.MetadataType != MetadataType.Single) return false;

        Repairs.Cleanup.LongBranches(body);
        Replace(body, eff, res + 4,
                IL.Create(OpCodes.Ldarg_0),
                IL.Create(OpCodes.Ldarg_1),
                IL.Create(OpCodes.Call, maxCall),
                IL.Create(OpCodes.Ldloc, vMaxB),
                IL.Create(OpCodes.Call, maxCall),
                IL.Create(OpCodes.Ldc_R4, 255f),
                IL.Create(OpCodes.Mul),
                IL.Create(OpCodes.Call, MathfCall(method.Module, "Ceil")));
        return true;
    }

    static bool RepairKinoFog(MethodDefinition method)
    {
        var body = method.Body;
        var code = body.Instructions;
        int eff = FindEffect(code, Tan);
        if (eff < 0) return false;
        var reads = new List<int>();
        for (int pos = eff + 2; ; )
        {
            int next = FindUndefinedFloat(code, pos);
            if (next < 0) break;
            reads.Add(next);
            pos = next + 5;
        }
        if (reads.Count != 6) return false;

        var getNear = code.FirstOrDefault(i => Uses(i, "UnityEngine.Camera", "get_nearClipPlane"));
        var camVar = getNear == null ? null : getNear.Previous.Operand as VariableDefinition;
        if (camVar == null || camVar.VariableType.FullName != "UnityEngine.Camera") return false;
        var getFov = new MethodReference("get_fieldOfView", method.Module.TypeSystem.Single, camVar.VariableType) { HasThis = true };
        var tanVar = new VariableDefinition(method.Module.TypeSystem.Single);
        body.Variables.Add(tanVar);

        Repairs.Cleanup.LongBranches(body);
        for (int i = reads.Count - 1; i >= 0; --i)
            Replace(body, reads[i], reads[i] + 4, IL.Create(OpCodes.Ldloc, tanVar));
        Replace(body, eff, eff + 1,
                IL.Create(OpCodes.Ldloc, camVar),
                IL.Create(OpCodes.Callvirt, getFov),
                IL.Create(OpCodes.Ldc_R4, Deg2Rad * 0.5f),
                IL.Create(OpCodes.Mul),
                IL.Create(OpCodes.Call, MathfCall(method.Module, "Tan")),
                IL.Create(OpCodes.Stloc, tanVar));
        return true;
    }

    // LlockhamIndustries.Decals.Projection::Apply sets _NormalCutoff = Mathf.Cos(projectionLimit * Deg2Rad)
    // and also had mask channel locals V1..V4, V6..V9 typed as Int32 holding raw IEEE-754 float bit patterns
    // (0x3F000000 = 0.5f, 0x3F800000 = 1.0f, 0 = 0.0f) passed directly to Color.ctor(float,float,float,float).
    static bool RepairProjectionApply(MethodDefinition method)
    {
        var body = method.Body;
        var code = body.Instructions;
        int eff = FindEffect(code, Cos);
        int res = eff < 0 ? -1 : FindUndefinedFloat(code, eff + 2);
        var projLimit = method.DeclaringType.Fields.FirstOrDefault(f => f.Name == "projectionLimit" &&
            f.FieldType.MetadataType == MetadataType.Single);
        if (eff < 0 || res < 0 || projLimit == null) return false;

        // Also verify and fix the mask channel locals V1..V4, V6..V9 (Int32 -> Single with float constants)
        // and eliminate the bogus Rect.get_zero() store into Vector4 V18.
        int[] maskLocals = new[] { 1, 2, 3, 4, 6, 7, 8, 9 };
        if (body.Variables.Count <= 18) return false;
        foreach (int idx in maskLocals)
            if (body.Variables[idx].VariableType.MetadataType != MetadataType.Int32)
                return false;

        var v18 = body.Variables[18];
        if (v18.VariableType.FullName != "UnityEngine.Vector4") return false;
        var rectZero = code.FirstOrDefault(i => Uses(i, "UnityEngine.Rect", "get_zero") &&
            i.Next != null && i.Next.Operand == v18);
        if (rectZero == null) return false;

        Repairs.Cleanup.LongBranches(body);

        // Fix Cos(projectionLimit * Deg2Rad)
        Replace(body, res, res + 4,
                IL.Create(OpCodes.Ldarg_0),
                IL.Create(OpCodes.Ldfld, projLimit),
                IL.Create(OpCodes.Ldc_R4, Deg2Rad),
                IL.Create(OpCodes.Mul),
                IL.Create(OpCodes.Call, MathfCall(method.Module, "Cos")));
        Replace(body, eff, eff + 1);

        // Fix mask locals from raw float bit-pattern Int32s to proper Single values
        var maskSet = new HashSet<VariableDefinition>(maskLocals.Select(idx => body.Variables[idx]));
        foreach (var v in maskSet) v.VariableType = method.Module.TypeSystem.Single;
        foreach (var ins in code)
        {
            if (ins.Next == null) continue;
            VariableDefinition dst = null;
            if (ins.Next.OpCode == OpCodes.Stloc_1) dst = body.Variables[1];
            else if (ins.Next.OpCode == OpCodes.Stloc_2) dst = body.Variables[2];
            else if (ins.Next.OpCode == OpCodes.Stloc_3) dst = body.Variables[3];
            else if (ins.Next.OpCode == OpCodes.Stloc || ins.Next.OpCode == OpCodes.Stloc_S)
                dst = ins.Next.Operand as VariableDefinition;
            if (dst == null || !maskSet.Contains(dst)) continue;
            if (ins.OpCode == OpCodes.Ldc_I4_0)
            {
                ins.OpCode = OpCodes.Ldc_R4;
                ins.Operand = 0f;
            }
            else if (ins.OpCode == OpCodes.Ldc_I4 && Equals(ins.Operand, 1056964608))
            {
                ins.OpCode = OpCodes.Ldc_R4;
                ins.Operand = 0.5f;
            }
            else if (ins.OpCode == OpCodes.Ldc_I4 && Equals(ins.Operand, 1065353216))
            {
                ins.OpCode = OpCodes.Ldc_R4;
                ins.Operand = 1f;
            }
        }

        // Replace `call Rect::get_zero; stloc.s V18` with `ldloca V18; initobj Vector4`.
        int rzIdx = code.IndexOf(rectZero);
        Replace(body, rzIdx, rzIdx + 1,
                IL.Create(OpCodes.Ldloca, v18),
                IL.Create(OpCodes.Initobj, v18.VariableType));
        return true;
    }

    // StylizedWater::DisableShadowRendering has `try { ... } catch (Exception) { throw; }`
    // where Rewind failed to translate the rethrow (`__ExceptionStackPush` / `__ExceptionStackTop` / `0x180250F0C`).
    static bool RepairStylizedWaterDisable(MethodDefinition method)
    {
        var body = method.Body;
        var code = body.Instructions;
        if (body.ExceptionHandlers.Count != 1) return false;
        var handler = body.ExceptionHandlers[0];
        if (handler.HandlerType != ExceptionHandlerType.Catch ||
            handler.CatchType.FullName != "System.Exception")
            return false;
        if (!code.Any(i => i.OpCode == OpCodes.Ldstr && (string)i.Operand == "__ExceptionStackTop(__frame())") ||
            !code.Any(i => i.OpCode == OpCodes.Ldstr && (string)i.Operand == "__ExceptionStackPush(__frame(), e1)"))
            return false;

        Repairs.Cleanup.LongBranches(body);
        int hStart = code.IndexOf(handler.HandlerStart);
        int hEnd = handler.HandlerEnd == null ? code.Count : code.IndexOf(handler.HandlerEnd);
        // Replace entire catch handler body with `pop; rethrow;`.
        var replacement = new[] {
            IL.Create(OpCodes.Pop),
            IL.Create(OpCodes.Rethrow),
        };
        Replace(body, hStart, hEnd - 1, replacement);
        handler.HandlerStart = code[hStart];
        handler.HandlerEnd = code[hStart + replacement.Length];
        Repairs.Cleanup.RemoveUnreachable(method);
        return true;
    }
}
