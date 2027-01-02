using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class MapSaveFixes
{
    const string Manager = "PersistentMinimapManager";
    const string DoorEnumerator = "System.Collections.Generic.List`1/Enumerator<MinimapDoor>";
    const string CompatAsm = "FmodCompat";
    const string CompatNs = "Signalis";
    const string StegCompatType = "SaveSteganography";

    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        var type = module.GetType(Manager);
        int count = 0;
        foreach (string name in new[] { "Save", "Entered" })
        {
            var method = type == null ? null : type.Methods.FirstOrDefault(m => m.Name == name && m.HasBody);
            string label = "MAPFIX " + Manager + "::" + name;
            bool repaired = method != null && (name == "Save" ? RepairSave(method) : RepairFloor(method));
            if (!repaired)
            {
                errors.Add(label + " unexpected recovered body");
                continue;
            }
            Repairs.Cleanup.RemoveNotes(method);
            string bad = Repairs.StackCheck.Check(method);
            if (bad != null) errors.Add(label + " " + bad);
            log.Add(label);
            count++;
        }

        count += RepairSaveSteganographyAndRefresh(module, log, errors);
        return count;
    }

    static bool Uses(Instruction i, string type, string name)
    {
        var member = i.Operand as MemberReference;
        return member != null && member.Name == name && member.DeclaringType != null &&
               member.DeclaringType.FullName == type;
    }

    static bool RepairFloor(MethodDefinition method)
    {
        // The object formatted for the floor label is written back to the same enum field.
        var code = method.Body.Instructions;
        var unbox = code.FirstOrDefault(i => i.OpCode == OpCodes.Unbox_Any);
        if (unbox == null || ((TypeReference)unbox.Operand).FullName != "System.Int32" ||
            unbox.Previous.OpCode != OpCodes.Ldloc_S || unbox.Next.OpCode != OpCodes.Stfld ||
            !Uses(unbox.Next, "PersistentMinimapFloor", "FloorID"))
            return false;
        var field = (FieldReference)unbox.Next.Operand;
        if (field.FieldType.FullName != Manager + "/floors" ||
            !code.Any(i => i.OpCode == OpCodes.Box && i.Previous.Operand == field &&
                      i.Operand == field.FieldType && i.Next.OpCode == OpCodes.Stloc_S &&
                      i.Next.Operand == unbox.Previous.Operand))
            return false;
        unbox.Operand = field.FieldType;
        return true;
    }

    static bool RepairSave(MethodDefinition method)
    {
        var body = method.Body;
        var code = body.Instructions;
        if (body.ExceptionHandlers.Count != 1) return false;
        var handler = body.ExceptionHandlers[0];
        var exits = code.SkipWhile(i => i != handler.TryStart).TakeWhile(i => i != handler.TryEnd)
            .Where(i => i.OpCode == OpCodes.Leave || i.OpCode == OpCodes.Leave_S).ToArray();
        var doors = code.FirstOrDefault(i => Uses(i, "PersistentMinimapRoom", "Doors"));
        var discovered = code.FirstOrDefault(i => Uses(i, "PersistentMinimapRoom", "discovered"));
        var roomId = code.FirstOrDefault(i => Uses(i, "PersistentMinimapRoom", "RoomID"));
        var floor = code.FirstOrDefault(i => Uses(i, "System.Int32", "ToString"));
        var writes = code.Where(i => Uses(i, "SProgress", "SetString")).ToArray();
        var dispose = code.FirstOrDefault(i => Uses(i, DoorEnumerator, "Dispose"));
        var spills = code.Where(i => i.OpCode == OpCodes.Conv_I8).ToArray();
        if (handler.HandlerType != ExceptionHandlerType.Catch || exits.Length != 1 ||
            doors == null || discovered == null || roomId == null || floor == null ||
            writes.Length != 2 || dispose == null || spills.Length != 5 ||
            !code.Any(i => Uses(i, "__Rewind", "Effect") &&
                           (i.Previous.Operand as string ?? "").StartsWith("__store4(")) ||
            !code.Any(i => Uses(i, "__Rewind", "Opaque") &&
                           (i.Previous.Operand as string ?? "").StartsWith("__load4("))) return false;

        var branch = discovered.Next.Next.Next;
        var skip = branch.Operand as Instruction;
        var text = handler.TryStart.Previous;
        var cursor = dispose.Previous.Operand as VariableDefinition;
        if (discovered.Next.OpCode != OpCodes.Ldc_I4_0 || discovered.Next.Next.OpCode != OpCodes.Ceq ||
            (branch.OpCode != OpCodes.Brtrue && branch.OpCode != OpCodes.Brtrue_S) || skip == null ||
            skip.Next.OpCode != OpCodes.Ldloc_S || skip.Next.Next.Operand != writes[0].Next.Next.Operand ||
            doors.Previous.OpCode != OpCodes.Ldloc_S || doors.Previous.Operand != discovered.Previous.Operand ||
            text.OpCode != OpCodes.Stloc_S || (text.Previous.Operand as string) != "" ||
            floor.Previous.OpCode != OpCodes.Ldloca_S || roomId.Previous.OpCode != OpCodes.Ldloc_S ||
            writes[0].Previous.OpCode != OpCodes.Ldloc_S || writes[0].Next.OpCode != OpCodes.Ldloc_S ||
            cursor == null || cursor != handler.TryStart.Next.Operand ||
            !Uses(handler.TryStart.Next.Next, DoorEnumerator, "MoveNext") ||
            spills.Any(i => i.Next.OpCode != OpCodes.Stloc_S || i.Next.Operand != spills[0].Next.Operand ||
                            (i.Previous.OpCode != OpCodes.Ldloc_S && i.Previous.OpCode != OpCodes.Ldstr)))
            return false;

        // The indexed frame stores are an inlined finally continuation. Keep the
        // original door loop, key construction and writes. On success use its
        // room and string locals directly and rejoin the common room increment.
        Repairs.Cleanup.LongBranches(body);
        exits[0].Operand = floor.Previous;
        roomId.Previous.Operand = doors.Previous.Operand;
        writes[0].Previous.Operand = text.Operand;
        writes[0].Next.OpCode = OpCodes.Br;
        writes[0].Next.Operand = skip;

        // Dispose on both normal and exceptional exits. The old catch copied
        // managed references into integer slots before an opaque rethrow.
        handler.HandlerType = ExceptionHandlerType.Finally;
        handler.CatchType = null;
        int start = code.IndexOf(handler.HandlerStart);
        Repairs.Edit.ReplaceRange(body, start, start + 2, new[] {
            Instruction.Create(OpCodes.Ldloca, cursor),
            Instruction.Create(OpCodes.Call, (MethodReference)dispose.Operand),
            Instruction.Create(OpCodes.Endfinally)
        }, method.FullName);
        handler.HandlerEnd = code[start + 3];
        foreach (var spill in spills)
            Repairs.Edit.ReplaceRange(body, code.IndexOf(spill.Previous), code.IndexOf(spill.Next),
                                      new Instruction[0], method.FullName);
        Repairs.Cleanup.RemoveUnreachable(method);
        return !code.Any(i => Repairs.Markers.IsMarkerCall(i) || Uses(i, "__Rewind", "Reference"));
    }

    static TypeReference MakeStegCompatRef(ModuleDefinition module)
    {
        AssemblyNameReference asmRef = module.AssemblyReferences.FirstOrDefault(
            r => string.Equals(r.Name, CompatAsm, StringComparison.OrdinalIgnoreCase));
        if (asmRef == null)
        {
            asmRef = new AssemblyNameReference(CompatAsm, new Version(0, 0, 0, 0));
            module.AssemblyReferences.Add(asmRef);
        }
        return new TypeReference(CompatNs, StegCompatType, module, asmRef);
    }

    static MethodReference MakeStegCall(ModuleDefinition module, string name, TypeReference ret, params TypeReference[] args)
    {
        var mr = new MethodReference(name, ret, MakeStegCompatRef(module)) { HasThis = false };
        for (int i = 0; i < args.Length; i++)
            mr.Parameters.Add(new ParameterDefinition(args[i]));
        return mr;
    }

    static MethodReference FindCall(MethodDefinition method, string declaringType, string methodName, int paramCount)
    {
        if (method == null || !method.HasBody) return null;
        foreach (Instruction ins in method.Body.Instructions)
        {
            var mr = ins.Operand as MethodReference;
            if (mr != null && mr.DeclaringType != null &&
                mr.DeclaringType.FullName == declaringType &&
                mr.Name == methodName &&
                mr.Parameters.Count == paramCount)
                return mr;
        }
        return null;
    }

    static Instruction CloneLoadLocal(Instruction src)
    {
        if (src == null) return null;
        if (src.OpCode == OpCodes.Ldloc_0 || src.OpCode == OpCodes.Ldloc_1 ||
            src.OpCode == OpCodes.Ldloc_2 || src.OpCode == OpCodes.Ldloc_3)
            return Instruction.Create(src.OpCode);
        if (src.OpCode == OpCodes.Ldloc || src.OpCode == OpCodes.Ldloc_S)
            return Instruction.Create(OpCodes.Ldloc, (VariableDefinition)src.Operand);
        return null;
    }

    static bool IsLoadLocal(Instruction ins)
    {
        if (ins == null) return false;
        return ins.OpCode == OpCodes.Ldloc_0 || ins.OpCode == OpCodes.Ldloc_1 ||
               ins.OpCode == OpCodes.Ldloc_2 || ins.OpCode == OpCodes.Ldloc_3 ||
               ins.OpCode == OpCodes.Ldloc_S || ins.OpCode == OpCodes.Ldloc;
    }

    static Instruction MakeLoadForStoreLocal(Instruction stIns)
    {
        if (stIns == null) return null;
        if (stIns.OpCode == OpCodes.Stloc_0) return Instruction.Create(OpCodes.Ldloc_0);
        if (stIns.OpCode == OpCodes.Stloc_1) return Instruction.Create(OpCodes.Ldloc_1);
        if (stIns.OpCode == OpCodes.Stloc_2) return Instruction.Create(OpCodes.Ldloc_2);
        if (stIns.OpCode == OpCodes.Stloc_3) return Instruction.Create(OpCodes.Ldloc_3);
        if (stIns.OpCode == OpCodes.Stloc_S || stIns.OpCode == OpCodes.Stloc)
            return Instruction.Create(OpCodes.Ldloc, (VariableDefinition)stIns.Operand);
        return null;
    }

    static void CheckMethod(MethodDefinition method, string label, List<string> errors)
    {
        string bad = Repairs.StackCheck.Check(method);
        if (bad != null) errors.Add(label + " " + bad);
    }

    static int RepairSaveSteganographyAndRefresh(ModuleDefinition module, List<string> log, List<string> errors)
    {
        int count = 0;

        // 1. Steganography.{Encode, Decode, WriteToDisk, ReadFromDisk}
        TypeDefinition steg = module.GetType("Steganography");
        if (steg == null)
        {
            errors.Add("SAVEFIX missing Steganography type");
            return 0;
        }

        MethodDefinition encodeM = steg.Methods.FirstOrDefault(
            m => m.Name == "Encode" && m.HasBody && m.Parameters.Count == 2);
        MethodDefinition decodeM = steg.Methods.FirstOrDefault(
            m => m.Name == "Decode" && m.HasBody && m.Parameters.Count == 2);
        MethodDefinition writeM = steg.Methods.FirstOrDefault(
            m => m.Name == "WriteToDisk" && m.HasBody && m.Parameters.Count == 2);
        MethodDefinition readM = steg.Methods.FirstOrDefault(
            m => m.Name == "ReadFromDisk" && m.HasBody && m.Parameters.Count == 2);

        if (encodeM == null || decodeM == null || writeM == null || readM == null)
        {
            errors.Add("SAVEFIX missing Steganography method(s)");
            return 0;
        }

        TypeReference tex2dRef = encodeM.Parameters[0].ParameterType;
        MethodReference encodeToPngRef = FindCall(writeM, "UnityEngine.ImageConversion", "EncodeToPNG", 1);
        MethodReference writeAllBytesRef = FindCall(writeM, "System.IO.File", "WriteAllBytes", 2);
        MethodReference fileExistsRef = FindCall(readM, "System.IO.File", "Exists", 1);
        MethodReference readAllBytesRef = FindCall(readM, "System.IO.File", "ReadAllBytes", 1);

        if (encodeToPngRef == null || writeAllBytesRef == null || fileExistsRef == null || readAllBytesRef == null)
        {
            errors.Add("SAVEFIX missing File/ImageConversion references in Steganography");
            return 0;
        }

        // 1a. Steganography.Encode(Texture2D, string) -> Signalis.SaveSteganography.Encode(Texture2D, string)
        {
            encodeM.Body = new MethodBody(encodeM) { InitLocals = true };
            ILProcessor il = encodeM.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, MakeStegCall(module, "Encode", tex2dRef, tex2dRef, module.TypeSystem.String));
            il.Emit(OpCodes.Ret);
            CheckMethod(encodeM, "SAVEFIX Steganography::Encode", errors);
            log.Add("SAVEFIX Steganography::Encode -> Color32 no-Apply fast path");
            count++;
        }

        // 1b. Steganography.Decode(Texture2D, Texture2D) -> Signalis.SaveSteganography.Decode(Texture2D, Texture2D)
        {
            decodeM.Body = new MethodBody(decodeM) { InitLocals = true };
            ILProcessor il = decodeM.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, MakeStegCall(module, "Decode", module.TypeSystem.String, tex2dRef, tex2dRef));
            il.Emit(OpCodes.Ret);
            CheckMethod(decodeM, "SAVEFIX Steganography::Decode", errors);
            log.Add("SAVEFIX Steganography::Decode -> Color32 cached-base fast path");
            count++;
        }

        // 1c. Steganography.WriteToDisk(Texture2D, string):
        //     Writes to path + ".tmp" via File.WriteAllBytes first, commits via atomic-safe rename
        //     (so existing cargo*.png is never truncated on disk-full/IO error), cleans up failed .tmp,
        //     and destroys the temporary Texture2D in finally.
        {
            writeM.Body = new MethodBody(writeM) { InitLocals = true };
            var vPng = new VariableDefinition(new ArrayType(module.TypeSystem.Byte));
            var vTmpPath = new VariableDefinition(module.TypeSystem.String);
            writeM.Body.Variables.Add(vPng);
            writeM.Body.Variables.Add(vTmpPath);
            ILProcessor il = writeM.Body.GetILProcessor();
            Instruction lblRet = il.Create(OpCodes.Ret);
            Instruction lblTryStart = il.Create(OpCodes.Ldarg_1);
            Instruction lblLeave = il.Create(OpCodes.Leave, lblRet);
            Instruction lblFinallyStart = il.Create(OpCodes.Ldloc, vTmpPath);
            Instruction lblEndFinally = il.Create(OpCodes.Endfinally);

            il.Emit(OpCodes.Call, MakeStegCall(module, "BeginWrite", module.TypeSystem.Void));
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Brfalse, lblRet);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, MakeStegCall(module, "MakeTempPath", module.TypeSystem.String, module.TypeSystem.String));
            il.Emit(OpCodes.Stloc, vTmpPath);

            il.Append(lblTryStart);
            il.Emit(OpCodes.Brfalse, lblLeave);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, encodeToPngRef);
            il.Emit(OpCodes.Stloc, vPng);
            il.Emit(OpCodes.Ldloc, vPng);
            il.Emit(OpCodes.Brfalse, lblLeave);
            il.Emit(OpCodes.Ldloc, vPng);
            il.Emit(OpCodes.Ldlen);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ble, lblLeave);
            il.Emit(OpCodes.Ldloc, vTmpPath);
            il.Emit(OpCodes.Ldloc, vPng);
            il.Emit(OpCodes.Call, writeAllBytesRef);
            il.Emit(OpCodes.Ldloc, vTmpPath);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, MakeStegCall(module, "CommitTempFile", module.TypeSystem.Void,
                module.TypeSystem.String, module.TypeSystem.String));
            il.Emit(OpCodes.Call, MakeStegCall(module, "MarkWriteSucceeded", module.TypeSystem.Void));
            il.Append(lblLeave);

            il.Append(lblFinallyStart);
            il.Emit(OpCodes.Call, MakeStegCall(module, "CleanupTempIfFailed", module.TypeSystem.Void, module.TypeSystem.String));
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, MakeStegCall(module, "DestroyIfEncodedTemp", module.TypeSystem.Void, tex2dRef));
            il.Append(lblEndFinally);

            il.Append(lblRet);

            var eh = new ExceptionHandler(ExceptionHandlerType.Finally)
            {
                TryStart = lblTryStart,
                TryEnd = lblFinallyStart,
                HandlerStart = lblFinallyStart,
                HandlerEnd = lblRet,
            };
            writeM.Body.ExceptionHandlers.Add(eh);
            CheckMethod(writeM, "SAVEFIX Steganography::WriteToDisk", errors);
            log.Add("SAVEFIX Steganography::WriteToDisk -> atomic temp-file write & destroys temp Texture2D in finally");
            count++;
        }

        // 1d. Steganography.ReadFromDisk(Texture2D, string):
        //     SaveSteganography.BeginRead();
        //     SaveSteganography.RecoverBackupIfMissing(path);
        //     if (!File.Exists(path)) return " ";
        //     return SaveSteganography.DecodePngBytes(baseImage, File.ReadAllBytes(path));
        {
            readM.Body = new MethodBody(readM) { InitLocals = true };
            ILProcessor il = readM.Body.GetILProcessor();
            Instruction lblExists = il.Create(OpCodes.Ldarg_0);
            var byteArrayType = new ArrayType(module.TypeSystem.Byte);

            il.Emit(OpCodes.Call, MakeStegCall(module, "BeginRead", module.TypeSystem.Void));
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, MakeStegCall(module, "RecoverBackupIfMissing", module.TypeSystem.Void, module.TypeSystem.String));
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, fileExistsRef);
            il.Emit(OpCodes.Brtrue, lblExists);
            il.Emit(OpCodes.Ldstr, " ");
            il.Emit(OpCodes.Ret);

            il.Append(lblExists);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, readAllBytesRef);
            il.Emit(OpCodes.Call, MakeStegCall(module, "DecodePngBytes", module.TypeSystem.String, tex2dRef, byteArrayType));
            il.Emit(OpCodes.Ret);

            CheckMethod(readM, "SAVEFIX Steganography::ReadFromDisk", errors);
            log.Add("SAVEFIX Steganography::ReadFromDisk -> eliminates 4x4/2x2 Texture2D leaks & tracks decode status");
            count++;
        }

        // 2. SaveGameScreenshotMaker.MakeScreenshot(): destroy temporary 100x56 Texture2D immediately in finally
        //    and guard null/empty EncodeToPNG (returns "NO IMAGE" instead of throwing ArgumentNullException).
        TypeDefinition shotMaker = module.GetType("SaveGameScreenshotMaker");
        MethodDefinition makeShot = shotMaker == null ? null :
            shotMaker.Methods.FirstOrDefault(m => m.Name == "MakeScreenshot" && m.HasBody && m.Parameters.Count == 0);
        if (makeShot != null)
        {
            var code = makeShot.Body.Instructions;
            Instruction enc = code.FirstOrDefault(i => Uses(i, "UnityEngine.ImageConversion", "EncodeToPNG"));
            if (enc != null && enc.Next != null && Uses(enc.Next, "System.Convert", "ToBase64String"))
            {
                Repairs.Cleanup.LongBranches(makeShot.Body);
                enc.OpCode = OpCodes.Call;
                enc.Operand = MakeStegCall(module, "EncodeScreenshotToBase64", module.TypeSystem.String, tex2dRef);
                enc.Next.OpCode = OpCodes.Nop;
                enc.Next.Operand = null;
                CheckMethod(makeShot, "SAVEFIX SaveGameScreenshotMaker::MakeScreenshot", errors);
                log.Add("SAVEFIX SaveGameScreenshotMaker::MakeScreenshot -> destroys 100x56 Texture2D in finally & guards null PNG");
                count++;
            }
            else
            {
                errors.Add("SAVEFIX SaveGameScreenshotMaker::MakeScreenshot unexpected tail");
            }
        }
        else
        {
            errors.Add("SAVEFIX missing SaveGameScreenshotMaker::MakeScreenshot");
        }

        // 3. SProgress + LoadGame.ForceSlotRefresh(Int32) single-slot cache & refresh (no full-disk Reintialize on save).
        count += RepairSProgressAndSlotRefresh(module, log, errors);
        return count;
    }

    static int RepairSProgressAndSlotRefresh(ModuleDefinition module, List<string> log, List<string> errors)
    {
        TypeDefinition sp = module.GetType("SProgress");
        TypeDefinition lg = module.GetType("LoadGame");
        TypeDefinition ps = module.GetType("PlayerState");
        TypeDefinition es = module.GetType("ElsterSettings");
        TypeDefinition slotType = module.GetType("ProgressSlot");
        if (sp == null || lg == null || ps == null || es == null || slotType == null)
        {
            errors.Add("SAVEFIX missing SProgress/LoadGame/PlayerState/ElsterSettings/ProgressSlot");
            return 0;
        }

        FieldDefinition spInitialised = sp.Fields.FirstOrDefault(f => f.IsStatic && f.Name == "initialised");
        FieldDefinition spSaveSlots = sp.Fields.FirstOrDefault(f => f.IsStatic && f.Name == "saveSlots");
        FieldDefinition spJason = sp.Fields.FirstOrDefault(f => f.IsStatic && f.Name == "JASON");
        FieldDefinition spFallback = sp.Fields.FirstOrDefault(f => f.IsStatic && f.Name == "fallback");
        FieldDefinition spStegFlag = sp.Fields.FirstOrDefault(f => f.IsStatic && f.Name == "steganography");
        FieldDefinition psSettings = ps.Fields.FirstOrDefault(f => f.IsStatic && f.Name == "settings");
        FieldDefinition esSaveSlots = es.Fields.FirstOrDefault(f => !f.IsStatic && f.Name == "saveSlots");
        FieldDefinition slotIdField = slotType.Fields.FirstOrDefault(f => !f.IsStatic && f.Name == "slotID");
        MethodDefinition slotCtor = slotType.Methods.FirstOrDefault(
            m => m.IsConstructor && !m.IsStatic && m.Parameters.Count == 0);

        MethodDefinition spInit = sp.Methods.FirstOrDefault(m => m.Name == "Init" && m.HasBody && m.Parameters.Count == 0);
        MethodDefinition spReinit = sp.Methods.FirstOrDefault(m => m.Name == "Reintialize" && m.HasBody && m.Parameters.Count == 0);
        MethodDefinition spSave = sp.Methods.FirstOrDefault(
            m => m.Name == "Save" && m.HasBody && m.Parameters.Count == 1 &&
                 m.Parameters[0].ParameterType.MetadataType == MetadataType.Int32);
        MethodDefinition spSaveProgressToSlot = sp.Methods.FirstOrDefault(
            m => m.Name == "SaveProgressToSlot" && m.HasBody && m.Parameters.Count == 1);
        MethodDefinition spSaveSlotToFile = sp.Methods.FirstOrDefault(
            m => m.Name == "SaveSlotToFile" && m.HasBody && m.Parameters.Count == 1);
        MethodDefinition spDeleteSlot = sp.Methods.FirstOrDefault(
            m => m.Name == "DeleteSlot" && m.HasBody && m.Parameters.Count == 1);
        MethodDefinition spLoad = sp.Methods.FirstOrDefault(
            m => m.Name == "Load" && m.HasBody && m.Parameters.Count == 1 &&
                 m.Parameters[0].ParameterType.MetadataType == MetadataType.Int32);
        MethodDefinition spGetProfilePath = sp.Methods.FirstOrDefault(
            m => m.Name == "GetProfileFilePath" && m.Parameters.Count == 1);
        MethodDefinition spLoadFiles = sp.Methods.FirstOrDefault(
            m => m.Name == "LoadSavedDataFiles" && m.HasBody && m.Parameters.Count == 0);
        MethodDefinition spLoadFile = sp.Methods.FirstOrDefault(
            m => m.Name == "LoadSavedDataFile" && m.Parameters.Count == 2);
        MethodDefinition lgForceOne = lg.Methods.FirstOrDefault(
            m => m.Name == "ForceSlotRefresh" && m.HasBody && m.Parameters.Count == 1 &&
                 m.Parameters[0].ParameterType.MetadataType == MetadataType.Int32);

        if (spInitialised == null || spSaveSlots == null || spJason == null || spFallback == null ||
            spStegFlag == null || psSettings == null || esSaveSlots == null || slotIdField == null ||
            slotCtor == null || spInit == null || spReinit == null || spSaveProgressToSlot == null ||
            spSaveSlotToFile == null || spLoad == null || spGetProfilePath == null || spLoadFiles == null ||
            spLoadFile == null || lgForceOne == null)
        {
            errors.Add("SAVEFIX missing required SProgress/LoadGame members");
            return 0;
        }

        // Reuse exact GenericInstanceType List<T> MethodReferences already present in SProgress.
        string strListName = esSaveSlots.FieldType.FullName;
        string slotListName = spSaveSlots.FieldType.FullName;
        MethodReference strListSetItem = FindCall(spLoadFile, strListName, "set_Item", 2);
        MethodReference strListGetCount = FindCall(spLoad, strListName, "get_Count", 0)
            ?? FindCall(spSaveSlotToFile, strListName, "get_Count", 0);
        if (strListGetCount == null)
        {
            strListGetCount = new MethodReference("get_Count", module.TypeSystem.Int32, esSaveSlots.FieldType)
            {
                HasThis = true,
            };
        }
        MethodReference slotListGetCount = FindCall(spLoad, slotListName, "get_Count", 0);
        MethodReference slotListGetItem = FindCall(spLoad, slotListName, "get_Item", 1);
        MethodReference slotListSetItem = FindCall(spSaveProgressToSlot, slotListName, "set_Item", 2);
        MethodReference slotListAdd = FindCall(spLoadFiles, slotListName, "Add", 1)
            ?? FindCall(spInit, slotListName, "Add", 1);
        MethodReference slotListClear = FindCall(spLoadFiles, slotListName, "Clear", 0);
        MethodReference slotListCtor = FindCall(spInit, slotListName, ".ctor", 0);
        if (slotListCtor == null)
        {
            slotListCtor = new MethodReference(".ctor", module.TypeSystem.Void, spSaveSlots.FieldType)
            {
                HasThis = true,
            };
        }
        if (slotListClear == null)
        {
            slotListClear = new MethodReference("Clear", module.TypeSystem.Void, spSaveSlots.FieldType)
            {
                HasThis = true,
            };
        }

        if (strListSetItem == null || slotListGetCount == null || slotListGetItem == null ||
            slotListSetItem == null || slotListAdd == null)
        {
            errors.Add("SAVEFIX missing List<T> MethodReferences in SProgress");
            return 0;
        }

        int count = 0;

        // 3a. Inject SProgress::__EnsureSlotCapacity(int slotID):
        //     Pads SProgress.saveSlots up to index slotID with empty placeholder slots (slotID = -2)
        //     so direct slotID-indexed writes (SaveProgressToSlot / DeleteSlot / __RefreshSlot) never
        //     overwrite unrelated slots or throw ArgumentOutOfRangeException.
        MethodDefinition ensureCapM = sp.Methods.FirstOrDefault(m => m.Name == "__EnsureSlotCapacity");
        if (ensureCapM == null)
        {
            ensureCapM = new MethodDefinition(
                "__EnsureSlotCapacity",
                MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig,
                module.TypeSystem.Void);
            ensureCapM.Parameters.Add(new ParameterDefinition("slotID", ParameterAttributes.None, module.TypeSystem.Int32));
            ensureCapM.Body = new MethodBody(ensureCapM) { InitLocals = true };
            var vEmpty = new VariableDefinition(slotType);
            ensureCapM.Body.Variables.Add(vEmpty);

            ILProcessor il = ensureCapM.Body.GetILProcessor();
            Instruction lblRet = il.Create(OpCodes.Ret);
            Instruction lblLoopCond = il.Create(OpCodes.Ldsfld, spSaveSlots);
            Instruction lblLoopBody = il.Create(OpCodes.Newobj, slotCtor);

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Blt, lblRet);

            il.Emit(OpCodes.Ldsfld, spSaveSlots);
            il.Emit(OpCodes.Brtrue, lblLoopCond);
            il.Emit(OpCodes.Newobj, slotListCtor);
            il.Emit(OpCodes.Stsfld, spSaveSlots);
            il.Emit(OpCodes.Br, lblLoopCond);

            il.Append(lblLoopBody);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4_S, (sbyte)-2);
            il.Emit(OpCodes.Stfld, slotIdField);
            il.Emit(OpCodes.Stloc, vEmpty);
            il.Emit(OpCodes.Ldsfld, spSaveSlots);
            il.Emit(OpCodes.Ldloc, vEmpty);
            il.Emit(OpCodes.Callvirt, slotListAdd);

            il.Append(lblLoopCond);
            il.Emit(OpCodes.Callvirt, slotListGetCount);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ble, lblLoopBody);

            il.Append(lblRet);

            sp.Methods.Add(ensureCapM);
            CheckMethod(ensureCapM, "SAVEFIX SProgress::__EnsureSlotCapacity", errors);
            count++;
        }

        // 3b. Inject SProgress::__NormalizeSaveSlots():
        //     Re-indexes SProgress.saveSlots so slot s always lives at list index s (with -2 gaps).
        //     Prevents sparse disk loads ([0, 3]) from colliding with SaveProgressToSlot(1) or DeleteSlot(3).
        MethodDefinition normalizeM = sp.Methods.FirstOrDefault(m => m.Name == "__NormalizeSaveSlots");
        if (normalizeM == null)
        {
            normalizeM = new MethodDefinition(
                "__NormalizeSaveSlots",
                MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig,
                module.TypeSystem.Void);
            normalizeM.Body = new MethodBody(normalizeM) { InitLocals = true };
            var vMax = new VariableDefinition(module.TypeSystem.Int32);
            var vI = new VariableDefinition(module.TypeSystem.Int32);
            var vSlot = new VariableDefinition(slotType);
            var vNorm = new VariableDefinition(spSaveSlots.FieldType);
            var vSid = new VariableDefinition(module.TypeSystem.Int32);
            normalizeM.Body.Variables.Add(vMax);
            normalizeM.Body.Variables.Add(vI);
            normalizeM.Body.Variables.Add(vSlot);
            normalizeM.Body.Variables.Add(vNorm);
            normalizeM.Body.Variables.Add(vSid);

            ILProcessor il = normalizeM.Body.GetILProcessor();
            Instruction lblRet = il.Create(OpCodes.Ret);

            // if (SProgress.saveSlots == null) return;
            il.Emit(OpCodes.Ldsfld, spSaveSlots);
            il.Emit(OpCodes.Brfalse, lblRet);

            // vMax = -1; for (vI = 0; vI < saveSlots.Count; vI++) { s = saveSlots[vI]; if (s != null && s.slotID > vMax) vMax = s.slotID; }
            il.Emit(OpCodes.Ldc_I4_M1);
            il.Emit(OpCodes.Stloc, vMax);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, vI);

            Instruction lblMaxCond = il.Create(OpCodes.Ldloc, vI);
            Instruction lblMaxBody = il.Create(OpCodes.Ldsfld, spSaveSlots);
            Instruction lblMaxNext = il.Create(OpCodes.Ldloc, vI);
            il.Emit(OpCodes.Br, lblMaxCond);

            il.Append(lblMaxBody);
            il.Emit(OpCodes.Ldloc, vI);
            il.Emit(OpCodes.Callvirt, slotListGetItem);
            il.Emit(OpCodes.Stloc, vSlot);
            il.Emit(OpCodes.Ldloc, vSlot);
            il.Emit(OpCodes.Brfalse, lblMaxNext);
            il.Emit(OpCodes.Ldloc, vSlot);
            il.Emit(OpCodes.Ldfld, slotIdField);
            il.Emit(OpCodes.Stloc, vSid);
            il.Emit(OpCodes.Ldloc, vSid);
            il.Emit(OpCodes.Ldloc, vMax);
            il.Emit(OpCodes.Ble, lblMaxNext);
            il.Emit(OpCodes.Ldloc, vSid);
            il.Emit(OpCodes.Stloc, vMax);

            il.Append(lblMaxNext);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, vI);

            il.Append(lblMaxCond);
            il.Emit(OpCodes.Ldsfld, spSaveSlots);
            il.Emit(OpCodes.Callvirt, slotListGetCount);
            il.Emit(OpCodes.Blt, lblMaxBody);

            // if (vMax < 0) { SProgress.saveSlots.Clear(); return; }
            Instruction lblAlloc = il.Create(OpCodes.Newobj, slotListCtor);
            il.Emit(OpCodes.Ldloc, vMax);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Bge, lblAlloc);
            il.Emit(OpCodes.Ldsfld, spSaveSlots);
            il.Emit(OpCodes.Callvirt, slotListClear);
            il.Emit(OpCodes.Ret);

            // vNorm = new List<ProgressSlot>(); for (vI = 0; vI <= vMax; vI++) norm.Add(new ProgressSlot { slotID = -2 });
            il.Append(lblAlloc);
            il.Emit(OpCodes.Stloc, vNorm);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, vI);

            Instruction lblFillCond = il.Create(OpCodes.Ldloc, vI);
            Instruction lblFillBody = il.Create(OpCodes.Newobj, slotCtor);
            il.Emit(OpCodes.Br, lblFillCond);

            il.Append(lblFillBody);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4_S, (sbyte)-2);
            il.Emit(OpCodes.Stfld, slotIdField);
            il.Emit(OpCodes.Stloc, vSlot);
            il.Emit(OpCodes.Ldloc, vNorm);
            il.Emit(OpCodes.Ldloc, vSlot);
            il.Emit(OpCodes.Callvirt, slotListAdd);
            il.Emit(OpCodes.Ldloc, vI);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, vI);

            il.Append(lblFillCond);
            il.Emit(OpCodes.Ldloc, vMax);
            il.Emit(OpCodes.Ble, lblFillBody);

            // for (vI = 0; vI < saveSlots.Count; vI++) { s = saveSlots[vI]; if (s != null && s.slotID >= 0 && s.slotID <= vMax) norm[s.slotID] = s; }
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, vI);
            Instruction lblCopyCond = il.Create(OpCodes.Ldloc, vI);
            Instruction lblCopyBody = il.Create(OpCodes.Ldsfld, spSaveSlots);
            Instruction lblCopyNext = il.Create(OpCodes.Ldloc, vI);
            il.Emit(OpCodes.Br, lblCopyCond);

            il.Append(lblCopyBody);
            il.Emit(OpCodes.Ldloc, vI);
            il.Emit(OpCodes.Callvirt, slotListGetItem);
            il.Emit(OpCodes.Stloc, vSlot);
            il.Emit(OpCodes.Ldloc, vSlot);
            il.Emit(OpCodes.Brfalse, lblCopyNext);
            il.Emit(OpCodes.Ldloc, vSlot);
            il.Emit(OpCodes.Ldfld, slotIdField);
            il.Emit(OpCodes.Stloc, vSid);
            il.Emit(OpCodes.Ldloc, vSid);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Blt, lblCopyNext);
            il.Emit(OpCodes.Ldloc, vSid);
            il.Emit(OpCodes.Ldloc, vMax);
            il.Emit(OpCodes.Bgt, lblCopyNext);
            il.Emit(OpCodes.Ldloc, vNorm);
            il.Emit(OpCodes.Ldloc, vSid);
            il.Emit(OpCodes.Ldloc, vSlot);
            il.Emit(OpCodes.Callvirt, slotListSetItem);

            il.Append(lblCopyNext);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, vI);

            il.Append(lblCopyCond);
            il.Emit(OpCodes.Ldsfld, spSaveSlots);
            il.Emit(OpCodes.Callvirt, slotListGetCount);
            il.Emit(OpCodes.Blt, lblCopyBody);

            // SProgress.saveSlots = vNorm;
            il.Emit(OpCodes.Ldloc, vNorm);
            il.Emit(OpCodes.Stsfld, spSaveSlots);
            il.Append(lblRet);

            sp.Methods.Add(normalizeM);
            CheckMethod(normalizeM, "SAVEFIX SProgress::__NormalizeSaveSlots", errors);
            count++;
        }

        // Hook SProgress::LoadSavedDataFile(string path, int slotID) at entry to recover an
        // orphaned .bak file before File.Exists(path) runs.
        {
            Repairs.Cleanup.LongBranches(spLoadFile.Body);
            ILProcessor il = spLoadFile.Body.GetILProcessor();
            Instruction first = spLoadFile.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Call, MakeStegCall(
                module, "RecoverBackupIfMissing", module.TypeSystem.Void, module.TypeSystem.String)));
            CheckMethod(spLoadFile, "SAVEFIX SProgress::LoadSavedDataFile", errors);
            log.Add("SAVEFIX SProgress::LoadSavedDataFile -> recovers .bak before File.Exists");
            count++;
        }

        // Hook SProgress::LoadSavedDataFiles():
        //   - before DirectoryGetFiles(dir), recover any orphaned *.bak from an interrupted commit
        //   - before every Ret, normalize sparse disk slots by slotID
        {
            Repairs.Cleanup.LongBranches(spLoadFiles.Body);
            ILProcessor il = spLoadFiles.Body.GetILProcessor();
            Instruction getFilesCall = spLoadFiles.Body.Instructions.FirstOrDefault(i =>
            {
                if (i.OpCode != OpCodes.Callvirt && i.OpCode != OpCodes.Call) return false;
                var mr = i.Operand as MethodReference;
                return mr != null && mr.Name == "DirectoryGetFiles" && mr.Parameters.Count == 1;
            });
            if (getFilesCall != null)
            {
                il.InsertBefore(getFilesCall, il.Create(OpCodes.Dup));
                il.InsertBefore(getFilesCall, il.Create(OpCodes.Call, MakeStegCall(
                    module, "RecoverBackupsInDirectory", module.TypeSystem.Void, module.TypeSystem.String)));
            }
            Instruction[] rets = spLoadFiles.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToArray();
            for (int ri = 0; ri < rets.Length; ri++)
                il.InsertBefore(rets[ri], il.Create(OpCodes.Call, normalizeM));
            CheckMethod(spLoadFiles, "SAVEFIX SProgress::LoadSavedDataFiles", errors);
            log.Add("SAVEFIX SProgress::LoadSavedDataFiles -> recovers .bak files and normalizes saveSlots by slotID");
            count++;
        }

        // Hook SProgress::Save(int) right after SProgress::Init() and SProgress::SaveProgressToSlot(int) at entry
        // so slot growth always pads gap entries with slotID = -2 instead of 0.
        if (spSave != null)
        {
            Instruction initCall = spSave.Body.Instructions.FirstOrDefault(i => Uses(i, "SProgress", "Init"));
            if (initCall != null && initCall.Next != null)
            {
                Repairs.Cleanup.LongBranches(spSave.Body);
                ILProcessor il = spSave.Body.GetILProcessor();
                Instruction afterInit = initCall.Next;
                il.InsertBefore(afterInit, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(afterInit, il.Create(OpCodes.Call, ensureCapM));
                CheckMethod(spSave, "SAVEFIX SProgress::Save", errors);
                count++;
            }
        }
        // Inject SProgress::__SnapshotSlot(int) and SProgress::__RestoreSlotIfUncommitted(int, ProgressSlot)
        // so SaveProgressToSlot rolls back SProgress.saveSlots[slot] on ANY failed/thrown disk write.
        MethodDefinition snapSlotM = sp.Methods.FirstOrDefault(m => m.Name == "__SnapshotSlot");
        if (snapSlotM == null)
        {
            snapSlotM = new MethodDefinition(
                "__SnapshotSlot",
                MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig,
                slotType);
            snapSlotM.Parameters.Add(new ParameterDefinition("slotID", ParameterAttributes.None, module.TypeSystem.Int32));
            snapSlotM.Body = new MethodBody(snapSlotM) { InitLocals = true };
            ILProcessor il = snapSlotM.Body.GetILProcessor();
            Instruction lblNull = il.Create(OpCodes.Ldnull);

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, ensureCapM);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Blt, lblNull);
            il.Emit(OpCodes.Ldsfld, spSaveSlots);
            il.Emit(OpCodes.Brfalse, lblNull);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldsfld, spSaveSlots);
            il.Emit(OpCodes.Callvirt, slotListGetCount);
            il.Emit(OpCodes.Bge, lblNull);
            il.Emit(OpCodes.Ldsfld, spSaveSlots);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Callvirt, slotListGetItem);
            il.Emit(OpCodes.Ret);

            il.Append(lblNull);
            il.Emit(OpCodes.Ret);

            sp.Methods.Add(snapSlotM);
            CheckMethod(snapSlotM, "SAVEFIX SProgress::__SnapshotSlot", errors);
            count++;
        }

        MethodDefinition restoreSlotM = sp.Methods.FirstOrDefault(m => m.Name == "__RestoreSlotIfUncommitted");
        if (restoreSlotM == null)
        {
            restoreSlotM = new MethodDefinition(
                "__RestoreSlotIfUncommitted",
                MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig,
                module.TypeSystem.Void);
            restoreSlotM.Parameters.Add(new ParameterDefinition("slotID", ParameterAttributes.None, module.TypeSystem.Int32));
            restoreSlotM.Parameters.Add(new ParameterDefinition("prevSlot", ParameterAttributes.None, slotType));
            restoreSlotM.Body = new MethodBody(restoreSlotM) { InitLocals = true };
            ILProcessor il = restoreSlotM.Body.GetILProcessor();
            Instruction lblRet = il.Create(OpCodes.Ret);

            // If fallback || !steganography || SaveSteganography.IsSlotFresh(slotID) -> keep committed slot.
            il.Emit(OpCodes.Ldsfld, spFallback);
            il.Emit(OpCodes.Brtrue, lblRet);
            il.Emit(OpCodes.Ldsfld, spStegFlag);
            il.Emit(OpCodes.Brfalse, lblRet);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, MakeStegCall(module, "IsSlotFresh", module.TypeSystem.Boolean, module.TypeSystem.Int32));
            il.Emit(OpCodes.Brtrue, lblRet);

            // Write failed or threw: restore previous ProgressSlot into SProgress.saveSlots[slotID].
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Blt, lblRet);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Brfalse, lblRet);
            il.Emit(OpCodes.Ldsfld, spSaveSlots);
            il.Emit(OpCodes.Brfalse, lblRet);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldsfld, spSaveSlots);
            il.Emit(OpCodes.Callvirt, slotListGetCount);
            il.Emit(OpCodes.Bge, lblRet);
            il.Emit(OpCodes.Ldsfld, spSaveSlots);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Callvirt, slotListSetItem);

            il.Append(lblRet);

            sp.Methods.Add(restoreSlotM);
            CheckMethod(restoreSlotM, "SAVEFIX SProgress::__RestoreSlotIfUncommitted", errors);
            count++;
        }

        // Wrap SProgress::SaveProgressToSlot(int) with snapshot + try/finally rollback on failed write.
        {
            Repairs.Cleanup.LongBranches(spSaveProgressToSlot.Body);
            var vPrev = new VariableDefinition(slotType);
            spSaveProgressToSlot.Body.Variables.Add(vPrev);
            ILProcessor il = spSaveProgressToSlot.Body.GetILProcessor();

            Instruction origFirst = spSaveProgressToSlot.Body.Instructions[0];
            Instruction lblEndRet = il.Create(OpCodes.Ret);

            // Convert every existing Ret inside the try region into Leave lblEndRet.
            Instruction[] origRets = spSaveProgressToSlot.Body.Instructions
                .Where(i => i.OpCode == OpCodes.Ret).ToArray();
            for (int ri = 0; ri < origRets.Length; ri++)
            {
                origRets[ri].OpCode = OpCodes.Leave;
                origRets[ri].Operand = lblEndRet;
            }

            // Prologue before try: vPrev = SProgress.__SnapshotSlot(slotID);
            il.InsertBefore(origFirst, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(origFirst, il.Create(OpCodes.Call, snapSlotM));
            il.InsertBefore(origFirst, il.Create(OpCodes.Stloc, vPrev));

            // Finally handler after try: SProgress.__RestoreSlotIfUncommitted(slotID, vPrev);
            Instruction lblFinallyStart = il.Create(OpCodes.Ldarg_0);
            il.Append(lblFinallyStart);
            il.Append(il.Create(OpCodes.Ldloc, vPrev));
            il.Append(il.Create(OpCodes.Call, restoreSlotM));
            il.Append(il.Create(OpCodes.Endfinally));
            il.Append(lblEndRet);

            spSaveProgressToSlot.Body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
            {
                TryStart = origFirst,
                TryEnd = lblFinallyStart,
                HandlerStart = lblFinallyStart,
                HandlerEnd = lblEndRet,
            });
            CheckMethod(spSaveProgressToSlot, "SAVEFIX SProgress::SaveProgressToSlot", errors);
            log.Add("SAVEFIX SProgress::SaveProgressToSlot -> snapshots & rolls back slot on failed write");
            count++;
        }

        // 3c. Inject SProgress::__CommitSavedSlotJson(int slotID, string json):
        //     Updates PlayerState.settings.saveSlots[slotID] and marks the slot fresh ONLY if
        //     Steganography.WriteToDisk actually succeeded; otherwise preserves prior data & clears freshness.
        MethodDefinition commitJsonM = sp.Methods.FirstOrDefault(m => m.Name == "__CommitSavedSlotJson");
        if (commitJsonM == null)
        {
            commitJsonM = new MethodDefinition(
                "__CommitSavedSlotJson",
                MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig,
                module.TypeSystem.Void);
            commitJsonM.Parameters.Add(new ParameterDefinition("slotID", ParameterAttributes.None, module.TypeSystem.Int32));
            commitJsonM.Parameters.Add(new ParameterDefinition("json", ParameterAttributes.None, module.TypeSystem.String));
            commitJsonM.Body = new MethodBody(commitJsonM) { InitLocals = true };
            var vList = new VariableDefinition(esSaveSlots.FieldType);
            commitJsonM.Body.Variables.Add(vList);

            ILProcessor il = commitJsonM.Body.GetILProcessor();
            Instruction lblFailed = il.Create(OpCodes.Ldarg_0);
            Instruction lblMark = il.Create(OpCodes.Ldarg_0);

            // if (!SaveSteganography.ConsumeLastWriteSucceeded()) { SaveSteganography.ClearSlotFresh(slotID); return; }
            il.Emit(OpCodes.Call, MakeStegCall(module, "ConsumeLastWriteSucceeded", module.TypeSystem.Boolean));
            il.Emit(OpCodes.Brfalse, lblFailed);

            // if (!SProgress.JASON || slotID < 0 || PlayerState.settings == null) goto lblMark;
            il.Emit(OpCodes.Ldsfld, spJason);
            il.Emit(OpCodes.Brfalse, lblMark);

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Blt, lblMark);

            il.Emit(OpCodes.Ldsfld, psSettings);
            il.Emit(OpCodes.Brfalse, lblMark);

            // vList = PlayerState.settings.saveSlots;
            // if (vList == null || slotID >= vList.Count) goto lblMark;
            il.Emit(OpCodes.Ldsfld, psSettings);
            il.Emit(OpCodes.Ldfld, esSaveSlots);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc, vList);
            il.Emit(OpCodes.Brfalse, lblMark);

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, vList);
            il.Emit(OpCodes.Callvirt, strListGetCount);
            il.Emit(OpCodes.Bge, lblMark);

            // vList[slotID] = json;
            il.Emit(OpCodes.Ldloc, vList);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Callvirt, strListSetItem);

            // lblMark: SaveSteganography.MarkSlotFresh(slotID); return;
            il.Append(lblMark);
            il.Emit(OpCodes.Call, MakeStegCall(module, "MarkSlotFresh", module.TypeSystem.Void, module.TypeSystem.Int32));
            il.Emit(OpCodes.Ret);

            // lblFailed: SaveSteganography.ClearSlotFresh(slotID); return;
            il.Append(lblFailed);
            il.Emit(OpCodes.Call, MakeStegCall(module, "ClearSlotFresh", module.TypeSystem.Void, module.TypeSystem.Int32));
            il.Emit(OpCodes.Ret);

            sp.Methods.Add(commitJsonM);
            CheckMethod(commitJsonM, "SAVEFIX SProgress::__CommitSavedSlotJson", errors);
            count++;
        }

        // 3d. Hook SProgress::SaveSlotToFile(int):
        //     - At entry: ClearSlotFresh(slotID) so any thrown write exception leaves the slot stale.
        //     - Right after Steganography.WriteToDisk: call __CommitSavedSlotJson(slotID, json).
        //     Adds zero branches to SaveSlotToFile so SaveDialogueFixes and test_save_paths remain intact.
        {
            Instruction encodeCall = spSaveSlotToFile.Body.Instructions.FirstOrDefault(
                i => Uses(i, "Steganography", "Encode"));
            Instruction writeCall = spSaveSlotToFile.Body.Instructions.FirstOrDefault(
                i => Uses(i, "Steganography", "WriteToDisk"));
            Instruction loadJson = encodeCall == null ? null : CloneLoadLocal(encodeCall.Previous);
            if (loadJson != null && writeCall != null && writeCall.Next != null)
            {
                Repairs.Cleanup.LongBranches(spSaveSlotToFile.Body);
                ILProcessor il = spSaveSlotToFile.Body.GetILProcessor();
                Instruction first = spSaveSlotToFile.Body.Instructions[0];
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(first, il.Create(OpCodes.Call,
                    MakeStegCall(module, "ClearSlotFresh", module.TypeSystem.Void, module.TypeSystem.Int32)));

                Instruction afterWrite = writeCall.Next;
                il.InsertBefore(afterWrite, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(afterWrite, loadJson);
                il.InsertBefore(afterWrite, il.Create(OpCodes.Call, commitJsonM));
                log.Add("SAVEFIX SProgress::SaveSlotToFile -> commits JSON cache only after verified WriteToDisk");
                count++;
            }
            else
            {
                errors.Add("SAVEFIX SProgress::SaveSlotToFile unexpected Encode/WriteToDisk sequence");
            }
        }

        // 3e. Hook SProgress::Reintialize() to invalidate fresh-slot cache.
        {
            Repairs.Cleanup.LongBranches(spReinit.Body);
            ILProcessor il = spReinit.Body.GetILProcessor();
            Instruction first = spReinit.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Call,
                MakeStegCall(module, "InvalidateFreshSlots", module.TypeSystem.Void)));
            CheckMethod(spReinit, "SAVEFIX SProgress::Reintialize", errors);
            count++;
        }

        // 3f. Inject SProgress::__OnDeleteSlot(int slotID) and hook SProgress::DeleteSlot(int)
        //     right after SProgress::Init() (zero branches added to DeleteSlot so SaveDialogueFixes stays intact).
        if (spDeleteSlot != null)
        {
            MethodDefinition onDeleteM = sp.Methods.FirstOrDefault(m => m.Name == "__OnDeleteSlot");
            if (onDeleteM == null)
            {
                onDeleteM = new MethodDefinition(
                    "__OnDeleteSlot",
                    MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig,
                    module.TypeSystem.Void);
                onDeleteM.Parameters.Add(new ParameterDefinition("slotID", ParameterAttributes.None, module.TypeSystem.Int32));
                onDeleteM.Body = new MethodBody(onDeleteM) { InitLocals = true };
                var vStrList = new VariableDefinition(esSaveSlots.FieldType);
                onDeleteM.Body.Variables.Add(vStrList);

                ILProcessor il = onDeleteM.Body.GetILProcessor();
                Instruction lblRet = il.Create(OpCodes.Ret);

                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, MakeStegCall(module, "ClearSlotFresh", module.TypeSystem.Void, module.TypeSystem.Int32));
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, ensureCapM);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Blt, lblRet);
                il.Emit(OpCodes.Ldsfld, psSettings);
                il.Emit(OpCodes.Brfalse, lblRet);
                il.Emit(OpCodes.Ldsfld, psSettings);
                il.Emit(OpCodes.Ldfld, esSaveSlots);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Stloc, vStrList);
                il.Emit(OpCodes.Brfalse, lblRet);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldloc, vStrList);
                il.Emit(OpCodes.Callvirt, strListGetCount);
                il.Emit(OpCodes.Bge, lblRet);
                il.Emit(OpCodes.Ldloc, vStrList);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldstr, "");
                il.Emit(OpCodes.Callvirt, strListSetItem);
                il.Append(lblRet);

                sp.Methods.Add(onDeleteM);
                CheckMethod(onDeleteM, "SAVEFIX SProgress::__OnDeleteSlot", errors);
                count++;
            }

            Instruction initCall = spDeleteSlot.Body.Instructions.FirstOrDefault(i => Uses(i, "SProgress", "Init"));
            Instruction insertBefore = (initCall != null && initCall.Next != null)
                ? initCall.Next
                : spDeleteSlot.Body.Instructions[0];
            Repairs.Cleanup.LongBranches(spDeleteSlot.Body);
            ILProcessor delIl = spDeleteSlot.Body.GetILProcessor();
            delIl.InsertBefore(insertBefore, delIl.Create(OpCodes.Ldarg_0));
            delIl.InsertBefore(insertBefore, delIl.Create(OpCodes.Call, onDeleteM));
            count++;
        }

        // 3g. SProgress::Load(int slotID):
        //     - Remove redundant second SProgress::LoadSavedDataFiles() call (SProgress::Init() already loaded).
        //     - Index PlayerState.settings.saveSlots by slotID (ldarg.0) instead of sparse list index V11.
        {
            var code = spLoad.Body.Instructions;
            Instruction redLoadAll = code.FirstOrDefault(i => Uses(i, "SProgress", "LoadSavedDataFiles"));
            if (redLoadAll != null)
            {
                redLoadAll.OpCode = OpCodes.Nop;
                redLoadAll.Operand = null;
                log.Add("SAVEFIX SProgress::Load -> removed redundant full-disk LoadSavedDataFiles()");
                count++;
            }
            else
            {
                errors.Add("SAVEFIX SProgress::Load missing redundant LoadSavedDataFiles call");
            }

            int fixedSlotIdx = 0;
            for (int i = 2; i < code.Count; i++)
            {
                if (Uses(code[i], strListName, "get_Item") &&
                    IsLoadLocal(code[i - 1]) &&
                    Uses(code[i - 2], "ElsterSettings", "saveSlots"))
                {
                    code[i - 1].OpCode = OpCodes.Ldarg_0;
                    code[i - 1].Operand = null;
                    fixedSlotIdx++;
                }
            }
            if (fixedSlotIdx != 2)
                errors.Add("SAVEFIX SProgress::Load expected 2 settings.saveSlots index sites, got " + fixedSlotIdx);
            CheckMethod(spLoad, "SAVEFIX SProgress::Load", errors);
        }

        // 3h. Inject SProgress::__RefreshSlot(int slotID):
        //     Refreshes ONLY slotID into normalized SProgress.saveSlots[slotID]
        //     (zero disk reads if already fresh in memory; single-file reload if stale/missing).
        MethodDefinition refreshSlotM = sp.Methods.FirstOrDefault(m => m.Name == "__RefreshSlot");
        if (refreshSlotM == null)
        {
            refreshSlotM = new MethodDefinition(
                "__RefreshSlot",
                MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig,
                module.TypeSystem.Void);
            refreshSlotM.Parameters.Add(new ParameterDefinition("slotID", ParameterAttributes.None, module.TypeSystem.Int32));
            refreshSlotM.Body = new MethodBody(refreshSlotM) { InitLocals = true };
            var vExisting = new VariableDefinition(slotType);
            var vLoaded = new VariableDefinition(slotType);
            var vStrList = new VariableDefinition(esSaveSlots.FieldType);
            refreshSlotM.Body.Variables.Add(vExisting);
            refreshSlotM.Body.Variables.Add(vLoaded);
            refreshSlotM.Body.Variables.Add(vStrList);

            ILProcessor il = refreshSlotM.Body.GetILProcessor();
            Instruction lblInited = il.Create(OpCodes.Ldarg_0);
            Instruction lblRet = il.Create(OpCodes.Ret);
            Instruction lblReloadSingle = il.Create(OpCodes.Call, MakeStegCall(module, "BeginRead", module.TypeSystem.Void));
            Instruction lblLoadedNull = il.Create(OpCodes.Ldarg_0);
            Instruction lblClearJson = il.Create(OpCodes.Ldsfld, psSettings);

            // if (!SProgress.initialised) { SProgress.Init(); return; }
            il.Emit(OpCodes.Ldsfld, spInitialised);
            il.Emit(OpCodes.Brtrue, lblInited);
            il.Emit(OpCodes.Call, spInit);
            il.Emit(OpCodes.Ret);

            // if (slotID < 0) return;
            il.Append(lblInited);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Blt, lblRet);

            // Fast path: if (SaveSteganography.IsSlotFresh(slotID) && saveSlots != null &&
            //                slotID < saveSlots.Count && saveSlots[slotID] != null && saveSlots[slotID].slotID == slotID)
            //                return;
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, MakeStegCall(module, "IsSlotFresh", module.TypeSystem.Boolean, module.TypeSystem.Int32));
            il.Emit(OpCodes.Brfalse, lblReloadSingle);
            il.Emit(OpCodes.Ldsfld, spSaveSlots);
            il.Emit(OpCodes.Brfalse, lblReloadSingle);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldsfld, spSaveSlots);
            il.Emit(OpCodes.Callvirt, slotListGetCount);
            il.Emit(OpCodes.Bge, lblReloadSingle);
            il.Emit(OpCodes.Ldsfld, spSaveSlots);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Callvirt, slotListGetItem);
            il.Emit(OpCodes.Stloc, vExisting);
            il.Emit(OpCodes.Ldloc, vExisting);
            il.Emit(OpCodes.Brfalse, lblReloadSingle);
            il.Emit(OpCodes.Ldloc, vExisting);
            il.Emit(OpCodes.Ldfld, slotIdField);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Beq, lblRet);

            // lblReloadSingle: SaveSteganography.BeginRead();
            //                  vLoaded = SProgress.LoadSavedDataFile(SProgress.GetProfileFilePath(slotID), slotID);
            il.Append(lblReloadSingle);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, spGetProfilePath);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, spLoadFile);
            il.Emit(OpCodes.Stloc, vLoaded);

            il.Emit(OpCodes.Ldloc, vLoaded);
            il.Emit(OpCodes.Brfalse, lblLoadedNull);

            // In steganography mode, require actual PNG decode success before installing or marking fresh!
            Instruction lblInstallLoaded = il.Create(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldsfld, spStegFlag);
            il.Emit(OpCodes.Brfalse, lblInstallLoaded);
            il.Emit(OpCodes.Call, MakeStegCall(module, "ConsumeLastReadSucceeded", module.TypeSystem.Boolean));
            il.Emit(OpCodes.Brfalse, lblLoadedNull);

            // loaded != null && decode succeeded: ensure capacity, write saveSlots[slotID] = loaded, MarkSlotFresh(slotID).
            il.Append(lblInstallLoaded);
            il.Emit(OpCodes.Call, ensureCapM);
            il.Emit(OpCodes.Ldsfld, spSaveSlots);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, vLoaded);
            il.Emit(OpCodes.Callvirt, slotListSetItem);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, MakeStegCall(module, "MarkSlotFresh", module.TypeSystem.Void, module.TypeSystem.Int32));
            il.Emit(OpCodes.Ret);

            // lblLoadedNull: file missing on disk -> ClearSlotFresh, mark saveSlots[slotID].slotID = -2, clear settings.saveSlots[slotID].
            il.Append(lblLoadedNull);
            il.Emit(OpCodes.Call, MakeStegCall(module, "ClearSlotFresh", module.TypeSystem.Void, module.TypeSystem.Int32));
            il.Emit(OpCodes.Ldsfld, spSaveSlots);
            il.Emit(OpCodes.Brfalse, lblClearJson);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldsfld, spSaveSlots);
            il.Emit(OpCodes.Callvirt, slotListGetCount);
            il.Emit(OpCodes.Bge, lblClearJson);
            il.Emit(OpCodes.Ldsfld, spSaveSlots);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Callvirt, slotListGetItem);
            il.Emit(OpCodes.Stloc, vExisting);
            il.Emit(OpCodes.Ldloc, vExisting);
            il.Emit(OpCodes.Brfalse, lblClearJson);
            il.Emit(OpCodes.Ldloc, vExisting);
            il.Emit(OpCodes.Ldc_I4_S, (sbyte)-2);
            il.Emit(OpCodes.Stfld, slotIdField);

            il.Append(lblClearJson);
            il.Emit(OpCodes.Brfalse, lblRet);
            il.Emit(OpCodes.Ldsfld, psSettings);
            il.Emit(OpCodes.Ldfld, esSaveSlots);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc, vStrList);
            il.Emit(OpCodes.Brfalse, lblRet);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, vStrList);
            il.Emit(OpCodes.Callvirt, strListGetCount);
            il.Emit(OpCodes.Bge, lblRet);
            il.Emit(OpCodes.Ldloc, vStrList);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldstr, "");
            il.Emit(OpCodes.Callvirt, strListSetItem);

            il.Append(lblRet);

            sp.Methods.Add(refreshSlotM);
            CheckMethod(refreshSlotM, "SAVEFIX SProgress::__RefreshSlot", errors);
            count++;
        }

        // 3i. LoadGame::ForceSlotRefresh(Int32): replace SProgress::Reintialize() with SProgress::__RefreshSlot(slotID).
        {
            Instruction reinitCall = lgForceOne.Body.Instructions.FirstOrDefault(
                i => Uses(i, "SProgress", "Reintialize"));
            if (reinitCall != null)
            {
                Repairs.Cleanup.LongBranches(lgForceOne.Body);
                ILProcessor il = lgForceOne.Body.GetILProcessor();
                il.InsertBefore(reinitCall, il.Create(OpCodes.Ldarg_1));
                reinitCall.Operand = refreshSlotM;
                CheckMethod(lgForceOne, "SAVEFIX LoadGame::ForceSlotRefresh(Int32)", errors);
                log.Add("SAVEFIX LoadGame::ForceSlotRefresh(Int32) -> single-slot refresh (no full Reintialize)");
                count++;
            }
            else
            {
                errors.Add("SAVEFIX LoadGame::ForceSlotRefresh(Int32) missing SProgress::Reintialize call");
            }
        }

        return count;
    }
}
