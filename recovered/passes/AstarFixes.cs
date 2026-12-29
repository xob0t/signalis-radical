// Offline Rewind-gap fixes for AstarPathfindingProject and Pathfinding.Ionic.Zip.Reduced (C# 5 + Mono.Cecil 0.10.0-beta6).
//
// 1. Pathfinding.Ionic.Zip.Reduced:
//    Unblocks loading A*'s baked .bytes zip graphs (Stream.Read/Write thunks, dead __vtable() / static-init guards,
//    CRC32 __bswap, ZlibBaseStream error format, and catch/rethrow handlers).
// 2. AstarPathfindingProject:
//    Eliminates background-thread aborts in PathProcessor / GraphUpdateProcessor / RVO.Simulator.Worker,
//    repairs hot-path A* search (GraphNode.GraphIndex, 0x180079D50 / 0x180076740 virtual thunks, BinaryHeap.Expand,
//    PathPool.GetPath, ABPath/MultiTargetPath.Prepare, WorkItemProcessor.ProcessWorkItems), GridGraph,
//    RVOController.OnEnable, AIPath, MovementUtilities.ClampVelocity, Int2 operators, generic pools,
//    and graph load/scan catch blocks.
using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class AstarFixes
{
    const string Tag = "ASTARFIX";

    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        var changed = new HashSet<MethodDefinition>();
        int n = 0;
        string asm = module.Assembly.Name.Name;

        if (asm == "Pathfinding.Ionic.Zip.Reduced")
        {
            n += RepairZipFileReadIntoInstance(module, changed, log, errors);
            n += RepairZipFileReadCentralDirectory(module, changed, log, errors);
            n += RepairZipFileReadCentralDirectoryFooter(module, changed, log, errors);
            n += RepairZipEntryReadDirEntry(module, changed, log, errors);
            n += RepairZipEntryReadHeader(module, changed, log, errors);
            n += RepairZipEntryExtractOne(module, changed, log, errors);
            n += RepairZipEntryInternalExtract(module, changed, log, errors);
            n += RepairZipEntrySetFdpLoh(module, changed, log, errors);
            n += RepairCrc32(module, changed, log, errors);
            n += RepairZlibBaseStreamRead(module, changed, log, errors);
            // Read-path 0x180250F0C (C++ rethrow) catch gaps
            n += RepairRethrowThunks(module, "Pathfinding.Ionic.Zip.SharedUtilities", "ReadSignature", 1, changed, log, errors);
            n += RepairRethrowThunks(module, "Pathfinding.Ionic.Zip.SharedUtilities", "ReadEntrySignature", 1, changed, log, errors);
            n += RepairRethrowThunks(module, "Pathfinding.Ionic.Zip.SharedUtilities", "PackedToDateTime", 4, changed, log, errors);
            n += RepairRethrowThunks(module, "Pathfinding.Ionic.Zip.CountingStream", ".ctor", 1, changed, log, errors);
            n += RepairRethrowThunks(module, "Pathfinding.Ionic.Zip.ZipFile", "ReadIntoInstance_Orig", 1, changed, log, errors);
        }
        else if (asm == "AstarPathfindingProject")
        {
            // Thread entry loops & non-threaded equivalents
            n += RepairCalculatePathsThreaded(module, changed, log, errors);
            n += RepairRethrowThunks(module, "Pathfinding.PathProcessor", "TickNonMultithreaded", 2, changed, log, errors);
            n += RepairRethrowThunks(module, "Pathfinding.PathProcessor/<CalculatePaths>d__36", "MoveNext", 1, changed, log, errors);
            n += RepairGraphUpdateCatch(module, "ProcessGraphUpdatesAsync", "Exception while updating graphs:\n", changed, log, errors);
            n += RepairGraphUpdateCatch(module, "ProcessRegularUpdates", "Error while updating graphs\n", changed, log, errors);
            n += RepairGraphUpdateCatch(module, "ProcessPostUpdates", "Error while updating graphs (post step)\n", changed, log, errors);
            n += RepairRvoWorkerRun(module, changed, log, errors);

            // Pathfinding hot path
            n += RepairGraphNodeGraphIndex(module, changed, log, errors);
            n += RepairPathPrepareSetStart(module, "Pathfinding.ABPath", changed, log, errors);
            n += RepairPathPrepareSetStart(module, "Pathfinding.MultiTargetPath", changed, log, errors);
            n += RepairRethrowThunks(module, "Pathfinding.Path", "PrepareBase", 1, changed, log, errors);
            n += RepairBinaryHeapExpand(module, changed, log, errors);
            n += RepairPathPoolGetPath(module, changed, log, errors);
            n += RepairWorkItemProcessor(module, changed, log, errors);
            n += RepairGraphNodeVirtualThunks(module, changed, log, errors);
            n += RepairGridGraph(module, changed, log, errors);
            n += RepairRvoControllerOnEnable(module, changed, log, errors);
            n += RepairAIPathOnPathComplete(module, changed, log, errors);
            n += RepairAIPathMovementUpdateInternal(module, changed, log, errors);
            n += RepairMovementUtilitiesClampVelocity(module, changed, log, errors);
            n += RepairInt2Operators(module, changed, log, errors);

            // Generic pools
            n += RepairArrayPool(module, changed, log, errors);
            n += RepairObjectPoolSimple(module, changed, log, errors);
            n += RepairObjectPool(module, changed, log, errors);
            n += RepairStackPool(module, changed, log, errors);

            // Load/scan catch blocks & graph type discovery
            n += RepairAstarDataFindGraphTypes(module, changed, log, errors);
            n += RepairRethrowThunks(module, "Pathfinding.AstarData", "DeserializeGraphsAdditive", 1, changed, log, errors);
            n += RepairRethrowThunks(module, "Pathfinding.Serialization.AstarSerializer", "OpenDeserialize", 1, changed, log, errors);
            n += RepairDeserializeNodeReferenceMap(module, changed, log, errors);
            n += RepairScanAsyncMoveNext(module, changed, log, errors);
            // Runtime-hit JSON, RVO, and Funnel repairs
            n += RepairTinyJsonDeserialize(module, changed, log, errors);
            n += RepairRVOQuadtreeInsert(module, changed, log, errors);
            n += RepairAgentVOCtor(module, changed, log, errors);
            n += RepairAgentVOGradient(module, changed, log, errors);
            n += RepairAgentDesiredVelocity(module, changed, log, errors);
            n += RepairFunnelSplitIntoParts(module, changed, log, errors);
            n += RepairGridNodeGetPortal(module, changed, log, errors);
            n += RepairFunnelPortalLoop(module, changed, log, errors);
            n += RepairFunnelCalculate(module, changed, log, errors);
        }

        PlatformStubs.CheckStacks(changed, Tag, errors);
        return n;
    }

    // =========================================================================
    // Common helpers
    // =========================================================================

    static TypeDefinition FindType(ModuleDefinition module, string fullName)
    {
        if (fullName.IndexOf('/') < 0)
            return module.GetType(fullName);
        string[] parts = fullName.Split('/');
        TypeDefinition cur = module.GetType(parts[0]);
        for (int i = 1; i < parts.Length && cur != null; i++)
            cur = cur.NestedTypes.FirstOrDefault(nt => nt.Name == parts[i]);
        return cur;
    }

    static MethodDefinition FindMethod(ModuleDefinition module, string typeFullName, string methodName, int paramCount = -1)
    {
        TypeDefinition td = FindType(module, typeFullName);
        if (td == null) return null;
        return td.Methods.FirstOrDefault(m => m.HasBody && m.Name == methodName && (paramCount < 0 || m.Parameters.Count == paramCount));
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

    static MethodReference FindCallContains(MethodDefinition m, string substr)
    {
        foreach (Instruction ins in m.Body.Instructions)
        {
            var mr = ins.Operand as MethodReference;
            if (mr != null && mr.FullName.Contains(substr)) return mr;
        }
        return null;
    }

    static bool IsRewindCall(Instruction ins, string name)
    {
        var mr = ins.Operand as MethodReference;
        return mr != null && mr.DeclaringType.Name == "__Rewind" && mr.Name == name;
    }

    static void DropLeadingNote(MethodBody body)
    {
        var insns = body.Instructions;
        if (insns.Count >= 2 && insns[0].OpCode == OpCodes.Ldstr && IsRewindCall(insns[1], "Note"))
        {
            insns[0].OpCode = OpCodes.Nop; insns[0].Operand = null;
            insns[1].OpCode = OpCodes.Nop; insns[1].Operand = null;
        }
    }

    static void NopRange(IList<Instruction> insns, int start, int endExclusive)
    {
        for (int i = start; i < endExclusive; i++)
        {
            insns[i].OpCode = OpCodes.Nop;
            insns[i].Operand = null;
        }
    }

    static void InsertSequenceAfter(ILProcessor il, Instruction anchor, params Instruction[] seq)
    {
        Instruction cur = anchor;
        for (int i = 0; i < seq.Length; i++)
        {
            il.InsertAfter(cur, seq[i]);
            cur = seq[i];
        }
    }

    static VariableDefinition GetStlocVar(MethodBody body, Instruction ins)
    {
        if (ins.OpCode == OpCodes.Stloc_0) return body.Variables[0];
        if (ins.OpCode == OpCodes.Stloc_1) return body.Variables[1];
        if (ins.OpCode == OpCodes.Stloc_2) return body.Variables[2];
        if (ins.OpCode == OpCodes.Stloc_3) return body.Variables[3];
        if (ins.OpCode == OpCodes.Stloc || ins.OpCode == OpCodes.Stloc_S) return ins.Operand as VariableDefinition;
        return null;
    }

    static VariableDefinition GetLdlocVar(MethodBody body, Instruction ins)
    {
        if (ins.OpCode == OpCodes.Ldloc_0) return body.Variables[0];
        if (ins.OpCode == OpCodes.Ldloc_1) return body.Variables[1];
        if (ins.OpCode == OpCodes.Ldloc_2) return body.Variables[2];
        if (ins.OpCode == OpCodes.Ldloc_3) return body.Variables[3];
        if (ins.OpCode == OpCodes.Ldloc || ins.OpCode == OpCodes.Ldloc_S) return ins.Operand as VariableDefinition;
        return null;
    }

    static MethodReference MakeMathUnary(ModuleDefinition module, string name)
    {
        var mathRef = new TypeReference("System", "Math", module, module.TypeSystem.CoreLibrary);
        var mr = new MethodReference(name, module.TypeSystem.Double, mathRef) { HasThis = false };
        mr.Parameters.Add(new ParameterDefinition(module.TypeSystem.Double));
        return mr;
    }

    static MethodReference MakeStreamRead(ModuleDefinition module)
    {
        var streamRef = new TypeReference("System.IO", "Stream", module, module.TypeSystem.CoreLibrary);
        var mr = new MethodReference("Read", module.TypeSystem.Int32, streamRef) { HasThis = true };
        mr.Parameters.Add(new ParameterDefinition(new ArrayType(module.TypeSystem.Byte)));
        mr.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        mr.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        return mr;
    }

    static MethodReference MakeStreamWrite(ModuleDefinition module)
    {
        var streamRef = new TypeReference("System.IO", "Stream", module, module.TypeSystem.CoreLibrary);
        var mr = new MethodReference("Write", module.TypeSystem.Void, streamRef) { HasThis = true };
        mr.Parameters.Add(new ParameterDefinition(new ArrayType(module.TypeSystem.Byte)));
        mr.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        mr.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        return mr;
    }

    // Nops dead pattern: ldstr "__vtable()"; call __Rewind::Opaque<Int64>; ldc.i4.s 32; shr.un; conv.i4; pop
    static int NopDeadVtablePop(MethodBody body)
    {
        var insns = body.Instructions;
        int hits = 0;
        for (int i = 0; i + 5 < insns.Count; i++)
        {
            if (insns[i].OpCode == OpCodes.Ldstr && (string)insns[i].Operand == "__vtable()" &&
                IsRewindCall(insns[i + 1], "Opaque") &&
                insns[i + 3].OpCode == OpCodes.Shr_Un &&
                insns[i + 4].OpCode == OpCodes.Conv_I4 &&
                insns[i + 5].OpCode == OpCodes.Pop)
            {
                NopRange(insns, i, i + 6);
                hits++;
            }
        }
        return hits;
    }

    // Replaces ldstr "__native_0x180250F0C(...)"; call __Rewind::Effect inside catch blocks with rethrow.
    static int RepairRethrowThunks(ModuleDefinition module, string typeFullName, string methodName, int expected,
                                   ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        MethodDefinition m = FindMethod(module, typeFullName, methodName);
        if (m == null) { errors.Add(Tag + ": no " + typeFullName + "::" + methodName); return 0; }

        MethodBody body = m.Body;
        Repairs.Cleanup.LongBranches(body);
        var insns = body.Instructions;
        int hits = 0;
        for (int i = 0; i + 1 < insns.Count; i++)
        {
            if (insns[i].OpCode == OpCodes.Ldstr &&
                ((string)insns[i].Operand).StartsWith("__native_0x180250F0C(") &&
                IsRewindCall(insns[i + 1], "Effect"))
            {
                insns[i].OpCode = OpCodes.Nop; insns[i].Operand = null;
                insns[i + 1].OpCode = OpCodes.Rethrow; insns[i + 1].Operand = null;
                hits++;
            }
        }
        if (hits != expected)
        {
            errors.Add(Tag + ": expected " + expected + " 0x180250F0C site(s) in " + typeFullName + "::" + methodName + ", found " + hits);
            return 0;
        }
        DropLeadingNote(body);
        changed.Add(m);
        log.Add(Tag + " repaired " + typeFullName + "::" + methodName + " (" + hits + "x rethrow)");
        return 1;
    }

    // =========================================================================
    // Part 1: Pathfinding.Ionic.Zip.Reduced
    // =========================================================================

    static int RepairZipFileReadIntoInstance(ModuleDefinition module, ISet<MethodDefinition> changed,
                                             List<string> log, List<string> errors)
    {
        MethodDefinition m = FindMethod(module, "Pathfinding.Ionic.Zip.ZipFile", "ReadIntoInstance", 1);
        if (m == null) { errors.Add(Tag + ": no ZipFile::ReadIntoInstance"); return 0; }

        TypeDefinition zfTd = m.DeclaringType;
        FieldDefinition fOurs = zfTd.Fields.FirstOrDefault(f => f.Name == "_ReadStreamIsOurs");
        FieldDefinition fStream = zfTd.Fields.FirstOrDefault(f => f.Name == "_readstream");
        MethodReference streamDispose = FindCall(m, "System.Void System.IO.Stream::Dispose()");
        MethodReference zipExCtor = FindCall(m, "System.Void Pathfinding.Ionic.Zip.ZipException::.ctor(System.String,System.Exception)");
        ExceptionHandler eh = m.Body.ExceptionHandlers.FirstOrDefault(h => h.HandlerType == ExceptionHandlerType.Catch);
        if (fOurs == null || fStream == null || streamDispose == null || zipExCtor == null || eh == null)
        {
            errors.Add(Tag + ": ZipFile::ReadIntoInstance missing expected members or catch handler");
            return 0;
        }

        MethodBody body = m.Body;
        Repairs.Cleanup.LongBranches(body);
        var insns = body.Instructions;

        // 1. NOP dead ldstr "__vtable()"; call __Rewind::Effect
        int vtableHits = 0;
        for (int i = 0; i + 1 < insns.Count; i++)
        {
            if (insns[i].OpCode == OpCodes.Ldstr && (string)insns[i].Operand == "__vtable()" &&
                IsRewindCall(insns[i + 1], "Effect"))
            {
                NopRange(insns, i, i + 2);
                vtableHits++;
            }
        }
        if (vtableHits != 1)
        {
            errors.Add(Tag + ": ZipFile::ReadIntoInstance expected 1 dead __vtable() Effect, found " + vtableHits);
            return 0;
        }

        // 2. Clean catch (Exception e): dispose _readstream if owned, then throw new ZipException("Cannot read that as a ZipFile", e)
        int startIdx = insns.IndexOf(eh.HandlerStart);
        int endIdx = eh.HandlerEnd != null ? insns.IndexOf(eh.HandlerEnd) : insns.Count;
        VariableDefinition exVar = GetStlocVar(body, insns[startIdx]);
        if (startIdx < 0 || endIdx <= startIdx || exVar == null)
        {
            errors.Add(Tag + ": ZipFile::ReadIntoInstance unexpected catch handler layout");
            return 0;
        }

        NopRange(insns, startIdx + 1, endIdx);
        ILProcessor il = body.GetILProcessor();
        Instruction throwBlock = il.Create(OpCodes.Ldstr, "Cannot read that as a ZipFile");
        InsertSequenceAfter(il, insns[startIdx],
            il.Create(OpCodes.Ldarg_0),
            il.Create(OpCodes.Ldfld, fOurs),
            il.Create(OpCodes.Brfalse, throwBlock),
            il.Create(OpCodes.Ldarg_0),
            il.Create(OpCodes.Ldfld, fStream),
            il.Create(OpCodes.Brfalse, throwBlock),
            il.Create(OpCodes.Ldarg_0),
            il.Create(OpCodes.Ldfld, fStream),
            il.Create(OpCodes.Callvirt, streamDispose),
            il.Create(OpCodes.Ldarg_0),
            il.Create(OpCodes.Ldnull),
            il.Create(OpCodes.Stfld, fStream),
            throwBlock,
            il.Create(OpCodes.Ldloc, exVar),
            il.Create(OpCodes.Newobj, zipExCtor),
            il.Create(OpCodes.Throw)
        );
        DropLeadingNote(body);
        changed.Add(m);
        log.Add(Tag + " repaired ZipFile::ReadIntoInstance(ZipFile)");
        return 1;
    }

    static int RepairZipFileReadCentralDirectory(ModuleDefinition module, ISet<MethodDefinition> changed,
                                                 List<string> log, List<string> errors)
    {
        MethodDefinition m = FindMethod(module, "Pathfinding.Ionic.Zip.ZipFile", "ReadCentralDirectory", 1);
        if (m == null) { errors.Add(Tag + ": no ZipFile::ReadCentralDirectory"); return 0; }

        MethodBody body = m.Body;
        Repairs.Cleanup.LongBranches(body);
        var insns = body.Instructions;
        int hits = 0;
        for (int i = 0; i + 9 < insns.Count; i++)
        {
            if (insns[i].OpCode == OpCodes.Ldstr && ((string)insns[i].Operand).StartsWith("__load1(") &&
                IsRewindCall(insns[i + 1], "Opaque") &&
                insns[i + 8].OpCode == OpCodes.Ldstr && ((string)insns[i + 8].Operand).StartsWith("__store1(") &&
                IsRewindCall(insns[i + 9], "Effect"))
            {
                NopRange(insns, i, i + 10);
                hits++;
            }
        }
        if (hits != 1)
        {
            errors.Add(Tag + ": ZipFile::ReadCentralDirectory expected 1 static-init guard, found " + hits);
            return 0;
        }
        DropLeadingNote(body);
        changed.Add(m);
        log.Add(Tag + " repaired ZipFile::ReadCentralDirectory(ZipFile)");
        return 1;
    }

    static int RepairZipFileReadCentralDirectoryFooter(ModuleDefinition module, ISet<MethodDefinition> changed,
                                                       List<string> log, List<string> errors)
    {
        MethodDefinition m = FindMethod(module, "Pathfinding.Ionic.Zip.ZipFile", "ReadCentralDirectoryFooter", 1);
        if (m == null) { errors.Add(Tag + ": no ZipFile::ReadCentralDirectoryFooter"); return 0; }

        MethodReference streamRead = FindCall(m, "System.Int32 System.IO.Stream::Read(System.Byte[],System.Int32,System.Int32)")
                                     ?? MakeStreamRead(module);
        MethodBody body = m.Body;
        Repairs.Cleanup.LongBranches(body);
        var insns = body.Instructions;

        int vHits = NopDeadVtablePop(body);
        int readHits = 0;
        ILProcessor il = body.GetILProcessor();
        for (int i = 1; i + 1 < insns.Count; i++)
        {
            if (insns[i].OpCode == OpCodes.Ldstr && ((string)insns[i].Operand).StartsWith("__native_0x180075910(27L,") &&
                IsRewindCall(insns[i + 1], "Effect"))
            {
                VariableDefinition vStream = body.Variables[1]; // V1: Stream (zf.ReadStream)
                VariableDefinition vBlock = GetStlocVar(body, insns[i - 1]); // V6: byte[16]
                if (vStream.VariableType.FullName != "System.IO.Stream" || vBlock == null || vBlock.VariableType.FullName != "System.Byte[]")
                {
                    errors.Add(Tag + ": ZipFile::ReadCentralDirectoryFooter unexpected local types");
                    return 0;
                }
                Instruction anchor = insns[i];
                NopRange(insns, i, i + 2);
                InsertSequenceAfter(il, anchor,
                    il.Create(OpCodes.Ldloc, vStream),
                    il.Create(OpCodes.Ldloc, vBlock),
                    il.Create(OpCodes.Ldc_I4_0),
                    il.Create(OpCodes.Ldloc, vBlock),
                    il.Create(OpCodes.Ldlen),
                    il.Create(OpCodes.Conv_I4),
                    il.Create(OpCodes.Callvirt, streamRead),
                    il.Create(OpCodes.Pop)
                );
                readHits++;
                break;
            }
        }
        if (vHits != 1 || readHits != 1)
        {
            errors.Add(Tag + ": ZipFile::ReadCentralDirectoryFooter expected 1 vtable + 1 read, found " + vHits + "/" + readHits);
            return 0;
        }
        DropLeadingNote(body);
        changed.Add(m);
        log.Add(Tag + " repaired ZipFile::ReadCentralDirectoryFooter(ZipFile)");
        return 1;
    }

    static int RepairZipEntryReadDirEntry(ModuleDefinition module, ISet<MethodDefinition> changed,
                                          List<string> log, List<string> errors)
    {
        MethodDefinition m = FindMethod(module, "Pathfinding.Ionic.Zip.ZipEntry", "ReadDirEntry", 2);
        if (m == null) { errors.Add(Tag + ": no ZipEntry::ReadDirEntry"); return 0; }

        MethodReference streamRead = FindCall(m, "System.Int32 System.IO.Stream::Read(System.Byte[],System.Int32,System.Int32)")
                                     ?? MakeStreamRead(module);
        MethodBody body = m.Body;
        Repairs.Cleanup.LongBranches(body);
        var insns = body.Instructions;

        // Locate readStream local (stored right after get_ReadStream())
        VariableDefinition vStream = null;
        for (int i = 0; i + 1 < insns.Count; i++)
        {
            var mr = insns[i].Operand as MethodReference;
            if (mr != null && mr.Name == "get_ReadStream")
            {
                vStream = GetStlocVar(body, insns[i + 1]);
                break;
            }
        }
        if (vStream == null) { errors.Add(Tag + ": ZipEntry::ReadDirEntry missing ReadStream local"); return 0; }

        int vHits = NopDeadVtablePop(body);
        int readHits = 0;
        ILProcessor il = body.GetILProcessor();
        for (int i = 1; i + 1 < insns.Count; i++)
        {
            if (insns[i].OpCode == OpCodes.Ldstr && ((string)insns[i].Operand).StartsWith("__native_0x180075910(27L,") &&
                IsRewindCall(insns[i + 1], "Effect"))
            {
                VariableDefinition vBlock = GetStlocVar(body, insns[i - 1]);
                if (vBlock == null || vBlock.VariableType.FullName != "System.Byte[]")
                {
                    errors.Add(Tag + ": ZipEntry::ReadDirEntry unexpected block local");
                    return 0;
                }
                Instruction anchor = insns[i];
                NopRange(insns, i, i + 2);
                InsertSequenceAfter(il, anchor,
                    il.Create(OpCodes.Ldloc, vStream),
                    il.Create(OpCodes.Ldloc, vBlock),
                    il.Create(OpCodes.Ldc_I4_0),
                    il.Create(OpCodes.Ldloc, vBlock),
                    il.Create(OpCodes.Ldlen),
                    il.Create(OpCodes.Conv_I4),
                    il.Create(OpCodes.Callvirt, streamRead),
                    il.Create(OpCodes.Pop)
                );
                readHits++;
                break;
            }
        }
        if (vHits != 1 || readHits != 1)
        {
            errors.Add(Tag + ": ZipEntry::ReadDirEntry expected 1 vtable + 1 read, found " + vHits + "/" + readHits);
            return 0;
        }
        DropLeadingNote(body);
        changed.Add(m);
        log.Add(Tag + " repaired ZipEntry::ReadDirEntry(ZipFile, Dictionary)");
        return 1;
    }

    static int RepairZipEntryReadHeader(ModuleDefinition module, ISet<MethodDefinition> changed,
                                        List<string> log, List<string> errors)
    {
        MethodDefinition m = FindMethod(module, "Pathfinding.Ionic.Zip.ZipEntry", "ReadHeader", 2);
        if (m == null) { errors.Add(Tag + ": no ZipEntry::ReadHeader"); return 0; }

        MethodReference streamRead = FindCall(m, "System.Int32 System.IO.Stream::Read(System.Byte[],System.Int32,System.Int32)")
                                     ?? MakeStreamRead(module);
        MethodReference getArchiveStream = FindCall(m, "System.IO.Stream Pathfinding.Ionic.Zip.ZipEntry::get_ArchiveStream()");
        if (getArchiveStream == null) { errors.Add(Tag + ": ZipEntry::ReadHeader missing get_ArchiveStream"); return 0; }

        MethodBody body = m.Body;
        Repairs.Cleanup.LongBranches(body);
        var insns = body.Instructions;

        int vHits = NopDeadVtablePop(body);
        int readHits = 0;
        ILProcessor il = body.GetILProcessor();
        for (int i = 1; i + 1 < insns.Count; i++)
        {
            if (insns[i].OpCode == OpCodes.Ldstr && ((string)insns[i].Operand).StartsWith("__native_0x180075910(27L,") &&
                IsRewindCall(insns[i + 1], "Opaque"))
            {
                VariableDefinition vBlock = GetStlocVar(body, insns[i - 1]);
                if (vBlock == null || vBlock.VariableType.FullName != "System.Byte[]")
                {
                    errors.Add(Tag + ": ZipEntry::ReadHeader unexpected block local at idx " + i);
                    return 0;
                }
                Instruction anchor = insns[i];
                NopRange(insns, i, i + 2);
                InsertSequenceAfter(il, anchor,
                    il.Create(OpCodes.Ldarg_0),
                    il.Create(OpCodes.Callvirt, getArchiveStream),
                    il.Create(OpCodes.Ldloc, vBlock),
                    il.Create(OpCodes.Ldc_I4_0),
                    il.Create(OpCodes.Ldloc, vBlock),
                    il.Create(OpCodes.Ldlen),
                    il.Create(OpCodes.Conv_I4),
                    il.Create(OpCodes.Callvirt, streamRead),
                    il.Create(OpCodes.Conv_I8)
                );
                readHits++;
            }
        }
        if (vHits != 1 || readHits != 2)
        {
            errors.Add(Tag + ": ZipEntry::ReadHeader expected 1 vtable + 2 reads, found " + vHits + "/" + readHits);
            return 0;
        }
        DropLeadingNote(body);
        changed.Add(m);
        log.Add(Tag + " repaired ZipEntry::ReadHeader(ZipEntry, Encoding)");
        return 1;
    }

    static int RepairZipEntryExtractOne(ModuleDefinition module, ISet<MethodDefinition> changed,
                                        List<string> log, List<string> errors)
    {
        MethodDefinition m = FindMethod(module, "Pathfinding.Ionic.Zip.ZipEntry", "ExtractOne", 1);
        if (m == null) { errors.Add(Tag + ": no ZipEntry::ExtractOne"); return 0; }

        TypeDefinition zeTd = m.DeclaringType;
        FieldDefinition fFdp = zeTd.Fields.FirstOrDefault(f => f.Name == "__FileDataPosition");
        FieldDefinition fCompMethod = zeTd.Fields.FirstOrDefault(f => f.Name == "_CompressionMethod_FromZipFile");
        FieldDefinition fCompSize = zeTd.Fields.FirstOrDefault(f => f.Name == "_CompressedFileDataSize");
        FieldDefinition fUncompSize = zeTd.Fields.FirstOrDefault(f => f.Name == "_UncompressedSize");
        FieldDefinition fDecryptor = zeTd.Fields.FirstOrDefault(f => f.Name == "_inputDecryptorStream");
        FieldDefinition fCanceled = zeTd.Fields.FirstOrDefault(f => f.Name == "_ioOperationCanceled");
        FieldDefinition fArchiveStream = zeTd.Fields.FirstOrDefault(f => f.Name == "_archiveStream");

        MethodReference getArchiveStream = FindCall(m, "System.IO.Stream Pathfinding.Ionic.Zip.ZipEntry::get_ArchiveStream()");
        MethodReference setFdpLoh = FindCall(m, "System.Void Pathfinding.Ionic.Zip.ZipEntry::SetFdpLoh()");
        MethodReference streamSeek = FindCall(m, "System.Int64 System.IO.Stream::Seek(System.Int64,System.IO.SeekOrigin)");
        MethodReference getBufSize = FindCall(m, "System.Int32 Pathfinding.Ionic.Zip.ZipEntry::get_BufferSize()");
        MethodReference getDecryptor = FindCall(m, "System.IO.Stream Pathfinding.Ionic.Zip.ZipEntry::GetExtractDecryptor(System.IO.Stream)");
        MethodReference getDecomp = FindCall(m, "System.IO.Stream Pathfinding.Ionic.Zip.ZipEntry::GetExtractDecompressor(System.IO.Stream)");
        MethodReference crcCtor = FindCall(m, "System.Void Pathfinding.Ionic.Crc.CrcCalculatorStream::.ctor(System.IO.Stream)");
        MethodReference checkRead = FindCall(m, "System.Void Pathfinding.Ionic.Zip.ZipEntry::_CheckRead(System.Int32)");
        MethodReference onProgress = FindCall(m, "System.Void Pathfinding.Ionic.Zip.ZipEntry::OnExtractProgress(System.Int64,System.Int64)");
        MethodReference getCrc = FindCall(m, "System.Int32 Pathfinding.Ionic.Crc.CrcCalculatorStream::get_Crc()");
        MethodReference idispDispose = FindCall(m, "System.Void System.IDisposable::Dispose()");
        MethodReference streamDispose = FindCall(m, "System.Void System.IO.Stream::Dispose()");
        TypeDefinition zipSegTd = module.GetType("Pathfinding.Ionic.Zip.ZipSegmentedStream");
        MethodReference streamRead = MakeStreamRead(module);
        MethodReference streamWrite = MakeStreamWrite(module);

        if (fFdp == null || fCompMethod == null || fCompSize == null || fUncompSize == null ||
            fDecryptor == null || fCanceled == null || fArchiveStream == null ||
            getArchiveStream == null || setFdpLoh == null || streamSeek == null || getBufSize == null ||
            getDecryptor == null || getDecomp == null || crcCtor == null || checkRead == null ||
            onProgress == null || getCrc == null || idispDispose == null || streamDispose == null || zipSegTd == null)
        {
            errors.Add(Tag + ": ZipEntry::ExtractOne missing expected members");
            return 0;
        }

        // Clean full rewrite with standard try/finally (eliminates both 0x180075910 calls and Int64-as-Exception hacks)
        m.Body = new MethodBody(m) { InitLocals = true };
        var vInput = new VariableDefinition(getArchiveStream.ReturnType);
        var vBytes = new VariableDefinition(new ArrayType(module.TypeSystem.Byte));
        var vLeft = new VariableDefinition(module.TypeSystem.Int64);
        var vWritten = new VariableDefinition(module.TypeSystem.Int64);
        var vCrcStream = new VariableDefinition(crcCtor.DeclaringType);
        var vLen = new VariableDefinition(module.TypeSystem.Int32);
        var vRead = new VariableDefinition(module.TypeSystem.Int32);
        var vResult = new VariableDefinition(module.TypeSystem.Int32);
        m.Body.Variables.Add(vInput);
        m.Body.Variables.Add(vBytes);
        m.Body.Variables.Add(vLeft);
        m.Body.Variables.Add(vWritten);
        m.Body.Variables.Add(vCrcStream);
        m.Body.Variables.Add(vLen);
        m.Body.Variables.Add(vRead);
        m.Body.Variables.Add(vResult);

        ILProcessor il = m.Body.GetILProcessor();

        Instruction outerTryStart = il.Create(OpCodes.Ldarg_0);
        Instruction afterFdp = il.Create(OpCodes.Ldloc, vInput);
        Instruction useUncomp = il.Create(OpCodes.Ldarg_0);
        Instruction haveLeft = il.Create(OpCodes.Ldarg_0);
        Instruction innerTryStart = il.Create(OpCodes.Br, il.Create(OpCodes.Nop)); // patched below
        Instruction loopBody = il.Create(OpCodes.Ldloc, vLeft);
        Instruction lenUseLeft = il.Create(OpCodes.Ldloc, vLeft);
        Instruction doRead = il.Create(OpCodes.Ldloc, vCrcStream);
        Instruction loopCond = il.Create(OpCodes.Ldloc, vLeft);
        Instruction loopExit = il.Create(OpCodes.Ldloc, vCrcStream);
        Instruction innerFinallyStart = il.Create(OpCodes.Ldloc, vCrcStream);
        Instruction innerFinallyEnd = il.Create(OpCodes.Endfinally);
        Instruction outerFinallyStart = il.Create(OpCodes.Ldloc, vInput);
        Instruction outerFinallyEnd = il.Create(OpCodes.Endfinally);
        Instruction retLabel = il.Create(OpCodes.Ldloc, vResult);

        innerTryStart = il.Create(OpCodes.Br, loopCond);

        // input = this.ArchiveStream;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, getArchiveStream);
        il.Emit(OpCodes.Stloc, vInput);

        // outer try {
        il.Append(outerTryStart);
        il.Emit(OpCodes.Ldfld, fFdp);
        il.Emit(OpCodes.Ldc_I8, -1L);
        il.Emit(OpCodes.Bne_Un, afterFdp);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, setFdpLoh);

        il.Append(afterFdp);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fFdp);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Callvirt, streamSeek);
        il.Emit(OpCodes.Pop);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, getBufSize);
        il.Emit(OpCodes.Newarr, module.TypeSystem.Byte);
        il.Emit(OpCodes.Stloc, vBytes);

        // LeftToRead = (_CompressionMethod_FromZipFile != 0) ? _UncompressedSize : _CompressedFileDataSize;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fCompMethod);
        il.Emit(OpCodes.Brtrue, useUncomp);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fCompSize);
        il.Emit(OpCodes.Stloc, vLeft);
        il.Emit(OpCodes.Br, haveLeft);
        il.Append(useUncomp);
        il.Emit(OpCodes.Ldfld, fUncompSize);
        il.Emit(OpCodes.Stloc, vLeft);

        // _inputDecryptorStream = GetExtractDecryptor(input);
        // crcStream = new CrcCalculatorStream(GetExtractDecompressor(_inputDecryptorStream));
        il.Append(haveLeft);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, vInput);
        il.Emit(OpCodes.Callvirt, getDecryptor);
        il.Emit(OpCodes.Stfld, fDecryptor);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fDecryptor);
        il.Emit(OpCodes.Callvirt, getDecomp);
        il.Emit(OpCodes.Newobj, crcCtor);
        il.Emit(OpCodes.Stloc, vCrcStream);

        il.Emit(OpCodes.Ldc_I8, 0L);
        il.Emit(OpCodes.Stloc, vWritten);

        // inner try {
        il.Append(innerTryStart);

        // len = (LeftToRead > bytes.Length) ? bytes.Length : (int)LeftToRead;
        il.Append(loopBody);
        il.Emit(OpCodes.Ldloc, vBytes);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Ble, lenUseLeft);
        il.Emit(OpCodes.Ldloc, vBytes);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Stloc, vLen);
        il.Emit(OpCodes.Br, doRead);

        il.Append(lenUseLeft);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Stloc, vLen);

        // n = crcStream.Read(bytes, 0, len);
        il.Append(doRead);
        il.Emit(OpCodes.Ldloc, vBytes);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldloc, vLen);
        il.Emit(OpCodes.Callvirt, streamRead);
        il.Emit(OpCodes.Stloc, vRead);

        // this._CheckRead(n);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, vRead);
        il.Emit(OpCodes.Callvirt, checkRead);

        // output.Write(bytes, 0, n);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloc, vBytes);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldloc, vRead);
        il.Emit(OpCodes.Callvirt, streamWrite);

        // LeftToRead -= n; bytesWritten += n;
        il.Emit(OpCodes.Ldloc, vLeft);
        il.Emit(OpCodes.Ldloc, vRead);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Stloc, vLeft);

        il.Emit(OpCodes.Ldloc, vWritten);
        il.Emit(OpCodes.Ldloc, vRead);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vWritten);

        // this.OnExtractProgress(bytesWritten, _UncompressedSize);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, vWritten);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fUncompSize);
        il.Emit(OpCodes.Callvirt, onProgress);

        // if (_ioOperationCanceled) break;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fCanceled);
        il.Emit(OpCodes.Brtrue, loopExit);

        il.Append(loopCond);
        il.Emit(OpCodes.Ldc_I8, 0L);
        il.Emit(OpCodes.Bgt, loopBody);

        il.Append(loopExit);
        il.Emit(OpCodes.Callvirt, getCrc);
        il.Emit(OpCodes.Stloc, vResult);
        il.Emit(OpCodes.Leave, retLabel);

        // inner finally { if (crcStream != null) crcStream.Dispose(); }
        il.Append(innerFinallyStart);
        il.Emit(OpCodes.Brfalse, innerFinallyEnd);
        il.Emit(OpCodes.Ldloc, vCrcStream);
        il.Emit(OpCodes.Callvirt, idispDispose);
        il.Append(innerFinallyEnd);

        // outer finally { if (input is ZipSegmentedStream) { input.Dispose(); _archiveStream = null; } }
        il.Append(outerFinallyStart);
        il.Emit(OpCodes.Isinst, zipSegTd);
        il.Emit(OpCodes.Brfalse, outerFinallyEnd);
        il.Emit(OpCodes.Ldloc, vInput);
        il.Emit(OpCodes.Callvirt, streamDispose);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Stfld, fArchiveStream);
        il.Append(outerFinallyEnd);

        il.Append(retLabel);
        il.Emit(OpCodes.Ret);

        m.Body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
        {
            TryStart = innerTryStart,
            TryEnd = innerFinallyStart,
            HandlerStart = innerFinallyStart,
            HandlerEnd = outerFinallyStart,
        });
        m.Body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
        {
            TryStart = outerTryStart,
            TryEnd = outerFinallyStart,
            HandlerStart = outerFinallyStart,
            HandlerEnd = retLabel,
        });

        changed.Add(m);
        log.Add(Tag + " repaired ZipEntry::ExtractOne(Stream)");
        return 1;
    }

    static int RepairZipEntryInternalExtract(ModuleDefinition module, ISet<MethodDefinition> changed,
                                             List<string> log, List<string> errors)
    {
        MethodDefinition m = FindMethod(module, "Pathfinding.Ionic.Zip.ZipEntry", "InternalExtract", 3);
        if (m == null) { errors.Add(Tag + ": no ZipEntry::InternalExtract"); return 0; }

        FieldDefinition fCanceled = m.DeclaringType.Fields.FirstOrDefault(f => f.Name == "_ioOperationCanceled");
        if (fCanceled == null) { errors.Add(Tag + ": ZipEntry::_ioOperationCanceled not found"); return 0; }

        MethodBody body = m.Body;
        Repairs.Cleanup.LongBranches(body);
        var insns = body.Instructions;

        // First catch handler sets _ioOperationCanceled = true and rethrows
        ExceptionHandler eh = body.ExceptionHandlers.FirstOrDefault(h =>
        {
            if (h.HandlerType != ExceptionHandlerType.Catch || h.HandlerStart == null) return false;
            int s = insns.IndexOf(h.HandlerStart);
            int e = h.HandlerEnd != null ? insns.IndexOf(h.HandlerEnd) : insns.Count;
            for (int i = s; i < e; i++)
                if (insns[i].OpCode == OpCodes.Ldstr && ((string)insns[i].Operand).StartsWith("__ExceptionStackTop("))
                    return true;
            return false;
        });
        if (eh == null) { errors.Add(Tag + ": ZipEntry::InternalExtract missing target catch handler"); return 0; }

        int startIdx = insns.IndexOf(eh.HandlerStart);
        int endIdx = eh.HandlerEnd != null ? insns.IndexOf(eh.HandlerEnd) : insns.Count;
        NopRange(insns, startIdx + 1, endIdx);
        ILProcessor il = body.GetILProcessor();
        InsertSequenceAfter(il, insns[startIdx],
            il.Create(OpCodes.Ldarg_0),
            il.Create(OpCodes.Ldc_I4_1),
            il.Create(OpCodes.Stfld, fCanceled),
            il.Create(OpCodes.Rethrow)
        );
        DropLeadingNote(body);
        changed.Add(m);
        log.Add(Tag + " repaired ZipEntry::InternalExtract(string, Stream, string)");
        return 1;
    }

    static int RepairZipEntrySetFdpLoh(ModuleDefinition module, ISet<MethodDefinition> changed,
                                       List<string> log, List<string> errors)
    {
        MethodDefinition m = FindMethod(module, "Pathfinding.Ionic.Zip.ZipEntry", "SetFdpLoh", 0);
        if (m == null) { errors.Add(Tag + ": no ZipEntry::SetFdpLoh"); return 0; }

        FieldDefinition fOffset = m.DeclaringType.Fields.FirstOrDefault(f => f.Name == "_RelativeOffsetOfLocalHeader");
        MethodReference getFileName = FindCall(m, "System.String Pathfinding.Ionic.Zip.ZipEntry::get_FileName()");
        MethodReference getArchive = FindCall(m, "System.IO.Stream Pathfinding.Ionic.Zip.ZipEntry::get_ArchiveStream()");
        MethodReference getLen = FindCall(m, "System.Int64 System.IO.Stream::get_Length()");
        MethodReference strFormat = FindCall(m, "System.String System.String::Format(System.String,System.Object,System.Object,System.Object)");
        MethodReference badStateCtor = FindCall(m, "System.Void Pathfinding.Ionic.Zip.BadStateException::.ctor(System.String,System.Exception)");
        var ioExRef = new TypeReference("System.IO", "IOException", module, module.TypeSystem.CoreLibrary);
        ExceptionHandler eh = m.Body.ExceptionHandlers.FirstOrDefault(h => h.HandlerType == ExceptionHandlerType.Catch);
        if (fOffset == null || getFileName == null || getArchive == null || getLen == null ||
            strFormat == null || badStateCtor == null || eh == null)
        {
            errors.Add(Tag + ": ZipEntry::SetFdpLoh missing expected members");
            return 0;
        }

        MethodBody body = m.Body;
        Repairs.Cleanup.LongBranches(body);
        var insns = body.Instructions;
        int startIdx = insns.IndexOf(eh.HandlerStart);
        int endIdx = eh.HandlerEnd != null ? insns.IndexOf(eh.HandlerEnd) : insns.Count;
        VariableDefinition exVar = GetStlocVar(body, insns[startIdx]);
        if (startIdx < 0 || endIdx <= startIdx || exVar == null)
        {
            errors.Add(Tag + ": ZipEntry::SetFdpLoh unexpected catch layout");
            return 0;
        }

        NopRange(insns, startIdx + 1, endIdx);
        ILProcessor il = body.GetILProcessor();
        Instruction isIoEx = il.Create(OpCodes.Ldstr, "Exception seeking  entry({0}) offset(0x{1:X8}) len(0x{2:X8})");
        InsertSequenceAfter(il, insns[startIdx],
            il.Create(OpCodes.Ldloc, exVar),
            il.Create(OpCodes.Isinst, ioExRef),
            il.Create(OpCodes.Brtrue, isIoEx),
            il.Create(OpCodes.Rethrow),
            isIoEx,
            il.Create(OpCodes.Ldarg_0),
            il.Create(OpCodes.Callvirt, getFileName),
            il.Create(OpCodes.Ldarg_0),
            il.Create(OpCodes.Ldfld, fOffset),
            il.Create(OpCodes.Box, module.TypeSystem.Int64),
            il.Create(OpCodes.Ldarg_0),
            il.Create(OpCodes.Callvirt, getArchive),
            il.Create(OpCodes.Callvirt, getLen),
            il.Create(OpCodes.Box, module.TypeSystem.Int64),
            il.Create(OpCodes.Call, strFormat),
            il.Create(OpCodes.Ldloc, exVar),
            il.Create(OpCodes.Newobj, badStateCtor),
            il.Create(OpCodes.Throw)
        );
        DropLeadingNote(body);
        changed.Add(m);
        log.Add(Tag + " repaired ZipEntry::SetFdpLoh()");
        return 1;
    }

    static int RepairCrc32(ModuleDefinition module, ISet<MethodDefinition> changed,
                           List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType("Pathfinding.Ionic.Crc.CRC32");
        if (td == null) { errors.Add(Tag + ": no CRC32"); return 0; }

        MethodDefinition rev32 = td.Methods.FirstOrDefault(m =>
            m.HasBody && m.Name == "ReverseBits" && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == "System.UInt32");
        MethodDefinition rev8 = td.Methods.FirstOrDefault(m =>
            m.Name == "ReverseBits" && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == "System.Byte");
        MethodDefinition genLut = td.Methods.FirstOrDefault(m => m.HasBody && m.Name == "GenerateLookupTable");
        FieldDefinition fTable = td.Fields.FirstOrDefault(f => f.Name == "crc32Table");
        FieldDefinition fPoly = td.Fields.FirstOrDefault(f => f.Name == "dwPolynomial");
        FieldDefinition fRev = td.Fields.FirstOrDefault(f => f.Name == "reverseBits");
        if (rev32 == null || rev8 == null || genLut == null || fTable == null || fPoly == null || fRev == null)
        {
            errors.Add(Tag + ": CRC32 missing expected members");
            return 0;
        }

        // 1. ReverseBits(uint data): standard SWAR 32-bit bit reversal
        {
            rev32.Body = new MethodBody(rev32) { InitLocals = true };
            var vRet = new VariableDefinition(module.TypeSystem.UInt32);
            rev32.Body.Variables.Add(vRet);
            ILProcessor il = rev32.Body.GetILProcessor();

            // ret = ((data & 0x55555555) << 1) | ((data >> 1) & 0x55555555);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4, 0x55555555);
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Shl);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Shr_Un);
            il.Emit(OpCodes.Ldc_I4, 0x55555555);
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Or);
            il.Emit(OpCodes.Stloc, vRet);

            // ret = ((ret & 0x33333333) << 2) | ((ret >> 2) & 0x33333333);
            il.Emit(OpCodes.Ldloc, vRet);
            il.Emit(OpCodes.Ldc_I4, 0x33333333);
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Ldc_I4_2);
            il.Emit(OpCodes.Shl);
            il.Emit(OpCodes.Ldloc, vRet);
            il.Emit(OpCodes.Ldc_I4_2);
            il.Emit(OpCodes.Shr_Un);
            il.Emit(OpCodes.Ldc_I4, 0x33333333);
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Or);
            il.Emit(OpCodes.Stloc, vRet);

            // ret = ((ret & 0x0F0F0F0F) << 4) | ((ret >> 4) & 0x0F0F0F0F);
            il.Emit(OpCodes.Ldloc, vRet);
            il.Emit(OpCodes.Ldc_I4, 0x0F0F0F0F);
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Ldc_I4_4);
            il.Emit(OpCodes.Shl);
            il.Emit(OpCodes.Ldloc, vRet);
            il.Emit(OpCodes.Ldc_I4_4);
            il.Emit(OpCodes.Shr_Un);
            il.Emit(OpCodes.Ldc_I4, 0x0F0F0F0F);
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Or);
            il.Emit(OpCodes.Stloc, vRet);

            // return (ret << 24) | ((ret & 0xFF00) << 8) | ((ret >> 8) & 0xFF00) | (ret >> 24);
            il.Emit(OpCodes.Ldloc, vRet);
            il.Emit(OpCodes.Ldc_I4_S, (sbyte)24);
            il.Emit(OpCodes.Shl);
            il.Emit(OpCodes.Ldloc, vRet);
            il.Emit(OpCodes.Ldc_I4, 0xFF00);
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Ldc_I4_8);
            il.Emit(OpCodes.Shl);
            il.Emit(OpCodes.Or);
            il.Emit(OpCodes.Ldloc, vRet);
            il.Emit(OpCodes.Ldc_I4_8);
            il.Emit(OpCodes.Shr_Un);
            il.Emit(OpCodes.Ldc_I4, 0xFF00);
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Or);
            il.Emit(OpCodes.Ldloc, vRet);
            il.Emit(OpCodes.Ldc_I4_S, (sbyte)24);
            il.Emit(OpCodes.Shr_Un);
            il.Emit(OpCodes.Or);
            il.Emit(OpCodes.Ret);
            changed.Add(rev32);
        }

        // 2. GenerateLookupTable(): standard CRC32 table respecting dwPolynomial & reverseBits
        {
            genLut.Body = new MethodBody(genLut) { InitLocals = true };
            var vI = new VariableDefinition(module.TypeSystem.Int32);
            var vCrc = new VariableDefinition(module.TypeSystem.UInt32);
            var vJ = new VariableDefinition(module.TypeSystem.Int32);
            genLut.Body.Variables.Add(vI);
            genLut.Body.Variables.Add(vCrc);
            genLut.Body.Variables.Add(vJ);
            ILProcessor il = genLut.Body.GetILProcessor();

            Instruction outerBody = il.Create(OpCodes.Ldloc, vI);
            Instruction innerBody = il.Create(OpCodes.Ldloc, vCrc);
            Instruction noXor = il.Create(OpCodes.Ldloc, vCrc);
            Instruction innerNext = il.Create(OpCodes.Ldloc, vJ);
            Instruction storeNormal = il.Create(OpCodes.Ldarg_0);
            Instruction outerNext = il.Create(OpCodes.Ldloc, vI);

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4, 256);
            il.Emit(OpCodes.Newarr, module.TypeSystem.UInt32);
            il.Emit(OpCodes.Stfld, fTable);

            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, vI);

            // outer loop: i = 0..255
            il.Append(outerBody);
            il.Emit(OpCodes.Stloc, vCrc);
            il.Emit(OpCodes.Ldc_I4_8);
            il.Emit(OpCodes.Stloc, vJ);

            // inner loop: j = 8..1
            il.Append(innerBody);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Brfalse, noXor);
            il.Emit(OpCodes.Ldloc, vCrc);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Shr_Un);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fPoly);
            il.Emit(OpCodes.Xor);
            il.Emit(OpCodes.Stloc, vCrc);
            il.Emit(OpCodes.Br, innerNext);

            il.Append(noXor);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Shr_Un);
            il.Emit(OpCodes.Stloc, vCrc);

            il.Append(innerNext);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Sub);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc, vJ);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Bgt, innerBody);

            // if (reverseBits) crc32Table[ReverseBits((byte)i)] = ReverseBits(dwCrc); else crc32Table[i] = dwCrc;
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fRev);
            il.Emit(OpCodes.Brfalse, storeNormal);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fTable);
            il.Emit(OpCodes.Ldloc, vI);
            il.Emit(OpCodes.Conv_U1);
            il.Emit(OpCodes.Call, rev8);
            il.Emit(OpCodes.Ldloc, vCrc);
            il.Emit(OpCodes.Call, rev32);
            il.Emit(OpCodes.Stelem_I4);
            il.Emit(OpCodes.Br, outerNext);

            il.Append(storeNormal);
            il.Emit(OpCodes.Ldfld, fTable);
            il.Emit(OpCodes.Ldloc, vI);
            il.Emit(OpCodes.Ldloc, vCrc);
            il.Emit(OpCodes.Stelem_I4);

            il.Append(outerNext);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc, vI);
            il.Emit(OpCodes.Ldc_I4, 256);
            il.Emit(OpCodes.Blt, outerBody);

            il.Emit(OpCodes.Ret);
            changed.Add(genLut);
        }

        log.Add(Tag + " repaired CRC32::ReverseBits(uint) and CRC32::GenerateLookupTable()");
        return 2;
    }

    static int RepairZlibBaseStreamRead(ModuleDefinition module, ISet<MethodDefinition> changed,
                                        List<string> log, List<string> errors)
    {
        MethodDefinition m = FindMethod(module, "Pathfinding.Ionic.Zlib.ZlibBaseStream", "Read", 3);
        if (m == null) { errors.Add(Tag + ": no ZlibBaseStream::Read"); return 0; }

        MethodReference wantCompress = FindCall(m, "System.Boolean Pathfinding.Ionic.Zlib.ZlibBaseStream::get__wantCompress()");
        if (wantCompress == null) { errors.Add(Tag + ": ZlibBaseStream::Read missing get__wantCompress"); return 0; }

        MethodBody body = m.Body;
        Repairs.Cleanup.LongBranches(body);
        var insns = body.Instructions;

        // Pattern:
        //   ldarg.0; callvirt get__wantCompress(); brtrue ... ldc.i8 ... stloc V7 ... ldstr "__MetadataInitInline(...)";
        //   call Opaque<Int64>; stloc V28; ldloc V4; stloc V23; ldstr "{0}flating:  rc={1}  msg={2}"; ldloc V28; call Reference<Object>
        int metaIdx = -1;
        for (int i = 0; i + 1 < insns.Count; i++)
        {
            if (insns[i].OpCode == OpCodes.Ldstr && ((string)insns[i].Operand).StartsWith("__MetadataInitInline(") &&
                IsRewindCall(insns[i + 1], "Opaque"))
            {
                metaIdx = i;
                break;
            }
        }
        if (metaIdx < 0) { errors.Add(Tag + ": ZlibBaseStream::Read missing __MetadataInitInline"); return 0; }

        int refIdx = -1;
        for (int i = metaIdx + 2; i < insns.Count && i < metaIdx + 12; i++)
        {
            if (IsRewindCall(insns[i], "Reference"))
            {
                refIdx = i;
                break;
            }
        }
        if (refIdx < 0) { errors.Add(Tag + ": ZlibBaseStream::Read missing Reference<Object>"); return 0; }

        // NOP __MetadataInitInline + Opaque + stloc V28, and replace (ldloc V28; call Reference<Object>) with (wantCompress ? "de" : "in")
        NopRange(insns, metaIdx, metaIdx + 3);
        Instruction anchor = insns[refIdx - 1];
        NopRange(insns, refIdx - 1, refIdx + 1);
        ILProcessor il = body.GetILProcessor();
        Instruction isDe = il.Create(OpCodes.Ldstr, "de");
        Instruction done = il.Create(OpCodes.Nop);
        InsertSequenceAfter(il, anchor,
            il.Create(OpCodes.Ldarg_0),
            il.Create(OpCodes.Callvirt, wantCompress),
            il.Create(OpCodes.Brtrue, isDe),
            il.Create(OpCodes.Ldstr, "in"),
            il.Create(OpCodes.Br, done),
            isDe,
            done
        );

        DropLeadingNote(body);
        changed.Add(m);
        log.Add(Tag + " repaired ZlibBaseStream::Read(byte[], int, int)");
        return 1;
    }

    // =========================================================================
    // Part 2: AstarPathfindingProject
    // =========================================================================

    static int RepairCalculatePathsThreaded(ModuleDefinition module, ISet<MethodDefinition> changed,
                                            List<string> log, List<string> errors)
    {
        MethodDefinition m = FindMethod(module, "Pathfinding.PathProcessor", "CalculatePathsThreaded", 1);
        if (m == null) { errors.Add(Tag + ": no PathProcessor::CalculatePathsThreaded"); return 0; }

        TypeDefinition ppTd = m.DeclaringType;
        FieldDefinition fAstar = ppTd.Fields.FirstOrDefault(f => f.Name == "astar");
        FieldDefinition fQueue = ppTd.Fields.FirstOrDefault(f => f.Name == "queue");
        TypeDefinition astarTd = module.GetType("AstarPath");
        FieldDefinition fLogPathResults = astarTd != null ? astarTd.Fields.FirstOrDefault(f => f.Name == "logPathResults") : null;
        TypeDefinition phTd = module.GetType("Pathfinding.PathHandler");
        FieldDefinition fThreadId = phTd != null ? phTd.Fields.FirstOrDefault(f => f.Name == "threadID") : null;
        TypeDefinition qteTd = FindType(module, "Pathfinding.ThreadControlQueue/QueueTerminationException");
        var taeRef = new TypeReference("System.Threading", "ThreadAbortException", module, module.TypeSystem.CoreLibrary);

        MethodReference logEx = FindCall(m, "System.Void UnityEngine.Debug::LogException(System.Exception)");
        MethodReference logErr = FindCall(m, "System.Void UnityEngine.Debug::LogError(System.Object)");
        MethodReference logWarn = FindCall(m, "System.Void UnityEngine.Debug::LogWarning(System.Object)");
        MethodReference termRecv = FindCall(m, "System.Void Pathfinding.ThreadControlQueue::TerminateReceivers()");
        MethodReference intToStr = FindCall(m, "System.String System.Int32::ToString()");
        MethodReference strConcat = FindCall(m, "System.String System.String::Concat(System.String,System.String)");

        MethodBody body = m.Body;
        ExceptionHandler eh = body.ExceptionHandlers.FirstOrDefault(h => h.HandlerType == ExceptionHandlerType.Catch);
        if (fAstar == null || fQueue == null || fLogPathResults == null || fThreadId == null || qteTd == null ||
            logEx == null || logErr == null || logWarn == null || termRecv == null || intToStr == null || strConcat == null || eh == null)
        {
            errors.Add(Tag + ": PathProcessor::CalculatePathsThreaded missing expected members");
            return 0;
        }

        Repairs.Cleanup.LongBranches(body);
        var insns = body.Instructions;
        int startIdx = insns.IndexOf(eh.HandlerStart);
        int endIdx = eh.HandlerEnd != null ? insns.IndexOf(eh.HandlerEnd) : insns.Count;
        VariableDefinition exVar = GetStlocVar(body, insns[startIdx]);

        // Find the two leave targets inside the original catch handler:
        // leaveShutdown (after Debug.LogWarning) and leaveUnhandled (after queue.TerminateReceivers)
        Instruction leaveShutdown = null;
        Instruction leaveUnhandled = null;
        for (int i = startIdx; i < endIdx; i++)
        {
            var mr = insns[i].Operand as MethodReference;
            if (mr != null && mr.FullName == logWarn.FullName && i + 1 < endIdx &&
                (insns[i + 1].OpCode == OpCodes.Leave || insns[i + 1].OpCode == OpCodes.Leave_S))
                leaveShutdown = (Instruction)insns[i + 1].Operand;
            else if (mr != null && mr.FullName == termRecv.FullName && i + 1 < endIdx &&
                (insns[i + 1].OpCode == OpCodes.Leave || insns[i + 1].OpCode == OpCodes.Leave_S))
                leaveUnhandled = (Instruction)insns[i + 1].Operand;
        }
        if (exVar == null || leaveShutdown == null || leaveUnhandled == null)
        {
            errors.Add(Tag + ": PathProcessor::CalculatePathsThreaded could not locate catch leave targets");
            return 0;
        }

        var vTid = new VariableDefinition(module.TypeSystem.Int32);
        body.Variables.Add(vTid);

        NopRange(insns, startIdx + 1, endIdx);
        ILProcessor il = body.GetILProcessor();
        Instruction shutdown = il.Create(OpCodes.Ldarg_0);
        Instruction doneShutdown = il.Create(OpCodes.Leave, leaveShutdown);
        InsertSequenceAfter(il, insns[startIdx],
            il.Create(OpCodes.Ldloc, exVar),
            il.Create(OpCodes.Isinst, qteTd),
            il.Create(OpCodes.Brtrue, shutdown),
            il.Create(OpCodes.Ldloc, exVar),
            il.Create(OpCodes.Isinst, taeRef),
            il.Create(OpCodes.Brtrue, shutdown),
            // Unhandled exception: log and terminate receivers without throwing
            il.Create(OpCodes.Ldloc, exVar),
            il.Create(OpCodes.Call, logEx),
            il.Create(OpCodes.Ldstr, "Unhandled exception during pathfinding. Terminating."),
            il.Create(OpCodes.Call, logErr),
            il.Create(OpCodes.Ldarg_0),
            il.Create(OpCodes.Ldfld, fQueue),
            il.Create(OpCodes.Callvirt, termRecv),
            il.Create(OpCodes.Leave, leaveUnhandled),
            // Shutdown: optional warning + clean return
            shutdown,
            il.Create(OpCodes.Ldfld, fAstar),
            il.Create(OpCodes.Ldfld, fLogPathResults),
            il.Create(OpCodes.Ldc_I4_2),
            il.Create(OpCodes.Bne_Un, doneShutdown),
            il.Create(OpCodes.Ldarg_1),
            il.Create(OpCodes.Ldfld, fThreadId),
            il.Create(OpCodes.Stloc, vTid),
            il.Create(OpCodes.Ldstr, "Shutting down pathfinding thread #"),
            il.Create(OpCodes.Ldloca, vTid),
            il.Create(OpCodes.Call, intToStr),
            il.Create(OpCodes.Call, strConcat),
            il.Create(OpCodes.Call, logWarn),
            doneShutdown
        );
        DropLeadingNote(body);
        changed.Add(m);
        log.Add(Tag + " repaired PathProcessor::CalculatePathsThreaded(PathHandler)");
        return 1;
    }

    static int RepairGraphUpdateCatch(ModuleDefinition module, string methodName, string prefix,
                                      ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        MethodDefinition m = FindMethod(module, "Pathfinding.GraphUpdateProcessor", methodName);
        if (m == null) { errors.Add(Tag + ": no GraphUpdateProcessor::" + methodName); return 0; }

        MethodReference logErr = FindCall(m, "System.Void UnityEngine.Debug::LogError(System.Object)");
        MethodReference strConcat = FindCall(m, "System.String System.String::Concat(System.String,System.String)");
        var objToStr = new MethodReference("ToString", module.TypeSystem.String, module.TypeSystem.Object) { HasThis = true };
        MethodBody body = m.Body;
        ExceptionHandler eh = body.ExceptionHandlers.FirstOrDefault(h => h.HandlerType == ExceptionHandlerType.Catch);
        if (logErr == null || strConcat == null || eh == null)
        {
            errors.Add(Tag + ": GraphUpdateProcessor::" + methodName + " missing expected refs/catch");
            return 0;
        }

        Repairs.Cleanup.LongBranches(body);
        var insns = body.Instructions;
        int startIdx = insns.IndexOf(eh.HandlerStart);
        int endIdx = eh.HandlerEnd != null ? insns.IndexOf(eh.HandlerEnd) : insns.Count;
        VariableDefinition exVar = GetStlocVar(body, insns[startIdx]);

        // Locate Debug.LogError inside the catch block and preserve any post-LogError variable restores up to leave.
        int logErrIdx = -1;
        int leaveIdx = -1;
        for (int i = startIdx; i < endIdx; i++)
        {
            var mr = insns[i].Operand as MethodReference;
            if (logErrIdx < 0 && mr != null && mr.FullName == logErr.FullName)
                logErrIdx = i;
            if (logErrIdx >= 0 && (insns[i].OpCode == OpCodes.Leave || insns[i].OpCode == OpCodes.Leave_S))
            {
                leaveIdx = i;
                break;
            }
        }
        if (exVar == null || logErrIdx < 0 || leaveIdx < 0)
        {
            errors.Add(Tag + ": GraphUpdateProcessor::" + methodName + " unexpected catch layout");
            return 0;
        }

        // Preserve instructions between (logErrIdx + 1) and leaveIdx inclusive, skipping the dead `ldloc V_idx; stloc V_stackCount` pair
        var tail = new List<Instruction>();
        for (int i = logErrIdx + 1; i <= leaveIdx; i++)
        {
            // Skip the dead 2-instruction restore of the fake exception stack depth right after LogError
            if (i == logErrIdx + 1 && i + 1 < leaveIdx &&
                GetLdlocVar(body, insns[i]) != null && GetLdlocVar(body, insns[i]).VariableType.FullName == "System.Int32" &&
                GetStlocVar(body, insns[i + 1]) != null && GetStlocVar(body, insns[i + 1]).VariableType.FullName == "System.Int32")
            {
                i++;
                continue;
            }
            tail.Add(Instruction.Create(OpCodes.Nop)); // placeholder replaced by clone below
            tail[tail.Count - 1].OpCode = insns[i].OpCode;
            tail[tail.Count - 1].Operand = insns[i].Operand;
        }

        NopRange(insns, startIdx + 1, endIdx);
        ILProcessor il = body.GetILProcessor();
        Instruction nullStr = il.Create(OpCodes.Ldnull);
        Instruction doConcat = il.Create(OpCodes.Call, strConcat);
        var seq = new List<Instruction>
        {
            il.Create(OpCodes.Ldstr, prefix),
            il.Create(OpCodes.Ldloc, exVar),
            il.Create(OpCodes.Brfalse, nullStr),
            il.Create(OpCodes.Ldloc, exVar),
            il.Create(OpCodes.Callvirt, objToStr),
            il.Create(OpCodes.Br, doConcat),
            nullStr,
            doConcat,
            il.Create(OpCodes.Call, logErr),
        };
        seq.AddRange(tail);
        InsertSequenceAfter(il, insns[startIdx], seq.ToArray());

        DropLeadingNote(body);
        changed.Add(m);
        log.Add(Tag + " repaired GraphUpdateProcessor::" + methodName);
        return 1;
    }

    static int RepairRvoWorkerRun(ModuleDefinition module, ISet<MethodDefinition> changed,
                                  List<string> log, List<string> errors)
    {
        MethodDefinition m = FindMethod(module, "Pathfinding.RVO.Simulator/Worker", "Run", 0);
        if (m == null) { errors.Add(Tag + ": no RVO.Simulator/Worker::Run"); return 0; }

        MethodReference logErr = FindCall(m, "System.Void UnityEngine.Debug::LogError(System.Object)");
        MethodBody body = m.Body;
        ExceptionHandler eh = body.ExceptionHandlers.FirstOrDefault(h => h.HandlerType == ExceptionHandlerType.Catch);
        if (logErr == null || eh == null) { errors.Add(Tag + ": RVO.Simulator/Worker::Run missing LogError/catch"); return 0; }

        Repairs.Cleanup.LongBranches(body);
        var insns = body.Instructions;
        int startIdx = insns.IndexOf(eh.HandlerStart);
        int endIdx = eh.HandlerEnd != null ? insns.IndexOf(eh.HandlerEnd) : insns.Count;
        VariableDefinition exVar = GetStlocVar(body, insns[startIdx]);
        Instruction leaveTarget = null;
        for (int i = startIdx; i < endIdx; i++)
        {
            if (insns[i].OpCode == OpCodes.Leave || insns[i].OpCode == OpCodes.Leave_S)
            {
                leaveTarget = (Instruction)insns[i].Operand;
                break;
            }
        }
        if (exVar == null || leaveTarget == null)
        {
            errors.Add(Tag + ": RVO.Simulator/Worker::Run unexpected catch layout");
            return 0;
        }

        NopRange(insns, startIdx + 1, endIdx);
        ILProcessor il = body.GetILProcessor();
        InsertSequenceAfter(il, insns[startIdx],
            il.Create(OpCodes.Ldloc, exVar),
            il.Create(OpCodes.Call, logErr),
            il.Create(OpCodes.Leave, leaveTarget)
        );
        DropLeadingNote(body);
        changed.Add(m);
        log.Add(Tag + " repaired RVO.Simulator/Worker::Run()");
        return 1;
    }

    static int RepairGraphNodeGraphIndex(ModuleDefinition module, ISet<MethodDefinition> changed,
                                         List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType("Pathfinding.GraphNode");
        if (td == null) { errors.Add(Tag + ": no Pathfinding.GraphNode"); return 0; }
        MethodDefinition m = td.Methods.FirstOrDefault(x => x.Name == "get_GraphIndex" && x.HasBody);
        FieldDefinition fFlags = td.Fields.FirstOrDefault(f => f.Name == "flags");
        if (m == null || fFlags == null) { errors.Add(Tag + ": GraphNode::get_GraphIndex or flags missing"); return 0; }

        m.Body = new MethodBody(m) { InitLocals = true };
        ILProcessor il = m.Body.GetILProcessor();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fFlags);
        il.Emit(OpCodes.Ldc_I4_S, (sbyte)24);
        il.Emit(OpCodes.Shr_Un);
        il.Emit(OpCodes.Ret);
        changed.Add(m);
        log.Add(Tag + " repaired GraphNode::get_GraphIndex()");
        return 1;
    }

    static int RepairPathPrepareSetStart(ModuleDefinition module, string typeFullName,
                                         ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        MethodDefinition m = FindMethod(module, typeFullName, "Prepare", 0);
        TypeDefinition pathNnTd = module.GetType("Pathfinding.PathNNConstraint");
        MethodDefinition setStart = pathNnTd != null ? pathNnTd.Methods.FirstOrDefault(x => x.Name == "SetStart" && x.Parameters.Count == 1) : null;
        if (m == null || pathNnTd == null || setStart == null)
        {
            errors.Add(Tag + ": " + typeFullName + "::Prepare or PathNNConstraint::SetStart missing");
            return 0;
        }

        MethodBody body = m.Body;
        Repairs.Cleanup.LongBranches(body);
        var insns = body.Instructions;

        int hits = 0;
        ILProcessor il = body.GetILProcessor();
        for (int i = 0; i + 1 < insns.Count; i++)
        {
            if (insns[i].OpCode == OpCodes.Ldstr && ((string)insns[i].Operand).StartsWith("__call_indirect(__vtable(),") &&
                IsRewindCall(insns[i + 1], "Effect"))
            {
                // Walk backwards slightly to find `ldloc V_nn; isinst PathNNConstraint`
                VariableDefinition vNn = null;
                for (int k = i - 1; k >= Math.Max(0, i - 10); k--)
                {
                    if (insns[k].OpCode == OpCodes.Isinst && ((TypeReference)insns[k].Operand).FullName == "Pathfinding.PathNNConstraint")
                    {
                        vNn = GetLdlocVar(body, insns[k - 1]);
                        break;
                    }
                }
                // Find the GraphNode local (stored from NNInfo::node earlier in Prepare)
                VariableDefinition vNode = null;
                for (int k = i - 1; k >= 0; k--)
                {
                    var fr = insns[k].Operand as FieldReference;
                    if (insns[k].OpCode == OpCodes.Ldfld && fr != null && fr.FullName == "Pathfinding.GraphNode Pathfinding.NNInfo::node")
                    {
                        vNode = GetStlocVar(body, insns[k + 1]);
                        break;
                    }
                }
                if (vNn == null || vNode == null)
                {
                    errors.Add(Tag + ": " + typeFullName + "::Prepare could not resolve nnConstraint/startNode locals");
                    return 0;
                }
                Instruction anchor = insns[i];
                NopRange(insns, i, i + 2);
                InsertSequenceAfter(il, anchor,
                    il.Create(OpCodes.Ldloc, vNn),
                    il.Create(OpCodes.Castclass, pathNnTd),
                    il.Create(OpCodes.Ldloc, vNode),
                    il.Create(OpCodes.Callvirt, setStart)
                );
                hits++;
                break;
            }
        }
        if (hits != 1)
        {
            errors.Add(Tag + ": " + typeFullName + "::Prepare expected 1 SetStart site, found " + hits);
            return 0;
        }
        DropLeadingNote(body);
        changed.Add(m);
        log.Add(Tag + " repaired " + typeFullName + "::Prepare()");
        return 1;
    }

    static int RepairBinaryHeapExpand(ModuleDefinition module, ISet<MethodDefinition> changed,
                                      List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType("Pathfinding.BinaryHeap");
        if (td == null) { errors.Add(Tag + ": no Pathfinding.BinaryHeap"); return 0; }
        MethodDefinition m = td.Methods.FirstOrDefault(x => x.Name == "Expand" && x.HasBody);
        MethodDefinition roundUp = td.Methods.FirstOrDefault(x => x.Name == "RoundUpToNextMultipleMod1");
        FieldDefinition fHeap = td.Fields.FirstOrDefault(f => f.Name == "heap");
        FieldDefinition fGrowth = td.Fields.FirstOrDefault(f => f.Name == "growthFactor");
        TypeDefinition tupleTd = td.NestedTypes.FirstOrDefault(t => t.Name == "Tuple");
        if (m == null || roundUp == null || fHeap == null || fGrowth == null || tupleTd == null)
        {
            errors.Add(Tag + ": BinaryHeap::Expand missing expected members");
            return 0;
        }

        var core = module.TypeSystem.CoreLibrary;
        var mathRef = new TypeReference("System", "Math", module, core);
        var mathRound = new MethodReference("Round", module.TypeSystem.Double, mathRef) { HasThis = false };
        mathRound.Parameters.Add(new ParameterDefinition(module.TypeSystem.Double));
        var mathMin = new MethodReference("Min", module.TypeSystem.Int32, mathRef) { HasThis = false };
        mathMin.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        mathMin.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        var mathMax = new MethodReference("Max", module.TypeSystem.Int32, mathRef) { HasThis = false };
        mathMax.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        mathMax.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        var arrayRef = new TypeReference("System", "Array", module, core);
        var arrayCopyTo = new MethodReference("CopyTo", module.TypeSystem.Void, arrayRef) { HasThis = true };
        arrayCopyTo.Parameters.Add(new ParameterDefinition(arrayRef));
        arrayCopyTo.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        var exRef = new TypeReference("System", "Exception", module, core);
        var exCtor = new MethodReference(".ctor", module.TypeSystem.Void, exRef) { HasThis = true };
        exCtor.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));

        m.Body = new MethodBody(m) { InitLocals = true };
        var vNewSize = new VariableDefinition(module.TypeSystem.Int32);
        var vNewHeap = new VariableDefinition(fHeap.FieldType);
        m.Body.Variables.Add(vNewSize);
        m.Body.Variables.Add(vNewHeap);

        ILProcessor il = m.Body.GetILProcessor();
        Instruction sizeOk = il.Create(OpCodes.Ldloc, vNewSize);

        // int newSize = Math.Max(heap.Length + 4, Math.Min(65533, (int)Math.Round(heap.Length * growthFactor)));
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fHeap);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Ldc_I4_4);
        il.Emit(OpCodes.Add);

        il.Emit(OpCodes.Ldc_I4, 65533);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fHeap);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Conv_R4);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fGrowth);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Call, mathRound);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Call, mathMin);
        il.Emit(OpCodes.Call, mathMax);
        il.Emit(OpCodes.Call, roundUp);
        il.Emit(OpCodes.Stloc, vNewSize);

        // if (newSize > 65534) throw new Exception(...);
        il.Emit(OpCodes.Ldloc, vNewSize);
        il.Emit(OpCodes.Ldc_I4, 65534);
        il.Emit(OpCodes.Ble, sizeOk);
        il.Emit(OpCodes.Ldstr, "Binary Heap Size really large (>65534). A heap size this large is probably the cause of pathfinding running in an infinite loop. ");
        il.Emit(OpCodes.Newobj, exCtor);
        il.Emit(OpCodes.Throw);

        // var newHeap = new Tuple[newSize]; heap.CopyTo(newHeap, 0); heap = newHeap;
        il.Append(sizeOk);
        il.Emit(OpCodes.Newarr, tupleTd);
        il.Emit(OpCodes.Stloc, vNewHeap);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fHeap);
        il.Emit(OpCodes.Ldloc, vNewHeap);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Callvirt, arrayCopyTo);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, vNewHeap);
        il.Emit(OpCodes.Stfld, fHeap);
        il.Emit(OpCodes.Ret);

        changed.Add(m);
        log.Add(Tag + " repaired BinaryHeap::Expand()");
        return 1;
    }

    static int RepairPathPoolGetPath(ModuleDefinition module, ISet<MethodDefinition> changed,
                                     List<string> log, List<string> errors)
    {
        MethodDefinition m = FindMethod(module, "Pathfinding.PathPool", "GetPath", 0);
        if (m == null || !m.HasGenericParameters) { errors.Add(Tag + ": no PathPool::GetPath<T>()"); return 0; }

        GenericParameter tp = m.GenericParameters[0];
        MethodBody body = m.Body;
        Repairs.Cleanup.LongBranches(body);
        var insns = body.Instructions;

        int hits = 0;
        ILProcessor il = body.GetILProcessor();
        for (int i = 1; i + 4 < insns.Count; i++)
        {
            if (insns[i].OpCode == OpCodes.Ldstr && ((string)insns[i].Operand).StartsWith("__IsInst(") &&
                IsRewindCall(insns[i + 1], "Opaque") &&
                IsRewindCall(insns[i + 4], "Reference"))
            {
                VariableDefinition vPopped = GetStlocVar(body, insns[i - 1]);
                if (vPopped == null) { errors.Add(Tag + ": PathPool::GetPath missing popped local"); return 0; }
                Instruction anchor = insns[i];
                NopRange(insns, i, i + 5);
                InsertSequenceAfter(il, anchor,
                    il.Create(OpCodes.Ldloc, vPopped),
                    il.Create(OpCodes.Isinst, tp),
                    il.Create(OpCodes.Unbox_Any, tp)
                );
                hits++;
                break;
            }
        }
        if (hits != 1) { errors.Add(Tag + ": PathPool::GetPath expected 1 __IsInst site, found " + hits); return 0; }
        DropLeadingNote(body);
        changed.Add(m);
        log.Add(Tag + " repaired PathPool::GetPath<T>()");
        return 1;
    }

    static int RepairWorkItemProcessor(ModuleDefinition module, ISet<MethodDefinition> changed,
                                       List<string> log, List<string> errors)
    {
        MethodDefinition m = FindMethod(module, "Pathfinding.WorkItemProcessor", "ProcessWorkItems", 1);
        if (m == null) { errors.Add(Tag + ": no WorkItemProcessor::ProcessWorkItems"); return 0; }

        TypeDefinition td = m.DeclaringType;
        FieldDefinition fWorkItems = td.Fields.FirstOrDefault(f => f.Name == "workItems");
        FieldDefinition fAstar = td.Fields.FirstOrDefault(f => f.Name == "astar");
        TypeDefinition astarTd = module.GetType("AstarPath");
        FieldDefinition fData = astarTd != null ? astarTd.Fields.FirstOrDefault(f => f.Name == "data") : null;
        MethodReference dequeue = FindCallContains(m, "IndexedQueue`1<Pathfinding.AstarWorkItem>::Dequeue()");
        MethodReference setInProg = FindCall(m, "System.Void Pathfinding.WorkItemProcessor::set_workItemsInProgressRightNow(System.Boolean)");
        MethodReference unlock = FindCall(m, "System.Void Pathfinding.AstarData::UnlockGraphStructure()");
        ExceptionHandler eh = m.Body.ExceptionHandlers.FirstOrDefault(h => h.HandlerType == ExceptionHandlerType.Catch);
        if (fWorkItems == null || fAstar == null || fData == null || dequeue == null || setInProg == null || unlock == null || eh == null)
        {
            errors.Add(Tag + ": WorkItemProcessor::ProcessWorkItems missing expected members");
            return 0;
        }

        MethodBody body = m.Body;
        Repairs.Cleanup.LongBranches(body);
        var insns = body.Instructions;
        int startIdx = insns.IndexOf(eh.HandlerStart);
        int endIdx = eh.HandlerEnd != null ? insns.IndexOf(eh.HandlerEnd) : insns.Count;
        NopRange(insns, startIdx + 1, endIdx);
        ILProcessor il = body.GetILProcessor();
        InsertSequenceAfter(il, insns[startIdx],
            il.Create(OpCodes.Ldarg_0),
            il.Create(OpCodes.Ldfld, fWorkItems),
            il.Create(OpCodes.Callvirt, dequeue),
            il.Create(OpCodes.Pop),
            il.Create(OpCodes.Ldarg_0),
            il.Create(OpCodes.Ldc_I4_0),
            il.Create(OpCodes.Callvirt, setInProg),
            il.Create(OpCodes.Ldarg_0),
            il.Create(OpCodes.Ldfld, fAstar),
            il.Create(OpCodes.Ldfld, fData),
            il.Create(OpCodes.Callvirt, unlock),
            il.Create(OpCodes.Rethrow)
        );
        DropLeadingNote(body);
        changed.Add(m);
        log.Add(Tag + " repaired WorkItemProcessor::ProcessWorkItems(bool)");
        return 1;
    }

    // Repairs all 0x180079D50 virtual thunks (slot 4L = GraphNode::UpdateRecursiveG, slot 11L = GraphNode::Open)
    // and TriangleMeshNode::Open's 0x180076740 (slot 18L = Path::GetConnectionSpecialCost).
    static int RepairGraphNodeVirtualThunks(ModuleDefinition module, ISet<MethodDefinition> changed,
                                            List<string> log, List<string> errors)
    {
        TypeDefinition gnTd = module.GetType("Pathfinding.GraphNode");
        TypeDefinition pathTd = module.GetType("Pathfinding.Path");
        TypeDefinition pnTd = module.GetType("Pathfinding.PathNode");
        if (gnTd == null || pathTd == null || pnTd == null)
        {
            errors.Add(Tag + ": GraphNode/Path/PathNode missing");
            return 0;
        }
        MethodDefinition mUpdateRecG = gnTd.Methods.FirstOrDefault(x => x.Name == "UpdateRecursiveG" && x.Parameters.Count == 3);
        MethodDefinition mOpen = gnTd.Methods.FirstOrDefault(x => x.Name == "Open" && x.Parameters.Count == 3);
        MethodDefinition mSpecCost = pathTd.Methods.FirstOrDefault(x => x.Name == "GetConnectionSpecialCost" && x.Parameters.Count == 3);
        FieldDefinition fCurrentR = pathTd.Fields.FirstOrDefault(f => f.Name == "currentR");
        FieldDefinition fPathHandler = pathTd.Fields.FirstOrDefault(f => f.Name == "pathHandler");
        FieldDefinition fPnNode = pnTd.Fields.FirstOrDefault(f => f.Name == "node");
        if (mUpdateRecG == null || mOpen == null || mSpecCost == null || fCurrentR == null || fPathHandler == null || fPnNode == null)
        {
            errors.Add(Tag + ": GraphNode/Path virtual thunk targets missing");
            return 0;
        }

        int total = 0;

        // Slot 4L (UpdateRecursiveG) sites: exact verified (type, method, (nodeLocalIdx, pathNodeLocalIdx)[])
        var slot4Specs = new[]
        {
            new { Type = "Pathfinding.MeshNode", Method = "UpdateRecursiveG", Pairs = new[] { new[] { 2, 3 } } },
            new { Type = "Pathfinding.LevelGridNode", Method = "UpdateRecursiveG", Pairs = new[] { new[] { 7, 8 } } },
            new { Type = "Pathfinding.LevelGridNode", Method = "Open", Pairs = new[] { new[] { 9, 10 } } },
            new { Type = "Pathfinding.GridNode", Method = "UpdateRecursiveG", Pairs = new[] { new[] { 8, 9 }, new[] { 13, 14 } } },
            new { Type = "Pathfinding.GridNode", Method = "Open", Pairs = new[] { new[] { 7, 8 } } },
            new { Type = "Pathfinding.GridNodeBase", Method = "UpdateRecursiveG", Pairs = new[] { new[] { 4, 5 } } },
            new { Type = "Pathfinding.GridNodeBase", Method = "Open", Pairs = new[] { new[] { 4, 5 } } },
            new { Type = "Pathfinding.PointNode", Method = "UpdateRecursiveG", Pairs = new[] { new[] { 5, 6 } } },
            new { Type = "Pathfinding.PointNode", Method = "Open", Pairs = new[] { new[] { 4, 8 } } },
            new { Type = "Pathfinding.TriangleMeshNode", Method = "UpdateRecursiveG", Pairs = new[] { new[] { 3, 4 } } },
            new { Type = "Pathfinding.TriangleMeshNode", Method = "Open", Pairs = new[] { new[] { 4, 6 } } },
        };

        foreach (var spec in slot4Specs)
        {
            MethodDefinition m = FindMethod(module, spec.Type, spec.Method, 3);
            if (m == null) { errors.Add(Tag + ": missing " + spec.Type + "::" + spec.Method); continue; }
            MethodBody body = m.Body;
            Repairs.Cleanup.LongBranches(body);
            var insns = body.Instructions;
            ILProcessor il = body.GetILProcessor();

            int siteIdx = 0;
            int specCostHits = 0;
            for (int i = 0; i + 1 < insns.Count; i++)
            {
                if (insns[i].OpCode == OpCodes.Ldstr &&
                    ((string)insns[i].Operand).StartsWith("__native_0x180079D50(4L,") &&
                    IsRewindCall(insns[i + 1], "Effect"))
                {
                    if (siteIdx >= spec.Pairs.Length)
                    {
                        errors.Add(Tag + ": extra 0x180079D50(4L) site in " + spec.Type + "::" + spec.Method);
                        break;
                    }
                    int nodeIdx = spec.Pairs[siteIdx][0];
                    int pnIdx = spec.Pairs[siteIdx][1];
                    VariableDefinition vNode = body.Variables[nodeIdx];
                    VariableDefinition vPn = body.Variables[pnIdx];
                    if (vPn.VariableType.FullName != "Pathfinding.PathNode" ||
                        !vNode.VariableType.Name.EndsWith("Node"))
                    {
                        errors.Add(Tag + ": local type mismatch in " + spec.Type + "::" + spec.Method +
                            " V" + nodeIdx + "=" + vNode.VariableType.FullName + " V" + pnIdx + "=" + vPn.VariableType.FullName);
                        break;
                    }
                    Instruction anchor = insns[i];
                    NopRange(insns, i, i + 2);
                    InsertSequenceAfter(il, anchor,
                        il.Create(OpCodes.Ldloc, vNode),
                        il.Create(OpCodes.Ldarg_1),
                        il.Create(OpCodes.Ldloc, vPn),
                        il.Create(OpCodes.Ldarg_3),
                        il.Create(OpCodes.Callvirt, mUpdateRecG)
                    );
                    siteIdx++;
                }
                else if (spec.Type == "Pathfinding.TriangleMeshNode" && spec.Method == "Open" &&
                         insns[i].OpCode == OpCodes.Ldstr &&
                         ((string)insns[i].Operand).StartsWith("__native_0x180076740(18L,") &&
                         IsRewindCall(insns[i + 1], "Opaque"))
                {
                    // path.GetConnectionSpecialCost(this, V4 /*other*/, V5 /*cost*/) -> Int64 (for stloc.s V7; conv.i4)
                    VariableDefinition vOther = body.Variables[4];
                    VariableDefinition vCost = body.Variables[5];
                    if (vOther.VariableType.FullName != "Pathfinding.GraphNode" || vCost.VariableType.FullName != "System.UInt32")
                    {
                        errors.Add(Tag + ": TriangleMeshNode::Open unexpected V4/V5 types");
                        break;
                    }
                    Instruction anchor = insns[i];
                    NopRange(insns, i, i + 2);
                    InsertSequenceAfter(il, anchor,
                        il.Create(OpCodes.Ldarg_1),
                        il.Create(OpCodes.Ldarg_0),
                        il.Create(OpCodes.Ldloc, vOther),
                        il.Create(OpCodes.Ldloc, vCost),
                        il.Create(OpCodes.Callvirt, mSpecCost),
                        il.Create(OpCodes.Conv_U8)
                    );
                    specCostHits++;
                }
            }
            if (siteIdx != spec.Pairs.Length || (spec.Type == "Pathfinding.TriangleMeshNode" && spec.Method == "Open" && specCostHits != 1))
            {
                errors.Add(Tag + ": " + spec.Type + "::" + spec.Method + " expected " + spec.Pairs.Length + " slot4 site(s), patched " + siteIdx);
                continue;
            }
            DropLeadingNote(body);
            changed.Add(m);
            total++;
        }

        // Slot 11L (GraphNode::Open) sites across all 5 Path::CalculateStep(long) implementations
        string[] stepTypes =
        {
            "Pathfinding.ABPath",
            "Pathfinding.ConstantPath",
            "Pathfinding.MultiTargetPath",
            "Pathfinding.RandomPath",
            "Pathfinding.XPath",
        };
        foreach (string tname in stepTypes)
        {
            MethodDefinition m = FindMethod(module, tname, "CalculateStep", 1);
            if (m == null) { errors.Add(Tag + ": missing " + tname + "::CalculateStep"); continue; }
            MethodBody body = m.Body;
            Repairs.Cleanup.LongBranches(body);
            var insns = body.Instructions;
            ILProcessor il = body.GetILProcessor();

            int hits = 0;
            for (int i = 0; i + 1 < insns.Count; i++)
            {
                if (insns[i].OpCode == OpCodes.Ldstr &&
                    ((string)insns[i].Operand).StartsWith("__native_0x180079D50(11L,") &&
                    IsRewindCall(insns[i + 1], "Effect"))
                {
                    Instruction anchor = insns[i];
                    NopRange(insns, i, i + 2);
                    // currentR.node.Open(this, currentR, pathHandler);
                    InsertSequenceAfter(il, anchor,
                        il.Create(OpCodes.Ldarg_0),
                        il.Create(OpCodes.Ldfld, fCurrentR),
                        il.Create(OpCodes.Ldfld, fPnNode),
                        il.Create(OpCodes.Ldarg_0),
                        il.Create(OpCodes.Ldarg_0),
                        il.Create(OpCodes.Ldfld, fCurrentR),
                        il.Create(OpCodes.Ldarg_0),
                        il.Create(OpCodes.Ldfld, fPathHandler),
                        il.Create(OpCodes.Callvirt, mOpen)
                    );
                    hits++;
                    break;
                }
            }
            if (hits != 1)
            {
                errors.Add(Tag + ": " + tname + "::CalculateStep expected 1 slot11 site, found " + hits);
                continue;
            }
            DropLeadingNote(body);
            changed.Add(m);
            total++;
        }

        if (total > 0) log.Add(Tag + " repaired " + total + " GraphNode/Path virtual thunk methods (0x180079D50 / 0x180076740)");
        return total;
    }

    static bool ReplaceUndefinedFloatPattern(MethodBody body, int startIndex, params Instruction[] replacement)
    {
        var insns = body.Instructions;
        // Match: ldstr "__undefined()"; call Opaque<Int32>; call BitConverter.GetBytes(Int32); ldc.i4.0; call BitConverter.ToSingle(Byte[],Int32)
        if (startIndex + 4 >= insns.Count) return false;
        if (insns[startIndex].OpCode != OpCodes.Ldstr || (string)insns[startIndex].Operand != "__undefined()") return false;
        if (!IsRewindCall(insns[startIndex + 1], "Opaque")) return false;
        var mrGet = insns[startIndex + 2].Operand as MethodReference;
        var mrTo = insns[startIndex + 4].Operand as MethodReference;
        if (mrGet == null || mrGet.Name != "GetBytes" || mrTo == null || mrTo.Name != "ToSingle") return false;

        Instruction anchor = insns[startIndex];
        NopRange(insns, startIndex, startIndex + 5);
        InsertSequenceAfter(body.GetILProcessor(), anchor, replacement);
        return true;
    }

    static int RepairGridGraph(ModuleDefinition module, ISet<MethodDefinition> changed,
                               List<string> log, List<string> errors)
    {
        TypeDefinition ggTd = module.GetType("Pathfinding.GridGraph");
        if (ggTd == null) { errors.Add(Tag + ": no Pathfinding.GridGraph"); return 0; }

        FieldDefinition fIsoAngle = ggTd.Fields.FirstOrDefault(f => f.Name == "isometricAngle");
        FieldDefinition fMaxSlope = ggTd.Fields.FirstOrDefault(f => f.Name == "maxSlope");
        MethodDefinition mRecalcCell = ggTd.Methods.FirstOrDefault(x => x.Name == "RecalculateCell" && x.Parameters.Count == 4);
        TypeDefinition guoTd = module.GetType("Pathfinding.GraphUpdateObject");
        FieldDefinition fResetPen = guoTd != null ? guoTd.Fields.FirstOrDefault(f => f.Name == "resetPenaltyOnPhysics") : null;
        if (fIsoAngle == null || fMaxSlope == null || mRecalcCell == null || fResetPen == null)
        {
            errors.Add(Tag + ": GridGraph missing expected fields/methods");
            return 0;
        }

        MethodReference mathCos = MakeMathUnary(module, "Cos");
        MethodReference mathSqrt = MakeMathUnary(module, "Sqrt");
        MethodReference mathAtan = MakeMathUnary(module, "Atan");
        int total = 0;

        // 1. GridGraph::.cctor(): StandardIsometricAngle = 90f - (float)Math.Atan(1.0 / Math.Sqrt(2.0)) * 57.29578f
        {
            MethodDefinition m = ggTd.Methods.FirstOrDefault(x => x.Name == ".cctor" && x.HasBody);
            if (m == null) { errors.Add(Tag + ": no GridGraph::.cctor"); }
            else
            {
                MethodBody body = m.Body;
                Repairs.Cleanup.LongBranches(body);
                var insns = body.Instructions;
                int nativeIdx = -1;
                for (int i = 0; i + 1 < insns.Count; i++)
                {
                    if (insns[i].OpCode == OpCodes.Ldstr && ((string)insns[i].Operand).StartsWith("__native_0x180258B18(") &&
                        IsRewindCall(insns[i + 1], "Effect"))
                    {
                        nativeIdx = i;
                        break;
                    }
                }
                int undefIdx = -1;
                for (int i = Math.Max(0, nativeIdx); i < insns.Count; i++)
                {
                    if (insns[i].OpCode == OpCodes.Ldstr && (string)insns[i].Operand == "__undefined()")
                    {
                        undefIdx = i;
                        break;
                    }
                }
                if (nativeIdx < 0 || undefIdx < 0)
                {
                    errors.Add(Tag + ": GridGraph::.cctor missing expected 0x180258B18 / __undefined");
                }
                else
                {
                    // NOP Note + dead ldftn/sqrt/native prefix up through Effect
                    NopRange(insns, 0, nativeIdx + 2);
                    ILProcessor il = body.GetILProcessor();
                    if (!ReplaceUndefinedFloatPattern(body, undefIdx,
                        il.Create(OpCodes.Ldc_R8, 1.0),
                        il.Create(OpCodes.Ldc_R8, 2.0),
                        il.Create(OpCodes.Call, mathSqrt),
                        il.Create(OpCodes.Div),
                        il.Create(OpCodes.Call, mathAtan),
                        il.Create(OpCodes.Conv_R4)))
                    {
                        errors.Add(Tag + ": GridGraph::.cctor failed replacing __undefined float");
                    }
                    else
                    {
                        changed.Add(m);
                        total++;
                    }
                }
            }
        }

        // 2. GridGraph::CalculateTransform(): replace 0x180257270 + __undefined with (float)Math.Cos(isometricAngle * 0.017453292f)
        {
            MethodDefinition m = ggTd.Methods.FirstOrDefault(x => x.Name == "CalculateTransform" && x.HasBody);
            if (m == null) { errors.Add(Tag + ": no GridGraph::CalculateTransform"); }
            else
            {
                MethodBody body = m.Body;
                Repairs.Cleanup.LongBranches(body);
                var insns = body.Instructions;
                int hits = 0;
                ILProcessor il = body.GetILProcessor();
                for (int i = 0; i + 6 < insns.Count; i++)
                {
                    if (insns[i].OpCode == OpCodes.Ldstr && ((string)insns[i].Operand).StartsWith("__native_0x180257270(") &&
                        IsRewindCall(insns[i + 1], "Effect"))
                    {
                        NopRange(insns, i, i + 2);
                        if (ReplaceUndefinedFloatPattern(body, i + 2,
                            il.Create(OpCodes.Ldarg_0),
                            il.Create(OpCodes.Ldfld, fIsoAngle),
                            il.Create(OpCodes.Ldc_R4, 0.017453292f),
                            il.Create(OpCodes.Mul),
                            il.Create(OpCodes.Conv_R8),
                            il.Create(OpCodes.Call, mathCos),
                            il.Create(OpCodes.Conv_R4)))
                        {
                            hits++;
                            break;
                        }
                    }
                }
                if (hits != 1) errors.Add(Tag + ": GridGraph::CalculateTransform expected 1 cos site, found " + hits);
                else { DropLeadingNote(body); changed.Add(m); total++; }
            }
        }

        // 3. GridGraph::RecalculateCell(int, int, bool, bool): replace 0x180257270 + __undefined with (float)Math.Cos(maxSlope * 0.017453292f)
        {
            MethodDefinition m = mRecalcCell;
            MethodBody body = m.Body;
            Repairs.Cleanup.LongBranches(body);
            var insns = body.Instructions;
            int hits = 0;
            ILProcessor il = body.GetILProcessor();
            for (int i = 0; i + 7 < insns.Count; i++)
            {
                if (insns[i].OpCode == OpCodes.Ldstr && ((string)insns[i].Operand).StartsWith("__native_0x180257270(") &&
                    IsRewindCall(insns[i + 1], "Effect"))
                {
                    NopRange(insns, i, i + 2);
                    // Look ahead up to 4 instructions for __undefined()
                    for (int k = i + 2; k < Math.Min(insns.Count, i + 6); k++)
                    {
                        if (insns[k].OpCode == OpCodes.Ldstr && (string)insns[k].Operand == "__undefined()")
                        {
                            if (ReplaceUndefinedFloatPattern(body, k,
                                il.Create(OpCodes.Ldarg_0),
                                il.Create(OpCodes.Ldfld, fMaxSlope),
                                il.Create(OpCodes.Ldc_R4, 0.017453292f),
                                il.Create(OpCodes.Mul),
                                il.Create(OpCodes.Conv_R8),
                                il.Create(OpCodes.Call, mathCos),
                                il.Create(OpCodes.Conv_R4)))
                            {
                                hits++;
                            }
                            break;
                        }
                    }
                    break;
                }
            }
            if (hits != 1) errors.Add(Tag + ": GridGraph::RecalculateCell expected 1 cos site, found " + hits);
            else { DropLeadingNote(body); changed.Add(m); total++; }
        }

        // 4. GridGraph::Pathfinding.IUpdatableGraph.UpdateArea(GraphUpdateObject):
        //    replace 0x1800EBE20(40L, this, x, z) inside if (o.updatePhysics && !o.modifyWalkability) with
        //    this.RecalculateCell(x /*V6*/, z /*V5*/, o.resetPenaltyOnPhysics, false).
        {
            MethodDefinition m = ggTd.Methods.FirstOrDefault(x => x.Name == "Pathfinding.IUpdatableGraph.UpdateArea" && x.HasBody);
            if (m == null) { errors.Add(Tag + ": no GridGraph::IUpdatableGraph.UpdateArea"); }
            else
            {
                MethodBody body = m.Body;
                Repairs.Cleanup.LongBranches(body);
                var insns = body.Instructions;
                int hits = 0;
                ILProcessor il = body.GetILProcessor();
                for (int i = 2; i + 1 < insns.Count; i++)
                {
                    if (insns[i].OpCode == OpCodes.Ldstr && ((string)insns[i].Operand).StartsWith("__native_0x1800EBE20(40L,") &&
                        IsRewindCall(insns[i + 1], "Effect"))
                    {
                        VariableDefinition vZ = body.Variables[5];
                        VariableDefinition vX = body.Variables[6];
                        if (vZ.VariableType.FullName != "System.Int32" || vX.VariableType.FullName != "System.Int32")
                        {
                            errors.Add(Tag + ": GridGraph::UpdateArea unexpected V5/V6 types");
                            break;
                        }
                        Instruction anchor = insns[i];
                        NopRange(insns, i, i + 2);
                        InsertSequenceAfter(il, anchor,
                            il.Create(OpCodes.Ldarg_0),
                            il.Create(OpCodes.Ldloc, vX),
                            il.Create(OpCodes.Ldloc, vZ),
                            il.Create(OpCodes.Ldarg_1),
                            il.Create(OpCodes.Ldfld, fResetPen),
                            il.Create(OpCodes.Ldc_I4_0),
                            il.Create(OpCodes.Callvirt, mRecalcCell)
                        );
                        hits++;
                        break;
                    }
                }
                if (hits != 1) errors.Add(Tag + ": GridGraph::UpdateArea expected 1 0x1800EBE20 site, found " + hits);
                else { DropLeadingNote(body); changed.Add(m); total++; }
            }
        }

        if (total > 0) log.Add(Tag + " repaired GridGraph (" + total + " methods)");
        return total;
    }

    // Collapses Rewind's unrecovered interface-vtable scan loop right before a clean callvirt.
    static int CollapseVtableScanLoop(MethodDefinition m, string callvirtTargetName,
                                      ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        MethodBody body = m.Body;
        Repairs.Cleanup.LongBranches(body);
        var insns = body.Instructions;

        // Find the clean callvirt
        int callIdx = -1;
        for (int i = 0; i < insns.Count; i++)
        {
            var mr = insns[i].Operand as MethodReference;
            if (insns[i].OpCode == OpCodes.Callvirt && mr != null && mr.FullName.Contains(callvirtTargetName))
            {
                callIdx = i;
                break;
            }
        }
        if (callIdx < 0)
        {
            errors.Add(Tag + ": " + m.FullName + " missing clean callvirt " + callvirtTargetName);
            return 0;
        }

        // Find start of scan loop: ldstr "__undefined()"; call Opaque<Int16> preceding callIdx
        int loopStart = -1;
        for (int i = callIdx - 1; i >= Math.Max(0, callIdx - 45); i--)
        {
            if (insns[i].OpCode == OpCodes.Ldstr && (string)insns[i].Operand == "__undefined()" &&
                i + 1 < insns.Count && IsRewindCall(insns[i + 1], "Opaque"))
            {
                // Keep walking back to find the FIRST __undefined() of the two in the scan loop
                loopStart = i;
            }
        }
        if (loopStart < 0)
        {
            errors.Add(Tag + ": " + m.FullName + " missing vtable scan loop start");
            return 0;
        }

        // Find the first instruction of the clean call sequence (the target of the first brtrue in the scan loop)
        Instruction cleanTarget = null;
        for (int i = loopStart; i < callIdx; i++)
        {
            if (insns[i].OpCode == OpCodes.Brtrue || insns[i].OpCode == OpCodes.Brtrue_S)
            {
                cleanTarget = (Instruction)insns[i].Operand;
                break;
            }
        }
        if (cleanTarget == null)
        {
            errors.Add(Tag + ": " + m.FullName + " missing cleanTarget in vtable scan loop");
            return 0;
        }
        int cleanIdx = insns.IndexOf(cleanTarget);

        // Find the __call_indirect branch right after the clean call block
        int indirectStart = -1;
        int indirectEnd = -1;
        for (int i = callIdx + 1; i < Math.Min(insns.Count, callIdx + 20); i++)
        {
            if (insns[i].OpCode == OpCodes.Ldstr && ((string)insns[i].Operand).StartsWith("__call_indirect("))
            {
                indirectStart = i;
                // Walk forward to the terminating br/br.s of the indirect branch
                for (int k = i + 1; k < Math.Min(insns.Count, i + 10); k++)
                {
                    if (insns[k].OpCode == OpCodes.Br || insns[k].OpCode == OpCodes.Br_S)
                    {
                        indirectEnd = k + 1;
                        break;
                    }
                }
                break;
            }
        }
        if (cleanIdx < 0 || cleanIdx > callIdx || indirectStart < 0 || indirectEnd < 0)
        {
            errors.Add(Tag + ": " + m.FullName + " unexpected vtable scan loop structure");
            return 0;
        }

        // NOP the scan loop up to cleanIdx (so execution falls straight into cleanTarget) and NOP the dead __call_indirect branch
        NopRange(insns, loopStart, cleanIdx);
        NopRange(insns, indirectStart, indirectEnd);
        DropLeadingNote(body);
        changed.Add(m);
        log.Add(Tag + " repaired " + m.DeclaringType.Name + "::" + m.Name + " (collapsed vtable scan loop)");
        return 1;
    }

    static int RepairRvoControllerOnEnable(ModuleDefinition module, ISet<MethodDefinition> changed,
                                           List<string> log, List<string> errors)
    {
        MethodDefinition m = FindMethod(module, "Pathfinding.RVO.RVOController", "OnEnable", 0);
        if (m == null) { errors.Add(Tag + ": no RVOController::OnEnable"); return 0; }
        return CollapseVtableScanLoop(m, "IAgent::set_PreCalculationCallback", changed, log, errors);
    }

    static int RepairAIPathOnPathComplete(ModuleDefinition module, ISet<MethodDefinition> changed,
                                          List<string> log, List<string> errors)
    {
        MethodDefinition m = FindMethod(module, "Pathfinding.AIPath", "OnPathComplete", 1);
        if (m == null) { errors.Add(Tag + ": no AIPath::OnPathComplete"); return 0; }
        return CollapseVtableScanLoop(m, "ITransformedGraph::get_transform", changed, log, errors);
    }

    static int RepairAIPathMovementUpdateInternal(ModuleDefinition module, ISet<MethodDefinition> changed,
                                                  List<string> log, List<string> errors)
    {
        TypeDefinition aiPathTd = module.GetType("Pathfinding.AIPath");
        TypeDefinition aiBaseTd = module.GetType("Pathfinding.AIBase");
        TypeDefinition movUtilTd = module.GetType("Pathfinding.Util.MovementUtilities");
        if (aiPathTd == null || aiBaseTd == null || movUtilTd == null)
        {
            errors.Add(Tag + ": AIPath/AIBase/MovementUtilities missing");
            return 0;
        }
        MethodDefinition m = aiPathTd.Methods.FirstOrDefault(x => x.Name == "MovementUpdateInternal" && x.Parameters.Count == 3 && x.HasBody);
        if (m == null) { errors.Add(Tag + ": no AIPath::MovementUpdateInternal"); return 0; }

        // Gather exact fields & methods
        FieldDefinition fMaxAcc = aiPathTd.Fields.FirstOrDefault(f => f.Name == "maxAcceleration");
        FieldDefinition fInterp = aiPathTd.Fields.FirstOrDefault(f => f.Name == "interpolator");
        FieldDefinition fPickDist = aiPathTd.Fields.FirstOrDefault(f => f.Name == "pickNextWaypointDist");
        FieldDefinition fEndDist = aiPathTd.Fields.FirstOrDefault(f => f.Name == "endReachedDistance");
        FieldDefinition fWhenClose = aiPathTd.Fields.FirstOrDefault(f => f.Name == "whenCloseToDestination");
        FieldDefinition fSlowDist = aiPathTd.Fields.FirstOrDefault(f => f.Name == "slowdownDistance");
        FieldDefinition fSlowNotFacing = aiPathTd.Fields.FirstOrDefault(f => f.Name == "slowWhenNotFacingTarget");

        FieldDefinition fMaxSpeed = aiBaseTd.Fields.FirstOrDefault(f => f.Name == "maxSpeed");
        FieldDefinition fUpdPos = aiBaseTd.Fields.FirstOrDefault(f => f.Name == "updatePosition");
        FieldDefinition fUpdRot = aiBaseTd.Fields.FirstOrDefault(f => f.Name == "updateRotation");
        FieldDefinition fTr = aiBaseTd.Fields.FirstOrDefault(f => f.Name == "tr");
        FieldDefinition fSimPos = aiBaseTd.Fields.FirstOrDefault(f => f.Name == "simulatedPosition");
        FieldDefinition fSimRot = aiBaseTd.Fields.FirstOrDefault(f => f.Name == "simulatedRotation");
        FieldDefinition fMovPlane = aiBaseTd.Fields.FirstOrDefault(f => f.Name == "movementPlane");
        FieldDefinition fOrient = aiBaseTd.Fields.FirstOrDefault(f => f.Name == "orientation");
        FieldDefinition fVel2D = aiBaseTd.Fields.FirstOrDefault(f => f.Name == "velocity2D");
        FieldDefinition fRotSpeed = aiPathTd.Fields.FirstOrDefault(f => f.Name == "rotationSpeed")
                                    ?? aiBaseTd.Fields.FirstOrDefault(f => f.Name == "rotationSpeed");
        FieldDefinition fEnableRot = aiBaseTd.Fields.FirstOrDefault(f => f.Name == "enableRotation");
        FieldDefinition fRvoCtrl = aiBaseTd.Fields.FirstOrDefault(f => f.Name == "rvoController");
        FieldDefinition fLastDeltaPos = aiBaseTd.Fields.FirstOrDefault(f => f.Name == "lastDeltaPosition");
        FieldDefinition fLastDeltaTime = aiBaseTd.Fields.FirstOrDefault(f => f.Name == "lastDeltaTime");
        FieldDefinition fVertVel = aiBaseTd.Fields.FirstOrDefault(f => f.Name == "verticalVelocity");

        MethodDefinition mApplyGravity = aiBaseTd.Methods.FirstOrDefault(x => x.Name == "ApplyGravity" && x.Parameters.Count == 1);
        MethodDefinition mCalcDelta = aiBaseTd.Methods.FirstOrDefault(x => x.Name == "CalculateDeltaToMoveThisFrame" && x.Parameters.Count == 3);
        MethodDefinition mCalcRot = aiPathTd.Methods.FirstOrDefault(x => x.Name == "CalculateNextRotation" && x.Parameters.Count == 2);
        MethodDefinition mGetSteer = aiPathTd.Methods.FirstOrDefault(x => x.Name == "get_steeringTarget");
        MethodDefinition mGetReachedEnd = aiPathTd.Methods.FirstOrDefault(x => x.Name == "get_reachedEndOfPath");
        MethodDefinition mSetReachedEnd = aiPathTd.Methods.FirstOrDefault(x => x.Name == "set_reachedEndOfPath");
        MethodDefinition mOnTargetReached = aiPathTd.Methods.FirstOrDefault(x => x.Name == "OnTargetReached");
        MethodDefinition mGetIsStopped = aiBaseTd.Methods.FirstOrDefault(x => x.Name == "get_isStopped");
        MethodDefinition mGetReachedDest = aiPathTd.Methods.FirstOrDefault(x => x.Name == "get_reachedDestination");
        MethodDefinition mCalcAccel = movUtilTd.Methods.FirstOrDefault(x => x.Name == "CalculateAccelerationToReachPoint");
        MethodDefinition mClampVel = movUtilTd.Methods.FirstOrDefault(x => x.Name == "ClampVelocity");

        // Reuse existing UnityEngine / Pathfinding references already in the method body
        MethodReference trGetPos = FindCall(m, "UnityEngine.Vector3 UnityEngine.Transform::get_position()");
        MethodReference trGetRot = FindCall(m, "UnityEngine.Quaternion UnityEngine.Transform::get_rotation()");
        MethodReference moveCircle = FindCall(m, "System.Void Pathfinding.Util.PathInterpolator::MoveToCircleIntersection2D(UnityEngine.Vector3,System.Single,Pathfinding.Util.IMovementPlane)");
        MethodReference toPlane1 = FindCall(m, "UnityEngine.Vector2 Pathfinding.Util.IMovementPlane::ToPlane(UnityEngine.Vector3)");
        MethodReference toWorld = FindCall(m, "UnityEngine.Vector3 Pathfinding.Util.IMovementPlane::ToWorld(UnityEngine.Vector2,System.Single)");
        MethodReference v2Mag = FindCall(m, "System.Single UnityEngine.Vector2::get_magnitude()");
        MethodReference v2Norm = FindCall(m, "UnityEngine.Vector2 UnityEngine.Vector2::get_normalized()");
        MethodReference v2Clamp = FindCall(m, "UnityEngine.Vector2 UnityEngine.Vector2::ClampMagnitude(UnityEngine.Vector2,System.Single)");
        MethodReference interpRem = FindCall(m, "System.Single Pathfinding.Util.PathInterpolator::get_remainingDistance()");
        MethodReference interpValid = FindCall(m, "System.Boolean Pathfinding.Util.PathInterpolator::get_valid()");
        MethodReference mathfMax = FindCall(m, "System.Single UnityEngine.Mathf::Max(System.Single,System.Single)");
        MethodReference v3Up = FindCall(m, "UnityEngine.Vector3 UnityEngine.Vector3::get_up()");
        MethodReference v3Fwd = FindCall(m, "UnityEngine.Vector3 UnityEngine.Vector3::get_forward()");
        MethodReference qMulV3 = FindCall(m, "UnityEngine.Vector3 UnityEngine.Quaternion::op_Multiply(UnityEngine.Quaternion,UnityEngine.Vector3)");
        MethodReference objNeq = FindCall(m, "System.Boolean UnityEngine.Object::op_Inequality(UnityEngine.Object,UnityEngine.Object)");
        MethodReference behEnabled = FindCall(m, "System.Boolean UnityEngine.Behaviour::get_enabled()");
        MethodReference rvoSetTarget = FindCall(m, "System.Void Pathfinding.RVO.RVOController::SetTarget(UnityEngine.Vector3,System.Single,System.Single)");

        if (fMaxAcc == null || fInterp == null || fPickDist == null || fEndDist == null || fWhenClose == null ||
            fSlowDist == null || fSlowNotFacing == null || fMaxSpeed == null || fUpdPos == null || fUpdRot == null ||
            fTr == null || fSimPos == null || fSimRot == null || fMovPlane == null || fOrient == null ||
            fVel2D == null || fRotSpeed == null || fEnableRot == null || fRvoCtrl == null || fLastDeltaPos == null ||
            fLastDeltaTime == null || fVertVel == null || mApplyGravity == null || mCalcDelta == null || mCalcRot == null ||
            mGetSteer == null || mGetReachedEnd == null || mSetReachedEnd == null || mOnTargetReached == null ||
            mGetIsStopped == null || mGetReachedDest == null || mCalcAccel == null || mClampVel == null ||
            trGetPos == null || trGetRot == null || moveCircle == null || toPlane1 == null || toWorld == null ||
            v2Mag == null || v2Norm == null || v2Clamp == null || interpRem == null || interpValid == null ||
            mathfMax == null || v3Up == null || v3Fwd == null || qMulV3 == null || objNeq == null ||
            behEnabled == null || rvoSetTarget == null)
        {
            errors.Add(Tag + ": AIPath::MovementUpdateInternal missing expected refs");
            return 0;
        }

        TypeReference v3Type = fSimPos.FieldType;
        TypeReference v2Type = fVel2D.FieldType;
        var v3Sub = new MethodReference("op_Subtraction", v3Type, v3Type) { HasThis = false };
        v3Sub.Parameters.Add(new ParameterDefinition(v3Type));
        v3Sub.Parameters.Add(new ParameterDefinition(v3Type));
        var v3Add = new MethodReference("op_Addition", v3Type, v3Type) { HasThis = false };
        v3Add.Parameters.Add(new ParameterDefinition(v3Type));
        v3Add.Parameters.Add(new ParameterDefinition(v3Type));
        var v2Add = new MethodReference("op_Addition", v2Type, v2Type) { HasThis = false };
        v2Add.Parameters.Add(new ParameterDefinition(v2Type));
        v2Add.Parameters.Add(new ParameterDefinition(v2Type));
        var v2Sub = new MethodReference("op_Subtraction", v2Type, v2Type) { HasThis = false };
        v2Sub.Parameters.Add(new ParameterDefinition(v2Type));
        v2Sub.Parameters.Add(new ParameterDefinition(v2Type));
        var v2Mul = new MethodReference("op_Multiply", v2Type, v2Type) { HasThis = false };
        v2Mul.Parameters.Add(new ParameterDefinition(v2Type));
        v2Mul.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
        MethodReference mathSqrt = MakeMathUnary(module, "Sqrt");

        // Clean full rewrite (fixes all 4 __struct_bits gaps, currentPosition corruption, and Vector3/Quaternion local reuse)
        m.Body = new MethodBody(m) { InitLocals = true };
        var vAcc = new VariableDefinition(module.TypeSystem.Single);
        var vCurPos = new VariableDefinition(v3Type);
        var vDir = new VariableDefinition(v2Type);
        var vDistEnd = new VariableDefinition(module.TypeSystem.Single);
        var vPrevReached = new VariableDefinition(module.TypeSystem.Boolean);
        var vForwards = new VariableDefinition(v2Type);
        var vStopped = new VariableDefinition(module.TypeSystem.Boolean);
        var vSlowdown = new VariableDefinition(module.TypeSystem.Single);
        var vDeltaPos = new VariableDefinition(v2Type);
        var vRvoTarget = new VariableDefinition(v3Type);
        var vTmpV2 = new VariableDefinition(v2Type);
        m.Body.Variables.Add(vAcc);
        m.Body.Variables.Add(vCurPos);
        m.Body.Variables.Add(vDir);
        m.Body.Variables.Add(vDistEnd);
        m.Body.Variables.Add(vPrevReached);
        m.Body.Variables.Add(vForwards);
        m.Body.Variables.Add(vStopped);
        m.Body.Variables.Add(vSlowdown);
        m.Body.Variables.Add(vDeltaPos);
        m.Body.Variables.Add(vRvoTarget);
        m.Body.Variables.Add(vTmpV2);

        ILProcessor il = m.Body.GetILProcessor();

        // float currentAcceleration = maxAcceleration;
        // if (currentAcceleration < 0f) currentAcceleration *= -maxSpeed;
        Instruction afterAcc = il.Create(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fMaxAcc);
        il.Emit(OpCodes.Stloc, vAcc);
        il.Emit(OpCodes.Ldloc, vAcc);
        il.Emit(OpCodes.Ldc_R4, 0f);
        il.Emit(OpCodes.Bge_Un, afterAcc);
        il.Emit(OpCodes.Ldloc, vAcc);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fMaxSpeed);
        il.Emit(OpCodes.Neg);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Stloc, vAcc);

        // if (updatePosition) simulatedPosition = tr.position;
        Instruction afterUpdPos = il.Create(OpCodes.Ldarg_0);
        il.Append(afterAcc);
        il.Emit(OpCodes.Ldfld, fUpdPos);
        il.Emit(OpCodes.Brfalse, afterUpdPos);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fTr);
        il.Emit(OpCodes.Callvirt, trGetPos);
        il.Emit(OpCodes.Stfld, fSimPos);

        // if (updateRotation) simulatedRotation = tr.rotation;
        Instruction afterUpdRot = il.Create(OpCodes.Ldarg_0);
        il.Append(afterUpdPos);
        il.Emit(OpCodes.Ldfld, fUpdRot);
        il.Emit(OpCodes.Brfalse, afterUpdRot);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fTr);
        il.Emit(OpCodes.Callvirt, trGetRot);
        il.Emit(OpCodes.Stfld, fSimRot);

        // currentPosition = simulatedPosition;
        // interpolator.MoveToCircleIntersection2D(currentPosition, pickNextWaypointDist, movementPlane);
        il.Append(afterUpdRot);
        il.Emit(OpCodes.Ldfld, fSimPos);
        il.Emit(OpCodes.Stloc, vCurPos);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fInterp);
        il.Emit(OpCodes.Ldloc, vCurPos);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fPickDist);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fMovPlane);
        il.Emit(OpCodes.Callvirt, moveCircle);

        // dir = movementPlane.ToPlane(steeringTarget - currentPosition);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fMovPlane);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, mGetSteer);
        il.Emit(OpCodes.Ldloc, vCurPos);
        il.Emit(OpCodes.Call, v3Sub);
        il.Emit(OpCodes.Callvirt, toPlane1);
        il.Emit(OpCodes.Stloc, vDir);

        // distanceToEnd = dir.magnitude + Mathf.Max(0f, interpolator.remainingDistance);
        il.Emit(OpCodes.Ldloca, vDir);
        il.Emit(OpCodes.Call, v2Mag);
        il.Emit(OpCodes.Ldc_R4, 0f);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fInterp);
        il.Emit(OpCodes.Callvirt, interpRem);
        il.Emit(OpCodes.Call, mathfMax);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vDistEnd);

        // prevTargetReached = reachedEndOfPath;
        // reachedEndOfPath = distanceToEnd <= endReachedDistance && interpolator.valid;
        // if (!prevTargetReached && reachedEndOfPath) OnTargetReached();
        Instruction reachedFalse = il.Create(OpCodes.Ldc_I4_0);
        Instruction setReached = il.Create(OpCodes.Callvirt, mSetReachedEnd);
        Instruction afterReachedCb = il.Create(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, mGetReachedEnd);
        il.Emit(OpCodes.Stloc, vPrevReached);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, vDistEnd);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fEndDist);
        il.Emit(OpCodes.Bgt_Un, reachedFalse);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fInterp);
        il.Emit(OpCodes.Callvirt, interpValid);
        il.Emit(OpCodes.Br, setReached);
        il.Append(reachedFalse);
        il.Append(setReached);

        il.Emit(OpCodes.Ldloc, vPrevReached);
        il.Emit(OpCodes.Brtrue, afterReachedCb);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, mGetReachedEnd);
        il.Emit(OpCodes.Brfalse, afterReachedCb);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, mOnTargetReached);

        // forwards = movementPlane.ToPlane(simulatedRotation * (orientation == YAxisForward ? Vector3.up : Vector3.forward));
        Instruction useUp = il.Create(OpCodes.Call, v3Up);
        Instruction haveAxis = il.Create(OpCodes.Call, qMulV3);
        il.Append(afterReachedCb);
        il.Emit(OpCodes.Ldfld, fMovPlane);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fSimRot);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fOrient);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Beq, useUp);
        il.Emit(OpCodes.Call, v3Fwd);
        il.Emit(OpCodes.Br, haveAxis);
        il.Append(useUp);
        il.Append(haveAxis);
        il.Emit(OpCodes.Callvirt, toPlane1);
        il.Emit(OpCodes.Stloc, vForwards);

        // stopped = isStopped || (reachedDestination && whenCloseToDestination == CloseToDestinationMode.Stop);
        Instruction stoppedTrue = il.Create(OpCodes.Ldc_I4_1);
        Instruction stoppedFalse = il.Create(OpCodes.Ldc_I4_0);
        Instruction storeStopped = il.Create(OpCodes.Stloc, vStopped);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, mGetIsStopped);
        il.Emit(OpCodes.Brtrue, stoppedTrue);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, mGetReachedDest);
        il.Emit(OpCodes.Brfalse, stoppedFalse);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fWhenClose);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Beq, stoppedTrue);
        il.Append(stoppedFalse);
        il.Emit(OpCodes.Br, storeStopped);
        il.Append(stoppedTrue);
        il.Append(storeStopped);

        // if (interpolator.valid && !stopped) {
        //     slowdown = distanceToEnd < slowdownDistance ? (float)Math.Sqrt(distanceToEnd / slowdownDistance) : 1f;
        //     if (reachedEndOfPath && whenCloseToDestination == Stop) decelerate; else accelerate;
        // } else { slowdown = 1f; decelerate; }
        Instruction notValidOrStopped = il.Create(OpCodes.Ldc_R4, 1f);
        Instruction slowdownOne = il.Create(OpCodes.Ldc_R4, 1f);
        Instruction haveSlowdown = il.Create(OpCodes.Stloc, vSlowdown);
        Instruction decelerate = il.Create(OpCodes.Ldarg_0);
        Instruction afterVel = il.Create(OpCodes.Ldarg_0);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fInterp);
        il.Emit(OpCodes.Callvirt, interpValid);
        il.Emit(OpCodes.Brfalse, notValidOrStopped);
        il.Emit(OpCodes.Ldloc, vStopped);
        il.Emit(OpCodes.Brtrue, notValidOrStopped);

        il.Emit(OpCodes.Ldloc, vDistEnd);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fSlowDist);
        il.Emit(OpCodes.Bge_Un, slowdownOne);
        il.Emit(OpCodes.Ldloc, vDistEnd);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fSlowDist);
        il.Emit(OpCodes.Div);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Call, mathSqrt);
        il.Emit(OpCodes.Conv_R4);
        il.Emit(OpCodes.Br, haveSlowdown);
        il.Append(slowdownOne);
        il.Append(haveSlowdown);

        Instruction doAccel = il.Create(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, mGetReachedEnd);
        il.Emit(OpCodes.Brfalse, doAccel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fWhenClose);
        il.Emit(OpCodes.Brfalse, decelerate);

        // velocity2D += MovementUtilities.CalculateAccelerationToReachPoint(dir, dir.normalized * maxSpeed, velocity2D, currentAcceleration, rotationSpeed, maxSpeed, forwards) * deltaTime;
        il.Append(doAccel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fVel2D);
        il.Emit(OpCodes.Ldloc, vDir);
        il.Emit(OpCodes.Ldloca, vDir);
        il.Emit(OpCodes.Call, v2Norm);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fMaxSpeed);
        il.Emit(OpCodes.Call, v2Mul);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fVel2D);
        il.Emit(OpCodes.Ldloc, vAcc);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fRotSpeed);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fMaxSpeed);
        il.Emit(OpCodes.Ldloc, vForwards);
        il.Emit(OpCodes.Call, mCalcAccel);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, v2Mul);
        il.Emit(OpCodes.Call, v2Add);
        il.Emit(OpCodes.Stfld, fVel2D);
        il.Emit(OpCodes.Br, afterVel);

        il.Append(notValidOrStopped);
        il.Emit(OpCodes.Stloc, vSlowdown);
        // decelerate: velocity2D -= Vector2.ClampMagnitude(velocity2D, currentAcceleration * deltaTime);
        il.Append(decelerate);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fVel2D);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fVel2D);
        il.Emit(OpCodes.Ldloc, vAcc);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Call, v2Clamp);
        il.Emit(OpCodes.Call, v2Sub);
        il.Emit(OpCodes.Stfld, fVel2D);

        // velocity2D = MovementUtilities.ClampVelocity(velocity2D, maxSpeed, slowdown, slowWhenNotFacingTarget && enableRotation, forwards);
        Instruction slowFlagFalse = il.Create(OpCodes.Ldc_I4_0);
        Instruction callClamp = il.Create(OpCodes.Ldloc, vForwards);
        il.Append(afterVel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fVel2D);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fMaxSpeed);
        il.Emit(OpCodes.Ldloc, vSlowdown);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fSlowNotFacing);
        il.Emit(OpCodes.Brfalse, slowFlagFalse);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fEnableRot);
        il.Emit(OpCodes.Br, callClamp);
        il.Append(slowFlagFalse);
        il.Append(callClamp);
        il.Emit(OpCodes.Call, mClampVel);
        il.Emit(OpCodes.Stfld, fVel2D);

        // ApplyGravity(deltaTime);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, mApplyGravity);

        // if (rvoController != null && rvoController.enabled) {
        //     var rvoTarget = currentPosition + movementPlane.ToWorld(Vector2.ClampMagnitude(velocity2D, distanceToEnd), 0f);
        //     rvoController.SetTarget(rvoTarget, velocity2D.magnitude, maxSpeed);
        // }
        Instruction afterRvo = il.Create(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fRvoCtrl);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Call, objNeq);
        il.Emit(OpCodes.Brfalse, afterRvo);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fRvoCtrl);
        il.Emit(OpCodes.Callvirt, behEnabled);
        il.Emit(OpCodes.Brfalse, afterRvo);

        il.Emit(OpCodes.Ldloc, vCurPos);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fMovPlane);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fVel2D);
        il.Emit(OpCodes.Ldloc, vDistEnd);
        il.Emit(OpCodes.Call, v2Clamp);
        il.Emit(OpCodes.Ldc_R4, 0f);
        il.Emit(OpCodes.Callvirt, toWorld);
        il.Emit(OpCodes.Call, v3Add);
        il.Emit(OpCodes.Stloc, vRvoTarget);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fRvoCtrl);
        il.Emit(OpCodes.Ldloc, vRvoTarget);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fVel2D);
        il.Emit(OpCodes.Stloc, vTmpV2);
        il.Emit(OpCodes.Ldloca, vTmpV2);
        il.Emit(OpCodes.Call, v2Mag);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fMaxSpeed);
        il.Emit(OpCodes.Callvirt, rvoSetTarget);

        // deltaPosition = lastDeltaPosition = CalculateDeltaToMoveThisFrame(movementPlane.ToPlane(currentPosition), distanceToEnd, deltaTime);
        il.Append(afterRvo);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fMovPlane);
        il.Emit(OpCodes.Ldloc, vCurPos);
        il.Emit(OpCodes.Callvirt, toPlane1);
        il.Emit(OpCodes.Ldloc, vDistEnd);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, mCalcDelta);
        il.Emit(OpCodes.Stloc, vDeltaPos);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, vDeltaPos);
        il.Emit(OpCodes.Stfld, fLastDeltaPos);

        // nextPosition = currentPosition + movementPlane.ToWorld(deltaPosition, verticalVelocity * lastDeltaTime);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldloc, vCurPos);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fMovPlane);
        il.Emit(OpCodes.Ldloc, vDeltaPos);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fVertVel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fLastDeltaTime);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Callvirt, toWorld);
        il.Emit(OpCodes.Call, v3Add);
        il.Emit(OpCodes.Stobj, v3Type);

        // CalculateNextRotation(slowdown, out nextRotation);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, vSlowdown);
        il.Emit(OpCodes.Ldarg_3);
        il.Emit(OpCodes.Callvirt, mCalcRot);
        il.Emit(OpCodes.Ret);

        changed.Add(m);
        log.Add(Tag + " repaired AIPath::MovementUpdateInternal(float, out Vector3, out Quaternion)");
        return 1;
    }

    static int RepairMovementUtilitiesClampVelocity(ModuleDefinition module, ISet<MethodDefinition> changed,
                                                    List<string> log, List<string> errors)
    {
        MethodDefinition m = FindMethod(module, "Pathfinding.Util.MovementUtilities", "ClampVelocity", 5);
        if (m == null) { errors.Add(Tag + ": no MovementUtilities::ClampVelocity"); return 0; }

        MethodReference mathCos = MakeMathUnary(module, "Cos");
        MethodReference mathSin = MakeMathUnary(module, "Sin");
        MethodBody body = m.Body;
        Repairs.Cleanup.LongBranches(body);
        var insns = body.Instructions;

        VariableDefinition vAngle = body.Variables[8]; // V8: angle (Single)
        if (vAngle.VariableType.FullName != "System.Single")
        {
            errors.Add(Tag + ": MovementUtilities::ClampVelocity unexpected V8 type");
            return 0;
        }

        int nativeHits = 0;
        int undefHits = 0;
        ILProcessor il = body.GetILProcessor();
        for (int i = 0; i + 1 < insns.Count; i++)
        {
            if (insns[i].OpCode == OpCodes.Ldstr &&
                (((string)insns[i].Operand).StartsWith("__native_0x180257270(") ||
                 ((string)insns[i].Operand).StartsWith("__native_0x180256030(")) &&
                IsRewindCall(insns[i + 1], "Effect"))
            {
                NopRange(insns, i, i + 2);
                nativeHits++;
            }
            else if (insns[i].OpCode == OpCodes.Ldstr && (string)insns[i].Operand == "__undefined()")
            {
                // 1st __undefined() is sin(V8) (multiplied by V9 = sign), 2nd and 3rd are cos(V8)
                MethodReference trig = (undefHits == 0) ? mathSin : mathCos;
                if (ReplaceUndefinedFloatPattern(body, i,
                    il.Create(OpCodes.Ldloc, vAngle),
                    il.Create(OpCodes.Conv_R8),
                    il.Create(OpCodes.Call, trig),
                    il.Create(OpCodes.Conv_R4)))
                {
                    undefHits++;
                }
            }
        }
        if (nativeHits != 2 || undefHits != 3)
        {
            errors.Add(Tag + ": MovementUtilities::ClampVelocity expected 2 native + 3 undef, found " + nativeHits + "/" + undefHits);
            return 0;
        }
        DropLeadingNote(body);
        changed.Add(m);
        log.Add(Tag + " repaired MovementUtilities::ClampVelocity");
        return 1;
    }

    static int RepairInt2Operators(ModuleDefinition module, ISet<MethodDefinition> changed,
                                   List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType("Pathfinding.Int2");
        if (td == null) { errors.Add(Tag + ": no Pathfinding.Int2"); return 0; }
        FieldDefinition fX = td.Fields.FirstOrDefault(f => f.Name == "x");
        FieldDefinition fY = td.Fields.FirstOrDefault(f => f.Name == "y");
        MethodDefinition ctor = td.Methods.FirstOrDefault(x => x.IsConstructor && !x.IsStatic && x.Parameters.Count == 2);
        MethodDefinition opAdd = td.Methods.FirstOrDefault(x => x.Name == "op_Addition" && x.HasBody);
        MethodDefinition opSub = td.Methods.FirstOrDefault(x => x.Name == "op_Subtraction" && x.HasBody);
        if (fX == null || fY == null || ctor == null || opAdd == null || opSub == null)
        {
            errors.Add(Tag + ": Pathfinding.Int2 missing expected members");
            return 0;
        }

        MethodDefinition[] ops = { opAdd, opSub };
        OpCode[] codes = { OpCodes.Add, OpCodes.Sub };
        for (int k = 0; k < 2; k++)
        {
            MethodDefinition m = ops[k];
            m.Body = new MethodBody(m) { InitLocals = true };
            ILProcessor il = m.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarga_S, m.Parameters[0]);
            il.Emit(OpCodes.Ldfld, fX);
            il.Emit(OpCodes.Ldarga_S, m.Parameters[1]);
            il.Emit(OpCodes.Ldfld, fX);
            il.Emit(codes[k]);
            il.Emit(OpCodes.Ldarga_S, m.Parameters[0]);
            il.Emit(OpCodes.Ldfld, fY);
            il.Emit(OpCodes.Ldarga_S, m.Parameters[1]);
            il.Emit(OpCodes.Ldfld, fY);
            il.Emit(codes[k]);
            il.Emit(OpCodes.Newobj, ctor);
            il.Emit(OpCodes.Ret);
            changed.Add(m);
        }
        log.Add(Tag + " repaired Int2::op_Addition and op_Subtraction");
        return 2;
    }

    // =========================================================================
    // Generic pools: ArrayPool<T>, ObjectPoolSimple<T>, ObjectPool<T>, StackPool<T>
    // =========================================================================

    static int RepairArrayPool(ModuleDefinition module, ISet<MethodDefinition> changed,
                               List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType("Pathfinding.Util.ArrayPool`1");
        if (td == null) { errors.Add(Tag + ": no ArrayPool`1"); return 0; }
        GenericParameter tp = td.GenericParameters[0];

        int n = 0;
        foreach (MethodDefinition m in td.Methods.Where(x => x.HasBody))
        {
            if (m.Name == "Claim" && m.Parameters.Count == 1)
            {
                // if (minimumLength <= 0) return new T[0];
                // int size = 1; while (size < minimumLength && size < (1 << 30)) size <<= 1; return new T[size];
                m.Body = new MethodBody(m) { InitLocals = true };
                var vSize = new VariableDefinition(module.TypeSystem.Int32);
                m.Body.Variables.Add(vSize);
                ILProcessor il = m.Body.GetILProcessor();
                Instruction positive = il.Create(OpCodes.Ldc_I4_1);
                Instruction loopCond = il.Create(OpCodes.Ldloc, vSize);
                Instruction loopBody = il.Create(OpCodes.Ldloc, vSize);
                Instruction alloc = il.Create(OpCodes.Ldloc, vSize);

                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Bgt, positive);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Newarr, tp);
                il.Emit(OpCodes.Ret);

                il.Append(positive);
                il.Emit(OpCodes.Stloc, vSize);
                il.Emit(OpCodes.Br, loopCond);

                il.Append(loopBody);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Shl);
                il.Emit(OpCodes.Stloc, vSize);

                il.Append(loopCond);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Bge, alloc);
                il.Emit(OpCodes.Ldloc, vSize);
                il.Emit(OpCodes.Ldc_I4, 1 << 30);
                il.Emit(OpCodes.Blt, loopBody);

                il.Append(alloc);
                il.Emit(OpCodes.Newarr, tp);
                il.Emit(OpCodes.Ret);
                changed.Add(m);
                n++;
            }
            else if (m.Name == "ClaimWithExactLength" && m.Parameters.Count == 1)
            {
                m.Body = new MethodBody(m) { InitLocals = true };
                ILProcessor il = m.Body.GetILProcessor();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Newarr, tp);
                il.Emit(OpCodes.Ret);
                changed.Add(m);
                n++;
            }
            else if (m.Name == "Release" && m.Parameters.Count == 2)
            {
                m.Body = new MethodBody(m) { InitLocals = true };
                ILProcessor il = m.Body.GetILProcessor();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Stind_Ref);
                il.Emit(OpCodes.Ret);
                changed.Add(m);
                n++;
            }
        }
        if (n > 0) log.Add(Tag + " repaired ArrayPool`1 (" + n + " methods)");
        return n;
    }

    static int RepairObjectPoolSimple(ModuleDefinition module, ISet<MethodDefinition> changed,
                                      List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType("Pathfinding.Util.ObjectPoolSimple`1");
        if (td == null) { errors.Add(Tag + ": no ObjectPoolSimple`1"); return 0; }

        GenericParameter tp = td.GenericParameters[0];
        FieldDefinition fPool = td.Fields.FirstOrDefault(f => f.Name == "pool");
        FieldDefinition fInPool = td.Fields.FirstOrDefault(f => f.Name == "inPool");
        if (fPool == null || fInPool == null) { errors.Add(Tag + ": ObjectPoolSimple`1 missing pool/inPool fields"); return 0; }

        var selfInst = new GenericInstanceType(td);
        selfInst.GenericArguments.Add(tp);
        var poolRef = new FieldReference(fPool.Name, fPool.FieldType, selfInst);
        var inPoolRef = new FieldReference(fInPool.Name, fInPool.FieldType, selfInst);

        var listCtor = new MethodReference(".ctor", module.TypeSystem.Void, fPool.FieldType) { HasThis = true };
        var hashCtor = new MethodReference(".ctor", module.TypeSystem.Void, fInPool.FieldType) { HasThis = true };
        var listCount = new MethodReference("get_Count", module.TypeSystem.Int32, fPool.FieldType) { HasThis = true };

        int n = 0;
        MethodDefinition cctor = td.Methods.FirstOrDefault(x => x.Name == ".cctor" && x.HasBody);
        if (cctor != null)
        {
            cctor.Body = new MethodBody(cctor) { InitLocals = true };
            ILProcessor il = cctor.Body.GetILProcessor();
            il.Emit(OpCodes.Newobj, listCtor);
            il.Emit(OpCodes.Stsfld, poolRef);
            il.Emit(OpCodes.Newobj, hashCtor);
            il.Emit(OpCodes.Stsfld, inPoolRef);
            il.Emit(OpCodes.Ret);
            changed.Add(cctor);
            n++;
        }

        MethodDefinition getSize = td.Methods.FirstOrDefault(x => x.Name == "GetSize" && x.HasBody);
        if (getSize != null)
        {
            getSize.Body = new MethodBody(getSize) { InitLocals = true };
            ILProcessor il = getSize.Body.GetILProcessor();
            il.Emit(OpCodes.Ldsfld, poolRef);
            il.Emit(OpCodes.Callvirt, listCount);
            il.Emit(OpCodes.Ret);
            changed.Add(getSize);
            n++;
        }

        if (n > 0) log.Add(Tag + " repaired ObjectPoolSimple`1 (" + n + " methods)");
        return n;
    }

    static int RepairObjectPool(ModuleDefinition module, ISet<MethodDefinition> changed,
                                List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType("Pathfinding.Util.ObjectPool`1");
        TypeDefinition simpleTd = module.GetType("Pathfinding.Util.ObjectPoolSimple`1");
        TypeDefinition pooledIf = module.GetType("Pathfinding.Util.IAstarPooledObject");
        if (td == null || simpleTd == null || pooledIf == null)
        {
            errors.Add(Tag + ": ObjectPool`1 / ObjectPoolSimple`1 / IAstarPooledObject missing");
            return 0;
        }

        GenericParameter tp = td.GenericParameters[0];
        var simpleInst = new GenericInstanceType(simpleTd);
        simpleInst.GenericArguments.Add(tp);
        var simpleTp = simpleTd.GenericParameters[0];

        var simpleClaim = new MethodReference("Claim", simpleTp, simpleInst) { HasThis = false };
        var simpleRelease = new MethodReference("Release", module.TypeSystem.Void, simpleInst) { HasThis = false };
        simpleRelease.Parameters.Add(new ParameterDefinition(new ByReferenceType(simpleTp)));
        MethodDefinition onEnterPool = pooledIf.Methods.FirstOrDefault(x => x.Name == "OnEnterPool");
        if (onEnterPool == null) { errors.Add(Tag + ": IAstarPooledObject::OnEnterPool missing"); return 0; }

        int n = 0;
        MethodDefinition mClaim = td.Methods.FirstOrDefault(x => x.Name == "Claim" && x.HasBody);
        if (mClaim != null)
        {
            mClaim.Body = new MethodBody(mClaim) { InitLocals = true };
            ILProcessor il = mClaim.Body.GetILProcessor();
            il.Emit(OpCodes.Call, simpleClaim);
            il.Emit(OpCodes.Ret);
            changed.Add(mClaim);
            n++;
        }

        MethodDefinition mRelease = td.Methods.FirstOrDefault(x => x.Name == "Release" && x.HasBody);
        if (mRelease != null)
        {
            mRelease.Body = new MethodBody(mRelease) { InitLocals = true };
            ILProcessor il = mRelease.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Constrained, tp);
            il.Emit(OpCodes.Callvirt, onEnterPool);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, simpleRelease);
            il.Emit(OpCodes.Ret);
            changed.Add(mRelease);
            n++;
        }

        if (n > 0) log.Add(Tag + " repaired ObjectPool`1 (" + n + " methods)");
        return n;
    }

    static int RepairStackPool(ModuleDefinition module, ISet<MethodDefinition> changed,
                               List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType("Pathfinding.Util.StackPool`1");
        if (td == null) { errors.Add(Tag + ": no StackPool`1"); return 0; }

        GenericParameter tp = td.GenericParameters[0];
        FieldDefinition fPool = td.Fields.FirstOrDefault(f => f.Name == "pool");
        if (fPool == null) { errors.Add(Tag + ": StackPool`1 missing pool field"); return 0; }

        var selfInst = new GenericInstanceType(td);
        selfInst.GenericArguments.Add(tp);
        var poolRef = new FieldReference(fPool.Name, fPool.FieldType, selfInst);
        var listCtor = new MethodReference(".ctor", module.TypeSystem.Void, fPool.FieldType) { HasThis = true };

        // Stack<T> type from List<Stack<T>>
        var listGit = fPool.FieldType as GenericInstanceType;
        var stackGit = listGit != null && listGit.GenericArguments.Count == 1 ? listGit.GenericArguments[0] as GenericInstanceType : null;
        if (stackGit == null) { errors.Add(Tag + ": StackPool`1 unexpected pool field type"); return 0; }
        var stackCtor = new MethodReference(".ctor", module.TypeSystem.Void, stackGit) { HasThis = true };
        var stackClear = new MethodReference("Clear", module.TypeSystem.Void, stackGit) { HasThis = true };

        int n = 0;
        foreach (MethodDefinition m in td.Methods.Where(x => x.HasBody))
        {
            if (m.Name == ".cctor")
            {
                m.Body = new MethodBody(m) { InitLocals = true };
                ILProcessor il = m.Body.GetILProcessor();
                il.Emit(OpCodes.Newobj, listCtor);
                il.Emit(OpCodes.Stsfld, poolRef);
                il.Emit(OpCodes.Ret);
                changed.Add(m);
                n++;
            }
            else if (m.Name == "Claim" && m.Parameters.Count == 0)
            {
                m.Body = new MethodBody(m) { InitLocals = true };
                ILProcessor il = m.Body.GetILProcessor();
                il.Emit(OpCodes.Newobj, stackCtor);
                il.Emit(OpCodes.Ret);
                changed.Add(m);
                n++;
            }
            else if (m.Name == "Warmup" || m.Name == "Clear")
            {
                m.Body = new MethodBody(m) { InitLocals = true };
                m.Body.GetILProcessor().Emit(OpCodes.Ret);
                changed.Add(m);
                n++;
            }
            else if (m.Name == "Release" && m.Parameters.Count == 1)
            {
                m.Body = new MethodBody(m) { InitLocals = true };
                ILProcessor il = m.Body.GetILProcessor();
                Instruction done = il.Create(OpCodes.Ret);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Brfalse, done);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Callvirt, stackClear);
                il.Append(done);
                changed.Add(m);
                n++;
            }
            else if (m.Name == "GetSize")
            {
                m.Body = new MethodBody(m) { InitLocals = true };
                ILProcessor il = m.Body.GetILProcessor();
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ret);
                changed.Add(m);
                n++;
            }
        }
        if (n > 0) log.Add(Tag + " repaired StackPool`1 (" + n + " methods)");
        return n;
    }

    // =========================================================================
    // Load / scan catch blocks & graph type discovery
    // =========================================================================

    static int RepairAstarDataFindGraphTypes(ModuleDefinition module, ISet<MethodDefinition> changed,
                                             List<string> log, List<string> errors)
    {
        MethodDefinition m = FindMethod(module, "Pathfinding.AstarData", "FindGraphTypes", 0);
        TypeDefinition navGraphTd = module.GetType("Pathfinding.NavGraph");
        if (m == null || navGraphTd == null) { errors.Add(Tag + ": no AstarData::FindGraphTypes or NavGraph"); return 0; }

        MethodReference getCurDomain = FindCall(m, "System.AppDomain System.AppDomain::get_CurrentDomain()");
        MethodReference getAsms = FindCall(m, "System.Reflection.Assembly[] System.AppDomain::GetAssemblies()");
        MethodReference getTypes = FindCall(m, "System.Type[] System.Reflection.Assembly::GetTypes()");
        MethodReference getTypeFromHandle = FindCall(m, "System.Type System.Type::GetTypeFromHandle(System.RuntimeTypeHandle)");
        MethodReference objEquals = FindCall(m, "System.Boolean System.Object::Equals(System.Object,System.Object)");
        MethodReference setGraphTypes = FindCall(m, "System.Void Pathfinding.AstarData::set_graphTypes(System.Type[])");
        MethodReference listCtor = FindCallContains(m, "List`1<System.Type>::.ctor()");
        MethodReference listAdd = FindCallContains(m, "List`1<System.Type>::Add(!0)");
        MethodReference listToArray = FindCallContains(m, "List`1<System.Type>::ToArray()");
        if (getCurDomain == null || getAsms == null || getTypes == null || getTypeFromHandle == null ||
            objEquals == null || setGraphTypes == null || listCtor == null || listAdd == null || listToArray == null)
        {
            errors.Add(Tag + ": AstarData::FindGraphTypes missing expected refs");
            return 0;
        }

        TypeReference typeRef = getTypeFromHandle.ReturnType;
        var getBaseType = new MethodReference("get_BaseType", typeRef, typeRef) { HasThis = true };
        var exRef = new TypeReference("System", "Exception", module, module.TypeSystem.CoreLibrary);
        var listGetCount = new MethodReference("get_Count", module.TypeSystem.Int32, listCtor.DeclaringType) { HasThis = true };

        // Collect all concrete NavGraph subclasses in this assembly as a static fallback
        // when AppDomain.CurrentDomain.GetAssemblies() returns empty (e.g. dn2cpp AOT).
        var staticGraphTypes = new List<TypeDefinition>();
        foreach (TypeDefinition td in module.Types)
        {
            if (td.IsAbstract || !td.IsClass) continue;
            TypeReference bt = td.BaseType;
            int guard = 0;
            while (bt != null && guard++ < 32)
            {
                if (bt.FullName == "Pathfinding.NavGraph")
                {
                    staticGraphTypes.Add(td);
                    break;
                }
                TypeDefinition resolved = bt as TypeDefinition ?? module.GetType(bt.FullName);
                bt = resolved != null ? resolved.BaseType : null;
            }
        }
        if (staticGraphTypes.Count == 0)
        {
            errors.Add(Tag + ": AstarData::FindGraphTypes found 0 static NavGraph subclasses");
            return 0;
        }

        m.Body = new MethodBody(m) { InitLocals = true };
        var vList = new VariableDefinition(listCtor.DeclaringType);
        var vAsms = new VariableDefinition(getAsms.ReturnType);
        var vI = new VariableDefinition(module.TypeSystem.Int32);
        var vTypes = new VariableDefinition(getTypes.ReturnType);
        var vJ = new VariableDefinition(module.TypeSystem.Int32);
        var vT = new VariableDefinition(typeRef);
        var vBase = new VariableDefinition(typeRef);
        var vNavType = new VariableDefinition(typeRef);
        m.Body.Variables.Add(vList);
        m.Body.Variables.Add(vAsms);
        m.Body.Variables.Add(vI);
        m.Body.Variables.Add(vTypes);
        m.Body.Variables.Add(vJ);
        m.Body.Variables.Add(vT);
        m.Body.Variables.Add(vBase);
        m.Body.Variables.Add(vNavType);

        ILProcessor il = m.Body.GetILProcessor();

        Instruction asmLoopCond = il.Create(OpCodes.Ldloc, vI);
        Instruction asmLoopBody = il.Create(OpCodes.Ldloc, vAsms);
        Instruction tryStart = il.Create(OpCodes.Ldloc, vAsms);
        Instruction catchStart = il.Create(OpCodes.Pop);
        Instruction afterTry = il.Create(OpCodes.Ldloc, vTypes);
        Instruction typeLoopCond = il.Create(OpCodes.Ldloc, vJ);
        Instruction typeLoopBody = il.Create(OpCodes.Ldloc, vTypes);
        Instruction baseLoop = il.Create(OpCodes.Ldloc, vBase);
        Instruction typeNext = il.Create(OpCodes.Ldloc, vJ);
        Instruction asmNext = il.Create(OpCodes.Ldloc, vI);
        Instruction done = il.Create(OpCodes.Ldarg_0);

        // var graphList = new List<Type>();
        // var navType = typeof(NavGraph);
        // var asms = AppDomain.CurrentDomain.GetAssemblies();
        il.Emit(OpCodes.Newobj, listCtor);
        il.Emit(OpCodes.Stloc, vList);
        il.Emit(OpCodes.Ldtoken, navGraphTd);
        il.Emit(OpCodes.Call, getTypeFromHandle);
        il.Emit(OpCodes.Stloc, vNavType);
        il.Emit(OpCodes.Call, getCurDomain);
        il.Emit(OpCodes.Callvirt, getAsms);
        il.Emit(OpCodes.Stloc, vAsms);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, vI);
        il.Emit(OpCodes.Br, asmLoopCond);

        // for (int i = 0; i < asms.Length; i++)
        il.Append(asmLoopBody);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Stloc, vTypes);

        // try { types = asms[i].GetTypes(); } catch (Exception) { continue; }
        il.Append(tryStart);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Callvirt, getTypes);
        il.Emit(OpCodes.Stloc, vTypes);
        il.Emit(OpCodes.Leave, afterTry);

        il.Append(catchStart);
        il.Emit(OpCodes.Leave, asmNext);

        il.Append(afterTry);
        il.Emit(OpCodes.Brfalse, asmNext);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, vJ);
        il.Emit(OpCodes.Br, typeLoopCond);

        // for (int j = 0; j < types.Length; j++)
        il.Append(typeLoopBody);
        il.Emit(OpCodes.Ldloc, vJ);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Stloc, vT);
        il.Emit(OpCodes.Ldloc, vT);
        il.Emit(OpCodes.Brfalse, typeNext);
        il.Emit(OpCodes.Ldloc, vT);
        il.Emit(OpCodes.Callvirt, getBaseType);
        il.Emit(OpCodes.Stloc, vBase);

        // while (baseType != null) { if (Equals(baseType, typeof(NavGraph))) { list.Add(t); break; } baseType = baseType.BaseType; }
        il.Append(baseLoop);
        il.Emit(OpCodes.Brfalse, typeNext);
        il.Emit(OpCodes.Ldloc, vBase);
        il.Emit(OpCodes.Ldloc, vNavType);
        il.Emit(OpCodes.Call, objEquals);
        Instruction nextBase = il.Create(OpCodes.Ldloc, vBase);
        il.Emit(OpCodes.Brfalse, nextBase);
        il.Emit(OpCodes.Ldloc, vList);
        il.Emit(OpCodes.Ldloc, vT);
        il.Emit(OpCodes.Callvirt, listAdd);
        il.Emit(OpCodes.Br, typeNext);

        il.Append(nextBase);
        il.Emit(OpCodes.Callvirt, getBaseType);
        il.Emit(OpCodes.Stloc, vBase);
        il.Emit(OpCodes.Br, baseLoop);

        il.Append(typeNext);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vJ);

        il.Append(typeLoopCond);
        il.Emit(OpCodes.Ldloc, vTypes);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Blt, typeLoopBody);

        il.Append(asmNext);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vI);

        il.Append(asmLoopCond);
        il.Emit(OpCodes.Ldloc, vAsms);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Blt, asmLoopBody);

        // Fallback when AppDomain.GetAssemblies() returns empty (dn2cpp AOT):
        // register every concrete NavGraph subclass discovered in AstarPathfindingProject.
        il.Emit(OpCodes.Ldloc, vList);
        il.Emit(OpCodes.Callvirt, listGetCount);
        il.Emit(OpCodes.Brtrue, done);
        foreach (TypeDefinition gtd in staticGraphTypes)
        {
            il.Emit(OpCodes.Ldloc, vList);
            il.Emit(OpCodes.Ldtoken, gtd);
            il.Emit(OpCodes.Call, getTypeFromHandle);
            il.Emit(OpCodes.Callvirt, listAdd);
        }

        il.Append(done);
        il.Emit(OpCodes.Ldloc, vList);
        il.Emit(OpCodes.Callvirt, listToArray);
        il.Emit(OpCodes.Callvirt, setGraphTypes);
        il.Emit(OpCodes.Ret);

        m.Body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Catch)
        {
            CatchType = exRef,
            TryStart = tryStart,
            TryEnd = catchStart,
            HandlerStart = catchStart,
            HandlerEnd = afterTry,
        });

        changed.Add(m);
        log.Add(Tag + " repaired AstarData::FindGraphTypes() (static fallback: " + staticGraphTypes.Count + " NavGraph types)");
        return 1;
    }

    static int RepairDeserializeNodeReferenceMap(ModuleDefinition module, ISet<MethodDefinition> changed,
                                                 List<string> log, List<string> errors)
    {
        MethodDefinition m = FindMethod(module, "Pathfinding.Serialization.AstarSerializer", "DeserializeNodeReferenceMap", 0);
        if (m == null) { errors.Add(Tag + ": no AstarSerializer::DeserializeNodeReferenceMap"); return 0; }

        MethodReference exCtor = FindCall(m, "System.Void System.Exception::.ctor(System.String,System.Exception)");
        ExceptionHandler eh = m.Body.ExceptionHandlers.FirstOrDefault(h => h.HandlerType == ExceptionHandlerType.Catch);
        if (exCtor == null || eh == null)
        {
            errors.Add(Tag + ": AstarSerializer::DeserializeNodeReferenceMap missing Exception ctor/catch");
            return 0;
        }

        MethodBody body = m.Body;
        Repairs.Cleanup.LongBranches(body);
        var insns = body.Instructions;
        int startIdx = insns.IndexOf(eh.HandlerStart);
        int endIdx = eh.HandlerEnd != null ? insns.IndexOf(eh.HandlerEnd) : insns.Count;
        VariableDefinition exVar = GetStlocVar(body, insns[startIdx]);
        if (startIdx < 0 || endIdx <= startIdx || exVar == null)
        {
            errors.Add(Tag + ": AstarSerializer::DeserializeNodeReferenceMap unexpected catch layout");
            return 0;
        }

        NopRange(insns, startIdx + 1, endIdx);
        ILProcessor il = body.GetILProcessor();
        InsertSequenceAfter(il, insns[startIdx],
            il.Create(OpCodes.Ldstr, "Some graph(s) has thrown an exception during GetNodes, or some graph(s) have deserialized more or fewer nodes than were serialized"),
            il.Create(OpCodes.Ldloc, exVar),
            il.Create(OpCodes.Newobj, exCtor),
            il.Create(OpCodes.Throw)
        );
        DropLeadingNote(body);
        changed.Add(m);
        log.Add(Tag + " repaired AstarSerializer::DeserializeNodeReferenceMap()");
        return 1;
    }

    static int RepairScanAsyncMoveNext(ModuleDefinition module, ISet<MethodDefinition> changed,
                                       List<string> log, List<string> errors)
    {
        MethodDefinition m = FindMethod(module, "AstarPath/<ScanAsync>d__141", "MoveNext", 0);
        if (m == null) { errors.Add(Tag + ": no AstarPath/<ScanAsync>d__141::MoveNext"); return 0; }

        MethodReference setScanning = FindCall(m, "System.Void AstarPath::set_isScanning(System.Boolean)");
        MethodReference unlock = FindCall(m, "System.Void Pathfinding.AstarData::UnlockGraphStructure()");
        MethodReference releaseLock = FindCall(m, "System.Void Pathfinding.PathProcessor/GraphUpdateLock::Release()");
        TypeDefinition astarTd = module.GetType("AstarPath");
        FieldDefinition fData = astarTd != null ? astarTd.Fields.FirstOrDefault(f => f.Name == "data") : null;
        FieldDefinition fLock = m.DeclaringType.Fields.FirstOrDefault(f => f.Name == "<graphUpdateLock>5__2");
        ExceptionHandler eh = m.Body.ExceptionHandlers.FirstOrDefault(h => h.HandlerType == ExceptionHandlerType.Catch);
        if (setScanning == null || unlock == null || releaseLock == null || fData == null || fLock == null || eh == null)
        {
            errors.Add(Tag + ": AstarPath/<ScanAsync>d__141::MoveNext missing expected refs/catch");
            return 0;
        }

        MethodBody body = m.Body;
        Repairs.Cleanup.LongBranches(body);
        var insns = body.Instructions;
        int startIdx = insns.IndexOf(eh.HandlerStart);
        int endIdx = eh.HandlerEnd != null ? insns.IndexOf(eh.HandlerEnd) : insns.Count;

        // Find the AstarPath local used right before set_isScanning(false) in the original catch block
        VariableDefinition vAstar = null;
        for (int i = startIdx; i < endIdx; i++)
        {
            var mr = insns[i].Operand as MethodReference;
            if (mr != null && mr.FullName == setScanning.FullName && i >= 2)
            {
                vAstar = GetLdlocVar(body, insns[i - 2]);
                break;
            }
        }
        if (startIdx < 0 || endIdx <= startIdx || vAstar == null)
        {
            errors.Add(Tag + ": AstarPath/<ScanAsync>d__141::MoveNext unexpected catch layout");
            return 0;
        }

        NopRange(insns, startIdx + 1, endIdx);
        ILProcessor il = body.GetILProcessor();
        InsertSequenceAfter(il, insns[startIdx],
            il.Create(OpCodes.Ldloc, vAstar),
            il.Create(OpCodes.Ldc_I4_0),
            il.Create(OpCodes.Callvirt, setScanning),
            il.Create(OpCodes.Ldloc, vAstar),
            il.Create(OpCodes.Ldfld, fData),
            il.Create(OpCodes.Callvirt, unlock),
            il.Create(OpCodes.Ldarg_0),
            il.Create(OpCodes.Ldflda, fLock),
            il.Create(OpCodes.Call, releaseLock),
            il.Create(OpCodes.Rethrow)
        );
        DropLeadingNote(body);
        changed.Add(m);
        log.Add(Tag + " repaired AstarPath/<ScanAsync>d__141::MoveNext()");
        return 1;
    }

    // =========================================================================
    // Additional helpers for runtime-hit JSON, RVO, and Funnel repairs
    // =========================================================================

    static TypeReference FindLdtokenType(MethodDefinition m, string fullName)
    {
        foreach (Instruction ins in m.Body.Instructions)
        {
            if (ins.OpCode == OpCodes.Ldtoken)
            {
                var tr = ins.Operand as TypeReference;
                if (tr != null && tr.FullName == fullName) return tr;
            }
        }
        return null;
    }

    static FieldReference FindFieldRef(MethodDefinition m, string fullName)
    {
        foreach (Instruction ins in m.Body.Instructions)
        {
            var fr = ins.Operand as FieldReference;
            if (fr != null && fr.FullName == fullName) return fr;
        }
        return null;
    }

    static MethodReference MakeMathBinary(ModuleDefinition module, string name)
    {
        var mathRef = new TypeReference("System", "Math", module, module.TypeSystem.CoreLibrary);
        var mr = new MethodReference(name, module.TypeSystem.Double, mathRef) { HasThis = false };
        mr.Parameters.Add(new ParameterDefinition(module.TypeSystem.Double));
        mr.Parameters.Add(new ParameterDefinition(module.TypeSystem.Double));
        return mr;
    }

    // =========================================================================
    // Runtime-hit JSON, RVO, and Funnel repairs
    // =========================================================================

    static int RepairTinyJsonDeserialize(ModuleDefinition module, ISet<MethodDefinition> changed,
                                         List<string> log, List<string> errors)
    {
        MethodDefinition m = FindMethod(module, "Pathfinding.Serialization.TinyJsonDeserializer", "Deserialize", 2);
        if (m == null) { errors.Add(Tag + ": no TinyJsonDeserializer::Deserialize(Type,Object)"); return 0; }

        TypeDefinition td = m.DeclaringType;
        FieldDefinition fReader = td.Fields.FirstOrDefault(f => f.Name == "reader");
        FieldDefinition fNumFmt = td.Fields.FirstOrDefault(f => f.Name == "numberFormat");
        MethodDefinition mEatWs = td.Methods.FirstOrDefault(x => x.Name == "EatWhitespace" && x.Parameters.Count == 0);
        MethodDefinition mEat = td.Methods.FirstOrDefault(x => x.Name == "Eat" && x.Parameters.Count == 1);
        MethodDefinition mTryEat = td.Methods.FirstOrDefault(x => x.Name == "TryEat" && x.Parameters.Count == 1);
        MethodDefinition mEatField = td.Methods.FirstOrDefault(x => x.Name == "EatField" && x.Parameters.Count == 0);
        MethodDefinition mSkipField = td.Methods.FirstOrDefault(x => x.Name == "SkipFieldData" && x.Parameters.Count == 0);
        MethodDefinition mDeserUnityInner = td.Methods.FirstOrDefault(x => x.Name == "DeserializeUnityObjectInner" && x.Parameters.Count == 0);

        MethodReference getTypeFromInfo = FindCall(m, "System.Type Pathfinding.WindowsStore.WindowsStoreCompatibility::GetTypeFromInfo(System.Type)");
        MethodReference getIsEnum = FindCall(m, "System.Boolean System.Type::get_IsEnum()");
        MethodReference getIsArray = FindCall(m, "System.Boolean System.Type::get_IsArray()");
        MethodReference getElemType = FindCall(m, "System.Type System.Type::GetElementType()");
        MethodReference getBaseType = FindCall(m, "System.Type System.Type::get_BaseType()");
        MethodReference getField = FindCall(m, "System.Reflection.FieldInfo System.Type::GetField(System.String,System.Reflection.BindingFlags)");
        MethodReference getFieldType = FindCall(m, "System.Type System.Reflection.FieldInfo::get_FieldType()");
        MethodReference fieldSetVal = FindCall(m, "System.Void System.Reflection.FieldInfo::SetValue(System.Object,System.Object)");
        MethodReference getTypeFromHandle = FindCall(m, "System.Type System.Type::GetTypeFromHandle(System.RuntimeTypeHandle)");
        MethodReference objEquals = FindCall(m, "System.Boolean System.Object::Equals(System.Object,System.Object)");
        MethodReference textPeek = FindCall(m, "System.Int32 System.IO.TextReader::Peek()");
        MethodReference textRead = FindCall(m, "System.Int32 System.IO.TextReader::Read()");
        MethodReference enumParse = FindCall(m, "System.Object System.Enum::Parse(System.Type,System.String)");
        MethodReference floatParse = FindCall(m, "System.Single System.Single::Parse(System.String,System.IFormatProvider)");
        MethodReference intParseFmt = FindCall(m, "System.Int32 System.Int32::Parse(System.String,System.IFormatProvider)");
        MethodReference intParse = FindCall(m, "System.Int32 System.Int32::Parse(System.String)");
        MethodReference uintParse = FindCall(m, "System.UInt32 System.UInt32::Parse(System.String,System.IFormatProvider)");
        MethodReference boolParse = FindCall(m, "System.Boolean System.Boolean::Parse(System.String)");
        MethodReference verCtor = FindCall(m, "System.Void System.Version::.ctor(System.String)");
        MethodReference guidParse = FindCall(m, "Pathfinding.Util.Guid Pathfinding.Util.Guid::Parse(System.String)");
        MethodReference activatorCreate = FindCall(m, "System.Object System.Activator::CreateInstance(System.Type)");
        MethodReference arrCreate = FindCall(m, "System.Array System.Array::CreateInstance(System.Type,System.Int32)");
        MethodReference arrCopyTo = FindCall(m, "System.Void System.Array::CopyTo(System.Array,System.Int32)");
        MethodReference listObjCtor = FindCall(m, "System.Void System.Collections.Generic.List`1<System.Object>::.ctor()");
        MethodReference listObjAdd = FindCall(m, "System.Void System.Collections.Generic.List`1<System.Object>::Add(!0)");
        MethodReference listObjCount = FindCall(m, "System.Int32 System.Collections.Generic.List`1<System.Object>::get_Count()");
        MethodReference listObjToArray = FindCall(m, "!0[] System.Collections.Generic.List`1<System.Object>::ToArray()");
        MethodReference listStrCtor = FindCall(m, "System.Void System.Collections.Generic.List`1<System.String>::.ctor()");
        MethodReference ilistAdd = FindCall(m, "System.Int32 System.Collections.IList::Add(System.Object)");

        TypeReference tVersion = FindLdtokenType(m, "System.Version");
        TypeReference tVec2 = FindLdtokenType(m, "UnityEngine.Vector2");
        TypeReference tVec3 = FindLdtokenType(m, "UnityEngine.Vector3");
        TypeReference tGuid = FindLdtokenType(m, "Pathfinding.Util.Guid");
        TypeReference tLayerMask = FindLdtokenType(m, "UnityEngine.LayerMask");
        TypeReference tListStr = FindLdtokenType(m, "System.Collections.Generic.List`1<System.String>");
        TypeReference tMesh = FindLdtokenType(m, "UnityEngine.Mesh");
        TypeReference tTex2D = FindLdtokenType(m, "UnityEngine.Texture2D");
        TypeReference tTransform = FindLdtokenType(m, "UnityEngine.Transform");
        TypeReference tGameObj = FindLdtokenType(m, "UnityEngine.GameObject");

        if (fReader == null || fNumFmt == null || mEatWs == null || mEat == null || mTryEat == null ||
            mEatField == null || mSkipField == null || mDeserUnityInner == null ||
            getTypeFromInfo == null || getIsEnum == null || getIsArray == null || getElemType == null ||
            getBaseType == null || getField == null || getFieldType == null || fieldSetVal == null ||
            getTypeFromHandle == null || objEquals == null || textPeek == null || textRead == null ||
            enumParse == null || floatParse == null || intParseFmt == null || intParse == null ||
            uintParse == null || boolParse == null || verCtor == null || guidParse == null ||
            activatorCreate == null || arrCreate == null || arrCopyTo == null ||
            listObjCtor == null || listObjAdd == null || listObjCount == null || listObjToArray == null ||
            listStrCtor == null || ilistAdd == null ||
            tVersion == null || tVec2 == null || tVec3 == null || tGuid == null || tLayerMask == null ||
            tListStr == null || tMesh == null || tTex2D == null || tTransform == null || tGameObj == null)
        {
            errors.Add(Tag + ": TinyJsonDeserializer::Deserialize missing expected refs");
            return 0;
        }

        var vec2Ctor = new MethodReference(".ctor", module.TypeSystem.Void, tVec2) { HasThis = true };
        vec2Ctor.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
        vec2Ctor.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));

        var vec3Ctor = new MethodReference(".ctor", module.TypeSystem.Void, tVec3) { HasThis = true };
        vec3Ctor.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
        vec3Ctor.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
        vec3Ctor.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));

        var layerMaskFromInt = new MethodReference("op_Implicit", tLayerMask, tLayerMask) { HasThis = false };
        layerMaskFromInt.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));

        m.Body = new MethodBody(m) { InitLocals = true };

        var vTypeInfo = new VariableDefinition(getTypeFromHandle.ReturnType);
        var vObj = new VariableDefinition(module.TypeSystem.Object);
        var vName = new VariableDefinition(module.TypeSystem.String);
        var vCurType = new VariableDefinition(getTypeFromHandle.ReturnType);
        var vField = new VariableDefinition(getField.ReturnType);
        var vListObj = new VariableDefinition(listObjCtor.DeclaringType);
        var vListStr = new VariableDefinition(tListStr);
        var vArr = new VariableDefinition(arrCreate.ReturnType);
        var vX = new VariableDefinition(module.TypeSystem.Single);
        var vY = new VariableDefinition(module.TypeSystem.Single);
        var vZ = new VariableDefinition(module.TypeSystem.Single);
        var vInt = new VariableDefinition(module.TypeSystem.Int32);
        var vGuid = new VariableDefinition(tGuid);
        var vUnityObj = new VariableDefinition(mDeserUnityInner.ReturnType);

        m.Body.Variables.Add(vTypeInfo);
        m.Body.Variables.Add(vObj);
        m.Body.Variables.Add(vName);
        m.Body.Variables.Add(vCurType);
        m.Body.Variables.Add(vField);
        m.Body.Variables.Add(vListObj);
        m.Body.Variables.Add(vListStr);
        m.Body.Variables.Add(vArr);
        m.Body.Variables.Add(vX);
        m.Body.Variables.Add(vY);
        m.Body.Variables.Add(vZ);
        m.Body.Variables.Add(vInt);
        m.Body.Variables.Add(vGuid);
        m.Body.Variables.Add(vUnityObj);

        ILProcessor il = m.Body.GetILProcessor();

        Instruction lblEnum = il.Create(OpCodes.Ldarg_1);
        Instruction lblNull = il.Create(OpCodes.Ldarg_0);
        Instruction lblFloat = il.Create(OpCodes.Ldarg_0);
        Instruction lblInt = il.Create(OpCodes.Ldarg_0);
        Instruction lblUInt = il.Create(OpCodes.Ldarg_0);
        Instruction lblBool = il.Create(OpCodes.Ldarg_0);
        Instruction lblString = il.Create(OpCodes.Ldarg_0);
        Instruction lblVersion = il.Create(OpCodes.Ldarg_0);
        Instruction lblVec2 = il.Create(OpCodes.Ldarg_0);
        Instruction lblVec3 = il.Create(OpCodes.Ldarg_0);
        Instruction lblGuid = il.Create(OpCodes.Ldarg_0);
        Instruction lblLayerMask = il.Create(OpCodes.Ldarg_0);
        Instruction lblListStr = il.Create(OpCodes.Newobj, listStrCtor);
        Instruction lblArray = il.Create(OpCodes.Newobj, listObjCtor);
        Instruction lblUnityObj = il.Create(OpCodes.Ldarg_0);

        // var tpInfo = WindowsStoreCompatibility.GetTypeFromInfo(tp);
        // if (tpInfo.IsEnum) goto lblEnum;
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, getTypeFromInfo);
        il.Emit(OpCodes.Stloc, vTypeInfo);
        il.Emit(OpCodes.Ldloc, vTypeInfo);
        il.Emit(OpCodes.Callvirt, getIsEnum);
        il.Emit(OpCodes.Brtrue, lblEnum);

        // EatWhitespace(); if ((char)reader.Peek() == 'n') goto lblNull;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, mEatWs);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fReader);
        il.Emit(OpCodes.Callvirt, textPeek);
        il.Emit(OpCodes.Conv_U2);
        il.Emit(OpCodes.Ldc_I4, (int)'n');
        il.Emit(OpCodes.Beq, lblNull);

        Action<TypeReference, Instruction> branchIfType = delegate(TypeReference tr, Instruction target)
        {
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldtoken, tr);
            il.Emit(OpCodes.Call, getTypeFromHandle);
            il.Emit(OpCodes.Call, objEquals);
            il.Emit(OpCodes.Brtrue, target);
        };

        branchIfType(module.TypeSystem.Single, lblFloat);
        branchIfType(module.TypeSystem.Int32, lblInt);
        branchIfType(module.TypeSystem.UInt32, lblUInt);
        branchIfType(module.TypeSystem.Boolean, lblBool);
        branchIfType(module.TypeSystem.String, lblString);
        branchIfType(tVersion, lblVersion);
        branchIfType(tVec2, lblVec2);
        branchIfType(tVec3, lblVec3);
        branchIfType(tGuid, lblGuid);
        branchIfType(tLayerMask, lblLayerMask);
        branchIfType(tListStr, lblListStr);

        il.Emit(OpCodes.Ldloc, vTypeInfo);
        il.Emit(OpCodes.Callvirt, getIsArray);
        il.Emit(OpCodes.Brtrue, lblArray);

        branchIfType(tMesh, lblUnityObj);
        branchIfType(tTex2D, lblUnityObj);
        branchIfType(tTransform, lblUnityObj);
        branchIfType(tGameObj, lblUnityObj);

        // Fallback: object obj = populate ?? Activator.CreateInstance(tp);
        Instruction haveObj = il.Create(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Stloc, vObj);
        il.Emit(OpCodes.Ldloc, vObj);
        il.Emit(OpCodes.Brtrue, haveObj);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, activatorCreate);
        il.Emit(OpCodes.Stloc, vObj);

        il.Append(haveObj);
        il.Emit(OpCodes.Ldstr, "{");
        il.Emit(OpCodes.Callvirt, mEat);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, mEatWs);

        Instruction objCond = il.Create(OpCodes.Ldarg_0);
        Instruction objDone = il.Create(OpCodes.Ldarg_0);
        Instruction fieldLoop = il.Create(OpCodes.Ldloc, vCurType);
        Instruction fieldDone = il.Create(OpCodes.Ldloc, vField);
        Instruction skipField = il.Create(OpCodes.Ldarg_0);
        Instruction nextProp = il.Create(OpCodes.Ldarg_0);

        il.Append(objCond);
        il.Emit(OpCodes.Ldfld, fReader);
        il.Emit(OpCodes.Callvirt, textPeek);
        il.Emit(OpCodes.Conv_U2);
        il.Emit(OpCodes.Ldc_I4, (int)'}');
        il.Emit(OpCodes.Beq, objDone);

        // name = EatField(); cur = tp; field = null;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, mEatField);
        il.Emit(OpCodes.Stloc, vName);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Stloc, vCurType);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Stloc, vField);

        // while (cur != null) { field = cur.GetField(name, 52); if (field != null) break; cur = cur.BaseType; }
        il.Append(fieldLoop);
        il.Emit(OpCodes.Brfalse, fieldDone);
        il.Emit(OpCodes.Ldloc, vCurType);
        il.Emit(OpCodes.Ldloc, vName);
        il.Emit(OpCodes.Ldc_I4, 52); // Instance | Public | NonPublic
        il.Emit(OpCodes.Callvirt, getField);
        il.Emit(OpCodes.Stloc, vField);
        il.Emit(OpCodes.Ldloc, vField);
        il.Emit(OpCodes.Brtrue, fieldDone);
        il.Emit(OpCodes.Ldloc, vCurType);
        il.Emit(OpCodes.Callvirt, getBaseType);
        il.Emit(OpCodes.Stloc, vCurType);
        il.Emit(OpCodes.Br, fieldLoop);

        il.Append(fieldDone);
        il.Emit(OpCodes.Brfalse, skipField);
        il.Emit(OpCodes.Ldloc, vField);
        il.Emit(OpCodes.Ldloc, vObj);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, vField);
        il.Emit(OpCodes.Callvirt, getFieldType);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Callvirt, m);
        il.Emit(OpCodes.Callvirt, fieldSetVal);
        il.Emit(OpCodes.Br, nextProp);

        il.Append(skipField);
        il.Emit(OpCodes.Callvirt, mSkipField);

        il.Append(nextProp);
        il.Emit(OpCodes.Ldc_I4, (int)',');
        il.Emit(OpCodes.Callvirt, mTryEat);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, mEatWs);
        il.Emit(OpCodes.Br, objCond);

        il.Append(objDone);
        il.Emit(OpCodes.Ldfld, fReader);
        il.Emit(OpCodes.Callvirt, textRead);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldloc, vObj);
        il.Emit(OpCodes.Ret);

        // Enum
        il.Append(lblEnum);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, mEatField);
        il.Emit(OpCodes.Call, enumParse);
        il.Emit(OpCodes.Ret);

        // null
        il.Append(lblNull);
        il.Emit(OpCodes.Ldfld, fReader);
        il.Emit(OpCodes.Callvirt, textRead);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "ull");
        il.Emit(OpCodes.Callvirt, mEat);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4, (int)',');
        il.Emit(OpCodes.Callvirt, mTryEat);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ret);

        // float
        il.Append(lblFloat);
        il.Emit(OpCodes.Callvirt, mEatField);
        il.Emit(OpCodes.Ldsfld, fNumFmt);
        il.Emit(OpCodes.Call, floatParse);
        il.Emit(OpCodes.Box, module.TypeSystem.Single);
        il.Emit(OpCodes.Ret);

        // int
        il.Append(lblInt);
        il.Emit(OpCodes.Callvirt, mEatField);
        il.Emit(OpCodes.Ldsfld, fNumFmt);
        il.Emit(OpCodes.Call, intParseFmt);
        il.Emit(OpCodes.Box, module.TypeSystem.Int32);
        il.Emit(OpCodes.Ret);

        // uint
        il.Append(lblUInt);
        il.Emit(OpCodes.Callvirt, mEatField);
        il.Emit(OpCodes.Ldsfld, fNumFmt);
        il.Emit(OpCodes.Call, uintParse);
        il.Emit(OpCodes.Box, module.TypeSystem.UInt32);
        il.Emit(OpCodes.Ret);

        // bool
        il.Append(lblBool);
        il.Emit(OpCodes.Callvirt, mEatField);
        il.Emit(OpCodes.Call, boolParse);
        il.Emit(OpCodes.Box, module.TypeSystem.Boolean);
        il.Emit(OpCodes.Ret);

        // string
        il.Append(lblString);
        il.Emit(OpCodes.Callvirt, mEatField);
        il.Emit(OpCodes.Ret);

        // Version
        il.Append(lblVersion);
        il.Emit(OpCodes.Callvirt, mEatField);
        il.Emit(OpCodes.Newobj, verCtor);
        il.Emit(OpCodes.Ret);

        // Vector2
        il.Append(lblVec2);
        il.Emit(OpCodes.Ldstr, "{");
        il.Emit(OpCodes.Callvirt, mEat);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, mEatField);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, mEatField);
        il.Emit(OpCodes.Ldsfld, fNumFmt);
        il.Emit(OpCodes.Call, floatParse);
        il.Emit(OpCodes.Stloc, vX);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, mEatField);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, mEatField);
        il.Emit(OpCodes.Ldsfld, fNumFmt);
        il.Emit(OpCodes.Call, floatParse);
        il.Emit(OpCodes.Stloc, vY);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "}");
        il.Emit(OpCodes.Callvirt, mEat);
        il.Emit(OpCodes.Ldloc, vX);
        il.Emit(OpCodes.Ldloc, vY);
        il.Emit(OpCodes.Newobj, vec2Ctor);
        il.Emit(OpCodes.Box, tVec2);
        il.Emit(OpCodes.Ret);

        // Vector3
        il.Append(lblVec3);
        il.Emit(OpCodes.Ldstr, "{");
        il.Emit(OpCodes.Callvirt, mEat);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, mEatField);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, mEatField);
        il.Emit(OpCodes.Ldsfld, fNumFmt);
        il.Emit(OpCodes.Call, floatParse);
        il.Emit(OpCodes.Stloc, vX);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, mEatField);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, mEatField);
        il.Emit(OpCodes.Ldsfld, fNumFmt);
        il.Emit(OpCodes.Call, floatParse);
        il.Emit(OpCodes.Stloc, vY);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, mEatField);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, mEatField);
        il.Emit(OpCodes.Ldsfld, fNumFmt);
        il.Emit(OpCodes.Call, floatParse);
        il.Emit(OpCodes.Stloc, vZ);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "}");
        il.Emit(OpCodes.Callvirt, mEat);
        il.Emit(OpCodes.Ldloc, vX);
        il.Emit(OpCodes.Ldloc, vY);
        il.Emit(OpCodes.Ldloc, vZ);
        il.Emit(OpCodes.Newobj, vec3Ctor);
        il.Emit(OpCodes.Box, tVec3);
        il.Emit(OpCodes.Ret);

        // Pathfinding.Util.Guid
        il.Append(lblGuid);
        il.Emit(OpCodes.Ldstr, "{");
        il.Emit(OpCodes.Callvirt, mEat);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, mEatField);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, mEatField);
        il.Emit(OpCodes.Call, guidParse);
        il.Emit(OpCodes.Stloc, vGuid);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "}");
        il.Emit(OpCodes.Callvirt, mEat);
        il.Emit(OpCodes.Ldloc, vGuid);
        il.Emit(OpCodes.Box, tGuid);
        il.Emit(OpCodes.Ret);

        // UnityEngine.LayerMask
        il.Append(lblLayerMask);
        il.Emit(OpCodes.Ldstr, "{");
        il.Emit(OpCodes.Callvirt, mEat);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, mEatField);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, mEatField);
        il.Emit(OpCodes.Call, intParse);
        il.Emit(OpCodes.Stloc, vInt);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "}");
        il.Emit(OpCodes.Callvirt, mEat);
        il.Emit(OpCodes.Ldloc, vInt);
        il.Emit(OpCodes.Call, layerMaskFromInt);
        il.Emit(OpCodes.Box, tLayerMask);
        il.Emit(OpCodes.Ret);

        // List<string>
        Instruction lsCond = il.Create(OpCodes.Ldarg_0);
        Instruction lsDone = il.Create(OpCodes.Ldarg_0);
        il.Append(lblListStr);
        il.Emit(OpCodes.Stloc, vListStr);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "[");
        il.Emit(OpCodes.Callvirt, mEat);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, mEatWs);

        il.Append(lsCond);
        il.Emit(OpCodes.Ldfld, fReader);
        il.Emit(OpCodes.Callvirt, textPeek);
        il.Emit(OpCodes.Conv_U2);
        il.Emit(OpCodes.Ldc_I4, (int)']');
        il.Emit(OpCodes.Beq, lsDone);
        il.Emit(OpCodes.Ldloc, vListStr);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldtoken, module.TypeSystem.String);
        il.Emit(OpCodes.Call, getTypeFromHandle);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Callvirt, m);
        il.Emit(OpCodes.Callvirt, ilistAdd);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4, (int)',');
        il.Emit(OpCodes.Callvirt, mTryEat);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, mEatWs);
        il.Emit(OpCodes.Br, lsCond);

        il.Append(lsDone);
        il.Emit(OpCodes.Ldfld, fReader);
        il.Emit(OpCodes.Callvirt, textRead);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldloc, vListStr);
        il.Emit(OpCodes.Ret);

        // Array
        Instruction arrCond = il.Create(OpCodes.Ldarg_0);
        Instruction arrNoComma = il.Create(OpCodes.Ldarg_0);
        Instruction arrDone = il.Create(OpCodes.Ldarg_0);
        il.Append(lblArray);
        il.Emit(OpCodes.Stloc, vListObj);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "[");
        il.Emit(OpCodes.Callvirt, mEat);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, mEatWs);

        il.Append(arrCond);
        il.Emit(OpCodes.Ldfld, fReader);
        il.Emit(OpCodes.Callvirt, textPeek);
        il.Emit(OpCodes.Conv_U2);
        il.Emit(OpCodes.Ldc_I4, (int)']');
        il.Emit(OpCodes.Beq, arrDone);
        il.Emit(OpCodes.Ldloc, vListObj);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, getElemType);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Callvirt, m);
        il.Emit(OpCodes.Callvirt, listObjAdd);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, mEatWs);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fReader);
        il.Emit(OpCodes.Callvirt, textPeek);
        il.Emit(OpCodes.Conv_U2);
        il.Emit(OpCodes.Ldc_I4, (int)',');
        il.Emit(OpCodes.Bne_Un, arrNoComma);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fReader);
        il.Emit(OpCodes.Callvirt, textRead);
        il.Emit(OpCodes.Pop);
        il.Append(arrNoComma);
        il.Emit(OpCodes.Callvirt, mEatWs);
        il.Emit(OpCodes.Br, arrCond);

        il.Append(arrDone);
        il.Emit(OpCodes.Ldfld, fReader);
        il.Emit(OpCodes.Callvirt, textRead);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, getElemType);
        il.Emit(OpCodes.Ldloc, vListObj);
        il.Emit(OpCodes.Callvirt, listObjCount);
        il.Emit(OpCodes.Call, arrCreate);
        il.Emit(OpCodes.Stloc, vArr);
        il.Emit(OpCodes.Ldloc, vListObj);
        il.Emit(OpCodes.Callvirt, listObjToArray);
        il.Emit(OpCodes.Ldloc, vArr);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Callvirt, arrCopyTo);
        il.Emit(OpCodes.Ldloc, vArr);
        il.Emit(OpCodes.Ret);

        // UnityEngine.{Mesh,Texture2D,Transform,GameObject}
        il.Append(lblUnityObj);
        il.Emit(OpCodes.Ldstr, "{");
        il.Emit(OpCodes.Callvirt, mEat);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, mDeserUnityInner);
        il.Emit(OpCodes.Stloc, vUnityObj);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "}");
        il.Emit(OpCodes.Callvirt, mEat);
        il.Emit(OpCodes.Ldloc, vUnityObj);
        il.Emit(OpCodes.Ret);

        changed.Add(m);
        log.Add(Tag + " repaired TinyJsonDeserializer::Deserialize(Type,Object)");
        return 1;
    }

    static int RepairRVOQuadtreeInsert(ModuleDefinition module, ISet<MethodDefinition> changed,
                                       List<string> log, List<string> errors)
    {
        MethodDefinition m = FindMethod(module, "Pathfinding.RVO.RVOQuadtree", "Insert", 1);
        if (m == null) { errors.Add(Tag + ": no RVOQuadtree::Insert(Agent)"); return 0; }

        MethodBody body = m.Body;
        Repairs.Cleanup.LongBranches(body);
        var insns = body.Instructions;

        // Locate the Rect local initialized from this.bounds
        VariableDefinition vRect = null;
        for (int i = 0; i + 1 < insns.Count; i++)
        {
            var fr = insns[i].Operand as FieldReference;
            if (insns[i].OpCode == OpCodes.Ldfld && fr != null &&
                fr.FullName == "UnityEngine.Rect Pathfinding.RVO.RVOQuadtree::bounds")
            {
                vRect = GetStlocVar(body, insns[i + 1]);
                break;
            }
        }
        if (vRect == null || vRect.VariableType.FullName != "UnityEngine.Rect")
        {
            errors.Add(Tag + ": RVOQuadtree::Insert missing bounds Rect local");
            return 0;
        }

        // Locate call Rect::MinMaxRect(...) followed by pop, and the broken set_x..set_height block
        int minMaxIdx = -1;
        int setHeightIdx = -1;
        for (int i = 0; i + 2 < insns.Count; i++)
        {
            var mr = insns[i].Operand as MethodReference;
            if (insns[i].OpCode == OpCodes.Call && mr != null &&
                mr.FullName == "UnityEngine.Rect UnityEngine.Rect::MinMaxRect(System.Single,System.Single,System.Single,System.Single)" &&
                insns[i + 1].OpCode == OpCodes.Pop)
            {
                minMaxIdx = i;
                for (int j = i + 2; j < insns.Count; j++)
                {
                    var mr2 = insns[j].Operand as MethodReference;
                    if (insns[j].OpCode == OpCodes.Call && mr2 != null &&
                        mr2.FullName == "System.Void UnityEngine.Rect::set_height(System.Single)")
                    {
                        setHeightIdx = j;
                        break;
                    }
                }
                break;
            }
        }
        if (minMaxIdx < 0 || setHeightIdx <= minMaxIdx + 2)
        {
            errors.Add(Tag + ": RVOQuadtree::Insert unexpected MinMaxRect/set_height layout");
            return 0;
        }

        int opaqueCount = 0;
        for (int i = minMaxIdx + 2; i <= setHeightIdx; i++)
        {
            if (IsRewindCall(insns[i], "Opaque")) opaqueCount++;
        }
        if (opaqueCount != 3)
        {
            errors.Add(Tag + ": RVOQuadtree::Insert expected 3 Opaque calls in MinMaxRect block, found " + opaqueCount);
            return 0;
        }

        // Store the Rect returned by Rect.MinMaxRect directly into vRect and NOP the broken copy
        insns[minMaxIdx + 1].OpCode = OpCodes.Stloc;
        insns[minMaxIdx + 1].Operand = vRect;
        NopRange(insns, minMaxIdx + 2, setHeightIdx + 1);
        DropLeadingNote(body);
        changed.Add(m);
        log.Add(Tag + " repaired RVOQuadtree::Insert(Agent)");
        return 1;
    }

    static int RepairAgentVOCtor(ModuleDefinition module, ISet<MethodDefinition> changed,
                                 List<string> log, List<string> errors)
    {
        MethodDefinition m = FindMethod(module, "Pathfinding.RVO.Sampled.Agent/VO", ".ctor", 5);
        if (m == null) { errors.Add(Tag + ": no Agent/VO::.ctor(5)"); return 0; }

        TypeDefinition voTd = m.DeclaringType;
        FieldDefinition fLine1 = voTd.Fields.FirstOrDefault(f => f.Name == "line1");
        FieldDefinition fLine2 = voTd.Fields.FirstOrDefault(f => f.Name == "line2");
        FieldDefinition fDir1 = voTd.Fields.FirstOrDefault(f => f.Name == "dir1");
        FieldDefinition fDir2 = voTd.Fields.FirstOrDefault(f => f.Name == "dir2");
        FieldDefinition fCutoffLine = voTd.Fields.FirstOrDefault(f => f.Name == "cutoffLine");
        FieldDefinition fCutoffDir = voTd.Fields.FirstOrDefault(f => f.Name == "cutoffDir");
        FieldDefinition fCircleCenter = voTd.Fields.FirstOrDefault(f => f.Name == "circleCenter");
        FieldDefinition fColliding = voTd.Fields.FirstOrDefault(f => f.Name == "colliding");
        FieldDefinition fRadius = voTd.Fields.FirstOrDefault(f => f.Name == "radius");
        FieldDefinition fWeightFactor = voTd.Fields.FirstOrDefault(f => f.Name == "weightFactor");
        FieldDefinition fWeightBonus = voTd.Fields.FirstOrDefault(f => f.Name == "weightBonus");
        FieldDefinition fSegStart = voTd.Fields.FirstOrDefault(f => f.Name == "segmentStart");
        FieldDefinition fSegEnd = voTd.Fields.FirstOrDefault(f => f.Name == "segmentEnd");
        FieldDefinition fSegment = voTd.Fields.FirstOrDefault(f => f.Name == "segment");

        FieldReference vec2X = FindFieldRef(m, "System.Single UnityEngine.Vector2::x");
        FieldReference vec2Y = FindFieldRef(m, "System.Single UnityEngine.Vector2::y");
        MethodReference vec2Ctor = FindCall(m, "System.Void UnityEngine.Vector2::.ctor(System.Single,System.Single)");
        MethodReference vec2Mag = FindCall(m, "System.Single UnityEngine.Vector2::get_magnitude()");
        MethodReference vec2Norm = FindCall(m, "UnityEngine.Vector2 UnityEngine.Vector2::get_normalized()");
        MethodReference vec2Zero = FindCall(m, "UnityEngine.Vector2 UnityEngine.Vector2::get_zero()");
        MethodReference mathAcos = FindCall(m, "System.Double System.Math::Acos(System.Double)") ?? MakeMathUnary(module, "Acos");
        MethodReference mathAbsF = FindCall(m, "System.Single System.Math::Abs(System.Single)");

        if (fLine1 == null || fLine2 == null || fDir1 == null || fDir2 == null ||
            fCutoffLine == null || fCutoffDir == null || fCircleCenter == null ||
            fColliding == null || fRadius == null || fWeightFactor == null || fWeightBonus == null ||
            fSegStart == null || fSegEnd == null || fSegment == null ||
            vec2X == null || vec2Y == null || vec2Ctor == null || vec2Mag == null ||
            vec2Norm == null || vec2Zero == null || mathAcos == null || mathAbsF == null)
        {
            errors.Add(Tag + ": Agent/VO::.ctor missing expected fields or refs");
            return 0;
        }

        MethodReference mathExp = MakeMathUnary(module, "Exp");
        MethodReference mathCos = MakeMathUnary(module, "Cos");
        MethodReference mathSin = MakeMathUnary(module, "Sin");
        MethodReference mathAtan2 = MakeMathBinary(module, "Atan2");

        TypeReference tVec2 = m.Parameters[0].ParameterType;
        ParameterDefinition pCenter = m.Parameters[0];
        ParameterDefinition pOffset = m.Parameters[1];
        ParameterDefinition pRadius = m.Parameters[2];
        ParameterDefinition pInvDt = m.Parameters[3];
        ParameterDefinition pInvDeltaTime = m.Parameters[4];

        m.Body = new MethodBody(m) { InitLocals = true };
        var vCenter = new VariableDefinition(tVec2);
        var vGlobalCenter = new VariableDefinition(tVec2);
        var vTmp = new VariableDefinition(tVec2);
        var vRatio = new VariableDefinition(module.TypeSystem.Single);
        var vScale = new VariableDefinition(module.TypeSystem.Single);
        var vRadius = new VariableDefinition(module.TypeSystem.Single);
        var vAlpha = new VariableDefinition(module.TypeSystem.Single);
        var vRatioCos = new VariableDefinition(module.TypeSystem.Single);
        var vDelta = new VariableDefinition(module.TypeSystem.Single);
        var vAngle = new VariableDefinition(module.TypeSystem.Single);
        var vUx = new VariableDefinition(module.TypeSystem.Single);
        var vUy = new VariableDefinition(module.TypeSystem.Single);

        m.Body.Variables.Add(vCenter);
        m.Body.Variables.Add(vGlobalCenter);
        m.Body.Variables.Add(vTmp);
        m.Body.Variables.Add(vRatio);
        m.Body.Variables.Add(vScale);
        m.Body.Variables.Add(vRadius);
        m.Body.Variables.Add(vAlpha);
        m.Body.Variables.Add(vRatioCos);
        m.Body.Variables.Add(vDelta);
        m.Body.Variables.Add(vAngle);
        m.Body.Variables.Add(vUx);
        m.Body.Variables.Add(vUy);

        ILProcessor il = m.Body.GetILProcessor();

        // vCenter = center;
        il.Emit(OpCodes.Ldarg, pCenter);
        il.Emit(OpCodes.Stloc, vCenter);

        // weightFactor = 1f; weightBonus = 0f;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_R4, 1f);
        il.Emit(OpCodes.Stfld, fWeightFactor);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_R4, 0f);
        il.Emit(OpCodes.Stfld, fWeightBonus);

        // vGlobalCenter = new Vector2(center.x * inverseDt + offset.x, center.y * inverseDt + offset.y);
        // circleCenter = vGlobalCenter;
        il.Emit(OpCodes.Ldloca, vCenter);
        il.Emit(OpCodes.Ldfld, vec2X);
        il.Emit(OpCodes.Ldarg, pInvDt);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Ldarga, pOffset);
        il.Emit(OpCodes.Ldfld, vec2X);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldloca, vCenter);
        il.Emit(OpCodes.Ldfld, vec2Y);
        il.Emit(OpCodes.Ldarg, pInvDt);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Ldarga, pOffset);
        il.Emit(OpCodes.Ldfld, vec2Y);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Newobj, vec2Ctor);
        il.Emit(OpCodes.Stloc, vGlobalCenter);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, vGlobalCenter);
        il.Emit(OpCodes.Stfld, fCircleCenter);

        // float ratio = (center.x * center.x + center.y * center.y) / (radius * radius);
        // weightFactor = 4f * (float)Math.Exp(-(double)(ratio * ratio)) + 1f;
        il.Emit(OpCodes.Ldloca, vCenter);
        il.Emit(OpCodes.Ldfld, vec2X);
        il.Emit(OpCodes.Ldloca, vCenter);
        il.Emit(OpCodes.Ldfld, vec2X);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Ldloca, vCenter);
        il.Emit(OpCodes.Ldfld, vec2Y);
        il.Emit(OpCodes.Ldloca, vCenter);
        il.Emit(OpCodes.Ldfld, vec2Y);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldarg, pRadius);
        il.Emit(OpCodes.Ldarg, pRadius);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Div);
        il.Emit(OpCodes.Stloc, vRatio);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, vRatio);
        il.Emit(OpCodes.Ldloc, vRatio);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Neg);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Call, mathExp);
        il.Emit(OpCodes.Conv_R4);
        il.Emit(OpCodes.Ldc_R4, 4f);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Ldc_R4, 1f);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stfld, fWeightFactor);

        Instruction lblElse = il.Create(OpCodes.Ldarg_0);
        Instruction lblDone = il.Create(OpCodes.Ldarg_0);

        // if (vCenter.magnitude < radius)
        il.Emit(OpCodes.Ldloca, vCenter);
        il.Emit(OpCodes.Call, vec2Mag);
        il.Emit(OpCodes.Ldarg, pRadius);
        il.Emit(OpCodes.Bge, lblElse);

        // colliding = true;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stfld, fColliding);

        // vScale = (vCenter.magnitude - radius - 0.001f) * 0.3f * inverseDeltaTime;
        il.Emit(OpCodes.Ldloca, vCenter);
        il.Emit(OpCodes.Call, vec2Mag);
        il.Emit(OpCodes.Ldarg, pRadius);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Ldc_R4, 0.001f);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Ldc_R4, 0.3f);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Ldarg, pInvDeltaTime);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Stloc, vScale);

        // vTmp = vCenter.normalized * vScale;
        il.Emit(OpCodes.Ldloca, vCenter);
        il.Emit(OpCodes.Call, vec2Norm);
        il.Emit(OpCodes.Stloc, vTmp);
        il.Emit(OpCodes.Ldloca, vTmp);
        il.Emit(OpCodes.Ldfld, vec2X);
        il.Emit(OpCodes.Ldloc, vScale);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Ldloca, vTmp);
        il.Emit(OpCodes.Ldfld, vec2Y);
        il.Emit(OpCodes.Ldloc, vScale);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Newobj, vec2Ctor);
        il.Emit(OpCodes.Stloc, vTmp);

        // line1 = vTmp + offset;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloca, vTmp);
        il.Emit(OpCodes.Ldfld, vec2X);
        il.Emit(OpCodes.Ldarga, pOffset);
        il.Emit(OpCodes.Ldfld, vec2X);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldloca, vTmp);
        il.Emit(OpCodes.Ldfld, vec2Y);
        il.Emit(OpCodes.Ldarga, pOffset);
        il.Emit(OpCodes.Ldfld, vec2Y);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Newobj, vec2Ctor);
        il.Emit(OpCodes.Stfld, fLine1);

        // dir1 = new Vector2(vTmp.y, -vTmp.x).normalized;
        il.Emit(OpCodes.Ldloca, vTmp);
        il.Emit(OpCodes.Ldfld, vec2Y);
        il.Emit(OpCodes.Ldloca, vTmp);
        il.Emit(OpCodes.Ldfld, vec2X);
        il.Emit(OpCodes.Neg);
        il.Emit(OpCodes.Newobj, vec2Ctor);
        il.Emit(OpCodes.Stloc, vTmp);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloca, vTmp);
        il.Emit(OpCodes.Call, vec2Norm);
        il.Emit(OpCodes.Stfld, fDir1);

        // cutoffDir = cutoffLine = dir2 = line2 = Vector2.zero; radius = 0f;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, vec2Zero);
        il.Emit(OpCodes.Stfld, fCutoffDir);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, vec2Zero);
        il.Emit(OpCodes.Stfld, fCutoffLine);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, vec2Zero);
        il.Emit(OpCodes.Stfld, fDir2);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, vec2Zero);
        il.Emit(OpCodes.Stfld, fLine2);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_R4, 0f);
        il.Emit(OpCodes.Stfld, fRadius);
        il.Emit(OpCodes.Br, lblDone);

        // else: colliding = false;
        il.Append(lblElse);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stfld, fColliding);

        // vCenter *= inverseDt; vRadius = radius * inverseDt;
        il.Emit(OpCodes.Ldloca, vCenter);
        il.Emit(OpCodes.Ldfld, vec2X);
        il.Emit(OpCodes.Ldarg, pInvDt);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Ldloca, vCenter);
        il.Emit(OpCodes.Ldfld, vec2Y);
        il.Emit(OpCodes.Ldarg, pInvDt);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Newobj, vec2Ctor);
        il.Emit(OpCodes.Stloc, vCenter);

        il.Emit(OpCodes.Ldarg, pRadius);
        il.Emit(OpCodes.Ldarg, pInvDt);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Stloc, vRadius);

        // vTmp = vCenter.normalized * (vCenter.magnitude - vRadius + 0.001f);
        il.Emit(OpCodes.Ldloca, vCenter);
        il.Emit(OpCodes.Call, vec2Mag);
        il.Emit(OpCodes.Ldloc, vRadius);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Ldc_R4, 0.001f);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vScale);

        il.Emit(OpCodes.Ldloca, vCenter);
        il.Emit(OpCodes.Call, vec2Norm);
        il.Emit(OpCodes.Stloc, vTmp);
        il.Emit(OpCodes.Ldloca, vTmp);
        il.Emit(OpCodes.Ldfld, vec2X);
        il.Emit(OpCodes.Ldloc, vScale);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Ldloca, vTmp);
        il.Emit(OpCodes.Ldfld, vec2Y);
        il.Emit(OpCodes.Ldloc, vScale);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Newobj, vec2Ctor);
        il.Emit(OpCodes.Stloc, vTmp);

        // cutoffLine = vTmp + offset;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloca, vTmp);
        il.Emit(OpCodes.Ldfld, vec2X);
        il.Emit(OpCodes.Ldarga, pOffset);
        il.Emit(OpCodes.Ldfld, vec2X);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldloca, vTmp);
        il.Emit(OpCodes.Ldfld, vec2Y);
        il.Emit(OpCodes.Ldarga, pOffset);
        il.Emit(OpCodes.Ldfld, vec2Y);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Newobj, vec2Ctor);
        il.Emit(OpCodes.Stfld, fCutoffLine);

        // cutoffDir = new Vector2(-vTmp.y, vTmp.x).normalized;
        il.Emit(OpCodes.Ldloca, vTmp);
        il.Emit(OpCodes.Ldfld, vec2Y);
        il.Emit(OpCodes.Neg);
        il.Emit(OpCodes.Ldloca, vTmp);
        il.Emit(OpCodes.Ldfld, vec2X);
        il.Emit(OpCodes.Newobj, vec2Ctor);
        il.Emit(OpCodes.Stloc, vTmp);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloca, vTmp);
        il.Emit(OpCodes.Call, vec2Norm);
        il.Emit(OpCodes.Stfld, fCutoffDir);

        // vAlpha = (float)Math.Atan2(-vCenter.y, -vCenter.x);
        il.Emit(OpCodes.Ldloca, vCenter);
        il.Emit(OpCodes.Ldfld, vec2Y);
        il.Emit(OpCodes.Neg);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Ldloca, vCenter);
        il.Emit(OpCodes.Ldfld, vec2X);
        il.Emit(OpCodes.Neg);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Call, mathAtan2);
        il.Emit(OpCodes.Conv_R4);
        il.Emit(OpCodes.Stloc, vAlpha);

        // vRatioCos = vRadius / vCenter.magnitude; clamp to [-1f, 1f]
        Instruction clampLo = il.Create(OpCodes.Ldloc, vRatioCos);
        Instruction afterClamp = il.Create(OpCodes.Ldloc, vRatioCos);
        il.Emit(OpCodes.Ldloc, vRadius);
        il.Emit(OpCodes.Ldloca, vCenter);
        il.Emit(OpCodes.Call, vec2Mag);
        il.Emit(OpCodes.Div);
        il.Emit(OpCodes.Stloc, vRatioCos);
        il.Emit(OpCodes.Ldloc, vRatioCos);
        il.Emit(OpCodes.Ldc_R4, 1f);
        il.Emit(OpCodes.Ble_Un, clampLo);
        il.Emit(OpCodes.Ldc_R4, 1f);
        il.Emit(OpCodes.Stloc, vRatioCos);
        il.Append(clampLo);
        il.Emit(OpCodes.Ldc_R4, -1f);
        il.Emit(OpCodes.Bge_Un, afterClamp);
        il.Emit(OpCodes.Ldc_R4, -1f);
        il.Emit(OpCodes.Stloc, vRatioCos);

        // vDelta = Math.Abs((float)Math.Acos(vRatioCos)); this.radius = vRadius;
        il.Append(afterClamp);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Call, mathAcos);
        il.Emit(OpCodes.Conv_R4);
        il.Emit(OpCodes.Call, mathAbsF);
        il.Emit(OpCodes.Stloc, vDelta);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, vRadius);
        il.Emit(OpCodes.Stfld, fRadius);

        // u1 = (cos(alpha + delta), sin(alpha + delta)); dir1 = (u1.y, -u1.x); line1 = u1 * vRadius + vGlobalCenter;
        il.Emit(OpCodes.Ldloc, vAlpha);
        il.Emit(OpCodes.Ldloc, vDelta);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vAngle);
        il.Emit(OpCodes.Ldloc, vAngle);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Call, mathCos);
        il.Emit(OpCodes.Conv_R4);
        il.Emit(OpCodes.Stloc, vUx);
        il.Emit(OpCodes.Ldloc, vAngle);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Call, mathSin);
        il.Emit(OpCodes.Conv_R4);
        il.Emit(OpCodes.Stloc, vUy);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, vUy);
        il.Emit(OpCodes.Ldloc, vUx);
        il.Emit(OpCodes.Neg);
        il.Emit(OpCodes.Newobj, vec2Ctor);
        il.Emit(OpCodes.Stfld, fDir1);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, vUx);
        il.Emit(OpCodes.Ldloc, vRadius);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Ldloca, vGlobalCenter);
        il.Emit(OpCodes.Ldfld, vec2X);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldloc, vUy);
        il.Emit(OpCodes.Ldloc, vRadius);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Ldloca, vGlobalCenter);
        il.Emit(OpCodes.Ldfld, vec2Y);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Newobj, vec2Ctor);
        il.Emit(OpCodes.Stfld, fLine1);

        // u2 = (cos(alpha - delta), sin(alpha - delta)); dir2 = (u2.y, -u2.x); line2 = u2 * vRadius + vGlobalCenter;
        il.Emit(OpCodes.Ldloc, vAlpha);
        il.Emit(OpCodes.Ldloc, vDelta);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Stloc, vAngle);
        il.Emit(OpCodes.Ldloc, vAngle);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Call, mathCos);
        il.Emit(OpCodes.Conv_R4);
        il.Emit(OpCodes.Stloc, vUx);
        il.Emit(OpCodes.Ldloc, vAngle);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Call, mathSin);
        il.Emit(OpCodes.Conv_R4);
        il.Emit(OpCodes.Stloc, vUy);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, vUy);
        il.Emit(OpCodes.Ldloc, vUx);
        il.Emit(OpCodes.Neg);
        il.Emit(OpCodes.Newobj, vec2Ctor);
        il.Emit(OpCodes.Stfld, fDir2);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, vUx);
        il.Emit(OpCodes.Ldloc, vRadius);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Ldloca, vGlobalCenter);
        il.Emit(OpCodes.Ldfld, vec2X);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldloc, vUy);
        il.Emit(OpCodes.Ldloc, vRadius);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Ldloca, vGlobalCenter);
        il.Emit(OpCodes.Ldfld, vec2Y);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Newobj, vec2Ctor);
        il.Emit(OpCodes.Stfld, fLine2);

        // segmentStart = Vector2.zero; segmentEnd = Vector2.zero; segment = false;
        il.Append(lblDone);
        il.Emit(OpCodes.Call, vec2Zero);
        il.Emit(OpCodes.Stfld, fSegStart);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, vec2Zero);
        il.Emit(OpCodes.Stfld, fSegEnd);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stfld, fSegment);
        il.Emit(OpCodes.Ret);

        changed.Add(m);
        log.Add(Tag + " repaired Agent/VO::.ctor(Vector2,Vector2,Single,Single,Single)");
        return 1;
    }

    // Rewind kept only desiredVelocity.x, then tried to recover y by shifting
    // that 32-bit float's bits by 32. Pass the entire vector to the VO bias test.
    static int RepairAgentDesiredVelocity(ModuleDefinition module, ISet<MethodDefinition> changed,
                                          List<string> log, List<string> errors)
    {
        const string agent = "Pathfinding.RVO.Sampled.Agent";
        MethodDefinition m = FindMethod(module, agent, "CalculateVelocity", 1);
        if (m == null) { errors.Add(Tag + ": no Agent::CalculateVelocity"); return 0; }
        var ins = m.Body.Instructions;
        var velocity = FindFieldRef(m, "UnityEngine.Vector2 " + agent + "::desiredVelocity");
        var x = FindFieldRef(m, "System.Single UnityEngine.Vector2::x");
        var gradient = FindCall(m, "UnityEngine.Vector2 " + agent + "/VO::Gradient(UnityEngine.Vector2,System.Single&)");
        int site = -1;
        for (int i = 1; i + 19 < ins.Count; i++)
        {
            if (ins[i - 1].OpCode != OpCodes.Ldarg_0 || ins[i].OpCode != OpCodes.Ldflda ||
                ins[i].Operand != velocity || ins[i + 1].OpCode != OpCodes.Ldfld || ins[i + 1].Operand != x)
                continue;
            var scalar = GetStlocVar(m.Body, ins[i + 2]);
            var vector = GetStlocVar(m.Body, ins[i + 13]);
            if (scalar == null || scalar.VariableType.MetadataType != MetadataType.Single ||
                GetLdlocVar(m.Body, ins[i + 3]) != scalar || ins[i + 4].OpCode != OpCodes.Ldloca_S ||
                ins[i + 4].Operand != scalar || ins[i + 5].OpCode != OpCodes.Ldobj ||
                ins[i + 5].Operand.ToString() != "System.Int32" || ins[i + 6].OpCode != OpCodes.Ldc_I4_S ||
                (sbyte)ins[i + 6].Operand != 32 || ins[i + 7].OpCode != OpCodes.Shr_Un ||
                ins[i + 8].OpCode != OpCodes.Conv_I4 || ins[i + 9].OpCode != OpCodes.Call ||
                ins[i + 9].Operand.ToString() != "System.Byte[] System.BitConverter::GetBytes(System.Int32)" ||
                ins[i + 10].OpCode != OpCodes.Ldc_I4_0 || ins[i + 11].OpCode != OpCodes.Call ||
                ins[i + 11].Operand.ToString() != "System.Single System.BitConverter::ToSingle(System.Byte[],System.Int32)" ||
                ins[i + 12].OpCode != OpCodes.Newobj ||
                ins[i + 12].Operand.ToString() != "System.Void UnityEngine.Vector2::.ctor(System.Single,System.Single)" ||
                vector == null || vector.VariableType.FullName != "UnityEngine.Vector2" ||
                GetLdlocVar(m.Body, ins[i + 17]) != vector || ins[i + 19].OpCode != OpCodes.Call ||
                ins[i + 19].Operand != gradient)
                continue;
            if (site >= 0) { errors.Add(Tag + ": ambiguous Agent::CalculateVelocity bias"); return 0; }
            site = i;
        }
        if (site < 0) { errors.Add(Tag + ": unexpected Agent::CalculateVelocity bias"); return 0; }
        ins[site].OpCode = OpCodes.Ldfld;
        NopRange(ins, site + 1, site + 13);
        changed.Add(m);
        log.Add(Tag + " repaired Agent::CalculateVelocity desired velocity vector");
        return 1;
    }

    static int RepairAgentVOGradient(ModuleDefinition module, ISet<MethodDefinition> changed,
                                     List<string> log, List<string> errors)
    {
        MethodDefinition m = FindMethod(module, "Pathfinding.RVO.Sampled.Agent/VO", "Gradient", 2);
        if (m == null) { errors.Add(Tag + ": no Agent/VO::Gradient(Vector2,Single&)"); return 0; }

        FieldReference vec2X = FindFieldRef(m, "System.Single UnityEngine.Vector2::x");
        FieldReference vec2Y = FindFieldRef(m, "System.Single UnityEngine.Vector2::y");
        if (vec2X == null || vec2Y == null)
        {
            errors.Add(Tag + ": Agent/VO::Gradient missing Vector2::x/y refs");
            return 0;
        }

        MethodBody body = m.Body;
        Repairs.Cleanup.LongBranches(body);
        var insns = body.Instructions;
        ILProcessor il = body.GetILProcessor();

        int hits = 0;
        for (int i = 0; i + 1 < insns.Count; i++)
        {
            var mr = insns[i].Operand as MethodReference;
            if (insns[i].OpCode != OpCodes.Call || mr == null ||
                mr.FullName != "UnityEngine.Vector2 Pathfinding.VectorMath::Normalize(UnityEngine.Vector2,System.Single&)")
                continue;

            VariableDefinition vDir = GetStlocVar(body, insns[i + 1]);
            if (vDir == null || vDir.VariableType.FullName != "UnityEngine.Vector2") continue;

            // Find ldstr "__struct_bits(...)"; call __Rewind::Opaque; stloc
            int opaqueIdx = -1;
            int stobjIdx = -1;
            int brIdx = -1;
            int limit = Math.Min(insns.Count, i + 25);
            for (int j = i + 2; j + 2 < limit; j++)
            {
                if (opaqueIdx < 0 && insns[j].OpCode == OpCodes.Ldstr &&
                    ((string)insns[j].Operand).StartsWith("__struct_bits(") &&
                    IsRewindCall(insns[j + 1], "Opaque") &&
                    GetStlocVar(body, insns[j + 2]) != null)
                {
                    opaqueIdx = j;
                }
                else if (opaqueIdx >= 0 && stobjIdx < 0 && insns[j].OpCode == OpCodes.Stobj)
                {
                    stobjIdx = j;
                }
                else if (stobjIdx >= 0 && insns[j].OpCode == OpCodes.Br)
                {
                    brIdx = j;
                    break;
                }
            }
            if (opaqueIdx < 0 || stobjIdx < 0 || brIdx <= stobjIdx + 1) continue;

            // Verify target of br consumes (V1, V0) into Vector2::.ctor
            var brTarget = insns[brIdx].Operand as Instruction;
            if (brTarget == null) continue;
            int tIdx = insns.IndexOf(brTarget);
            if (tIdx < 0 || tIdx + 3 >= insns.Count ||
                insns[tIdx + 1].OpCode != OpCodes.Ldloc_1 ||
                insns[tIdx + 2].OpCode != OpCodes.Ldloc_0)
                continue;

            // NOP the Opaque("__struct_bits(...)") + stloc, keep *weight = radius - dist (up through stobj),
            // and replace the broken V0/V1 setup before br with V1 = vDir.x; V0 = vDir.y;
            NopRange(insns, opaqueIdx, opaqueIdx + 3);
            Instruction stobjIns = insns[stobjIdx];
            NopRange(insns, stobjIdx + 1, brIdx);
            InsertSequenceAfter(il, stobjIns,
                il.Create(OpCodes.Ldloca, vDir),
                il.Create(OpCodes.Ldfld, vec2X),
                il.Create(OpCodes.Stloc_1),
                il.Create(OpCodes.Ldloca, vDir),
                il.Create(OpCodes.Ldfld, vec2Y),
                il.Create(OpCodes.Stloc_0)
            );
            hits++;
        }

        if (hits != 2)
        {
            errors.Add(Tag + ": Agent/VO::Gradient expected 2 __struct_bits sites, found " + hits);
            return 0;
        }
        DropLeadingNote(body);
        changed.Add(m);
        log.Add(Tag + " repaired Agent/VO::Gradient(Vector2,Single&) (2 sites)");
        return 1;
    }

    static int RepairFunnelSplitIntoParts(ModuleDefinition module, ISet<MethodDefinition> changed,
                                          List<string> log, List<string> errors)
    {
        MethodDefinition m = FindMethod(module, "Pathfinding.Funnel", "SplitIntoParts", 1);
        if (m == null) { errors.Add(Tag + ": no Funnel::SplitIntoParts(Path)"); return 0; }

        TypeDefinition pathTd = module.GetType("Pathfinding.Path");
        TypeDefinition nodeTd = module.GetType("Pathfinding.GraphNode");
        TypeDefinition triNodeTd = module.GetType("Pathfinding.TriangleMeshNode");
        TypeDefinition gridBaseTd = module.GetType("Pathfinding.GridNodeBase");
        TypeDefinition link3Td = module.GetType("Pathfinding.NodeLink3Node");
        TypeDefinition partTd = FindType(module, "Pathfinding.Funnel/PathPart");

        FieldDefinition fPath = pathTd != null ? pathTd.Fields.FirstOrDefault(f => f.Name == "path") : null;
        FieldDefinition fVectorPath = pathTd != null ? pathTd.Fields.FirstOrDefault(f => f.Name == "vectorPath") : null;
        FieldDefinition fNodePos = nodeTd != null ? nodeTd.Fields.FirstOrDefault(f => f.Name == "position") : null;
        MethodDefinition getGraphIndex = nodeTd != null ? nodeTd.Methods.FirstOrDefault(x => x.Name == "get_GraphIndex" && x.Parameters.Count == 0) : null;

        FieldDefinition fStartIndex = partTd != null ? partTd.Fields.FirstOrDefault(f => f.Name == "startIndex") : null;
        FieldDefinition fEndIndex = partTd != null ? partTd.Fields.FirstOrDefault(f => f.Name == "endIndex") : null;
        FieldDefinition fStartPoint = partTd != null ? partTd.Fields.FirstOrDefault(f => f.Name == "startPoint") : null;
        FieldDefinition fEndPoint = partTd != null ? partTd.Fields.FirstOrDefault(f => f.Name == "endPoint") : null;
        FieldDefinition fIsLink = partTd != null ? partTd.Fields.FirstOrDefault(f => f.Name == "isLink") : null;

        MethodReference listPoolClaim = FindCall(m, "System.Collections.Generic.List`1<T> Pathfinding.Util.ListPool`1<Pathfinding.Funnel/PathPart>::Claim()");
        MethodReference listNodeCount = FindCall(m, "System.Int32 System.Collections.Generic.List`1<Pathfinding.GraphNode>::get_Count()");
        MethodReference listNodeGetItem = FindCall(m, "!0 System.Collections.Generic.List`1<Pathfinding.GraphNode>::get_Item(System.Int32)");
        MethodReference listVecCount = FindCall(m, "System.Int32 System.Collections.Generic.List`1<UnityEngine.Vector3>::get_Count()");
        MethodReference listVecGetItem = module.GetMemberReferences().OfType<MethodReference>()
            .FirstOrDefault(r => r.FullName == "!0 System.Collections.Generic.List`1<UnityEngine.Vector3>::get_Item(System.Int32)");
        MethodReference listPartAdd = FindCall(m, "System.Void System.Collections.Generic.List`1<Pathfinding.Funnel/PathPart>::Add(!0)");
        MethodReference int3ToVec3 = FindCall(m, "UnityEngine.Vector3 Pathfinding.Int3::op_Explicit(Pathfinding.Int3)");
        MethodReference getNodeLink = FindCall(m, "Pathfinding.NodeLink2 Pathfinding.NodeLink2::GetNodeLink(Pathfinding.GraphNode)");
        MethodReference unityObjNeq = FindCall(m, "System.Boolean UnityEngine.Object::op_Inequality(UnityEngine.Object,UnityEngine.Object)");
        MethodReference intToStr = FindCall(m, "System.String System.Int32::ToString()");
        MethodReference strConcat = FindCall(m, "System.String System.String::Concat(System.String,System.String)");
        MethodReference exCtor = FindCall(m, "System.Void System.Exception::.ctor(System.String)");

        if (triNodeTd == null || gridBaseTd == null || link3Td == null || partTd == null ||
            fPath == null || fVectorPath == null || fNodePos == null || getGraphIndex == null ||
            fStartIndex == null || fEndIndex == null || fStartPoint == null || fEndPoint == null || fIsLink == null ||
            listPoolClaim == null || listNodeCount == null || listNodeGetItem == null ||
            listVecCount == null || listVecGetItem == null || listPartAdd == null ||
            int3ToVec3 == null || getNodeLink == null || unityObjNeq == null ||
            intToStr == null || strConcat == null || exCtor == null)
        {
            errors.Add(Tag + ": Funnel::SplitIntoParts missing expected types or refs");
            return 0;
        }

        m.Body = new MethodBody(m) { InitLocals = true };
        var vNodes = new VariableDefinition(fPath.FieldType);
        var vResult = new VariableDefinition(m.ReturnType);
        var vI = new VariableDefinition(module.TypeSystem.Int32);
        var vNode = new VariableDefinition(nodeTd);
        var vPart = new VariableDefinition(partTd);
        var vGraphIdx = new VariableDefinition(module.TypeSystem.UInt32);
        var vDiff = new VariableDefinition(module.TypeSystem.Int32);

        m.Body.Variables.Add(vNodes);
        m.Body.Variables.Add(vResult);
        m.Body.Variables.Add(vI);
        m.Body.Variables.Add(vNode);
        m.Body.Variables.Add(vPart);
        m.Body.Variables.Add(vGraphIdx);
        m.Body.Variables.Add(vDiff);

        ILProcessor il = m.Body.GetILProcessor();

        Instruction lblRet = il.Create(OpCodes.Ldloc, vResult);
        Instruction lblLoopCond = il.Create(OpCodes.Ldloc, vI);
        Instruction lblLoopBody = il.Create(OpCodes.Ldloc, vNodes);
        Instruction lblLoopStep = il.Create(OpCodes.Ldloc, vI);
        Instruction lblMeshOrGrid = il.Create(OpCodes.Ldloca, vPart);
        Instruction lblInner1Cond = il.Create(OpCodes.Ldloc, vI);
        Instruction lblInner1Body = il.Create(OpCodes.Ldloc, vNodes);
        Instruction lblInner1Step = il.Create(OpCodes.Ldloc, vI);
        Instruction lblInner1Done = il.Create(OpCodes.Ldloc, vI);
        Instruction lblStartPrevNode = il.Create(OpCodes.Ldloca, vPart);
        Instruction lblSetEndPt = il.Create(OpCodes.Ldloca, vPart);
        Instruction lblEndNextNode = il.Create(OpCodes.Ldloca, vPart);
        Instruction lblFinishMesh = il.Create(OpCodes.Ldloca, vPart);
        Instruction lblCheckLink2 = il.Create(OpCodes.Ldloc, vNode);
        Instruction lblInner2Cond = il.Create(OpCodes.Ldloc, vI);
        Instruction lblInner2Body = il.Create(OpCodes.Ldloc, vNodes);
        Instruction lblInner2Done = il.Create(OpCodes.Ldloc, vI);
        Instruction lblLinkLenOk = il.Create(OpCodes.Ldloca, vPart);
        Instruction lblThrowUnsupported = il.Create(OpCodes.Ldstr, "Unsupported node type or null node");

        // var nodes = path.path; var result = ListPool<PathPart>.Claim();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fPath);
        il.Emit(OpCodes.Stloc, vNodes);
        il.Emit(OpCodes.Call, listPoolClaim);
        il.Emit(OpCodes.Stloc, vResult);

        // if (nodes == null || nodes.Count == 0) return result;
        il.Emit(OpCodes.Ldloc, vNodes);
        il.Emit(OpCodes.Brfalse, lblRet);
        il.Emit(OpCodes.Ldloc, vNodes);
        il.Emit(OpCodes.Callvirt, listNodeCount);
        il.Emit(OpCodes.Brfalse, lblRet);

        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, vI);
        il.Emit(OpCodes.Br, lblLoopCond);

        // for (int i = 0; i < nodes.Count; i++)
        il.Append(lblLoopBody);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Callvirt, listNodeGetItem);
        il.Emit(OpCodes.Stloc, vNode);

        // if (node is TriangleMeshNode || node is GridNodeBase)
        il.Emit(OpCodes.Ldloc, vNode);
        il.Emit(OpCodes.Isinst, triNodeTd);
        il.Emit(OpCodes.Brtrue, lblMeshOrGrid);
        il.Emit(OpCodes.Ldloc, vNode);
        il.Emit(OpCodes.Isinst, gridBaseTd);
        il.Emit(OpCodes.Brfalse, lblCheckLink2);

        // Mesh/Grid part
        il.Append(lblMeshOrGrid);
        il.Emit(OpCodes.Initobj, partTd);
        il.Emit(OpCodes.Ldloca, vPart);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Stfld, fStartIndex);
        il.Emit(OpCodes.Ldloc, vNode);
        il.Emit(OpCodes.Callvirt, getGraphIndex);
        il.Emit(OpCodes.Stloc, vGraphIdx);
        il.Emit(OpCodes.Br, lblInner1Cond);

        // for (; i < nodes.Count; i++) if (nodes[i].GraphIndex != gIdx && !(nodes[i] is NodeLink3Node)) break;
        il.Append(lblInner1Body);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Callvirt, listNodeGetItem);
        il.Emit(OpCodes.Stloc, vNode);
        il.Emit(OpCodes.Ldloc, vNode);
        il.Emit(OpCodes.Callvirt, getGraphIndex);
        il.Emit(OpCodes.Ldloc, vGraphIdx);
        il.Emit(OpCodes.Beq, lblInner1Step);
        il.Emit(OpCodes.Ldloc, vNode);
        il.Emit(OpCodes.Isinst, link3Td);
        il.Emit(OpCodes.Brfalse, lblInner1Done);

        il.Append(lblInner1Step);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vI);

        il.Append(lblInner1Cond);
        il.Emit(OpCodes.Ldloc, vNodes);
        il.Emit(OpCodes.Callvirt, listNodeCount);
        il.Emit(OpCodes.Blt, lblInner1Body);

        // i--; part.endIndex = i;
        il.Append(lblInner1Done);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Stloc, vI);
        il.Emit(OpCodes.Ldloca, vPart);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Stfld, fEndIndex);

        // part.startPoint = (part.startIndex == 0) ? path.vectorPath[0] : (Vector3)nodes[part.startIndex - 1].position;
        il.Emit(OpCodes.Ldloca, vPart);
        il.Emit(OpCodes.Ldfld, fStartIndex);
        il.Emit(OpCodes.Brtrue, lblStartPrevNode);
        il.Emit(OpCodes.Ldloca, vPart);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fVectorPath);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Callvirt, listVecGetItem);
        il.Emit(OpCodes.Stfld, fStartPoint);
        il.Emit(OpCodes.Br, lblSetEndPt);

        il.Append(lblStartPrevNode);
        il.Emit(OpCodes.Ldloc, vNodes);
        il.Emit(OpCodes.Ldloca, vPart);
        il.Emit(OpCodes.Ldfld, fStartIndex);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Callvirt, listNodeGetItem);
        il.Emit(OpCodes.Ldfld, fNodePos);
        il.Emit(OpCodes.Call, int3ToVec3);
        il.Emit(OpCodes.Stfld, fStartPoint);

        // part.endPoint = (part.endIndex == nodes.Count - 1) ? path.vectorPath[path.vectorPath.Count - 1] : (Vector3)nodes[part.endIndex + 1].position;
        il.Append(lblSetEndPt);
        il.Emit(OpCodes.Ldfld, fEndIndex);
        il.Emit(OpCodes.Ldloc, vNodes);
        il.Emit(OpCodes.Callvirt, listNodeCount);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Bne_Un, lblEndNextNode);
        il.Emit(OpCodes.Ldloca, vPart);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fVectorPath);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fVectorPath);
        il.Emit(OpCodes.Callvirt, listVecCount);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Callvirt, listVecGetItem);
        il.Emit(OpCodes.Stfld, fEndPoint);
        il.Emit(OpCodes.Br, lblFinishMesh);

        il.Append(lblEndNextNode);
        il.Emit(OpCodes.Ldloc, vNodes);
        il.Emit(OpCodes.Ldloca, vPart);
        il.Emit(OpCodes.Ldfld, fEndIndex);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Callvirt, listNodeGetItem);
        il.Emit(OpCodes.Ldfld, fNodePos);
        il.Emit(OpCodes.Call, int3ToVec3);
        il.Emit(OpCodes.Stfld, fEndPoint);

        il.Append(lblFinishMesh);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stfld, fIsLink);
        il.Emit(OpCodes.Ldloc, vResult);
        il.Emit(OpCodes.Ldloc, vPart);
        il.Emit(OpCodes.Callvirt, listPartAdd);
        il.Emit(OpCodes.Br, lblLoopStep);

        // else if (NodeLink2.GetNodeLink(nodes[i]) != null)
        il.Append(lblCheckLink2);
        il.Emit(OpCodes.Call, getNodeLink);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Call, unityObjNeq);
        il.Emit(OpCodes.Brfalse, lblThrowUnsupported);

        il.Emit(OpCodes.Ldloca, vPart);
        il.Emit(OpCodes.Initobj, partTd);
        il.Emit(OpCodes.Ldloca, vPart);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Stfld, fStartIndex);
        il.Emit(OpCodes.Ldloc, vNode);
        il.Emit(OpCodes.Callvirt, getGraphIndex);
        il.Emit(OpCodes.Stloc, vGraphIdx);

        // for (i++; i < nodes.Count; i++) if (nodes[i].GraphIndex != gIdx) break;
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vI);
        il.Emit(OpCodes.Br, lblInner2Cond);

        il.Append(lblInner2Body);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Callvirt, listNodeGetItem);
        il.Emit(OpCodes.Callvirt, getGraphIndex);
        il.Emit(OpCodes.Ldloc, vGraphIdx);
        il.Emit(OpCodes.Bne_Un, lblInner2Done);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vI);

        il.Append(lblInner2Cond);
        il.Emit(OpCodes.Ldloc, vNodes);
        il.Emit(OpCodes.Callvirt, listNodeCount);
        il.Emit(OpCodes.Blt, lblInner2Body);

        // i--; diff = i - part.startIndex;
        il.Append(lblInner2Done);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Stloc, vI);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldloca, vPart);
        il.Emit(OpCodes.Ldfld, fStartIndex);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Stloc, vDiff);

        // if (diff == 0) continue;
        il.Emit(OpCodes.Ldloc, vDiff);
        il.Emit(OpCodes.Brfalse, lblLoopStep);
        // if (diff != 1) throw new Exception("NodeLink2 link length greater than two (2) nodes. " + (diff + 1));
        il.Emit(OpCodes.Ldloc, vDiff);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Beq, lblLinkLenOk);
        il.Emit(OpCodes.Ldloc, vDiff);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vDiff);
        il.Emit(OpCodes.Ldstr, "NodeLink2 link length greater than two (2) nodes. ");
        il.Emit(OpCodes.Ldloca, vDiff);
        il.Emit(OpCodes.Call, intToStr);
        il.Emit(OpCodes.Call, strConcat);
        il.Emit(OpCodes.Newobj, exCtor);
        il.Emit(OpCodes.Throw);

        // part.endIndex = i; part.isLink = true; startPoint/endPoint from nodes; result.Add(part);
        il.Append(lblLinkLenOk);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Stfld, fEndIndex);
        il.Emit(OpCodes.Ldloca, vPart);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stfld, fIsLink);

        il.Emit(OpCodes.Ldloca, vPart);
        il.Emit(OpCodes.Ldloc, vNodes);
        il.Emit(OpCodes.Ldloca, vPart);
        il.Emit(OpCodes.Ldfld, fStartIndex);
        il.Emit(OpCodes.Callvirt, listNodeGetItem);
        il.Emit(OpCodes.Ldfld, fNodePos);
        il.Emit(OpCodes.Call, int3ToVec3);
        il.Emit(OpCodes.Stfld, fStartPoint);

        il.Emit(OpCodes.Ldloca, vPart);
        il.Emit(OpCodes.Ldloc, vNodes);
        il.Emit(OpCodes.Ldloca, vPart);
        il.Emit(OpCodes.Ldfld, fEndIndex);
        il.Emit(OpCodes.Callvirt, listNodeGetItem);
        il.Emit(OpCodes.Ldfld, fNodePos);
        il.Emit(OpCodes.Call, int3ToVec3);
        il.Emit(OpCodes.Stfld, fEndPoint);

        il.Emit(OpCodes.Ldloc, vResult);
        il.Emit(OpCodes.Ldloc, vPart);
        il.Emit(OpCodes.Callvirt, listPartAdd);
        il.Emit(OpCodes.Br, lblLoopStep);

        il.Append(lblThrowUnsupported);
        il.Emit(OpCodes.Newobj, exCtor);
        il.Emit(OpCodes.Throw);

        il.Append(lblLoopStep);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vI);

        il.Append(lblLoopCond);
        il.Emit(OpCodes.Ldloc, vNodes);
        il.Emit(OpCodes.Callvirt, listNodeCount);
        il.Emit(OpCodes.Blt, lblLoopBody);

        il.Append(lblRet);
        il.Emit(OpCodes.Ret);

        changed.Add(m);
        log.Add(Tag + " repaired Funnel::SplitIntoParts(Path)");
        return 1;
    }

    static int RepairGridNodeGetPortal(ModuleDefinition module, ISet<MethodDefinition> changed,
                                       List<string> log, List<string> errors)
    {
        MethodDefinition m = FindMethod(module, "Pathfinding.GridNode", "GetPortal", 4);
        if (m == null) { errors.Add(Tag + ": no GridNode::GetPortal(4)"); return 0; }

        MethodReference vec3Ctor = FindCall(m, "System.Void UnityEngine.Vector3::.ctor(System.Single,System.Single,System.Single)");
        if (vec3Ctor == null)
        {
            errors.Add(Tag + ": GridNode::GetPortal missing Vector3::.ctor");
            return 0;
        }

        MethodBody body = m.Body;
        Repairs.Cleanup.LongBranches(body);
        var insns = body.Instructions;

        // Find the 2 ldstr "__frame()"; call __Rewind::Opaque<Int64>; stloc sites
        var frameSites = new List<int>();
        for (int i = 0; i + 2 < insns.Count; i++)
        {
            if (insns[i].OpCode == OpCodes.Ldstr && (string)insns[i].Operand == "__frame()" &&
                IsRewindCall(insns[i + 1], "Opaque") &&
                GetStlocVar(body, insns[i + 2]) != null)
            {
                frameSites.Add(i);
            }
        }
        if (frameSites.Count != 2)
        {
            errors.Add(Tag + ": GridNode::GetPortal expected 2 __frame() sites, found " + frameSites.Count);
            return 0;
        }

        int cardOpaqueIdx = frameSites[0];
        int diagOpaqueIdx = frameSites[1];

        // 1. Cardinal site: extract (midX, crossX, midY, crossY, midZ, crossZ) from the preceding left.Add(middle - cross)
        // Layout before cardOpaqueIdx:
        //   [c-14] ldloc midX; [c-13] ldloc crossX; [c-12] sub
        //   [c-11] ldloc midY; [c-10] ldloc crossY; [c-9]  sub
        //   [c-8]  ldloc midZ; [c-7]  ldloc crossZ; [c-6]  sub
        //   [c-5]  newobj Vector3::.ctor; [c-4] stloc; [c-3] ldarg.2; [c-2] ldloc; [c-1] callvirt List<Vector3>::Add
        if (cardOpaqueIdx < 14 ||
            insns[cardOpaqueIdx - 12].OpCode != OpCodes.Sub ||
            insns[cardOpaqueIdx - 9].OpCode != OpCodes.Sub ||
            insns[cardOpaqueIdx - 6].OpCode != OpCodes.Sub ||
            insns[cardOpaqueIdx - 5].OpCode != OpCodes.Newobj)
        {
            errors.Add(Tag + ": GridNode::GetPortal unexpected cardinal left.Add layout");
            return 0;
        }
        VariableDefinition cMidX = GetLdlocVar(body, insns[cardOpaqueIdx - 14]);
        VariableDefinition cCrossX = GetLdlocVar(body, insns[cardOpaqueIdx - 13]);
        VariableDefinition cMidY = GetLdlocVar(body, insns[cardOpaqueIdx - 11]);
        VariableDefinition cCrossY = GetLdlocVar(body, insns[cardOpaqueIdx - 10]);
        VariableDefinition cMidZ = GetLdlocVar(body, insns[cardOpaqueIdx - 8]);
        VariableDefinition cCrossZ = GetLdlocVar(body, insns[cardOpaqueIdx - 7]);
        if (cMidX == null || cCrossX == null || cMidY == null || cCrossY == null || cMidZ == null || cCrossZ == null)
        {
            errors.Add(Tag + ": GridNode::GetPortal failed to extract cardinal locals");
            return 0;
        }

        // 2. Merge block immediately after cardOpaqueIdx + 2:
        //   nop; ldarg.3; ldloc V8; stloc V75; ldloca V76; initobj Vector3; ... cpblk; ldloc V76; callvirt Add
        int mergeLdarg3 = -1;
        int mergeAddIdx = -1;
        for (int j = cardOpaqueIdx + 3; j < Math.Min(insns.Count, cardOpaqueIdx + 25); j++)
        {
            if (mergeLdarg3 < 0 && insns[j].OpCode == OpCodes.Ldarg_3)
                mergeLdarg3 = j;
            var mr = insns[j].Operand as MethodReference;
            if (mergeLdarg3 >= 0 && insns[j].OpCode == OpCodes.Callvirt && mr != null &&
                mr.FullName == "System.Void System.Collections.Generic.List`1<UnityEngine.Vector3>::Add(!0)")
            {
                mergeAddIdx = j;
                break;
            }
        }
        if (mergeLdarg3 < 0 || mergeAddIdx <= mergeLdarg3 + 1)
        {
            errors.Add(Tag + ": GridNode::GetPortal unexpected right.Add merge layout");
            return 0;
        }

        // 3. Diagonal site: locate left.Add before diagOpaqueIdx, rClear local right after left.Add,
        //    midX/Y/Z from left.Add(middle - off), and crossZ/X/Y from the lClear true-branch
        int diagLeftAddIdx = -1;
        for (int j = diagOpaqueIdx - 1; j >= Math.Max(0, diagOpaqueIdx - 20); j--)
        {
            var mr = insns[j].Operand as MethodReference;
            if (insns[j].OpCode == OpCodes.Callvirt && mr != null &&
                mr.FullName == "System.Void System.Collections.Generic.List`1<UnityEngine.Vector3>::Add(!0)")
            {
                diagLeftAddIdx = j;
                break;
            }
        }
        if (diagLeftAddIdx < 13 || diagOpaqueIdx + 3 >= insns.Count || insns[diagOpaqueIdx + 3].OpCode != OpCodes.Br)
        {
            errors.Add(Tag + ": GridNode::GetPortal unexpected diagonal layout");
            return 0;
        }
        VariableDefinition dRClear = GetLdlocVar(body, insns[diagLeftAddIdx + 1]);
        VariableDefinition dMidX = GetLdlocVar(body, insns[diagLeftAddIdx - 13]);
        VariableDefinition dOffX = GetLdlocVar(body, insns[diagLeftAddIdx - 12]);
        VariableDefinition dMidY = GetLdlocVar(body, insns[diagLeftAddIdx - 10]);
        VariableDefinition dOffY = GetLdlocVar(body, insns[diagLeftAddIdx - 9]);
        VariableDefinition dMidZ = GetLdlocVar(body, insns[diagLeftAddIdx - 7]);
        VariableDefinition dOffZ = GetLdlocVar(body, insns[diagLeftAddIdx - 6]);

        // Scan back from diagLeftAddIdx for the lClear true-branch:
        //   ldloc crossZ; stloc dOffZ; ldloc crossX; stloc dOffX; ldloc crossY; stloc dOffY; br ...
        VariableDefinition dCrossX = null, dCrossY = null, dCrossZ = null;
        for (int j = diagLeftAddIdx - 15; j >= Math.Max(0, diagLeftAddIdx - 60); j--)
        {
            if (j + 6 < diagLeftAddIdx &&
                GetLdlocVar(body, insns[j]) != null &&
                GetStlocVar(body, insns[j + 1]) == dOffZ &&
                GetLdlocVar(body, insns[j + 2]) != null &&
                GetStlocVar(body, insns[j + 3]) == dOffX &&
                GetLdlocVar(body, insns[j + 4]) != null &&
                GetStlocVar(body, insns[j + 5]) == dOffY &&
                insns[j + 6].OpCode == OpCodes.Br)
            {
                dCrossZ = GetLdlocVar(body, insns[j]);
                dCrossX = GetLdlocVar(body, insns[j + 2]);
                dCrossY = GetLdlocVar(body, insns[j + 4]);
                break;
            }
        }
        if (dRClear == null || dMidX == null || dMidY == null || dMidZ == null ||
            dCrossX == null || dCrossY == null || dCrossZ == null)
        {
            errors.Add(Tag + ": GridNode::GetPortal failed to extract diagonal locals");
            return 0;
        }

        // Capture anchor instructions before mutating instruction indices
        Instruction cardAnchor = insns[cardOpaqueIdx];
        Instruction mergeLdarg3Ins = insns[mergeLdarg3];
        Instruction diagLeftAddIns = insns[diagLeftAddIdx];

        var vRight = new VariableDefinition(vec3Ctor.DeclaringType);
        body.Variables.Add(vRight);
        ILProcessor il = body.GetILProcessor();

        // Patch diagonal site first (higher index)
        NopRange(insns, diagLeftAddIdx + 1, diagOpaqueIdx + 3);
        Instruction lblUseMidOnly = il.Create(OpCodes.Ldloc, dMidX);
        Instruction lblMakeVec = il.Create(OpCodes.Newobj, vec3Ctor);
        InsertSequenceAfter(il, diagLeftAddIns,
            il.Create(OpCodes.Ldloc, dRClear),
            il.Create(OpCodes.Conv_U1),
            il.Create(OpCodes.Brfalse, lblUseMidOnly),
            il.Create(OpCodes.Ldloc, dMidX),
            il.Create(OpCodes.Ldloc, dCrossX),
            il.Create(OpCodes.Add),
            il.Create(OpCodes.Ldloc, dMidY),
            il.Create(OpCodes.Ldloc, dCrossY),
            il.Create(OpCodes.Add),
            il.Create(OpCodes.Ldloc, dMidZ),
            il.Create(OpCodes.Ldloc, dCrossZ),
            il.Create(OpCodes.Add),
            il.Create(OpCodes.Br, lblMakeVec),
            lblUseMidOnly,
            il.Create(OpCodes.Ldloc, dMidY),
            il.Create(OpCodes.Ldloc, dMidZ),
            lblMakeVec,
            il.Create(OpCodes.Stloc, vRight)
        );

        // Patch merge site: replace V8/cpblk with ldloc vRight (keeping ldarg.3 and callvirt Add)
        NopRange(insns, mergeLdarg3 + 1, mergeAddIdx);
        InsertSequenceAfter(il, mergeLdarg3Ins, il.Create(OpCodes.Ldloc, vRight));

        // Patch cardinal site: compute vRight = middle + cross
        NopRange(insns, cardOpaqueIdx, cardOpaqueIdx + 3);
        InsertSequenceAfter(il, cardAnchor,
            il.Create(OpCodes.Ldloc, cMidX),
            il.Create(OpCodes.Ldloc, cCrossX),
            il.Create(OpCodes.Add),
            il.Create(OpCodes.Ldloc, cMidY),
            il.Create(OpCodes.Ldloc, cCrossY),
            il.Create(OpCodes.Add),
            il.Create(OpCodes.Ldloc, cMidZ),
            il.Create(OpCodes.Ldloc, cCrossZ),
            il.Create(OpCodes.Add),
            il.Create(OpCodes.Newobj, vec3Ctor),
            il.Create(OpCodes.Stloc, vRight)
        );

        DropLeadingNote(body);
        changed.Add(m);
        log.Add(Tag + " repaired GridNode::GetPortal(GraphNode,List<Vector3>,List<Vector3>,Boolean)");
        return 1;
    }

    // Rewind packs the integer end index into Vector3.x and compares the next
    // node index to that float. A nontrivial path then visits only its first edge.
    static int RepairFunnelPortalLoop(ModuleDefinition module, ISet<MethodDefinition> changed,
                                      List<string> log, List<string> errors)
    {
        MethodDefinition m = FindMethod(module, "Pathfinding.Funnel", "ConstructFunnelPortals", 2);
        if (m == null) { errors.Add(Tag + ": no Funnel::ConstructFunnelPortals"); return 0; }
        var ins = m.Body.Instructions;
        var end = FindFieldRef(m, "System.Int32 Pathfinding.Funnel/PathPart::endIndex");
        var x = FindFieldRef(m, "System.Single UnityEngine.Vector3::x");
        var y = FindFieldRef(m, "System.Single UnityEngine.Vector3::y");
        int init = -1, test = -1, compare = -1;
        for (int i = 1; i + 9 < ins.Count; i++)
        {
            if (ins[i].OpCode != OpCodes.Ldloca_S && ins[i].OpCode != OpCodes.Ldloca) continue;
            if (ins[i + 1].Operand == m.Parameters[1] && ins[i + 2].OpCode == OpCodes.Ldfld &&
                ins[i + 2].Operand == end && ins[i + 3].OpCode == OpCodes.Call &&
                ins[i + 4].OpCode == OpCodes.Ldc_I4_0 && ins[i + 5].OpCode == OpCodes.Call &&
                ins[i + 6].OpCode == OpCodes.Stfld && ins[i + 6].Operand == x &&
                ins[i + 7].Operand == ins[i].Operand && ins[i + 8].OpCode == OpCodes.Ldc_R4 &&
                ins[i + 9].OpCode == OpCodes.Stfld && ins[i + 9].Operand == y)
                init = i;
            var index = GetLdlocVar(m.Body, ins[i - 1]);
            if (index == null || index.VariableType.MetadataType != MetadataType.Int32 ||
                ins[i + 1].OpCode != OpCodes.Ldfld || ins[i + 1].Operand != x) continue;
            // Some Rewind versions explicitly reinterpret the float's bits
            // through a temporary. Both forms reduce to the integer field.
            int cmp = i + 2;
            var bits = GetStlocVar(m.Body, ins[cmp]);
            if (bits != null && bits.VariableType.MetadataType == MetadataType.Single &&
                (ins[cmp + 1].OpCode == OpCodes.Ldloca_S || ins[cmp + 1].OpCode == OpCodes.Ldloca) &&
                ins[cmp + 1].Operand == bits && ins[cmp + 2].OpCode == OpCodes.Ldobj &&
                ins[cmp + 2].Operand is TypeReference && ((TypeReference)ins[cmp + 2].Operand).MetadataType == MetadataType.Int32)
                cmp += 3;
            if (ins[cmp].OpCode == OpCodes.Clt &&
                (ins[cmp + 1].OpCode == OpCodes.Brtrue || ins[cmp + 1].OpCode == OpCodes.Brtrue_S))
            {
                test = i;
                compare = cmp;
            }
        }
        if (init < 0 || test < init + 10 || ins[init].Operand != ins[test].Operand)
        {
            errors.Add(Tag + ": unexpected Funnel::ConstructFunnelPortals loop bound");
            return 0;
        }
        NopRange(ins, init, init + 10);
        ins[test].OpCode = OpCodes.Ldarga_S;
        ins[test].Operand = m.Parameters[1];
        ins[test + 1].Operand = end;
        NopRange(ins, test + 2, compare);
        changed.Add(m);
        log.Add(Tag + " repaired Funnel::ConstructFunnelPortals integer loop bound");
        return 1;
    }

    static int RepairFunnelCalculate(ModuleDefinition module, ISet<MethodDefinition> changed,
                                     List<string> log, List<string> errors)
    {
        MethodDefinition m = FindMethod(module, "Pathfinding.Funnel", "Calculate", 3);
        if (m == null || m.Parameters[0].ParameterType.FullName != "Pathfinding.Funnel/FunnelPortals")
        {
            errors.Add(Tag + ": no Funnel::Calculate(FunnelPortals,Boolean,Boolean)");
            return 0;
        }

        MethodBody body = m.Body;
        Repairs.Cleanup.LongBranches(body);
        var insns = body.Instructions;

        // Find the 2 ldstr "__frame()"; call __Rewind::Opaque<Int64>; stloc sites
        var frameSites = new List<int>();
        for (int i = 0; i + 2 < insns.Count; i++)
        {
            if (insns[i].OpCode == OpCodes.Ldstr && (string)insns[i].Operand == "__frame()" &&
                IsRewindCall(insns[i + 1], "Opaque") &&
                GetStlocVar(body, insns[i + 2]) != null)
            {
                frameSites.Add(i);
            }
        }
        if (frameSites.Count != 2)
        {
            errors.Add(Tag + ": Funnel::Calculate expected 2 __frame() sites, found " + frameSites.Count);
            return 0;
        }

        int rightOpaqueIdx = frameSites[0];
        int leftOpaqueIdx = frameSites[1];

        // For each branch, scan back to find: ldloc vList; ldfld List<Vector3>::_items; stloc vArr; ldloc vArr; ldloc vIdx; ldelema Vector3
        int rightItemsIdx = -1, leftItemsIdx = -1;
        VariableDefinition rightArr = null, rightIdx = null;
        VariableDefinition leftArr = null, leftIdx = null;
        TypeReference tVec3 = null;

        for (int s = 0; s < 2; s++)
        {
            int opIdx = s == 0 ? rightOpaqueIdx : leftOpaqueIdx;
            for (int j = opIdx - 1; j >= Math.Max(0, opIdx - 40); j--)
            {
                var fr = insns[j].Operand as FieldReference;
                if (insns[j].OpCode == OpCodes.Ldfld && fr != null &&
                    fr.FullName == "!0[] System.Collections.Generic.List`1<UnityEngine.Vector3>::_items" &&
                    j + 4 < opIdx && insns[j + 4].OpCode == OpCodes.Ldelema)
                {
                    VariableDefinition vArr = GetStlocVar(body, insns[j + 1]);
                    VariableDefinition vIdx = GetLdlocVar(body, insns[j + 3]);
                    var tr = insns[j + 4].Operand as TypeReference;
                    if (vArr != null && vIdx != null && tr != null && tr.FullName == "UnityEngine.Vector3")
                    {
                        if (s == 0) { rightItemsIdx = j + 1; rightArr = vArr; rightIdx = vIdx; tVec3 = tr; }
                        else { leftItemsIdx = j + 1; leftArr = vArr; leftIdx = vIdx; }
                        break;
                    }
                }
            }
        }

        // Locate merge block after leftOpaqueIdx + 2: nop; ldloc vResult; ldloc v18; ... cpblk; ldloc v76; callvirt Add
        int mergeLoadResIdx = -1;
        int mergeAddIdx = -1;
        for (int j = leftOpaqueIdx + 3; j < Math.Min(insns.Count, leftOpaqueIdx + 25); j++)
        {
            if (mergeLoadResIdx < 0 && GetLdlocVar(body, insns[j]) != null)
                mergeLoadResIdx = j;
            var mr = insns[j].Operand as MethodReference;
            if (mergeLoadResIdx >= 0 && insns[j].OpCode == OpCodes.Callvirt && mr != null &&
                mr.FullName == "System.Void System.Collections.Generic.List`1<UnityEngine.Vector3>::Add(!0)")
            {
                mergeAddIdx = j;
                break;
            }
        }

        if (rightItemsIdx < 0 || leftItemsIdx < 0 || tVec3 == null ||
            mergeLoadResIdx < 0 || mergeAddIdx <= mergeLoadResIdx + 1)
        {
            errors.Add(Tag + ": Funnel::Calculate unexpected output loop layout");
            return 0;
        }

        Instruction rightAnchor = insns[rightItemsIdx];
        Instruction leftAnchor = insns[leftItemsIdx];
        Instruction mergeResIns = insns[mergeLoadResIdx];

        var vPt = new VariableDefinition(tVec3);
        body.Variables.Add(vPt);
        ILProcessor il = body.GetILProcessor();

        // Patch in reverse index order: merge, then left branch, then right branch
        NopRange(insns, mergeLoadResIdx + 1, mergeAddIdx);
        InsertSequenceAfter(il, mergeResIns, il.Create(OpCodes.Ldloc, vPt));

        NopRange(insns, leftItemsIdx + 1, leftOpaqueIdx + 3);
        InsertSequenceAfter(il, leftAnchor,
            il.Create(OpCodes.Ldloc, leftArr),
            il.Create(OpCodes.Ldloc, leftIdx),
            il.Create(OpCodes.Ldelem_Any, tVec3),
            il.Create(OpCodes.Stloc, vPt)
        );

        NopRange(insns, rightItemsIdx + 1, rightOpaqueIdx + 3);
        InsertSequenceAfter(il, rightAnchor,
            il.Create(OpCodes.Ldloc, rightArr),
            il.Create(OpCodes.Ldloc, rightIdx),
            il.Create(OpCodes.Ldelem_Any, tVec3),
            il.Create(OpCodes.Stloc, vPt)
        );

        DropLeadingNote(body);
        changed.Add(m);
        log.Add(Tag + " repaired Funnel::Calculate(FunnelPortals,Boolean,Boolean)");
        return 1;
    }
}
