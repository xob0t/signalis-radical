// SIGNALIS Stage 4 FMOD Studio 2.01.09 repair pass (C# 5 + Mono.Cecil 0.10.0-beta6).
//
// Runs on:
//   1. FMODUnity.dll:
//      - Configures FmodRedirect.DefaultOptions for FmodCompat / Radical.Fmod.FmodNative.
//      - Invokes FmodRedirectWrappers.Run(...) to rewrite all active FMOD.* / FMOD.Studio.* wrappers,
//        stub remaining gapped inactive FMOD wrappers, and strip all fmodstudio P/Invokes & ModuleReferences.
//      - Repairs all Rewind-gapped FMODUnity.* methods (Platform/PropertyAccessor`1, RuntimeManager,
//        StudioBankLoader, StudioGlobalParameterTrigger, FMODEventPlayableBehavior, StudioEventEmitter closure,
//        and Note-only enum-unbox methods) by wiring them to Radical.Fmod.FmodUnityBridge / clean IL,
//        leaving 0 remaining __Rewind markers in FMODUnity.dll.
//   2. Assembly-CSharp.dll:
//      - Repairs FMODUnity.StudioEventEmitterCallback::BeatEventCallback(EVENT_CALLBACK_TYPE, IntPtr, IntPtr)
//        with zero-alloc Marshal.ReadIntPtr / Marshal.ReadInt32 reads of TIMELINE_MARKER_PROPERTIES and
//        TIMELINE_BEAT_PROPERTIES.
//
// Self-contained: depends only on Mono.Cecil, BCL, and FmodRedirect.cs.

using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

public static class SignalisFmodPass
{
    const string Tag = "SIGNALIS_FMOD";
    const string BridgeAssembly = "FmodCompat";
    const string BridgeNamespace = "Radical.Fmod";
    const string BridgeTypeName = "FmodUnityBridge";

    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        if (module == null) return 0;
        int total = 0;

        bool isFmodUnity = module.GetType("FMODUnity.RuntimeManager") != null ||
                           module.GetType("FMOD.Studio.System") != null;
        if (isFmodUnity)
            total += RunOnFmodUnity(module, log, errors);

        TypeDefinition callbackType = module.GetType("FMODUnity.StudioEventEmitterCallback");
        if (callbackType != null)
            total += RepairBeatEventCallback(module, callbackType, log, errors);

        return total;
    }

    // ------------------------------------------------------------ FMODUnity.dll

    static int RunOnFmodUnity(ModuleDefinition module, List<string> log, List<string> errors)
    {
        FmodRedirect.DefaultOptions.ShimAssembly = BridgeAssembly;
        FmodRedirect.DefaultOptions.ShimNamespace = BridgeNamespace;
        FmodRedirect.DefaultOptions.ShimType = "FmodNative";

        int count = FmodRedirectWrappers.Run(module, log, errors);
        var changed = new List<MethodDefinition>();

        TypeReference bridge = FindOrMakeType(module, BridgeNamespace, BridgeTypeName, BridgeAssembly);

        // 1. FMODUnity.Platform/PropertyAccessor`1 generic struct methods (HasValue, Get, Set, Clear).
        count += RepairPropertyAccessor(module, changed, errors);

        // 2. FMODUnity.RuntimeManager methods.
        TypeDefinition rm = module.GetType("FMODUnity.RuntimeManager");
        if (rm != null)
        {
            count += RepairRuntimeManagerGetInstance(module, rm, bridge, changed, errors);
            count += RepairRuntimeManagerInitialize(module, rm, bridge, changed, errors);
            count += RepairRuntimeManagerLoadBanks(module, rm, bridge, changed, errors);
            count += RepairRuntimeManagerUnloadBank(module, rm, bridge, changed, errors);
            count += RepairRuntimeManagerExecuteSampleLoadRequests(module, rm, bridge, changed, errors);
            count += RepairRuntimeManagerDrawDebugOverlay(module, rm, bridge, changed, errors);
            count += RepairRuntimeManagerGetEventDescription(module, rm, bridge, changed, errors);
            count += RepairRuntimeManagerCreateInstance(module, rm, bridge, changed, errors);
            count += RepairRuntimeManagerPlayOneShotPath(module, rm, bridge, changed, errors);
            count += RepairRuntimeManagerPlayOneShotGuid(module, rm, bridge, changed, errors);
            count += RepairRuntimeManagerPlayOneShotAttachedPath(module, rm, bridge, changed, errors);
            count += RepairRuntimeManagerAttachInstance(module, rm, bridge, false, changed, errors);
            count += RepairRuntimeManagerAttachInstance(module, rm, bridge, true, changed, errors);
        }

        // 3. FMODUnity.StudioBankLoader::Load().
        count += RepairStudioBankLoaderLoad(module, rm, bridge, changed, errors);

        // 4. FMODUnity.StudioGlobalParameterTrigger::{HandleGameEvent, TriggerParameters}.
        count += RepairStudioGlobalParameterTrigger(module, rm, bridge, changed, errors);

        // 5. FMODUnity.FMODEventPlayableBehavior::PlayEvent().
        count += RepairFmodEventPlayablePlayEvent(module, rm, bridge, changed, errors);

        // 6. FMODUnity.StudioEventEmitter/<>c__DisplayClass37_0::<SetParameter>b__0(ParamRef).
        count += RepairEmitterParamIdPredicate(module, changed, errors);

        // 7. Clean Note-only methods in FMODUnity.* (strip __Rewind::Note + fix enum unbox.any).
        count += CleanRemainingFmodUnityNotes(module, changed);

        VerifyStacks(changed, errors);

        // Verify zero __Rewind markers remain anywhere in FMODUnity.dll.
        foreach (TypeDefinition t in AllTypes(module.Types))
        {
            foreach (MethodDefinition m in t.Methods)
            {
                if (HasAnyRewindCall(m))
                    errors.Add(Tag + ": remaining __Rewind marker in " + m.FullName);
            }
        }

        log.Add(Tag + ": repaired " + changed.Count + " FMODUnity methods (bridge=" +
                BridgeNamespace + "." + BridgeTypeName + ")");
        return count;
    }

    // ------------------------------------------------------------ PropertyAccessor<T>

    static int RepairPropertyAccessor(ModuleDefinition mod, List<MethodDefinition> changed, List<string> errors)
    {
        TypeDefinition platform = mod.GetType("FMODUnity.Platform");
        if (platform == null) return 0;
        TypeDefinition accessor = platform.NestedTypes.FirstOrDefault(t => t.Name == "PropertyAccessor`1");
        TypeDefinition propGeneric = platform.NestedTypes.FirstOrDefault(t => t.Name == "Property`1");
        TypeDefinition storage = platform.NestedTypes.FirstOrDefault(t => t.Name == "PropertyStorage");
        if (accessor == null || propGeneric == null || storage == null)
        {
            errors.Add(Tag + ": missing Platform nested PropertyAccessor types");
            return 0;
        }

        FieldDefinition fActive = platform.Fields.First(f => f.Name == "active");
        FieldDefinition fProps = platform.Fields.First(f => f.Name == "Properties");
        FieldDefinition fParent = platform.Fields.First(f => f.Name == "Parent");
        FieldDefinition fGetter = accessor.Fields.First(f => f.Name == "Getter");
        FieldDefinition fDefault = accessor.Fields.First(f => f.Name == "DefaultValue");
        FieldDefinition fPropValue = propGeneric.Fields.First(f => f.Name == "Value");
        FieldDefinition fPropHasValue = propGeneric.Fields.First(f => f.Name == "HasValue");

        GenericParameter gpT = accessor.GenericParameters[0];

        var propOfT = new GenericInstanceType(propGeneric);
        propOfT.GenericArguments.Add(gpT);
        var propHasValueRef = new FieldReference(fPropHasValue.Name, fPropHasValue.FieldType, propOfT);
        var propValueRef = new FieldReference(fPropValue.Name, fPropValue.FieldType, propOfT);

        // Getter field type is Func<PropertyStorage, Property<T>>.
        var funcType = (GenericInstanceType)fGetter.FieldType;
        var funcInvoke = new MethodReference("Invoke", funcType.ElementType.Resolve().GenericParameters[1], funcType)
        {
            HasThis = true
        };
        funcInvoke.Parameters.Add(new ParameterDefinition(funcType.ElementType.Resolve().GenericParameters[0]));

        // Accessor self generic instantiation (PropertyAccessor<T>) for field refs inside generic value type.
        var accessorOfT = new GenericInstanceType(accessor);
        accessorOfT.GenericArguments.Add(gpT);
        var getterRef = new FieldReference(fGetter.Name, fGetter.FieldType, accessorOfT);
        var defaultRef = new FieldReference(fDefault.Name, fDefault.FieldType, accessorOfT);

        int count = 0;

        // bool HasValue(Platform platform)
        MethodDefinition mHasValue = accessor.Methods.FirstOrDefault(m => m.Name == "HasValue" && m.Parameters.Count == 1);
        if (mHasValue != null)
        {
            MethodReference opInequality = FindCallInType(platform, "UnityEngine.Object", "op_Inequality", 2)
                                           ?? FindCallInMethod(accessor.Methods.FirstOrDefault(m => m.Name == "Get"), "UnityEngine.Object", "op_Inequality", 2);
            mHasValue.Body = new MethodBody(mHasValue) { InitLocals = true };
            ILProcessor il = mHasValue.Body.GetILProcessor();
            Instruction retFalse = il.Create(OpCodes.Ldc_I4_0);

            il.Emit(OpCodes.Ldarg_1);
            if (opInequality != null)
            {
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Call, opInequality);
                il.Emit(OpCodes.Brfalse, retFalse);
            }
            else
            {
                il.Emit(OpCodes.Brfalse, retFalse);
            }
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldfld, fActive);
            il.Emit(OpCodes.Brfalse, retFalse);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, getterRef);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldfld, fProps);
            il.Emit(OpCodes.Callvirt, funcInvoke);
            il.Emit(OpCodes.Ldfld, propHasValueRef);
            il.Emit(OpCodes.Ret);

            il.Append(retFalse);
            il.Emit(OpCodes.Ret);
            changed.Add(mHasValue);
            count++;
        }

        // T Get(Platform platform)
        MethodDefinition mGet = accessor.Methods.FirstOrDefault(m => m.Name == "Get" && m.Parameters.Count == 1);
        if (mGet != null)
        {
            MethodReference opInequality = FindCallInMethod(mGet, "UnityEngine.Object", "op_Inequality", 2);
            mGet.Body = new MethodBody(mGet) { InitLocals = true };
            var vCur = new VariableDefinition(platform);
            var vProp = new VariableDefinition(propOfT);
            mGet.Body.Variables.Add(vCur);
            mGet.Body.Variables.Add(vProp);
            ILProcessor il = mGet.Body.GetILProcessor();

            Instruction loopCheck = il.Create(OpCodes.Ldloc, vCur);
            Instruction nextParent = il.Create(OpCodes.Ldloc, vCur);
            Instruction retDefault = il.Create(OpCodes.Ldarg_0);

            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Stloc, vCur);

            il.Append(loopCheck);
            if (opInequality != null)
            {
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Call, opInequality);
                il.Emit(OpCodes.Brfalse, retDefault);
            }
            else
            {
                il.Emit(OpCodes.Brfalse, retDefault);
            }

            il.Emit(OpCodes.Ldloc, vCur);
            il.Emit(OpCodes.Ldfld, fActive);
            il.Emit(OpCodes.Brfalse, nextParent);

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, getterRef);
            il.Emit(OpCodes.Ldloc, vCur);
            il.Emit(OpCodes.Ldfld, fProps);
            il.Emit(OpCodes.Callvirt, funcInvoke);
            il.Emit(OpCodes.Stloc, vProp);

            il.Emit(OpCodes.Ldloc, vProp);
            il.Emit(OpCodes.Ldfld, propHasValueRef);
            il.Emit(OpCodes.Brfalse, nextParent);

            il.Emit(OpCodes.Ldloc, vProp);
            il.Emit(OpCodes.Ldfld, propValueRef);
            il.Emit(OpCodes.Ret);

            il.Append(nextParent);
            il.Emit(OpCodes.Ldfld, fParent);
            il.Emit(OpCodes.Stloc, vCur);
            il.Emit(OpCodes.Br, loopCheck);

            il.Append(retDefault);
            il.Emit(OpCodes.Ldfld, defaultRef);
            il.Emit(OpCodes.Ret);
            changed.Add(mGet);
            count++;
        }

        // void Set(Platform platform, T value)
        MethodDefinition mSet = accessor.Methods.FirstOrDefault(m => m.Name == "Set" && m.Parameters.Count == 2);
        if (mSet != null)
        {
            mSet.Body = new MethodBody(mSet) { InitLocals = true };
            var vProp = new VariableDefinition(propOfT);
            mSet.Body.Variables.Add(vProp);
            ILProcessor il = mSet.Body.GetILProcessor();

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, getterRef);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldfld, fProps);
            il.Emit(OpCodes.Callvirt, funcInvoke);
            il.Emit(OpCodes.Stloc, vProp);

            il.Emit(OpCodes.Ldloc, vProp);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Stfld, propValueRef);

            il.Emit(OpCodes.Ldloc, vProp);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Stfld, propHasValueRef);
            il.Emit(OpCodes.Ret);
            changed.Add(mSet);
            count++;
        }

        // void Clear(Platform platform)
        MethodDefinition mClear = accessor.Methods.FirstOrDefault(m => m.Name == "Clear" && m.Parameters.Count == 1);
        if (mClear != null)
        {
            mClear.Body = new MethodBody(mClear) { InitLocals = true };
            ILProcessor il = mClear.Body.GetILProcessor();

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, getterRef);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldfld, fProps);
            il.Emit(OpCodes.Callvirt, funcInvoke);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stfld, propHasValueRef);
            il.Emit(OpCodes.Ret);
            changed.Add(mClear);
            count++;
        }

        return count;
    }

    // ------------------------------------------------------------ RuntimeManager

    static int RepairRuntimeManagerGetInstance(
        ModuleDefinition mod, TypeDefinition rm, TypeReference bridge,
        List<MethodDefinition> changed, List<string> errors)
    {
        MethodDefinition m = rm.Methods.FirstOrDefault(x => x.Name == "get_Instance" && x.Parameters.Count == 0);
        if (m == null) return 0;

        MethodReference opEquality = FindCallInMethod(m, "UnityEngine.Object", "op_Equality", 2);
        MethodReference findAllRm = FindCallInMethod(m, "UnityEngine.Resources", "FindObjectsOfTypeAll", 0);
        MethodReference addCompRm = FindCallInMethod(m, "UnityEngine.GameObject", "AddComponent", 0);
        MethodReference enforceOrder = FindCallInMethod(m, "FMODUnity.RuntimeUtils", "EnforceLibraryOrder", 0);
        MethodDefinition initMethod = rm.Methods.First(x => x.Name == "Initialize" && x.Parameters.Count == 0);
        FieldDefinition fInitEx = rm.Fields.First(f => f.Name == "initException");
        FieldDefinition fInstance = rm.Fields.First(f => f.Name == "instance");
        TypeDefinition sysNotInitType = mod.GetType("FMODUnity.SystemNotInitializedException");
        MethodDefinition sysNotInitExCtor = sysNotInitType.Methods.First(
            c => c.IsConstructor && c.Parameters.Count == 1 && c.Parameters[0].ParameterType.FullName == "System.Exception");

        TypeReference unityCompType = FindTypeRefInModule(mod, "UnityEngine.Component");
        TypeReference unityGoType = FindTypeRefInModule(mod, "UnityEngine.GameObject");
        TypeReference exceptionType = MakeCorlibType(mod, "System", "Exception");

        var destroyStale = new MethodReference("DestroyStaleComponents", mod.TypeSystem.Void, bridge) { HasThis = false };
        destroyStale.Parameters.Add(new ParameterDefinition(new ArrayType(unityCompType)));

        var createHost = new MethodReference("CreateRuntimeManagerHost", unityGoType, bridge) { HasThis = false };

        m.Body = new MethodBody(m) { InitLocals = true };
        var vGo = new VariableDefinition(unityGoType);
        var vEx = new VariableDefinition(exceptionType);
        var vInitEx = new VariableDefinition(sysNotInitType);
        m.Body.Variables.Add(vGo);
        m.Body.Variables.Add(vEx);
        m.Body.Variables.Add(vInitEx);

        ILProcessor il = m.Body.GetILProcessor();
        Instruction checkInstance = il.Create(OpCodes.Ldsfld, fInstance);
        Instruction returnInstance = il.Create(OpCodes.Ldsfld, fInstance);
        Instruction tryStart = il.Create(OpCodes.Call, enforceOrder);
        Instruction catchStart = il.Create(OpCodes.Stloc, vEx);
        Instruction catchWrapped = il.Create(OpCodes.Stloc, vInitEx);

        // if (initException != null) throw initException;
        il.Emit(OpCodes.Ldsfld, fInitEx);
        il.Emit(OpCodes.Brfalse, checkInstance);
        il.Emit(OpCodes.Ldsfld, fInitEx);
        il.Emit(OpCodes.Throw);

        // if (instance == null) { ... }
        il.Append(checkInstance);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Call, opEquality);
        il.Emit(OpCodes.Brfalse, returnInstance);

        if (findAllRm != null)
        {
            il.Emit(OpCodes.Call, findAllRm);
            il.Emit(OpCodes.Call, destroyStale);
        }

        il.Emit(OpCodes.Call, createHost);
        il.Emit(OpCodes.Stloc, vGo);
        il.Emit(OpCodes.Ldloc, vGo);
        il.Emit(OpCodes.Callvirt, addCompRm);
        il.Emit(OpCodes.Stsfld, fInstance);

        // try { RuntimeUtils.EnforceLibraryOrder(); instance.Initialize(); }
        il.Append(tryStart);
        il.Emit(OpCodes.Ldsfld, fInstance);
        il.Emit(OpCodes.Callvirt, initMethod);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Leave, returnInstance);

        // catch (Exception ex) { initException = (ex as SystemNotInitializedException) ?? new SystemNotInitializedException(ex); throw initException; }
        il.Append(catchStart);
        il.Emit(OpCodes.Ldloc, vEx);
        il.Emit(OpCodes.Isinst, sysNotInitType);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Brtrue, catchWrapped);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldloc, vEx);
        il.Emit(OpCodes.Newobj, sysNotInitExCtor);
        il.Append(catchWrapped);
        il.Emit(OpCodes.Ldloc, vInitEx);
        il.Emit(OpCodes.Stsfld, fInitEx);
        il.Emit(OpCodes.Ldsfld, fInitEx);
        il.Emit(OpCodes.Throw);

        il.Append(returnInstance);
        il.Emit(OpCodes.Ret);

        m.Body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Catch)
        {
            CatchType = exceptionType,
            TryStart = tryStart,
            TryEnd = catchStart,
            HandlerStart = catchStart,
            HandlerEnd = returnInstance,
        });

        changed.Add(m);
        return 1;
    }

    static int RepairRuntimeManagerInitialize(
        ModuleDefinition mod, TypeDefinition rm, TypeReference bridge,
        List<MethodDefinition> changed, List<string> errors)
    {
        MethodDefinition m = rm.Methods.FirstOrDefault(x => x.Name == "Initialize" && x.Parameters.Count == 0);
        if (m == null) return 0;

        TypeDefinition settingsType = mod.GetType("FMODUnity.Settings");
        MethodDefinition getSettings = settingsType.Methods.First(x => x.Name == "get_Instance");
        MethodDefinition findPlatform = settingsType.Methods.First(x => x.Name == "FindCurrentPlatform");
        FieldDefinition fKey = settingsType.Fields.First(f => f.Name == "EncryptionKey");

        FieldDefinition fCurrentPlatform = rm.Fields.First(f => f.Name == "currentPlatform");
        FieldDefinition fStudioSystem = rm.Fields.First(f => f.Name == "studioSystem");
        FieldDefinition fCoreSystem = rm.Fields.First(f => f.Name == "coreSystem");
        FieldDefinition fStudioHandle = fStudioSystem.FieldType.Resolve().Fields.First(f => f.Name == "handle");
        FieldDefinition fCoreHandle = fCoreSystem.FieldType.Resolve().Fields.First(f => f.Name == "handle");
        MethodDefinition loadBanks = rm.Methods.First(x => x.Name == "LoadBanks" && x.Parameters.Count == 1);

        var initBridge = new MethodReference("InitializeStudioSystem", mod.TypeSystem.Int32, bridge) { HasThis = false };
        initBridge.Parameters.Add(new ParameterDefinition(new ByReferenceType(mod.TypeSystem.IntPtr)));
        initBridge.Parameters.Add(new ParameterDefinition(new ByReferenceType(mod.TypeSystem.IntPtr)));
        initBridge.Parameters.Add(new ParameterDefinition(mod.TypeSystem.String));

        m.Body = new MethodBody(m) { InitLocals = true };
        var vSettings = new VariableDefinition(settingsType);
        var vKey = new VariableDefinition(mod.TypeSystem.String);
        var vRc = new VariableDefinition(mod.TypeSystem.Int32);
        m.Body.Variables.Add(vSettings);
        m.Body.Variables.Add(vKey);
        m.Body.Variables.Add(vRc);

        ILProcessor il = m.Body.GetILProcessor();
        Instruction doInit = il.Create(OpCodes.Ldarg_0);
        Instruction afterLoadBanks = il.Create(OpCodes.Ldloc, vRc);

        // Settings settings = Settings.Instance;
        il.Emit(OpCodes.Call, getSettings);
        il.Emit(OpCodes.Stloc, vSettings);

        // if (settings != null) { currentPlatform = settings.FindCurrentPlatform(); key = settings.EncryptionKey; }
        il.Emit(OpCodes.Ldloc, vSettings);
        il.Emit(OpCodes.Brfalse, doInit);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, vSettings);
        il.Emit(OpCodes.Callvirt, findPlatform);
        il.Emit(OpCodes.Stfld, fCurrentPlatform);
        il.Emit(OpCodes.Ldloc, vSettings);
        il.Emit(OpCodes.Ldfld, fKey);
        il.Emit(OpCodes.Stloc, vKey);

        // int rc = FmodUnityBridge.InitializeStudioSystem(out studioSystem.handle, out coreSystem.handle, key);
        il.Append(doInit);
        il.Emit(OpCodes.Ldflda, fStudioSystem);
        il.Emit(OpCodes.Ldflda, fStudioHandle);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldflda, fCoreSystem);
        il.Emit(OpCodes.Ldflda, fCoreHandle);
        il.Emit(OpCodes.Ldloc, vKey);
        il.Emit(OpCodes.Call, initBridge);
        il.Emit(OpCodes.Stloc, vRc);

        // if (settings != null) LoadBanks(settings);
        il.Emit(OpCodes.Ldloc, vSettings);
        il.Emit(OpCodes.Brfalse, afterLoadBanks);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, vSettings);
        il.Emit(OpCodes.Callvirt, loadBanks);

        // return (FMOD.RESULT)rc;
        il.Append(afterLoadBanks);
        il.Emit(OpCodes.Ret);

        changed.Add(m);
        return 1;
    }

    static int RepairRuntimeManagerLoadBanks(
        ModuleDefinition mod, TypeDefinition rm, TypeReference bridge,
        List<MethodDefinition> changed, List<string> errors)
    {
        MethodDefinition m = rm.Methods.FirstOrDefault(x => x.Name == "LoadBanks" && x.Parameters.Count == 1);
        if (m == null) return 0;

        TypeDefinition settingsType = mod.GetType("FMODUnity.Settings");
        FieldDefinition fImportType = settingsType.Fields.First(f => f.Name == "ImportType");
        FieldDefinition fAutoSample = settingsType.Fields.First(f => f.Name == "AutomaticSampleLoading");
        FieldDefinition fSampleReqs = rm.Fields.First(f => f.Name == "sampleLoadRequests");
        FieldDefinition fStudioSystem = rm.Fields.First(f => f.Name == "studioSystem");
        FieldDefinition fStudioHandle = fStudioSystem.FieldType.Resolve().Fields.First(f => f.Name == "handle");
        MethodDefinition banksToLoad = rm.Methods.First(x => x.Name == "BanksToLoad" && x.Parameters.Count == 1);
        MethodDefinition loadBankStr = rm.Methods.First(
            x => x.Name == "LoadBank" && x.Parameters.Count == 2 && x.Parameters[0].ParameterType.FullName == "System.String");

        TypeReference action2Type = MakeGenericCorlibType(mod, "System", "Action`2", mod.TypeSystem.String, mod.TypeSystem.Boolean);
        var action2Ctor = new MethodReference(".ctor", mod.TypeSystem.Void, action2Type) { HasThis = true };
        action2Ctor.Parameters.Add(new ParameterDefinition(mod.TypeSystem.Object));
        action2Ctor.Parameters.Add(new ParameterDefinition(mod.TypeSystem.IntPtr));

        var bridgeLoad = new MethodReference("LoadBankList", mod.TypeSystem.Void, bridge) { HasThis = false };
        bridgeLoad.Parameters.Add(new ParameterDefinition(banksToLoad.ReturnType));
        bridgeLoad.Parameters.Add(new ParameterDefinition(mod.TypeSystem.Boolean));
        bridgeLoad.Parameters.Add(new ParameterDefinition(fSampleReqs.FieldType));
        bridgeLoad.Parameters.Add(new ParameterDefinition(action2Type));
        bridgeLoad.Parameters.Add(new ParameterDefinition(mod.TypeSystem.IntPtr));

        m.Body = new MethodBody(m) { InitLocals = true };
        ILProcessor il = m.Body.GetILProcessor();
        Instruction retIns = il.Create(OpCodes.Ret);

        // if (fmodSettings == null || fmodSettings.ImportType != ImportType.StreamingAssets (0)) return;
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Brfalse, retIns);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldfld, fImportType);
        il.Emit(OpCodes.Brtrue, retIns);

        // FmodUnityBridge.LoadBankList(BanksToLoad(fmodSettings), fmodSettings.AutomaticSampleLoading,
        //                              sampleLoadRequests, RuntimeManager.LoadBank, studioSystem.handle);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, banksToLoad);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldfld, fAutoSample);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fSampleReqs);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ldftn, loadBankStr);
        il.Emit(OpCodes.Newobj, action2Ctor);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldflda, fStudioSystem);
        il.Emit(OpCodes.Ldfld, fStudioHandle);
        il.Emit(OpCodes.Call, bridgeLoad);

        il.Append(retIns);
        changed.Add(m);
        return 1;
    }

    static int RepairRuntimeManagerUnloadBank(
        ModuleDefinition mod, TypeDefinition rm, TypeReference bridge,
        List<MethodDefinition> changed, List<string> errors)
    {
        MethodDefinition m = rm.Methods.FirstOrDefault(x => x.Name == "UnloadBank" && x.Parameters.Count == 1);
        if (m == null) return 0;

        MethodDefinition getInstance = rm.Methods.First(x => x.Name == "get_Instance");
        FieldDefinition fLoadedBanks = rm.Fields.First(f => f.Name == "loadedBanks");
        FieldDefinition fSampleReqs = rm.Fields.First(f => f.Name == "sampleLoadRequests");
        TypeDefinition loadedBankType = rm.NestedTypes.First(t => t.Name == "LoadedBank");
        FieldDefinition fBank = loadedBankType.Fields.First(f => f.Name == "Bank");
        FieldDefinition fRefCount = loadedBankType.Fields.First(f => f.Name == "RefCount");
        FieldDefinition fBankHandle = fBank.FieldType.Resolve().Fields.First(f => f.Name == "handle");

        MethodReference dictTryGet = FindCallInMethod(m, "System.Collections.Generic.Dictionary`2", "TryGetValue", 2);
        MethodReference dictSetItem = FindCallInMethod(m, "System.Collections.Generic.Dictionary`2", "set_Item", 2);
        MethodReference dictRemove = FindCallInMethod(m, "System.Collections.Generic.Dictionary`2", "Remove", 1);
        MethodReference listRemove = FindCallInMethod(m, "System.Collections.Generic.List`1", "Remove", 1);

        var unloadHandle = new MethodReference("UnloadBankHandle", mod.TypeSystem.Void, bridge) { HasThis = false };
        unloadHandle.Parameters.Add(new ParameterDefinition(mod.TypeSystem.IntPtr));

        m.Body = new MethodBody(m) { InitLocals = true };
        var vEntry = new VariableDefinition(loadedBankType);
        m.Body.Variables.Add(vEntry);

        ILProcessor il = m.Body.GetILProcessor();
        Instruction retIns = il.Create(OpCodes.Ret);
        Instruction doUnload = il.Create(OpCodes.Ldloca, vEntry);

        // if (!Instance.loadedBanks.TryGetValue(bankName, out entry)) return;
        il.Emit(OpCodes.Call, getInstance);
        il.Emit(OpCodes.Ldfld, fLoadedBanks);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloca, vEntry);
        il.Emit(OpCodes.Callvirt, dictTryGet);
        il.Emit(OpCodes.Brfalse, retIns);

        // entry.RefCount--;
        il.Emit(OpCodes.Ldloca, vEntry);
        il.Emit(OpCodes.Ldloca, vEntry);
        il.Emit(OpCodes.Ldfld, fRefCount);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Stfld, fRefCount);

        // if (entry.RefCount <= 0) goto doUnload;
        il.Emit(OpCodes.Ldloca, vEntry);
        il.Emit(OpCodes.Ldfld, fRefCount);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ble, doUnload);

        // Instance.loadedBanks[bankName] = entry; return;
        il.Emit(OpCodes.Call, getInstance);
        il.Emit(OpCodes.Ldfld, fLoadedBanks);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, vEntry);
        il.Emit(OpCodes.Callvirt, dictSetItem);
        il.Emit(OpCodes.Ret);

        // FmodUnityBridge.UnloadBankHandle(entry.Bank.handle);
        il.Append(doUnload);
        il.Emit(OpCodes.Ldflda, fBank);
        il.Emit(OpCodes.Ldfld, fBankHandle);
        il.Emit(OpCodes.Call, unloadHandle);

        // Instance.loadedBanks.Remove(bankName);
        il.Emit(OpCodes.Call, getInstance);
        il.Emit(OpCodes.Ldfld, fLoadedBanks);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, dictRemove);
        il.Emit(OpCodes.Pop);

        // Instance.sampleLoadRequests.Remove(bankName);
        il.Emit(OpCodes.Call, getInstance);
        il.Emit(OpCodes.Ldfld, fSampleReqs);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, listRemove);
        il.Emit(OpCodes.Pop);

        il.Append(retIns);
        changed.Add(m);
        return 1;
    }

    static int RepairRuntimeManagerExecuteSampleLoadRequests(
        ModuleDefinition mod, TypeDefinition rm, TypeReference bridge,
        List<MethodDefinition> changed, List<string> errors)
    {
        MethodDefinition m = rm.Methods.FirstOrDefault(x => x.Name == "ExecuteSampleLoadRequestsIfReady" && x.Parameters.Count == 0);
        if (m == null) return 0;

        FieldDefinition fLoadedBanks = rm.Fields.First(f => f.Name == "loadedBanks");
        FieldDefinition fSampleReqs = rm.Fields.First(f => f.Name == "sampleLoadRequests");
        TypeDefinition loadedBankType = rm.NestedTypes.First(t => t.Name == "LoadedBank");
        FieldDefinition fBank = loadedBankType.Fields.First(f => f.Name == "Bank");
        FieldDefinition fBankHandle = fBank.FieldType.Resolve().Fields.First(f => f.Name == "handle");

        MethodReference listCount = FindCallInMethod(m, "System.Collections.Generic.List`1", "get_Count", 0);
        MethodReference listClear = FindCallInMethod(m, "System.Collections.Generic.List`1", "Clear", 0);
        MethodReference dictContains = FindCallInMethod(m, "System.Collections.Generic.Dictionary`2", "ContainsKey", 1);
        MethodReference dictGetItem = FindCallInMethod(m, "System.Collections.Generic.Dictionary`2", "get_Item", 1);

        var listStrType = (GenericInstanceType)fSampleReqs.FieldType;
        var listGetItem = new MethodReference("get_Item", listStrType.ElementType.Resolve().GenericParameters[0], listStrType)
        {
            HasThis = true
        };
        listGetItem.Parameters.Add(new ParameterDefinition(mod.TypeSystem.Int32));

        var loadSamples = new MethodReference("LoadBankSampleData", mod.TypeSystem.Void, bridge) { HasThis = false };
        loadSamples.Parameters.Add(new ParameterDefinition(mod.TypeSystem.IntPtr));
        loadSamples.Parameters.Add(new ParameterDefinition(mod.TypeSystem.String));

        m.Body = new MethodBody(m) { InitLocals = true };
        var vCount = new VariableDefinition(mod.TypeSystem.Int32);
        var vIdx = new VariableDefinition(mod.TypeSystem.Int32);
        var vName = new VariableDefinition(mod.TypeSystem.String);
        var vEntry = new VariableDefinition(loadedBankType);
        m.Body.Variables.Add(vCount);
        m.Body.Variables.Add(vIdx);
        m.Body.Variables.Add(vName);
        m.Body.Variables.Add(vEntry);

        ILProcessor il = m.Body.GetILProcessor();
        Instruction retIns = il.Create(OpCodes.Ret);
        Instruction checkCond = il.Create(OpCodes.Ldloc, vIdx);
        Instruction checkBody = il.Create(OpCodes.Ldarg_0);
        Instruction loadStart = il.Create(OpCodes.Ldc_I4_0);
        Instruction loadCond = il.Create(OpCodes.Ldloc, vIdx);
        Instruction loadBody = il.Create(OpCodes.Ldarg_0);

        // int count = sampleLoadRequests.Count; if (count <= 0) return;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fSampleReqs);
        il.Emit(OpCodes.Callvirt, listCount);
        il.Emit(OpCodes.Stloc, vCount);
        il.Emit(OpCodes.Ldloc, vCount);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ble, retIns);

        // for (int i = 0; i < count; i++) if (!loadedBanks.ContainsKey(sampleLoadRequests[i])) return;
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, vIdx);
        il.Emit(OpCodes.Br, checkCond);

        il.Append(checkBody);
        il.Emit(OpCodes.Ldfld, fLoadedBanks);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fSampleReqs);
        il.Emit(OpCodes.Ldloc, vIdx);
        il.Emit(OpCodes.Callvirt, listGetItem);
        il.Emit(OpCodes.Callvirt, dictContains);
        il.Emit(OpCodes.Brfalse, retIns);
        il.Emit(OpCodes.Ldloc, vIdx);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vIdx);

        il.Append(checkCond);
        il.Emit(OpCodes.Ldloc, vCount);
        il.Emit(OpCodes.Blt, checkBody);

        // for (int i = 0; i < count; i++) { name = sampleLoadRequests[i]; entry = loadedBanks[name]; LoadBankSampleData(entry.Bank.handle, name); }
        il.Append(loadStart);
        il.Emit(OpCodes.Stloc, vIdx);
        il.Emit(OpCodes.Br, loadCond);

        il.Append(loadBody);
        il.Emit(OpCodes.Ldfld, fSampleReqs);
        il.Emit(OpCodes.Ldloc, vIdx);
        il.Emit(OpCodes.Callvirt, listGetItem);
        il.Emit(OpCodes.Stloc, vName);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fLoadedBanks);
        il.Emit(OpCodes.Ldloc, vName);
        il.Emit(OpCodes.Callvirt, dictGetItem);
        il.Emit(OpCodes.Stloc, vEntry);

        il.Emit(OpCodes.Ldloca, vEntry);
        il.Emit(OpCodes.Ldflda, fBank);
        il.Emit(OpCodes.Ldfld, fBankHandle);
        il.Emit(OpCodes.Ldloc, vName);
        il.Emit(OpCodes.Call, loadSamples);

        il.Emit(OpCodes.Ldloc, vIdx);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vIdx);

        il.Append(loadCond);
        il.Emit(OpCodes.Ldloc, vCount);
        il.Emit(OpCodes.Blt, loadBody);

        // sampleLoadRequests.Clear();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fSampleReqs);
        il.Emit(OpCodes.Callvirt, listClear);

        il.Append(retIns);
        changed.Add(m);
        return 1;
    }

    static int RepairRuntimeManagerDrawDebugOverlay(
        ModuleDefinition mod, TypeDefinition rm, TypeReference bridge,
        List<MethodDefinition> changed, List<string> errors)
    {
        MethodDefinition m = rm.Methods.FirstOrDefault(x => x.Name == "DrawDebugOverlay" && x.Parameters.Count == 1);
        if (m == null) return 0;

        var target = new MethodReference("DrawDebugOverlay", mod.TypeSystem.Void, bridge) { HasThis = false };
        target.Parameters.Add(new ParameterDefinition(mod.TypeSystem.Int32));

        m.Body = new MethodBody(m) { InitLocals = true };
        ILProcessor il = m.Body.GetILProcessor();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, target);
        il.Emit(OpCodes.Ret);
        changed.Add(m);
        return 1;
    }

    static int RepairRuntimeManagerGetEventDescription(
        ModuleDefinition mod, TypeDefinition rm, TypeReference bridge,
        List<MethodDefinition> changed, List<string> errors)
    {
        MethodDefinition m = rm.Methods.FirstOrDefault(
            x => x.Name == "GetEventDescription" && x.Parameters.Count == 1 && x.Parameters[0].ParameterType.FullName == "System.String");
        if (m == null) return 0;

        MethodDefinition getInstance = rm.Methods.First(x => x.Name == "get_Instance");
        FieldDefinition fStudioSystem = rm.Fields.First(f => f.Name == "studioSystem");
        FieldDefinition fStudioHandle = fStudioSystem.FieldType.Resolve().Fields.First(f => f.Name == "handle");
        TypeDefinition evDescType = m.ReturnType.Resolve();
        FieldDefinition fDescHandle = evDescType.Fields.First(f => f.Name == "handle");
        TypeDefinition notFoundType = mod.GetType("FMODUnity.EventNotFoundException");
        MethodDefinition notFoundCtor = notFoundType.Methods.First(
            c => c.IsConstructor && c.Parameters.Count == 1 && c.Parameters[0].ParameterType.FullName == "System.String");

        var tryGet = new MethodReference("TryGetEventDescription", mod.TypeSystem.Boolean, bridge) { HasThis = false };
        tryGet.Parameters.Add(new ParameterDefinition(mod.TypeSystem.IntPtr));
        tryGet.Parameters.Add(new ParameterDefinition(mod.TypeSystem.String));
        tryGet.Parameters.Add(new ParameterDefinition(new ByReferenceType(mod.TypeSystem.IntPtr)));

        m.Body = new MethodBody(m) { InitLocals = true };
        var vDesc = new VariableDefinition(evDescType);
        m.Body.Variables.Add(vDesc);

        ILProcessor il = m.Body.GetILProcessor();
        Instruction throwNotFound = il.Create(OpCodes.Ldarg_0);

        il.Emit(OpCodes.Ldloca, vDesc);
        il.Emit(OpCodes.Initobj, evDescType);
        il.Emit(OpCodes.Call, getInstance);
        il.Emit(OpCodes.Ldflda, fStudioSystem);
        il.Emit(OpCodes.Ldfld, fStudioHandle);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloca, vDesc);
        il.Emit(OpCodes.Ldflda, fDescHandle);
        il.Emit(OpCodes.Call, tryGet);
        il.Emit(OpCodes.Brfalse, throwNotFound);
        il.Emit(OpCodes.Ldloc, vDesc);
        il.Emit(OpCodes.Ret);

        il.Append(throwNotFound);
        il.Emit(OpCodes.Newobj, notFoundCtor);
        il.Emit(OpCodes.Throw);

        changed.Add(m);
        return 1;
    }

    static int RepairRuntimeManagerCreateInstance(
        ModuleDefinition mod, TypeDefinition rm, TypeReference bridge,
        List<MethodDefinition> changed, List<string> errors)
    {
        MethodDefinition m = rm.Methods.FirstOrDefault(
            x => x.Name == "CreateInstance" && x.Parameters.Count == 1 && x.Parameters[0].ParameterType.FullName == "System.String");
        if (m == null) return 0;

        MethodDefinition getInstance = rm.Methods.First(x => x.Name == "get_Instance");
        FieldDefinition fStudioSystem = rm.Fields.First(f => f.Name == "studioSystem");
        FieldDefinition fStudioHandle = fStudioSystem.FieldType.Resolve().Fields.First(f => f.Name == "handle");
        TypeDefinition evInstType = m.ReturnType.Resolve();
        FieldDefinition fInstHandle = evInstType.Fields.First(f => f.Name == "handle");
        TypeDefinition notFoundType = mod.GetType("FMODUnity.EventNotFoundException");
        MethodDefinition notFoundCtor = notFoundType.Methods.First(
            c => c.IsConstructor && c.Parameters.Count == 1 && c.Parameters[0].ParameterType.FullName == "System.String");

        var tryCreate = new MethodReference("TryCreateInstance", mod.TypeSystem.Boolean, bridge) { HasThis = false };
        tryCreate.Parameters.Add(new ParameterDefinition(mod.TypeSystem.IntPtr));
        tryCreate.Parameters.Add(new ParameterDefinition(mod.TypeSystem.String));
        tryCreate.Parameters.Add(new ParameterDefinition(new ByReferenceType(mod.TypeSystem.IntPtr)));

        m.Body = new MethodBody(m) { InitLocals = true };
        var vInst = new VariableDefinition(evInstType);
        m.Body.Variables.Add(vInst);

        ILProcessor il = m.Body.GetILProcessor();
        Instruction throwNotFound = il.Create(OpCodes.Ldarg_0);

        il.Emit(OpCodes.Ldloca, vInst);
        il.Emit(OpCodes.Initobj, evInstType);
        il.Emit(OpCodes.Call, getInstance);
        il.Emit(OpCodes.Ldflda, fStudioSystem);
        il.Emit(OpCodes.Ldfld, fStudioHandle);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloca, vInst);
        il.Emit(OpCodes.Ldflda, fInstHandle);
        il.Emit(OpCodes.Call, tryCreate);
        il.Emit(OpCodes.Brfalse, throwNotFound);
        il.Emit(OpCodes.Ldloc, vInst);
        il.Emit(OpCodes.Ret);

        il.Append(throwNotFound);
        il.Emit(OpCodes.Newobj, notFoundCtor);
        il.Emit(OpCodes.Throw);

        changed.Add(m);
        return 1;
    }

    static int RepairRuntimeManagerPlayOneShotPath(
        ModuleDefinition mod, TypeDefinition rm, TypeReference bridge,
        List<MethodDefinition> changed, List<string> errors)
    {
        MethodDefinition m = rm.Methods.FirstOrDefault(
            x => x.Name == "PlayOneShot" && x.Parameters.Count == 2 && x.Parameters[0].ParameterType.FullName == "System.String");
        if (m == null) return 0;

        MethodDefinition getInstance = rm.Methods.First(x => x.Name == "get_Instance");
        FieldDefinition fStudioSystem = rm.Fields.First(f => f.Name == "studioSystem");
        FieldDefinition fStudioHandle = fStudioSystem.FieldType.Resolve().Fields.First(f => f.Name == "handle");

        var target = new MethodReference("PlayOneShotByPath", mod.TypeSystem.Void, bridge) { HasThis = false };
        target.Parameters.Add(new ParameterDefinition(mod.TypeSystem.IntPtr));
        target.Parameters.Add(new ParameterDefinition(mod.TypeSystem.String));
        target.Parameters.Add(new ParameterDefinition(m.Parameters[1].ParameterType));

        m.Body = new MethodBody(m) { InitLocals = true };
        ILProcessor il = m.Body.GetILProcessor();
        il.Emit(OpCodes.Call, getInstance);
        il.Emit(OpCodes.Ldflda, fStudioSystem);
        il.Emit(OpCodes.Ldfld, fStudioHandle);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, target);
        il.Emit(OpCodes.Ret);

        changed.Add(m);
        return 1;
    }

    static int RepairRuntimeManagerPlayOneShotGuid(
        ModuleDefinition mod, TypeDefinition rm, TypeReference bridge,
        List<MethodDefinition> changed, List<string> errors)
    {
        MethodDefinition m = rm.Methods.FirstOrDefault(
            x => x.Name == "PlayOneShot" && x.Parameters.Count == 2 && x.Parameters[0].ParameterType.FullName == "System.Guid");
        if (m == null) return 0;

        MethodDefinition getInstance = rm.Methods.First(x => x.Name == "get_Instance");
        FieldDefinition fStudioSystem = rm.Fields.First(f => f.Name == "studioSystem");
        FieldDefinition fStudioHandle = fStudioSystem.FieldType.Resolve().Fields.First(f => f.Name == "handle");

        var target = new MethodReference("PlayOneShotByGuid", mod.TypeSystem.Void, bridge) { HasThis = false };
        target.Parameters.Add(new ParameterDefinition(mod.TypeSystem.IntPtr));
        target.Parameters.Add(new ParameterDefinition(m.Parameters[0].ParameterType));
        target.Parameters.Add(new ParameterDefinition(m.Parameters[1].ParameterType));

        m.Body = new MethodBody(m) { InitLocals = true };
        ILProcessor il = m.Body.GetILProcessor();
        il.Emit(OpCodes.Call, getInstance);
        il.Emit(OpCodes.Ldflda, fStudioSystem);
        il.Emit(OpCodes.Ldfld, fStudioHandle);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, target);
        il.Emit(OpCodes.Ret);

        changed.Add(m);
        return 1;
    }

    static int RepairRuntimeManagerPlayOneShotAttachedPath(
        ModuleDefinition mod, TypeDefinition rm, TypeReference bridge,
        List<MethodDefinition> changed, List<string> errors)
    {
        MethodDefinition m = rm.Methods.FirstOrDefault(
            x => x.Name == "PlayOneShotAttached" && x.Parameters.Count == 2 && x.Parameters[0].ParameterType.FullName == "System.String");
        if (m == null) return 0;

        MethodDefinition getInstance = rm.Methods.First(x => x.Name == "get_Instance");
        FieldDefinition fStudioSystem = rm.Fields.First(f => f.Name == "studioSystem");
        FieldDefinition fStudioHandle = fStudioSystem.FieldType.Resolve().Fields.First(f => f.Name == "handle");
        MethodDefinition attach3d = rm.Methods.First(
            x => x.Name == "AttachInstanceToGameObject" && x.Parameters.Count == 3 &&
                 x.Parameters[2].ParameterType.FullName == "UnityEngine.Rigidbody");
        MethodDefinition playAttachedGuid = rm.Methods.First(
            x => x.Name == "PlayOneShotAttached" && x.Parameters.Count == 2 &&
                 x.Parameters[0].ParameterType.FullName == "System.Guid");

        MethodReference logWarning = FindCallInMethod(m, "UnityEngine.Debug", "LogWarning", 1);
        MethodReference strConcat = FindCallInMethod(m, "System.String", "Concat", 2);
        MethodReference getTransform = FindCallInMethod(playAttachedGuid, "UnityEngine.GameObject", "get_transform", 0);
        MethodReference getRb = FindCallInMethod(playAttachedGuid, "UnityEngine.GameObject", "GetComponent", 0);
        MethodReference opImplicit = FindCallInType(rm, "UnityEngine.Object", "op_Implicit", 1);

        TypeDefinition evInstType = attach3d.Parameters[0].ParameterType.Resolve();
        FieldDefinition fInstHandle = evInstType.Fields.First(f => f.Name == "handle");

        var tryCreate = new MethodReference("TryCreateInstance", mod.TypeSystem.Boolean, bridge) { HasThis = false };
        tryCreate.Parameters.Add(new ParameterDefinition(mod.TypeSystem.IntPtr));
        tryCreate.Parameters.Add(new ParameterDefinition(mod.TypeSystem.String));
        tryCreate.Parameters.Add(new ParameterDefinition(new ByReferenceType(mod.TypeSystem.IntPtr)));

        var startRelease = new MethodReference("StartAndRelease", mod.TypeSystem.Void, bridge) { HasThis = false };
        startRelease.Parameters.Add(new ParameterDefinition(mod.TypeSystem.IntPtr));

        m.Body = new MethodBody(m) { InitLocals = true };
        var vInst = new VariableDefinition(evInstType);
        m.Body.Variables.Add(vInst);

        ILProcessor il = m.Body.GetILProcessor();
        Instruction notFound = il.Create(OpCodes.Ldstr, "[FMOD] Event not found: ");
        Instruction startIt = il.Create(OpCodes.Ldloca, vInst);

        // if (!TryCreateInstance(Instance.studioSystem.handle, path, out inst.handle)) { Debug.LogWarning(...); return; }
        il.Emit(OpCodes.Ldloca, vInst);
        il.Emit(OpCodes.Initobj, evInstType);
        il.Emit(OpCodes.Call, getInstance);
        il.Emit(OpCodes.Ldflda, fStudioSystem);
        il.Emit(OpCodes.Ldfld, fStudioHandle);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloca, vInst);
        il.Emit(OpCodes.Ldflda, fInstHandle);
        il.Emit(OpCodes.Call, tryCreate);
        il.Emit(OpCodes.Brfalse, notFound);

        // if (gameObject) AttachInstanceToGameObject(inst, gameObject.transform, gameObject.GetComponent<Rigidbody>());
        il.Emit(OpCodes.Ldarg_1);
        if (opImplicit != null)
            il.Emit(OpCodes.Call, opImplicit);
        il.Emit(OpCodes.Brfalse, startIt);
        il.Emit(OpCodes.Ldloc, vInst);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, getTransform);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, getRb);
        il.Emit(OpCodes.Call, attach3d);

        // FmodUnityBridge.StartAndRelease(inst.handle); return;
        il.Append(startIt);
        il.Emit(OpCodes.Ldfld, fInstHandle);
        il.Emit(OpCodes.Call, startRelease);
        il.Emit(OpCodes.Ret);

        il.Append(notFound);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, strConcat);
        il.Emit(OpCodes.Call, logWarning);
        il.Emit(OpCodes.Ret);

        changed.Add(m);
        return 1;
    }

    static int RepairRuntimeManagerAttachInstance(
        ModuleDefinition mod, TypeDefinition rm, TypeReference bridge, bool is2D,
        List<MethodDefinition> changed, List<string> errors)
    {
        string rbTypeName = is2D ? "UnityEngine.Rigidbody2D" : "UnityEngine.Rigidbody";
        MethodDefinition m = rm.Methods.FirstOrDefault(
            x => x.Name == "AttachInstanceToGameObject" && x.Parameters.Count == 3 &&
                 x.Parameters[2].ParameterType.FullName == rbTypeName);
        if (m == null) return 0;

        MethodDefinition getInstance = rm.Methods.First(x => x.Name == "get_Instance");
        FieldDefinition fAttachedList = rm.Fields.First(f => f.Name == "attachedInstances");
        TypeDefinition attachedType = rm.NestedTypes.First(t => t.Name == "AttachedInstance");
        MethodDefinition attachedCtor = attachedType.Methods.First(c => c.IsConstructor && c.Parameters.Count == 0);
        FieldDefinition fInst = attachedType.Fields.First(f => f.Name == "instance");
        FieldDefinition fTrans = attachedType.Fields.First(f => f.Name == "transform");
        FieldDefinition fRb = attachedType.Fields.First(f => f.Name == "rigidBody");
        FieldDefinition fRb2D = attachedType.Fields.First(f => f.Name == "rigidBody2D");
        FieldDefinition fInstHandle = fInst.FieldType.Resolve().Fields.First(f => f.Name == "handle");

        var listType = (GenericInstanceType)fAttachedList.FieldType;
        MethodReference listAdd = FindCallInMethod(m, "System.Collections.Generic.List`1", "Add", 1);
        MethodReference listCount = FindCallInType(rm, "System.Collections.Generic.List`1", "get_Count", 0, listType);
        MethodReference listGetItem = FindCallInType(rm, "System.Collections.Generic.List`1", "get_Item", 1, listType);
        if (listCount == null)
        {
            listCount = new MethodReference("get_Count", mod.TypeSystem.Int32, listType) { HasThis = true };
        }
        if (listGetItem == null)
        {
            listGetItem = new MethodReference("get_Item", listType.ElementType.Resolve().GenericParameters[0], listType)
            {
                HasThis = true
            };
            listGetItem.Parameters.Add(new ParameterDefinition(mod.TypeSystem.Int32));
        }

        string bridgeMethod = is2D ? "SetInstance3DAttributes2D" : "SetInstance3DAttributes";
        var set3D = new MethodReference(bridgeMethod, mod.TypeSystem.Void, bridge) { HasThis = false };
        set3D.Parameters.Add(new ParameterDefinition(mod.TypeSystem.IntPtr));
        set3D.Parameters.Add(new ParameterDefinition(m.Parameters[1].ParameterType));
        set3D.Parameters.Add(new ParameterDefinition(m.Parameters[2].ParameterType));

        m.Body = new MethodBody(m) { InitLocals = true };
        var vList = new VariableDefinition(listType);
        var vCount = new VariableDefinition(mod.TypeSystem.Int32);
        var vIdx = new VariableDefinition(mod.TypeSystem.Int32);
        var vEntry = new VariableDefinition(attachedType);
        var vCur = new VariableDefinition(attachedType);
        m.Body.Variables.Add(vList);
        m.Body.Variables.Add(vCount);
        m.Body.Variables.Add(vIdx);
        m.Body.Variables.Add(vEntry);
        m.Body.Variables.Add(vCur);

        ILProcessor il = m.Body.GetILProcessor();
        Instruction loopCond = il.Create(OpCodes.Ldloc, vIdx);
        Instruction loopBody = il.Create(OpCodes.Ldloc, vList);
        Instruction loopNext = il.Create(OpCodes.Ldloc, vIdx);
        Instruction afterSearch = il.Create(OpCodes.Ldloc, vEntry);
        Instruction updateEntry = il.Create(OpCodes.Ldarga, m.Parameters[0]);

        // list = Instance.attachedInstances; count = list.Count; entry = null;
        il.Emit(OpCodes.Call, getInstance);
        il.Emit(OpCodes.Ldfld, fAttachedList);
        il.Emit(OpCodes.Stloc, vList);
        il.Emit(OpCodes.Ldloc, vList);
        il.Emit(OpCodes.Callvirt, listCount);
        il.Emit(OpCodes.Stloc, vCount);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, vIdx);
        il.Emit(OpCodes.Br, loopCond);

        // for (int i = 0; i < count; i++) { cur = list[i]; if (cur.instance.handle == instance.handle) { entry = cur; break; } }
        il.Append(loopBody);
        il.Emit(OpCodes.Ldloc, vIdx);
        il.Emit(OpCodes.Callvirt, listGetItem);
        il.Emit(OpCodes.Stloc, vCur);
        il.Emit(OpCodes.Ldloc, vCur);
        il.Emit(OpCodes.Ldflda, fInst);
        il.Emit(OpCodes.Ldfld, fInstHandle);
        il.Emit(OpCodes.Ldarga, m.Parameters[0]);
        il.Emit(OpCodes.Ldfld, fInstHandle);
        il.Emit(OpCodes.Bne_Un, loopNext);
        il.Emit(OpCodes.Ldloc, vCur);
        il.Emit(OpCodes.Stloc, vEntry);
        il.Emit(OpCodes.Br, afterSearch);

        il.Append(loopNext);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vIdx);

        il.Append(loopCond);
        il.Emit(OpCodes.Ldloc, vCount);
        il.Emit(OpCodes.Blt, loopBody);

        // if (entry == null) { entry = new AttachedInstance(); list.Add(entry); }
        il.Append(afterSearch);
        il.Emit(OpCodes.Brtrue, updateEntry);
        il.Emit(OpCodes.Newobj, attachedCtor);
        il.Emit(OpCodes.Stloc, vEntry);
        il.Emit(OpCodes.Ldloc, vList);
        il.Emit(OpCodes.Ldloc, vEntry);
        il.Emit(OpCodes.Callvirt, listAdd);

        // FmodUnityBridge.SetInstance3DAttributes[2D](instance.handle, transform, rigidBody);
        il.Append(updateEntry);
        il.Emit(OpCodes.Ldfld, fInstHandle);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Call, set3D);

        // entry.transform = transform; entry.instance = instance; entry.rigidBody[2D] = ...;
        il.Emit(OpCodes.Ldloc, vEntry);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Stfld, fTrans);
        il.Emit(OpCodes.Ldloc, vEntry);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Stfld, fInst);
        if (is2D)
        {
            il.Emit(OpCodes.Ldloc, vEntry);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Stfld, fRb2D);
            il.Emit(OpCodes.Ldloc, vEntry);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Stfld, fRb);
        }
        else
        {
            il.Emit(OpCodes.Ldloc, vEntry);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Stfld, fRb);
            il.Emit(OpCodes.Ldloc, vEntry);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Stfld, fRb2D);
        }
        il.Emit(OpCodes.Ret);

        changed.Add(m);
        return 1;
    }

    // ------------------------------------------------------------ StudioBankLoader

    static int RepairStudioBankLoaderLoad(
        ModuleDefinition mod, TypeDefinition rm, TypeReference bridge,
        List<MethodDefinition> changed, List<string> errors)
    {
        TypeDefinition loader = mod.GetType("FMODUnity.StudioBankLoader");
        if (loader == null || rm == null) return 0;
        MethodDefinition m = loader.Methods.FirstOrDefault(x => x.Name == "Load" && x.Parameters.Count == 0);
        if (m == null) return 0;

        FieldDefinition fBanks = loader.Fields.First(f => f.Name == "Banks");
        FieldDefinition fPreload = loader.Fields.First(f => f.Name == "PreloadSamples");
        MethodDefinition loadBankStr = rm.Methods.First(
            x => x.Name == "LoadBank" && x.Parameters.Count == 2 && x.Parameters[0].ParameterType.FullName == "System.String");
        MethodDefinition waitAll = rm.Methods.First(x => x.Name == "WaitForAllLoads" && x.Parameters.Count == 0);

        TypeReference action2Type = MakeGenericCorlibType(mod, "System", "Action`2", mod.TypeSystem.String, mod.TypeSystem.Boolean);
        var action2Ctor = new MethodReference(".ctor", mod.TypeSystem.Void, action2Type) { HasThis = true };
        action2Ctor.Parameters.Add(new ParameterDefinition(mod.TypeSystem.Object));
        action2Ctor.Parameters.Add(new ParameterDefinition(mod.TypeSystem.IntPtr));

        TypeReference action0Type = MakeCorlibType(mod, "System", "Action");
        var action0Ctor = new MethodReference(".ctor", mod.TypeSystem.Void, action0Type) { HasThis = true };
        action0Ctor.Parameters.Add(new ParameterDefinition(mod.TypeSystem.Object));
        action0Ctor.Parameters.Add(new ParameterDefinition(mod.TypeSystem.IntPtr));

        var bridgeLoad = new MethodReference("LoadBanksFromLoader", mod.TypeSystem.Void, bridge) { HasThis = false };
        bridgeLoad.Parameters.Add(new ParameterDefinition(fBanks.FieldType));
        bridgeLoad.Parameters.Add(new ParameterDefinition(mod.TypeSystem.Boolean));
        bridgeLoad.Parameters.Add(new ParameterDefinition(action2Type));
        bridgeLoad.Parameters.Add(new ParameterDefinition(action0Type));

        m.Body = new MethodBody(m) { InitLocals = true };
        ILProcessor il = m.Body.GetILProcessor();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fBanks);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fPreload);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ldftn, loadBankStr);
        il.Emit(OpCodes.Newobj, action2Ctor);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ldftn, waitAll);
        il.Emit(OpCodes.Newobj, action0Ctor);
        il.Emit(OpCodes.Call, bridgeLoad);
        il.Emit(OpCodes.Ret);

        changed.Add(m);
        return 1;
    }

    // ------------------------------------------------------------ StudioGlobalParameterTrigger

    static int RepairStudioGlobalParameterTrigger(
        ModuleDefinition mod, TypeDefinition rm, TypeReference bridge,
        List<MethodDefinition> changed, List<string> errors)
    {
        TypeDefinition trig = mod.GetType("FMODUnity.StudioGlobalParameterTrigger");
        if (trig == null || rm == null) return 0;

        MethodDefinition mHandle = trig.Methods.FirstOrDefault(x => x.Name == "HandleGameEvent" && x.Parameters.Count == 1);
        MethodDefinition mTrigger = trig.Methods.FirstOrDefault(x => x.Name == "TriggerParameters" && x.Parameters.Count == 0);
        if (mHandle == null || mTrigger == null) return 0;

        FieldDefinition fTriggerEvent = trig.Fields.First(f => f.Name == "TriggerEvent");
        FieldDefinition fParam = trig.Fields.First(f => f.Name == "parameter");
        FieldDefinition fValue = trig.Fields.First(f => f.Name == "value");
        FieldDefinition fParamDesc = trig.Fields.First(f => f.Name == "parameterDescription");
        FieldDefinition fDescId = fParamDesc.FieldType.Resolve().Fields.First(f => f.Name == "id");
        TypeDefinition paramIdType = fDescId.FieldType.Resolve();
        FieldDefinition fId1 = paramIdType.Fields.First(f => f.Name == "data1");
        FieldDefinition fId2 = paramIdType.Fields.First(f => f.Name == "data2");

        MethodDefinition getInstance = rm.Methods.First(x => x.Name == "get_Instance");
        FieldDefinition fStudioSystem = rm.Fields.First(f => f.Name == "studioSystem");
        FieldDefinition fStudioHandle = fStudioSystem.FieldType.Resolve().Fields.First(f => f.Name == "handle");

        var bridgeTrigger = new MethodReference("TriggerGlobalParameter", mod.TypeSystem.Void, bridge) { HasThis = false };
        bridgeTrigger.Parameters.Add(new ParameterDefinition(mod.TypeSystem.IntPtr));
        bridgeTrigger.Parameters.Add(new ParameterDefinition(mod.TypeSystem.String));
        bridgeTrigger.Parameters.Add(new ParameterDefinition(mod.TypeSystem.UInt32));
        bridgeTrigger.Parameters.Add(new ParameterDefinition(mod.TypeSystem.UInt32));
        bridgeTrigger.Parameters.Add(new ParameterDefinition(mod.TypeSystem.Single));

        // HandleGameEvent(gameEvent): if (TriggerEvent == gameEvent) TriggerParameters();
        mHandle.Body = new MethodBody(mHandle) { InitLocals = true };
        ILProcessor hil = mHandle.Body.GetILProcessor();
        Instruction hRet = hil.Create(OpCodes.Ret);
        hil.Emit(OpCodes.Ldarg_0);
        hil.Emit(OpCodes.Ldfld, fTriggerEvent);
        hil.Emit(OpCodes.Ldarg_1);
        hil.Emit(OpCodes.Bne_Un, hRet);
        hil.Emit(OpCodes.Ldarg_0);
        hil.Emit(OpCodes.Callvirt, mTrigger);
        hil.Append(hRet);
        changed.Add(mHandle);

        // TriggerParameters(): if (!string.IsNullOrEmpty(parameter))
        //   FmodUnityBridge.TriggerGlobalParameter(RuntimeManager.Instance.studioSystem.handle,
        //       parameter, parameterDescription.id.data1, parameterDescription.id.data2, value);
        MethodReference isNullOrEmpty = FindCallInMethod(mTrigger, "System.String", "IsNullOrEmpty", 1);
        mTrigger.Body = new MethodBody(mTrigger) { InitLocals = true };
        ILProcessor til = mTrigger.Body.GetILProcessor();
        Instruction tRet = til.Create(OpCodes.Ret);
        til.Emit(OpCodes.Ldarg_0);
        til.Emit(OpCodes.Ldfld, fParam);
        til.Emit(OpCodes.Call, isNullOrEmpty);
        til.Emit(OpCodes.Brtrue, tRet);
        til.Emit(OpCodes.Call, getInstance);
        til.Emit(OpCodes.Ldflda, fStudioSystem);
        til.Emit(OpCodes.Ldfld, fStudioHandle);
        til.Emit(OpCodes.Ldarg_0);
        til.Emit(OpCodes.Ldfld, fParam);
        til.Emit(OpCodes.Ldarg_0);
        til.Emit(OpCodes.Ldflda, fParamDesc);
        til.Emit(OpCodes.Ldflda, fDescId);
        til.Emit(OpCodes.Ldfld, fId1);
        til.Emit(OpCodes.Ldarg_0);
        til.Emit(OpCodes.Ldflda, fParamDesc);
        til.Emit(OpCodes.Ldflda, fDescId);
        til.Emit(OpCodes.Ldfld, fId2);
        til.Emit(OpCodes.Ldarg_0);
        til.Emit(OpCodes.Ldfld, fValue);
        til.Emit(OpCodes.Call, bridgeTrigger);
        til.Append(tRet);
        changed.Add(mTrigger);

        return 2;
    }

    // ------------------------------------------------------------ FMODEventPlayableBehavior

    static int RepairFmodEventPlayablePlayEvent(
        ModuleDefinition mod, TypeDefinition rm, TypeReference bridge,
        List<MethodDefinition> changed, List<string> errors)
    {
        TypeDefinition beh = mod.GetType("FMODUnity.FMODEventPlayableBehavior");
        if (beh == null || rm == null) return 0;
        MethodDefinition m = beh.Methods.FirstOrDefault(x => x.Name == "PlayEvent" && x.Parameters.Count == 0);
        if (m == null) return 0;

        FieldDefinition fEventName = beh.Fields.First(f => f.Name == "eventName");
        FieldDefinition fTarget = beh.Fields.First(f => f.Name == "TrackTargetObject");
        FieldDefinition fParams = beh.Fields.First(f => f.Name == "parameters");
        FieldDefinition fEventInst = beh.Fields.First(f => f.Name == "eventInstance");
        FieldDefinition fVolume = beh.Fields.First(f => f.Name == "currentVolume");
        FieldDefinition fInstHandle = fEventInst.FieldType.Resolve().Fields.First(f => f.Name == "handle");

        TypeDefinition paramRefType = ((ArrayType)fParams.FieldType).ElementType.Resolve();
        FieldDefinition fPrName = paramRefType.Fields.First(f => f.Name == "Name");
        FieldDefinition fPrValue = paramRefType.Fields.First(f => f.Name == "Value");
        FieldDefinition fPrId = paramRefType.Fields.First(f => f.Name == "ID");
        TypeDefinition paramIdType = fPrId.FieldType.Resolve();
        FieldDefinition fId1 = paramIdType.Fields.First(f => f.Name == "data1");
        FieldDefinition fId2 = paramIdType.Fields.First(f => f.Name == "data2");

        MethodReference isNullOrEmpty = FindCallInMethod(m, "System.String", "IsNullOrEmpty", 1);
        MethodReference getIsPlaying = FindCallInMethod(m, "UnityEngine.Application", "get_isPlaying", 0);
        MethodReference opImplicit = FindCallInMethod(m, "UnityEngine.Object", "op_Implicit", 1);
        MethodReference getTransform = FindCallInMethod(m, "UnityEngine.GameObject", "get_transform", 0);
        MethodReference getRb = FindCallInMethod(m, "UnityEngine.GameObject", "GetComponent", 0, "UnityEngine.Rigidbody");
        MethodReference getRb2D = FindCallInMethod(m, "UnityEngine.GameObject", "GetComponent", 0, "UnityEngine.Rigidbody2D");
        MethodReference vecZero = FindCallInMethod(m, "UnityEngine.Vector3", "get_zero", 0);

        MethodDefinition createInst = rm.Methods.First(
            x => x.Name == "CreateInstance" && x.Parameters.Count == 1 && x.Parameters[0].ParameterType.FullName == "System.String");
        MethodDefinition attach3D = rm.Methods.First(
            x => x.Name == "AttachInstanceToGameObject" && x.Parameters.Count == 3 &&
                 x.Parameters[2].ParameterType.FullName == "UnityEngine.Rigidbody");
        MethodDefinition attach2D = rm.Methods.First(
            x => x.Name == "AttachInstanceToGameObject" && x.Parameters.Count == 3 &&
                 x.Parameters[2].ParameterType.FullName == "UnityEngine.Rigidbody2D");

        var setPos = new MethodReference("SetInstance3DAttributesPosition", mod.TypeSystem.Void, bridge) { HasThis = false };
        setPos.Parameters.Add(new ParameterDefinition(mod.TypeSystem.IntPtr));
        setPos.Parameters.Add(new ParameterDefinition(vecZero.ReturnType));

        var setParam = new MethodReference("SetInstanceParameter", mod.TypeSystem.Void, bridge) { HasThis = false };
        setParam.Parameters.Add(new ParameterDefinition(mod.TypeSystem.IntPtr));
        setParam.Parameters.Add(new ParameterDefinition(mod.TypeSystem.String));
        setParam.Parameters.Add(new ParameterDefinition(mod.TypeSystem.UInt32));
        setParam.Parameters.Add(new ParameterDefinition(mod.TypeSystem.UInt32));
        setParam.Parameters.Add(new ParameterDefinition(mod.TypeSystem.Single));

        var setVolStart = new MethodReference("SetVolumeAndStart", mod.TypeSystem.Void, bridge) { HasThis = false };
        setVolStart.Parameters.Add(new ParameterDefinition(mod.TypeSystem.IntPtr));
        setVolStart.Parameters.Add(new ParameterDefinition(mod.TypeSystem.Single));

        m.Body = new MethodBody(m) { InitLocals = true };
        var vRb = new VariableDefinition(attach3D.Parameters[2].ParameterType);
        var vParams = new VariableDefinition(fParams.FieldType);
        var vIdx = new VariableDefinition(mod.TypeSystem.Int32);
        var vPr = new VariableDefinition(paramRefType);
        m.Body.Variables.Add(vRb);
        m.Body.Variables.Add(vParams);
        m.Body.Variables.Add(vIdx);
        m.Body.Variables.Add(vPr);

        ILProcessor il = m.Body.GetILProcessor();
        Instruction retIns = il.Create(OpCodes.Ret);
        Instruction setZeroPos = il.Create(OpCodes.Ldarg_0);
        Instruction useRb2D = il.Create(OpCodes.Ldarg_0);
        Instruction applyParams = il.Create(OpCodes.Ldarg_0);
        Instruction paramLoopBody = il.Create(OpCodes.Ldloc, vParams);
        Instruction paramNext = il.Create(OpCodes.Ldloc, vIdx);
        Instruction paramLoopCond = il.Create(OpCodes.Ldloc, vIdx);
        Instruction startEvent = il.Create(OpCodes.Ldarg_0);

        // if (string.IsNullOrEmpty(eventName)) return;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fEventName);
        il.Emit(OpCodes.Call, isNullOrEmpty);
        il.Emit(OpCodes.Brtrue, retIns);

        // eventInstance = RuntimeManager.CreateInstance(eventName);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fEventName);
        il.Emit(OpCodes.Call, createInst);
        il.Emit(OpCodes.Stfld, fEventInst);

        // if (Application.isPlaying && TrackTargetObject) { ... } else { SetInstance3DAttributesPosition(handle, Vector3.zero); }
        il.Emit(OpCodes.Call, getIsPlaying);
        il.Emit(OpCodes.Brfalse, setZeroPos);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fTarget);
        il.Emit(OpCodes.Call, opImplicit);
        il.Emit(OpCodes.Brfalse, setZeroPos);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fTarget);
        il.Emit(OpCodes.Callvirt, getRb);
        il.Emit(OpCodes.Stloc, vRb);
        il.Emit(OpCodes.Ldloc, vRb);
        il.Emit(OpCodes.Call, opImplicit);
        il.Emit(OpCodes.Brfalse, useRb2D);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fEventInst);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fTarget);
        il.Emit(OpCodes.Callvirt, getTransform);
        il.Emit(OpCodes.Ldloc, vRb);
        il.Emit(OpCodes.Call, attach3D);
        il.Emit(OpCodes.Br, applyParams);

        il.Append(useRb2D);
        il.Emit(OpCodes.Ldfld, fEventInst);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fTarget);
        il.Emit(OpCodes.Callvirt, getTransform);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fTarget);
        il.Emit(OpCodes.Callvirt, getRb2D);
        il.Emit(OpCodes.Call, attach2D);
        il.Emit(OpCodes.Br, applyParams);

        il.Append(setZeroPos);
        il.Emit(OpCodes.Ldflda, fEventInst);
        il.Emit(OpCodes.Ldfld, fInstHandle);
        il.Emit(OpCodes.Call, vecZero);
        il.Emit(OpCodes.Call, setPos);

        // if (parameters != null) for (int i = 0; i < parameters.Length; i++) { ... }
        il.Append(applyParams);
        il.Emit(OpCodes.Ldfld, fParams);
        il.Emit(OpCodes.Stloc, vParams);
        il.Emit(OpCodes.Ldloc, vParams);
        il.Emit(OpCodes.Brfalse, startEvent);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, vIdx);
        il.Emit(OpCodes.Br, paramLoopCond);

        il.Append(paramLoopBody);
        il.Emit(OpCodes.Ldloc, vIdx);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Stloc, vPr);
        il.Emit(OpCodes.Ldloc, vPr);
        il.Emit(OpCodes.Brfalse, paramNext);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldflda, fEventInst);
        il.Emit(OpCodes.Ldfld, fInstHandle);
        il.Emit(OpCodes.Ldloc, vPr);
        il.Emit(OpCodes.Ldfld, fPrName);
        il.Emit(OpCodes.Ldloc, vPr);
        il.Emit(OpCodes.Ldflda, fPrId);
        il.Emit(OpCodes.Ldfld, fId1);
        il.Emit(OpCodes.Ldloc, vPr);
        il.Emit(OpCodes.Ldflda, fPrId);
        il.Emit(OpCodes.Ldfld, fId2);
        il.Emit(OpCodes.Ldloc, vPr);
        il.Emit(OpCodes.Ldfld, fPrValue);
        il.Emit(OpCodes.Call, setParam);

        il.Append(paramNext);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vIdx);

        il.Append(paramLoopCond);
        il.Emit(OpCodes.Ldloc, vParams);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Blt, paramLoopBody);

        // FmodUnityBridge.SetVolumeAndStart(eventInstance.handle, currentVolume);
        il.Append(startEvent);
        il.Emit(OpCodes.Ldflda, fEventInst);
        il.Emit(OpCodes.Ldfld, fInstHandle);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fVolume);
        il.Emit(OpCodes.Call, setVolStart);

        il.Append(retIns);
        changed.Add(m);
        return 1;
    }

    // ------------------------------------------------------------ StudioEventEmitter closure fix

    static int RepairEmitterParamIdPredicate(ModuleDefinition mod, List<MethodDefinition> changed, List<string> errors)
    {
        TypeDefinition emitter = mod.GetType("FMODUnity.StudioEventEmitter");
        if (emitter == null) return 0;
        TypeDefinition dc = emitter.NestedTypes.FirstOrDefault(
            t => t.Fields.Any(f => f.Name == "id" && f.FieldType.FullName == "FMOD.Studio.PARAMETER_ID"));
        if (dc == null) return 0;
        MethodDefinition pred = dc.Methods.FirstOrDefault(
            m => m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == "FMODUnity.ParamRef");
        if (pred == null) return 0;

        FieldDefinition fThisId = dc.Fields.First(f => f.Name == "id");
        TypeDefinition paramRefType = pred.Parameters[0].ParameterType.Resolve();
        FieldDefinition fPrId = paramRefType.Fields.First(f => f.Name == "ID");
        TypeDefinition paramIdType = fThisId.FieldType.Resolve();
        FieldDefinition fId1 = paramIdType.Fields.First(f => f.Name == "data1");
        FieldDefinition fId2 = paramIdType.Fields.First(f => f.Name == "data2");

        // return x != null && x.ID.data1 == this.id.data1 && x.ID.data2 == this.id.data2;
        pred.Body = new MethodBody(pred) { InitLocals = true };
        ILProcessor il = pred.Body.GetILProcessor();
        Instruction retFalse = il.Create(OpCodes.Ldc_I4_0);

        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Brfalse, retFalse);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldflda, fPrId);
        il.Emit(OpCodes.Ldfld, fId1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldflda, fThisId);
        il.Emit(OpCodes.Ldfld, fId1);
        il.Emit(OpCodes.Bne_Un, retFalse);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldflda, fPrId);
        il.Emit(OpCodes.Ldfld, fId2);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldflda, fThisId);
        il.Emit(OpCodes.Ldfld, fId2);
        il.Emit(OpCodes.Ceq);
        il.Emit(OpCodes.Ret);

        il.Append(retFalse);
        il.Emit(OpCodes.Ret);
        changed.Add(pred);
        return 1;
    }

    // ------------------------------------------------------------ Note-only cleanup

    static int CleanRemainingFmodUnityNotes(ModuleDefinition mod, List<MethodDefinition> changed)
    {
        int n = 0;
        foreach (TypeDefinition t in AllTypes(mod.Types))
        {
            foreach (MethodDefinition m in t.Methods)
            {
                if (!m.HasBody || HasHardRewindCall(m) || !HasAnyRewindCall(m)) continue;
                ILProcessor il = m.Body.GetILProcessor();
                bool modified = false;
                var insns = m.Body.Instructions;
                for (int i = 0; i < insns.Count; i++)
                {
                    Instruction ins = insns[i];
                    var mr = ins.Operand as MethodReference;
                    if (ins.OpCode == OpCodes.Call && mr != null && mr.DeclaringType != null &&
                        mr.DeclaringType.FullName == "__Rewind" && mr.Name == "Note")
                    {
                        if (i > 0 && insns[i - 1].OpCode == OpCodes.Ldstr)
                        {
                            insns[i - 1].OpCode = OpCodes.Nop;
                            insns[i - 1].Operand = null;
                        }
                        ins.OpCode = OpCodes.Nop;
                        ins.Operand = null;
                        modified = true;
                    }
                    else if (ins.OpCode == OpCodes.Unbox_Any && ins.Operand is TypeReference &&
                             ((TypeReference)ins.Operand).FullName == "System.Int32" &&
                             i >= 2 && insns[i - 1].OpCode == OpCodes.Ldloc_1)
                    {
                        // Fix Rewind's box <Enum> ... unbox.any System.Int32 pattern to unbox.any <Enum>.
                        if (m.Body.Variables.Count > 0 && m.Body.Variables[0].VariableType.IsValueType)
                        {
                            ins.Operand = m.Body.Variables[0].VariableType;
                            modified = true;
                        }
                    }
                }
                if (modified)
                {
                    changed.Add(m);
                    n++;
                }
            }
        }
        return n;
    }

    // ------------------------------------------------------------ Assembly-CSharp BeatEventCallback

    static int RepairBeatEventCallback(
        ModuleDefinition mod, TypeDefinition callbackType, List<string> log, List<string> errors)
    {
        MethodDefinition m = callbackType.Methods.FirstOrDefault(
            x => x.Name == "BeatEventCallback" && x.Parameters.Count == 3);
        if (m == null) return 0;

        TypeDefinition timelineInfoType = callbackType.NestedTypes.FirstOrDefault(t => t.Name == "TimelineInfo");
        if (timelineInfoType == null)
        {
            errors.Add(Tag + ": missing StudioEventEmitterCallback/TimelineInfo");
            return 0;
        }

        FieldDefinition fBar = timelineInfoType.Fields.First(f => f.Name == "currentMusicBar");
        FieldDefinition fBeat = timelineInfoType.Fields.First(f => f.Name == "currentMusicBeat");
        FieldDefinition fLastMarker = timelineInfoType.Fields.First(f => f.Name == "lastMarker");

        // Harvest existing cross-assembly references from original BeatEventCallback IL so assembly scopes match 100%.
        TypeReference evInstType = m.Body.Variables.Select(v => v.VariableType)
            .First(t => t.FullName == "FMOD.Studio.EventInstance");
        FieldReference fInstHandle = FindFieldRefInMethod(m, "FMOD.Studio.EventInstance", "handle");
        MethodReference getUserData = FindCallInMethod(m, "FMOD.Studio.EventInstance", "getUserData", 1);
        MethodReference intPtrNotEqual = FindCallInMethod(m, "System.IntPtr", "op_Inequality", 2);
        MethodReference gcFromPtr = FindCallInMethod(m, "System.Runtime.InteropServices.GCHandle", "op_Explicit", 1);
        MethodReference gcTarget = FindCallInMethod(m, "System.Runtime.InteropServices.GCHandle", "get_Target", 0);
        MethodReference debugLogError = FindCallInMethod(m, "UnityEngine.Debug", "LogError", 1);
        MethodReference strConcat = FindCallInMethod(m, "System.String", "Concat", 2);

        TypeReference gcHandleType = gcFromPtr.ReturnType;
        TypeReference stringWrapperType = fLastMarker.FieldType;
        var fUtf8Ptr = new FieldReference("nativeUtf8Ptr", mod.TypeSystem.IntPtr, stringWrapperType);

        TypeReference marshalType = MakeCorlibType(mod, "System.Runtime.InteropServices", "Marshal");
        var readIntPtr = new MethodReference("ReadIntPtr", mod.TypeSystem.IntPtr, marshalType) { HasThis = false };
        readIntPtr.Parameters.Add(new ParameterDefinition(mod.TypeSystem.IntPtr));
        readIntPtr.Parameters.Add(new ParameterDefinition(mod.TypeSystem.Int32));

        var readInt32 = new MethodReference("ReadInt32", mod.TypeSystem.Int32, marshalType) { HasThis = false };
        readInt32.Parameters.Add(new ParameterDefinition(mod.TypeSystem.IntPtr));
        readInt32.Parameters.Add(new ParameterDefinition(mod.TypeSystem.Int32));

        var objToString = new MethodReference("ToString", mod.TypeSystem.String, mod.TypeSystem.Object) { HasThis = true };
        TypeReference resultType = m.ReturnType;

        // Zero-alloc body:
        //   EventInstance inst = default(EventInstance);
        //   inst.handle = instancePtr;
        //   IntPtr userData = IntPtr.Zero;
        //   RESULT r = inst.getUserData(out userData);
        //   if (r != RESULT.OK) { Debug.LogError("Timeline Callback error: " + r.ToString()); return RESULT.OK; }
        //   if (userData == IntPtr.Zero || parameterPtr == IntPtr.Zero) return RESULT.OK;
        //   TimelineInfo info = ((GCHandle)userData).Target as TimelineInfo;
        //   if (info == null) return RESULT.OK;
        //   if ((uint)type == 2048u) { // TIMELINE_MARKER
        //       StringWrapper sw = default(StringWrapper);
        //       sw.nativeUtf8Ptr = Marshal.ReadIntPtr(parameterPtr, 0);
        //       info.lastMarker = sw;
        //   } else if ((uint)type == 4096u) { // TIMELINE_BEAT
        //       info.currentMusicBar = Marshal.ReadInt32(parameterPtr, 0);
        //       info.currentMusicBeat = Marshal.ReadInt32(parameterPtr, 4);
        //   }
        //   return RESULT.OK;
        m.Body = new MethodBody(m) { InitLocals = true };
        var vInst = new VariableDefinition(evInstType);
        var vUserData = new VariableDefinition(mod.TypeSystem.IntPtr);
        var vResult = new VariableDefinition(resultType);
        var vGc = new VariableDefinition(gcHandleType);
        var vInfo = new VariableDefinition(timelineInfoType);
        var vSw = new VariableDefinition(stringWrapperType);
        m.Body.Variables.Add(vInst);
        m.Body.Variables.Add(vUserData);
        m.Body.Variables.Add(vResult);
        m.Body.Variables.Add(vGc);
        m.Body.Variables.Add(vInfo);
        m.Body.Variables.Add(vSw);

        ILProcessor il = m.Body.GetILProcessor();
        Instruction logErr = il.Create(OpCodes.Ldstr, "Timeline Callback error: ");
        Instruction checkBeat = il.Create(OpCodes.Ldarg_0);
        Instruction retOk = il.Create(OpCodes.Ldc_I4_0);

        il.Emit(OpCodes.Ldloca, vInst);
        il.Emit(OpCodes.Initobj, evInstType);
        il.Emit(OpCodes.Ldloca, vInst);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Stfld, fInstHandle);

        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Conv_I);
        il.Emit(OpCodes.Stloc, vUserData);

        il.Emit(OpCodes.Ldloca, vInst);
        il.Emit(OpCodes.Ldloca, vUserData);
        il.Emit(OpCodes.Call, getUserData);
        il.Emit(OpCodes.Stloc, vResult);
        il.Emit(OpCodes.Ldloc, vResult);
        il.Emit(OpCodes.Brtrue, logErr);

        // if (userData == IntPtr.Zero) return OK;
        il.Emit(OpCodes.Ldloc, vUserData);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Conv_I);
        il.Emit(OpCodes.Call, intPtrNotEqual);
        il.Emit(OpCodes.Brfalse, retOk);

        // if (parameterPtr == IntPtr.Zero) return OK;
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Conv_I);
        il.Emit(OpCodes.Call, intPtrNotEqual);
        il.Emit(OpCodes.Brfalse, retOk);

        // info = ((GCHandle)userData).Target as TimelineInfo; if (info == null) return OK;
        il.Emit(OpCodes.Ldloc, vUserData);
        il.Emit(OpCodes.Call, gcFromPtr);
        il.Emit(OpCodes.Stloc, vGc);
        il.Emit(OpCodes.Ldloca, vGc);
        il.Emit(OpCodes.Call, gcTarget);
        il.Emit(OpCodes.Isinst, timelineInfoType);
        il.Emit(OpCodes.Stloc, vInfo);
        il.Emit(OpCodes.Ldloc, vInfo);
        il.Emit(OpCodes.Brfalse, retOk);

        // if (type == 2048) { sw.nativeUtf8Ptr = Marshal.ReadIntPtr(parameterPtr, 0); info.lastMarker = sw; return OK; }
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4, 2048);
        il.Emit(OpCodes.Bne_Un, checkBeat);

        il.Emit(OpCodes.Ldloca, vSw);
        il.Emit(OpCodes.Initobj, stringWrapperType);
        il.Emit(OpCodes.Ldloca, vSw);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Call, readIntPtr);
        il.Emit(OpCodes.Stfld, fUtf8Ptr);
        il.Emit(OpCodes.Ldloc, vInfo);
        il.Emit(OpCodes.Ldloc, vSw);
        il.Emit(OpCodes.Stfld, fLastMarker);
        il.Emit(OpCodes.Br, retOk);

        // if (type == 4096) { info.currentMusicBar = ReadInt32(param, 0); info.currentMusicBeat = ReadInt32(param, 4); }
        il.Append(checkBeat);
        il.Emit(OpCodes.Ldc_I4, 4096);
        il.Emit(OpCodes.Bne_Un, retOk);

        il.Emit(OpCodes.Ldloc, vInfo);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Call, readInt32);
        il.Emit(OpCodes.Stfld, fBar);

        il.Emit(OpCodes.Ldloc, vInfo);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldc_I4_4);
        il.Emit(OpCodes.Call, readInt32);
        il.Emit(OpCodes.Stfld, fBeat);
        il.Emit(OpCodes.Br, retOk);

        // logErr: Debug.LogError("Timeline Callback error: " + r.ToString());
        il.Append(logErr);
        il.Emit(OpCodes.Ldloc, vResult);
        il.Emit(OpCodes.Box, resultType);
        il.Emit(OpCodes.Callvirt, objToString);
        il.Emit(OpCodes.Call, strConcat);
        il.Emit(OpCodes.Call, debugLogError);

        il.Append(retOk);
        il.Emit(OpCodes.Ret);

        VerifyStacks(new List<MethodDefinition> { m }, errors);
        log.Add(Tag + ": repaired StudioEventEmitterCallback::BeatEventCallback (zero-alloc Marshal reads)");
        return 1;
    }

    // ------------------------------------------------------------ Cecil helpers

    static AssemblyNameReference EnsureAssemblyRef(ModuleDefinition module, string assemblyName)
    {
        AssemblyNameReference scope = module.AssemblyReferences.FirstOrDefault(
            a => string.Equals(a.Name, assemblyName, StringComparison.OrdinalIgnoreCase));
        if (scope == null)
        {
            scope = new AssemblyNameReference(assemblyName, new Version(0, 0, 0, 0));
            module.AssemblyReferences.Add(scope);
        }
        return scope;
    }

    static TypeReference FindOrMakeType(ModuleDefinition module, string ns, string typeName, string assemblyName)
    {
        TypeDefinition local = module.GetType(ns + "." + typeName);
        if (local != null) return local;
        return new TypeReference(ns, typeName, module, EnsureAssemblyRef(module, assemblyName));
    }

    static TypeReference MakeCorlibType(ModuleDefinition module, string ns, string name)
    {
        return new TypeReference(ns, name, module, module.TypeSystem.CoreLibrary);
    }

    static GenericInstanceType MakeGenericCorlibType(
        ModuleDefinition module, string ns, string name, params TypeReference[] args)
    {
        var open = new TypeReference(ns, name, module, module.TypeSystem.CoreLibrary);
        for (int i = 0; i < args.Length; i++)
            open.GenericParameters.Add(new GenericParameter("T" + i, open));
        var inst = new GenericInstanceType(open);
        for (int i = 0; i < args.Length; i++)
            inst.GenericArguments.Add(args[i]);
        return inst;
    }

    static TypeReference FindTypeRefInModule(ModuleDefinition module, string fullName)
    {
        foreach (TypeReference tr in module.GetTypeReferences())
            if (tr.FullName == fullName) return tr;
        TypeDefinition td = module.GetType(fullName);
        if (td != null) return td;
        // Fallback to UnityEngine.CoreModule scope if already referenced.
        AssemblyNameReference core = module.AssemblyReferences.FirstOrDefault(a => a.Name == "UnityEngine.CoreModule");
        int dot = fullName.LastIndexOf('.');
        string ns = dot > 0 ? fullName.Substring(0, dot) : "";
        string name = dot > 0 ? fullName.Substring(dot + 1) : fullName;
        return new TypeReference(ns, name, module, core ?? module.TypeSystem.CoreLibrary);
    }

    static MethodReference FindCallInMethod(
        MethodDefinition method, string declaringType, string methodName, int paramCount, string genericArgFullName = null)
    {
        if (method == null || !method.HasBody) return null;
        foreach (Instruction ins in method.Body.Instructions)
        {
            var mr = ins.Operand as MethodReference;
            if (mr == null || mr.Name != methodName || mr.Parameters.Count != paramCount) continue;
            string dt = mr.DeclaringType.FullName;
            if (dt != declaringType && !dt.StartsWith(declaringType + "<", StringComparison.Ordinal)) continue;
            if (genericArgFullName != null)
            {
                var gim = mr as GenericInstanceMethod;
                if (gim == null || gim.GenericArguments.Count == 0 ||
                    gim.GenericArguments[0].FullName != genericArgFullName)
                    continue;
            }
            return mr;
        }
        return null;
    }

    static MethodReference FindCallInType(
        TypeDefinition type, string declaringType, string methodName, int paramCount, TypeReference exactDeclaringType = null)
    {
        foreach (MethodDefinition m in type.Methods)
        {
            if (!m.HasBody) continue;
            foreach (Instruction ins in m.Body.Instructions)
            {
                var mr = ins.Operand as MethodReference;
                if (mr == null || mr.Name != methodName || mr.Parameters.Count != paramCount) continue;
                if (exactDeclaringType != null)
                {
                    if (mr.DeclaringType.FullName != exactDeclaringType.FullName) continue;
                }
                else
                {
                    string dt = mr.DeclaringType.FullName;
                    if (dt != declaringType && !dt.StartsWith(declaringType + "<", StringComparison.Ordinal)) continue;
                }
                return mr;
            }
        }
        return null;
    }

    static FieldReference FindFieldRefInMethod(MethodDefinition method, string declaringType, string fieldName)
    {
        if (method == null || !method.HasBody) return null;
        foreach (Instruction ins in method.Body.Instructions)
        {
            var fr = ins.Operand as FieldReference;
            if (fr != null && fr.Name == fieldName && fr.DeclaringType.FullName == declaringType)
                return fr;
        }
        return null;
    }

    static bool HasAnyRewindCall(MethodDefinition m)
    {
        if (!m.HasBody) return false;
        foreach (Instruction ins in m.Body.Instructions)
        {
            var mr = ins.Operand as MethodReference;
            if (mr != null && mr.DeclaringType != null && mr.DeclaringType.FullName == "__Rewind")
                return true;
        }
        return false;
    }

    static bool HasHardRewindCall(MethodDefinition m)
    {
        if (!m.HasBody) return false;
        foreach (Instruction ins in m.Body.Instructions)
        {
            var mr = ins.Operand as MethodReference;
            if (mr != null && mr.DeclaringType != null && mr.DeclaringType.FullName == "__Rewind" &&
                (mr.Name == "Opaque" || mr.Name == "Effect" || mr.Name == "Reference"))
                return true;
        }
        return false;
    }

    static IEnumerable<TypeDefinition> AllTypes(IEnumerable<TypeDefinition> types)
    {
        foreach (TypeDefinition t in types)
        {
            yield return t;
            if (t.HasNestedTypes)
                foreach (TypeDefinition n in AllTypes(t.NestedTypes))
                    yield return n;
        }
    }

    // ------------------------------------------------------------ IL stack depth verifier

    static void VerifyStacks(IEnumerable<MethodDefinition> methods, List<string> errors)
    {
        foreach (MethodDefinition m in methods)
        {
            if (!m.HasBody || m.Body.Instructions.Count == 0) continue;
            var insns = m.Body.Instructions;
            var depth = new Dictionary<Instruction, int>();
            var work = new Queue<Instruction>();
            depth[insns[0]] = 0;
            work.Enqueue(insns[0]);
            foreach (ExceptionHandler eh in m.Body.ExceptionHandlers)
            {
                if (eh.HandlerStart != null && !depth.ContainsKey(eh.HandlerStart))
                {
                    depth[eh.HandlerStart] = eh.HandlerType == ExceptionHandlerType.Catch ? 1 : 0;
                    work.Enqueue(eh.HandlerStart);
                }
            }

            while (work.Count > 0)
            {
                Instruction ins = work.Dequeue();
                int d = depth[ins];
                int pop, push;
                StackDelta(m, ins, out pop, out push);
                if (d < pop)
                {
                    errors.Add(Tag + " stack underflow in " + m.FullName + " at " + ins);
                    break;
                }
                int next = d - pop + push;
                FlowControl fc = ins.OpCode.FlowControl;
                if (fc == FlowControl.Return)
                {
                    int want = m.ReturnType.MetadataType == MetadataType.Void ? 0 : 1;
                    if (d != want)
                    {
                        errors.Add(Tag + " bad ret stack (" + d + " != " + want + ") in " + m.FullName);
                        break;
                    }
                    continue;
                }
                if (fc == FlowControl.Throw) continue;

                var targets = new List<Instruction>();
                if (fc == FlowControl.Branch || fc == FlowControl.Cond_Branch)
                {
                    var tgt = ins.Operand as Instruction;
                    if (tgt != null) targets.Add(tgt);
                    var sw = ins.Operand as Instruction[];
                    if (sw != null) targets.AddRange(sw);
                }
                if (fc != FlowControl.Branch)
                {
                    if (ins.Next != null) targets.Add(ins.Next);
                }

                foreach (Instruction t in targets)
                {
                    int tDepth = (ins.OpCode == OpCodes.Leave || ins.OpCode == OpCodes.Leave_S) ? 0 : next;
                    int prev;
                    if (depth.TryGetValue(t, out prev))
                    {
                        if (prev != tDepth)
                        {
                            errors.Add(Tag + " stack mismatch (" + prev + " vs " + tDepth + ") in " + m.FullName + " at " + t);
                            work.Clear();
                            break;
                        }
                    }
                    else
                    {
                        depth[t] = tDepth;
                        work.Enqueue(t);
                    }
                }
            }
        }
    }

    static void StackDelta(MethodDefinition m, Instruction ins, out int pop, out int push)
    {
        pop = 0;
        push = 0;
        if (ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt || ins.OpCode == OpCodes.Newobj)
        {
            var mr = (MethodReference)ins.Operand;
            pop = mr.Parameters.Count;
            if (ins.OpCode != OpCodes.Newobj && mr.HasThis) pop++;
            push = (ins.OpCode == OpCodes.Newobj || mr.ReturnType.MetadataType != MetadataType.Void) ? 1 : 0;
            return;
        }
        if (ins.OpCode == OpCodes.Ret)
        {
            pop = m.ReturnType.MetadataType == MetadataType.Void ? 0 : 1;
            return;
        }
        switch (ins.OpCode.StackBehaviourPop)
        {
            case StackBehaviour.Pop0: pop = 0; break;
            case StackBehaviour.Pop1:
            case StackBehaviour.Popi:
            case StackBehaviour.Popref: pop = 1; break;
            case StackBehaviour.Pop1_pop1:
            case StackBehaviour.Popi_pop1:
            case StackBehaviour.Popi_popi:
            case StackBehaviour.Popi_popi8:
            case StackBehaviour.Popi_popr4:
            case StackBehaviour.Popi_popr8:
            case StackBehaviour.Popref_pop1:
            case StackBehaviour.Popref_popi: pop = 2; break;
            case StackBehaviour.Popi_popi_popi:
            case StackBehaviour.Popref_popi_popi:
            case StackBehaviour.Popref_popi_popi8:
            case StackBehaviour.Popref_popi_popr4:
            case StackBehaviour.Popref_popi_popr8:
            case StackBehaviour.Popref_popi_popref: pop = 3; break;
            default: pop = 0; break;
        }
        switch (ins.OpCode.StackBehaviourPush)
        {
            case StackBehaviour.Push0: push = 0; break;
            case StackBehaviour.Push1:
            case StackBehaviour.Pushi:
            case StackBehaviour.Pushi8:
            case StackBehaviour.Pushr4:
            case StackBehaviour.Pushr8:
            case StackBehaviour.Pushref: push = 1; break;
            case StackBehaviour.Push1_push1: push = 2; break;
            default: push = 0; break;
        }
    }
}
