// PS Vita built-in Console Mode, PS4 platform selection, Options menu cleanup, and
// OptionsMenu::ApplySettings safe path for SIGNALIS (strict C# 5).
//
// Compiled into FmodCompat alongside VitaRuntime.cs (zero compile-time dependency on
// Assembly-CSharp). Everything is strictly runtime-guarded by VitaRuntime.IsVita().

using System;
using System.Collections;
using System.IO;
using System.Reflection;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Signalis
{
    public static class VitaControls
    {
        const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        const BindingFlags AnyInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        const int DefaultVitaFitMode = 1; // 0 = Pixel Perfect (640x360), 1 = Letterboxed (960x540), 2 = Distorted (960x544)
        const int DefaultVitaRenderMode = 0; // 640x360
        const int DefaultVitaFpsCap = 0; // 0 = 60 FPS (vSyncCount=1), 1 = 30 FPS (vSyncCount=2)
        const string FogQualityHint = "Height fog. More layers can lower FPS.";
        static readonly int[] FogQualityLayers = { 0, 1, 3 };
        static readonly string[] FogQualityLabels = { "Off", "Low", "High" };

        static readonly string[] HiddenGraphicsRows =
        {
            "Veil",
            "Decal Lasers",
            "Film Grain",
            "CRT Mode",
        };

        static bool s_Installed;
        static int s_ActiveFitMode = DefaultVitaFitMode;
        static int s_ActiveRenderMode = DefaultVitaRenderMode;

        // Cached reflection for PlayerState / ElsterSettings / Rumble / ControllerConnectEvent.
        static bool s_PlatformLookedUp;
        static Type s_ElsterSettingsType;
        static FieldInfo s_PlayerStateSettingsField;
        static FieldInfo s_ConsoleModeField;
        static FieldInfo s_DebugPlatformField;
        static FieldInfo s_RumbleVibrationModField;
        static FieldInfo s_ControllerTypeField;

        // Cached reflection for native ScalingManager / SettingsFile fit and render mode synchronization.
        static bool s_ScalingLookedUp;
        static FieldInfo s_SettingsFileFitField;
        static FieldInfo s_SettingsFileScaleField;
        static FieldInfo s_ScalingTypeField;
        static FieldInfo s_ScalingScaleModeField;
        static FieldInfo s_CurrentResolutionField;

        // Cached reflection for ScalePPCamera post-Update presentation hook.
        static bool s_ScalePPLookedUp;
        static FieldInfo s_ScalePPScreenField;
        static FieldInfo s_ScalePPTexField;

        // Cached reflection for OptionsMenu on Vita.
        static bool s_OptionsLookedUp;
        static FieldInfo s_OptSafetyPeriodField;
        static FieldInfo s_OptInitField;
        static FieldInfo s_OptCLayoutField;
        static FieldInfo s_OptFitModeField;
        static FieldInfo s_OptScaleField;
        static FieldInfo s_OptScaleTextField;
        static FieldInfo s_OptFogTextField;
        static FieldInfo s_OptMirrorTextField;
        static FieldInfo s_OptHintTextField;
        static FieldInfo s_OptUnsavedChangesField;
        static FieldInfo s_OptSelectedResField;
        static FieldInfo s_OptResolutionsField;
        static FieldInfo s_OptTabControllerField;
        static MethodInfo s_OptSetInvSizeMethod;
        static MethodInfo s_OptSaveChangesMethod;
        static MethodInfo s_OptRefreshLabelsMethod;
        static MethodInfo s_OptPlaySfxMethod;

        static bool s_LayoutSwitcherLookedUp;
        static FieldInfo s_LayoutSwitcherCField;
        static MethodInfo s_LayoutSwitcherSwitchCMethod;

        // Cached reflection for MenuOptions UI patching.
        static bool s_UiLookedUp;
        static Type s_MenuNavigationType;
        static FieldInfo s_MenuObjectsField;
        static FieldInfo s_MenuCurrentField;
        static FieldInfo s_MenuCurrentIntField;
        static Type s_PcOnlyUiElementType;
        static Type s_LocalizedTextMeshType;
        static Type s_TmpTextType;
        static PropertyInfo s_TmpTextProp;

        static float s_LastDeadzoneStepTime = -10f;
        static Transform s_RebindReturnControlsTr;
        static Transform s_RebindMenuOptionsTr;
        static GameObject s_RebindPanel;
        static int s_RebindBackFrame = -1;

        static readonly System.Collections.Generic.List<Component> PatchedMenus =
            new System.Collections.Generic.List<Component>();

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void OnBeforeSceneLoad()
        {
            EnsureInstalled();
        }

        public static void EnsureInstalled()
        {
            if (!VitaRuntime.IsVita() || s_Installed) return;
            s_Installed = true;

            ApplyConsolePlatformSettings();
            SyncScalingFromSettings();
            VitaRuntime.ReloadRearDeadzoneFromPrefs();
            SceneManager.sceneLoaded += OnSceneLoaded;
        }

        // Pure C# Vita default L/R <-> Rear trigger swap planner (zero reflection, 100% idempotent).
        // Operates on live element IDs extracted from a loaded Rewired ControllerMap so it works across
        // Xbox 360 / DualAnalog / PS4 maps without hardcoding hardware element IDs:
        //   Physical L (LB, from TabLeft=17)  -> Aim Mode (5)  [keeps TabLeft=17]
        //   Physical R (RB, from TabRight=16) -> Attack (9)    [keeps TabRight=16]
        //   Rear L (LT, from Aim Mode=5)      -> Tool (29)
        //   Rear R (RT, from Attack!=Confirm) -> Reload (10)   [removes secondary Sprint=7 on RT]
        //   Front R (R3, secondary Reload)    -> unbound by default (freely remappable)
        // Returns packed counts: (deleteCount & 0xFFFF) | (createCount << 16).
        public static int PlanVitaTriggerSwap(
            int[] ids, int[] actionIds, int[] elemIds, int[] elemTypes, int[] axisRanges,
            int[] outDeleteIds, int[] outCreateActionIds, int[] outCreateElemIds,
            int[] outCreateElemTypes, int[] outCreateAxisRanges)
        {
            if (ids == null || actionIds == null || elemIds == null || elemTypes == null || axisRanges == null)
                return 0;
            int n = ids.Length;
            if (n <= 0 || outDeleteIds == null || outCreateActionIds == null ||
                outCreateElemIds == null || outCreateElemTypes == null || outCreateAxisRanges == null)
                return 0;

            const int ActConfirm = 3;
            const int ActAimMode = 5;
            const int ActSprint = 7;
            const int ActAttack = 9;
            const int ActReload = 10;
            const int ActTabRight = 16;
            const int ActTabLeft = 17;
            const int ActTool = 29;

            int lbElem = -1, lbType = 1, lbRange = 0;
            int rbElem = -1, rbType = 1, rbRange = 0;
            int ltElem = -1, ltType = 0, ltRange = 0;
            int rtElem = -1, rtType = 0, rtRange = 0;
            int confirmElem = -1;
            int r3Elem = -1;

            for (int i = 0; i < n; i++)
            {
                int a = actionIds[i];
                if (a == ActTabLeft && lbElem < 0) { lbElem = elemIds[i]; lbType = elemTypes[i]; lbRange = axisRanges[i]; }
                else if (a == ActTabRight && rbElem < 0) { rbElem = elemIds[i]; rbType = elemTypes[i]; rbRange = axisRanges[i]; }
                else if (a == ActConfirm && confirmElem < 0) { confirmElem = elemIds[i]; }
                else if (a == ActAimMode && ltElem < 0) { ltElem = elemIds[i]; ltType = elemTypes[i]; ltRange = axisRanges[i]; }
            }

            if (lbElem < 0 || rbElem < 0 || ltElem < 0)
                return 0;

            // Idempotency: Aim Mode already mapped to physical L (LB).
            if (ltElem == lbElem)
                return 0;

            for (int i = 0; i < n; i++)
            {
                int a = actionIds[i];
                int e = elemIds[i];
                if (a == ActAttack && rtElem < 0 && e != confirmElem && e != rbElem)
                {
                    rtElem = e;
                    rtType = elemTypes[i];
                    rtRange = axisRanges[i];
                }
                else if (a == ActReload && r3Elem < 0 && e != rbElem && e != rtElem)
                {
                    r3Elem = e;
                }
            }

            if (rtElem < 0)
                return 0;

            int delCount = 0;
            for (int i = 0; i < n && delCount < outDeleteIds.Length; i++)
            {
                int a = actionIds[i];
                int e = elemIds[i];
                bool remove =
                    (a == ActTool && e == lbElem) ||
                    (a == ActReload && e == rbElem) ||
                    (a == ActAimMode && e == ltElem) ||
                    (a == ActAttack && e == rtElem) ||
                    (a == ActSprint && e == rtElem) ||
                    (r3Elem >= 0 && a == ActReload && e == r3Elem);
                if (remove)
                    outDeleteIds[delCount++] = ids[i];
            }

            int creCount = 0;
            if (creCount + 4 <= outCreateActionIds.Length)
            {
                // Physical L (LB) -> Aim Mode (5)
                outCreateActionIds[creCount] = ActAimMode;
                outCreateElemIds[creCount] = lbElem;
                outCreateElemTypes[creCount] = lbType;
                outCreateAxisRanges[creCount] = lbRange;
                creCount++;

                // Physical R (RB) -> Attack / Fire (9)
                outCreateActionIds[creCount] = ActAttack;
                outCreateElemIds[creCount] = rbElem;
                outCreateElemTypes[creCount] = rbType;
                outCreateAxisRanges[creCount] = rbRange;
                creCount++;

                // Rear Touch L (LT) -> Tool (29)
                outCreateActionIds[creCount] = ActTool;
                outCreateElemIds[creCount] = ltElem;
                outCreateElemTypes[creCount] = ltType;
                outCreateAxisRanges[creCount] = ltRange;
                creCount++;

                // Rear Touch R (RT) -> Reload (10)
                outCreateActionIds[creCount] = ActReload;
                outCreateElemIds[creCount] = rtElem;
                outCreateElemTypes[creCount] = rtType;
                outCreateAxisRanges[creCount] = rtRange;
                creCount++;
            }

            return (delCount & 0xFFFF) | (creCount << 16);
        }

        sealed class VitaMapRecord
        {
            public int CategoryId;
            public int LayoutId;
            public int[] ActionIds;
            public int[] Poles;
            public int[] ElemIds;
            public int[] ElemTypes;
            public int[] AxisRanges;
            public int[] Inverts;
        }

        static System.Collections.Generic.Dictionary<long, VitaMapRecord> s_PendingSaveMaps;
        static bool s_SaveAborted;
        static bool s_LastSaveSucceeded;
        static string s_ControlsPathOverride;

        public static bool LastSaveSucceeded { get { return s_LastSaveSucceeded; } }

        public static void SetControlsPathOverrideForTest(string path)
        {
            s_ControlsPathOverride = path;
        }

        static long MakeMapKey(int categoryId, int layoutId)
        {
            return (((long)categoryId) << 32) | ((long)(uint)layoutId);
        }

        static readonly string[] s_HeaderAttrs = { "version" };
        static readonly string[] s_MapAttrs = { "categoryId", "layoutId" };
        static readonly string[] s_BindAttrs = { "action", "pole", "elem", "type", "range", "invert" };

        static bool TryParseAsciiInt(string s, int start, int length, out int value)
        {
            value = 0;
            if (length <= 0) return false;
            int idx = start;
            int end = start + length;
            if (s[idx] == '-')
            {
                if (length == 1) return false;
                idx++;
            }
            for (int i = idx; i < end; i++)
            {
                char ch = s[i];
                if (ch < '0' || ch > '9') return false;
            }
            return int.TryParse(
                s.Substring(start, length),
                System.Globalization.NumberStyles.AllowLeadingSign,
                System.Globalization.CultureInfo.InvariantCulture,
                out value);
        }

        // Strict full-element tokenizer: consumes EVERY character of `<Tag attr="int" ...>` or
        // `<Tag attr="int" ... />`, requiring double quotes only, exact required attribute names,
        // exact count, zero duplicates, and zero unconsumed/trailing characters.
        static bool TryParseStrictElement(
            string line, string expectedTag, bool selfClosing,
            string[] requiredAttrs, out int[] values)
        {
            values = null;
            if (string.IsNullOrEmpty(line) || string.IsNullOrEmpty(expectedTag) || requiredAttrs == null)
                return false;
            string prefix = "<" + expectedTag + " ";
            if (!line.StartsWith(prefix, StringComparison.Ordinal))
                return false;
            int end;
            if (selfClosing)
            {
                if (!line.EndsWith("/>", StringComparison.Ordinal)) return false;
                end = line.Length - 2;
            }
            else
            {
                if (!line.EndsWith(">", StringComparison.Ordinal) || line.EndsWith("/>", StringComparison.Ordinal))
                    return false;
                end = line.Length - 1;
            }

            int attrCount = requiredAttrs.Length;
            var vals = new int[attrCount];
            var seen = new bool[attrCount];
            int matched = 0;
            int pos = prefix.Length;

            while (pos < end)
            {
                while (pos < end && line[pos] == ' ') pos++;
                if (pos >= end) break;

                int nameStart = pos;
                while (pos < end)
                {
                    char c = line[pos];
                    if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_')
                        pos++;
                    else
                        break;
                }
                int nameLen = pos - nameStart;
                if (nameLen <= 0 || pos + 1 >= end || line[pos] != '=' || line[pos + 1] != '"')
                    return false;
                string attrName = line.Substring(nameStart, nameLen);
                pos += 2; // consume `="`

                int valStart = pos;
                while (pos < end && line[pos] != '"') pos++;
                if (pos >= end || line[pos] != '"')
                    return false;
                int valLen = pos - valStart;
                int parsedVal;
                if (!TryParseAsciiInt(line, valStart, valLen, out parsedVal))
                    return false;
                pos++; // consume closing `"`

                // Next character before closing delimiter must be space (no glued tokens like `version="1"garbage`).
                if (pos < end && line[pos] != ' ')
                    return false;

                int attrIdx = -1;
                for (int k = 0; k < attrCount; k++)
                {
                    if (requiredAttrs[k] == attrName) { attrIdx = k; break; }
                }
                if (attrIdx < 0 || seen[attrIdx])
                    return false;
                seen[attrIdx] = true;
                vals[attrIdx] = parsedVal;
                matched++;
            }

            if (matched != attrCount)
                return false;
            values = vals;
            return true;
        }

        // Strict full-document validator for Vita controls.xml: requires exact <VitaControls version="1">
        // header, closing </VitaControls> footer, well-formed <Map>/<Bind>/</Map> structure, no duplicate
        // (categoryId, layoutId) blocks, no empty maps, and no truncated/trailing garbage lines.
        static bool TryParseVitaControlsFile(
            string raw, out System.Collections.Generic.Dictionary<long, VitaMapRecord> result)
        {
            result = null;
            if (string.IsNullOrEmpty(raw))
                return false;

            string[] rawLines = raw.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            var lines = new System.Collections.Generic.List<string>(rawLines.Length);
            for (int i = 0; i < rawLines.Length; i++)
            {
                string t = rawLines[i].Trim();
                if (t.Length > 0) lines.Add(t);
            }
            if (lines.Count < 4)
                return false;
            int[] headerVals;
            if (!TryParseStrictElement(lines[0], "VitaControls", false, s_HeaderAttrs, out headerVals) ||
                headerVals[0] != 1)
                return false;
            if (lines[lines.Count - 1] != "</VitaControls>")
                return false;

            var parsed = new System.Collections.Generic.Dictionary<long, VitaMapRecord>();
            bool inMap = false;
            int curCat = 0;
            int curLay = 0;
            var acts = new System.Collections.Generic.List<int>();
            var poles = new System.Collections.Generic.List<int>();
            var elems = new System.Collections.Generic.List<int>();
            var types = new System.Collections.Generic.List<int>();
            var ranges = new System.Collections.Generic.List<int>();
            var invs = new System.Collections.Generic.List<int>();

            for (int i = 1; i < lines.Count - 1; i++)
            {
                string s = lines[i];
                if (!inMap)
                {
                    int[] mapVals;
                    if (!TryParseStrictElement(s, "Map", false, s_MapAttrs, out mapVals))
                        return false;
                    curCat = mapVals[0];
                    curLay = mapVals[1];
                    if (curCat < 0 || curLay < 0)
                        return false;
                    if (parsed.ContainsKey(MakeMapKey(curCat, curLay)))
                        return false;
                    inMap = true;
                    acts.Clear(); poles.Clear(); elems.Clear(); types.Clear(); ranges.Clear(); invs.Clear();
                }
                else if (s == "</Map>")
                {
                    if (acts.Count == 0)
                        return false;
                    parsed[MakeMapKey(curCat, curLay)] = new VitaMapRecord
                    {
                        CategoryId = curCat,
                        LayoutId = curLay,
                        ActionIds = acts.ToArray(),
                        Poles = poles.ToArray(),
                        ElemIds = elems.ToArray(),
                        ElemTypes = types.ToArray(),
                        AxisRanges = ranges.ToArray(),
                        Inverts = invs.ToArray(),
                    };
                    inMap = false;
                }
                else
                {
                    int[] bindVals;
                    if (!TryParseStrictElement(s, "Bind", true, s_BindAttrs, out bindVals))
                        return false;
                    int act = bindVals[0], pole = bindVals[1], elem = bindVals[2];
                    int elemType = bindVals[3], range = bindVals[4], inv = bindVals[5];
                    if (act < 0 || (pole != 0 && pole != 1) || elem < 0 ||
                        (elemType != 0 && elemType != 1) || range < 0 || range > 2 ||
                        (inv != 0 && inv != 1))
                        return false;
                    acts.Add(act);
                    poles.Add(pole);
                    elems.Add(elem);
                    types.Add(elemType);
                    ranges.Add(range);
                    invs.Add(inv);
                }
            }

            if (inMap || parsed.Count == 0)
                return false;

            result = parsed;
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static string GetUnityControlsXmlPath()
        {
            string root = Application.persistentDataPath;
            if (string.IsNullOrEmpty(root))
                root = Application.dataPath;
            if (string.IsNullOrEmpty(root))
                return "controls.xml";
            return Path.Combine(Path.Combine(root, "save"), "controls.xml");
        }

        // Vita-safe, zero-reflection, per-layout controls.xml persistence under
        // Application.persistentDataPath/save/controls.xml.
        public static string GetVitaControlsXmlPath()
        {
            if (!string.IsNullOrEmpty(s_ControlsPathOverride))
                return s_ControlsPathOverride;
            return GetUnityControlsXmlPath();
        }

        static void SafeLogWarning(string msg)
        {
            try { Debug.LogWarning(msg); } catch { }
        }

        public static void LogBindingApplyFailure(int categoryId, int layoutId, int failedCount, bool isRollback)
        {
            if (failedCount <= 0) return;
            SafeLogWarning("SIGNALIS_VITA: " + (isRollback ? "rollback" : "default-swap") +
                " CreateElementMap failed for " + failedCount + " binding(s) on cat=" + categoryId + " layout=" + layoutId);
        }

        // Resolves controls.xml or recovers an orphaned controls.xml.bak left behind if an atomic
        // replace was interrupted after moving controls.xml -> controls.xml.bak.
        // Returns: 0 = neither exists (fresh), 1 = valid parsed maps loaded, -1 = existing file/bak failed read/parse.
        static int LoadExistingOrRecoverBak(
            string path, out System.Collections.Generic.Dictionary<long, VitaMapRecord> parsed)
        {
            parsed = null;
            string bakPath = path + ".bak";
            if (File.Exists(path))
            {
                string raw = File.ReadAllText(path);
                if (!TryParseVitaControlsFile(raw, out parsed))
                    return -1;
                return 1;
            }
            if (File.Exists(bakPath))
            {
                string raw = File.ReadAllText(bakPath);
                if (!TryParseVitaControlsFile(raw, out parsed))
                    return -1;
                // Recover orphaned valid backup back into controls.xml cleanly.
                try { File.Move(bakPath, path); } catch { }
                return 1;
            }
            return 0;
        }

        public static void BeginVitaControlsSave()
        {
            s_SaveAborted = false;
            s_LastSaveSucceeded = false;
            s_PendingSaveMaps = null;
            if (!VitaRuntime.IsVita()) return;
            try
            {
                string path = GetVitaControlsXmlPath();
                System.Collections.Generic.Dictionary<long, VitaMapRecord> existing;
                int status = LoadExistingOrRecoverBak(path, out existing);
                if (status == 0)
                {
                    s_PendingSaveMaps = new System.Collections.Generic.Dictionary<long, VitaMapRecord>();
                    return;
                }
                if (status < 0)
                {
                    SafeLogWarning("SIGNALIS_VITA: BeginVitaControlsSave aborted: existing controls.xml/.bak failed validation; preserving file until explicit reset.");
                    s_SaveAborted = true;
                    s_PendingSaveMaps = null;
                    return;
                }
                s_PendingSaveMaps = existing;
            }
            catch (Exception ex)
            {
                SafeLogWarning("SIGNALIS_VITA: BeginVitaControlsSave aborted on read error (preserving existing controls.xml/.bak): " + ex.Message);
                s_SaveAborted = true;
                s_PendingSaveMaps = null;
            }
        }

        public static void StageVitaMapBindings(
            int categoryId, int layoutId,
            int[] actionIds, int[] poles, int[] elemIds,
            int[] elemTypes, int[] axisRanges, int[] inverts)
        {
            if (!VitaRuntime.IsVita() || s_SaveAborted) return;
            if (categoryId < 0 || layoutId < 0) return;
            if (actionIds == null || poles == null || elemIds == null ||
                elemTypes == null || axisRanges == null || inverts == null)
                return;
            int n = actionIds.Length;
            if (n <= 0 || poles.Length != n || elemIds.Length != n ||
                elemTypes.Length != n || axisRanges.Length != n || inverts.Length != n)
                return;

            if (s_PendingSaveMaps == null)
            {
                BeginVitaControlsSave();
                if (s_SaveAborted || s_PendingSaveMaps == null) return;
            }

            var rec = new VitaMapRecord
            {
                CategoryId = categoryId,
                LayoutId = layoutId,
                ActionIds = (int[])actionIds.Clone(),
                Poles = (int[])poles.Clone(),
                ElemIds = (int[])elemIds.Clone(),
                ElemTypes = (int[])elemTypes.Clone(),
                AxisRanges = (int[])axisRanges.Clone(),
                Inverts = (int[])inverts.Clone(),
            };
            s_PendingSaveMaps[MakeMapKey(categoryId, layoutId)] = rec;
        }

        static void AtomicReplaceFile(string tmpPath, string targetPath)
        {
            string bakPath = targetPath + ".bak";
            if (!File.Exists(targetPath))
            {
                File.Move(tmpPath, targetPath);
                try { if (File.Exists(bakPath)) File.Delete(bakPath); } catch { }
                return;
            }
            try
            {
                File.Replace(tmpPath, targetPath, bakPath, true);
                try { if (File.Exists(bakPath)) File.Delete(bakPath); } catch { }
                return;
            }
            catch (PlatformNotSupportedException) { }
            catch (NotSupportedException) { }

            // Safe backup swap fallback for filesystems without File.Replace.
            if (File.Exists(bakPath)) File.Delete(bakPath);
            File.Move(targetPath, bakPath);
            try
            {
                File.Move(tmpPath, targetPath);
                try { if (File.Exists(bakPath)) File.Delete(bakPath); } catch { }
            }
            catch
            {
                try
                {
                    if (!File.Exists(targetPath) && File.Exists(bakPath))
                        File.Move(bakPath, targetPath);
                }
                catch { }
                throw;
            }
        }

        public static void CommitVitaControlsSave()
        {
            s_LastSaveSucceeded = false;
            if (!VitaRuntime.IsVita()) return;
            bool aborted = s_SaveAborted;
            var pending = s_PendingSaveMaps;
            s_SaveAborted = false;
            s_PendingSaveMaps = null;
            if (aborted || pending == null || pending.Count == 0) return;

            string path = GetVitaControlsXmlPath();
            string tmpPath = path + ".tmp";
            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                var keys = new System.Collections.Generic.List<long>(pending.Keys);
                keys.Sort();
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                var sb = new System.Text.StringBuilder();
                sb.Append("<VitaControls version=\"1\">\n");
                int writtenMaps = 0;
                for (int m = 0; m < keys.Count; m++)
                {
                    VitaMapRecord rec = pending[keys[m]];
                    if (rec == null || rec.ActionIds == null || rec.ActionIds.Length == 0) continue;
                    sb.Append("<Map categoryId=\"");
                    sb.Append(rec.CategoryId.ToString(inv));
                    sb.Append("\" layoutId=\"");
                    sb.Append(rec.LayoutId.ToString(inv));
                    sb.Append("\">\n");
                    for (int i = 0; i < rec.ActionIds.Length; i++)
                    {
                        sb.Append("<Bind action=\"");
                        sb.Append(rec.ActionIds[i].ToString(inv));
                        sb.Append("\" pole=\"");
                        sb.Append(rec.Poles[i].ToString(inv));
                        sb.Append("\" elem=\"");
                        sb.Append(rec.ElemIds[i].ToString(inv));
                        sb.Append("\" type=\"");
                        sb.Append(rec.ElemTypes[i].ToString(inv));
                        sb.Append("\" range=\"");
                        sb.Append(rec.AxisRanges[i].ToString(inv));
                        sb.Append("\" invert=\"");
                        sb.Append((rec.Inverts[i] != 0 ? 1 : 0).ToString(inv));
                        sb.Append("\" />\n");
                    }
                    sb.Append("</Map>\n");
                    writtenMaps++;
                }
                sb.Append("</VitaControls>\n");
                if (writtenMaps == 0) return;

                File.WriteAllText(tmpPath, sb.ToString());
                System.Collections.Generic.Dictionary<long, VitaMapRecord> verified;
                if (!TryParseVitaControlsFile(File.ReadAllText(tmpPath), out verified) ||
                    verified == null || verified.Count != writtenMaps)
                {
                    SafeLogWarning("SIGNALIS_VITA: CommitVitaControlsSave temp validation failed; aborting replace.");
                    return;
                }
                AtomicReplaceFile(tmpPath, path);
                s_LastSaveSucceeded = true;
            }
            catch (Exception ex)
            {
                SafeLogWarning("SIGNALIS_VITA: CommitVitaControlsSave error: " + ex.Message);
            }
            finally
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            }
        }

        public static bool TryLoadVitaMapBindings(
            int categoryId, int layoutId,
            out int[] actionIds, out int[] poles, out int[] elemIds,
            out int[] elemTypes, out int[] axisRanges, out int[] inverts)
        {
            actionIds = null;
            poles = null;
            elemIds = null;
            elemTypes = null;
            axisRanges = null;
            inverts = null;
            if (!VitaRuntime.IsVita() || categoryId < 0 || layoutId < 0)
                return false;
            try
            {
                string path = GetVitaControlsXmlPath();
                System.Collections.Generic.Dictionary<long, VitaMapRecord> maps;
                if (LoadExistingOrRecoverBak(path, out maps) != 1 || maps == null)
                    return false;
                VitaMapRecord rec;
                if (!maps.TryGetValue(MakeMapKey(categoryId, layoutId), out rec) ||
                    rec == null || rec.ActionIds == null || rec.ActionIds.Length == 0)
                    return false;
                actionIds = rec.ActionIds;
                poles = rec.Poles;
                elemIds = rec.ElemIds;
                elemTypes = rec.ElemTypes;
                axisRanges = rec.AxisRanges;
                inverts = rec.Inverts;
                return true;
            }
            catch (Exception ex)
            {
                SafeLogWarning("SIGNALIS_VITA: TryLoadVitaMapBindings error: " + ex.Message);
                return false;
            }
        }

        public static void DeleteVitaControlsXml()
        {
            s_SaveAborted = false;
            s_LastSaveSucceeded = false;
            s_PendingSaveMaps = null;
            if (!VitaRuntime.IsVita()) return;
            try
            {
                string path = GetVitaControlsXmlPath();
                if (File.Exists(path))
                    File.Delete(path);
                string tmpPath = path + ".tmp";
                if (File.Exists(tmpPath))
                    File.Delete(tmpPath);
                string bakPath = path + ".bak";
                if (File.Exists(bakPath))
                    File.Delete(bakPath);
            }
            catch { }
        }

        // Steps Rear Touch Deadzone cleanly on Left/Right slider input with real-time repeat throttling.
        public static bool StepRearDeadzone(float direction)
        {
            if (!VitaRuntime.IsVita() || direction == 0f) return false;
            float now = Time.unscaledTime;
            if (now >= s_LastDeadzoneStepTime && (now - s_LastDeadzoneStepTime) < 0.18f)
                return false;
            s_LastDeadzoneStepTime = now;
            int cur = VitaRuntime.GetRearDeadzoneStep();
            int next = cur + (direction > 0f ? 1 : -1);
            if (next < 0) next = 0;
            if (next >= VitaRuntime.RearDeadzoneStepCount) next = VitaRuntime.RearDeadzoneStepCount - 1;
            if (next == cur) return false;
            VitaRuntime.SetRearDeadzoneStep(next, false);
            return true;
        }

        public static float GetRearDeadzoneSliderNorm()
        {
            return VitaRuntime.StepToSliderNormalized(VitaRuntime.GetRearDeadzoneStep());
        }

        public static string GetRearDeadzoneLabel()
        {
            return VitaRuntime.FormatRearDeadzoneStep(VitaRuntime.GetRearDeadzoneStep());
        }

        public static void RevertUnsavedControls()
        {
            if (!VitaRuntime.IsVita()) return;
            SyncScalingFromSettings();
            VitaRuntime.ReloadRearDeadzoneFromPrefs();
        }

        public static void OpenVitaRebindMenu(Transform menuOptionsTr)
        {
            if (!VitaRuntime.IsVita() || menuOptionsTr == null) return;
            try
            {
                Transform bindsTr = FindChild(menuOptionsTr, "Binds");
                Transform controlsTr = FindChild(menuOptionsTr, "Controls");
                if (bindsTr == null)
                {
                    Debug.LogWarning("SIGNALIS_VITA: MenuOptions/Binds missing");
                    return;
                }
                s_RebindMenuOptionsTr = menuOptionsTr;
                s_RebindReturnControlsTr = controlsTr;
                s_RebindPanel = bindsTr.gameObject;
                if (controlsTr != null)
                    controlsTr.gameObject.SetActive(false);
                bindsTr.gameObject.SetActive(true);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("SIGNALIS_VITA: OpenVitaRebindMenu error: " + ex.Message);
            }
        }

        // The popup is a sibling of the six tabs and has no Back target.
        // Leave the active tab unchanged while the popup owns navigation.
        public static bool RebindOwnsTabs(Component tabs)
        {
            return s_RebindPanel != null && tabs.transform == s_RebindMenuOptionsTr &&
                s_RebindPanel.activeInHierarchy;
        }

        public static void BackFromRebind()
        {
            if (VitaRuntime.RebindConsumedInput() || s_RebindPanel == null || StartHeld()) return;
            s_RebindBackFrame = Time.frameCount;
            s_RebindPanel.SetActive(false); // OnDisable restores Controls.
        }

        static bool StartHeld()
        {
            return UnityEngine.Input.GetKey((UnityEngine.KeyCode)357);
        }

        // PauseMenu handles button release independently of the UI map.
        // START belongs to the popup until released, even after mapper cleanup.
        public static bool FilterRebindPause(bool released)
        {
            return released && (s_RebindPanel == null || !s_RebindPanel.activeInHierarchy) &&
                s_RebindBackFrame != Time.frameCount;
        }

        public static bool BlockRebindNavigation()
        {
            return s_RebindBackFrame == Time.frameCount || VitaRuntime.RebindConsumedInput();
        }

        public static GameObject RebindDefaults(Component menu)
        {
            if (menu == null) return null;
            Transform defaults = FindChild(menu.transform, "Defaults");
            return defaults != null ? defaults.gameObject : null;
        }

        public static void RestoreRebindRowScale(Transform row)
        {
            if (VitaRuntime.IsVita()) row.localScale = new Vector3(1f, 1f, 1f);
        }

        public static string FormatRebindPrompt(string localized)
        {
            return VitaRuntime.IsVita() ? "<color=#FFFFFF>Press a button   (START cancels)</color>" : localized;
        }

        public static string RebindActionKey(string key)
        {
            // These two Rewired descriptions are display values, not string IDs.
            if (!VitaRuntime.IsVita()) return key;
            if (key == "Ready Weapon") return "Help Ready";
            if (key == "Fire Weapon") return "Help Fire";
            return key;
        }

        public static string RebindHelpKey(string key)
        {
            switch (key)
            {
                case "Tune Radio": return "Help Tune";
                case "Interact": return "Help Interact";
                case "Inventory": return "Help Inventory";
                case "Map": return "Help Map";
                case "Run": return "Help Run";
                case "Reload": return "Help Reload";
                default: return null;
            }
        }

        public static void OnRebindMenuOpened(Component rebindMenu)
        {
            if (!VitaRuntime.IsVita() || rebindMenu == null) return;
            VitaRuntime.SetRebindMenuOpen(true);
            VitaRuntime.SetRebindListening(false);
            try
            {
                Transform root = rebindMenu.transform;
                // The black assignment label relies on an orange glitch sprite
                // that is absent in the merged Vita UI. Keep the normal show /
                // hide lifecycle and put a high-contrast prompt below the rows.
                Transform overlay = FindChild(root, "PollingOverlay");
                if (overlay != null)
                {
                    Transform backdrop = FindChild(overlay, "PollingOverlay (1)");
                    if (backdrop != null) backdrop.gameObject.SetActive(false);
                    Transform label = FindChild(overlay, "Label");
                    if (label != null)
                    {
                        label.localPosition = new Vector3(0f, -11.7f, 0.1f);
                        RectTransform rect = label as RectTransform;
                        if (rect != null) rect.sizeDelta = new Vector2(32f, 1.8f);
                    }
                }
                Transform topBtns = FindChild(root, "Top Buttons");
                if (topBtns != null)
                {
                    Transform kb = FindChild(topBtns, "KB");
                    Transform cycle = FindChild(topBtns, "CyclePad");
                    Transform iconStyle = FindChild(topBtns, "IconStyleToggle");
                    if (kb != null) kb.gameObject.SetActive(false);
                    if (cycle != null) cycle.gameObject.SetActive(false);
                    if (iconStyle != null) iconStyle.gameObject.SetActive(false);
                }
            }
            catch { }
        }

        public static void OnRebindMenuClosed(Component rebindMenu)
        {
            if (!VitaRuntime.IsVita()) return;
            VitaRuntime.SetRebindListening(false);
            VitaRuntime.SetRebindMenuOpen(false);
            try
            {
                if (s_RebindReturnControlsTr != null && s_RebindMenuOptionsTr != null &&
                    s_RebindMenuOptionsTr.gameObject.activeInHierarchy)
                {
                    s_RebindReturnControlsTr.gameObject.SetActive(true);
                }
            }
            catch { }
            s_RebindReturnControlsTr = null;
            s_RebindMenuOptionsTr = null;
            s_RebindPanel = null;
        }

        public static bool IsVitaRebindCancelInput(int controllerType, int keyboardKey, string elementName)
        {
            if (!VitaRuntime.IsVita()) return false;
            // START wins even if Rewired enumerates another button first.
            if (StartHeld()) return true;
            // Keyboard Escape (27) cancels on any platform; on Vita, Start/Options cancels controller listening.
            if (controllerType == 0 && keyboardKey == 27) return true;
            if (controllerType == 2 && !string.IsNullOrEmpty(elementName))
            {
                string low = elementName.Trim().ToLowerInvariant();
                if (low == "start" || low == "options" || low == "center 2")
                    return true;
            }
            return false;
        }

        // Readable PS Vita button/touch-zone labels for RebindMenu rows and custom bindings.
        public static string FormatVitaElementLabel(string elementName)
        {
            if (!VitaRuntime.IsVita() || string.IsNullOrEmpty(elementName)) return elementName;
            switch (elementName.Trim().ToLowerInvariant())
            {
                case "left shoulder":
                case "left bumper":
                case "l1 button":
                case "l1":
                    return "L";
                case "right shoulder":
                case "right bumper":
                case "r1 button":
                case "r1":
                    return "R";
                case "left trigger":
                case "l2 button":
                case "l2":
                    return "Rear L";
                case "right trigger":
                case "r2 button":
                case "r2":
                    return "Rear R";
                case "left stick button":
                case "l3 button":
                case "l3":
                    return "Touch L";
                case "right stick button":
                case "r3 button":
                case "r3":
                    return "Touch R";
                default:
                    return elementName;
            }
        }

        static int NormalizeFitMode(int value)
        {
            return (value >= 0 && value <= 2) ? value : DefaultVitaFitMode;
        }

        internal static int ActiveRenderMode
        {
            get { return s_ActiveRenderMode; }
        }

        internal static int GetLiveFitMode()
        {
            EnsureScalingLookups();
            try
            {
                if (s_ScalingTypeField != null)
                    return NormalizeFitMode((int)s_ScalingTypeField.GetValue(null));
            }
            catch { }
            return DefaultVitaFitMode;
        }

        static string FormatRenderModeLabel(int mode)
        {
            return mode == VitaRuntime.NativeRenderMode ? "960x544 (Native)" : "640x360";
        }

        static string FormatRenderModeHint(int mode)
        {
            return mode == VitaRuntime.NativeRenderMode
                ? "960x544 native 1:1 3D + crisp native UI"
                : "640x360 with Sharp-Bilinear per Fitting";
        }

        static string FormatFpsCapLabel(int fpsCap)
        {
            return fpsCap == 1 ? "30 FPS" : "60 FPS";
        }

        static string FormatFpsCapHint(int fpsCap)
        {
            return fpsCap == 1
                ? "30 FPS hardware V-Sync cap (stable pacing)"
                : "60 FPS hardware V-Sync (unlocked up to 60)";
        }

        // OptionsHintBox uses the original interaction name on focus and language changes.
        public static string FormatGraphicsHint(string key, string localized)
        {
            if (!VitaRuntime.IsVita()) return localized;
            switch (key)
            {
                case "OptionsHint ScaleControllerInter": return FormatRenderModeHint(s_ActiveRenderMode);
                case "OptionsHint FogControllerInter": return FormatFpsCapHint(VitaRuntime.ActiveFpsCap);
                case "OptionsHint ReflexControllerInter": return FogQualityHint;
                case "OptionsHint KBLayoutControllerInter": return "Customize gamepad controls.";
                default: return localized;
            }
        }

        static void ApplyScalingType(int fitMode)
        {
            EnsureScalingLookups();
            int clamped = NormalizeFitMode(fitMode);
            s_ActiveFitMode = clamped;
            try
            {
                if (s_ScalingTypeField != null)
                    s_ScalingTypeField.SetValue(null, clamped);
                if (s_ScalingScaleModeField != null)
                    s_ScalingScaleModeField.SetValue(null, 0);
                if (s_CurrentResolutionField != null)
                {
                    Vector2 cur = (Vector2)s_CurrentResolutionField.GetValue(null);
                    if ((cur.x <= 0f || cur.y <= 0f) && Screen.width > 0 && Screen.height > 0)
                        s_CurrentResolutionField.SetValue(null, new Vector2((float)Screen.width, (float)Screen.height));
                }
            }
            catch { }
            VitaRuntime.SetDisplayModes(s_ActiveFitMode, s_ActiveRenderMode);
        }

        static void ApplyRenderMode(int renderMode)
        {
            EnsureScalingLookups();
            int clamped = VitaRuntime.NormalizeRenderMode(renderMode);
            s_ActiveRenderMode = clamped;
            try
            {
                // Keep ScalingManager.scaleMode = 0 so ScalePPCamera always uses 1x (640x360) for Pixel Perfect.
                if (s_ScalingScaleModeField != null)
                    s_ScalingScaleModeField.SetValue(null, 0);
            }
            catch { }
            VitaRuntime.SetDisplayModes(s_ActiveFitMode, s_ActiveRenderMode);
        }

        // Applies SettingsFile.fit (default 1 = Letterboxed), SettingsFile.scale (default 0 = 640x360),
        // and persisted Vita FPS cap (PlayerPrefs "VitaFpsCap": 0 = 60 FPS, 1 = 30 FPS) to ScalingManager
        // and VitaRuntime's display mode state (also reverts unapplied live previews in OnDisable).
        public static void SyncScalingFromSettings()
        {
            if (!VitaRuntime.IsVita()) return;
            EnsureScalingLookups();
            int fit = DefaultVitaFitMode;
            int renderMode = DefaultVitaRenderMode;
            try
            {
                if (s_SettingsFileFitField != null)
                    fit = NormalizeFitMode((int)s_SettingsFileFitField.GetValue(null));
            }
            catch { fit = DefaultVitaFitMode; }
            try
            {
                if (s_SettingsFileScaleField != null)
                    renderMode = VitaRuntime.NormalizeRenderMode((int)s_SettingsFileScaleField.GetValue(null));
            }
            catch { renderMode = DefaultVitaRenderMode; }
            ApplyScalingType(fit);
            ApplyRenderMode(renderMode);
            VitaRuntime.RevertFpsCapToSaved();
            VitaRuntime.RevertFogQualityToSaved();
        }

        // Vita postfix for ScalePPCamera::Update(): applies Sharp-Bilinear / Point filtering on MainScreen.
        public static void ApplyScalePPCameraPost(Component scalePP)
        {
            if (!VitaRuntime.IsVita() || scalePP == null) return;
            EnsureScalePPLookups(scalePP.GetType());
            try
            {
                Transform screenTr = s_ScalePPScreenField != null
                    ? (s_ScalePPScreenField.GetValue(scalePP) as Transform)
                    : null;
                RenderTexture mainTex = s_ScalePPTexField != null
                    ? (s_ScalePPTexField.GetValue(scalePP) as RenderTexture)
                    : null;
                VitaRuntime.ApplyRenderCamPresentation(scalePP, screenTr, mainTex);
            }
            catch { }
        }

        // Vita postfix for SettingsFile::LoadSettings(): applies saved fit preference to ScalingManager
        // and enforces Vita's low-spec graphics policy (film grain, fog, mirrors, veil, decal lasers off)
        // so loaded/migrated settings.ini values cannot re-enable hidden PC graphics options.
        public static void OnSettingsLoaded()
        {
            if (!VitaRuntime.IsVita()) return;
            SyncScalingFromSettings();
            VitaRuntime.ApplyLowSpecGameToggles();
        }

        static object CreateVitaResolution(Type resType, int width, int height, int refreshRate)
        {
            if (resType == null) return null;
            object boxed = Activator.CreateInstance(resType);
            FieldInfo fw = resType.GetField("m_Width", AnyInstance);
            FieldInfo fh = resType.GetField("m_Height", AnyInstance);
            FieldInfo fr = resType.GetField("m_RefreshRate", AnyInstance);
            if (fw != null) fw.SetValue(boxed, width);
            else { PropertyInfo pw = resType.GetProperty("width", AnyInstance); if (pw != null && pw.CanWrite) pw.SetValue(boxed, width, null); }
            if (fh != null) fh.SetValue(boxed, height);
            else { PropertyInfo ph = resType.GetProperty("height", AnyInstance); if (ph != null && ph.CanWrite) ph.SetValue(boxed, height, null); }
            if (fr != null) fr.SetValue(boxed, refreshRate);
            else { PropertyInfo pr = resType.GetProperty("refreshRate", AnyInstance); if (pr != null && pr.CanWrite) pr.SetValue(boxed, refreshRate, null); }
            return boxed;
        }

        // Ensures OptionsMenu.resolutions contains at least Vita's native 960x544 display mode and
        // clamps OptionsMenu.selectedRes into [0, Count - 1] so Load(), Defaults(), UpdateResBox(),
        // and SaveChanges() never throw ArgumentOutOfRangeException when Screen.resolutions is empty.
        public static void EnsureVitaResolutions(Component optionsMenu)
        {
            if (!VitaRuntime.IsVita() || optionsMenu == null) return;

            EnsureOptionsLookups(optionsMenu.GetType());

            try
            {
                if (s_OptResolutionsField == null) return;
                Type listType = s_OptResolutionsField.FieldType;
                IList resList = s_OptResolutionsField.GetValue(optionsMenu) as IList;
                if (resList == null && listType != null && !listType.IsInterface && !listType.IsAbstract)
                {
                    resList = Activator.CreateInstance(listType) as IList;
                    if (resList != null)
                        s_OptResolutionsField.SetValue(optionsMenu, resList);
                }
                if (resList == null) return;
                if (resList.Count == 0 && listType != null && listType.IsGenericType)
                {
                    Type[] args = listType.GetGenericArguments();
                    if (args != null && args.Length == 1)
                    {
                        int w = Screen.width >= 640 ? Screen.width : 960;
                        int h = Screen.height >= 360 ? Screen.height : 544;
                        object entry = CreateVitaResolution(args[0], w, h, 60);
                        if (entry != null) resList.Add(entry);
                    }
                }
                if (s_OptSelectedResField != null && resList.Count > 0)
                {
                    int idx = (int)s_OptSelectedResField.GetValue(optionsMenu);
                    if (idx < 0 || idx >= resList.Count)
                        s_OptSelectedResField.SetValue(optionsMenu, 0);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("SIGNALIS_VITA: EnsureVitaResolutions error: " + ex.Message);
            }
        }

        static void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            if (!VitaRuntime.IsVita()) return;
            ApplyConsolePlatformSettings();
        }

        // Enables SIGNALIS's built-in Console Mode + PS4 platform settings and disables rumble.
        // Called both on BeforeSceneLoad/sceneLoaded and from PlayerState::Awake()/Reset().
        public static void ApplyConsolePlatformSettings()
        {
            if (!VitaRuntime.IsVita()) return;

            EnsurePlatformLookups();

            try
            {
                if (s_RumbleVibrationModField != null)
                    s_RumbleVibrationModField.SetValue(null, 0f);
            }
            catch { }

            try
            {
                if (s_ControllerTypeField != null)
                {
                    object ps4Ctrl = s_ControllerTypeField.FieldType.IsEnum
                        ? Enum.ToObject(s_ControllerTypeField.FieldType, 1)
                        : (object)1;
                    s_ControllerTypeField.SetValue(null, ps4Ctrl);
                }
            }
            catch { }

            try
            {
                object settings = s_PlayerStateSettingsField != null
                    ? s_PlayerStateSettingsField.GetValue(null)
                    : null;
                if (settings != null)
                {
                    ApplyToElsterSettings(settings);
                }
                else if (s_ElsterSettingsType != null)
                {
                    UnityEngine.Object[] all = Resources.FindObjectsOfTypeAll(s_ElsterSettingsType);
                    if (all != null)
                    {
                        for (int i = 0; i < all.Length; i++)
                        {
                            if (all[i] != null)
                                ApplyToElsterSettings(all[i]);
                        }
                    }
                }
            }
            catch { }
        }

        static void ApplyToElsterSettings(object settings)
        {
            if (settings == null) return;
            if (s_ConsoleModeField != null)
                s_ConsoleModeField.SetValue(settings, true);
            if (s_DebugPlatformField != null)
            {
                object ps4Plat = s_DebugPlatformField.FieldType.IsEnum
                    ? Enum.ToObject(s_DebugPlatformField.FieldType, 1) // ElsterSettings.testPlatt.ps4
                    : (object)1;
                s_DebugPlatformField.SetValue(settings, ps4Plat);
            }
        }

        // Vita replacement for OptionsMenu::ApplySettings(): skips Screen.SetResolution(),
        // QualitySettings.set_vSyncCount(), and KeepSettingsTimer bailout popup, applying
        // controller layout, inventory size, and saving settings directly.
        public static void ApplyVitaOptions(Component optionsMenu)
        {
            if (!VitaRuntime.IsVita() || optionsMenu == null) return;

            EnsureOptionsLookups(optionsMenu.GetType());

            try
            {
                if (s_OptSafetyPeriodField != null)
                {
                    object sp = s_OptSafetyPeriodField.GetValue(optionsMenu);
                    if (sp is bool && (bool)sp) return;
                }

                bool init = s_OptInitField == null || (bool)s_OptInitField.GetValue(optionsMenu);
                if (init && s_OptCLayoutField != null && s_LayoutSwitcherSwitchCMethod != null)
                {
                    int cLayout = (int)s_OptCLayoutField.GetValue(optionsMenu);
                    bool shouldSwitch = true;
                    if (s_LayoutSwitcherCField != null)
                    {
                        int currentC = (int)s_LayoutSwitcherCField.GetValue(null);
                        shouldSwitch = (currentC != cLayout);
                    }
                    if (shouldSwitch)
                        s_LayoutSwitcherSwitchCMethod.Invoke(null, new object[] { cLayout });
                }

                if (s_OptSetInvSizeMethod != null)
                    s_OptSetInvSizeMethod.Invoke(optionsMenu, null);

                if (s_OptFitModeField != null)
                {
                    int fitMode = NormalizeFitMode((int)s_OptFitModeField.GetValue(optionsMenu));
                    s_OptFitModeField.SetValue(optionsMenu, fitMode);
                    ApplyScalingType(fitMode);
                }

                if (s_OptScaleField != null)
                {
                    int renderMode = VitaRuntime.NormalizeRenderMode((int)s_OptScaleField.GetValue(optionsMenu));
                    s_OptScaleField.SetValue(optionsMenu, renderMode);
                    ApplyRenderMode(renderMode);
                }
                else
                {
                    VitaRuntime.NotifyDisplayModeChanged();
                }

                // Persist and enforce hardware V-Sync FPS cap via PlayerPrefs("VitaFpsCap").
                if (!VitaRuntime.IsFpsCapLoaded)
                    VitaRuntime.LoadAndApplyFpsCap();
                VitaRuntime.SaveAndApplyFpsCap(VitaRuntime.ActiveFpsCap);
                VitaRuntime.SaveAndApplyFogQuality(VitaRuntime.ActiveFogQuality);
                RefreshVitaGraphicsLabels(optionsMenu);

                // Ensure a valid 960x544 resolution entry + clamped selectedRes and enforce low-spec toggles
                // (including DebugButton.grain = false) before SaveChanges() writes SettingsFile.
                EnsureVitaResolutions(optionsMenu);
                VitaRuntime.ApplyLowSpecGameToggles();
                VitaRuntime.SetRearDeadzoneStep(VitaRuntime.GetRearDeadzoneStep(), true);

                if (s_OptSaveChangesMethod != null)
                    s_OptSaveChangesMethod.Invoke(optionsMenu, null);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("SIGNALIS_VITA: ApplyVitaOptions error: " + ex.Message);
            }
        }

        // Vita postfix for OptionsMenu::Defaults() before ApplySettings(): restores Vita's Fit=1,
        // 3D Resolution=0 (640x360), FPS Cap=0 (60 FPS), Fog Quality=Low and Rear Touch Deadzone=15% defaults,
        // keeps low-spec toggles disabled, and refreshes labels.
        public static void ApplyVitaDefaults(Component optionsMenu)
        {
            if (!VitaRuntime.IsVita() || optionsMenu == null) return;

            EnsureOptionsLookups(optionsMenu.GetType());

            try
            {
                if (s_OptFitModeField != null)
                    s_OptFitModeField.SetValue(optionsMenu, DefaultVitaFitMode);
                if (s_OptScaleField != null)
                    s_OptScaleField.SetValue(optionsMenu, DefaultVitaRenderMode);
                ApplyScalingType(DefaultVitaFitMode);
                ApplyRenderMode(DefaultVitaRenderMode);
                VitaRuntime.ApplyFpsCap(DefaultVitaFpsCap);
                VitaRuntime.ApplyFogQuality(VitaRuntime.DefaultFogQuality);
                VitaRuntime.ResetRearDeadzoneDefault(true);
                VitaRuntime.ApplyLowSpecGameToggles();
                UpdateVitaScale(optionsMenu);
                RefreshVitaGraphicsLabels(optionsMenu);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("SIGNALIS_VITA: ApplyVitaDefaults error: " + ex.Message);
            }
        }

        // Vita pre-ApplySettings hook for OptionsMenu::Load(): restores saved Vita fitMode and 3D Resolution
        // BEFORE ApplySettings()->SaveChanges() runs, preventing Load()'s desktop resolution width >= scale*640
        // guard from clamping saved scale=2 back to 0 and overwriting settings.ini on disk.
        public static void OnOptionsLoaded(Component optionsMenu)
        {
            if (!VitaRuntime.IsVita() || optionsMenu == null) return;

            EnsureOptionsLookups(optionsMenu.GetType());

            try
            {
                int fit = DefaultVitaFitMode;
                if (s_SettingsFileFitField != null)
                    fit = NormalizeFitMode((int)s_SettingsFileFitField.GetValue(null));
                if (s_OptFitModeField != null)
                    s_OptFitModeField.SetValue(optionsMenu, fit);

                int renderMode = DefaultVitaRenderMode;
                if (s_SettingsFileScaleField != null)
                    renderMode = VitaRuntime.NormalizeRenderMode((int)s_SettingsFileScaleField.GetValue(null));
                if (s_OptScaleField != null)
                    s_OptScaleField.SetValue(optionsMenu, renderMode);

                ApplyScalingType(fit);
                ApplyRenderMode(renderMode);
                VitaRuntime.LoadAndApplyFpsCap();
                VitaRuntime.LoadAndApplyFogQuality();
                UpdateVitaScale(optionsMenu);
                RefreshVitaGraphicsLabels(optionsMenu);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("SIGNALIS_VITA: OnOptionsLoaded error: " + ex.Message);
            }
        }

        // Vita replacement for OptionsMenu::ToggleFog(): toggles the repurposed Row 2 "FPS Cap"
        // between 60 FPS (vSyncCount=1) and 30 FPS (vSyncCount=2) with live preview, without touching Fog.
        public static void ToggleVitaFpsCap(Component optionsMenu)
        {
            if (!VitaRuntime.IsVita() || optionsMenu == null) return;

            EnsureOptionsLookups(optionsMenu.GetType());

            try
            {
                if (!VitaRuntime.IsFpsCapLoaded)
                    VitaRuntime.LoadAndApplyFpsCap();
                int next = VitaRuntime.ActiveFpsCap == 0 ? 1 : 0;
                VitaRuntime.ApplyFpsCap(next);
                RefreshGraphicsPreview(optionsMenu, FormatFpsCapHint(next));
            }
            catch (Exception ex)
            {
                Debug.LogWarning("SIGNALIS_VITA: ToggleVitaFpsCap error: " + ex.Message);
            }
        }

        static int FogQualityIndex
        {
            get { return Array.IndexOf(FogQualityLayers, VitaRuntime.ActiveFogQuality); }
        }

        // Graphics/Reflections previews the lightweight height fog. Only Apply persists it.
        public static void CycleVitaFogQuality(Component optionsMenu, int delta)
        {
            if (!VitaRuntime.IsVita() || optionsMenu == null) return;
            EnsureOptionsLookups(optionsMenu.GetType());
            try
            {
                int count = FogQualityLayers.Length;
                int next = (FogQualityIndex + count + delta % count) % count;
                VitaRuntime.ApplyFogQuality(FogQualityLayers[next]);
                RefreshGraphicsPreview(optionsMenu, FogQualityHint);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("SIGNALIS_VITA: CycleVitaFogQuality error: " + ex.Message);
            }
        }

        static void RefreshGraphicsPreview(Component optionsMenu, string hint)
        {
            if (s_OptUnsavedChangesField != null)
                s_OptUnsavedChangesField.SetValue(optionsMenu, true);
            if (s_OptRefreshLabelsMethod != null)
                s_OptRefreshLabelsMethod.Invoke(optionsMenu, null);
            RefreshVitaGraphicsLabels(optionsMenu);
            if (s_OptHintTextField != null)
                TrySetTmpText(s_OptHintTextField.GetValue(optionsMenu), hint);
            if (s_OptPlaySfxMethod != null)
                s_OptPlaySfxMethod.Invoke(optionsMenu, null);
        }

        // The stock refresh writes ON/OFF to both repurposed value fields.
        public static void RefreshVitaGraphicsLabels(Component optionsMenu)
        {
            if (!VitaRuntime.IsVita() || optionsMenu == null) return;

            EnsureOptionsLookups(optionsMenu.GetType());

            try
            {
                if (!VitaRuntime.IsFpsCapLoaded)
                    VitaRuntime.LoadAndApplyFpsCap();
                if (s_OptFogTextField != null)
                    TrySetTmpText(s_OptFogTextField.GetValue(optionsMenu), FormatFpsCapLabel(VitaRuntime.ActiveFpsCap));
                if (s_OptMirrorTextField != null)
                    TrySetTmpText(s_OptMirrorTextField.GetValue(optionsMenu), FogQualityLabels[FogQualityIndex]);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("SIGNALIS_VITA: RefreshVitaGraphicsLabels error: " + ex.Message);
            }
        }

        // Vita replacement for OptionsMenu::nextScale() (+1) and lastScale() (-1): cycles the
        // 3D Resolution between 640x360 and Native. Both directions toggle the same pair.
        public static void CycleVitaRenderMode(Component optionsMenu, int delta)
        {
            if (!VitaRuntime.IsVita() || optionsMenu == null) return;

            EnsureOptionsLookups(optionsMenu.GetType());

            try
            {
                int cur = s_OptScaleField != null
                    ? VitaRuntime.NormalizeRenderMode((int)s_OptScaleField.GetValue(optionsMenu))
                    : s_ActiveRenderMode;
                int next = (delta & 1) == 0 ? cur :
                    (cur == DefaultVitaRenderMode ? VitaRuntime.NativeRenderMode : DefaultVitaRenderMode);

                if (s_OptScaleField != null)
                    s_OptScaleField.SetValue(optionsMenu, next);
                if (s_OptUnsavedChangesField != null)
                    s_OptUnsavedChangesField.SetValue(optionsMenu, true);

                ApplyRenderMode(next);
                UpdateVitaScale(optionsMenu);

                if (s_OptHintTextField != null)
                    TrySetTmpText(s_OptHintTextField.GetValue(optionsMenu), FormatRenderModeHint(next));

                if (s_OptPlaySfxMethod != null)
                    s_OptPlaySfxMethod.Invoke(optionsMenu, null);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("SIGNALIS_VITA: CycleVitaRenderMode error: " + ex.Message);
            }
        }

        // Vita replacement for OptionsMenu::UpdateScale(): avoids indexing empty Screen.resolutions
        // on Vita and displays the active 3D Resolution mode in OptionsMenu.scaleText.
        public static void UpdateVitaScale(Component optionsMenu)
        {
            if (!VitaRuntime.IsVita() || optionsMenu == null) return;

            EnsureOptionsLookups(optionsMenu.GetType());

            try
            {
                int mode = s_ActiveRenderMode;
                if (s_OptScaleField != null)
                {
                    int raw = (int)s_OptScaleField.GetValue(optionsMenu);
                    mode = VitaRuntime.NormalizeRenderMode(raw);
                    if (mode != raw)
                        s_OptScaleField.SetValue(optionsMenu, mode);
                }
                if (s_OptScaleTextField != null)
                    TrySetTmpText(s_OptScaleTextField.GetValue(optionsMenu), FormatRenderModeLabel(mode));
                if (s_OptRefreshLabelsMethod != null)
                    s_OptRefreshLabelsMethod.Invoke(optionsMenu, null);
                RefreshVitaGraphicsLabels(optionsMenu);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("SIGNALIS_VITA: UpdateVitaScale error: " + ex.Message);
            }
        }

        public static string PromptBinding(string element, bool keyboard, int action, bool positive)
        {
            if (keyboard || !VitaRuntime.IsVita()) return element;
            // InventoryBase.ScreenSwitcher reads uiUp/uiDown. The hints request
            // Move Vertical (1), a full Left Stick Y axis with no button map.
            switch (action)
            {
                // GetBinding uses positive for Left only on Move Horizontal.
                case 0: return positive ? "DLeft" : "DRight";
                case 11: case 22: return positive ? "DRight" : "DLeft";
                case 1: case 12: return positive ? "DUp" : "DDown";
                case 27: case 28: return "RightStick";
            }

            // Both PlayStation sheets use the short shoulder/trigger keys.
            // Preserve layout-dependent face buttons supplied by Rewired.
            switch ((element ?? "").ToLowerInvariant())
            {
                case "left bumper": case "left shoulder": case "l1 button": return "L1";
                case "right bumper": case "right shoulder": case "r1 button": return "R1";
                case "left trigger": case "l2 button": return "L2";
                case "right trigger": case "r2 button": return "R2";
                case "left stick button": return "L3";
                case "right stick button": return "R3";
                case "back": case "touchpad": return "Select";
                case "d-pad up": return "DUp";
                case "d-pad down": return "DDown";
                case "d-pad left": return "DLeft";
                case "d-pad right": return "DRight";
                case "": break;
                default: return element;
            }

            // The first layout event can precede joystick registration.
            EnsureLayoutSwitcherLookups();
            int layout = s_LayoutSwitcherCField == null ? 0 : (int)s_LayoutSwitcherCField.GetValue(null);
            switch (action)
            {
                case 2: case 3: return layout == 1 ? "X" : layout == 2 ? "B" : "A";
                case 4: return layout == 0 ? "B" : "A";
                case 5: return "L1";
                case 6: case 25: return layout == 1 ? "Y" : "X";
                case 7: return layout == 0 ? "B" : "A";
                case 8: return "Start";
                case 9: return "R1";
                case 10: return "R2";
                case 16: return "R1";
                case 14: return layout == 1 ? "B" : "Y";
                case 17: return "L1";
                case 29: return "L2";
                case 21: return "R3";
                default: return element;
            }
        }

        // Start hides MenuOptions while its sibling OptionsManager stays
        // enabled. The manager's OnDisable alone cannot discard this preview.
        sealed class GraphicsPreview : MonoBehaviour
        {
            public Component manager;

            void OnDisable()
            {
                if (manager == null || !VitaRuntime.IsVita()) return;
                bool fog = VitaRuntime.FogQualityPreview;
                bool fps = VitaRuntime.ActiveFpsCap != VitaRuntime.SavedFpsCap;
                if (!fog && !fps) return;
                if (fog) VitaRuntime.RevertFogQualityToSaved();
                if (fps) VitaRuntime.RevertFpsCapToSaved();
                RefreshVitaGraphicsLabels(manager);
            }
        }

        public static void PatchOptionsMenu(Component optionsMenu)
        {
            if (!VitaRuntime.IsVita() || optionsMenu == null) return;
            EnsureOptionsLookups(optionsMenu.GetType());
            Component nav = s_OptTabControllerField == null ? null :
                s_OptTabControllerField.GetValue(optionsMenu) as Component;
            if (nav == null)
            {
                Debug.LogWarning("SIGNALIS_VITA: OptionsMenu has no tabController");
                return;
            }
            for (int i = PatchedMenus.Count - 1; i >= 0; i--)
            {
                if (PatchedMenus[i] == null) PatchedMenus.RemoveAt(i);
                else if (PatchedMenus[i] == nav)
                {
                    // Closing without Apply reverted the preview while the menu was hidden.
                    RefreshVitaGraphicsLabels(optionsMenu);
                    return;
                }
            }
            EnsureUiLookups();
            Transform root = nav.transform;
            bool rumble = HideAudioRumble(root);
            bool graphics = PatchGraphicsTab(root);
            if (graphics)
            {
                var preview = nav.GetComponent<GraphicsPreview>();
                if (preview == null) preview = nav.gameObject.AddComponent<GraphicsPreview>();
                preview.manager = optionsMenu;
            }
            RefreshVitaGraphicsLabels(optionsMenu);
            bool controls = PatchControlsTab(root);
            int previews = EnsurePlayStationLayoutPreviews(root);
            if (rumble && graphics)
            {
                PatchedMenus.Add(nav);
                Debug.Log("SIGNALIS_VITA: patched MenuOptions (hidRumble=True, graphicsModes=True, controlsVita=" +
                          controls + ", psPreviews=" + previews + ")");
            }
            else Debug.LogWarning("SIGNALIS_VITA: incomplete MenuOptions patch (rumble=" + rumble +
                                  ", graphics=" + graphics + ")");
        }

        public static Func<GameObject, string, bool> SetTmpTextDirect;

        static bool TrySetTmpText(Transform tr, string value)
        {
            if (tr == null) return false;
            if (SetTmpTextDirect != null)
            {
                try { return SetTmpTextDirect(tr.gameObject, value); }
                catch { return false; }
            }
            if (s_TmpTextType == null || s_TmpTextProp == null || !s_TmpTextProp.CanWrite)
                return false;
            Component tmp = tr.gameObject.GetComponent(s_TmpTextType);
            if (tmp == null) return false;
            try
            {
                s_TmpTextProp.SetValue(tmp, value, null);
                return true;
            }
            catch { return false; }
        }

        static void RelabelRowIfTmpAvailable(Transform rowTr, string label)
        {
            if (rowTr == null) return;
            if (!TrySetTmpText(rowTr, label)) return;
            if (s_LocalizedTextMeshType != null)
            {
                Behaviour loc = rowTr.gameObject.GetComponent(s_LocalizedTextMeshType) as Behaviour;
                if (loc != null && loc.enabled)
                    loc.enabled = false;
            }
        }

        // Exposes two Vita-specific rows inside MenuOptions/Controls by repurposing the hidden PC rows:
        //   - Mouse Aim Sens (y=1.3) -> "Rear Deadzone" (slider Off / 10%..40%)
        //   - KBLayout (y=-8.4)      -> "Remap Controls" (opens native MenuOptions/Binds RebindMenu)
        static bool PatchControlsTab(Transform menuOptionsTr)
        {
            try
            {
                Transform controlsTr = FindChild(menuOptionsTr, "Controls");
                if (controlsTr == null) return false;

                Transform senseTr = FindChild(controlsTr, "Mouse Aim Sens");
                if (senseTr != null)
                {
                    DisablePcOnlyElement(senseTr);
                    senseTr.gameObject.SetActive(true);
                    RelabelRowIfTmpAvailable(senseTr, "Rear Deadzone");
                    Transform valTr = FindChild(senseTr, "senseValue");
                    if (valTr != null)
                        TrySetTmpText(valTr, GetRearDeadzoneLabel());
                }

                Transform kbTr = FindChild(controlsTr, "KBLayout");
                if (kbTr != null)
                {
                    DisablePcOnlyElement(kbTr);
                    kbTr.gameObject.SetActive(true);
                    RelabelRowIfTmpAvailable(kbTr, "Remap Controls");
                    Transform stateTr = FindChild(kbTr, "KBLayoutState");
                    if (stateTr != null)
                        TrySetTmpText(stateTr, "Customize");
                    Transform previewsTr = FindChild(kbTr, "Previews");
                    if (previewsTr != null)
                        previewsTr.gameObject.SetActive(false);
                }

                return senseTr != null || kbTr != null;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("SIGNALIS_VITA: PatchControlsTab error: " + ex.Message);
                return false;
            }
        }

        static bool HideAudioRumble(Transform menuOptionsTr)
        {
            try
            {
                Transform audioTr = FindChild(menuOptionsTr, "Audio");
                if (audioTr == null) return false;
                Transform rumbleTr = FindChild(audioTr, "Rumble");
                if (rumbleTr == null) return false;

                Transform rumbleInterTr = FindChild(rumbleTr, "RumbleControllerInter");

                // Remove RumbleControllerInter (and any interaction under Rumble) from Audio's MenuNavigation.MenuObjects.
                if (s_MenuNavigationType != null && s_MenuObjectsField != null)
                {
                    Component nav = audioTr.gameObject.GetComponent(s_MenuNavigationType);
                    if (nav != null)
                    {
                        IList menuObjs = s_MenuObjectsField.GetValue(nav) as IList;
                        if (menuObjs != null)
                        {
                            for (int i = menuObjs.Count - 1; i >= 0; i--)
                            {
                                Component item = menuObjs[i] as Component;
                                if (item == null || item.gameObject == null) continue;
                                Transform itr = item.transform;
                                if (itr == rumbleInterTr || itr == rumbleTr || IsDescendantOf(itr, rumbleTr))
                                    menuObjs.RemoveAt(i);
                            }
                        }
                    }
                }

                // Shift Audio/Radio (and VolRadioControllerInter) up if positioned below Rumble (PcOnlyUiElement pattern).
                Transform radioTr = FindChild(audioTr, "Radio");
                if (radioTr != null)
                {
                    Vector3 rumblePos = rumbleTr.localPosition;
                    Vector3 radioPos = radioTr.localPosition;
                    if (radioPos.y < rumblePos.y - 0.01f)
                    {
                        float dy = rumblePos.y - radioPos.y;
                        radioTr.localPosition = new Vector3(radioPos.x, radioPos.y + dy, radioPos.z);
                        Transform radioInterTr = FindChild(audioTr, "VolRadioControllerInter");
                        if (radioInterTr != null)
                        {
                            Vector3 rip = radioInterTr.localPosition;
                            radioInterTr.localPosition = new Vector3(rip.x, rip.y + dy, rip.z);
                        }
                    }
                }

                rumbleTr.gameObject.SetActive(false);
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("SIGNALIS_VITA: HideAudioRumble error: " + ex.Message);
                return false;
            }
        }

        static void DisablePcOnlyElement(Transform tr)
        {
            if (tr == null || s_PcOnlyUiElementType == null) return;
            Behaviour pcOnly = tr.gameObject.GetComponent(s_PcOnlyUiElementType) as Behaviour;
            if (pcOnly != null && pcOnly.enabled)
                pcOnly.enabled = false;
        }

        static bool TrySetTmpText(object tmpObj, string text)
        {
            if (tmpObj == null) return false;
            Component comp = tmpObj as Component;
            if (comp != null && SetTmpTextDirect != null)
            {
                try { if (SetTmpTextDirect(comp.gameObject, text)) return true; }
                catch { }
            }
            try
            {
                PropertyInfo prop = s_TmpTextProp;
                if (prop == null || !prop.DeclaringType.IsInstanceOfType(tmpObj))
                    prop = tmpObj.GetType().GetProperty("text", AnyInstance);
                if (prop != null && prop.CanWrite && prop.PropertyType == typeof(string))
                {
                    prop.SetValue(tmpObj, text, null);
                    return true;
                }
            }
            catch { }
            return false;
        }

        static void RelabelRow(Transform rowTr, string label)
        {
            RelabelRowIfTmpAvailable(rowTr, label);
        }

        static Component ResolveRowInteraction(IList menuObjs, Transform rowTr, string interName, Type interType)
        {
            if (rowTr == null) return null;
            Transform borderTr = FindChild(rowTr, "Border");
            Transform interTr = borderTr != null ? FindChild(borderTr, interName) : null;
            if (interTr == null)
            {
                Debug.LogWarning("SIGNALIS_VITA: PatchGraphicsTab missing " + rowTr.name + "/Border/" + interName);
                return null;
            }
            for (int i = 0; i < menuObjs.Count; i++)
            {
                Component item = menuObjs[i] as Component;
                if (item != null && item.transform == interTr)
                    return item;
            }
            Component inter = interType != null ? interTr.gameObject.GetComponent(interType) : null;
            if (inter == null)
                Debug.LogWarning("SIGNALIS_VITA: PatchGraphicsTab missing Interaction on " + interName);
            return inter;
        }

        // Keeps the native Graphics tab visible on Vita with four rows exposed:
        //   Row 0 (top):    Fitting (Pixel Perfect / Letterboxed / Distorted)
        //   Row 1 (second): 3D Resolution (repurposed Graphics/Scale: 640x360 / 960x544 (Native))
        //   Row 2 (third):  FPS Cap (repurposed Graphics/Fog: 60 FPS / 30 FPS via QualitySettings.vSyncCount)
        //   Row 3 (fourth): Fog Quality (repurposed Graphics/Reflections: Off / Low / High)
        // plus FittingTester; hides the remaining 4 PC-only / Vita-disabled Graphics rows cleanly so D-pad/stick
        // navigation and Apply/Defaults/Back remain intact.
        static bool PatchGraphicsTab(Transform menuOptionsTr)
        {
            try
            {
                Transform graphicsTr = FindChild(menuOptionsTr, "Graphics");
                if (graphicsTr == null) return false;
                Transform fittingTr = FindChild(graphicsTr, "Fitting");
                if (fittingTr == null) return false;

                DisablePcOnlyElement(fittingTr);
                fittingTr.gameObject.SetActive(true);

                // Repurpose Graphics/Scale as Row 1 ("3D Resolution") directly beneath Fitting (Row 0).
                Transform scaleTr = FindChild(graphicsTr, "Scale");
                if (scaleTr != null)
                {
                    DisablePcOnlyElement(scaleTr);
                    scaleTr.gameObject.SetActive(true);
                    RelabelRow(scaleTr, "3D Resolution");

                    Vector3 scalePos = scaleTr.localPosition;
                    Vector3 fitPos = fittingTr.localPosition;
                    if (scalePos.y > fitPos.y + 0.01f)
                    {
                        fittingTr.localPosition = new Vector3(fitPos.x, scalePos.y, fitPos.z);
                        scaleTr.localPosition = new Vector3(scalePos.x, fitPos.y, scalePos.z);
                    }
                }

                // Repurpose Graphics/Fog (already positioned at Row 2, y = 4.51) as "FPS Cap".
                Transform fpsCapTr = FindChild(graphicsTr, "Fog");
                if (fpsCapTr != null)
                {
                    DisablePcOnlyElement(fpsCapTr);
                    fpsCapTr.gameObject.SetActive(true);
                    RelabelRow(fpsCapTr, "FPS Cap");
                }

                Transform fogQualityTr = FindChild(graphicsTr, "Reflections");
                if (fogQualityTr != null)
                {
                    DisablePcOnlyElement(fogQualityTr);
                    fogQualityTr.gameObject.SetActive(true);
                    RelabelRow(fogQualityTr, "Fog Quality");
                }

                Component nav = s_MenuNavigationType != null
                    ? graphicsTr.gameObject.GetComponent(s_MenuNavigationType)
                    : null;
                IList menuObjs = (nav != null && s_MenuObjectsField != null)
                    ? (s_MenuObjectsField.GetValue(nav) as IList)
                    : null;

                for (int r = 0; r < HiddenGraphicsRows.Length; r++)
                {
                    Transform rowTr = FindChild(graphicsTr, HiddenGraphicsRows[r]);
                    if (rowTr == null) continue;
                    DisablePcOnlyElement(rowTr);
                    if (menuObjs != null)
                    {
                        for (int i = menuObjs.Count - 1; i >= 0; i--)
                        {
                            Component item = menuObjs[i] as Component;
                            if (item == null || item.gameObject == null) continue;
                            Transform itr = item.transform;
                            if (itr == rowTr || IsDescendantOf(itr, rowTr))
                                menuObjs.RemoveAt(i);
                        }
                    }
                    rowTr.gameObject.SetActive(false);
                }

                // Circle originally pointed to Gameplay's inactive Back button.
                // Use this tab's lower navigation, whose parent can be renamed
                // as the selection changes.
                if (nav != null)
                {
                    FieldInfo back = s_MenuNavigationType.GetField("back", AnyInstance);
                    for (int i = 0; back != null && i < graphicsTr.childCount; ++i)
                    {
                        Transform sub = FindChild(graphicsTr.GetChild(i), "SubNav");
                        if (sub == null) continue;
                        Component bar = sub.gameObject.GetComponent(s_MenuNavigationType);
                        var button = bar == null ? null : back.GetValue(bar) as Component;
                        if (button == null || !IsDescendantOf(button.transform, graphicsTr)) continue;
                        back.SetValue(nav, button);
                        break;
                    }
                }

                // Order exposed Graphics interactions cleanly as
                // [FitControllerInter, ScaleControllerInter, FogControllerInter, ReflexControllerInter, LowerBar, TabHeaderDummy].
                if (menuObjs != null)
                {
                    Type interType = FindGameType("Interaction");
                    Component fitInter = ResolveRowInteraction(menuObjs, fittingTr, "FitControllerInter", interType);
                    Component scaleInter = scaleTr != null
                        ? ResolveRowInteraction(menuObjs, scaleTr, "ScaleControllerInter", interType)
                        : null;
                    Component fpsCapInter = fpsCapTr != null
                        ? ResolveRowInteraction(menuObjs, fpsCapTr, "FogControllerInter", interType)
                        : null;
                    Component fogQualityInter = ResolveRowInteraction(menuObjs, fogQualityTr, "ReflexControllerInter", interType);

                    for (int i = menuObjs.Count - 1; i >= 0; i--)
                    {
                        if ((fitInter != null && object.ReferenceEquals(menuObjs[i], fitInter)) ||
                            (scaleInter != null && object.ReferenceEquals(menuObjs[i], scaleInter)) ||
                            (fpsCapInter != null && object.ReferenceEquals(menuObjs[i], fpsCapInter)) ||
                            (fogQualityInter != null && object.ReferenceEquals(menuObjs[i], fogQualityInter)))
                            menuObjs.RemoveAt(i);
                    }
                    if (fogQualityInter != null) menuObjs.Insert(0, fogQualityInter);
                    if (fpsCapInter != null) menuObjs.Insert(0, fpsCapInter);
                    if (scaleInter != null) menuObjs.Insert(0, scaleInter);
                    if (fitInter != null) menuObjs.Insert(0, fitInter);

                    if (menuObjs.Count > 0 && s_MenuCurrentIntField != null)
                    {
                        Component curObj = s_MenuCurrentField != null ? s_MenuCurrentField.GetValue(nav) as Component : null;
                        int newIdx = -1;
                        if (curObj != null)
                        {
                            for (int i = 0; i < menuObjs.Count; i++)
                                if (object.ReferenceEquals(menuObjs[i], curObj)) { newIdx = i; break; }
                        }
                        if (newIdx < 0)
                        {
                            newIdx = 0;
                            curObj = menuObjs[0] as Component;
                        }
                        s_MenuCurrentIntField.SetValue(nav, newIdx);
                        if (s_MenuCurrentField != null)
                            s_MenuCurrentField.SetValue(nav, curObj);
                    }
                }

                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("SIGNALIS_VITA: PatchGraphicsTab error: " + ex.Message);
                return false;
            }
        }

        static int EnsurePlayStationLayoutPreviews(Transform menuOptionsTr)
        {
            int fixedCount = 0;
            try
            {
                Transform controlsTr = FindChild(menuOptionsTr, "Controls");
                Transform cLayoutTr = controlsTr != null ? FindChild(controlsTr, "CLayout") : null;
                Transform previewsTr = cLayoutTr != null ? FindChild(cLayoutTr, "Previews") : null;
                if (previewsTr == null) return 0;

                for (int i = 0; i < 3; i++)
                {
                    Transform slot = FindChild(previewsTr, i.ToString());
                    if (slot == null) continue;
                    Transform ps = FindChild(slot, "PS");
                    Transform xb = FindChild(slot, "Xbox");
                    Transform ns = FindChild(slot, "NS");
                    Transform pc = FindChild(slot, "PC");
                    if (ps != null) { ps.gameObject.SetActive(true); fixedCount++; }
                    if (xb != null) xb.gameObject.SetActive(false);
                    if (ns != null) ns.gameObject.SetActive(false);
                    if (pc != null) pc.gameObject.SetActive(false);
                }
            }
            catch { }
            return fixedCount;
        }

        static Transform FindChild(Transform parent, string name)
        {
            if (parent == null) return null;
            int count = parent.childCount;
            for (int i = 0; i < count; i++)
            {
                Transform ch = parent.GetChild(i);
                if (ch != null && ch.name == name)
                    return ch;
            }
            return null;
        }

        static bool IsDescendantOf(Transform tr, Transform ancestor)
        {
            if (tr == null || ancestor == null) return false;
            for (Transform cur = tr.parent; cur != null; cur = cur.parent)
                if (cur == ancestor) return true;
            return false;
        }

        static void EnsurePlatformLookups()
        {
            if (s_PlatformLookedUp) return;
            s_PlatformLookedUp = true;

            Type psType = FindGameType("PlayerState");
            if (psType != null)
                s_PlayerStateSettingsField = psType.GetField("settings", AnyStatic);

            s_ElsterSettingsType = FindGameType("ElsterSettings");
            if (s_ElsterSettingsType != null)
            {
                s_ConsoleModeField = s_ElsterSettingsType.GetField("consoleMode", AnyInstance);
                s_DebugPlatformField = s_ElsterSettingsType.GetField("debugPlatform", AnyInstance);
            }

            Type rumbleType = FindGameType("Rumble");
            if (rumbleType != null)
                s_RumbleVibrationModField = rumbleType.GetField("vibrationMod", AnyStatic);

            Type cceType = FindGameType("ControllerConnectEvent");
            if (cceType != null)
                s_ControllerTypeField = cceType.GetField("controllerType", AnyStatic);
        }

        static void EnsureScalingLookups()
        {
            if (s_ScalingLookedUp) return;
            s_ScalingLookedUp = true;
            VitaRuntime.SetLiveFitModeProvider(GetLiveFitMode);

            Type sfType = FindGameType("SettingsFile");
            if (sfType != null)
            {
                s_SettingsFileFitField = sfType.GetField("fit", AnyStatic);
                s_SettingsFileScaleField = sfType.GetField("scale", AnyStatic);
            }

            Type smType = FindGameType("ScalingManager");
            if (smType != null)
            {
                s_ScalingTypeField = smType.GetField("scalingType", AnyStatic);
                s_ScalingScaleModeField = smType.GetField("scaleMode", AnyStatic);
                s_CurrentResolutionField = smType.GetField("CurrentResolution", AnyStatic);
            }
        }

        static void EnsureScalePPLookups(Type scalePPType)
        {
            if (s_ScalePPLookedUp) return;
            s_ScalePPLookedUp = true;
            if (scalePPType != null)
            {
                s_ScalePPScreenField = scalePPType.GetField("Screen", AnyInstance);
                s_ScalePPTexField = scalePPType.GetField("tex", AnyInstance);
            }
        }

        static void EnsureOptionsLookups(Type optType)
        {
            if (s_OptionsLookedUp) return;
            s_OptionsLookedUp = true;
            EnsureLayoutSwitcherLookups();
            EnsureScalingLookups();
            EnsureUiLookups();

            if (optType != null)
            {
                s_OptTabControllerField = optType.GetField("tabController", AnyInstance);
                s_OptSafetyPeriodField = optType.GetField("safetyPeriod", AnyInstance);
                s_OptInitField = optType.GetField("init", AnyInstance);
                s_OptCLayoutField = optType.GetField("cLayout", AnyInstance);
                s_OptFitModeField = optType.GetField("fitMode", AnyInstance);
                s_OptScaleField = optType.GetField("scale", AnyInstance);
                s_OptScaleTextField = optType.GetField("scaleText", AnyInstance);
                s_OptFogTextField = optType.GetField("Fog", AnyInstance);
                s_OptMirrorTextField = optType.GetField("Mirror", AnyInstance);
                s_OptHintTextField = optType.GetField("HintText", AnyInstance);
                s_OptUnsavedChangesField = optType.GetField("unsavedChanges", AnyInstance);
                s_OptSelectedResField = optType.GetField("selectedRes", AnyInstance);
                s_OptResolutionsField = optType.GetField("resolutions", AnyInstance);
                s_OptSetInvSizeMethod = optType.GetMethod("SetInvSize", AnyInstance, null, Type.EmptyTypes, null);
                s_OptSaveChangesMethod = optType.GetMethod("SaveChanges", AnyInstance, null, Type.EmptyTypes, null);
                s_OptRefreshLabelsMethod = optType.GetMethod("refreshLabels", AnyInstance, null, Type.EmptyTypes, null);
                s_OptPlaySfxMethod = optType.GetMethod("playSFX", AnyInstance, null, Type.EmptyTypes, null);
            }
        }

        static void EnsureLayoutSwitcherLookups()
        {
            if (s_LayoutSwitcherLookedUp) return;
            s_LayoutSwitcherLookedUp = true;

            Type lsType = FindGameType("LayoutSwitcher");
            if (lsType != null)
            {
                s_LayoutSwitcherCField = lsType.GetField("c", AnyStatic);
                s_LayoutSwitcherSwitchCMethod = lsType.GetMethod(
                    "SwitchLayoutController", AnyStatic, null, new Type[] { typeof(int) }, null);
            }
        }

        static void EnsureUiLookups()
        {
            if (s_UiLookedUp) return;
            s_UiLookedUp = true;

            s_MenuNavigationType = FindGameType("MenuNavigation");
            if (s_MenuNavigationType != null)
            {
                s_MenuObjectsField = s_MenuNavigationType.GetField("MenuObjects", AnyInstance);
                s_MenuCurrentField = s_MenuNavigationType.GetField("current", AnyInstance);
                s_MenuCurrentIntField = s_MenuNavigationType.GetField("currentInt", AnyInstance);
            }

            s_PcOnlyUiElementType = FindGameType("PcOnlyUiElement");
            s_LocalizedTextMeshType = FindGameType("LocalizedTextMesh");
            // TMPro.TMP_Text lives in Assembly-CSharp-firstpass in SIGNALIS (FindGameType searches it).
            s_TmpTextType = FindGameType("TMPro.TMP_Text");
            if (s_TmpTextType != null)
                s_TmpTextProp = s_TmpTextType.GetProperty("text", AnyInstance);
        }

        static Type FindGameType(string fullName)
        {
            return VitaRuntime.FindGameType(fullName);
        }
    }
}
