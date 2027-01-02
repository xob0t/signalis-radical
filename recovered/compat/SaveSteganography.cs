// Low-memory, leak-free steganography and save-slot refresh helpers for SIGNALIS.
//
// Keeps 100% binary compatibility with PC cargo*.png saves:
//   - Pixels 0..31: blue channel perturbed iff bit i of payloadBitCount is 1
//   - Pixels 32..:  R, G, B channels perturbed iff payload bit k, k+1, k+2 is 1
//   - Perturbation: v < 255 ? min(255, v + 10) : 245 (exact 8-bit quantization of +/-0.04f)
//   - Decode checks exact byte inequality against the cached base SaveFileImageLarge pixels.
//
// Uses Color32[] (2 MiB vs 8 MiB Color[]), caches base pixels once, skips mipChain and GPU
// Texture2D.Apply() uploads, and immediately destroys temporary Texture2D objects.

using System;
using System.IO;
using System.Text;
using UnityEngine;

namespace Signalis
{
    public static class SaveSteganography
    {
        static Texture2D s_CachedBaseTex;
        static int s_CachedBaseId;
        static int s_CachedBaseW;
        static int s_CachedBaseH;
        static Color32[] s_CachedBasePixels;
        static Color32[] s_EncodeScratch;

        static Texture2D s_LastEncodedTemp;
        static ulong s_FreshSlotMask;
        static bool s_LastWriteSucceeded;
        static bool s_LastReadSucceeded;

        internal static int TempCreatedForTest;
        internal static int TempDestroyedForTest;

        static byte PerturbChannel(byte v)
        {
            if (v < 255)
            {
                int next = v + 10;
                return next > 255 ? (byte)255 : (byte)next;
            }
            return (byte)245;
        }

        static Color32[] GetBasePixels32(Texture2D baseImage)
        {
            if (baseImage == null) return null;
            int id = baseImage.GetInstanceID();
            int w = baseImage.width;
            int h = baseImage.height;
            if (s_CachedBasePixels != null &&
                s_CachedBaseTex == baseImage &&
                s_CachedBaseId == id &&
                s_CachedBaseW == w &&
                s_CachedBaseH == h)
            {
                return s_CachedBasePixels;
            }
            Color32[] pixels = baseImage.GetPixels32();
            if (pixels == null) return null;
            s_CachedBaseTex = baseImage;
            s_CachedBaseId = id;
            s_CachedBaseW = w;
            s_CachedBaseH = h;
            s_CachedBasePixels = pixels;
            return pixels;
        }

        public static void ClearCache()
        {
            s_CachedBaseTex = null;
            s_CachedBaseId = 0;
            s_CachedBaseW = 0;
            s_CachedBaseH = 0;
            s_CachedBasePixels = null;
            s_EncodeScratch = null;
            s_LastEncodedTemp = null;
            s_FreshSlotMask = 0UL;
            s_LastWriteSucceeded = false;
            s_LastReadSucceeded = false;
        }

        public static void BeginWrite()
        {
            s_LastWriteSucceeded = false;
        }

        public static void MarkWriteSucceeded()
        {
            s_LastWriteSucceeded = true;
        }

        public static bool IsLastWriteSucceeded()
        {
            return s_LastWriteSucceeded;
        }

        public static bool ConsumeLastWriteSucceeded()
        {
            bool ok = s_LastWriteSucceeded;
            s_LastWriteSucceeded = false;
            return ok;
        }

        public static void BeginRead()
        {
            s_LastReadSucceeded = false;
        }

        public static bool ConsumeLastReadSucceeded()
        {
            bool ok = s_LastReadSucceeded;
            s_LastReadSucceeded = false;
            return ok;
        }

        public static string MakeTempPath(string destPath)
        {
            return string.IsNullOrEmpty(destPath) ? "" : (destPath + ".tmp");
        }

        // Recovers an interrupted commit where destPath was moved to destPath.bak before
        // installing tmpPath (e.g., power loss or failed rollback between the two renames).
        public static void RecoverBackupIfMissing(string destPath)
        {
            if (string.IsNullOrEmpty(destPath)) return;
            try
            {
                if (File.Exists(destPath)) return;
                string backupPath = destPath + ".bak";
                if (File.Exists(backupPath))
                    File.Move(backupPath, destPath);
            }
            catch { }
        }

        // Recovers any orphaned *.bak save files in dirPath before enumerating slots.
        public static void RecoverBackupsInDirectory(string dirPath)
        {
            if (string.IsNullOrEmpty(dirPath)) return;
            try
            {
                if (!Directory.Exists(dirPath)) return;
                string[] backups = Directory.GetFiles(dirPath, "*.bak");
                if (backups == null) return;
                for (int i = 0; i < backups.Length; i++)
                {
                    string bak = backups[i];
                    if (string.IsNullOrEmpty(bak) || bak.Length <= 4) continue;
                    string orig = bak.Substring(0, bak.Length - 4);
                    try
                    {
                        if (!File.Exists(orig))
                            File.Move(bak, orig);
                    }
                    catch { }
                }
            }
            catch { }
        }

        // Replaces destPath from fully-written tmpPath without ever truncating destPath first.
        // Uses a same-directory backup rename when destPath already exists and restores it on error.
        public static void CommitTempFile(string tmpPath, string destPath)
        {
            if (string.IsNullOrEmpty(tmpPath) || string.IsNullOrEmpty(destPath))
                throw new ArgumentException("Invalid save path");
            RecoverBackupIfMissing(destPath);
            if (!File.Exists(destPath))
            {
                File.Move(tmpPath, destPath);
                return;
            }
            string backupPath = destPath + ".bak";
            if (File.Exists(backupPath))
                File.Delete(backupPath);
            File.Move(destPath, backupPath);
            bool moved = false;
            try
            {
                File.Move(tmpPath, destPath);
                moved = true;
            }
            finally
            {
                if (!moved)
                {
                    try
                    {
                        if (!File.Exists(destPath) && File.Exists(backupPath))
                            File.Move(backupPath, destPath);
                    }
                    catch (Exception ex)
                    {
                        Debug.LogWarning("SaveSteganography: backup restore deferred for " + destPath + ": " + ex.Message);
                    }
                }
            }
            try
            {
                if (File.Exists(backupPath))
                    File.Delete(backupPath);
            }
            catch { }
        }

        public static void CleanupTempIfFailed(string tmpPath)
        {
            if (s_LastWriteSucceeded || string.IsNullOrEmpty(tmpPath)) return;
            try
            {
                if (File.Exists(tmpPath))
                    File.Delete(tmpPath);
            }
            catch { }
        }

        public static string EncodeScreenshotToBase64(Texture2D tex)
        {
            if (tex == null) return "NO IMAGE";
            byte[] png = null;
            try
            {
                png = ImageConversion.EncodeToPNG(tex);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(tex);
                TempDestroyedForTest++;
            }
            if (png == null || png.Length == 0) return "NO IMAGE";
            return Convert.ToBase64String(png);
        }

        public static void MarkSlotFresh(int slotID)
        {
            if (slotID >= 0 && slotID < 64)
                s_FreshSlotMask |= (1UL << slotID);
        }

        public static void ClearSlotFresh(int slotID)
        {
            if (slotID >= 0 && slotID < 64)
                s_FreshSlotMask &= ~(1UL << slotID);
        }

        public static void InvalidateFreshSlots()
        {
            s_FreshSlotMask = 0UL;
        }

        public static bool IsSlotFresh(int slotID)
        {
            return slotID >= 0 && slotID < 64 && (s_FreshSlotMask & (1UL << slotID)) != 0UL;
        }

        public static Texture2D Encode(Texture2D baseImage, string message)
        {
            s_LastWriteSucceeded = false;
            if (baseImage == null) return null;
            if (message == null) message = "";

            int w = baseImage.width;
            int h = baseImage.height;
            Color32[] basePixels = GetBasePixels32(baseImage);
            if (basePixels == null || basePixels.Length < 32) return null;

            byte[] msgBytes = Encoding.UTF8.GetBytes(message);
            int bitCount = msgBytes.Length * 8;
            int totalBits = 32 + bitCount;
            int neededPixels = 32 + ((bitCount + 2) / 3);
            if (basePixels.Length * 3 < totalBits || basePixels.Length < neededPixels)
            {
                Debug.LogWarning("Too much data for image. Use a larger image.\nImage Size: " +
                                 (basePixels.Length * 3) + "\nMessage Size: " + totalBits);
                return null;
            }

            if (s_EncodeScratch == null || s_EncodeScratch.Length != basePixels.Length)
                s_EncodeScratch = new Color32[basePixels.Length];
            Array.Copy(basePixels, s_EncodeScratch, basePixels.Length);

            for (int i = 0; i < 32; i++)
            {
                if (((bitCount >> i) & 1) != 0)
                {
                    Color32 px = s_EncodeScratch[i];
                    px.b = PerturbChannel(px.b);
                    s_EncodeScratch[i] = px;
                }
            }

            int pixelIdx = 32;
            int bitIdx = 0;
            while (bitIdx < bitCount)
            {
                Color32 px = s_EncodeScratch[pixelIdx];
                if (((msgBytes[bitIdx >> 3] >> (bitIdx & 7)) & 1) != 0)
                    px.r = PerturbChannel(px.r);
                bitIdx++;
                if (bitIdx < bitCount)
                {
                    if (((msgBytes[bitIdx >> 3] >> (bitIdx & 7)) & 1) != 0)
                        px.g = PerturbChannel(px.g);
                    bitIdx++;
                    if (bitIdx < bitCount)
                    {
                        if (((msgBytes[bitIdx >> 3] >> (bitIdx & 7)) & 1) != 0)
                            px.b = PerturbChannel(px.b);
                        bitIdx++;
                    }
                }
                s_EncodeScratch[pixelIdx] = px;
                pixelIdx++;
            }

            // mipChain=false and NEVER call Apply(): ImageConversion.EncodeToPNG reads CPU pixels directly.
            Texture2D tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
            TempCreatedForTest++;
            tex.SetPixels32(s_EncodeScratch);
            s_LastEncodedTemp = tex;
            return tex;
        }

        public static void DestroyIfEncodedTemp(Texture2D tex)
        {
            if (tex != null && object.ReferenceEquals(tex, s_LastEncodedTemp))
            {
                s_LastEncodedTemp = null;
                UnityEngine.Object.DestroyImmediate(tex);
                TempDestroyedForTest++;
            }
        }

        public static string Decode(Texture2D image, Texture2D baseImage)
        {
            s_LastReadSucceeded = false;
            if (image == null || baseImage == null) return " ";
            Color32[] basePixels = GetBasePixels32(baseImage);
            Color32[] imgPixels = image.GetPixels32();
            if (basePixels == null || imgPixels == null || basePixels.Length < 32 || imgPixels.Length < 32)
                return " ";

            int bitCount = 0;
            for (int i = 0; i < 32; i++)
            {
                if (imgPixels[i].b != basePixels[i].b)
                    bitCount |= (1 << i);
            }
            if (bitCount == 0)
            {
                s_LastReadSucceeded = true;
                return "";
            }
            if (bitCount < 0 || (bitCount & 7) != 0) return " ";

            int maxPixels = imgPixels.Length < basePixels.Length ? imgPixels.Length : basePixels.Length;
            int maxBits = (maxPixels - 32) * 3;
            if (bitCount > maxBits) return " ";

            int byteCount = bitCount >> 3;
            byte[] bytes = new byte[byteCount];
            int pixelIdx = 32;
            int bitIdx = 0;
            while (bitIdx < bitCount)
            {
                Color32 ip = imgPixels[pixelIdx];
                Color32 bp = basePixels[pixelIdx];
                if (ip.r != bp.r)
                {
                    int bi = bitIdx >> 3;
                    if (bi < byteCount) bytes[bi] |= (byte)(1 << (bitIdx & 7));
                }
                bitIdx++;
                if (bitIdx < bitCount)
                {
                    if (ip.g != bp.g)
                    {
                        int bi = bitIdx >> 3;
                        if (bi < byteCount) bytes[bi] |= (byte)(1 << (bitIdx & 7));
                    }
                    bitIdx++;
                    if (bitIdx < bitCount)
                    {
                        if (ip.b != bp.b)
                        {
                            int bi = bitIdx >> 3;
                            if (bi < byteCount) bytes[bi] |= (byte)(1 << (bitIdx & 7));
                        }
                        bitIdx++;
                    }
                }
                pixelIdx++;
            }
            s_LastReadSucceeded = true;
            return Encoding.UTF8.GetString(bytes);
        }

        public static string DecodePngBytes(Texture2D baseImage, byte[] pngBytes)
        {
            s_LastReadSucceeded = false;
            if (baseImage == null || pngBytes == null || pngBytes.Length == 0) return " ";
            Texture2D loaded = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            TempCreatedForTest++;
            try
            {
                if (!ImageConversion.LoadImage(loaded, pngBytes))
                    return " ";
                return Decode(loaded, baseImage);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(loaded);
                TempDestroyedForTest++;
            }
        }
    }
}
