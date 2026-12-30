// Repair live TextMeshPro (TMPro.TMP_Text) Rewind gaps in Assembly-CSharp-firstpass:
// - CalculatePreferredValues: WordWrapState initobj resets, m_cached_TextElement load, Mathf.Ceil tab stop
// - ValidateHtmlTag: m_materialReferences[m_currentMaterialIndex], characterInfo[count-1].xAdvance,
//   m_attributeParameterValues[0..2], and linkInfo[linkCount] struct element reads/writes
// - GetTextBounds() and GetTextBounds(bool): replace misidentified Hash128/__chunk() with typed Vector2 min/max
using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using IL = Mono.Cecil.Cil.Instruction;

static class TmpTextFixes
{
    const string Tag = "TMPTEXT";
    const string Ceil = "0x180254E18";

    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        if (module.Assembly.Name.Name != "Assembly-CSharp-firstpass") return 0;
        var type = module.GetType("TMPro.TMP_Text");
        if (type == null) { errors.Add(Tag + ": missing TMPro.TMP_Text"); return 0; }

        int changed = 0;
        Action<string, Func<MethodDefinition, bool>, Func<MethodDefinition, bool>> repair = (label, match, apply) =>
        {
            var method = type.Methods.FirstOrDefault(m => m.HasBody && match(m));
            if (method == null || !apply(method))
            {
                errors.Add(Tag + ": unexpected recovery in TMPro.TMP_Text::" + label);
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

        repair("CalculatePreferredValues", m => m.Name == "CalculatePreferredValues" && m.Parameters.Count == 3, RepairCalculatePreferredValues);
        repair("ValidateHtmlTag", m => m.Name == "ValidateHtmlTag" && m.Parameters.Count == 3, RepairValidateHtmlTag);
        repair("GetTextBounds()", m => m.Name == "GetTextBounds" && m.Parameters.Count == 0, m => RepairGetTextBounds(m, false));
        repair("GetTextBounds(Boolean)", m => m.Name == "GetTextBounds" && m.Parameters.Count == 1, m => RepairGetTextBounds(m, true));
        repair("SaveSpriteVertexInfo", m => m.Name == "SaveSpriteVertexInfo" && m.Parameters.Count == 1, RepairSaveSpriteVertexInfo);
        repair("DrawTextHighlight", m => m.Name == "DrawTextHighlight" && m.Parameters.Count == 4, RepairDrawTextHighlight);
        return changed;
    }

    static bool IsRewind(IL i, string name = null)
    {
        var mr = i == null ? null : i.Operand as MethodReference;
        return mr != null && mr.DeclaringType != null && mr.DeclaringType.FullName == "__Rewind" &&
               (name == null || mr.Name == name);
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

    static void Replace(MethodBody body, int first, int last, params IL[] replacement)
    {
        Repairs.Edit.ReplaceRange(body, first, last, replacement, body.Method.FullName);
    }

    static MethodReference MathfCall(ModuleDefinition m, string name, int arity = 1)
    {
        var core = m.AssemblyReferences.Single(a => a.Name == "UnityEngine.CoreModule");
        var mathf = new TypeReference("UnityEngine", "Mathf", m, core);
        var mr = new MethodReference(name, m.TypeSystem.Single, mathf);
        for (int i = 0; i < arity; ++i) mr.Parameters.Add(new ParameterDefinition(m.TypeSystem.Single));
        return mr;
    }

    static bool RepairCalculatePreferredValues(MethodDefinition method)
    {
        var body = method.Body;
        var code = body.Instructions;
        var type = method.DeclaringType;

        // 1. Two 632-byte memset(0) calls for WordWrapState locals V137 and V186
        var memsets = new List<int>();
        for (int i = 0; i < code.Count - 1; ++i)
            if (code[i].OpCode == OpCodes.Ldstr &&
                (string)code[i].Operand == "__native_0x1802517B0(__frame(), 0L, 632L)" &&
                IsRewind(code[i + 1], "Effect"))
                memsets.Add(i);

        // 2. Reference<TMP_TextElement>(V30) -> this.m_cached_TextElement
        int refIdx = -1;
        for (int i = 1; i < code.Count; ++i)
            if (IsRewind(code[i], "Reference") &&
                Convert.ToString(code[i].Operand) == "T __Rewind::Reference<TMPro.TMP_TextElement>(System.Int64)")
            {
                refIdx = i;
                break;
            }

        // 3. Ceil(m_xAdvance / tabWidth) for tab stops
        int ceilEff = -1;
        for (int i = 0; i < code.Count - 1; ++i)
            if (code[i].OpCode == OpCodes.Ldstr &&
                ((string)code[i].Operand).StartsWith("__native_" + Ceil + "(", StringComparison.Ordinal) &&
                IsRewind(code[i + 1], "Effect"))
            {
                ceilEff = i;
                break;
            }

        if (memsets.Count != 2 || refIdx < 1 || ceilEff < 4 || !MatchUndefinedFloat(code, ceilEff + 2))
            return false;

        var cachedElem = type.Fields.FirstOrDefault(f => f.Name == "m_cached_TextElement");
        var vSavedWord = body.Variables.Count > 137 ? body.Variables[137] : null;
        var vSavedLine = body.Variables.Count > 186 ? body.Variables[186] : null;
        var vXAdv = code[ceilEff - 6].Operand as VariableDefinition; // stloc.s V215 (m_xAdvance)
        var vTabSize = code[ceilEff - 1].Operand as VariableDefinition; // stloc.s V216 (scale * TabWidth)
        if (cachedElem == null || vSavedWord == null || vSavedLine == null ||
            vSavedWord.VariableType.FullName != "TMPro.WordWrapState" ||
            vSavedLine.VariableType.FullName != "TMPro.WordWrapState" ||
            vXAdv == null || vTabSize == null ||
            vXAdv.VariableType.MetadataType != MetadataType.Single ||
            vTabSize.VariableType.MetadataType != MetadataType.Single ||
            code[ceilEff - 7].Operand == null ||
            Convert.ToString(code[ceilEff - 7].Operand) != "System.Single TMPro.TMP_Text::m_xAdvance")
            return false;

        Repairs.Cleanup.LongBranches(body);

        // Apply edits in descending index order so indices remain valid.
        Replace(body, ceilEff, ceilEff + 6,
                IL.Create(OpCodes.Ldloc, vXAdv),
                IL.Create(OpCodes.Ldloc, vTabSize),
                IL.Create(OpCodes.Div),
                IL.Create(OpCodes.Call, MathfCall(method.Module, "Ceil")));

        Replace(body, refIdx - 1, refIdx,
                IL.Create(OpCodes.Ldarg_0),
                IL.Create(OpCodes.Ldfld, cachedElem));

        Replace(body, memsets[1], memsets[1] + 1,
                IL.Create(OpCodes.Ldloca, vSavedLine),
                IL.Create(OpCodes.Initobj, vSavedLine.VariableType));

        Replace(body, memsets[0], memsets[0] + 1,
                IL.Create(OpCodes.Ldloca, vSavedWord),
                IL.Create(OpCodes.Initobj, vSavedWord.VariableType));
        return true;
    }

    static bool RepairValidateHtmlTag(MethodDefinition method)
    {
        var body = method.Body;
        var code = body.Instructions;
        var m = method.Module;
        var type = method.DeclaringType;

        var fMatRefs = type.Fields.FirstOrDefault(f => f.Name == "m_materialReferences");
        var fCurMatIdx = type.Fields.FirstOrDefault(f => f.Name == "m_currentMaterialIndex");
        var fTextInfo = type.Fields.FirstOrDefault(f => f.Name == "m_textInfo");
        var fAttrVals = type.Fields.FirstOrDefault(f => f.Name == "m_attributeParameterValues");
        var fCharCount = type.Fields.FirstOrDefault(f => f.Name == "m_characterCount");

        var matRefType = m.GetType("TMPro.MaterialReference");
        var textInfoType = m.GetType("TMPro.TMP_TextInfo");
        var charInfoType = m.GetType("TMPro.TMP_CharacterInfo");
        var linkInfoType = m.GetType("TMPro.TMP_LinkInfo");
        if (fMatRefs == null || fCurMatIdx == null || fTextInfo == null || fAttrVals == null || fCharCount == null ||
            matRefType == null || textInfoType == null || charInfoType == null || linkInfoType == null)
            return false;

        var fCharInfoArr = textInfoType.Fields.FirstOrDefault(f => f.Name == "characterInfo");
        var fLinkInfoArr = textInfoType.Fields.FirstOrDefault(f => f.Name == "linkInfo");
        var fLinkCount = textInfoType.Fields.FirstOrDefault(f => f.Name == "linkCount");
        var fCharXAdv = charInfoType.Fields.FirstOrDefault(f => f.Name == "xAdvance");
        var fLinkTextComp = linkInfoType.Fields.FirstOrDefault(f => f.Name == "textComponent");
        var fLinkHash = linkInfoType.Fields.FirstOrDefault(f => f.Name == "hashCode");
        var fLinkIdStart = linkInfoType.Fields.FirstOrDefault(f => f.Name == "linkIdFirstCharacterIndex");
        var fLinkIdLen = linkInfoType.Fields.FirstOrDefault(f => f.Name == "linkIdLength");
        var fLinkTextStart = linkInfoType.Fields.FirstOrDefault(f => f.Name == "linkTextfirstCharacterIndex");
        var fLinkTextLen = linkInfoType.Fields.FirstOrDefault(f => f.Name == "linkTextLength");
        if (fCharInfoArr == null || fLinkInfoArr == null || fLinkCount == null || fCharXAdv == null ||
            fLinkTextComp == null || fLinkHash == null || fLinkIdStart == null || fLinkIdLen == null ||
            fLinkTextStart == null || fLinkTextLen == null)
            return false;

        Repairs.Cleanup.LongBranches(body);

        // 1. Four __ArrayGetAt(this.m_materialReferences / m128, __frame()) sites:
        //    Each is followed by: ldloc.s V2x; stloc.s V2y; ...; m_materialReferenceStack.Add(V2z)
        //    Store this.m_materialReferences[this.m_currentMaterialIndex] into the first loaded local.
        int matSites = 0;
        for (int i = 0; i < code.Count - 4; ++i)
        {
            if (code[i].OpCode == OpCodes.Ldstr &&
                ((string)code[i].Operand == "__ArrayGetAt(this.m_materialReferences, __frame())" ||
                 (string)code[i].Operand == "__ArrayGetAt(m128, __frame())") &&
                IsRewind(code[i + 1], "Effect"))
            {
                var nextLoad = code[i + 2];
                var dstLocal = nextLoad.Operand as VariableDefinition;
                if (dstLocal == null || dstLocal.VariableType.FullName != "TMPro.MaterialReference")
                    return false;
                Replace(body, i, i + 1,
                        IL.Create(OpCodes.Ldarg_0),
                        IL.Create(OpCodes.Ldfld, fMatRefs),
                        IL.Create(OpCodes.Ldarg_0),
                        IL.Create(OpCodes.Ldfld, fCurMatIdx),
                        IL.Create(OpCodes.Ldelem_Any, matRefType),
                        IL.Create(OpCodes.Stloc, dstLocal));
                ++matSites;
            }
        }
        if (matSites != 4) return false;

        // 2. characterInfo[m_characterCount - 1].xAdvance = V144 (closing </cspace> tag)
        int charSites = 0;
        for (int i = 0; i < code.Count - 4; ++i)
        {
            if (code[i].OpCode == OpCodes.Ldstr &&
                (string)code[i].Operand == "__native_0x1800EF190(this.m_textInfo.characterInfo, (t379 + -1L))" &&
                IsRewind(code[i + 1], "Opaque") &&
                code[i + 3].OpCode == OpCodes.Ldstr &&
                (string)code[i + 3].Operand == "__store4((t381 + 292L), t380)" &&
                IsRewind(code[i + 4], "Effect"))
            {
                // Previous instruction stored V144 into m_xAdvance: ldloc.s V144; stfld m_xAdvance
                var vXAdv = code[i - 2].Operand as VariableDefinition;
                if (vXAdv == null || vXAdv.VariableType.MetadataType != MetadataType.Single)
                    return false;
                Replace(body, i, i + 4,
                        IL.Create(OpCodes.Ldarg_0),
                        IL.Create(OpCodes.Ldfld, fTextInfo),
                        IL.Create(OpCodes.Ldfld, fCharInfoArr),
                        IL.Create(OpCodes.Ldarg_0),
                        IL.Create(OpCodes.Ldfld, fCharCount),
                        IL.Create(OpCodes.Ldc_I4_1),
                        IL.Create(OpCodes.Sub),
                        IL.Create(OpCodes.Ldelema, charInfoType),
                        IL.Create(OpCodes.Ldloc, vXAdv),
                        IL.Create(OpCodes.Stfld, fCharXAdv));
                ++charSites;
            }
        }
        if (charSites != 1) return false;

        // 3. m_attributeParameterValues[0], [1], [2] for <sprite anim="start,end,fps">
        //    Pattern A: Effect(0L); ldarg.0; __undefined() float; conv.i4; stfld m_spriteIndex
        //    Pattern B: Effect(1L); Effect(2L); ldloc V188..V191; __undefined() float; conv.i4; __undefined() float; conv.i4; callvirt DoSpriteAnimation
        int attrSites = 0;
        for (int i = 0; i < code.Count - 8; ++i)
        {
            if (code[i].OpCode == OpCodes.Ldstr &&
                (string)code[i].Operand == "__native_0x1800753D0(this.m_attributeParameterValues, 0L)" &&
                IsRewind(code[i + 1], "Effect") && MatchUndefinedFloat(code, i + 3))
            {
                Replace(body, i + 3, i + 7,
                        IL.Create(OpCodes.Ldarg_0),
                        IL.Create(OpCodes.Ldfld, fAttrVals),
                        IL.Create(OpCodes.Ldc_I4_0),
                        IL.Create(OpCodes.Ldelem_R4));
                Replace(body, i, i + 1);
                ++attrSites;
            }
            else if (code[i].OpCode == OpCodes.Ldstr &&
                (string)code[i].Operand == "__native_0x1800753D0(this.m_attributeParameterValues, 1L)" &&
                IsRewind(code[i + 1], "Effect") &&
                code[i + 2].OpCode == OpCodes.Ldstr &&
                (string)code[i + 2].Operand == "__native_0x1800753D0(this.m_attributeParameterValues, 2L)" &&
                IsRewind(code[i + 3], "Effect") &&
                MatchUndefinedFloat(code, i + 8) && MatchUndefinedFloat(code, i + 14))
            {
                Replace(body, i + 14, i + 18,
                        IL.Create(OpCodes.Ldarg_0),
                        IL.Create(OpCodes.Ldfld, fAttrVals),
                        IL.Create(OpCodes.Ldc_I4_2),
                        IL.Create(OpCodes.Ldelem_R4));
                Replace(body, i + 8, i + 12,
                        IL.Create(OpCodes.Ldarg_0),
                        IL.Create(OpCodes.Ldfld, fAttrVals),
                        IL.Create(OpCodes.Ldc_I4_1),
                        IL.Create(OpCodes.Ldelem_R4));
                Replace(body, i, i + 3);
                ++attrSites;
            }
        }
        if (attrSites != 2) return false;

        // 4. Closing </link> tag:
        //    m_textInfo.linkInfo[linkCount].linkTextLength = m_characterCount - m_textInfo.linkInfo[linkCount].linkTextfirstCharacterIndex
        int closeLinkSites = 0;
        for (int i = 10; i < code.Count - 10; ++i)
        {
            if (code[i].OpCode == OpCodes.Ldstr &&
                (string)code[i].Operand == "__native_0x1800EF1C0(t523, t524)" &&
                IsRewind(code[i + 1], "Opaque") &&
                code[i + 3].OpCode == OpCodes.Ldstr &&
                (string)code[i + 3].Operand == "__load4((t526 + 20L))" &&
                code[i + 9].OpCode == OpCodes.Ldstr &&
                (string)code[i + 9].Operand == "__store4((t528 + 24L), (t525 - t527))" &&
                IsRewind(code[i + 10], "Effect"))
            {
                var vCharCnt = code[i - 1].Operand as VariableDefinition; // V253 = m_characterCount
                var vArr = code[i - 8].Operand as VariableDefinition; // V251 = linkInfo[]
                var vInfo = code[i - 10].Operand as VariableDefinition; // V250 = m_textInfo
                if (vCharCnt == null || vArr == null || vInfo == null ||
                    code[i - 2].Operand != fCharCount ||
                    code[i - 9].Operand != fLinkInfoArr ||
                    vCharCnt.VariableType.MetadataType != MetadataType.Int32 ||
                    vArr.VariableType.FullName != "TMPro.TMP_LinkInfo[]" ||
                    vInfo.VariableType.FullName != "TMPro.TMP_TextInfo")
                    return false;
                Replace(body, i, i + 10,
                        IL.Create(OpCodes.Ldloc, vArr),
                        IL.Create(OpCodes.Ldloc, vInfo),
                        IL.Create(OpCodes.Ldfld, fLinkCount),
                        IL.Create(OpCodes.Ldelema, linkInfoType),
                        IL.Create(OpCodes.Dup),
                        IL.Create(OpCodes.Ldfld, fLinkTextStart),
                        IL.Create(OpCodes.Ldloc, vCharCnt),
                        IL.Create(OpCodes.Sub),
                        IL.Create(OpCodes.Neg),
                        IL.Create(OpCodes.Stfld, fLinkTextLen));
                ++closeLinkSites;
            }
        }
        if (closeLinkSites != 1) return false;

        // 5. Opening <link="..."> tag: populates m_textInfo.linkInfo[V270] fields and calls SetLinkID
        int openLinkStart = -1;
        int setLinkCall = -1;
        for (int i = 0; i < code.Count - 4; ++i)
        {
            if (code[i].OpCode == OpCodes.Ldstr &&
                (string)code[i].Operand == "__native_0x1800EF1C0(this.m_textInfo.linkInfo, t550, conv.u8(m222), conv.u8(m223))" &&
                IsRewind(code[i + 1], "Opaque"))
            {
                openLinkStart = i;
                for (int j = i + 2; j < Math.Min(code.Count, i + 90); ++j)
                {
                    if (code[j].Operand is MethodReference &&
                        ((MethodReference)code[j].Operand).FullName == "System.Void TMPro.TMP_LinkInfo::SetLinkID(System.Char[],System.Int32,System.Int32)")
                    {
                        setLinkCall = j;
                        break;
                    }
                }
                break;
            }
        }
        if (openLinkStart < 20 || setLinkCall < 0) return false;

        // Locate V270 (linkCount) stored right before the Resize check: ldfld linkCount; stloc V270
        VariableDefinition vLinkIdx = null;
        for (int j = openLinkStart - 1; j >= openLinkStart - 30; --j)
        {
            if (code[j].Operand == fLinkCount && code[j + 1].Operand is VariableDefinition)
            {
                vLinkIdx = (VariableDefinition)code[j + 1].Operand;
                break;
            }
        }
        if (vLinkIdx == null) return false;

        var fXmlAttr = type.Fields.FirstOrDefault(f => f.Name == "m_xmlAttribute");
        var fHtmlTag = type.Fields.FirstOrDefault(f => f.Name == "m_htmlTag");
        var xmlAttrType = m.GetType("TMPro.XML_TagAttribute");
        if (fXmlAttr == null || fHtmlTag == null || xmlAttrType == null) return false;
        var fValHash = xmlAttrType.Fields.FirstOrDefault(f => f.Name == "valueHashCode");
        var fValStart = xmlAttrType.Fields.FirstOrDefault(f => f.Name == "valueStartIndex");
        var fValLen = xmlAttrType.Fields.FirstOrDefault(f => f.Name == "valueLength");
        if (fValHash == null || fValStart == null || fValLen == null) return false;

        var setLinkRef = (MethodReference)code[setLinkCall].Operand;
        var vLinkArr = new VariableDefinition(fLinkInfoArr.FieldType);
        body.Variables.Add(vLinkArr);

        // Emit clean initialization of m_textInfo.linkInfo[vLinkIdx]:
        //   var arr = this.m_textInfo.linkInfo;
        //   arr[idx].textComponent = this;
        //   arr[idx].hashCode = this.m_xmlAttribute[0].valueHashCode;
        //   arr[idx].linkTextfirstCharacterIndex = this.m_characterCount;
        //   arr[idx].linkIdFirstCharacterIndex = startIndex + this.m_xmlAttribute[0].valueStartIndex;
        //   arr[idx].linkIdLength = this.m_xmlAttribute[0].valueLength;
        //   arr[idx].SetLinkID(this.m_htmlTag, this.m_xmlAttribute[0].valueStartIndex, this.m_xmlAttribute[0].valueLength);
        var seq = new List<IL> {
            IL.Create(OpCodes.Ldarg_0), IL.Create(OpCodes.Ldfld, fTextInfo), IL.Create(OpCodes.Ldfld, fLinkInfoArr), IL.Create(OpCodes.Stloc, vLinkArr),

            IL.Create(OpCodes.Ldloc, vLinkArr), IL.Create(OpCodes.Ldloc, vLinkIdx), IL.Create(OpCodes.Ldelema, linkInfoType),
            IL.Create(OpCodes.Ldarg_0), IL.Create(OpCodes.Stfld, fLinkTextComp),

            IL.Create(OpCodes.Ldloc, vLinkArr), IL.Create(OpCodes.Ldloc, vLinkIdx), IL.Create(OpCodes.Ldelema, linkInfoType),
            IL.Create(OpCodes.Ldarg_0), IL.Create(OpCodes.Ldfld, fXmlAttr), IL.Create(OpCodes.Ldc_I4_0), IL.Create(OpCodes.Ldelema, xmlAttrType), IL.Create(OpCodes.Ldfld, fValHash),
            IL.Create(OpCodes.Stfld, fLinkHash),

            IL.Create(OpCodes.Ldloc, vLinkArr), IL.Create(OpCodes.Ldloc, vLinkIdx), IL.Create(OpCodes.Ldelema, linkInfoType),
            IL.Create(OpCodes.Ldarg_0), IL.Create(OpCodes.Ldfld, fCharCount),
            IL.Create(OpCodes.Stfld, fLinkTextStart),

            IL.Create(OpCodes.Ldloc, vLinkArr), IL.Create(OpCodes.Ldloc, vLinkIdx), IL.Create(OpCodes.Ldelema, linkInfoType),
            IL.Create(OpCodes.Ldarg_2),
            IL.Create(OpCodes.Ldarg_0), IL.Create(OpCodes.Ldfld, fXmlAttr), IL.Create(OpCodes.Ldc_I4_0), IL.Create(OpCodes.Ldelema, xmlAttrType), IL.Create(OpCodes.Ldfld, fValStart),
            IL.Create(OpCodes.Add),
            IL.Create(OpCodes.Stfld, fLinkIdStart),

            IL.Create(OpCodes.Ldloc, vLinkArr), IL.Create(OpCodes.Ldloc, vLinkIdx), IL.Create(OpCodes.Ldelema, linkInfoType),
            IL.Create(OpCodes.Ldarg_0), IL.Create(OpCodes.Ldfld, fXmlAttr), IL.Create(OpCodes.Ldc_I4_0), IL.Create(OpCodes.Ldelema, xmlAttrType), IL.Create(OpCodes.Ldfld, fValLen),
            IL.Create(OpCodes.Stfld, fLinkIdLen),

            IL.Create(OpCodes.Ldloc, vLinkArr), IL.Create(OpCodes.Ldloc, vLinkIdx), IL.Create(OpCodes.Ldelema, linkInfoType),
            IL.Create(OpCodes.Ldarg_0), IL.Create(OpCodes.Ldfld, fHtmlTag),
            IL.Create(OpCodes.Ldarg_0), IL.Create(OpCodes.Ldfld, fXmlAttr), IL.Create(OpCodes.Ldc_I4_0), IL.Create(OpCodes.Ldelema, xmlAttrType), IL.Create(OpCodes.Ldfld, fValStart),
            IL.Create(OpCodes.Ldarg_0), IL.Create(OpCodes.Ldfld, fXmlAttr), IL.Create(OpCodes.Ldc_I4_0), IL.Create(OpCodes.Ldelema, xmlAttrType), IL.Create(OpCodes.Ldfld, fValLen),
            IL.Create(OpCodes.Call, setLinkRef),
        };
        Replace(body, openLinkStart, setLinkCall, seq.ToArray());
        if (!ReplaceColor32RgbaReads(method, 3)) return false;
        return true;
    }

    static bool RepairGetTextBounds(MethodDefinition method, bool onlyVisible)
    {
        var m = method.Module;
        var type = method.DeclaringType;
        var orig = method.Body.Instructions;
        if (!orig.Any(i => i.OpCode == OpCodes.Ldstr && (string)i.Operand == "__chunk()"))
            return false;

        var fTextInfo = type.Fields.FirstOrDefault(f => f.Name == "m_textInfo");
        var fPos = type.Fields.FirstOrDefault(f => f.Name == "k_LargePositiveVector2");
        var fNeg = type.Fields.FirstOrDefault(f => f.Name == "k_LargeNegativeVector2");
        var fMaxChars = type.Fields.FirstOrDefault(f => f.Name == "m_maxVisibleCharacters");
        var fMaxLines = type.Fields.FirstOrDefault(f => f.Name == "m_maxVisibleLines");
        var textInfoType = m.GetType("TMPro.TMP_TextInfo");
        var charInfoType = m.GetType("TMPro.TMP_CharacterInfo");
        if (fTextInfo == null || fPos == null || fNeg == null || fMaxChars == null || fMaxLines == null ||
            textInfoType == null || charInfoType == null)
            return false;

        var fCharInfo = textInfoType.Fields.FirstOrDefault(f => f.Name == "characterInfo");
        var fCharCount = textInfoType.Fields.FirstOrDefault(f => f.Name == "characterCount");
        var fVisible = charInfoType.Fields.FirstOrDefault(f => f.Name == "isVisible");
        var fLineNum = charInfoType.Fields.FirstOrDefault(f => f.Name == "lineNumber");
        var fOrigin = charInfoType.Fields.FirstOrDefault(f => f.Name == "origin");
        var fBottomLeft = charInfoType.Fields.FirstOrDefault(f => f.Name == "bottomLeft");
        var fDesc = charInfoType.Fields.FirstOrDefault(f => f.Name == "descender");
        var fXAdv = charInfoType.Fields.FirstOrDefault(f => f.Name == "xAdvance");
        var fAsc = charInfoType.Fields.FirstOrDefault(f => f.Name == "ascender");
        if (fCharInfo == null || fCharCount == null || fVisible == null || fLineNum == null ||
            fOrigin == null || fBottomLeft == null || fDesc == null || fXAdv == null || fAsc == null)
            return false;

        var core = m.AssemblyReferences.Single(a => a.Name == "UnityEngine.CoreModule");
        var vec2 = new TypeReference("UnityEngine", "Vector2", m, core) { IsValueType = true };
        var vec3 = new TypeReference("UnityEngine", "Vector3", m, core) { IsValueType = true };
        var bounds = method.ReturnType;
        var v2x = new FieldReference("x", m.TypeSystem.Single, vec2);
        var v2y = new FieldReference("y", m.TypeSystem.Single, vec2);
        var v3x = new FieldReference("x", m.TypeSystem.Single, vec3);
        var vec3Ctor = new MethodReference(".ctor", m.TypeSystem.Void, vec3) { HasThis = true };
        vec3Ctor.Parameters.Add(new ParameterDefinition(m.TypeSystem.Single));
        vec3Ctor.Parameters.Add(new ParameterDefinition(m.TypeSystem.Single));
        vec3Ctor.Parameters.Add(new ParameterDefinition(m.TypeSystem.Single));
        var boundsCtor = new MethodReference(".ctor", m.TypeSystem.Void, bounds) { HasThis = true };
        boundsCtor.Parameters.Add(new ParameterDefinition(vec3));
        boundsCtor.Parameters.Add(new ParameterDefinition(vec3));
        var minCall = MathfCall(m, "Min", 2);
        var maxCall = MathfCall(m, "Max", 2);

        var b = new MethodBody(method) { InitLocals = true };
        var vInfo = new VariableDefinition(textInfoType);
        var vChars = new VariableDefinition(fCharInfo.FieldType);
        var vMinX = new VariableDefinition(m.TypeSystem.Single);
        var vMinY = new VariableDefinition(m.TypeSystem.Single);
        var vMaxX = new VariableDefinition(m.TypeSystem.Single);
        var vMaxY = new VariableDefinition(m.TypeSystem.Single);
        var vI = new VariableDefinition(m.TypeSystem.Int32);
        var vBounds = new VariableDefinition(bounds);
        b.Variables.Add(vInfo);
        b.Variables.Add(vChars);
        b.Variables.Add(vMinX);
        b.Variables.Add(vMinY);
        b.Variables.Add(vMaxX);
        b.Variables.Add(vMaxY);
        b.Variables.Add(vI);
        b.Variables.Add(vBounds);

        var il = b.GetILProcessor();
        var retEmpty = il.Create(OpCodes.Ldloca, vBounds);
        var loopCond = il.Create(OpCodes.Nop);
        var loopBody = il.Create(OpCodes.Nop);
        var nextIter = il.Create(OpCodes.Nop);
        var doneLoop = il.Create(OpCodes.Nop);

        // if (m_textInfo == null) return default(Bounds);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fTextInfo);
        il.Emit(OpCodes.Stloc, vInfo);
        il.Emit(OpCodes.Ldloc, vInfo);
        il.Emit(OpCodes.Brfalse, retEmpty);
        il.Emit(OpCodes.Ldloc, vInfo);
        il.Emit(OpCodes.Ldfld, fCharInfo);
        il.Emit(OpCodes.Stloc, vChars);
        il.Emit(OpCodes.Ldloc, vChars);
        il.Emit(OpCodes.Brfalse, retEmpty);
        if (!onlyVisible)
        {
            // if (characterInfo.Length < characterCount) return default(Bounds);
            il.Emit(OpCodes.Ldloc, vChars);
            il.Emit(OpCodes.Ldlen);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Ldloc, vInfo);
            il.Emit(OpCodes.Ldfld, fCharCount);
            il.Emit(OpCodes.Blt, retEmpty);
        }

        // min = k_LargePositiveVector2; max = k_LargeNegativeVector2;
        il.Emit(OpCodes.Ldsflda, fPos); il.Emit(OpCodes.Ldfld, v2x); il.Emit(OpCodes.Stloc, vMinX);
        il.Emit(OpCodes.Ldsflda, fPos); il.Emit(OpCodes.Ldfld, v2y); il.Emit(OpCodes.Stloc, vMinY);
        il.Emit(OpCodes.Ldsflda, fNeg); il.Emit(OpCodes.Ldfld, v2x); il.Emit(OpCodes.Stloc, vMaxX);
        il.Emit(OpCodes.Ldsflda, fNeg); il.Emit(OpCodes.Ldfld, v2y); il.Emit(OpCodes.Stloc, vMaxY);

        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, vI);
        il.Emit(OpCodes.Br, loopCond);

        il.Append(loopBody);
        if (onlyVisible)
        {
            // if (onlyVisibleCharacters && (i > m_maxVisibleCharacters || characterInfo[i].lineNumber > m_maxVisibleLines)) break;
            var checkVis = il.Create(OpCodes.Nop);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Brfalse, checkVis);
            il.Emit(OpCodes.Ldloc, vI);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fMaxChars);
            il.Emit(OpCodes.Bgt, doneLoop);
            il.Emit(OpCodes.Ldloc, vChars);
            il.Emit(OpCodes.Ldloc, vI);
            il.Emit(OpCodes.Ldelema, charInfoType);
            il.Emit(OpCodes.Ldfld, fLineNum);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fMaxLines);
            il.Emit(OpCodes.Bgt, doneLoop);
            // if (!characterInfo[i].isVisible) continue;
            il.Emit(OpCodes.Ldloc, vChars);
            il.Emit(OpCodes.Ldloc, vI);
            il.Emit(OpCodes.Ldelema, charInfoType);
            il.Emit(OpCodes.Ldfld, fVisible);
            il.Emit(OpCodes.Brfalse, nextIter);
            il.Append(checkVis);
        }
        else
        {
            // if (!characterInfo[i].isVisible) continue;
            il.Emit(OpCodes.Ldloc, vChars);
            il.Emit(OpCodes.Ldloc, vI);
            il.Emit(OpCodes.Ldelema, charInfoType);
            il.Emit(OpCodes.Ldfld, fVisible);
            il.Emit(OpCodes.Brfalse, nextIter);
        }

        // minX = Mathf.Min(minX, onlyVisible ? c.origin : c.bottomLeft.x);
        il.Emit(OpCodes.Ldloc, vMinX);
        il.Emit(OpCodes.Ldloc, vChars);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldelema, charInfoType);
        if (onlyVisible)
        {
            il.Emit(OpCodes.Ldfld, fOrigin);
        }
        else
        {
            il.Emit(OpCodes.Ldflda, fBottomLeft);
            il.Emit(OpCodes.Ldfld, v3x);
        }
        il.Emit(OpCodes.Call, minCall);
        il.Emit(OpCodes.Stloc, vMinX);

        // minY = Mathf.Min(minY, c.descender);
        il.Emit(OpCodes.Ldloc, vMinY);
        il.Emit(OpCodes.Ldloc, vChars);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldelema, charInfoType);
        il.Emit(OpCodes.Ldfld, fDesc);
        il.Emit(OpCodes.Call, minCall);
        il.Emit(OpCodes.Stloc, vMinY);

        // maxX = Mathf.Max(maxX, c.xAdvance);
        il.Emit(OpCodes.Ldloc, vMaxX);
        il.Emit(OpCodes.Ldloc, vChars);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldelema, charInfoType);
        il.Emit(OpCodes.Ldfld, fXAdv);
        il.Emit(OpCodes.Call, maxCall);
        il.Emit(OpCodes.Stloc, vMaxX);

        // maxY = Mathf.Max(maxY, c.ascender);
        il.Emit(OpCodes.Ldloc, vMaxY);
        il.Emit(OpCodes.Ldloc, vChars);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldelema, charInfoType);
        il.Emit(OpCodes.Ldfld, fAsc);
        il.Emit(OpCodes.Call, maxCall);
        il.Emit(OpCodes.Stloc, vMaxY);

        il.Append(nextIter);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vI);

        il.Append(loopCond);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldloc, vInfo);
        il.Emit(OpCodes.Ldfld, fCharCount);
        il.Emit(OpCodes.Bge, doneLoop);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldloc, vChars);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Blt, loopBody);

        il.Append(doneLoop);
        // return new Bounds(new Vector3((maxX + minX) * 0.5f, (maxY + minY) * 0.5f, 0f), new Vector3(maxX - minX, maxY - minY, 0f));
        il.Emit(OpCodes.Ldloc, vMaxX); il.Emit(OpCodes.Ldloc, vMinX); il.Emit(OpCodes.Add); il.Emit(OpCodes.Ldc_R4, 0.5f); il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Ldloc, vMaxY); il.Emit(OpCodes.Ldloc, vMinY); il.Emit(OpCodes.Add); il.Emit(OpCodes.Ldc_R4, 0.5f); il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Ldc_R4, 0f);
        il.Emit(OpCodes.Newobj, vec3Ctor);
        il.Emit(OpCodes.Ldloc, vMaxX); il.Emit(OpCodes.Ldloc, vMinX); il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Ldloc, vMaxY); il.Emit(OpCodes.Ldloc, vMinY); il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Ldc_R4, 0f);
        il.Emit(OpCodes.Newobj, vec3Ctor);
        il.Emit(OpCodes.Newobj, boundsCtor);
        il.Emit(OpCodes.Ret);

        il.Append(retEmpty);
        il.Emit(OpCodes.Initobj, bounds);
        il.Emit(OpCodes.Ldloc, vBounds);
        il.Emit(OpCodes.Ret);

        method.Body = b;
        return true;
    }

    static IL[] PackColor32(ModuleDefinition m, TypeReference color32Type, Func<IL> loadAddr)
    {
        var fR = new FieldReference("r", m.TypeSystem.Byte, color32Type);
        var fG = new FieldReference("g", m.TypeSystem.Byte, color32Type);
        var fB = new FieldReference("b", m.TypeSystem.Byte, color32Type);
        var fA = new FieldReference("a", m.TypeSystem.Byte, color32Type);
        return new[] {
            loadAddr(), IL.Create(OpCodes.Ldfld, fR),
            loadAddr(), IL.Create(OpCodes.Ldfld, fG), IL.Create(OpCodes.Ldc_I4_8), IL.Create(OpCodes.Shl), IL.Create(OpCodes.Or),
            loadAddr(), IL.Create(OpCodes.Ldfld, fB), IL.Create(OpCodes.Ldc_I4_S, (sbyte)16), IL.Create(OpCodes.Shl), IL.Create(OpCodes.Or),
            loadAddr(), IL.Create(OpCodes.Ldfld, fA), IL.Create(OpCodes.Ldc_I4_S, (sbyte)24), IL.Create(OpCodes.Shl), IL.Create(OpCodes.Or),
        };
    }

    static IL[] UnpackColor32(ModuleDefinition m, TypeReference color32Type, VariableDefinition vRgba)
    {
        var ctor = new MethodReference(".ctor", m.TypeSystem.Void, color32Type) { HasThis = true };
        for (int k = 0; k < 4; ++k) ctor.Parameters.Add(new ParameterDefinition(m.TypeSystem.Byte));
        return new[] {
            IL.Create(OpCodes.Ldloc, vRgba), IL.Create(OpCodes.Conv_U1),
            IL.Create(OpCodes.Ldloc, vRgba), IL.Create(OpCodes.Ldc_I4_8), IL.Create(OpCodes.Shr_Un), IL.Create(OpCodes.Conv_U1),
            IL.Create(OpCodes.Ldloc, vRgba), IL.Create(OpCodes.Ldc_I4_S, (sbyte)16), IL.Create(OpCodes.Shr_Un), IL.Create(OpCodes.Conv_U1),
            IL.Create(OpCodes.Ldloc, vRgba), IL.Create(OpCodes.Ldc_I4_S, (sbyte)24), IL.Create(OpCodes.Shr_Un), IL.Create(OpCodes.Conv_U1),
            IL.Create(OpCodes.Newobj, ctor),
        };
    }

    static bool RepairSaveSpriteVertexInfo(MethodDefinition method)
    {
        var body = method.Body;
        var code = body.Instructions;
        var m = method.Module;
        var type = method.DeclaringType;

        int bitsIdx = -1, storeIdx = -1;
        for (int i = 0; i < code.Count - 1; ++i)
        {
            if (code[i].OpCode == OpCodes.Ldstr && (string)code[i].Operand == "__struct_bits(m7)" &&
                IsRewind(code[i + 1], "Opaque"))
                bitsIdx = i;
            if (code[i].OpCode == OpCodes.Ldstr && (string)code[i].Operand == "__store4((m69 + 256L), m76)" &&
                IsRewind(code[i + 1], "Effect"))
                storeIdx = i;
        }
        if (bitsIdx < 0 || storeIdx < 3 || body.Variables.Count <= 15) return false;

        var vColor = body.Variables[0];
        var vPtr10 = body.Variables[10];
        var vPtr14 = body.Variables[14];
        var vRgba = body.Variables[15];
        if (vColor.VariableType.FullName != "UnityEngine.Color32" ||
            vPtr10.VariableType.FullName != "System.Single&" ||
            vPtr14.VariableType.FullName != "System.Single&" ||
            vRgba.VariableType.MetadataType != MetadataType.Int32)
            return false;

        var fTextInfo = type.Fields.FirstOrDefault(f => f.Name == "m_textInfo");
        var fCharCount = type.Fields.FirstOrDefault(f => f.Name == "m_characterCount");
        var textInfoType = m.GetType("TMPro.TMP_TextInfo");
        var charInfoType = m.GetType("TMPro.TMP_CharacterInfo");
        var vertexType = m.GetType("TMPro.TMP_Vertex");
        if (fTextInfo == null || fCharCount == null || textInfoType == null || charInfoType == null || vertexType == null)
            return false;
        var fCharInfoArr = textInfoType.Fields.FirstOrDefault(f => f.Name == "characterInfo");
        var fVertexBR = charInfoType.Fields.FirstOrDefault(f => f.Name == "vertex_BR");
        var fAspectRatio = charInfoType.Fields.FirstOrDefault(f => f.Name == "aspectRatio");
        var fVertexColor = vertexType.Fields.FirstOrDefault(f => f.Name == "color");
        if (fCharInfoArr == null || fVertexBR == null || fAspectRatio == null || fVertexColor == null) return false;

        // Rewind folded `characterInfo[m_characterCount].vertex_BR.color` into four bogus
        // `&characterInfo[m_characterCount - 1].aspectRatio` address computations feeding V10/V14
        // (which also throws IndexOutOfRangeException when m_characterCount == 0), plus `ldloc V10; stloc V14`.
        var aspectSites = new List<int>();
        for (int i = 0; i <= code.Count - 10; ++i)
        {
            if (code[i].OpCode == OpCodes.Ldarg_0 &&
                code[i + 1].Operand == fTextInfo &&
                code[i + 2].Operand == fCharInfoArr &&
                code[i + 3].OpCode == OpCodes.Ldarg_0 &&
                code[i + 4].Operand == fCharCount &&
                code[i + 5].OpCode == OpCodes.Ldc_I4_M1 &&
                code[i + 6].OpCode == OpCodes.Add &&
                code[i + 7].OpCode == OpCodes.Ldelema &&
                code[i + 8].OpCode == OpCodes.Ldflda && code[i + 8].Operand == fAspectRatio &&
                (code[i + 9].OpCode == OpCodes.Stloc || code[i + 9].OpCode == OpCodes.Stloc_S) &&
                (code[i + 9].Operand == vPtr10 || code[i + 9].Operand == vPtr14))
            {
                aspectSites.Add(i);
            }
        }
        bool hasPtrCopy =
            (code[storeIdx - 3].OpCode == OpCodes.Ldloc || code[storeIdx - 3].OpCode == OpCodes.Ldloc_S) &&
            code[storeIdx - 3].Operand == vPtr10 &&
            (code[storeIdx - 2].OpCode == OpCodes.Stloc || code[storeIdx - 2].OpCode == OpCodes.Stloc_S) &&
            code[storeIdx - 2].Operand == vPtr14 &&
            code[storeIdx - 1].OpCode == OpCodes.Nop;
        if (aspectSites.Count != 4 || !hasPtrCopy) return false;

        var color32Type = vColor.VariableType;
        var storeSeq = new List<IL> {
            IL.Create(OpCodes.Ldarg_0),
            IL.Create(OpCodes.Ldfld, fTextInfo),
            IL.Create(OpCodes.Ldfld, fCharInfoArr),
            IL.Create(OpCodes.Ldarg_0),
            IL.Create(OpCodes.Ldfld, fCharCount),
            IL.Create(OpCodes.Ldelema, charInfoType),
            IL.Create(OpCodes.Ldflda, fVertexBR),
        };
        storeSeq.AddRange(UnpackColor32(m, color32Type, vRgba));
        storeSeq.Add(IL.Create(OpCodes.Stfld, fVertexColor));

        var edits = new List<Tuple<int, int, IL[]>> {
            Tuple.Create(bitsIdx, bitsIdx + 1, PackColor32(m, color32Type, () => IL.Create(OpCodes.Ldloca, vColor))),
            Tuple.Create(storeIdx - 3, storeIdx - 2, new IL[0]),
            Tuple.Create(storeIdx, storeIdx + 1, storeSeq.ToArray()),
        };
        foreach (int site in aspectSites)
            edits.Add(Tuple.Create(site, site + 9, new IL[0]));

        edits.Sort((a, b) => b.Item1.CompareTo(a.Item1));
        for (int k = 1; k < edits.Count; ++k)
            if (edits[k].Item2 >= edits[k - 1].Item1)
                return false;

        Repairs.Cleanup.LongBranches(body);
        foreach (var e in edits)
            Replace(body, e.Item1, e.Item2, e.Item3);

        if (!ReplaceColor32RgbaReads(method, 8)) return false;

        if (code.Any(i => i.Operand == vPtr10 || i.Operand == vPtr14 || i.Operand == fAspectRatio))
            return false;
        return true;
    }

    static bool ReplaceColor32RgbaReads(MethodDefinition method, int expectedCount)
    {
        var body = method.Body;
        var code = body.Instructions;
        var sites = new List<int>();
        TypeReference color32Type = null;
        for (int i = 0; i < code.Count; ++i)
        {
            if (code[i].OpCode != OpCodes.Ldfld) continue;
            var fr = code[i].Operand as FieldReference;
            if (fr == null || fr.Name != "rgba" || fr.DeclaringType == null ||
                fr.DeclaringType.FullName != "UnityEngine.Color32")
                continue;
            if (i == 0) return false;
            var mr = code[i - 1].Operand as MethodReference;
            if (mr == null || mr.ReturnType == null || mr.ReturnType.FullName != "UnityEngine.Color32")
                return false;
            color32Type = fr.DeclaringType;
            sites.Add(i);
        }
        if (sites.Count != expectedCount) return false;
        if (sites.Count == 0) return true;

        var vTmp = new VariableDefinition(color32Type);
        body.Variables.Add(vTmp);
        Repairs.Cleanup.LongBranches(body);
        for (int s = sites.Count - 1; s >= 0; --s)
        {
            var seq = new List<IL> { IL.Create(OpCodes.Stloc, vTmp) };
            seq.AddRange(PackColor32(method.Module, color32Type, () => IL.Create(OpCodes.Ldloca, vTmp)));
            Replace(body, sites[s], sites[s], seq.ToArray());
        }
        return !code.Any(i =>
        {
            var fr = i.Operand as FieldReference;
            return fr != null && fr.Name == "rgba" && fr.DeclaringType != null &&
                   fr.DeclaringType.FullName == "UnityEngine.Color32";
        });
    }

    static bool RepairDrawTextHighlight(MethodDefinition method)
    {
        var body = method.Body;
        var code = body.Instructions;
        int bitsIdx = -1;
        for (int i = 0; i < code.Count - 1; ++i)
            if (code[i].OpCode == OpCodes.Ldstr && (string)code[i].Operand == "__struct_bits(highlightColor)" &&
                IsRewind(code[i + 1], "Opaque"))
            {
                bitsIdx = i;
                break;
            }
        if (bitsIdx < 0 || method.Parameters.Count != 4 ||
            method.Parameters[3].ParameterType.FullName != "UnityEngine.Color32")
            return false;

        Repairs.Cleanup.LongBranches(body);
        Replace(body, bitsIdx, bitsIdx + 1,
                PackColor32(method.Module, method.Parameters[3].ParameterType, () => IL.Create(OpCodes.Ldarga, method.Parameters[3])));
        return true;
    }
}
