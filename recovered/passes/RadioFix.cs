// Fixes the SIGNALIS radio microstutter bug in Assembly-CSharp.dll:
// 1. Removes the 2-second DSP teardown/recreate cycle and synchronous StudioSystem.flushCommands() stall
//    in RadioManager::getFFT() and RadioManager::CreateDPS().
// 2. Fixes RadioManager::ClearDSP() to early-out when no handle is held, release the native FFT DSP
//    (stopping the 30 DSPs/min leak), clear the handle, and unlock the bus channel group.
// 3. Replaces 4-5x/frame Marshal.PtrToStructure(ptr, typeof(DSP_PARAMETER_FFT)) GC allocations in getFFT()
//    with direct zero-allocation Marshal.ReadInt32 / Marshal.ReadIntPtr / Marshal.Copy reads.
// 4. Repairs Rewind's unrecovered log10f calls in RadioManager::LinearToDecibel() and TransformBars().
// 5. Caches last formatted frequency in RadioUI::Update() and RadioUIOverlay::Update() to avoid per-frame
//    string + TMP_Text.set_text churn.
using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class RadioFix
{
    const string Tag = "RADIOFIX";

    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        if (module.Assembly.Name.Name != "Assembly-CSharp") return 0;
        var changed = new HashSet<MethodDefinition>();
        int n = 0;

        TypeDefinition rm = module.GetType("RadioManager");
        if (rm == null) { errors.Add(Tag + ": no type RadioManager"); return 0; }

        n += FixClearDsp(module, rm, changed, log, errors);
        n += FixGetFft(module, rm, changed, log, errors);
        n += FixCreateDps(module, rm, changed, log, errors);
        n += FixLinearToDecibel(module, rm, changed, log, errors);
        n += FixTransformBars(module, rm, changed, log, errors);
        n += CacheFrequencyText(module, "RadioUI", changed, log, errors);
        n += CacheFrequencyText(module, "RadioUIOverlay", changed, log, errors);

        PlatformStubs.CheckStacks(changed, Tag, errors);
        return n;
    }

    static int FixClearDsp(ModuleDefinition module, TypeDefinition rm, ISet<MethodDefinition> changed,
                           List<string> log, List<string> errors)
    {
        MethodDefinition m = rm.Methods.FirstOrDefault(x => x.Name == "ClearDSP" && x.HasBody);
        FieldDefinition fMfft = rm.Fields.FirstOrDefault(f => f.Name == "mFFT");
        FieldDefinition fBus = rm.Fields.FirstOrDefault(f => f.Name == "bus");
        FieldDefinition fInit = rm.Fields.FirstOrDefault(f => f.Name == "init");
        if (m == null || fMfft == null || fBus == null || fInit == null)
        {
            errors.Add(Tag + ": RadioManager::ClearDSP missing expected members");
            return 0;
        }

        MethodReference getBus = FindCall(m, "FMOD.Studio.Bus FMODUnity.RuntimeManager::GetBus(System.String)");
        MethodReference busHasHandle = FindCall(m, "System.Boolean FMOD.Studio.Bus::hasHandle()");
        MethodReference busGetCg = FindCall(m, "FMOD.RESULT FMOD.Studio.Bus::getChannelGroup(FMOD.ChannelGroup&)");
        MethodReference dspHasHandle = FindCall(m, "System.Boolean FMOD.DSP::hasHandle()");
        MethodReference cgRemoveDsp = FindCall(m, "FMOD.RESULT FMOD.ChannelGroup::removeDSP(FMOD.DSP)");
        if (getBus == null || busHasHandle == null || busGetCg == null || dspHasHandle == null || cgRemoveDsp == null)
        {
            errors.Add(Tag + ": ClearDSP missing expected FMOD call references");
            return 0;
        }

        TypeReference fmodResult = cgRemoveDsp.ReturnType;
        var dspRelease = new MethodReference("release", fmodResult, fMfft.FieldType) { HasThis = true };
        var dspClear = new MethodReference("clearHandle", module.TypeSystem.Void, fMfft.FieldType) { HasThis = true };
        var busUnlock = new MethodReference("unlockChannelGroup", fmodResult, busHasHandle.DeclaringType) { HasThis = true };

        // if (!this.mFFT.hasHandle()) { this.init = false; return; }
        // Bus b = RuntimeManager.GetBus(this.bus);
        // if (b.hasHandle()) {
        //     ChannelGroup cg;
        //     if (b.getChannelGroup(out cg) == 0) cg.removeDSP(this.mFFT);
        //     b.unlockChannelGroup();
        // }
        // this.mFFT.release();
        // this.mFFT.clearHandle();
        // this.init = false;
        m.Body = new MethodBody(m) { InitLocals = true };
        var vBus = new VariableDefinition(getBus.ReturnType);
        var vCg = new VariableDefinition(((ByReferenceType)busGetCg.Parameters[0].ParameterType).ElementType);
        m.Body.Variables.Add(vBus);
        m.Body.Variables.Add(vCg);
        ILProcessor il = m.Body.GetILProcessor();

        Instruction earlyDone = il.Create(OpCodes.Ldarg_0);
        Instruction releaseDsp = il.Create(OpCodes.Ldarg_0);
        Instruction unlockBus = il.Create(OpCodes.Ldloca, vBus);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldflda, fMfft);
        il.Emit(OpCodes.Call, dspHasHandle);
        il.Emit(OpCodes.Brfalse, earlyDone);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fBus);
        il.Emit(OpCodes.Call, getBus);
        il.Emit(OpCodes.Stloc, vBus);

        il.Emit(OpCodes.Ldloca, vBus);
        il.Emit(OpCodes.Call, busHasHandle);
        il.Emit(OpCodes.Brfalse, releaseDsp);

        il.Emit(OpCodes.Ldloca, vBus);
        il.Emit(OpCodes.Ldloca, vCg);
        il.Emit(OpCodes.Call, busGetCg);
        il.Emit(OpCodes.Brtrue, unlockBus);

        il.Emit(OpCodes.Ldloca, vCg);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fMfft);
        il.Emit(OpCodes.Call, cgRemoveDsp);
        il.Emit(OpCodes.Pop);

        il.Append(unlockBus);
        il.Emit(OpCodes.Call, busUnlock);
        il.Emit(OpCodes.Pop);

        il.Append(releaseDsp);
        il.Emit(OpCodes.Ldflda, fMfft);
        il.Emit(OpCodes.Call, dspRelease);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldflda, fMfft);
        il.Emit(OpCodes.Call, dspClear);

        il.Append(earlyDone);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stfld, fInit);
        il.Emit(OpCodes.Ret);

        changed.Add(m);
        log.Add(Tag + " fixed RadioManager::ClearDSP (early-out + release + clearHandle + unlockChannelGroup)");
        return 1;
    }

    static int FixGetFft(ModuleDefinition module, TypeDefinition rm, ISet<MethodDefinition> changed,
                         List<string> log, List<string> errors)
    {
        MethodDefinition m = rm.Methods.FirstOrDefault(x => x.Name == "getFFT" && x.HasBody);
        FieldDefinition fInit = rm.Fields.FirstOrDefault(f => f.Name == "init");
        FieldDefinition fLastReq = rm.Fields.FirstOrDefault(f => f.Name == "lastRequest");
        FieldDefinition fBus = rm.Fields.FirstOrDefault(f => f.Name == "bus");
        FieldDefinition fMfft = rm.Fields.FirstOrDefault(f => f.Name == "mFFT");
        FieldDefinition fWinType = rm.Fields.FirstOrDefault(f => f.Name == "windowType");
        FieldDefinition fSpec = rm.Fields.FirstOrDefault(f => f.Name == "mFFTSpectrum");
        FieldDefinition fSamples = rm.Fields.FirstOrDefault(f => f.Name == "samples");
        if (m == null || fInit == null || fLastReq == null || fBus == null || fMfft == null ||
            fWinType == null || fSpec == null || fSamples == null)
        {
            errors.Add(Tag + ": RadioManager::getFFT missing expected members");
            return 0;
        }

        MethodReference getUnscaledTime = FindCall(m, "System.Single UnityEngine.Time::get_unscaledTime()");
        MethodReference getCoreSys = FindCall(m, "FMOD.System FMODUnity.RuntimeManager::get_CoreSystem()");
        MethodReference createDsp = FindCall(m, "FMOD.RESULT FMOD.System::createDSPByType(FMOD.DSP_TYPE,FMOD.DSP&)");
        MethodReference setParamInt = FindCall(m, "FMOD.RESULT FMOD.DSP::setParameterInt(System.Int32,System.Int32)");
        MethodReference getBus = FindCall(m, "FMOD.Studio.Bus FMODUnity.RuntimeManager::GetBus(System.String)");
        MethodReference busHasHandle = FindCall(m, "System.Boolean FMOD.Studio.Bus::hasHandle()");
        MethodReference busGetCg = FindCall(m, "FMOD.RESULT FMOD.Studio.Bus::getChannelGroup(FMOD.ChannelGroup&)");
        MethodReference cgAddDsp = FindCall(m, "FMOD.RESULT FMOD.ChannelGroup::addDSP(System.Int32,FMOD.DSP)");
        MethodReference dspHasHandle = FindCall(m, "System.Boolean FMOD.DSP::hasHandle()");
        MethodReference dspGetParamData = FindCall(m, "FMOD.RESULT FMOD.DSP::getParameterData(System.Int32,System.IntPtr&,System.UInt32&)");
        if (getUnscaledTime == null || getCoreSys == null || createDsp == null || setParamInt == null ||
            getBus == null || busHasHandle == null || busGetCg == null || cgAddDsp == null ||
            dspHasHandle == null || dspGetParamData == null)
        {
            errors.Add(Tag + ": getFFT missing expected FMOD/Unity call references");
            return 0;
        }

        TypeReference fmodResult = cgAddDsp.ReturnType;
        var busLock = new MethodReference("lockChannelGroup", fmodResult, busHasHandle.DeclaringType) { HasThis = true };
        var intPtrNotEq = new MethodReference("op_Inequality", module.TypeSystem.Boolean, module.TypeSystem.IntPtr) { HasThis = false };
        intPtrNotEq.Parameters.Add(new ParameterDefinition(module.TypeSystem.IntPtr));
        intPtrNotEq.Parameters.Add(new ParameterDefinition(module.TypeSystem.IntPtr));
        var intPtrZero = new FieldReference("Zero", module.TypeSystem.IntPtr, module.TypeSystem.IntPtr);

        var marshalType = new TypeReference("System.Runtime.InteropServices", "Marshal", module, module.TypeSystem.CoreLibrary);
        var readInt32 = new MethodReference("ReadInt32", module.TypeSystem.Int32, marshalType) { HasThis = false };
        readInt32.Parameters.Add(new ParameterDefinition(module.TypeSystem.IntPtr));
        readInt32.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        var readIntPtr = new MethodReference("ReadIntPtr", module.TypeSystem.IntPtr, marshalType) { HasThis = false };
        readIntPtr.Parameters.Add(new ParameterDefinition(module.TypeSystem.IntPtr));
        readIntPtr.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        var marshalCopy = new MethodReference("Copy", module.TypeSystem.Void, marshalType) { HasThis = false };
        marshalCopy.Parameters.Add(new ParameterDefinition(module.TypeSystem.IntPtr));
        marshalCopy.Parameters.Add(new ParameterDefinition(fSpec.FieldType));
        marshalCopy.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        marshalCopy.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));

        // Clean, zero-stall, zero-allocation getFFT():
        // if (!this.init) {
        //     float now = Time.unscaledTime;
        //     if (this.lastRequest > 0f && now - this.lastRequest < 0.25f) return;
        //     this.lastRequest = now;
        //     Bus b = RuntimeManager.GetBus(this.bus);
        //     if (!b.hasHandle()) return;
        //     b.lockChannelGroup();
        //     ChannelGroup cg;
        //     if (b.getChannelGroup(out cg) != 0) return;
        //     if (!this.mFFT.hasHandle()) {
        //         FMOD.System core = RuntimeManager.CoreSystem;
        //         if (core.createDSPByType(29, out this.mFFT) != 0) return;
        //         this.mFFT.setParameterInt(1, (int)this.windowType);
        //         this.mFFT.setParameterInt(0, 512);
        //     }
        //     if (cg.addDSP(-3, this.mFFT) != 0) return;
        //     this.init = true;
        // }
        // if (!this.mFFT.hasHandle()) return;
        // IntPtr ptr; uint len;
        // if (this.mFFT.getParameterData(2, out ptr, out len) != 0 || ptr == IntPtr.Zero) return;
        // int fftLen = Marshal.ReadInt32(ptr, 0);
        // int numCh = Marshal.ReadInt32(ptr, 4);
        // if (numCh <= 0 || fftLen <= 0) return;
        // IntPtr ch0 = Marshal.ReadIntPtr(ptr, 8);
        // if (ch0 == IntPtr.Zero) return;
        // if (this.mFFTSpectrum == null || this.mFFTSpectrum.Length < fftLen) this.mFFTSpectrum = new float[fftLen];
        // int count = fftLen < 512 ? fftLen : 512;
        // if (this.samples == null) return;
        // if (this.samples.Length < count) count = this.samples.Length;
        // Marshal.Copy(ch0, this.mFFTSpectrum, 0, count);
        // for (int i = 0; i < count; i++) this.samples[i] = this.mFFTSpectrum[i] * 20f;

        m.Body = new MethodBody(m) { InitLocals = true };
        var vNow = new VariableDefinition(module.TypeSystem.Single);
        var vBus = new VariableDefinition(getBus.ReturnType);
        var vCg = new VariableDefinition(((ByReferenceType)busGetCg.Parameters[0].ParameterType).ElementType);
        var vCore = new VariableDefinition(getCoreSys.ReturnType);
        var vPtr = new VariableDefinition(module.TypeSystem.IntPtr);
        var vDataLen = new VariableDefinition(module.TypeSystem.UInt32);
        var vFftLen = new VariableDefinition(module.TypeSystem.Int32);
        var vNumCh = new VariableDefinition(module.TypeSystem.Int32);
        var vCh0 = new VariableDefinition(module.TypeSystem.IntPtr);
        var vCount = new VariableDefinition(module.TypeSystem.Int32);
        var vIdx = new VariableDefinition(module.TypeSystem.Int32);
        m.Body.Variables.Add(vNow);
        m.Body.Variables.Add(vBus);
        m.Body.Variables.Add(vCg);
        m.Body.Variables.Add(vCore);
        m.Body.Variables.Add(vPtr);
        m.Body.Variables.Add(vDataLen);
        m.Body.Variables.Add(vFftLen);
        m.Body.Variables.Add(vNumCh);
        m.Body.Variables.Add(vCh0);
        m.Body.Variables.Add(vCount);
        m.Body.Variables.Add(vIdx);

        ILProcessor il = m.Body.GetILProcessor();
        Instruction done = il.Create(OpCodes.Ret);
        Instruction afterInit = il.Create(OpCodes.Ldarg_0);
        Instruction doInit = il.Create(OpCodes.Ldarg_0);
        Instruction haveDsp = il.Create(OpCodes.Ldloca, vCg);
        Instruction allocSpec = il.Create(OpCodes.Ldarg_0);
        Instruction haveSpec = il.Create(OpCodes.Ldloc, vFftLen);
        Instruction countOk1 = il.Create(OpCodes.Ldarg_0);
        Instruction countOk2 = il.Create(OpCodes.Ldloc, vCh0);
        Instruction loopBody = il.Create(OpCodes.Ldarg_0);
        Instruction loopCond = il.Create(OpCodes.Ldloc, vIdx);

        // if (this.init) goto afterInit;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fInit);
        il.Emit(OpCodes.Brtrue, afterInit);

        // now = Time.unscaledTime;
        il.Emit(OpCodes.Call, getUnscaledTime);
        il.Emit(OpCodes.Stloc, vNow);
        // if (this.lastRequest > 0f && now - this.lastRequest < 0.25f) return;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fLastReq);
        il.Emit(OpCodes.Ldc_R4, 0f);
        il.Emit(OpCodes.Ble_Un, doInit);
        il.Emit(OpCodes.Ldloc, vNow);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fLastReq);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Ldc_R4, 0.25f);
        il.Emit(OpCodes.Blt, done);

        il.Append(doInit);
        il.Emit(OpCodes.Ldloc, vNow);
        il.Emit(OpCodes.Stfld, fLastReq);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fBus);
        il.Emit(OpCodes.Call, getBus);
        il.Emit(OpCodes.Stloc, vBus);
        il.Emit(OpCodes.Ldloca, vBus);
        il.Emit(OpCodes.Call, busHasHandle);
        il.Emit(OpCodes.Brfalse, done);

        il.Emit(OpCodes.Ldloca, vBus);
        il.Emit(OpCodes.Call, busLock);
        il.Emit(OpCodes.Pop);

        il.Emit(OpCodes.Ldloca, vBus);
        il.Emit(OpCodes.Ldloca, vCg);
        il.Emit(OpCodes.Call, busGetCg);
        il.Emit(OpCodes.Brtrue, done);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldflda, fMfft);
        il.Emit(OpCodes.Call, dspHasHandle);
        il.Emit(OpCodes.Brtrue, haveDsp);

        il.Emit(OpCodes.Call, getCoreSys);
        il.Emit(OpCodes.Stloc, vCore);
        il.Emit(OpCodes.Ldloca, vCore);
        il.Emit(OpCodes.Ldc_I4_S, (sbyte)29);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldflda, fMfft);
        il.Emit(OpCodes.Call, createDsp);
        il.Emit(OpCodes.Brtrue, done);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldflda, fMfft);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fWinType);
        il.Emit(OpCodes.Call, setParamInt);
        il.Emit(OpCodes.Pop);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldflda, fMfft);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldc_I4, 512);
        il.Emit(OpCodes.Call, setParamInt);
        il.Emit(OpCodes.Pop);

        il.Append(haveDsp);
        il.Emit(OpCodes.Ldc_I4_S, (sbyte)-3);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fMfft);
        il.Emit(OpCodes.Call, cgAddDsp);
        il.Emit(OpCodes.Brtrue, done);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stfld, fInit);

        // Steady-state zero-alloc read
        il.Append(afterInit);
        il.Emit(OpCodes.Ldflda, fMfft);
        il.Emit(OpCodes.Call, dspHasHandle);
        il.Emit(OpCodes.Brfalse, done);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldflda, fMfft);
        il.Emit(OpCodes.Ldc_I4_2);
        il.Emit(OpCodes.Ldloca, vPtr);
        il.Emit(OpCodes.Ldloca, vDataLen);
        il.Emit(OpCodes.Call, dspGetParamData);
        il.Emit(OpCodes.Brtrue, done);

        il.Emit(OpCodes.Ldloc, vPtr);
        il.Emit(OpCodes.Ldsfld, intPtrZero);
        il.Emit(OpCodes.Call, intPtrNotEq);
        il.Emit(OpCodes.Brfalse, done);

        il.Emit(OpCodes.Ldloc, vPtr);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Call, readInt32);
        il.Emit(OpCodes.Stloc, vFftLen);

        il.Emit(OpCodes.Ldloc, vPtr);
        il.Emit(OpCodes.Ldc_I4_4);
        il.Emit(OpCodes.Call, readInt32);
        il.Emit(OpCodes.Stloc, vNumCh);

        il.Emit(OpCodes.Ldloc, vNumCh);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ble, done);
        il.Emit(OpCodes.Ldloc, vFftLen);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ble, done);

        il.Emit(OpCodes.Ldloc, vPtr);
        il.Emit(OpCodes.Ldc_I4_8);
        il.Emit(OpCodes.Call, readIntPtr);
        il.Emit(OpCodes.Stloc, vCh0);
        il.Emit(OpCodes.Ldloc, vCh0);
        il.Emit(OpCodes.Ldsfld, intPtrZero);
        il.Emit(OpCodes.Call, intPtrNotEq);
        il.Emit(OpCodes.Brfalse, done);

        // if (this.mFFTSpectrum == null || this.mFFTSpectrum.Length < fftLen) this.mFFTSpectrum = new float[fftLen];
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fSpec);
        il.Emit(OpCodes.Brfalse, allocSpec);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fSpec);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Ldloc, vFftLen);
        il.Emit(OpCodes.Bge, haveSpec);

        il.Append(allocSpec);
        il.Emit(OpCodes.Ldloc, vFftLen);
        il.Emit(OpCodes.Newarr, module.TypeSystem.Single);
        il.Emit(OpCodes.Stfld, fSpec);

        // count = min(fftLen, 512)
        il.Append(haveSpec);
        il.Emit(OpCodes.Stloc, vCount);
        il.Emit(OpCodes.Ldloc, vCount);
        il.Emit(OpCodes.Ldc_I4, 512);
        il.Emit(OpCodes.Ble, countOk1);
        il.Emit(OpCodes.Ldc_I4, 512);
        il.Emit(OpCodes.Stloc, vCount);

        // if (this.samples == null) return; if (this.samples.Length < count) count = this.samples.Length;
        il.Append(countOk1);
        il.Emit(OpCodes.Ldfld, fSamples);
        il.Emit(OpCodes.Brfalse, done);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fSamples);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Ldloc, vCount);
        il.Emit(OpCodes.Bge, countOk2);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fSamples);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Stloc, vCount);

        // Marshal.Copy(ch0, this.mFFTSpectrum, 0, count);
        il.Append(countOk2);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fSpec);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldloc, vCount);
        il.Emit(OpCodes.Call, marshalCopy);

        // for (int i = 0; i < count; i++) this.samples[i] = this.mFFTSpectrum[i] * 20f;
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, vIdx);
        il.Emit(OpCodes.Br, loopCond);

        il.Append(loopBody);
        il.Emit(OpCodes.Ldfld, fSamples);
        il.Emit(OpCodes.Ldloc, vIdx);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fSpec);
        il.Emit(OpCodes.Ldloc, vIdx);
        il.Emit(OpCodes.Ldelem_R4);
        il.Emit(OpCodes.Ldc_R4, 20f);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Stelem_R4);
        il.Emit(OpCodes.Ldloc, vIdx);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vIdx);

        il.Append(loopCond);
        il.Emit(OpCodes.Ldloc, vCount);
        il.Emit(OpCodes.Blt, loopBody);

        il.Append(done);
        changed.Add(m);
        log.Add(Tag + " fixed RadioManager::getFFT (no 2s stall, no flushCommands, zero-alloc Marshal.Copy)");
        return 1;
    }

    static int FixCreateDps(ModuleDefinition module, TypeDefinition rm, ISet<MethodDefinition> changed,
                            List<string> log, List<string> errors)
    {
        MethodDefinition m = rm.Methods.FirstOrDefault(x => x.Name == "CreateDPS" && x.HasBody);
        MethodDefinition getFft = rm.Methods.FirstOrDefault(x => x.Name == "getFFT" && x.HasBody);
        if (m == null || getFft == null) return 0;
        // Delegate CreateDPS() to getFFT() so nothing ever calls StudioSystem.flushCommands()
        m.Body = new MethodBody(m) { InitLocals = true };
        ILProcessor il = m.Body.GetILProcessor();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, getFft);
        il.Emit(OpCodes.Ret);
        changed.Add(m);
        log.Add(Tag + " forwarded RadioManager::CreateDPS -> getFFT (removed flushCommands)");
        return 1;
    }

    static int FixLinearToDecibel(ModuleDefinition module, TypeDefinition rm, ISet<MethodDefinition> changed,
                                  List<string> log, List<string> errors)
    {
        MethodDefinition m = rm.Methods.FirstOrDefault(x => x.Name == "LinearToDecibel" && x.HasBody);
        if (m == null) return 0;
        MethodReference mathfClamp = FindAnyMathfRef(module);
        if (mathfClamp == null) { errors.Add(Tag + ": could not find UnityEngine.Mathf reference"); return 0; }
        var log10 = new MethodReference("Log10", module.TypeSystem.Single, mathfClamp.DeclaringType) { HasThis = false };
        log10.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));

        m.Body = new MethodBody(m) { InitLocals = true };
        ILProcessor il = m.Body.GetILProcessor();
        Instruction nonZero = il.Create(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_R4, 0f);
        il.Emit(OpCodes.Bne_Un, nonZero);
        il.Emit(OpCodes.Ldc_R4, -144f);
        il.Emit(OpCodes.Ret);
        il.Append(nonZero);
        il.Emit(OpCodes.Call, log10);
        il.Emit(OpCodes.Ldc_R4, 20f);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Ret);
        changed.Add(m);
        log.Add(Tag + " repaired RadioManager::LinearToDecibel (Mathf.Log10)");
        return 1;
    }

    static int FixTransformBars(ModuleDefinition module, TypeDefinition rm, ISet<MethodDefinition> changed,
                                List<string> log, List<string> errors)
    {
        MethodDefinition m = rm.Methods.FirstOrDefault(x => x.Name == "TransformBars" && x.HasBody);
        MethodDefinition linToDb = rm.Methods.FirstOrDefault(x => x.Name == "LinearToDecibel" && x.HasBody);
        FieldDefinition fBars = rm.Fields.FirstOrDefault(f => f.Name == "bars");
        FieldDefinition fBarScale = rm.Fields.FirstOrDefault(f => f.Name == "barScale");
        FieldDefinition fLogScale = rm.Fields.FirstOrDefault(f => f.Name == "logScale");
        FieldDefinition fAud = rm.Fields.FirstOrDefault(f => f.Name == "totalAudability");
        if (m == null || linToDb == null || fBars == null || fBarScale == null || fLogScale == null || fAud == null)
            return 0;

        MethodReference clamp = FindCall(m, "System.Single UnityEngine.Mathf::Clamp(System.Single,System.Single,System.Single)");
        MethodReference vec3Ctor = FindCall(m, "System.Void UnityEngine.Vector3::.ctor(System.Single,System.Single,System.Single)");
        MethodReference setScale = FindCall(m, "System.Void UnityEngine.Transform::set_localScale(UnityEngine.Vector3)");
        if (clamp == null || vec3Ctor == null || setScale == null) return 0;

        // Clean loop calling repaired LinearToDecibel (zero BitConverter/Rewind allocations):
        // float audScale = Mathf.Clamp(totalAudability, 0.8f, 1f) + 0.2f;
        // for (int i = 0; i < bars.Length; i += 3) {
        //   int bi = i / 3;
        //   float b0 = bands[bi];
        //   SetBar(i, b0 * barScale);
        //   if (i < 21 && i + 2 < bars.Length && bi + 1 < bands.Length) {
        //     float b1 = bands[bi + 1];
        //     SetBar(i + 1, ((2f * b0 + b1) / 3f) * barScale);
        //     SetBar(i + 2, ((b0 + 2f * b1) / 3f) * barScale);
        //   }
        // }
        m.Body = new MethodBody(m) { InitLocals = true };
        var vAud = new VariableDefinition(module.TypeSystem.Single);
        var vI = new VariableDefinition(module.TypeSystem.Int32);
        var vBi = new VariableDefinition(module.TypeSystem.Int32);
        var vB0 = new VariableDefinition(module.TypeSystem.Single);
        var vB1 = new VariableDefinition(module.TypeSystem.Single);
        m.Body.Variables.Add(vAud);
        m.Body.Variables.Add(vI);
        m.Body.Variables.Add(vBi);
        m.Body.Variables.Add(vB0);
        m.Body.Variables.Add(vB1);

        ILProcessor il = m.Body.GetILProcessor();
        Instruction done = il.Create(OpCodes.Ret);
        Instruction loopBody = il.Create(OpCodes.Ldloc, vI);
        Instruction loopNext = il.Create(OpCodes.Ldloc, vI);
        Instruction loopCond = il.Create(OpCodes.Ldloc, vI);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fBars);
        il.Emit(OpCodes.Brfalse, done);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Brfalse, done);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fAud);
        il.Emit(OpCodes.Ldc_R4, 0.8f);
        il.Emit(OpCodes.Ldc_R4, 1f);
        il.Emit(OpCodes.Call, clamp);
        il.Emit(OpCodes.Ldc_R4, 0.2f);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vAud);

        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, vI);
        il.Emit(OpCodes.Br, loopCond);

        Action<int, Action> emitSetBar = (offset, pushLinear) =>
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fBars);
            il.Emit(OpCodes.Ldloc, vI);
            if (offset != 0) { il.Emit(OpCodes.Ldc_I4, offset); il.Emit(OpCodes.Add); }
            il.Emit(OpCodes.Ldelem_Ref);
            il.Emit(OpCodes.Ldc_R4, 1f);
            il.Emit(OpCodes.Ldarg_0);
            pushLinear();
            il.Emit(OpCodes.Call, linToDb);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fLogScale);
            il.Emit(OpCodes.Mul);
            il.Emit(OpCodes.Ldloc, vAud);
            il.Emit(OpCodes.Mul);
            il.Emit(OpCodes.Ldc_R4, 1f);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Ldc_R4, 1f);
            il.Emit(OpCodes.Ldc_R4, 24f);
            il.Emit(OpCodes.Call, clamp);
            il.Emit(OpCodes.Ldc_R4, 1f);
            il.Emit(OpCodes.Newobj, vec3Ctor);
            il.Emit(OpCodes.Callvirt, setScale);
        };

        il.Append(loopBody);
        il.Emit(OpCodes.Ldc_I4_3);
        il.Emit(OpCodes.Div);
        il.Emit(OpCodes.Stloc, vBi);
        il.Emit(OpCodes.Ldloc, vBi);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Bge, done);

        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloc, vBi);
        il.Emit(OpCodes.Ldelem_R4);
        il.Emit(OpCodes.Stloc, vB0);

        emitSetBar(0, () =>
        {
            il.Emit(OpCodes.Ldloc, vB0);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fBarScale);
            il.Emit(OpCodes.Mul);
        });

        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldc_I4_S, (sbyte)21);
        il.Emit(OpCodes.Bge, loopNext);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldc_I4_2);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fBars);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Bge, loopNext);
        il.Emit(OpCodes.Ldloc, vBi);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Bge, loopNext);

        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloc, vBi);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldelem_R4);
        il.Emit(OpCodes.Stloc, vB1);

        emitSetBar(1, () =>
        {
            il.Emit(OpCodes.Ldc_R4, 2f);
            il.Emit(OpCodes.Ldloc, vB0);
            il.Emit(OpCodes.Mul);
            il.Emit(OpCodes.Ldloc, vB1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Ldc_R4, 3f);
            il.Emit(OpCodes.Div);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fBarScale);
            il.Emit(OpCodes.Mul);
        });

        emitSetBar(2, () =>
        {
            il.Emit(OpCodes.Ldloc, vB0);
            il.Emit(OpCodes.Ldc_R4, 2f);
            il.Emit(OpCodes.Ldloc, vB1);
            il.Emit(OpCodes.Mul);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Ldc_R4, 3f);
            il.Emit(OpCodes.Div);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fBarScale);
            il.Emit(OpCodes.Mul);
        });

        il.Append(loopNext);
        il.Emit(OpCodes.Ldc_I4_3);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vI);

        il.Append(loopCond);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fBars);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Blt, loopBody);

        il.Append(done);
        changed.Add(m);
        log.Add(Tag + " repaired RadioManager::TransformBars (zero-alloc LinearToDecibel)");
        return 1;
    }

    static int CacheFrequencyText(ModuleDefinition module, string typeName, ISet<MethodDefinition> changed,
                                  List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType(typeName);
        if (td == null) return 0;
        MethodDefinition upd = td.Methods.FirstOrDefault(x => x.Name == "Update" && x.HasBody);
        FieldDefinition fRm = td.Fields.FirstOrDefault(f => f.Name == "radioManager");
        FieldDefinition fFreq = module.GetType("RadioManager").Fields.FirstOrDefault(f => f.Name == "_frequency");
        if (upd == null || fRm == null || fFreq == null) return 0;

        // Locate the first TMPro.TMP_Text::set_text(string) call near the start of Update()
        IList<Instruction> insns = upd.Body.Instructions;
        int setTextIdx = -1;
        for (int i = 0; i < Math.Min(30, insns.Count); i++)
        {
            var mr = insns[i].Operand as MethodReference;
            if (mr != null && mr.FullName == "System.Void TMPro.TMP_Text::set_text(System.String)")
            {
                setTextIdx = i;
                break;
            }
        }
        if (setTextIdx < 2) return 0;

        // Find start of statement: ldarg.0; ldfld frequencyText before setTextIdx
        int startIdx = -1;
        for (int i = setTextIdx - 1; i >= 0; i--)
        {
            var fr = insns[i].Operand as FieldReference;
            if (fr != null && fr.Name == "frequencyText" && i > 0 && insns[i - 1].OpCode == OpCodes.Ldarg_0)
            {
                startIdx = i - 1;
                break;
            }
        }
        if (startIdx < 0) return 0;

        // Add private float _cachedFrequency initialized to -1f (0f is default, -1f impossible for frequency >= 0)
        var cachedField = new FieldDefinition("_cachedFrequency", FieldAttributes.Private, module.TypeSystem.Single);
        td.Fields.Add(cachedField);
        MethodDefinition ctor = td.Methods.FirstOrDefault(x => x.IsConstructor && !x.IsStatic && x.HasBody);
        if (ctor != null)
        {
            Instruction ret = ctor.Body.Instructions.LastOrDefault(x => x.OpCode == OpCodes.Ret);
            if (ret != null)
            {
                Repairs.Cleanup.LongBranches(ctor.Body);
                ILProcessor cil = ctor.Body.GetILProcessor();
                cil.InsertBefore(ret, cil.Create(OpCodes.Ldarg_0));
                cil.InsertBefore(ret, cil.Create(OpCodes.Ldc_R4, -1f));
                cil.InsertBefore(ret, cil.Create(OpCodes.Stfld, cachedField));
                changed.Add(ctor);
            }
        }

        // Guard [startIdx .. setTextIdx] with:
        // if (this._cachedFrequency != this.radioManager._frequency) {
        //     this._cachedFrequency = this.radioManager._frequency;
        //     <original frequencyText.set_text(...)>
        // }
        Repairs.Cleanup.LongBranches(upd.Body);
        ILProcessor il = upd.Body.GetILProcessor();
        Instruction first = insns[startIdx];
        Instruction after = insns[setTextIdx].Next;
        if (after == null) return 0;

        Instruction guardStart = il.Create(OpCodes.Ldarg_0);
        // Redirect any branches targeting `first` to `guardStart`
        foreach (Instruction ins in upd.Body.Instructions)
            if (ins.Operand == first) ins.Operand = guardStart;

        il.InsertBefore(first, guardStart);
        il.InsertBefore(first, il.Create(OpCodes.Ldfld, cachedField));
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(first, il.Create(OpCodes.Ldfld, fRm));
        il.InsertBefore(first, il.Create(OpCodes.Ldfld, fFreq));
        il.InsertBefore(first, il.Create(OpCodes.Beq, after));
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(first, il.Create(OpCodes.Ldfld, fRm));
        il.InsertBefore(first, il.Create(OpCodes.Ldfld, fFreq));
        il.InsertBefore(first, il.Create(OpCodes.Stfld, cachedField));

        changed.Add(upd);
        log.Add(Tag + " cached frequency text formatting in " + typeName + "::Update");
        return 1;
    }

    static MethodReference FindCall(MethodDefinition m, string fullName)
    {
        foreach (Instruction ins in m.Body.Instructions)
        {
            var mr = ins.Operand as MethodReference;
            if (mr != null && mr.FullName == fullName) return mr;
        }
        return null;
    }

    static MethodReference FindAnyMathfRef(ModuleDefinition module)
    {
        foreach (TypeDefinition t in AssemblyRefs.AllTypes(module.Types))
            foreach (MethodDefinition m in t.Methods.Where(x => x.HasBody))
                foreach (Instruction ins in m.Body.Instructions)
                {
                    var mr = ins.Operand as MethodReference;
                    if (mr != null && mr.DeclaringType != null && mr.DeclaringType.FullName == "UnityEngine.Mathf")
                        return mr;
                }
        return null;
    }
}
