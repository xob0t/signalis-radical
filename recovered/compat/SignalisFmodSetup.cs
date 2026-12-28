// SIGNALIS-specific FMOD Studio 2.01.09 runtime configuration for Radical's shared FmodCompat (C# 5).
// Configures ABI version, bus classification for SIGNALIS's 32-bus hierarchy, and safe reflection
// lookup of FMODUnity.Settings.EncryptionKey without a compile-time circular reference to FMODUnity.dll.

using System;
using System.Reflection;
using UnityEngine;

namespace Radical.Fmod
{
    public static class SignalisFmodSetup
    {
        static bool configured;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void OnBeforeSceneLoad()
        {
            EnsureConfigured();
        }

        public static void EnsureConfigured()
        {
            if (configured) return;
            configured = true;

            // SIGNALIS ships FMOD Studio 2.01.09 (FMT 0x87; PARAMETER_DESCRIPTION has no trailing guid).
            FmodConfig.AbiVersion = FmodAbiVersion.V201;
            FmodConfig.EnvPrefix = "SIGNALIS_FMOD_";
            FmodConfig.LogTag = "SIGNALIS_FMOD";
            FmodConfig.ClassifyBus = ClassifyBus;
            FmodConfig.GetFsb5Key = ReadEncryptionKey;

            // In Vita's lean mixer with reverb off there are no sends to refresh.
            // Update and LateTick still run every frame and rebuild dirty buses.
            FmodConfig.SkipCleanBusUpdates = delegate
            {
                return FmodRuntime.IsVita && FmodRuntime.Lean && FmodRuntime.ReverbsOff;
            };

            Signalis.VitaRuntime.EnsureInitialized();
        }

        // SIGNALIS 32-bus hierarchy:
        //   bus:/Music (+ Ambience, Combat, Cutscenes, Room)        -> Music (Tier 0/1)
        //   bus:/Radio (+ Static, Stations, Stations/Distortion)    -> PlayerFeedback (Tier 2; gameplay + FFT tap)
        //   bus:/UI                                                 -> PlayerFeedback (Tier 2)
        //   bus:/SFX/Cutscenes                                      -> PlayerFeedback (Tier 2)
        //   bus:/SFX/Environment                                    -> Environment (Tier 4; Vita stream cap)
        //   bus:/SFX (+ Combat/*), bus:/EnemyPresence, bus:/Reverb  -> None (Active SFX, Tier 3)
        public static FmodBusCategory ClassifyBus(string path, FmodBusCategory parentCategory)
        {
            if (((parentCategory & FmodBusCategory.Music) != 0) || IsBusPath(path, "bus:/Music"))
                return FmodBusCategory.Music;

            if (((parentCategory & FmodBusCategory.PlayerFeedback) != 0) ||
                IsBusPath(path, "bus:/Radio") ||
                IsBusPath(path, "bus:/UI") ||
                IsBusPath(path, "bus:/SFX/Cutscenes"))
                return FmodBusCategory.PlayerFeedback;

            if (((parentCategory & FmodBusCategory.Environment) != 0) ||
                IsBusPath(path, "bus:/SFX/Environment") ||
                IsBusPath(path, "bus:/Ambience"))
                return FmodBusCategory.Environment;

            return FmodBusCategory.None;
        }

        static bool IsBusPath(string path, string prefix)
        {
            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(prefix)) return false;
            if (string.Equals(path, prefix, StringComparison.OrdinalIgnoreCase)) return true;
            return path.Length > prefix.Length &&
                   path[prefix.Length] == '/' &&
                   path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        // Reads FMODUnity.Settings.Instance.EncryptionKey via reflection so FmodCompat does not
        // reference FMODUnity.dll. Never logs or prints the key.
        static string ReadEncryptionKey()
        {
            try
            {
                Type settingsType = FindFmodSettingsType();
                if (settingsType == null) return null;

                object settings = null;
                PropertyInfo instanceProp = settingsType.GetProperty(
                    "Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (instanceProp != null)
                {
                    settings = instanceProp.GetValue(null, null);
                }
                else
                {
                    MethodInfo getter = settingsType.GetMethod(
                        "get_Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    if (getter != null) settings = getter.Invoke(null, null);
                }

                if (settings == null)
                {
                    settings = Resources.Load("FMODStudioSettings");
                }
                if (settings == null) return null;

                FieldInfo keyField = settingsType.GetField(
                    "EncryptionKey", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (keyField == null) return null;

                string key = keyField.GetValue(settings) as string;
                return string.IsNullOrEmpty(key) ? null : key;
            }
            catch (Exception)
            {
                return null;
            }
        }

        static Type FindFmodSettingsType()
        {
            return Type.GetType("FMODUnity.Settings, FMODUnity", false)
                ?? Type.GetType("FMODUnity.Settings, Assembly-CSharp", false)
                ?? Type.GetType("FMODUnity.Settings, Assembly-CSharp-firstpass", false);
        }
    }
}
