"""Inspect offline map/save repairs and test low-memory save steganography + slot refresh."""

import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import unittest

from test_fmod_export import _find_cecil, _find_csc

ROOT = Path(__file__).resolve().parents[1]
WORK = ROOT / "work"
RECOVERED = WORK / "recovered"
DUMP = RECOVERED / "bin/RecoveredRepairs/ILDump.exe"
ASSEMBLY = RECOVERED / "il/Assembly-CSharp.dll"


def dump(method):
    args = [str(DUMP), str(ASSEMBLY), "PersistentMinimapManager::" + method]
    return subprocess.run(args if os.name == "nt" else ["mono", *args],
                          check=True, capture_output=True, text=True).stdout


@unittest.skipUnless(DUMP.is_file() and ASSEMBLY.is_file(), "requires port.py build repair")
class MapSaveRepairs(unittest.TestCase):
    def test_discovered_room_writes_the_accumulated_doors_then_advances(self):
        body = dump("Save()")
        self.assertNotIn("__Rewind::", body)
        self.assertNotIn("conv.i8", body)
        self.assertEqual(body.count("SProgress::SetString("), 2)
        code = re.sub(r"\s+IL_\w+: ", " ", body).replace(" nop", "").replace("loc.s ", "loc ")
        room, skip = re.search(
            r"ldloc (V\d+) ldfld System.Boolean PersistentMinimapRoom::discovered "
            r"ldc.i4.0 ceq brtrue (IL_\w+)", code
        ).groups()
        value = re.search(r'ldstr "" stloc (V\d+) ldloca', code).group(1)
        self.assertIn(f"ldloc {room} ldfld AbstractRoom PersistentMinimapRoom::RoomID", code)
        self.assertIn(f"ldloc {value} call System.Void SProgress::SetString(System.String,System.String) "
                      f"br {skip}", code)
        self.assertRegex(code, r'ldstr "MMSet" ldarg.0 ldfld .*?::currentSet .*?SProgress::SetString')
        for token in "XOLU":
            self.assertIn(f'ldloc {value} ldstr "{token}" call System.String System.String::Concat', code)

    def test_door_enumerator_is_disposed_even_if_iteration_throws(self):
        body = dump("Save()")
        self.assertRegex(body, r"handler Finally try \w+\.\.(\w+) handler \1")
        self.assertNotIn("handler Catch", body)
        self.assertEqual(body.count("Enumerator<MinimapDoor>::Dispose()"), 1)
        self.assertRegex(body, r"Enumerator<MinimapDoor>::Dispose\(\)\s+IL_\w+: endfinally")
        target = re.search(r"leave (IL_\w+)", body).group(1)
        self.assertRegex(body, target + r": ldloca(?:\.s)? V\d+\s+IL_\w+: call System.String System.Int32::ToString")

    def test_entered_round_trips_the_boxed_floor_enum(self):
        body = dump("Entered(Room)")
        self.assertNotIn("__Rewind::", body)
        code = re.sub(r"\s+IL_\w+: ", " ", body).replace(" nop", "").replace("loc.s ", "loc ")
        self.assertRegex(code, r"box PersistentMinimapManager/floors stloc (V\d+) ldloc \1 "
                         r"callvirt System.String System.Object::ToString\(\).*?ldloc \1 "
                         r"unbox.any PersistentMinimapManager/floors "
                         r"stfld PersistentMinimapManager/floors PersistentMinimapFloor::FloorID")


class SaveSteganographyAndRefreshTests(unittest.TestCase):
    def test_pack_registers_save_steganography_and_shadow_knobs(self):
        pack = json.loads((ROOT / "recovered/game-pack.json").read_text(encoding="utf-8"))
        fmod = next(a for a in pack["assemblies"] if a["name"] == "FmodCompat")["replacement"]
        self.assertIn("compat/SaveSteganography.cs", fmod["sources"])
        self.assertIn("UnityEngine.ImageConversionModule.dll", fmod["references"])
        vita_env = pack["vita"]["env"]
        self.assertEqual(vita_env.get("RADICAL_VITA_SHADOW_MAX_SIZE"), "256")
        self.assertNotIn("RADICAL_VITA_SHADOW_D16", vita_env)
        self.assertEqual(vita_env.get("RADICAL_FORWARD_SPOT_SHADOW_MAX"), "1")

    def test_steganography_roundtrip_parity_zero_apply_and_no_leaks(self):
        csc = _find_csc()
        if csc is None or (os.name != "nt" and not shutil.which("mono")):
            self.skipTest("requires C# 5 compiler and runtime")

        WORK.mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory(dir=WORK) as folder:
            tmp = Path(folder)
            (tmp / "SaveUnityStubs.cs").write_text(
                r"""
                using System;
                using System.Collections.Generic;
                namespace UnityEngine {
                    public enum TextureFormat { RGB24 = 3, RGBA32 = 4, ARGB32 = 5 }
                    public struct Color {
                        public float r, g, b, a;
                        public Color(float r, float g, float b, float a) { this.r = r; this.g = g; this.b = b; this.a = a; }
                    }
                    public struct Color32 {
                        public byte r, g, b, a;
                        public Color32(byte r, byte g, byte b, byte a) { this.r = r; this.g = g; this.b = b; this.a = a; }
                    }
                    public class Object {
                        static int s_NextId = 100;
                        public int id = ++s_NextId;
                        public bool destroyed;
                        public int GetInstanceID() { return id; }
                        public static bool operator ==(Object a, Object b) {
                            bool an = ReferenceEquals(a, null) || a.destroyed;
                            bool bn = ReferenceEquals(b, null) || b.destroyed;
                            return an && bn ? true : (!an && !bn && ReferenceEquals(a, b));
                        }
                        public static bool operator !=(Object a, Object b) { return !(a == b); }
                        public override bool Equals(object o) { return ReferenceEquals(this, o); }
                        public override int GetHashCode() { return id; }
                        public static int DestroyImmediateCalls;
                        public static void Destroy(Object o) { if (!ReferenceEquals(o, null)) o.destroyed = true; }
                        public static void DestroyImmediate(Object o) {
                            DestroyImmediateCalls++;
                            if (!ReferenceEquals(o, null)) o.destroyed = true;
                        }
                    }
                    public class Texture : Object {
                        public int width;
                        public int height;
                    }
                    public class Texture2D : Texture {
                        public TextureFormat format;
                        public bool mipChain;
                        public Color32[] pixels;
                        public int getPixels32Calls;
                        public static int TotalCreated;
                        public static int TotalApplyCalls;
                        public static readonly List<Texture2D> AllCreated = new List<Texture2D>();
                        public Texture2D(int w, int h) : this(w, h, TextureFormat.RGBA32, true) {}
                        public Texture2D(int w, int h, TextureFormat fmt, bool mip) {
                            width = w; height = h; format = fmt; mipChain = mip;
                            pixels = new Color32[w * h];
                            TotalCreated++;
                            AllCreated.Add(this);
                        }
                        public Color32[] GetPixels32() {
                            getPixels32Calls++;
                            var copy = new Color32[pixels.Length];
                            Array.Copy(pixels, copy, pixels.Length);
                            return copy;
                        }
                        public void SetPixels32(Color32[] data) {
                            pixels = new Color32[data.Length];
                            Array.Copy(data, pixels, data.Length);
                        }
                        public Color[] GetPixels() {
                            var outc = new Color[pixels.Length];
                            for (int i = 0; i < pixels.Length; i++)
                                outc[i] = new Color(pixels[i].r / 255f, pixels[i].g / 255f, pixels[i].b / 255f, pixels[i].a / 255f);
                            return outc;
                        }
                        public void SetPixels(Color[] data) {
                            pixels = new Color32[data.Length];
                            for (int i = 0; i < data.Length; i++)
                                pixels[i] = new Color32(
                                    (byte)Math.Round(Clamp01(data[i].r) * 255f),
                                    (byte)Math.Round(Clamp01(data[i].g) * 255f),
                                    (byte)Math.Round(Clamp01(data[i].b) * 255f),
                                    (byte)Math.Round(Clamp01(data[i].a) * 255f));
                        }
                        static float Clamp01(float v) { return v < 0f ? 0f : (v > 1f ? 1f : v); }
                        public void Apply() { TotalApplyCalls++; }
                    }
                    public static class ImageConversion {
                        // Lossless RGBA raw container stub (width, height, rgba bytes) for roundtrip tests.
                        public static byte[] EncodeToPNG(Texture2D tex) {
                            int n = tex.width * tex.height;
                            byte[] buf = new byte[8 + n * 4];
                            BitConverter.GetBytes(tex.width).CopyTo(buf, 0);
                            BitConverter.GetBytes(tex.height).CopyTo(buf, 4);
                            for (int i = 0; i < n; i++) {
                                buf[8 + i * 4 + 0] = tex.pixels[i].r;
                                buf[8 + i * 4 + 1] = tex.pixels[i].g;
                                buf[8 + i * 4 + 2] = tex.pixels[i].b;
                                buf[8 + i * 4 + 3] = tex.pixels[i].a;
                            }
                            return buf;
                        }
                        public static bool LoadImage(Texture2D tex, byte[] data) {
                            if (data == null || data.Length < 8) return false;
                            int w = BitConverter.ToInt32(data, 0);
                            int h = BitConverter.ToInt32(data, 4);
                            if (w <= 0 || h <= 0 || data.Length != 8 + w * h * 4) return false;
                            tex.width = w; tex.height = h;
                            tex.pixels = new Color32[w * h];
                            for (int i = 0; i < w * h; i++) {
                                tex.pixels[i] = new Color32(
                                    data[8 + i * 4 + 0], data[8 + i * 4 + 1],
                                    data[8 + i * 4 + 2], data[8 + i * 4 + 3]);
                            }
                            return true;
                        }
                    }
                    public static class Debug {
                        public static void LogWarning(object msg) {}
                    }
                }
                """,
                encoding="utf-8",
            )
            (tmp / "CheckSteg.cs").write_text(
                r"""
                using System;
                using System.Collections;
                using System.Text;
                using Signalis;
                using UnityEngine;

                static class Program {
                    static void Assert(bool cond, string msg) {
                        if (!cond) throw new Exception("FAIL: " + msg);
                    }

                    // Reference implementation matching SIGNALIS's original Steganography.Encode (Color[] + BitArray + +/-0.04f).
                    static Texture2D OriginalEncode(Texture2D baseImg, string message) {
                        Texture2D outTex = new Texture2D(baseImg.width, baseImg.height);
                        byte[] msgBytes = Encoding.UTF8.GetBytes(message);
                        BitArray msgBits = new BitArray(msgBytes);
                        BitArray lenBits = new BitArray(BitConverter.GetBytes(msgBits.Length));
                        BitArray all = new BitArray(lenBits.Length + msgBits.Length);
                        for (int i = 0; i < lenBits.Length; i++) all[i] = lenBits[i];
                        for (int i = 0; i < msgBits.Length; i++) all[lenBits.Length + i] = msgBits[i];
                        Color[] px = baseImg.GetPixels();
                        int p = 0, b = 32;
                        while (p < all.Length) {
                            if (p < 32) {
                                if (all[p]) px[p].b = px[p].b < 1f ? px[p].b + 0.04f : px[p].b - 0.04f;
                                p++;
                            } else {
                                if (all[b]) px[p].r = px[p].r < 1f ? px[p].r + 0.04f : px[p].r - 0.04f;
                                if (b + 1 >= all.Length) break;
                                if (all[b + 1]) px[p].g = px[p].g < 1f ? px[p].g + 0.04f : px[p].g - 0.04f;
                                if (b + 2 >= all.Length) break;
                                if (all[b + 2]) px[p].b = px[p].b < 1f ? px[p].b + 0.04f : px[p].b - 0.04f;
                                b += 3;
                                if (b >= all.Length) break;
                                p++;
                            }
                        }
                        outTex.SetPixels(px);
                        return outTex;
                    }

                    // Reference implementation matching SIGNALIS's original Steganography.Decode (Color[] + BitArray).
                    static string OriginalDecode(Texture2D img, Texture2D baseImg) {
                        Color[] a = img.GetPixels();
                        Color[] b = baseImg.GetPixels();
                        BitArray lenBits = new BitArray(32);
                        for (int i = 0; i < 32; i++) lenBits[i] = a[i].b != b[i].b;
                        byte[] lenBytes = new byte[4];
                        lenBits.CopyTo(lenBytes, 0);
                        int bitLen = BitConverter.ToInt32(lenBytes, 0);
                        BitArray outBits = new BitArray(bitLen);
                        int p = 32, k = 0;
                        while (k < bitLen) {
                            outBits[k] = a[p].r != b[p].r;
                            if (k + 1 >= bitLen) break;
                            outBits[k + 1] = a[p].g != b[p].g;
                            if (k + 2 >= bitLen) break;
                            outBits[k + 2] = a[p].b != b[p].b;
                            k += 3;
                            p++;
                        }
                        byte[] bytes = new byte[bitLen / 8];
                        outBits.CopyTo(bytes, 0);
                        return Encoding.UTF8.GetString(bytes);
                    }

                    static int Main() {
                        // Build a realistic cover texture exercising ALL byte edge values (0, 1, 128, 244, 245, 254, 255).
                        Texture2D cover = new Texture2D(256, 256, TextureFormat.RGBA32, false);
                        byte[] edgeVals = new byte[] { 0, 1, 10, 127, 128, 244, 245, 246, 254, 255 };
                        for (int i = 0; i < cover.pixels.Length; i++) {
                            cover.pixels[i] = new Color32(
                                edgeVals[i % edgeVals.Length],
                                edgeVals[(i * 3 + 1) % edgeVals.Length],
                                edgeVals[(i * 7 + 2) % edgeVals.Length],
                                255);
                        }

                        var sb = new StringBuilder();
                        sb.Append("{\"slotID\":1,\"SaveTime\":\"2027-01-02 15:39\",\"RoomName\":\"Staff Room\",\"ints\":[");
                        for (int i = 0; i < 600; i++) { if (i > 0) sb.Append(','); sb.Append(i * 17); }
                        sb.Append("],\"strings\":[\"ELSTER-512\",\"Achtung! \u00c4\u00d6\u00dc \u65e5\u672c\u8a9e \u041f\u0440\u0438\u0432\u0435\u0442\",\"");
                        for (int i = 0; i < 4000; i++) sb.Append((char)('A' + (i % 26)));
                        sb.Append("\"]}");
                        string longJson = sb.ToString();

                        string[] payloads = new string[] {
                            "",
                            "A",
                            "{\"Loadable\":true,\"RoomName\":\"Cryogenics\"}",
                            "UTF8: \u00df \u00e4\u00f6\u00fc \u4e16\u754c \U0001F534 SIGNALIS",
                            longJson,
                        };

                        Texture2D.TotalApplyCalls = 0;
                        SaveSteganography.ClearCache();

                        for (int p = 0; p < payloads.Length; p++) {
                            string msg = payloads[p];
                            // 1. New Encode -> exact pixel-for-pixel match with Original PC Encode!
                            Texture2D fastTex = SaveSteganography.Encode(cover, msg);
                            Assert(fastTex != null, "Encode returned texture for payload " + p);
                            Assert(!fastTex.mipChain && fastTex.format == TextureFormat.RGBA32, "No mipChain, RGBA32 format");
                            Assert(Texture2D.TotalApplyCalls == 0, "Zero Texture2D.Apply() calls on Encode");

                            Texture2D origTex = OriginalEncode(cover, msg);
                            Assert(fastTex.pixels.Length == origTex.pixels.Length, "Same pixel length");
                            for (int i = 0; i < fastTex.pixels.Length; i++) {
                                Color32 fp = fastTex.pixels[i];
                                Color32 op = origTex.pixels[i];
                                if (fp.r != op.r || fp.g != op.g || fp.b != op.b || fp.a != op.a)
                                    throw new Exception("Pixel mismatch at " + i + " for payload " + p +
                                        ": fast=(" + fp.r + "," + fp.g + "," + fp.b + "," + fp.a + ") orig=(" +
                                        op.r + "," + op.g + "," + op.b + "," + op.a + ")");
                            }

                            // 2. Cross-compatibility: Original PC Decode reads our PNG, and our DecodePngBytes reads Original PC PNG!
                            Assert(OriginalDecode(fastTex, cover) == msg, "Original PC Decode reads fast Encode #" + p);
                            byte[] fastPng = ImageConversion.EncodeToPNG(fastTex);
                            SaveSteganography.DestroyIfEncodedTemp(fastTex);
                            Assert(fastTex.destroyed, "Encoded temp Texture2D destroyed immediately");

                            byte[] origPng = ImageConversion.EncodeToPNG(origTex);
                            int beforeDestroy = UnityEngine.Object.DestroyImmediateCalls;
                            string decodedFromOrig = SaveSteganography.DecodePngBytes(cover, origPng);
                            Assert(decodedFromOrig == msg, "SaveSteganography.DecodePngBytes reads PC PNG #" + p);
                            Assert(UnityEngine.Object.DestroyImmediateCalls == beforeDestroy + 1,
                                   "DecodePngBytes immediately destroys temp loaded Texture2D");
                            Assert(SaveSteganography.DecodePngBytes(cover, fastPng) == msg, "Roundtrip fast PNG #" + p);
                        }

                        // 3. Base pixel caching: cover.GetPixels32() was called ONLY ONCE across all encodes & decodes!
                        Assert(cover.getPixels32Calls == 1, "Base SaveFileImageLarge GetPixels32 cached (expected 1, got " + cover.getPixels32Calls + ")");
                        Assert(Texture2D.TotalApplyCalls == 0, "Zero Texture2D.Apply() calls across all operations");

                        // 4. DestroyIfEncodedTemp never destroys an unrelated texture.
                        Texture2D unrelated = new Texture2D(4, 4, TextureFormat.RGBA32, false);
                        SaveSteganography.DestroyIfEncodedTemp(unrelated);
                        Assert(!unrelated.destroyed, "Unrelated Texture2D is never destroyed");

                        Console.WriteLine("STEG_PARITY_OK");
                        return 0;
                    }
                }
                """,
                encoding="utf-8",
            )
            build = subprocess.run(
                [
                    str(csc), "-nologo", "-langversion:5", "-warnaserror+",
                    "-out:CheckSteg.exe", "SaveUnityStubs.cs",
                    str(ROOT / "recovered/compat/SaveSteganography.cs"),
                    "CheckSteg.cs",
                ],
                cwd=tmp, capture_output=True, text=True,
            )
            self.assertEqual(build.returncode, 0, build.stdout + build.stderr)
            cmd = [str(tmp / "CheckSteg.exe")]
            run = subprocess.run(
                cmd if os.name == "nt" else ["mono", *cmd],
                cwd=tmp, capture_output=True, text=True,
            )
            self.assertEqual(run.returncode, 0, run.stdout + run.stderr)
            self.assertIn("STEG_PARITY_OK", run.stdout)

    def test_map_save_fixes_cecil_pass_and_slot_refresh_behavior(self):
        csc = _find_csc()
        cecil = _find_cecil()
        if csc is None or cecil is None or (os.name != "nt" and not shutil.which("mono")):
            self.skipTest("requires C# 5 compiler, runtime, and Mono.Cecil")

        WORK.mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory(dir=WORK) as folder:
            tmp = Path(folder)
            shutil.copy2(cecil, tmp / "Mono.Cecil.dll")
            (tmp / "Host.cs").write_text(
                r"""
                using System;
                using System.Collections.Generic;
                using Mono.Cecil;
                using Mono.Cecil.Cil;
                namespace Repairs {
                    static class Cleanup {
                        public static void RemoveNotes(MethodDefinition m) {}
                        public static void LongBranches(MethodBody b) {}
                        public static void RemoveUnreachable(MethodDefinition m) {}
                    }
                    static class Markers {
                        public static bool IsMarkerCall(Instruction i) { return false; }
                    }
                    static class Edit {
                        public static void ReplaceRange(MethodBody b, int s, int e, Instruction[] rep, string name) {}
                    }
                    static class StackCheck {
                        public static string Check(MethodDefinition m) {
                            if (m == null || !m.HasBody) return null;
                            var body = m.Body;
                            var insns = body.Instructions;
                            var indexOf = new Dictionary<Instruction, int>(insns.Count);
                            for (int i = 0; i < insns.Count; i++) indexOf[insns[i]] = i;
                            var depthAt = new Dictionary<int, int>();
                            var work = new Queue<int>();
                            depthAt[0] = 0; work.Enqueue(0);
                            foreach (var eh in body.ExceptionHandlers) {
                                int h = indexOf[eh.HandlerStart];
                                int d = eh.HandlerType == ExceptionHandlerType.Catch ? 1 : 0;
                                if (!depthAt.ContainsKey(h)) { depthAt[h] = d; work.Enqueue(h); }
                            }
                            bool returnsVoid = m.ReturnType.FullName == "System.Void";
                            while (work.Count > 0) {
                                int idx = work.Dequeue();
                                int d = depthAt[idx];
                                var ins = insns[idx];
                                int pop = ComputePop(ins, returnsVoid);
                                int push = ComputePush(ins);
                                if (d < pop) return "underflow at IL_" + idx + " (" + ins.OpCode + ")";
                                int nextD = d - pop + push;
                                var fc = ins.OpCode.FlowControl;
                                if (fc == FlowControl.Return || fc == FlowControl.Throw) {
                                    if (fc == FlowControl.Return && nextD != 0)
                                        return "non-zero stack at ret: " + nextD;
                                    continue;
                                }
                                if (ins.OpCode == OpCodes.Endfinally) continue;
                                if (ins.OpCode == OpCodes.Leave || ins.OpCode == OpCodes.Leave_S) {
                                    int ti = indexOf[(Instruction)ins.Operand];
                                    if (!Enqueue(depthAt, work, ti, 0)) return "leave join mismatch";
                                    continue;
                                }
                                if (fc == FlowControl.Branch || fc == FlowControl.Cond_Branch) {
                                    int ti = indexOf[(Instruction)ins.Operand];
                                    if (!Enqueue(depthAt, work, ti, nextD)) return "branch join mismatch at " + ti;
                                    if (fc == FlowControl.Branch) continue;
                                }
                                if (idx + 1 < insns.Count) {
                                    if (!Enqueue(depthAt, work, idx + 1, nextD)) return "fallthrough mismatch at " + (idx + 1);
                                }
                            }
                            return null;
                        }
                        static bool Enqueue(Dictionary<int, int> map, Queue<int> q, int idx, int d) {
                            int ex;
                            if (map.TryGetValue(idx, out ex)) return ex == d;
                            map[idx] = d; q.Enqueue(idx); return true;
                        }
                        static int ComputePop(Instruction ins, bool returnsVoid) {
                            switch (ins.OpCode.StackBehaviourPop) {
                                case StackBehaviour.Pop0: return 0;
                                case StackBehaviour.Pop1:
                                case StackBehaviour.Popi:
                                case StackBehaviour.Popref: return 1;
                                case StackBehaviour.Pop1_pop1:
                                case StackBehaviour.Popi_pop1:
                                case StackBehaviour.Popi_popi:
                                case StackBehaviour.Popref_pop1:
                                case StackBehaviour.Popref_popi: return 2;
                                case StackBehaviour.Popref_popi_popi:
                                case StackBehaviour.Popref_popi_popref: return 3;
                                case StackBehaviour.Varpop:
                                    if (ins.OpCode == OpCodes.Ret) return returnsVoid ? 0 : 1;
                                    var mr = ins.Operand as IMethodSignature;
                                    if (mr == null) return 0;
                                    int n = mr.Parameters.Count;
                                    if (mr.HasThis && ins.OpCode != OpCodes.Newobj) n++;
                                    return n;
                                default: return 0;
                            }
                        }
                        static int ComputePush(Instruction ins) {
                            switch (ins.OpCode.StackBehaviourPush) {
                                case StackBehaviour.Push0: return 0;
                                case StackBehaviour.Push1:
                                case StackBehaviour.Pushi:
                                case StackBehaviour.Pushi8:
                                case StackBehaviour.Pushr4:
                                case StackBehaviour.Pushr8:
                                case StackBehaviour.Pushref: return 1;
                                case StackBehaviour.Push1_push1: return 2;
                                case StackBehaviour.Varpush:
                                    var mr = ins.Operand as IMethodSignature;
                                    if (mr == null) return 0;
                                    return mr.ReturnType.FullName == "System.Void" ? 0 : 1;
                                default: return 0;
                            }
                        }
                    }
                }
                """,
                encoding="utf-8",
            )
            # Build FmodCompat.dll with real SaveSteganography.cs + stubs
            (tmp / "UnityMini.cs").write_text(
                r"""
                using System;
                namespace UnityEngine {
                    public enum TextureFormat { RGB24 = 3, RGBA32 = 4, ARGB32 = 5 }
                    public struct Color32 {
                        public byte r, g, b, a;
                        public Color32(byte r, byte g, byte b, byte a) { this.r = r; this.g = g; this.b = b; this.a = a; }
                    }
                    public struct Rect { public Rect(float x, float y, float w, float h) {} }
                    public class Object {
                        static int s_Id = 1;
                        public int id = ++s_Id;
                        public bool destroyed;
                        public int GetInstanceID() { return id; }
                        public static bool operator ==(Object a, Object b) {
                            bool an = ReferenceEquals(a, null) || a.destroyed;
                            bool bn = ReferenceEquals(b, null) || b.destroyed;
                            return an && bn ? true : (!an && !bn && ReferenceEquals(a, b));
                        }
                        public static bool operator !=(Object a, Object b) { return !(a == b); }
                        public override bool Equals(object o) { return ReferenceEquals(this, o); }
                        public override int GetHashCode() { return id; }
                        public static int DestroyImmediateCalls;
                        public static void Destroy(Object o) { if (!ReferenceEquals(o, null)) o.destroyed = true; }
                        public static void DestroyImmediate(Object o) {
                            DestroyImmediateCalls++;
                            if (!ReferenceEquals(o, null)) o.destroyed = true;
                        }
                    }
                    public class Texture : Object { public int width; public int height; }
                    public class RenderTexture : Texture {
                        public static RenderTexture active;
                        public RenderTexture(int w, int h, int d) { width = w; height = h; }
                    }
                    public class Camera : Object {
                        public RenderTexture targetTexture;
                        public void Render() {}
                    }
                    public class Texture2D : Texture {
                        public Color32[] pixels;
                        public static int ApplyCalls;
                        public Texture2D(int w, int h) : this(w, h, TextureFormat.RGBA32, true) {}
                        public Texture2D(int w, int h, TextureFormat f, bool mip) {
                            width = w; height = h; pixels = new Color32[w * h];
                        }
                        public Color32[] GetPixels32() { return (Color32[])pixels.Clone(); }
                        public void SetPixels32(Color32[] p) { pixels = (Color32[])p.Clone(); }
                        public void ReadPixels(Rect r, int x, int y) {}
                        public void Apply() { ApplyCalls++; }
                    }
                    public static class ImageConversion {
                        public static bool ForceNullEncode;
                        public static byte[] EncodeToPNG(Texture2D t) {
                            if (ForceNullEncode) return null;
                            int n = t.width * t.height;
                            byte[] b = new byte[8 + n * 4];
                            BitConverter.GetBytes(t.width).CopyTo(b, 0);
                            BitConverter.GetBytes(t.height).CopyTo(b, 4);
                            for (int i = 0; i < n; i++) {
                                b[8 + i * 4] = t.pixels[i].r;
                                b[8 + i * 4 + 1] = t.pixels[i].g;
                                b[8 + i * 4 + 2] = t.pixels[i].b;
                                b[8 + i * 4 + 3] = t.pixels[i].a;
                            }
                            return b;
                        }
                        public static bool LoadImage(Texture2D t, byte[] b) {
                            if (b == null || b.Length < 8) return false;
                            t.width = BitConverter.ToInt32(b, 0);
                            t.height = BitConverter.ToInt32(b, 4);
                            t.pixels = new Color32[t.width * t.height];
                            for (int i = 0; i < t.pixels.Length; i++)
                                t.pixels[i] = new Color32(b[8 + i * 4], b[8 + i * 4 + 1], b[8 + i * 4 + 2], b[8 + i * 4 + 3]);
                            return true;
                        }
                    }
                    public static class JsonUtility {
                        public static string ToJson(object o) { return ((ProgressSlotBehaviour)o).jsonData; }
                        public static void FromJsonOverwrite(string json, object o) { ((ProgressSlotBehaviour)o).jsonData = json; }
                    }
                    public static class Debug { public static void LogWarning(object o) {} }
                }
                public class ProgressSlotBehaviour { public string jsonData = "{}"; }
                """,
                encoding="utf-8",
            )
            r_compat = subprocess.run(
                [
                    str(csc), "-nologo", "-langversion:5", "-warnaserror+",
                    "-target:library", "-out:FmodCompat.dll",
                    "UnityMini.cs", str(ROOT / "recovered/compat/SaveSteganography.cs"),
                ],
                cwd=tmp, capture_output=True, text=True,
            )
            self.assertEqual(r_compat.returncode, 0, r_compat.stdout + r_compat.stderr)

            # Build synthetic Assembly-CSharp.dll mirroring SIGNALIS Steganography/SaveGameScreenshotMaker/SProgress/LoadGame.
            (tmp / "GameSaveSynth.cs").write_text(
                r"""
                using System;
                using System.Collections.Generic;
                using System.IO;
                using UnityEngine;

                public class ElsterSettings {
                    public List<string> saveSlots = new List<string> { "", "", "", "", "" };
                }
                public static class PlayerState {
                    public static ElsterSettings settings = new ElsterSettings();
                }
                public class ProgressSlot {
                    public int slotID;
                    public string snapshotTag;
                }
                public class Steganography {
                    public static Texture2D Encode(Texture2D baseImg, string message) {
                        baseImg.Apply();
                        return baseImg;
                    }
                    public static string Decode(Texture2D img, Texture2D baseImg) { return "old"; }
                    public static void WriteToDisk(Texture2D img, string path) {
                        File.WriteAllBytes(path, ImageConversion.EncodeToPNG(img));
                    }
                    public static string ReadFromDisk(Texture2D baseImg, string path) {
                        if (!File.Exists(path)) return " ";
                        byte[] b = File.ReadAllBytes(path);
                        return b.Length.ToString();
                    }
                }
                public class SaveGameScreenshotMaker {
                    public Camera _camera = new Camera();
                    public string MakeScreenshot() {
                        RenderTexture rt = new RenderTexture(100, 56, 24);
                        _camera.targetTexture = rt;
                        Texture2D tex = new Texture2D(100, 56, TextureFormat.RGB24, false);
                        _camera.Render();
                        RenderTexture prev = RenderTexture.active != null ? RenderTexture.active : null;
                        RenderTexture.active = rt;
                        tex.ReadPixels(new Rect(0, 0, 100, 56), 0, 0);
                        _camera.targetTexture = null;
                        RenderTexture.active = prev;
                        UnityEngine.Object.Destroy(rt);
                        return Convert.ToBase64String(ImageConversion.EncodeToPNG(tex));
                    }
                }
                public static class SProgress {
                    public static bool initialised;
                    public static bool JASON = true;
                    public static bool fallback = false;
                    public static bool steganography = true;
                    public static ProgressSlotBehaviour progress = new ProgressSlotBehaviour();
                    public static List<ProgressSlot> saveSlots = new List<ProgressSlot>();
                    public static Texture2D steganoImage;
                    public static string RootDir;
                    public static int ReinitCalls;
                    public static int LoadAllFilesCalls;
                    public static int LoadSingleFileCalls;

                    public static void Reintialize() {
                        ReinitCalls++;
                        initialised = false;
                    }
                    public static void ResetProgress() {
                        progress = new ProgressSlotBehaviour();
                    }
                    public static void Init() {
                        if (initialised) return;
                        initialised = true;
                        saveSlots = new List<ProgressSlot>();
                        LoadSavedDataFiles();
                    }
                    public static string GetProfileFilePath(int slot) {
                        return Path.Combine(RootDir, "cargo" + slot + ".png");
                    }
                    public static void LoadSavedDataFiles() {
                        LoadAllFilesCalls++;
                        saveSlots.Clear();
                        for (int s = 0; s <= 3; s++) {
                            string p = GetProfileFilePath(s);
                            if (File.Exists(p)) saveSlots.Add(LoadSavedDataFile(p, s));
                        }
                    }
                    public static ProgressSlot LoadSavedDataFile(string path, int slotID) {
                        LoadSingleFileCalls++;
                        if (!File.Exists(path)) return null;
                        string json = Steganography.ReadFromDisk(steganoImage, path);
                        PlayerState.settings.saveSlots[slotID] = json;
                        return new ProgressSlot { slotID = slotID };
                    }
                    public static void Save(int slot) {
                        Init();
                        while (saveSlots.Count <= slot) saveSlots.Add(new ProgressSlot());
                        SaveProgressToSlot(0);
                        if (slot > 0) SaveProgressToSlot(slot);
                    }
                    public static void SaveProgressToSlot(int slot) {
                        saveSlots[slot] = new ProgressSlot { slotID = slot, snapshotTag = progress.jsonData };
                        if (!fallback) SaveSlotToFile(slot);
                    }
                    public static void SaveSlotToFile(int slot) {
                        string json = JsonUtility.ToJson(progress);
                        Steganography.WriteToDisk(Steganography.Encode(steganoImage, json), GetProfileFilePath(slot));
                    }
                    public static void DeleteSlot(int slot) {
                        Init();
                        string p = GetProfileFilePath(slot);
                        if (File.Exists(p)) File.Delete(p);
                        saveSlots[slot] = new ProgressSlot { slotID = -2 };
                    }
                    public static void Load(int slot) {
                        int idx = slot;
                        Init();
                        for (int i = 0; i < saveSlots.Count; i++) {
                            if (saveSlots[i].slotID == idx) {
                                idx = i;
                                if (saveSlots[idx].slotID == -2) { ResetProgress(); return; }
                                ResetProgress();
                                LoadSavedDataFiles();
                                if (JASON && PlayerState.settings.saveSlots[idx].StartsWith("{")) {
                                    JsonUtility.FromJsonOverwrite(PlayerState.settings.saveSlots[idx], progress);
                                    return;
                                }
                                return;
                            }
                        }
                        ResetProgress();
                    }
                }
                public class LoadGame {
                    public string lastCheckedJson;
                    public int applyCalls;
                    public void CheckSlot(int slotID) {
                        SProgress.Load(slotID);
                        lastCheckedJson = SProgress.progress.jsonData;
                    }
                    public void ApplySlots() { applyCalls++; }
                    public void ForceSlotRefresh(int slotID) {
                        SProgress.Reintialize();
                        CheckSlot(slotID);
                        ApplySlots();
                    }
                }
                """,
                encoding="utf-8",
            )
            r_game = subprocess.run(
                [
                    str(csc), "-nologo", "-langversion:5", "-target:library",
                    "-out:Assembly-CSharp.dll", "-r:FmodCompat.dll", "GameSaveSynth.cs",
                ],
                cwd=tmp, capture_output=True, text=True,
            )
            self.assertEqual(r_game.returncode, 0, r_game.stdout + r_game.stderr)

            # Apply real MapSaveFixes.RepairSaveSteganographyAndRefresh via Cecil!
            (tmp / "RunPass.cs").write_text(
                r"""
                using System;
                using System.Collections.Generic;
                using System.Reflection;
                using Mono.Cecil;
                class RunPass {
                    static int Main() {
                        var rp = new ReaderParameters();
                        var res = new DefaultAssemblyResolver();
                        res.AddSearchDirectory(".");
                        rp.AssemblyResolver = res;
                        var asm = AssemblyDefinition.ReadAssembly("Assembly-CSharp.dll", rp);
                        var log = new List<string>();
                        var errs = new List<string>();
                        var m = typeof(MapSaveFixes).GetMethod("RepairSaveSteganographyAndRefresh",
                            BindingFlags.NonPublic | BindingFlags.Static);
                        int hits = (int)m.Invoke(null, new object[] { asm.MainModule, log, errs });
                        if (errs.Count > 0 || hits < 10) {
                            Console.Error.WriteLine("hits=" + hits + " errs=" + string.Join("; ", errs));
                            return 2;
                        }
                        asm.Write("Assembly-CSharp.patched.dll");
                        asm.Dispose();
                        System.IO.File.Delete("Assembly-CSharp.dll");
                        System.IO.File.Move("Assembly-CSharp.patched.dll", "Assembly-CSharp.dll");
                        return 0;
                    }
                }
                """,
                encoding="utf-8",
            )
            r_pb = subprocess.run(
                [
                    str(csc), "-nologo", "-langversion:5", "-warnaserror+",
                    "-out:RunPass.exe", "-r:Mono.Cecil.dll",
                    "Host.cs", str(ROOT / "recovered/passes/MapSaveFixes.cs"), "RunPass.cs",
                ],
                cwd=tmp, capture_output=True, text=True,
            )
            self.assertEqual(r_pb.returncode, 0, r_pb.stdout + r_pb.stderr)
            cmd_p = [str(tmp / "RunPass.exe")]
            r_p = subprocess.run(cmd_p if os.name == "nt" else ["mono", *cmd_p], cwd=tmp, capture_output=True, text=True)
            self.assertEqual(r_p.returncode, 0, r_p.stdout + r_p.stderr)

            # Execute patched Assembly-CSharp.dll end-to-end!
            (tmp / "VerifyPatched.cs").write_text(
                r"""
                using System;
                using System.IO;
                using Signalis;
                using UnityEngine;

                class VerifyPatched {
                    static void Assert(bool c, string m) { if (!c) throw new Exception("FAIL: " + m); }
                    static int Main() {
                        string dir = Path.Combine(Environment.CurrentDirectory, "saves");
                        Directory.CreateDirectory(dir);
                        SProgress.RootDir = dir;
                        SProgress.steganoImage = new Texture2D(128, 128, TextureFormat.RGBA32, false);
                        for (int i = 0; i < SProgress.steganoImage.pixels.Length; i++)
                            SProgress.steganoImage.pixels[i] = new Color32((byte)(i & 255), (byte)((i * 3) & 255), (byte)((i * 7) & 255), 255);

                        // 1. SaveGameScreenshotMaker.MakeScreenshot destroys its temp 100x56 Texture2D!
                        int dBefore = UnityEngine.Object.DestroyImmediateCalls;
                        var maker = new SaveGameScreenshotMaker();
                        string b64 = maker.MakeScreenshot();
                        Assert(!string.IsNullOrEmpty(b64) && b64 != "NO IMAGE", "MakeScreenshot returns base64 PNG");
                        Assert(UnityEngine.Object.DestroyImmediateCalls == dBefore + 1,
                               "MakeScreenshot destroys temp 100x56 Texture2D immediately");

                        // 1b. Round-2 Finding #3: null EncodeToPNG must NOT throw and MUST still destroy the 100x56 Texture2D!
                        ImageConversion.ForceNullEncode = true;
                        int dBeforeNull = UnityEngine.Object.DestroyImmediateCalls;
                        string b64Null = maker.MakeScreenshot();
                        ImageConversion.ForceNullEncode = false;
                        Assert(b64Null == "NO IMAGE", "MakeScreenshot returns NO IMAGE sentinel when EncodeToPNG returns null");
                        Assert(UnityEngine.Object.DestroyImmediateCalls == dBeforeNull + 1,
                               "MakeScreenshot still destroys temp 100x56 Texture2D when EncodeToPNG returns null");

                        // 2. Save to slot 0 and slot 3 (sparse: slots 1 & 2 missing!) then ForceSlotRefresh(3).
                        SProgress.Init();
                        int allBefore = SProgress.LoadAllFilesCalls;
                        int singleBefore = SProgress.LoadSingleFileCalls;
                        int reinitBefore = SProgress.ReinitCalls;

                        SProgress.progress.jsonData = "{\"RoomName\":\"Staff Room\",\"SaveTime\":\"12:34\",\"Slot\":3}";
                        SProgress.SaveProgressToSlot(0);
                        SProgress.SaveProgressToSlot(3);
                        Assert(Texture2D.ApplyCalls == 0, "Zero Texture2D.Apply() calls on Save");
                        Assert(File.Exists(SProgress.GetProfileFilePath(3)), "cargo3.png written to disk");

                        var lg = new LoadGame();
                        lg.ForceSlotRefresh(3);
                        Assert(SProgress.ReinitCalls == reinitBefore, "ForceSlotRefresh(3) never calls Reintialize()");
                        Assert(SProgress.LoadAllFilesCalls == allBefore, "ForceSlotRefresh(3) never triggers full LoadSavedDataFiles()");
                        Assert(SProgress.LoadSingleFileCalls == singleBefore, "Fresh saved slot refreshed in memory with 0 PNG decodes");
                        Assert(lg.applyCalls == 1 && lg.lastCheckedJson.Contains("Staff Room"),
                               "Save/Load UI shows updated Staff Room slot accurately: " + lg.lastCheckedJson);

                        // 3. Cold reload sparse slots [0, 3] from disk via Init(), then save slot 1 & delete slots!
                        //    Regression test for Finding #2: saving slot 1 must NEVER overwrite sparse slot 3!
                        SProgress.Reintialize();
                        SProgress.LoadAllFilesCalls = 0;
                        SProgress.LoadSingleFileCalls = 0;
                        SProgress.Load(3);
                        Assert(SProgress.LoadAllFilesCalls == 1, "SProgress.Load(3) calls LoadSavedDataFiles once (via Init), never twice");
                        Assert(SProgress.saveSlots.Count == 4 &&
                               SProgress.saveSlots[0].slotID == 0 &&
                               SProgress.saveSlots[1].slotID == -2 &&
                               SProgress.saveSlots[2].slotID == -2 &&
                               SProgress.saveSlots[3].slotID == 3,
                               "LoadSavedDataFiles normalized sparse [0, 3] to slotID-indexed [0, -2, -2, 3]");
                        Assert(SProgress.progress.jsonData.Contains("Staff Room"),
                               "Sparse slot 3 loaded accurately after normalization");

                        // Save to slot 1 (without Reintialize!) and verify slot 3 stays 100% intact and loadable.
                        SProgress.progress.jsonData = "{\"RoomName\":\"Cryogenics\",\"SaveTime\":\"13:00\",\"Slot\":1}";
                        SProgress.Save(1);
                        lg.ForceSlotRefresh(1);
                        Assert(lg.lastCheckedJson.Contains("Cryogenics"), "Slot 1 saved and refreshed cleanly");
                        Assert(SProgress.saveSlots[3].slotID == 3, "Slot 3 entry preserved after saving slot 1");
                        SProgress.Load(3);
                        Assert(SProgress.progress.jsonData.Contains("Staff Room"),
                               "Slot 3 remains intact and loadable after saving slot 1 without Reintialize");

                        // Delete slot 1 and out-of-range slot 4; slot 3 must remain intact and loadable!
                        SProgress.DeleteSlot(1);
                        SProgress.DeleteSlot(4);
                        SProgress.Load(1);
                        Assert(!SProgress.progress.jsonData.Contains("Cryogenics"), "Deleted slot 1 reports no data");
                        SProgress.Load(3);
                        Assert(SProgress.progress.jsonData.Contains("Staff Room"), "Slot 3 stays intact after deleting slots 1 and 4");

                        // 4. Regression tests for failed writes (both SaveSlotToFile and SaveProgressToSlot rollback) + atomic disk safety!
                        string cargo3Path = SProgress.GetProfileFilePath(3);
                        byte[] originalCargo3Bytes = File.ReadAllBytes(cargo3Path);
                        Assert(!File.Exists(cargo3Path + ".tmp") && !File.Exists(cargo3Path + ".bak"),
                               "Clean atomic commit leaves no .tmp or .bak leftovers");

                        ProgressSlot prevSlot0 = SProgress.saveSlots[0];
                        ProgressSlot prevSlot3 = SProgress.saveSlots[3];

                        // 4a. SaveProgressToSlot with null Encode (steganoImage == null) on slot 0 AND slot 3:
                        Texture2D savedCover = SProgress.steganoImage;
                        SProgress.steganoImage = null;
                        SProgress.progress.jsonData = "{\"RoomName\":\"CORRUPT_UNSAVED_A\"}";
                        SProgress.SaveProgressToSlot(0);
                        SProgress.SaveProgressToSlot(3);
                        SProgress.steganoImage = savedCover;
                        Assert(ReferenceEquals(SProgress.saveSlots[0], prevSlot0),
                               "Failed SaveProgressToSlot(0) rolls back SProgress.saveSlots[0] to exact previous ProgressSlot");
                        Assert(ReferenceEquals(SProgress.saveSlots[3], prevSlot3),
                               "Failed SaveProgressToSlot(3) rolls back SProgress.saveSlots[3] to exact previous ProgressSlot");
                        Assert(!SaveSteganography.IsSlotFresh(0) && !SaveSteganography.IsSlotFresh(3),
                               "Failed Encode invalidates freshness for slots 0 and 3");
                        Assert(PlayerState.settings.saveSlots[3].Contains("Staff Room"),
                               "Failed Encode preserves previous in-memory slot 3 JSON");
                        lg.ForceSlotRefresh(3);
                        Assert(lg.lastCheckedJson.Contains("Staff Room") && !lg.lastCheckedJson.Contains("CORRUPT_UNSAVED_A"),
                               "ForceSlotRefresh after failed Encode shows real on-disk Staff Room save");
                        prevSlot3 = SProgress.saveSlots[3];

                        // 4b. SaveProgressToSlot with null EncodeToPNG on existing slot 3 AND empty slot 2:
                        ImageConversion.ForceNullEncode = true;
                        SProgress.progress.jsonData = "{\"RoomName\":\"CORRUPT_UNSAVED_B\"}";
                        SProgress.SaveProgressToSlot(3);
                        SProgress.SaveProgressToSlot(2);
                        ImageConversion.ForceNullEncode = false;
                        Assert(ReferenceEquals(SProgress.saveSlots[3], prevSlot3) &&
                               SProgress.saveSlots[3].snapshotTag != "{\"RoomName\":\"CORRUPT_UNSAVED_B\"}",
                               "Failed EncodeToPNG rolls back SProgress.saveSlots[3] to previous ProgressSlot");
                        Assert(SProgress.saveSlots[2].slotID == -2,
                               "Failed EncodeToPNG on empty slot 2 rolls back to -2 placeholder");
                        Assert(!SaveSteganography.IsSlotFresh(3) && !SaveSteganography.IsSlotFresh(2),
                               "Failed EncodeToPNG invalidates slot freshness");
                        Assert(PlayerState.settings.saveSlots[3].Contains("Staff Room"),
                               "Failed EncodeToPNG preserves previous slot 3 JSON");

                        // 4c. SaveProgressToSlot with IOException (non-existent dir): must roll back in-memory slot!
                        string savedRoot = SProgress.RootDir;
                        SProgress.RootDir = Path.Combine(dir, "nonexistent_dir_xyz");
                        SProgress.progress.jsonData = "{\"RoomName\":\"CORRUPT_UNSAVED_C\"}";
                        bool threw = false;
                        try { SProgress.SaveProgressToSlot(3); }
                        catch (IOException) { threw = true; }
                        SProgress.RootDir = savedRoot;
                        Assert(threw, "IO failure propagates from SaveProgressToSlot");
                        Assert(ReferenceEquals(SProgress.saveSlots[3], prevSlot3) &&
                               SProgress.saveSlots[3].snapshotTag != "{\"RoomName\":\"CORRUPT_UNSAVED_C\"}",
                               "IOException in SaveProgressToSlot rolls back SProgress.saveSlots[3] via finally");
                        Assert(!SaveSteganography.IsSlotFresh(3), "IO failure invalidates slot 3 freshness");
                        Assert(PlayerState.settings.saveSlots[3].Contains("Staff Room"),
                               "IO failure preserves previous slot 3 JSON");
                        lg.ForceSlotRefresh(3);
                        Assert(lg.lastCheckedJson.Contains("Staff Room") && !lg.lastCheckedJson.Contains("CORRUPT_UNSAVED_C"),
                               "ForceSlotRefresh after IO failure reloads real Staff Room save");
                        prevSlot3 = SProgress.saveSlots[3];

                        // 4d. Round-2 Finding #2: existing cargo3.png on disk is NEVER truncated on failed write or failed CommitTempFile!
                        // Block writing cargo3.png.tmp by creating a directory at cargo3.png.tmp so File.WriteAllBytes fails!
                        string blockingTmpDir = cargo3Path + ".tmp";
                        Directory.CreateDirectory(blockingTmpDir);
                        SProgress.progress.jsonData = "{\"RoomName\":\"MUST_NOT_TRUNCATE\"}";
                        bool blockedThrew = false;
                        try { SProgress.SaveProgressToSlot(3); }
                        catch (Exception) { blockedThrew = true; }
                        Directory.Delete(blockingTmpDir);
                        Assert(blockedThrew, "Write failure to .tmp path throws");
                        Assert(ReferenceEquals(SProgress.saveSlots[3], prevSlot3),
                               "Blocked .tmp write rolls back in-memory slot 3");
                        byte[] afterBlockedBytes = File.ReadAllBytes(cargo3Path);
                        Assert(afterBlockedBytes.Length == originalCargo3Bytes.Length,
                               "Existing cargo3.png on disk is NOT truncated when write fails");
                        for (int bi = 0; bi < originalCargo3Bytes.Length; bi++)
                            if (afterBlockedBytes[bi] != originalCargo3Bytes[bi])
                                throw new Exception("Existing cargo3.png byte corrupted at " + bi);

                        // Also test CommitTempFile backup-restore when tmpPath does not exist:
                        bool commitThrew = false;
                        try { SaveSteganography.CommitTempFile(cargo3Path + ".missing_tmp", cargo3Path); }
                        catch (Exception) { commitThrew = true; }
                        Assert(commitThrew, "CommitTempFile throws when tmpPath is missing");
                        Assert(File.Exists(cargo3Path) && File.ReadAllBytes(cargo3Path).Length == originalCargo3Bytes.Length,
                               "CommitTempFile restores original cargo3.png from backup on move failure");
                        Assert(!File.Exists(cargo3Path + ".bak"), "Backup file restored (no .bak left behind)");

                        // 4e. Interrupted commit recovery: cargo3.png missing while cargo3.png.bak holds the prior save.
                        File.Move(cargo3Path, cargo3Path + ".bak");
                        Assert(!File.Exists(cargo3Path) && File.Exists(cargo3Path + ".bak"),
                               "Simulated interrupted commit leaves only .bak");
                        SaveSteganography.ClearSlotFresh(3);
                        lg.ForceSlotRefresh(3);
                        Assert(File.Exists(cargo3Path) && !File.Exists(cargo3Path + ".bak"),
                               "ReadFromDisk recovers missing cargo3.png from .bak");
                        Assert(lg.lastCheckedJson.Contains("Staff Room") && SaveSteganography.IsSlotFresh(3),
                               "Recovered .bak decodes cleanly and marks slot 3 fresh");

                        // Directory-level recovery also restores orphaned .bak without clobbering existing saves:
                        File.Move(cargo3Path, cargo3Path + ".bak");
                        SaveSteganography.RecoverBackupsInDirectory(dir);
                        Assert(File.Exists(cargo3Path) && !File.Exists(cargo3Path + ".bak"),
                               "RecoverBackupsInDirectory restores orphaned .bak");
                        File.WriteAllBytes(cargo3Path + ".bak", new byte[] { 9, 9, 9 });
                        SaveSteganography.RecoverBackupsInDirectory(dir);
                        Assert(File.ReadAllBytes(cargo3Path).Length == originalCargo3Bytes.Length,
                               "RecoverBackupsInDirectory never clobbers an existing save when stale .bak exists");
                        File.Delete(cargo3Path + ".bak");

                        // 5. Stale single-slot refresh reads ONLY that 1 slot, never Reintialize!
                        SaveSteganography.ClearSlotFresh(3);
                        SProgress.LoadAllFilesCalls = 0;
                        SProgress.LoadSingleFileCalls = 0;
                        SProgress.ReinitCalls = 0;
                        lg.ForceSlotRefresh(3);
                        Assert(SProgress.ReinitCalls == 0 && SProgress.LoadAllFilesCalls == 0 && SProgress.LoadSingleFileCalls == 1,
                               "Stale ForceSlotRefresh(3) reloads ONLY slot 3 from disk");
                        Assert(lg.lastCheckedJson.Contains("Staff Room"), "Single-slot disk reload decoded cargo3.png cleanly");
                        Assert(SaveSteganography.IsSlotFresh(3), "Valid single-slot disk reload marks slot 3 fresh");

                        // 6. Round-2 Finding #4: Corrupted PNG decode in __RefreshSlot must NEVER mark stale data fresh!
                        File.WriteAllBytes(cargo3Path, new byte[] { 1, 2, 3, 4 });
                        SaveSteganography.ClearSlotFresh(3);
                        lg.ForceSlotRefresh(3);
                        Assert(!SaveSteganography.IsSlotFresh(3),
                               "Failed PNG decode in __RefreshSlot must NOT mark slot 3 fresh");
                        Assert(SProgress.saveSlots[3].slotID == -2,
                               "Failed PNG decode resets slot 3 entry to -2 empty placeholder");
                        Assert(PlayerState.settings.saveSlots[3] == "",
                               "Failed PNG decode clears stale JSON for slot 3");
                        Assert(!lg.lastCheckedJson.Contains("Staff Room"),
                               "ForceSlotRefresh after corrupt PNG does not display stale Staff Room data");

                        Console.WriteLine("SAVE_PASS_E2E_OK");
                        return 0;
                    }
                }
                """,
                encoding="utf-8",
            )
            r_vb = subprocess.run(
                [
                    str(csc), "-nologo", "-langversion:5", "-out:VerifyPatched.exe",
                    "-r:FmodCompat.dll", "-r:Assembly-CSharp.dll", "VerifyPatched.cs",
                ],
                cwd=tmp, capture_output=True, text=True,
            )
            self.assertEqual(r_vb.returncode, 0, r_vb.stdout + r_vb.stderr)
            cmd_v = [str(tmp / "VerifyPatched.exe")]
            r_v = subprocess.run(cmd_v if os.name == "nt" else ["mono", *cmd_v], cwd=tmp, capture_output=True, text=True)
            self.assertEqual(r_v.returncode, 0, r_v.stdout + r_v.stderr)
            self.assertIn("SAVE_PASS_E2E_OK", r_v.stdout)
