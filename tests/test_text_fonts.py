"""Regression tests for <font=illegible> rendering and localized TMP font fallback."""

import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest

from test_fmod_export import _find_csc

ROOT = Path(__file__).resolve().parents[1]
WORK = ROOT / "work"


class TextFontsContractTests(unittest.TestCase):
    def test_bootfixes_and_tmpmarkup_wire_multifont_and_fallback_pipeline(self):
        markup = (ROOT / "recovered/compat/TmpMarkup.cs").read_text(encoding="utf-8")
        for needle in (
            "public string FontAt(int index)",
            "public static bool IsInvisibleGlyph(int ch)",
            "public static bool IsCjkBreak(int ch)",
            "public static int BuildSubmeshTriangles(",
            'tag.StartsWith("font=", StringComparison.OrdinalIgnoreCase)',
            'tag.Equals("/font", StringComparison.OrdinalIgnoreCase)',
        ):
            self.assertIn(needle, markup)

        boot = (ROOT / "recovered/passes/BootFixes.cs").read_text(encoding="utf-8")
        for needle in (
            '"__radicalFontCache"',
            '"__radicalSubMaterials"',
            '"__radicalMaskMaterials"',
            '"__radicalCustomMats"',
            '"__RadicalFontScale"',
            '"__RadicalTryFontGlyph"',
            '"__RadicalLoadFont"',
            '"__RadicalSearchFallbacks"',
            '"__RadicalResolveGlyph"',
            '"__RadicalReleaseMaskMaterials"',
            '"__RadicalApplyMaterials"',
            '"GetModifiedMaterial"',
            '"BuildSubmeshTriangles"',
            '"IsInvisibleGlyph"',
            '"IsCjkBreak"',
            '"FontAt"',
            '"set_subMeshCount"',
            '"SetTriangles"',
            '"set_sharedMaterials"',
            '"SetTexture"',
            'm.Name == "UpdateMaterial"',
            'm.Name == "get_fallbackFontAssets"',
            'm.Name == "get_defaultFontAssetPath"',
            'f.Name == "fallbackFontAssets"',
        ):
            self.assertIn(needle, boot)


class TmpMarkupFontRuntimeTests(unittest.TestCase):
    def test_font_tag_stack_submeshes_invisible_glyphs_and_cjk_breaks(self):
        csc = _find_csc()
        if csc is None:
            self.skipTest("requires C# 5 compiler")
        WORK.mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory(dir=WORK) as folder:
            tmp = Path(folder)
            (tmp / "Fixture.cs").write_text(r"""
                using System;
                using Signalis;
                using UnityEngine;
                namespace UnityEngine {
                    public struct Color32 {
                        public byte r, g, b, a;
                        public Color32(byte r, byte g, byte b, byte a) {
                            this.r = r; this.g = g; this.b = b; this.a = a;
                        }
                    }
                }
                class Fixture {
                    static int Main() {
                        // 1. <font=...> stack with quotes, nesting, default reset, and case-insensitivity.
                        var m = new TmpMarkup(32, new Color32(255, 255, 255, 255), 40f, 10);
                        m.Tag("<font=illegible>", 1, 15, 2);
                        m.Tag("<FONT=\"other\">", 1, 13, 5);
                        m.Tag("</FONT>", 1, 6, 7);
                        m.Tag("</font>", 1, 6, 9);
                        m.Tag("<font='illegible'>", 1, 17, 11);
                        m.Tag("<font=default>", 1, 13, 13);
                        m.Tag("</font>", 1, 6, 15);
                        m.Tag("</font>", 1, 6, 17);
                        if (m.FontAt(0) != null || m.FontAt(1) != null) return 1;
                        if (m.FontAt(2) != "illegible" || m.FontAt(4) != "illegible") return 2;
                        if (m.FontAt(5) != "other" || m.FontAt(6) != "other") return 3;
                        if (m.FontAt(7) != "illegible" || m.FontAt(8) != "illegible") return 4;
                        if (m.FontAt(9) != null || m.FontAt(10) != null) return 5;
                        if (m.FontAt(11) != "illegible" || m.FontAt(12) != "illegible") return 6;
                        if (m.FontAt(13) != null || m.FontAt(14) != null) return 7;
                        if (m.FontAt(15) != "illegible" || m.FontAt(17) != null) return 8;

                        // 1b. Malformed opening <font=...> tags (empty or mismatched quotes) must NOT push or alter scope.
                        var mm = new TmpMarkup(32, new Color32(255, 255, 255, 255), 40f, 10);
                        // Repro: <font=illegible>A<font=>B</font>C -> A and B illegible, C primary.
                        mm.Tag("<font=illegible>", 1, 15, 0);
                        mm.Tag("<font=>", 1, 6, 1);
                        mm.Tag("</font>", 1, 6, 2);
                        // Mismatched quotes and empty quoted names must also be ignored without pushing.
                        mm.Tag("<font=illegible>", 1, 15, 3);
                        mm.Tag("<font=\"foo>", 1, 10, 4);
                        mm.Tag("<font='foo>", 1, 10, 5);
                        mm.Tag("<font=foo\">", 1, 10, 6);
                        mm.Tag("<font=foo'>", 1, 10, 7);
                        mm.Tag("<font=\"foo'>", 1, 11, 8);
                        mm.Tag("<font=\"\">", 1, 8, 9);
                        mm.Tag("<font='   '>", 1, 11, 10);
                        mm.Tag("<font=\">", 1, 7, 11);
                        mm.Tag("<font=   >", 1, 9, 12);
                        mm.Tag("</font>", 1, 6, 13);
                        // Valid scoped <font="default"> reset still pushes and restores cleanly.
                        mm.Tag("<font=illegible>", 1, 15, 14);
                        mm.Tag("<font=\"default\">", 1, 15, 15);
                        mm.Tag("</font>", 1, 6, 16);
                        mm.Tag("</font>", 1, 6, 17);
                        if (mm.FontAt(0) != "illegible" || mm.FontAt(1) != "illegible" || mm.FontAt(2) != null) return 22;
                        for (int idx = 3; idx <= 12; ++idx)
                            if (mm.FontAt(idx) != "illegible") return 23;
                        if (mm.FontAt(13) != null) return 24;
                        if (mm.FontAt(14) != "illegible" || mm.FontAt(15) != null ||
                            mm.FontAt(16) != "illegible" || mm.FontAt(17) != null) return 25;

                        // 2. Invisible glyph classification (space, control, NBSP, ZWSP, WJ vs visible scripts).
                        if (!TmpMarkup.IsInvisibleGlyph(32) || !TmpMarkup.IsInvisibleGlyph(10) ||
                            !TmpMarkup.IsInvisibleGlyph(160) || !TmpMarkup.IsInvisibleGlyph(8203) ||
                            !TmpMarkup.IsInvisibleGlyph(8288)) return 9;
                        if (TmpMarkup.IsInvisibleGlyph('A') || TmpMarkup.IsInvisibleGlyph(0x0416) ||
                            TmpMarkup.IsInvisibleGlyph(0x3042) || TmpMarkup.IsInvisibleGlyph(0x4E2D) ||
                            TmpMarkup.IsInvisibleGlyph(0xAC00) || TmpMarkup.IsInvisibleGlyph(0x27F6)) return 10;

                        // 3. CJK line-break helper: Kana and Han ideographs break; Latin, Cyrillic, Hangul keep spaces.
                        if (!TmpMarkup.IsCjkBreak(0x3042) || !TmpMarkup.IsCjkBreak(0x30A2) ||
                            !TmpMarkup.IsCjkBreak(0x4E00) || !TmpMarkup.IsCjkBreak(0x9FFF)) return 11;
                        if (TmpMarkup.IsCjkBreak('A') || TmpMarkup.IsCjkBreak(0x00E9) ||
                            TmpMarkup.IsCjkBreak(0x0410) || TmpMarkup.IsCjkBreak(0xAC00)) return 12;

                        // 4. BuildSubmeshTriangles: fast path (all primary), mixed illegible, non-primary only, multi-CJK.
                        object prim = new object(), illeg = new object(), jpc = new object(), cn1 = new object(), kor = new object();
                        object[] used; int[][] tris;

                        // 4a. Primary-only fast path.
                        int n = TmpMarkup.BuildSubmeshTriangles(new object[] { prim, prim }, 2, prim, out used, out tris);
                        if (n != 1 || used.Length != 1 || !ReferenceEquals(used[0], prim) || tris[0].Length != 12) return 13;
                        if (tris[0][0] != 0 || tris[0][5] != 0 || tris[0][6] != 4 || tris[0][10] != 7) return 14;

                        // 4b. Mixed primary + illegible: primary forced to submesh 0 even when illegible comes first.
                        n = TmpMarkup.BuildSubmeshTriangles(new object[] { illeg, prim, illeg }, 3, prim, out used, out tris);
                        if (n != 2 || !ReferenceEquals(used[0], prim) || !ReferenceEquals(used[1], illeg)) return 15;
                        if (tris[0].Length != 6 || tris[1].Length != 12) return 16;
                        if (tris[0][0] != 4 || tris[1][0] != 0 || tris[1][6] != 8) return 17;

                        // 4c. Pure CJK fallback with zero primary quads: no empty primary submesh!
                        n = TmpMarkup.BuildSubmeshTriangles(new object[] { jpc, cn1, kor, jpc }, 4, prim, out used, out tris);
                        if (n != 3 || !ReferenceEquals(used[0], jpc) || !ReferenceEquals(used[1], cn1) ||
                            !ReferenceEquals(used[2], kor)) return 18;
                        if (tris[0].Length != 12 || tris[1].Length != 6 || tris[2].Length != 6) return 19;

                        // 4d. Zero quads returns 0 cleanly.
                        n = TmpMarkup.BuildSubmeshTriangles(new object[0], 0, prim, out used, out tris);
                        if (n != 0 || used.Length != 0 || tris.Length != 0) return 20;

                        // 5. SelectPage ignores trailing NBSP-only lines so no spurious overflow page is created.
                        string doc = TmpMarkup.PageBreaks("<page>line1\nline2\n\u00A0");
                        int[] chars = new int[doc.Length];
                        bool[] draw = new bool[doc.Length];
                        for (int i = 0; i < doc.Length; ++i) {
                            chars[i] = doc[i];
                            draw[i] = !TmpMarkup.IsInvisibleGlyph(doc[i]);
                        }
                        int[] starts = { 0, 1, 7, 13 };
                        int[] ends = { 0, 6, 12, 14 };
                        float[] widths = { 0, 30, 30, 4 };
                        int count = chars.Length, lines = starts.Length, quads;
                        int pages = TmpMarkup.SelectPage(chars, starts, ends, widths, draw,
                            2, 40f, 20f, 999, 999, ref count, ref lines, out quads);
                        if (pages != 2 || quads != 10) return 21;

                        return 0;
                    }
                }
            """, encoding="utf-8")
            subprocess.run(
                [str(csc), "-nologo", "-langversion:5", "-warnaserror+", "-out:Check.exe",
                 "Fixture.cs", str(ROOT / "recovered/compat/TmpMarkup.cs")],
                cwd=tmp, check=True,
            )
            cmd = [str(tmp / "Check.exe")]
            subprocess.run(cmd if os.name == "nt" else ["mono", *cmd], cwd=tmp, check=True)


class TmpPatchedMeshBuilderTests(unittest.TestCase):
    """End-to-end CLR execution of BootFixes.RepairTmpGenerateTextMesh on synthetic TMPro doubles."""

    def test_illegible_obscurity_localized_fallbacks_pagination_and_material_restore(self):
        csc = _find_csc()
        cecil = WORK / "Mono.Cecil.dll"
        if csc is None or not cecil.is_file():
            self.skipTest("requires C# 5 compiler and Mono.Cecil.dll")
        WORK.mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory(dir=WORK) as folder:
            tmp = Path(folder)
            shutil.copy2(cecil, tmp / "Mono.Cecil.dll")

            # 1. Minimal UnityEngine double
            (tmp / "UnityDouble.cs").write_text(r"""
                using System;
                using System.Collections.Generic;
                namespace UnityEngine {
                    public class Object {
                        static int s_NextId = 1;
                        int m_InstanceId = s_NextId++;
                        public string name;
                        public bool destroyed;
                        public int GetInstanceID() { return m_InstanceId; }
                        public static void DestroyImmediate(Object o) { if (!ReferenceEquals(o, null)) o.destroyed = true; }
                        public static bool operator ==(Object x, Object y) {
                            bool xn = ReferenceEquals(x, null) || x.destroyed;
                            bool yn = ReferenceEquals(y, null) || y.destroyed;
                            if (xn && yn) return true;
                            if (xn || yn) return false;
                            return ReferenceEquals(x, y);
                        }
                        public static bool operator !=(Object x, Object y) { return !(x == y); }
                        public override bool Equals(object o) { return ReferenceEquals(this, o); }
                        public override int GetHashCode() { return m_InstanceId; }
                    }
                    public struct Vector2 { public float x, y; public Vector2(float x, float y) { this.x = x; this.y = y; } }
                    public struct Vector3 { public float x, y, z; public Vector3(float x, float y, float z) { this.x = x; this.y = y; this.z = z; } }
                    public struct Vector4 { public float x, y, z, w; }
                    public struct Color { public float r, g, b, a; public Color(float r, float g, float b, float a) { this.r=r; this.g=g; this.b=b; this.a=a; } }
                    public struct Color32 {
                        public byte r, g, b, a;
                        public Color32(byte r, byte g, byte b, byte a) { this.r = r; this.g = g; this.b = b; this.a = a; }
                        public static implicit operator Color32(Color c) { return new Color32(255, 255, 255, 255); }
                    }
                    public struct Rect {
                        public float x { get; set; }
                        public float y { get; set; }
                        public float width { get; set; }
                        public float height { get; set; }
                        public Rect(float x, float y, float w, float h) : this() { this.x = x; this.y = y; this.width = w; this.height = h; }
                    }
                    public class RectTransform : Object {
                        public Rect rectVal = new Rect(-230f, -80f, 460f, 160f);
                        public Rect rect { get { return rectVal; } }
                    }
                    public class Texture : Object {}
                    public class Texture2D : Texture {}
                    public class Material : Object {
                        public Texture mainTexture;
                        public int stencilId;
                        public Material baseSource;
                        public Material(string n) { name = n; mainTexture = new Texture2D { name = n + "_tex" }; }
                        public Material(Material src) {
                            name = src.name;
                            mainTexture = src.mainTexture;
                            stencilId = src.stencilId;
                            baseSource = src;
                        }
                        public Texture GetTexture(int id) { return mainTexture; }
                    }
                    public class Mesh : Object {
                        public Vector3[] vertices { get; set; }
                        public Vector2[] uv { get; set; }
                        public Vector2[] uv2 { get; set; }
                        public Color32[] colors32 { get; set; }
                        public List<int[]> submeshes = new List<int[]>();
                        public int subMeshCount {
                            get { return submeshes.Count; }
                            set { submeshes.Clear(); for (int i = 0; i < value; ++i) submeshes.Add(new int[0]); }
                        }
                        public int[] triangles {
                            get { return submeshes.Count > 0 ? submeshes[0] : new int[0]; }
                            set { submeshes.Clear(); submeshes.Add(value ?? new int[0]); }
                        }
                        public void SetTriangles(int[] tris, int submesh) {
                            while (submeshes.Count <= submesh) submeshes.Add(new int[0]);
                            submeshes[submesh] = tris ?? new int[0];
                        }
                        public void Clear() { vertices = new Vector3[0]; uv = new Vector2[0]; uv2 = new Vector2[0]; colors32 = new Color32[0]; submeshes.Clear(); }
                        public void RecalculateBounds() {}
                    }
                    public class CanvasRenderer : Object {
                        public Mesh mesh;
                        public Material[] materials = new Material[0];
                        public Texture boundTexture;
                        public int materialCount {
                            get { return materials.Length; }
                            set {
                                var next = new Material[value];
                                for (int i = 0; i < value && i < materials.Length; ++i) next[i] = materials[i];
                                materials = next;
                            }
                        }
                        public void SetMesh(Mesh m) { mesh = m; }
                        public void SetMaterial(Material m, int idx) { if (idx >= materials.Length) materialCount = idx + 1; materials[idx] = m; }
                        public void SetMaterial(Material m, Texture t) { if (materials.Length < 1) materialCount = 1; materials[0] = m; boundTexture = t; }
                        public void SetTexture(Texture t) { boundTexture = t; }
                    }
                    public class MeshFilter : Object { public Mesh sharedMesh { get; set; } }
                    public class Renderer : Object {
                        public Material[] sharedMaterials { get; set; }
                        public Material material { set { sharedMaterials = new Material[] { value }; } }
                    }
                    public static class Resources {
                        public static Dictionary<string, Object> Table = new Dictionary<string, Object>(StringComparer.OrdinalIgnoreCase);
                        public static Object Load(string path, Type t) {
                            Object o;
                            return (Table.TryGetValue(path, out o) && o != null && t.IsInstanceOfType(o)) ? o : null;
                        }
                    }
                }
            """, encoding="utf-8")
            subprocess.run(
                [str(csc), "-nologo", "-langversion:5", "-target:library",
                 "-out:UnityEngine.CoreModule.dll", "UnityDouble.cs"],
                cwd=tmp, check=True,
            )

            # 2. Real TmpMarkup.cs compiled into FmodCompat.dll
            subprocess.run(
                [str(csc), "-nologo", "-langversion:5", "-warnaserror+", "-target:library",
                 "-r:UnityEngine.CoreModule.dll", "-out:FmodCompat.dll",
                 str(ROOT / "recovered/compat/TmpMarkup.cs")],
                cwd=tmp, check=True,
            )

            # 3. Synthetic TMPro double compiled as Assembly-CSharp-firstpass.dll
            (tmp / "TmpDouble.cs").write_text(r"""
                using System;
                using System.Collections.Generic;
                using UnityEngine;
                namespace UnityEngine.UI {
                    public class MaskableGraphic : UnityEngine.Object {
                        public Material m_MaskMaterial;
                        public bool m_ShouldRecalculateStencil;
                        public virtual Material GetModifiedMaterial(Material baseMaterial) { return baseMaterial; }
                    }
                }
                namespace TMPro {
                    public enum FontStyles { Normal = 0, LowerCase = 8, UpperCase = 16 }
                    public enum TextOverflowModes { Overflow = 0, Page = 5 }
                    public static class ShaderUtilities { public static int ID_MainTex = 1; }
                    public static class TMP_MaterialManager {
                        public class Entry {
                            public Material baseMaterial;
                            public Material stencilMaterial;
                            public int stencilID;
                            public int count;
                        }
                        public static List<Entry> Entries = new List<Entry>();
                        public static int TotalStencilCreated;
                        public static int TotalStencilDestroyed;
                        public static Material GetMaterialForRendering(UnityEngine.UI.MaskableGraphic graphic, Material baseMaterial) {
                            if (baseMaterial == null) return null;
                            return graphic.GetModifiedMaterial(baseMaterial);
                        }
                        public static Material GetStencilMaterial(Material baseMaterial, int stencilID) {
                            int id = baseMaterial.GetInstanceID();
                            for (int i = 0; i < Entries.Count; ++i) {
                                if (Entries[i].baseMaterial.GetInstanceID() == id && Entries[i].stencilID == stencilID) {
                                    Entries[i].count++;
                                    return Entries[i].stencilMaterial;
                                }
                            }
                            var sm = new Material(baseMaterial) { stencilId = stencilID };
                            TotalStencilCreated++;
                            Entries.Add(new Entry { baseMaterial = baseMaterial, stencilMaterial = sm, stencilID = stencilID, count = 1 });
                            return sm;
                        }
                        public static void ReleaseStencilMaterial(Material stencilMaterial) {
                            if (stencilMaterial == null) return;
                            int id = stencilMaterial.GetInstanceID();
                            for (int i = 0; i < Entries.Count; ++i) {
                                if (Entries[i].stencilMaterial.GetInstanceID() == id) {
                                    if (Entries[i].count > 1) {
                                        Entries[i].count--;
                                    } else {
                                        UnityEngine.Object.DestroyImmediate(Entries[i].stencilMaterial);
                                        Entries.RemoveAt(i);
                                        TotalStencilDestroyed++;
                                    }
                                    return;
                                }
                            }
                        }
                    }
                    public class TMP_TextInfo { public int characterCount; public int lineCount; public int pageCount; }
                    public class FaceInfo {
                        public float PointSize = 16f, LineHeight = 16f, Ascender = 12f, Descender = -1.2f;
                        public float TabWidth = 40f, Padding = 1f, AtlasWidth = 256f, AtlasHeight = 256f;
                    }
                    public class TMP_TextElement { public float x, y, width, height, xOffset, yOffset, xAdvance; }
                    public class TMP_Glyph : TMP_TextElement {}
                    public class TMP_Asset : UnityEngine.Object { public Material material; }
                    public class TMP_FontAsset : TMP_Asset {
                        public int fontAssetType = 2;
                        public byte tabSize = 10;
                        public List<TMP_FontAsset> fallbackFontAssets = new List<TMP_FontAsset>();
                        public Dictionary<int, TMP_Glyph> m_characterDictionary = new Dictionary<int, TMP_Glyph>();
                        public FaceInfo m_fontInfo = new FaceInfo();
                        public Dictionary<int, TMP_Glyph> characterDictionary { get { return m_characterDictionary; } }
                        public FaceInfo fontInfo { get { return m_fontInfo; } }
                    }
                    public class TMP_Settings : UnityEngine.Object {
                        public static TMP_Settings s_Instance;
                        public string m_defaultFontAssetPath = "Fonts & Materials/";
                        public List<TMP_FontAsset> m_fallbackFontAssets = new List<TMP_FontAsset>();
                        public static TMP_Settings instance { get { return s_Instance; } }
                        public static string defaultFontAssetPath { get { return s_Instance.m_defaultFontAssetPath; } }
                        public static List<TMP_FontAsset> fallbackFontAssets { get { return s_Instance.m_fallbackFontAssets; } }
                    }
                    public class TMP_Style { public string styleOpeningDefinition { get { return ""; } } }
                    public class TMP_StyleSheet : UnityEngine.Object {
                        public static TMP_StyleSheet instance { get { return null; } }
                        public static TMP_Style GetStyle(int hash) { return null; }
                    }
                    public class TMP_Text : UnityEngine.UI.MaskableGraphic {
                        public string m_text;
                        public FontStyles m_fontStyle;
                        public TMP_FontAsset m_fontAsset;
                        public Material m_sharedMaterial;
                        public float m_fontSize = 16f, m_lineSpacing = 4f, m_characterSpacing, m_wordSpacing;
                        public Color m_fontColor = new Color(1, 1, 1, 1);
                        public int m_textAlignment = 257, m_pageToDisplay = 1;
                        public int m_maxVisibleLines = 99999, m_maxVisibleCharacters = 99999;
                        public TextOverflowModes m_overflowMode = TextOverflowModes.Page;
                        public bool m_enableWordWrapping = true, m_havePropertiesChanged;
                        public Mesh m_mesh;
                        public Vector4 m_margin;
                        public TMP_TextInfo m_textInfo = new TMP_TextInfo();
                        public RectTransform m_rt = new RectTransform();
                        public RectTransform rectTransform { get { return m_rt; } }
                    }
                    public class TextMeshProUGUI : TMP_Text {
                        public CanvasRenderer m_cr = new CanvasRenderer();
                        public CanvasRenderer canvasRenderer { get { return m_cr; } }
                        public int m_stencilID;
                        public int m_liveStencilID;
                        public Material materialForRendering { get { return TMP_MaterialManager.GetMaterialForRendering(this, m_sharedMaterial); } }
                        public int origUpdateCalls;
                        public override Material GetModifiedMaterial(Material baseMaterial) {
                            if (m_ShouldRecalculateStencil) {
                                m_stencilID = m_liveStencilID;
                                m_ShouldRecalculateStencil = false;
                            }
                            if (m_stencilID > 0) {
                                Material sm = TMP_MaterialManager.GetStencilMaterial(baseMaterial, m_stencilID);
                                if (m_MaskMaterial != null)
                                    TMP_MaterialManager.ReleaseStencilMaterial(m_MaskMaterial);
                                m_MaskMaterial = sm;
                                return sm;
                            }
                            return baseMaterial;
                        }
                        public void RecalculateMasking() {
                            m_ShouldRecalculateStencil = true;
                        }
                        public void UpdateMaterial() {
                            origUpdateCalls++;
                            if (m_sharedMaterial != null) {
                                m_cr.materialCount = 1;
                                m_cr.SetMaterial(materialForRendering, m_sharedMaterial.GetTexture(ShaderUtilities.ID_MainTex));
                            }
                        }
                        public void OnDisable() {
                            if (m_MaskMaterial != null) {
                                TMP_MaterialManager.ReleaseStencilMaterial(m_MaskMaterial);
                                m_MaskMaterial = null;
                            }
                        }
                        public void OnDestroy() {
                            if (m_MaskMaterial != null) {
                                TMP_MaterialManager.ReleaseStencilMaterial(m_MaskMaterial);
                                m_MaskMaterial = null;
                            }
                        }
                        public void GenerateTextMesh() { throw new NotImplementedException(); }
                    }
                    public class TextMeshPro : TMP_Text {
                        public MeshFilter m_mf = new MeshFilter();
                        public Renderer m_ren = new Renderer();
                        public MeshFilter meshFilter { get { return m_mf; } }
                        public Renderer renderer { get { return m_ren; } }
                        public int origUpdateCalls;
                        public void UpdateMaterial() {
                            origUpdateCalls++;
                            if (m_sharedMaterial != null) m_ren.material = m_sharedMaterial;
                        }
                        public void GenerateTextMesh() { throw new NotImplementedException(); }
                    }
                }
            """, encoding="utf-8")
            raw_dir = tmp / "raw"
            raw_dir.mkdir()
            shutil.copy2(tmp / "UnityEngine.CoreModule.dll", raw_dir / "UnityEngine.CoreModule.dll")
            shutil.copy2(tmp / "FmodCompat.dll", raw_dir / "FmodCompat.dll")
            subprocess.run(
                [str(csc), "-nologo", "-langversion:5", "-target:library",
                 "-r:UnityEngine.CoreModule.dll", "-out:" + str(raw_dir / "Assembly-CSharp-firstpass.dll"), "TmpDouble.cs"],
                cwd=tmp, check=True,
            )

            # 4. Patch the synthetic assembly using real BootFixes.RepairTmpGenerateTextMesh
            (tmp / "Patcher.cs").write_text(r"""
                using System;
                using System.Collections.Generic;
                using System.Reflection;
                using Mono.Cecil;
                using Mono.Cecil.Cil;
                static class PlatformStubs {
                    public static void CheckStacks(ISet<MethodDefinition> methods, string tag, List<string> errors) {}
                    public static int StubMethod(ModuleDefinition m, string sig, string tag, ISet<MethodDefinition> c, List<string> l, List<string> e) { return 0; }
                    public static IEnumerable<Instruction> Default(Mono.Cecil.Cil.MethodBody b, TypeReference t) { yield break; }
                }
                static class AssemblyRefs {
                    public static IEnumerable<TypeDefinition> AllTypes(IEnumerable<TypeDefinition> types) { return types; }
                }
                namespace Repairs {
                    static class Cleanup { public static void LongBranches(Mono.Cecil.Cil.MethodBody body) {} }
                }
                class Patcher {
                    static int Main(string[] args) {
                        var mod = ModuleDefinition.ReadModule(args[0]);
                        var changed = new HashSet<MethodDefinition>();
                        var log = new List<string>();
                        var errors = new List<string>();
                        var m = typeof(BootFixes).GetMethod("RepairTmpGenerateTextMesh",
                            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                        int n = (int)m.Invoke(null, new object[] { mod, changed, log, errors });
                        if (errors.Count > 0 || n < 4) {
                            foreach (var e in errors) Console.Error.WriteLine(e);
                            return 1;
                        }
                        mod.Write(args[1]);
                        return 0;
                    }
                }
            """, encoding="utf-8")
            subprocess.run(
                [str(csc), "-nologo", "-langversion:5", "-r:Mono.Cecil.dll", "-out:Patcher.exe",
                 "Patcher.cs",
                 str(ROOT / "recovered/passes/BootFixes.cs"),
                 str(ROOT / "recovered/passes/VitaOpt.cs")],
                cwd=tmp, check=True,
            )
            cmd = [str(tmp / "Patcher.exe"), str(raw_dir / "Assembly-CSharp-firstpass.dll"), "Assembly-CSharp-firstpass.dll"]
            subprocess.run(cmd if os.name == "nt" else ["mono", *cmd], cwd=tmp, check=True)

            # 5. Execute behavioral tests against the patched assembly
            (tmp / "Runner.cs").write_text(r"""
                using System;
                using System.Collections.Generic;
                using UnityEngine;
                using TMPro;
                class Runner {
                    static TMP_FontAsset MakeFont(string name, int ftype, float pt, float pad, float aw, float ah, float spaceAdv) {
                        var f = new TMP_FontAsset();
                        f.name = name;
                        f.fontAssetType = ftype;
                        f.material = new Material(name);
                        f.m_fontInfo.PointSize = pt;
                        f.m_fontInfo.Padding = pad;
                        f.m_fontInfo.AtlasWidth = aw;
                        f.m_fontInfo.AtlasHeight = ah;
                        f.m_characterDictionary[32] = new TMP_Glyph { width = 2.4f, height = 13.2f, yOffset = 12f, xAdvance = spaceAdv };
                        f.m_characterDictionary[160] = new TMP_Glyph { width = 2.4f, height = 13.2f, yOffset = 12f, xAdvance = spaceAdv };
                        return f;
                    }
                    static void AddGlyphs(TMP_FontAsset f, string chars, float x, float y, float w, float h, float yOff, float adv) {
                        for (int i = 0; i < chars.Length; ++i) {
                            f.m_characterDictionary[(int)chars[i]] = new TMP_Glyph {
                                x = x + i * 10f, y = y, width = w, height = h, xOffset = 0f, yOffset = yOff, xAdvance = adv
                            };
                        }
                    }
                    static int Main() {
                        // Primary bitmap font (Latin + German/French/Spanish + Cyrillic)
                        var primary = MakeFont("SignalisDialogue", 2, 16f, 1f, 256f, 256f, 4f);
                        AddGlyphs(primary, "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789.!?:,-/äöüßéèêçñ¡¿АБВГДЕЖЗИЙКЛМНОПРСТУФХЦЧШЩЪЫЬЭЮЯабвгдежзийклмнопрстуфхцчшщъыьэюя", 4f, 4f, 5f, 9f, 9f, 6f);

                        // Illegible font with wider obscured glyphs (8px advance, 5px space, distinct atlas region)
                        var illeg = MakeFont("illegible", 2, 16f, 2f, 128f, 256f, 5f);
                        AddGlyphs(illeg, "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789.!?:,-/", 10f, 100f, 8f, 13f, 11f, 8f);

                        // Fallback chain: JPC -> KOR -> CN2 -> CN1 -> Addon, plus nested fallback & global fallback
                        var jpc = MakeFont("Silver_JPC", 2, 16f, 2f, 1024f, 1024f, 5f);
                        AddGlyphs(jpc, "\u3042\u3044\u3046\u30AB\u30AD\u300C\u300D\u65E5\u672C", 16f, 16f, 12f, 12f, 11f, 13f);
                        var kor = MakeFont("Silver_KOR", 2, 16f, 2f, 512f, 1024f, 4f);
                        AddGlyphs(kor, "\uD55C\uAD6D\uC5B4\uAC00\uB098", 16f, 32f, 11f, 12f, 11f, 12f);
                        var cn1 = MakeFont("Silver_CN1", 2, 16f, 2f, 1024f, 1024f, 4f);
                        AddGlyphs(cn1, "\u4E2D\u6587\u6D4B\u8BD5\u8A9E", 16f, 48f, 12f, 12f, 11f, 13f);
                        var addon = MakeFont("SilverAddon12", 2, 16f, 2f, 64f, 64f, 5f);
                        AddGlyphs(addon, "\u27F6", 4f, 4f, 12f, 8f, 9f, 13f);
                        var globalFb = MakeFont("GlobalFallback", 2, 16f, 1f, 128f, 128f, 4f);
                        AddGlyphs(globalFb, "\u2605", 4f, 4f, 9f, 9f, 9f, 10f);

                        primary.fallbackFontAssets.Add(jpc);
                        primary.fallbackFontAssets.Add(kor);
                        kor.fallbackFontAssets.Add(cn1); // nested fallback
                        primary.fallbackFontAssets.Add(addon);

                        TMP_Settings.s_Instance = new TMP_Settings();
                        TMP_Settings.s_Instance.m_fallbackFontAssets.Add(globalFb);
                        Resources.Table["Fonts & Materials/illegible"] = illeg;

                        var ui = new TextMeshProUGUI();
                        ui.m_fontAsset = primary;
                        ui.m_sharedMaterial = primary.material;
                        ui.m_fontSize = 16f;
                        ui.m_lineSpacing = 4f;
                        ui.m_overflowMode = TextOverflowModes.Page;
                        ui.m_enableWordWrapping = true;
                        ui.UpdateMaterial();

                        // Test 1: <font=illegible> renders in illegible submesh with obscured metrics & no footer overflow.
                        string book = "<page><align=center>TITLE</align><page>" +
                            "Line1 <font=illegible>REDACTED SECRET</font>\n" +
                            "Line2\nLine3\nLine4\nLine5\nLine6\nLine7\nLine8\nLine9 overflow line";
                        ui.m_text = book;
                        ui.m_pageToDisplay = 1;
                        ui.GenerateTextMesh();
                        if (ui.m_textInfo.pageCount != 4) return 1; // cover, title, 8 body lines, 1 overflow line
                        if (ui.m_mesh.vertices.Length != 0) return 2; // blank cover

                        // Page 3 has legible + illegible spans -> 2 submeshes, exact quad split, no vertex below -80.
                        ui.m_pageToDisplay = 3;
                        ui.GenerateTextMesh();
                        if (ui.m_mesh.submeshes.Count != 2 || ui.m_cr.materials.Length != 2) return 3;
                        if (ui.m_cr.materials[0].name != "SignalisDialogue" || ui.m_cr.materials[1].name != "illegible") return 4;
                        if (ui.m_cr.boundTexture != null) return 5;
                        // "REDACTED SECRET" has 14 non-space chars -> 14 illegible quads!
                        if (ui.m_mesh.submeshes[1].Length / 6 != 14) return 6;
                        foreach (var v in ui.m_mesh.vertices)
                            if (v.y < -80f) return 7;
                        // UpdateMaterial() must NOT clobber multi-submesh bindings!
                        int prevCalls = ui.origUpdateCalls;
                        ui.UpdateMaterial();
                        if (ui.origUpdateCalls != prevCalls || ui.m_cr.materials.Length != 2 || ui.m_cr.boundTexture != null) return 8;

                        // Page 4 is legible-only -> restores single-submesh primary material & boundTexture!
                        ui.m_pageToDisplay = 4;
                        ui.GenerateTextMesh();
                        if (ui.m_mesh.submeshes.Count != 1 || ui.m_cr.materials.Length != 1 ||
                            ui.m_cr.materials[0].name != "SignalisDialogue" || ui.m_cr.boundTexture == null) return 9;

                        // Page 2 backward navigation restores centered title cleanly.
                        ui.m_pageToDisplay = 2;
                        ui.GenerateTextMesh();
                        if (ui.m_mesh.vertices.Length / 4 != 5) return 10;

                        // Test 2: All 8 scripts (EN/DE/FR+NBSP/ES/RU/KR/JA/CN + nested + addon + global fallback).
                        ui.m_overflowMode = TextOverflowModes.Overflow;
                        ui.m_text = "EN äöüß é\u00A0! ¿ñ? Привет \uD55C\uAD6D \u3042\u65E5\u8A9E \u4E2D\u6587 \u27F6 \u2605";
                        ui.GenerateTextMesh();
                        // Primary + JPC + KOR + CN1 + Addon + GlobalFallback = 6 submeshes, zero empty, NBSP emits 0 quads!
                        if (ui.m_mesh.submeshes.Count != 6 || ui.m_cr.materials.Length != 6) return 11;
                        if (ui.m_cr.boundTexture != null) return 12;
                        var matNames = new HashSet<string>();
                        int totalSubQuads = 0;
                        for (int s = 0; s < 6; ++s) {
                            if (ui.m_mesh.submeshes[s].Length == 0) return 13;
                            totalSubQuads += ui.m_mesh.submeshes[s].Length / 6;
                            matNames.Add(ui.m_cr.materials[s].name);
                        }
                        if (totalSubQuads != ui.m_mesh.vertices.Length / 4) return 14;
                        foreach (string need in new[] { "SignalisDialogue", "Silver_JPC", "Silver_KOR", "Silver_CN1", "SilverAddon12", "GlobalFallback" })
                            if (!matNames.Contains(need)) return 15;

                        // Test 3: Pure CJK text (0 primary quads) -> 1 non-empty submesh bound directly to Silver_CN1!
                        ui.m_text = "\u4E2D\u6587\u6D4B\u8BD5";
                        ui.GenerateTextMesh();
                        if (ui.m_mesh.submeshes.Count != 1 || ui.m_cr.materials.Length != 1 ||
                            ui.m_cr.materials[0].name != "Silver_CN1" || ui.m_cr.boundTexture != null) return 16;

                        // Test 4: 3D TextMeshPro multi-submesh sharedMaterials + UpdateMaterial guard + restore.
                        var t3d = new TextMeshPro();
                        t3d.m_fontAsset = primary;
                        t3d.m_sharedMaterial = primary.material;
                        t3d.m_fontSize = 16f;
                        t3d.m_overflowMode = TextOverflowModes.Overflow;
                        t3d.UpdateMaterial();
                        t3d.m_text = "OK \u3042\u3044";
                        t3d.GenerateTextMesh();
                        if (t3d.m_mesh.submeshes.Count != 2 || t3d.m_ren.sharedMaterials.Length != 2 ||
                            t3d.m_ren.sharedMaterials[0].name != "SignalisDialogue" ||
                            t3d.m_ren.sharedMaterials[1].name != "Silver_JPC") return 17;
                        int prev3d = t3d.origUpdateCalls;
                        t3d.UpdateMaterial();
                        if (t3d.origUpdateCalls != prev3d || t3d.m_ren.sharedMaterials.Length != 2) return 18;
                        t3d.m_text = "OK";
                        t3d.GenerateTextMesh();
                        if (t3d.m_mesh.submeshes.Count != 1 || t3d.m_ren.sharedMaterials.Length != 1 ||
                            t3d.m_ren.sharedMaterials[0].name != "SignalisDialogue") return 19;

                        // Test 5: SDF fallback with distinct PointSize scales each font independently.
                        var sdfPrim = MakeFont("SignalisDialogue_SDF", 1, 69f, 5f, 1024f, 1024f, 17.25f);
                        AddGlyphs(sdfPrim, "A", 10f, 10f, 20f, 36f, 36f, 25f);
                        var sdfJpc = MakeFont("Silver_JPC_SDF", 1, 27f, 5f, 2048f, 2048f, 6.75f);
                        AddGlyphs(sdfJpc, "\u3042", 10f, 10f, 20f, 20f, 20f, 22f);
                        sdfPrim.fallbackFontAssets.Add(sdfJpc);
                        var sdfUi = new TextMeshProUGUI();
                        sdfUi.m_fontAsset = sdfPrim;
                        sdfUi.m_sharedMaterial = sdfPrim.material;
                        sdfUi.m_fontSize = 16f;
                        sdfUi.m_overflowMode = TextOverflowModes.Overflow;
                        sdfUi.UpdateMaterial();
                        sdfUi.m_text = "A\u3042";
                        sdfUi.GenerateTextMesh();
                        if (sdfUi.m_mesh.submeshes.Count != 2) return 20;
                        if (Math.Abs(sdfUi.m_mesh.uv2[0].y - 16f / 69f) > 1e-4f ||
                            Math.Abs(sdfUi.m_mesh.uv2[4].y - 16f / 27f) > 1e-4f) return 21;

                        // Test 6 (Finding 1): True BFS fallback priority (2nd-level beats 3rd-level), 4th-level reachability, and cycle termination.
                        var bfsRoot = MakeFont("BfsRoot", 2, 16f, 1f, 128f, 128f, 4f);
                        var sibA = MakeFont("SibA", 2, 16f, 1f, 128f, 128f, 4f);
                        var sibB = MakeFont("SibB", 2, 16f, 1f, 128f, 128f, 4f);
                        var lvl2A = MakeFont("Lvl2A", 2, 16f, 1f, 128f, 128f, 4f);
                        var lvl3A = MakeFont("Lvl3A", 2, 16f, 1f, 128f, 128f, 4f);
                        var lvl4A = MakeFont("Lvl4A", 2, 16f, 1f, 128f, 128f, 4f);
                        var lvl2B = MakeFont("Lvl2B", 2, 16f, 1f, 128f, 128f, 4f);
                        AddGlyphs(lvl3A, "\u2660", 4f, 4f, 8f, 8f, 8f, 9f); // 3rd level under SibA
                        AddGlyphs(lvl2B, "\u2660", 4f, 4f, 8f, 8f, 8f, 9f); // 2nd level under SibB -> MUST win!
                        AddGlyphs(lvl4A, "\u2663", 4f, 4f, 8f, 8f, 8f, 9f); // 4th level -> MUST be reachable!
                        bfsRoot.fallbackFontAssets.Add(sibA);
                        bfsRoot.fallbackFontAssets.Add(sibB);
                        sibA.fallbackFontAssets.Add(lvl2A);
                        lvl2A.fallbackFontAssets.Add(lvl3A);
                        lvl3A.fallbackFontAssets.Add(lvl4A);
                        sibB.fallbackFontAssets.Add(lvl2B);
                        // Add cycles (mutual + self + back to root).
                        lvl4A.fallbackFontAssets.Add(sibA);
                        lvl2B.fallbackFontAssets.Add(lvl2B);
                        lvl2B.fallbackFontAssets.Add(bfsRoot);
                        var bfsUi = new TextMeshProUGUI();
                        bfsUi.m_fontAsset = bfsRoot;
                        bfsUi.m_sharedMaterial = bfsRoot.material;
                        bfsUi.m_overflowMode = TextOverflowModes.Overflow;
                        // 6a. 2nd-level Lvl2B wins over 3rd-level Lvl3A.
                        bfsUi.m_text = "\u2660";
                        bfsUi.GenerateTextMesh();
                        if (bfsUi.m_cr.materials.Length != 1 || bfsUi.m_cr.materials[0].name != "Lvl2B") return 22;
                        // 6b. 4th-level Lvl4A is reached (no depth-2 cutoff).
                        bfsUi.m_text = "\u2663";
                        bfsUi.GenerateTextMesh();
                        if (bfsUi.m_cr.materials.Length != 1 || bfsUi.m_cr.materials[0].name != "Lvl4A") return 23;
                        // 6c. Missing glyph terminates cleanly despite cycles.
                        bfsUi.m_text = "\u2666";
                        bfsUi.GenerateTextMesh();
                        if (bfsUi.m_mesh.vertices.Length != 0) return 24;

                        // Test 7 (Finding 2): UGUI restoration with null/destroyed m_sharedMaterial falls back to m_fontAsset.material
                        // and clears __radicalCustomMats ONLY after restoration succeeds.
                        var restUi = new TextMeshProUGUI();
                        restUi.m_fontAsset = primary;
                        restUi.m_sharedMaterial = primary.material;
                        restUi.m_overflowMode = TextOverflowModes.Overflow;
                        restUi.m_text = "\u4E2D\u6587"; // non-primary Silver_CN1
                        restUi.GenerateTextMesh();
                        if (restUi.m_cr.materials.Length != 1 || restUi.m_cr.materials[0].name != "Silver_CN1") return 25;
                        // 7a. m_sharedMaterial is null -> must restore via m_fontAsset.material (SignalisDialogue)
                        // AND persist it in m_sharedMaterial so subsequent OnDisable/renderer-clear -> UpdateMaterial/RecalculateMasking survive!
                        restUi.m_sharedMaterial = null;
                        restUi.m_text = "OK";
                        restUi.GenerateTextMesh();
                        if (restUi.m_cr.materials.Length != 1 || restUi.m_cr.materials[0] == null ||
                            restUi.m_cr.materials[0].name != "SignalisDialogue" ||
                            restUi.m_cr.boundTexture != primary.material.mainTexture ||
                            restUi.m_sharedMaterial != primary.material) return 26;
                        // Simulate OnDisable clearing the CanvasRenderer, then re-enable + RecalculateMasking + UpdateMaterial:
                        restUi.OnDisable();
                        restUi.m_cr.materialCount = 0;
                        restUi.m_cr.materials = new Material[0];
                        restUi.m_liveStencilID = 3;
                        restUi.RecalculateMasking();
                        int prevRest = restUi.origUpdateCalls;
                        restUi.UpdateMaterial();
                        if (restUi.origUpdateCalls != prevRest + 1 || restUi.m_cr.materials.Length != 1 ||
                            restUi.m_cr.materials[0] == null || restUi.m_cr.materials[0].name != "SignalisDialogue" ||
                            restUi.m_cr.materials[0].stencilId != 3) return 27;
                        restUi.m_liveStencilID = 0;
                        restUi.RecalculateMasking();
                        restUi.OnDisable();
                        // 7b. If BOTH m_sharedMaterial and m_fontAsset.material are null, do NOT clear __radicalCustomMats!
                        var tempFont = MakeFont("TempPrimary", 2, 16f, 1f, 256f, 256f, 4f);
                        AddGlyphs(tempFont, "OK", 4f, 4f, 5f, 9f, 9f, 6f);
                        tempFont.fallbackFontAssets.Add(jpc);
                        Material savedTempMat = tempFont.material;
                        restUi.m_fontAsset = tempFont;
                        restUi.m_sharedMaterial = savedTempMat;
                        restUi.m_text = "\u3042";
                        restUi.GenerateTextMesh();
                        if (restUi.m_cr.materials[0].name != "Silver_JPC") return 28;
                        restUi.m_sharedMaterial = null;
                        tempFont.material = null;
                        restUi.m_text = "OK";
                        restUi.GenerateTextMesh();
                        // Still unable to restore; __radicalCustomMats must remain true so UpdateMaterial does NOT skip restore later!
                        int prevBlocked = restUi.origUpdateCalls;
                        restUi.UpdateMaterial();
                        if (restUi.origUpdateCalls != prevBlocked) return 29;
                        // Once m_fontAsset.material becomes available again, UpdateMaterial restores TempPrimary and clears __radicalCustomMats!
                        tempFont.material = savedTempMat;
                        restUi.UpdateMaterial();
                        if (restUi.m_cr.materials.Length != 1 || restUi.m_cr.materials[0].name != "TempPrimary" ||
                            restUi.m_cr.boundTexture != savedTempMat.mainTexture) return 30;
                        int prevAfter = restUi.origUpdateCalls;
                        restUi.UpdateMaterial();
                        if (restUi.origUpdateCalls != prevAfter + 1) return 31;

                        // Test 8 (Finding 3): UGUI stencil masking applies GetModifiedMaterial to EVERY fallback/override submesh
                        // without leaking Material instances per frame, and releases cleanly on restore / OnDisable / OnDestroy.
                        TMP_MaterialManager.Entries.Clear();
                        TMP_MaterialManager.TotalStencilCreated = 0;
                        TMP_MaterialManager.TotalStencilDestroyed = 0;
                        var maskUi = new TextMeshProUGUI();
                        maskUi.m_fontAsset = primary;
                        maskUi.m_sharedMaterial = primary.material;
                        maskUi.m_overflowMode = TextOverflowModes.Overflow;
                        maskUi.m_stencilID = 1;
                        maskUi.m_liveStencilID = 1;
                        maskUi.UpdateMaterial(); // primary acquires stencil mat in m_MaskMaterial
                        if (TMP_MaterialManager.Entries.Count != 1 || maskUi.m_cr.materials[0].stencilId != 1) return 32;
                        maskUi.m_text = "OK <font=illegible>SEC</font> \u3042";
                        maskUi.GenerateTextMesh();
                        // All 3 submeshes (SignalisDialogue, illegible, Silver_JPC) MUST be masked (stencilId == 1) and alive!
                        if (maskUi.m_cr.materials.Length != 3) return 33;
                        for (int s = 0; s < 3; ++s) {
                            Material sm = maskUi.m_cr.materials[s];
                            if (sm == null || sm.destroyed || sm.stencilId != 1) return 34;
                        }
                        if (maskUi.m_cr.materials[0].name != "SignalisDialogue" ||
                            maskUi.m_cr.materials[1].name != "illegible" ||
                            maskUi.m_cr.materials[2].name != "Silver_JPC") return 35;
                        if (TMP_MaterialManager.Entries.Count != 3) return 36;
                        // Repeated frames / UpdateMaterial must NOT allocate or destroy stencil materials!
                        int createdBefore = TMP_MaterialManager.TotalStencilCreated;
                        int destroyedBefore = TMP_MaterialManager.TotalStencilDestroyed;
                        for (int rep = 0; rep < 5; ++rep) {
                            maskUi.GenerateTextMesh();
                            maskUi.UpdateMaterial();
                        }
                        if (TMP_MaterialManager.TotalStencilCreated != createdBefore ||
                            TMP_MaterialManager.TotalStencilDestroyed != destroyedBefore ||
                            TMP_MaterialManager.Entries.Count != 3) return 37;
                        // Disabling mask via RecalculateMasking() -> UpdateMaterial() unmasks all 3 submeshes & releases all 3 stencil mats!
                        maskUi.m_liveStencilID = 0;
                        maskUi.RecalculateMasking();
                        maskUi.UpdateMaterial();
                        if (TMP_MaterialManager.Entries.Count != 0) return 38;
                        for (int s = 0; s < 3; ++s)
                            if (maskUi.m_cr.materials[s] == null || maskUi.m_cr.materials[s].stencilId != 0) return 39;
                        // Re-enabling mask with stencilID=2 masks all 3 submeshes with stencilId=2; OnDisable releases all 3!
                        maskUi.m_liveStencilID = 2;
                        maskUi.RecalculateMasking();
                        maskUi.UpdateMaterial();
                        if (TMP_MaterialManager.Entries.Count != 3 || maskUi.m_cr.materials[1].stencilId != 2 ||
                            maskUi.m_cr.materials[2].stencilId != 2) return 40;
                        maskUi.OnDisable();
                        if (TMP_MaterialManager.Entries.Count != 0) return 41;
                        // Re-apply via UpdateMaterial, then restore to single primary text -> fallback stencil mats released, primary stays masked!
                        maskUi.UpdateMaterial();
                        if (TMP_MaterialManager.Entries.Count != 3) return 42;
                        maskUi.m_text = "OK";
                        maskUi.GenerateTextMesh();
                        if (maskUi.m_cr.materials.Length != 1 || maskUi.m_cr.materials[0].stencilId != 2 ||
                            maskUi.m_cr.materials[0].name != "SignalisDialogue" ||
                            TMP_MaterialManager.Entries.Count != 1) return 43;
                        maskUi.OnDestroy();
                        if (TMP_MaterialManager.Entries.Count != 0) return 44;

                        // Test 9 (Finding 5): Empty meshes (blank cover, empty text, hidden typewriter) clear custom material state
                        // so subsequent UpdateMaterial() does NOT rebind previous page's fallback materials.
                        var clrUi = new TextMeshProUGUI();
                        clrUi.m_fontAsset = primary;
                        clrUi.m_sharedMaterial = primary.material;
                        clrUi.m_overflowMode = TextOverflowModes.Page;
                        clrUi.m_text = "<page><align=center>TITLE</align><page>Body <font=illegible>SECRET</font>";
                        // First render page 3 (illegible submesh active).
                        clrUi.m_pageToDisplay = 3;
                        clrUi.GenerateTextMesh();
                        if (clrUi.m_cr.materials.Length != 2 || clrUi.m_cr.materials[1].name != "illegible") return 45;
                        // 9a. Flip to blank cover page 1 -> clears mesh AND restores primary material & resets __radicalCustomMats!
                        clrUi.m_pageToDisplay = 1;
                        clrUi.GenerateTextMesh();
                        if (clrUi.m_mesh.vertices.Length != 0 || clrUi.m_cr.materials.Length != 1 ||
                            clrUi.m_cr.materials[0].name != "SignalisDialogue" || clrUi.m_cr.boundTexture == null) return 46;
                        int prevClr = clrUi.origUpdateCalls;
                        clrUi.UpdateMaterial();
                        if (clrUi.origUpdateCalls != prevClr + 1 || clrUi.m_cr.materials.Length != 1 ||
                            clrUi.m_cr.materials[0].name != "SignalisDialogue") return 47;
                        // 9b. Pure CJK fallback -> empty text ("") restores primary and prevents stale rebind on UpdateMaterial().
                        clrUi.m_overflowMode = TextOverflowModes.Overflow;
                        clrUi.m_text = "\u4E2D\u6587";
                        clrUi.GenerateTextMesh();
                        if (clrUi.m_cr.materials[0].name != "Silver_CN1") return 48;
                        clrUi.m_text = "";
                        clrUi.GenerateTextMesh();
                        if (clrUi.m_cr.materials.Length != 1 || clrUi.m_cr.materials[0].name != "SignalisDialogue") return 49;
                        prevClr = clrUi.origUpdateCalls;
                        clrUi.UpdateMaterial();
                        if (clrUi.origUpdateCalls != prevClr + 1 || clrUi.m_cr.materials[0].name != "SignalisDialogue") return 50;
                        // 9c. Fully hidden typewriter (m_maxVisibleCharacters == 0) restores primary and resets custom state.
                        clrUi.m_text = "OK \u3042";
                        clrUi.m_maxVisibleCharacters = 99999;
                        clrUi.GenerateTextMesh();
                        if (clrUi.m_cr.materials.Length != 2) return 51;
                        clrUi.m_maxVisibleCharacters = 0;
                        clrUi.GenerateTextMesh();
                        if (clrUi.m_mesh.vertices.Length != 0 || clrUi.m_cr.materials.Length != 1 ||
                            clrUi.m_cr.materials[0].name != "SignalisDialogue") return 52;
                        prevClr = clrUi.origUpdateCalls;
                        clrUi.UpdateMaterial();
                        if (clrUi.origUpdateCalls != prevClr + 1 || clrUi.m_cr.materials.Length != 1) return 53;
                        // 9d. 3D TextMeshPro empty text also restores single sharedMaterial cleanly.
                        t3d.m_text = "OK \u3042\u3044";
                        t3d.GenerateTextMesh();
                        if (t3d.m_ren.sharedMaterials.Length != 2) return 54;
                        t3d.m_text = "";
                        t3d.GenerateTextMesh();
                        if (t3d.m_ren.sharedMaterials.Length != 1 || t3d.m_ren.sharedMaterials[0].name != "SignalisDialogue") return 55;
                        int prev3dClr = t3d.origUpdateCalls;
                        t3d.UpdateMaterial();
                        if (t3d.origUpdateCalls != prev3dClr + 1 || t3d.m_ren.sharedMaterials.Length != 1) return 56;

                        return 0;
                    }
                }
            """, encoding="utf-8")
            subprocess.run(
                [str(csc), "-nologo", "-langversion:5",
                 "-r:UnityEngine.CoreModule.dll", "-r:FmodCompat.dll", "-r:Assembly-CSharp-firstpass.dll",
                 "-out:Runner.exe", "Runner.cs"],
                cwd=tmp, check=True,
            )
            cmd = [str(tmp / "Runner.exe")]
            subprocess.run(cmd if os.name == "nt" else ["mono", *cmd], cwd=tmp, check=True)


if __name__ == "__main__":
    unittest.main()
