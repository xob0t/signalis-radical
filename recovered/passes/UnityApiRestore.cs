// Restores Unity 2020.3 AudioModule and CoreModule API members that IL2CPP stripped from
// SIGNALIS's assemblies (because SIGNALIS used FMOD rather than Unity AudioSource scheduling).
// Every restored InternalCall maps directly to Radical's existing runtime/bindings/{audio,resources}.cpp.
//
// Runs on UnityEngine.CoreModule and UnityEngine.AudioModule before FmodCompat is compiled so both
// csc.exe (compiling FmodCompat) and dn2cpp (transpiling linked/) resolve the exact Unity 2020.3 API.

using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class UnityApiRestore
{
    const string Tag = "UNITYAPI";

    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        if (module == null) return 0;
        string asm = module.Assembly.Name.Name;
        if (asm == "UnityEngine.CoreModule")
            return RestoreCoreModule(module, log, errors);
        if (asm == "UnityEngine.AudioModule")
            return RestoreAudioModule(module, log, errors);
        if (asm == "UnityEngine.ParticleSystemModule")
            return RestoreParticleSystemModule(module, log, errors);
        return 0;
    }

    static int RestoreCoreModule(ModuleDefinition mod, List<string> log, List<string> errors)
    {
        int n = 0;

        // 1. ResourcesAPIInternal.UnloadAsset(Object) + Resources.UnloadAsset(Object)
        TypeDefinition resApi = mod.GetType("UnityEngine.ResourcesAPIInternal");
        TypeDefinition res = mod.GetType("UnityEngine.Resources");
        TypeDefinition objType = mod.GetType("UnityEngine.Object");
        if (resApi != null && res != null && objType != null)
        {
            MethodDefinition internalUnload = resApi.Methods.FirstOrDefault(
                m => m.Name == "UnloadAsset" && m.Parameters.Count == 1);
            if (internalUnload == null)
            {
                internalUnload = MakeInternalCall(
                    "UnloadAsset",
                    MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig,
                    mod.TypeSystem.Void);
                internalUnload.Parameters.Add(new ParameterDefinition("assetToUnload", ParameterAttributes.None, objType));
                resApi.Methods.Add(internalUnload);
                n++;
            }

            if (!res.Methods.Any(m => m.Name == "UnloadAsset" && m.Parameters.Count == 1))
            {
                var pubUnload = new MethodDefinition(
                    "UnloadAsset",
                    MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
                    mod.TypeSystem.Void);
                pubUnload.Parameters.Add(new ParameterDefinition("assetToUnload", ParameterAttributes.None, objType));
                pubUnload.Body = new MethodBody(pubUnload) { InitLocals = true };
                ILProcessor il = pubUnload.Body.GetILProcessor();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, internalUnload);
                il.Emit(OpCodes.Ret);
                res.Methods.Add(pubUnload);
                n++;
            }
        }

        // 2. Application.quitting event (backing field `private static Action quitting` already exists)
        TypeDefinition app = mod.GetType("UnityEngine.Application");
        if (app != null)
            n += RestoreStaticEvent(mod, app, "quitting", errors);

        // 3. SceneManager.sceneUnloaded event (backing field `private static UnityAction<Scene> sceneUnloaded` already exists)
        TypeDefinition sm = mod.GetType("UnityEngine.SceneManagement.SceneManager");
        if (sm != null)
            n += RestoreStaticEvent(mod, sm, "sceneUnloaded", errors);

        // 4. Repair Rewind IL gaps in UnityEngine.Transform::Rotate(Vector3, Space) (called by AutoRotate.Update
        //    in BOS_Adler Falke Arena and other spinning props; previously threw NotSupportedException every frame).
        n += RepairTransformRotate(mod, log, errors);

        // 5. RenderSettings.ambientLight setter (used by VitaRuntime END_Gate blizzard snow lighting;
        //    Radical's runtime/bindings/light.cpp already implements set_ambientLight_Injected).
        n += RestoreRenderSettingsAmbientLightSetter(mod, errors);

        // 6. Light.renderMode + LightRenderMode enum (used by VitaRuntime to force SavePoint lights
        //    per-pixel; Radical's runtime/bindings/light.cpp already implements get/set_renderMode_Injected).
        n += RestoreLightRenderMode(mod, errors);

        if (n > 0) log.Add(Tag + " restored " + n + " stripped UnityEngine.CoreModule member(s)");
        return n;
    }

    static int RestoreLightRenderMode(ModuleDefinition mod, List<string> errors)
    {
        TypeDefinition light = mod.GetType("UnityEngine.Light");
        TypeDefinition objType = mod.GetType("UnityEngine.Object");
        if (light == null || objType == null) return 0;

        MethodDefinition getCachedPtr = objType.Methods.FirstOrDefault(
            m => m.Name == "GetCachedPtr" && !m.IsStatic && m.Parameters.Count == 0);
        if (getCachedPtr == null) return 0;

        int n = 0;
        if ((getCachedPtr.Attributes & MethodAttributes.MemberAccessMask) != MethodAttributes.Assembly &&
            (getCachedPtr.Attributes & MethodAttributes.MemberAccessMask) != MethodAttributes.Public &&
            (getCachedPtr.Attributes & MethodAttributes.MemberAccessMask) != MethodAttributes.Family)
        {
            getCachedPtr.Attributes = (getCachedPtr.Attributes & ~MethodAttributes.MemberAccessMask) |
                                      MethodAttributes.Assembly;
        }

        TypeDefinition modeEnum = mod.GetType("UnityEngine.LightRenderMode");
        if (modeEnum == null)
        {
            TypeReference sysEnum = new TypeReference("System", "Enum", mod, mod.TypeSystem.CoreLibrary);
            modeEnum = new TypeDefinition(
                "UnityEngine", "LightRenderMode",
                TypeAttributes.Public | TypeAttributes.Sealed,
                sysEnum);
            modeEnum.Fields.Add(new FieldDefinition(
                "value__",
                FieldAttributes.Public | FieldAttributes.SpecialName | FieldAttributes.RTSpecialName,
                mod.TypeSystem.Int32));
            string[] names = { "Auto", "ForcePixel", "ForceVertex" };
            for (int i = 0; i < names.Length; i++)
            {
                modeEnum.Fields.Add(new FieldDefinition(
                    names[i],
                    FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal | FieldAttributes.HasDefault,
                    modeEnum) { Constant = i });
            }
            mod.Types.Add(modeEnum);
            n++;
        }

        MethodDefinition getInj = light.Methods.FirstOrDefault(
            m => m.Name == "get_renderMode_Injected" && m.IsStatic && m.Parameters.Count == 1);
        if (getInj == null)
        {
            getInj = MakeInternalCall(
                "get_renderMode_Injected",
                MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig,
                modeEnum);
            getInj.Parameters.Add(new ParameterDefinition("_unity_self", ParameterAttributes.None, mod.TypeSystem.IntPtr));
            light.Methods.Add(getInj);
            n++;
        }

        MethodDefinition setInj = light.Methods.FirstOrDefault(
            m => m.Name == "set_renderMode_Injected" && m.IsStatic && m.Parameters.Count == 2);
        if (setInj == null)
        {
            setInj = MakeInternalCall(
                "set_renderMode_Injected",
                MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig,
                mod.TypeSystem.Void);
            setInj.Parameters.Add(new ParameterDefinition("_unity_self", ParameterAttributes.None, mod.TypeSystem.IntPtr));
            setInj.Parameters.Add(new ParameterDefinition("value", ParameterAttributes.None, modeEnum));
            light.Methods.Add(setInj);
            n++;
        }

        MethodDefinition getter = light.Methods.FirstOrDefault(
            m => m.Name == "get_renderMode" && !m.IsStatic && m.Parameters.Count == 0);
        if (getter == null)
        {
            getter = new MethodDefinition(
                "get_renderMode",
                MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName,
                modeEnum) { HasThis = true };
            getter.Body = new MethodBody(getter) { InitLocals = true };
            ILProcessor il = getter.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, getCachedPtr);
            il.Emit(OpCodes.Call, getInj);
            il.Emit(OpCodes.Ret);
            light.Methods.Add(getter);
            n++;
        }

        MethodDefinition setter = light.Methods.FirstOrDefault(
            m => m.Name == "set_renderMode" && !m.IsStatic && m.Parameters.Count == 1);
        if (setter == null)
        {
            setter = new MethodDefinition(
                "set_renderMode",
                MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName,
                mod.TypeSystem.Void) { HasThis = true };
            setter.Parameters.Add(new ParameterDefinition("value", ParameterAttributes.None, modeEnum));
            setter.Body = new MethodBody(setter) { InitLocals = true };
            ILProcessor il = setter.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, getCachedPtr);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, setInj);
            il.Emit(OpCodes.Ret);
            light.Methods.Add(setter);
            n++;
        }

        PropertyDefinition prop = light.Properties.FirstOrDefault(p => p.Name == "renderMode");
        if (prop == null)
        {
            prop = new PropertyDefinition("renderMode", PropertyAttributes.None, modeEnum);
            light.Properties.Add(prop);
        }
        if (prop.GetMethod == null) prop.GetMethod = getter;
        if (prop.SetMethod == null) prop.SetMethod = setter;
        return n;
    }

    static int RestoreRenderSettingsAmbientLightSetter(ModuleDefinition mod, List<string> errors)
    {
        TypeDefinition rs = mod.GetType("UnityEngine.RenderSettings");
        TypeDefinition color = mod.GetType("UnityEngine.Color");
        if (rs == null || color == null) return 0;

        int n = 0;
        var byRefColor = new ByReferenceType(color);
        MethodDefinition injected = rs.Methods.FirstOrDefault(
            m => m.Name == "set_ambientLight_Injected" && m.IsStatic && m.Parameters.Count == 1);
        if (injected == null)
        {
            injected = MakeInternalCall(
                "set_ambientLight_Injected",
                MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig,
                mod.TypeSystem.Void);
            injected.Parameters.Add(new ParameterDefinition("value", ParameterAttributes.None, byRefColor));
            rs.Methods.Add(injected);
            n++;
        }

        MethodDefinition setter = rs.Methods.FirstOrDefault(
            m => m.Name == "set_ambientLight" && m.IsStatic && m.Parameters.Count == 1);
        if (setter == null)
        {
            setter = new MethodDefinition(
                "set_ambientLight",
                MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig | MethodAttributes.SpecialName,
                mod.TypeSystem.Void);
            var valParam = new ParameterDefinition("value", ParameterAttributes.None, color);
            setter.Parameters.Add(valParam);
            setter.Body = new MethodBody(setter) { InitLocals = true };
            ILProcessor il = setter.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarga_S, valParam);
            il.Emit(OpCodes.Call, injected);
            il.Emit(OpCodes.Ret);
            rs.Methods.Add(setter);
            n++;
        }

        PropertyDefinition prop = rs.Properties.FirstOrDefault(p => p.Name == "ambientLight");
        if (prop != null && prop.SetMethod == null)
            prop.SetMethod = setter;

        return n;
    }

    static int RepairTransformRotate(ModuleDefinition mod, List<string> log, List<string> errors)
    {
        TypeDefinition tr = mod.GetType("UnityEngine.Transform");
        TypeDefinition vec3 = mod.GetType("UnityEngine.Vector3");
        TypeDefinition quat = mod.GetType("UnityEngine.Quaternion");
        TypeDefinition space = mod.GetType("UnityEngine.Space");
        if (tr == null || vec3 == null || quat == null || space == null) return 0;

        MethodDefinition rotate = tr.Methods.FirstOrDefault(
            m => m.Name == "Rotate" && m.Parameters.Count == 2 &&
                 m.Parameters[0].ParameterType.FullName == "UnityEngine.Vector3" &&
                 m.Parameters[1].ParameterType.FullName == "UnityEngine.Space");
        if (rotate == null || !rotate.HasBody) return 0;

        // Only rewrite if the body still has a Rewind gap call (__Rewind_*).
        bool hasGap = rotate.Body.Instructions.Any(delegate(Instruction ins)
        {
            MethodReference mr = ins.Operand as MethodReference;
            return mr != null && mr.Name.StartsWith("__Rewind_", StringComparison.Ordinal);
        });
        if (!hasGap) return 0;

        FieldDefinition fx = vec3.Fields.FirstOrDefault(f => f.Name == "x" && !f.IsStatic);
        FieldDefinition fy = vec3.Fields.FirstOrDefault(f => f.Name == "y" && !f.IsStatic);
        FieldDefinition fz = vec3.Fields.FirstOrDefault(f => f.Name == "z" && !f.IsStatic);
        MethodDefinition euler3 = quat.Methods.FirstOrDefault(
            m => m.Name == "Euler" && m.IsStatic && m.Parameters.Count == 3 &&
                 m.Parameters[0].ParameterType.MetadataType == MetadataType.Single);
        MethodDefinition qMul = quat.Methods.FirstOrDefault(
            m => m.Name == "op_Multiply" && m.IsStatic && m.Parameters.Count == 2 &&
                 m.Parameters[0].ParameterType.FullName == "UnityEngine.Quaternion" &&
                 m.Parameters[1].ParameterType.FullName == "UnityEngine.Quaternion");
        MethodDefinition qInv = quat.Methods.FirstOrDefault(
            m => m.Name == "Inverse" && m.IsStatic && m.Parameters.Count == 1 &&
                 m.Parameters[0].ParameterType.FullName == "UnityEngine.Quaternion");
        MethodDefinition getLocalRot = tr.Methods.FirstOrDefault(m => m.Name == "get_localRotation" && m.Parameters.Count == 0);
        MethodDefinition setLocalRot = tr.Methods.FirstOrDefault(m => m.Name == "set_localRotation" && m.Parameters.Count == 1);
        MethodDefinition getRot = tr.Methods.FirstOrDefault(m => m.Name == "get_rotation" && m.Parameters.Count == 0);
        MethodDefinition setRot = tr.Methods.FirstOrDefault(m => m.Name == "set_rotation" && m.Parameters.Count == 1);
        if (fx == null || fy == null || fz == null || euler3 == null || qMul == null || qInv == null ||
            getLocalRot == null || setLocalRot == null || getRot == null || setRot == null)
        {
            errors.Add(Tag + ": missing Quaternion/Transform helpers for Transform::Rotate repair");
            return 0;
        }

        // Exact Unity implementation of Transform.Rotate(Vector3 eulers, Space relativeTo):
        //   Quaternion q = Quaternion.Euler(eulers.x, eulers.y, eulers.z);
        //   if (relativeTo == Space.Self) localRotation = localRotation * q;
        //   else rotation = rotation * (Quaternion.Inverse(rotation) * q * rotation);
        // (Space.World == 0, Space.Self == 1)
        rotate.Body = new MethodBody(rotate) { InitLocals = true };
        var vQ = new VariableDefinition(quat);
        var vCur = new VariableDefinition(quat);
        rotate.Body.Variables.Add(vQ);
        rotate.Body.Variables.Add(vCur);
        ILProcessor il = rotate.Body.GetILProcessor();

        // vQ = Quaternion.Euler(eulers.x, eulers.y, eulers.z);
        il.Emit(OpCodes.Ldarga_S, rotate.Parameters[0]);
        il.Emit(OpCodes.Ldfld, fx);
        il.Emit(OpCodes.Ldarga_S, rotate.Parameters[0]);
        il.Emit(OpCodes.Ldfld, fy);
        il.Emit(OpCodes.Ldarga_S, rotate.Parameters[0]);
        il.Emit(OpCodes.Ldfld, fz);
        il.Emit(OpCodes.Call, euler3);
        il.Emit(OpCodes.Stloc, vQ);

        Instruction lblWorld = il.Create(OpCodes.Ldarg_0);
        // if (relativeTo != 1 /* Space.Self */) goto lblWorld;
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Bne_Un, lblWorld);

        // this.localRotation = this.localRotation * vQ;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, getLocalRot);
        il.Emit(OpCodes.Ldloc, vQ);
        il.Emit(OpCodes.Call, qMul);
        il.Emit(OpCodes.Call, setLocalRot);
        il.Emit(OpCodes.Ret);

        // lblWorld: vCur = this.rotation; this.rotation = vQ * vCur; (equivalent to r * (r^-1 * q * r))
        il.Append(lblWorld);
        il.Emit(OpCodes.Call, getRot);
        il.Emit(OpCodes.Stloc, vCur);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, vQ);
        il.Emit(OpCodes.Ldloc, vCur);
        il.Emit(OpCodes.Call, qMul);
        il.Emit(OpCodes.Call, setRot);
        il.Emit(OpCodes.Ret);

        log.Add(Tag + " repaired UnityEngine.Transform::Rotate(Vector3, Space) Rewind gap");
        return 1;
    }

    static int RestoreStaticEvent(ModuleDefinition mod, TypeDefinition owner, string fieldName, List<string> errors)
    {
        if (owner.Events.Any(e => e.Name == fieldName)) return 0;
        FieldDefinition field = owner.Fields.FirstOrDefault(f => f.IsStatic && f.Name == fieldName);
        if (field == null)
        {
            errors.Add(Tag + ": missing static field " + owner.FullName + "::" + fieldName);
            return 0;
        }

        TypeReference delType = new TypeReference("System", "Delegate", mod, mod.TypeSystem.CoreLibrary);
        var combine = new MethodReference("Combine", delType, delType) { HasThis = false };
        combine.Parameters.Add(new ParameterDefinition(delType));
        combine.Parameters.Add(new ParameterDefinition(delType));
        var remove = new MethodReference("Remove", delType, delType) { HasThis = false };
        remove.Parameters.Add(new ParameterDefinition(delType));
        remove.Parameters.Add(new ParameterDefinition(delType));

        MethodAttributes attrs = MethodAttributes.Public | MethodAttributes.Static |
                                 MethodAttributes.HideBySig | MethodAttributes.SpecialName;

        var addM = new MethodDefinition("add_" + fieldName, attrs, mod.TypeSystem.Void);
        addM.Parameters.Add(new ParameterDefinition("value", ParameterAttributes.None, field.FieldType));
        addM.Body = new MethodBody(addM) { InitLocals = true };
        {
            ILProcessor il = addM.Body.GetILProcessor();
            il.Emit(OpCodes.Ldsfld, field);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, combine);
            il.Emit(OpCodes.Castclass, field.FieldType);
            il.Emit(OpCodes.Stsfld, field);
            il.Emit(OpCodes.Ret);
        }
        owner.Methods.Add(addM);

        var remM = new MethodDefinition("remove_" + fieldName, attrs, mod.TypeSystem.Void);
        remM.Parameters.Add(new ParameterDefinition("value", ParameterAttributes.None, field.FieldType));
        remM.Body = new MethodBody(remM) { InitLocals = true };
        {
            ILProcessor il = remM.Body.GetILProcessor();
            il.Emit(OpCodes.Ldsfld, field);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, remove);
            il.Emit(OpCodes.Castclass, field.FieldType);
            il.Emit(OpCodes.Stsfld, field);
            il.Emit(OpCodes.Ret);
        }
        owner.Methods.Add(remM);

        var ev = new EventDefinition(fieldName, EventAttributes.None, field.FieldType)
        {
            AddMethod = addM,
            RemoveMethod = remM,
        };
        owner.Events.Add(ev);
        return 1;
    }

    static int RestoreAudioModule(ModuleDefinition mod, List<string> log, List<string> errors)
    {
        int n = 0;

        // 1. UnityEngine.AudioDataLoadState enum
        TypeDefinition loadStateEnum = mod.GetType("UnityEngine.AudioDataLoadState");
        if (loadStateEnum == null)
        {
            TypeReference sysEnum = new TypeReference("System", "Enum", mod, mod.TypeSystem.CoreLibrary);
            loadStateEnum = new TypeDefinition(
                "UnityEngine", "AudioDataLoadState",
                TypeAttributes.Public | TypeAttributes.Sealed,
                sysEnum);
            loadStateEnum.Fields.Add(new FieldDefinition(
                "value__",
                FieldAttributes.Public | FieldAttributes.SpecialName | FieldAttributes.RTSpecialName,
                mod.TypeSystem.Int32));
            string[] names = { "Unloaded", "Loading", "Loaded", "Failed" };
            for (int i = 0; i < names.Length; i++)
            {
                var f = new FieldDefinition(
                    names[i],
                    FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal | FieldAttributes.HasDefault,
                    loadStateEnum)
                { Constant = i };
                loadStateEnum.Fields.Add(f);
            }
            mod.Types.Add(loadStateEnum);
            n++;
        }

        // 2. UnityEngine.AudioSettings.dspTime
        TypeDefinition settings = mod.GetType("UnityEngine.AudioSettings");
        if (settings != null)
            n += EnsureStaticProperty(settings, "dspTime", mod.TypeSystem.Double, true, false);

        // 3. UnityEngine.AudioListener.volume
        TypeDefinition listener = mod.GetType("UnityEngine.AudioListener");
        if (listener != null)
            n += EnsureStaticProperty(listener, "volume", mod.TypeSystem.Single, true, true);

        // 4. UnityEngine.AudioSource properties & scheduling methods
        TypeDefinition src = mod.GetType("UnityEngine.AudioSource");
        if (src != null)
        {
            n += EnsureInstanceProperty(src, "loop", mod.TypeSystem.Boolean, true, true);
            n += EnsureInstanceProperty(src, "spatialBlend", mod.TypeSystem.Single, true, true);
            n += EnsureInstanceProperty(src, "dopplerLevel", mod.TypeSystem.Single, true, true);
            n += EnsureInstanceProperty(src, "panStereo", mod.TypeSystem.Single, true, true);
            n += EnsureInstanceProperty(src, "timeSamples", mod.TypeSystem.Int32, true, true);
            n += EnsureInstanceProperty(src, "priority", mod.TypeSystem.Int32, true, true);

            // Play(double) already exists on AudioSource as an InternalCall; PlayScheduled(double) delegates to it.
            MethodDefinition playDouble = src.Methods.FirstOrDefault(
                m => m.Name == "Play" && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.MetadataType == MetadataType.Double);
            if (playDouble == null)
            {
                playDouble = MakeInternalCall(
                    "Play",
                    MethodAttributes.Private | MethodAttributes.HideBySig,
                    mod.TypeSystem.Void);
                playDouble.HasThis = true;
                playDouble.Parameters.Add(new ParameterDefinition("delay", ParameterAttributes.None, mod.TypeSystem.Double));
                src.Methods.Add(playDouble);
                n++;
            }
            if (!src.Methods.Any(m => m.Name == "PlayScheduled" && m.Parameters.Count == 1))
            {
                var playSched = new MethodDefinition(
                    "PlayScheduled",
                    MethodAttributes.Public | MethodAttributes.HideBySig,
                    mod.TypeSystem.Void) { HasThis = true };
                playSched.Parameters.Add(new ParameterDefinition("time", ParameterAttributes.None, mod.TypeSystem.Double));
                playSched.Body = new MethodBody(playSched) { InitLocals = true };
                ILProcessor il = playSched.Body.GetILProcessor();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Call, playDouble);
                il.Emit(OpCodes.Ret);
                src.Methods.Add(playSched);
                n++;
            }

            if (!src.Methods.Any(m => m.Name == "SetScheduledEndTime" && m.Parameters.Count == 1))
            {
                MethodDefinition endTime = MakeInternalCall(
                    "SetScheduledEndTime",
                    MethodAttributes.Public | MethodAttributes.HideBySig,
                    mod.TypeSystem.Void);
                endTime.HasThis = true;
                endTime.Parameters.Add(new ParameterDefinition("time", ParameterAttributes.None, mod.TypeSystem.Double));
                src.Methods.Add(endTime);
                n++;
            }
        }

        // 5. UnityEngine.AudioClip properties & LoadAudioData
        TypeDefinition clip = mod.GetType("UnityEngine.AudioClip");
        if (clip != null)
        {
            n += EnsureInstanceProperty(clip, "samples", mod.TypeSystem.Int32, true, false);
            n += EnsureInstanceProperty(clip, "frequency", mod.TypeSystem.Int32, true, false);
            n += EnsureInstanceProperty(clip, "loadState", loadStateEnum, true, false);

            if (!clip.Methods.Any(m => m.Name == "LoadAudioData" && m.Parameters.Count == 0))
            {
                MethodDefinition loadData = MakeInternalCall(
                    "LoadAudioData",
                    MethodAttributes.Public | MethodAttributes.HideBySig,
                    mod.TypeSystem.Boolean);
                loadData.HasThis = true;
                clip.Methods.Add(loadData);
                n++;
            }
        }

        if (n > 0) log.Add(Tag + " restored " + n + " stripped UnityEngine.AudioModule member(s)");
        return n;
    }

    static MethodDefinition MakeInternalCall(string name, MethodAttributes attrs, TypeReference returnType)
    {
        return new MethodDefinition(name, attrs, returnType)
        {
            ImplAttributes = MethodImplAttributes.IL | MethodImplAttributes.InternalCall,
        };
    }

    static int EnsureStaticProperty(TypeDefinition owner, string propName, TypeReference propType, bool wantGet, bool wantSet)
    {
        int added = 0;
        MethodAttributes attrs = MethodAttributes.Public | MethodAttributes.Static |
                                 MethodAttributes.HideBySig | MethodAttributes.SpecialName;

        MethodDefinition getter = owner.Methods.FirstOrDefault(m => m.Name == "get_" + propName && m.IsStatic && m.Parameters.Count == 0);
        if (wantGet && getter == null)
        {
            getter = MakeInternalCall("get_" + propName, attrs, propType);
            owner.Methods.Add(getter);
            added++;
        }

        MethodDefinition setter = owner.Methods.FirstOrDefault(m => m.Name == "set_" + propName && m.IsStatic && m.Parameters.Count == 1);
        if (wantSet && setter == null)
        {
            setter = MakeInternalCall("set_" + propName, attrs, owner.Module.TypeSystem.Void);
            setter.Parameters.Add(new ParameterDefinition("value", ParameterAttributes.None, propType));
            owner.Methods.Add(setter);
            added++;
        }

        PropertyDefinition prop = owner.Properties.FirstOrDefault(p => p.Name == propName);
        if (prop == null)
        {
            prop = new PropertyDefinition(propName, PropertyAttributes.None, propType);
            owner.Properties.Add(prop);
        }
        if (wantGet && prop.GetMethod == null) prop.GetMethod = getter;
        if (wantSet && prop.SetMethod == null) prop.SetMethod = setter;
        return added;
    }

    static int EnsureInstanceProperty(TypeDefinition owner, string propName, TypeReference propType, bool wantGet, bool wantSet)
    {
        int added = 0;
        MethodAttributes attrs = MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName;

        MethodDefinition getter = owner.Methods.FirstOrDefault(m => m.Name == "get_" + propName && !m.IsStatic && m.Parameters.Count == 0);
        if (wantGet && getter == null)
        {
            getter = MakeInternalCall("get_" + propName, attrs, propType);
            getter.HasThis = true;
            owner.Methods.Add(getter);
            added++;
        }

        MethodDefinition setter = owner.Methods.FirstOrDefault(m => m.Name == "set_" + propName && !m.IsStatic && m.Parameters.Count == 1);
        if (wantSet && setter == null)
        {
            setter = MakeInternalCall("set_" + propName, attrs, owner.Module.TypeSystem.Void);
            setter.HasThis = true;
            setter.Parameters.Add(new ParameterDefinition("value", ParameterAttributes.None, propType));
            owner.Methods.Add(setter);
            added++;
        }

        PropertyDefinition prop = owner.Properties.FirstOrDefault(p => p.Name == propName);
        if (prop == null)
        {
            prop = new PropertyDefinition(propName, PropertyAttributes.None, propType);
            owner.Properties.Add(prop);
        }
        if (wantGet && prop.GetMethod == null) prop.GetMethod = getter;
        if (wantSet && prop.SetMethod == null) prop.SetMethod = setter;
        return added;
    }

    static int RestoreParticleSystemModule(ModuleDefinition mod, List<string> log, List<string> errors)
    {
        int n = 0;
        TypeDefinition ps = mod.GetType("UnityEngine.ParticleSystem");
        if (ps == null) return 0;
        TypeDefinition mmc = ps.NestedTypes.FirstOrDefault(t => t.Name == "MinMaxCurve");
        if (mmc != null)
        {
            n += EnsureFieldGetter(mmc, "constantMax", "m_ConstantMax");
            n += EnsureFieldGetter(mmc, "constantMin", "m_ConstantMin");
            n += EnsureFieldGetter(mmc, "constant", "m_ConstantMax");
            n += EnsureFieldGetter(mmc, "curveMultiplier", "m_CurveMultiplier");
            n += EnsureFieldGetter(mmc, "mode", "m_Mode");
        }
        TypeDefinition em = ps.NestedTypes.FirstOrDefault(t => t.Name == "EmissionModule");
        if (em != null)
            n += EnsureInstanceProperty(em, "enabled", mod.TypeSystem.Boolean, true, false);

        if (n > 0) log.Add(Tag + " restored " + n + " stripped UnityEngine.ParticleSystemModule member(s)");
        return n;
    }

    static int EnsureFieldGetter(TypeDefinition owner, string propName, string fieldName)
    {
        FieldDefinition field = owner.Fields.FirstOrDefault(f => f.Name == fieldName && !f.IsStatic);
        if (field == null) return 0;
        string getterName = "get_" + propName;
        MethodDefinition getter = owner.Methods.FirstOrDefault(
            m => m.Name == getterName && !m.IsStatic && m.Parameters.Count == 0);
        int added = 0;
        if (getter == null)
        {
            getter = new MethodDefinition(
                getterName,
                MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName,
                field.FieldType);
            getter.HasThis = true;
            getter.Body = new MethodBody(getter);
            ILProcessor il = getter.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, field);
            il.Emit(OpCodes.Ret);
            owner.Methods.Add(getter);
            added++;
        }
        PropertyDefinition prop = owner.Properties.FirstOrDefault(p => p.Name == propName);
        if (prop == null)
        {
            prop = new PropertyDefinition(propName, PropertyAttributes.None, field.FieldType);
            owner.Properties.Add(prop);
        }
        if (prop.GetMethod == null) prop.GetMethod = getter;
        return added;
    }
}
