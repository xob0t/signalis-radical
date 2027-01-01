// Zero-gap C# 5 bridge backing Rewind-gapped FMODUnity.* methods in FMODUnity.dll.
// Compiled into FmodCompat alongside Radical's shared tools/fmod/compat/*.cs; no compile-time
// dependency on FMODUnity.dll (all FMOD handles cross as IntPtr, matching single-field handle structs).

using System;
using System.Collections.Generic;
using UnityEngine;

namespace Radical.Fmod
{
    public static unsafe class FmodUnityBridge
    {
        const int OK = 0;

        public static void DestroyStaleComponents(Component[] existing)
        {
            if (existing == null) return;
            for (int i = 0; i < existing.Length; i++)
            {
                Component c = existing[i];
                if (c != null && c.gameObject != null)
                    UnityEngine.Object.DestroyImmediate(c.gameObject);
            }
        }

        public static GameObject CreateRuntimeManagerHost()
        {
            GameObject go = new GameObject("FMOD.UnityIntegration.RuntimeManager");
            if (Application.isPlaying)
                UnityEngine.Object.DontDestroyOnLoad(go);
            go.hideFlags = HideFlags.HideAndDontSave;
            return go;
        }

        public static int InitializeStudioSystem(
            out IntPtr studioSystemHandle,
            out IntPtr coreSystemHandle,
            string encryptionKey)
        {
            SignalisFmodSetup.EnsureConfigured();

            int rc = FmodNative.FMOD_Studio_System_Create(out studioSystemHandle, 0u);
            if (rc != OK)
            {
                coreSystemHandle = IntPtr.Zero;
                return rc;
            }

            rc = FmodNative.FMOD_Studio_System_GetCoreSystem(studioSystemHandle, out coreSystemHandle);
            if (rc != OK) return rc;

            if (!string.IsNullOrEmpty(encryptionKey))
                FmodRuntime.ApplyFsb5Key(encryptionKey);

            rc = FmodNative.FMOD_Studio_System_Initialize(studioSystemHandle, 1024, 0u, 0u, IntPtr.Zero);
            if (rc == OK)
                SignalisFmodSetup.PreserveIntroRelease(FmodRuntime.Events, FmodRuntime.MaxStreams);
            return rc;
        }

        public static void LoadBankList(
            IEnumerable<string> banks,
            bool autoSampleLoad,
            List<string> sampleLoadRequests,
            Action<string, bool> loadBank,
            IntPtr studioSystemHandle)
        {
            if (banks == null || loadBank == null) return;

            var names = new List<string>();
            foreach (string bankName in banks)
            {
                if (!string.IsNullOrEmpty(bankName))
                    names.Add(bankName);
            }

            if (autoSampleLoad && sampleLoadRequests != null)
            {
                for (int i = 0; i < names.Count; i++)
                    sampleLoadRequests.Add(names[i]);
            }

            for (int i = 0; i < names.Count; i++)
            {
                try
                {
                    loadBank(names[i], false);
                }
                catch (Exception ex)
                {
                    Debug.LogException(ex);
                }
            }

            if (studioSystemHandle != IntPtr.Zero)
                FmodNative.FMOD_Studio_System_FlushSampleLoading(studioSystemHandle);
        }

        public static void LoadBanksFromLoader(
            List<string> banks,
            bool preloadSamples,
            Action<string, bool> loadBank,
            Action waitForAllLoads)
        {
            if (banks == null || loadBank == null) return;
            for (int i = 0; i < banks.Count; i++)
            {
                string bankName = banks[i];
                if (string.IsNullOrEmpty(bankName)) continue;
                try
                {
                    loadBank(bankName, preloadSamples);
                }
                catch (Exception ex)
                {
                    Debug.LogException(ex);
                }
            }
            if (waitForAllLoads != null) waitForAllLoads();
        }

        public static void UnloadBankHandle(IntPtr bankHandle)
        {
            if (bankHandle != IntPtr.Zero)
                FmodNative.FMOD_Studio_Bank_Unload(bankHandle);
        }

        public static void LoadBankSampleData(IntPtr bankHandle, string bankName)
        {
            if (bankHandle == IntPtr.Zero) return;
            int rc = FmodNative.FMOD_Studio_Bank_LoadSampleData(bankHandle);
            if (rc != OK)
                Debug.LogWarning("[FMOD] Loading sample data failed for bank '" + (bankName ?? "") + "': " + rc);
        }

        public static void DrawDebugOverlay(int windowID)
        {
            // Debug overlay is disabled on Radical runtime builds.
        }

        public static bool TryGetEventDescription(IntPtr studioSystemHandle, string path, out IntPtr descHandle)
        {
            descHandle = IntPtr.Zero;
            if (string.IsNullOrEmpty(path)) return false;

            int rc;
            if (path[0] == '{')
            {
                FmodGuidData guid = new FmodGuidData();
                rc = FmodNative.M_ParseID(path, (IntPtr)(&guid));
                if (rc != OK) return false;
                rc = FmodNative.FMOD_Studio_System_GetEventByID(studioSystemHandle, (IntPtr)(&guid), out descHandle);
            }
            else
            {
                rc = FmodNative.M_System_GetEvent(studioSystemHandle, path, out descHandle);
            }
            return rc == OK && descHandle != IntPtr.Zero;
        }

        public static bool TryCreateInstance(IntPtr studioSystemHandle, string path, out IntPtr instHandle)
        {
            instHandle = IntPtr.Zero;
            IntPtr descHandle;
            if (!TryGetEventDescription(studioSystemHandle, path, out descHandle))
                return false;
            int rc = FmodNative.FMOD_Studio_EventDescription_CreateInstance(descHandle, out instHandle);
            return rc == OK && instHandle != IntPtr.Zero;
        }

        static FmodVector ToFmodVector(Vector3 v)
        {
            return new FmodVector { x = v.x, y = v.y, z = v.z };
        }

        static FmodAttributes BuildAttributes(Vector3 pos, Vector3 vel, Vector3 forward, Vector3 up)
        {
            return new FmodAttributes
            {
                position = ToFmodVector(pos),
                velocity = ToFmodVector(vel),
                forward = ToFmodVector(forward),
                up = ToFmodVector(up),
            };
        }

        public static void SetInstance3DAttributesPosition(IntPtr instHandle, Vector3 position)
        {
            if (instHandle == IntPtr.Zero) return;
            FmodAttributes attrs = BuildAttributes(position, Vector3.zero, Vector3.forward, Vector3.up);
            FmodNative.FMOD_Studio_EventInstance_Set3DAttributes(instHandle, (IntPtr)(&attrs));
        }

        public static void SetInstance3DAttributes(IntPtr instHandle, Transform transform, Rigidbody rigidBody)
        {
            if (instHandle == IntPtr.Zero) return;
            Vector3 pos = transform != null ? transform.position : Vector3.zero;
            Vector3 fwd = transform != null ? transform.forward : Vector3.forward;
            Vector3 up = transform != null ? transform.up : Vector3.up;
            Vector3 vel = rigidBody != null ? rigidBody.velocity : Vector3.zero;
            FmodAttributes attrs = BuildAttributes(pos, vel, fwd, up);
            FmodNative.FMOD_Studio_EventInstance_Set3DAttributes(instHandle, (IntPtr)(&attrs));
        }

        public static void SetInstance3DAttributes2D(IntPtr instHandle, Transform transform, Rigidbody2D rigidBody2D)
        {
            if (instHandle == IntPtr.Zero) return;
            Vector3 pos = transform != null ? transform.position : Vector3.zero;
            Vector3 fwd = transform != null ? transform.forward : Vector3.forward;
            Vector3 up = transform != null ? transform.up : Vector3.up;
            Vector3 vel = Vector3.zero;
            if (rigidBody2D != null)
            {
                Vector2 v2 = rigidBody2D.velocity;
                vel = new Vector3(v2.x, v2.y, 0f);
            }
            FmodAttributes attrs = BuildAttributes(pos, vel, fwd, up);
            FmodNative.FMOD_Studio_EventInstance_Set3DAttributes(instHandle, (IntPtr)(&attrs));
        }

        public static void PlayOneShotByPath(IntPtr studioSystemHandle, string path, Vector3 position)
        {
            IntPtr instHandle;
            if (!TryCreateInstance(studioSystemHandle, path, out instHandle))
            {
                Debug.LogWarning("[FMOD] Event not found: " + (path ?? ""));
                return;
            }
            SetInstance3DAttributesPosition(instHandle, position);
            FmodNative.FMOD_Studio_EventInstance_Start(instHandle);
            FmodNative.FMOD_Studio_EventInstance_Release(instHandle);
        }

        public static void PlayOneShotByGuid(IntPtr studioSystemHandle, Guid guid, Vector3 position)
        {
            byte[] b = guid.ToByteArray();
            FmodGuidData g = new FmodGuidData
            {
                Data1 = BitConverter.ToInt32(b, 0),
                Data2 = BitConverter.ToInt32(b, 4),
                Data3 = BitConverter.ToInt32(b, 8),
                Data4 = BitConverter.ToInt32(b, 12),
            };
            IntPtr descHandle;
            if (FmodNative.FMOD_Studio_System_GetEventByID(studioSystemHandle, (IntPtr)(&g), out descHandle) != OK ||
                descHandle == IntPtr.Zero)
            {
                Debug.LogWarning("[FMOD] Event not found: " + guid.ToString());
                return;
            }
            IntPtr instHandle;
            if (FmodNative.FMOD_Studio_EventDescription_CreateInstance(descHandle, out instHandle) != OK ||
                instHandle == IntPtr.Zero)
                return;
            SetInstance3DAttributesPosition(instHandle, position);
            FmodNative.FMOD_Studio_EventInstance_Start(instHandle);
            FmodNative.FMOD_Studio_EventInstance_Release(instHandle);
        }

        public static void StartAndRelease(IntPtr instHandle)
        {
            if (instHandle == IntPtr.Zero) return;
            FmodNative.FMOD_Studio_EventInstance_Start(instHandle);
            FmodNative.FMOD_Studio_EventInstance_Release(instHandle);
        }

        public static void TriggerGlobalParameter(
            IntPtr studioSystemHandle,
            string parameterName,
            uint idData1,
            uint idData2,
            float value)
        {
            if (string.IsNullOrEmpty(parameterName)) return;
            int rc = -1;
            if (idData1 != 0u || idData2 != 0u)
            {
                FmodParameterId pid = new FmodParameterId { data1 = idData1, data2 = idData2 };
                rc = FmodNative.FMOD_Studio_System_SetParameterByID(studioSystemHandle, (IntPtr)(&pid), value, false);
            }
            if (rc != OK)
            {
                rc = FmodNative.M_System_SetParameterByName(studioSystemHandle, parameterName, value, false);
            }
            if (rc != OK)
            {
                Debug.LogError("[FMOD] StudioGlobalParameterTrigger failed to set parameter " +
                               parameterName + " : result = " + rc);
            }
        }

        public static void SetInstanceParameter(
            IntPtr instHandle,
            string parameterName,
            uint idData1,
            uint idData2,
            float value)
        {
            if (instHandle == IntPtr.Zero) return;
            int rc = -1;
            if (idData1 != 0u || idData2 != 0u)
            {
                FmodParameterId pid = new FmodParameterId { data1 = idData1, data2 = idData2 };
                rc = FmodNative.FMOD_Studio_EventInstance_SetParameterByID(instHandle, (IntPtr)(&pid), value, false);
            }
            if (rc != OK && !string.IsNullOrEmpty(parameterName))
            {
                FmodNative.M_EventInstance_SetParameterByName(instHandle, parameterName, value, false);
            }
        }

        public static void SetVolumeAndStart(IntPtr instHandle, float volume)
        {
            if (instHandle == IntPtr.Zero) return;
            FmodNative.FMOD_Studio_EventInstance_SetVolume(instHandle, volume);
            FmodNative.FMOD_Studio_EventInstance_Start(instHandle);
        }
    }
}
