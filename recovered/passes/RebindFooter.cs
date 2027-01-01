// The options screen uses the unfinished Binds panel. Its footer has three
// empty navigation slots and a Defaults button with a serialized Back action.
using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class RebindFooter
{
    static MethodReference Call(MethodDefinition caller, string signature)
    {
        return caller.Body.Instructions.Select(i => i.Operand as MethodReference)
            .First(m => m != null && m.FullName == signature);
    }

    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        var types = module.TypeSystem;
        var menu = module.GetType("RebindMenu");
        var init = menu.Methods.Single(m => m.Name == "InitializeUI");
        var redraw = menu.Methods.Single(m => m.Name == "RedrawUI");
        var create = menu.Methods.Single(m => m.Name == "CreateUIRow");
        var reset = menu.Methods.Single(m => m.Name == "setDefaults");
        var bottom = menu.Fields.Single(f => f.Name == "BottomButtons");
        var clicked = module.GetType("MenuButton").Fields.Single(f => f.Name == "OnClicked");
        var isVita = Call(redraw, "System.Boolean Signalis.VitaRuntime::IsVita()");
        var getGo = Call(init, "UnityEngine.GameObject UnityEngine.Component::get_gameObject()");
        var find = new MethodReference("RebindDefaults", getGo.ReturnType,
            VitaOpt.MakeCompatTypeRef(module, "VitaControls"));
        find.Parameters.Add(new ParameterDefinition(getGo.DeclaringType));
        var button = Call(create, "!!0 UnityEngine.GameObject::GetComponentInChildren<MenuButton>()");
        var inter = Call(create, "!!0 UnityEngine.GameObject::GetComponentInChildren<Interaction>()");
        var add = Call(init, "System.Void System.Collections.Generic.List`1<Interaction>::Add(!0)");
        var clear = new MethodReference("Clear", types.Void, bottom.FieldType) { HasThis = true };
        var eventCtor = new MethodReference(".ctor", types.Void, clicked.FieldType) { HasThis = true };
        var actionCtor = Call(redraw, "System.Void UnityEngine.Events.UnityAction::.ctor(System.Object,System.IntPtr)");
        var listen = Call(redraw, "System.Void UnityEngine.Events.UnityEvent::AddListener(UnityEngine.Events.UnityAction)");

        // Keep the complete pause-menu panel intact. Only Binds has this
        // direct child. Rebuild its list before InitializeUI enumerates it.
        var fix = new MethodDefinition("__VitaSetupFooter", MethodAttributes.Private, types.Void);
        menu.Methods.Add(fix);
        var go = new VariableDefinition(getGo.ReturnType);
        var control = new VariableDefinition(module.GetType("MenuButton"));
        var interaction = new VariableDefinition(module.GetType("Interaction"));
        fix.Body.InitLocals = true;
        fix.Body.Variables.Add(go);
        fix.Body.Variables.Add(control);
        fix.Body.Variables.Add(interaction);
        var il = fix.Body.GetILProcessor();
        var done = il.Create(OpCodes.Ret);
        il.Emit(OpCodes.Call, isVita);
        il.Emit(OpCodes.Brfalse, done);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, find);
        il.Emit(OpCodes.Stloc, go);
        il.Emit(OpCodes.Ldloc, go);
        il.Emit(OpCodes.Brfalse, done);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, bottom);
        il.Emit(OpCodes.Callvirt, clear);
        il.Emit(OpCodes.Ldloc, go);
        il.Emit(OpCodes.Callvirt, button);
        il.Emit(OpCodes.Stloc, control);
        il.Emit(OpCodes.Ldloc, control);
        il.Emit(OpCodes.Brfalse, done);
        il.Emit(OpCodes.Ldloc, go);
        il.Emit(OpCodes.Callvirt, inter);
        il.Emit(OpCodes.Stloc, interaction);
        il.Emit(OpCodes.Ldloc, interaction);
        il.Emit(OpCodes.Brfalse, done);
        // RemoveAllListeners would keep the persistent CloseOptions callback.
        il.Emit(OpCodes.Ldloc, control);
        il.Emit(OpCodes.Newobj, eventCtor);
        il.Emit(OpCodes.Stfld, clicked);
        il.Emit(OpCodes.Ldloc, control);
        il.Emit(OpCodes.Ldfld, clicked);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldftn, reset);
        il.Emit(OpCodes.Newobj, actionCtor);
        il.Emit(OpCodes.Callvirt, listen);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, bottom);
        il.Emit(OpCodes.Ldloc, interaction);
        il.Emit(OpCodes.Callvirt, add);
        il.Append(done);
        il = init.Body.GetILProcessor();
        var first = init.Body.Instructions[0];
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(first, il.Create(OpCodes.Call, fix));

        // Keep Rewired's actual controller identity for map lookups.
        var name = redraw.Body.Instructions.Single(i => i.Operand is MethodReference &&
            i.Operand.ToString() == "System.String Rewired.Controller::get_name()" &&
            i.Next.Operand != null && i.Next.Operand.ToString() == "System.Void TMPro.TMP_Text::set_text(System.String)");
        ReplaceLabel(redraw, name.Next, isVita, null, "PS Vita");

        // The authored spelling does not exist in the localization table.
        // Use the same key as the six other options tabs.
        var enable = module.GetType("LocalizedTextMesh").Methods.Single(m => m.Name == "OnEnable");
        var store = enable.Body.Instructions.Single(i => i.OpCode == OpCodes.Stfld &&
            i.Previous.Operand != null && i.Previous.Operand.ToString() == "System.String TMPro.TMP_Text::get_text()");
        ReplaceLabel(enable, store, isVita, "Restore DEfaults", "Options Defaults");
        var lookup = create.Body.Instructions.Single(i => i.OpCode == OpCodes.Call &&
            i.Operand.ToString() == "System.String Localizer::Get(System.String)" && i.Previous.OpCode == OpCodes.Ldarg_3);
        var actionKey = new MethodReference("RebindActionKey", types.String, find.DeclaringType);
        actionKey.Parameters.Add(new ParameterDefinition(types.String));
        il = create.Body.GetILProcessor();
        il.InsertBefore(lookup, il.Create(OpCodes.Call, actionKey));
        // A number of action names have only English and German entries.
        // Preserve the original translation wherever the game has one.
        var help = new MethodReference("RebindHelpKey", types.String, find.DeclaringType);
        help.Parameters.Add(new ParameterDefinition(types.String));
        var get = (MethodReference)lookup.Operand;
        var getLanguage = new MethodReference("Get", types.String, get.DeclaringType);
        getLanguage.Parameters.Add(new ParameterDefinition(types.String));
        getLanguage.Parameters.Add(new ParameterDefinition(types.String));
        var eq = Call(enable, "System.Boolean System.String::op_Equality(System.String,System.String)");
        var setLabel = lookup.Next;
        var english = il.Create(OpCodes.Pop);
        il.InsertBefore(setLabel, il.Create(OpCodes.Call, isVita));
        il.InsertBefore(setLabel, il.Create(OpCodes.Brfalse, setLabel));
        il.InsertBefore(setLabel, il.Create(OpCodes.Dup));
        il.InsertBefore(setLabel, il.Create(OpCodes.Ldstr, "PlaceholderText"));
        il.InsertBefore(setLabel, il.Create(OpCodes.Call, get));
        il.InsertBefore(setLabel, il.Create(OpCodes.Call, eq));
        il.InsertBefore(setLabel, il.Create(OpCodes.Brfalse, setLabel));
        il.InsertBefore(setLabel, il.Create(OpCodes.Pop));
        il.InsertBefore(setLabel, il.Create(OpCodes.Ldarg_3));
        il.InsertBefore(setLabel, il.Create(OpCodes.Call, help));
        il.InsertBefore(setLabel, il.Create(OpCodes.Dup));
        il.InsertBefore(setLabel, il.Create(OpCodes.Brfalse, english));
        il.InsertBefore(setLabel, il.Create(OpCodes.Call, get));
        il.InsertBefore(setLabel, il.Create(OpCodes.Br, setLabel));
        il.InsertBefore(setLabel, english);
        il.InsertBefore(setLabel, il.Create(OpCodes.Ldarg_3));
        il.InsertBefore(setLabel, il.Create(OpCodes.Ldstr, "en"));
        il.InsertBefore(setLabel, il.Create(OpCodes.Call, getLanguage));
        var tabs = module.GetType("TabbedNavigation").Methods.Single(m => m.Name == "Update");
        var nav = module.GetType("MenuNavigation").Methods.Single(m => m.Name == "Update");
        HookBack(tabs, nav, isVita, find.DeclaringType, getGo.DeclaringType);
        var pause = module.GetType("PauseMenu").Methods.Single(m => m.Name == "Update");
        var release = pause.Body.Instructions.Single(i => i.OpCode == OpCodes.Ldfld &&
            i.Operand.ToString() == "System.Boolean CharacterAction/PlayerAction::WasReleased" &&
            i.Previous.OpCode == OpCodes.Ldfld && i.Previous.Operand.ToString() == "CharacterAction/PlayerAction CharacterAction::Pause");
        var filter = new MethodReference("FilterRebindPause", types.Boolean, find.DeclaringType);
        filter.Parameters.Add(new ParameterDefinition(types.Boolean));
        il = pause.Body.GetILProcessor();
        il.InsertAfter(release, il.Create(OpCodes.Call, filter));
        PlatformStubs.CheckStacks(new List<MethodDefinition> { init, fix, redraw, enable, create, tabs, nav, pause }, "REBIND", errors);
        log.Add("REBIND repaired options footer, localized defaults and controller label");
        return 8;
    }

    static void HookBack(MethodDefinition tabs, MethodDefinition nav, MethodReference isVita,
                         TypeReference controls, TypeReference component)
    {
        // Read the game's UI Cancel action, including the current layout.
        var types = tabs.Module.TypeSystem;
        var cancel = nav.Body.Instructions.Single(i => i.OpCode == OpCodes.Ldfld &&
            i.Operand.ToString() == "CharacterAction/PlayerAction CharacterAction::Cancel");
        if (cancel.Previous.OpCode != OpCodes.Ldsfld || cancel.Previous.Operand.ToString() != "CharacterAction PlayerState::input" ||
            cancel.Next.OpCode != OpCodes.Ldfld || cancel.Next.Operand.ToString() != "System.Boolean CharacterAction/PlayerAction::WasPressed")
            throw new InvalidOperationException("Unexpected MenuNavigation cancel input");
        var ownsTabs = new MethodReference("RebindOwnsTabs", types.Boolean, controls);
        ownsTabs.Parameters.Add(new ParameterDefinition(component));
        var back = new MethodReference("BackFromRebind", types.Void, controls);
        var il = tabs.Body.GetILProcessor();
        var first = tabs.Body.Instructions[0];
        var done = il.Create(OpCodes.Ret);
        il.InsertBefore(first, il.Create(OpCodes.Call, isVita));
        il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(first, il.Create(OpCodes.Call, ownsTabs));
        il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
        il.InsertBefore(first, il.Create(OpCodes.Ldsfld, (FieldReference)cancel.Previous.Operand));
        il.InsertBefore(first, il.Create(OpCodes.Ldfld, (FieldReference)cancel.Operand));
        il.InsertBefore(first, il.Create(OpCodes.Ldfld, (FieldReference)cancel.Next.Operand));
        il.InsertBefore(first, il.Create(OpCodes.Brfalse, done));
        il.InsertBefore(first, il.Create(OpCodes.Call, back));
        il.InsertBefore(first, done);

        // A just-reactivated tab must not process the same Cancel again.
        var block = new MethodReference("BlockRebindNavigation", types.Boolean, controls);
        il = nav.Body.GetILProcessor();
        first = nav.Body.Instructions[0];
        il.InsertBefore(first, il.Create(OpCodes.Call, isVita));
        il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
        il.InsertBefore(first, il.Create(OpCodes.Call, block));
        il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
        il.InsertBefore(first, il.Create(OpCodes.Ret));
    }

    static void ReplaceLabel(MethodDefinition method, Instruction store, MethodReference isVita, string match, string label)
    {
        Repairs.Cleanup.LongBranches(method.Body);
        var il = method.Body.GetILProcessor();
        il.InsertBefore(store, il.Create(OpCodes.Call, isVita));
        il.InsertBefore(store, il.Create(OpCodes.Brfalse, store));
        if (match != null)
        {
            il.InsertBefore(store, il.Create(OpCodes.Dup));
            il.InsertBefore(store, il.Create(OpCodes.Ldstr, match));
            il.InsertBefore(store, il.Create(OpCodes.Call, Call(method, "System.Boolean System.String::op_Equality(System.String,System.String)")));
            il.InsertBefore(store, il.Create(OpCodes.Brfalse, store));
        }
        il.InsertBefore(store, il.Create(OpCodes.Pop));
        il.InsertBefore(store, il.Create(OpCodes.Ldstr, label));
    }
}
