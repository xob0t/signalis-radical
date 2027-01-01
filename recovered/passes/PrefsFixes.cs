// Settings are read via JsonUtility.FromJson<T> on the first access after boot.
using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class PrefsFixes
{
    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        MethodDefinition method;
        switch (module.Assembly.Name.Name)
        {
            case "UnityEngine.JSONSerializeModule":
                method = RestoreFromJson(module);
                break;
            case "Assembly-CSharp":
                method = ProtectPrefsRead(module);
                break;
            default:
                return 0;
        }
        if (method == null)
        {
            errors.Add("PREFS unexpected JSON or preference load path in " + module.Name);
            return 0;
        }
        string issue = Repairs.StackCheck.Check(method);
        if (issue != null) errors.Add("PREFS " + method.FullName + ": " + issue);
        log.Add("PREFS repaired " + method.FullName);
        return 1;
    }

    static MethodDefinition RestoreFromJson(ModuleDefinition module)
    {
        var type = module.GetType("UnityEngine.JsonUtility");
        if (type == null) return null;
        var method = type.Methods.SingleOrDefault(m => m.Name == "FromJson" && m.IsStatic &&
            m.HasBody && m.GenericParameters.Count == 1 && m.ReturnType == m.GenericParameters[0] &&
            m.Parameters.Count == 1 && m.Parameters[0].ParameterType.MetadataType == MetadataType.String);
        if (method == null || method.Body.HasExceptionHandlers) return null;
        var calls = method.Body.Instructions.Where(i => i.OpCode == OpCodes.Call)
            .Select(i => (MethodReference)i.Operand).ToArray();
        if (calls.Length != 5 || calls[0].DeclaringType.Name != "__Rewind" || calls[0].Name != "Note" ||
            calls[1].FullName != "System.Type System.Type::GetTypeFromHandle(System.RuntimeTypeHandle)" ||
            calls[2].FullName != "System.Object UnityEngine.JsonUtility::FromJson(System.String,System.Type)" ||
            calls[3].DeclaringType.Name != "__Rewind" || calls[3].Name != "Reference" ||
            calls[4].DeclaringType.Name != "__Rewind" || calls[4].Name != "Opaque") return null;

        // The non-generic overload already validates the input and invokes
        // FromJsonInternal. Both recovered branches for the final cast are broken.
        var target = method.GenericParameters[0];
        method.Body = new MethodBody(method);
        var il = method.Body.GetILProcessor();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldtoken, target);
        il.Emit(OpCodes.Call, calls[1]);
        il.Emit(OpCodes.Call, calls[2]);
        il.Emit(OpCodes.Unbox_Any, target);
        il.Emit(OpCodes.Ret);
        return method;
    }

    static MethodDefinition ProtectPrefsRead(ModuleDefinition module)
    {
        var prefs = module.GetType("FileBasedPrefs");
        var model = module.GetType("FileBasedPrefsSaveFileModel");
        if (prefs == null || model == null) return null;
        var method = prefs.Methods.SingleOrDefault(m => m.Name == "GetSaveFile" && m.IsStatic &&
            !m.HasParameters && m.HasBody && m.ReturnType == model);
        var ctor = model.Methods.SingleOrDefault(m => m.IsConstructor && !m.IsStatic && !m.HasParameters);
        var cache = prefs.Fields.SingleOrDefault(f => f.Name == "_latestData" && f.IsStatic && f.FieldType == model);
        if (method == null || ctor == null || cache == null) return null;
        var body = method.Body;
        var handler = body.ExceptionHandlers.SingleOrDefault(h => h.HandlerType == ExceptionHandlerType.Catch);
        if (handler == null || handler.HandlerStart == null) return null;
        var reset = handler.HandlerStart.Next;
        var load = body.Instructions.SingleOrDefault(i => i.OpCode == OpCodes.Ldsfld && i.Operand == cache &&
            i.Next != null && i.Next.OpCode == OpCodes.Ret);
        if (load == null || reset == null || reset.OpCode != OpCodes.Call ||
            reset.Operand.ToString() != "System.Void FileBasedPrefs::DeleteAll()" ||
            reset.Next == null || reset.Next.OpCode != OpCodes.Leave) return null;

        // BootFixes has normalized the handler. An exception or an empty JSON
        // result leaves the cache null. Initialize it in memory only, without
        // erasing a potentially recoverable file just by reading a setting.
        reset.OpCode = OpCodes.Nop;
        reset.Operand = null;
        var ret = load.Next;
        var il = body.GetILProcessor();
        il.InsertBefore(ret, il.Create(OpCodes.Dup));
        il.InsertBefore(ret, il.Create(OpCodes.Brtrue, ret));
        il.InsertBefore(ret, il.Create(OpCodes.Pop));
        il.InsertBefore(ret, il.Create(OpCodes.Newobj, ctor));
        il.InsertBefore(ret, il.Create(OpCodes.Dup));
        il.InsertBefore(ret, il.Create(OpCodes.Stsfld, cache));
        Repairs.Cleanup.RemoveUnreachable(method);
        return method;
    }
}
