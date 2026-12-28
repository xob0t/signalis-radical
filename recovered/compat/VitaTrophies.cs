// Clean-room MIT PS Vita trophy bridge for SIGNALIS (SGNL00001_00, Steam app 1262350).
// Strict C# 5 compatible; compiled into FmodCompat with zero compile-time dependency on
// Assembly-CSharp (binds GlobalStats and FileBasedPrefs via reflection at runtime).
//
// Maps all 13 SIGNALIS achievement internal IDs (matching shipped PS4 PSAchievements IDs 0..12
// and trophies.lock; ID 0 is Platinum "all"/ACH_13) to Radical's native SceNpTrophy icalls
// (Radical.Trophy.Available / Radical.Trophy.Unlock).
//
// All Radical.Trophy icalls are wrapped in try/catch (including MissingMethodException) and
// gated by Available() so older PC builds, PC runs without RADICAL_TROPHIES_TEST=1, and
// .NET Framework offline tests never crash or spam logs.

using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Radical
{
    public static class Trophy
    {
        [MethodImpl(MethodImplOptions.InternalCall)]
        public static extern bool Unlock(int trophyId);

        [MethodImpl(MethodImplOptions.InternalCall)]
        public static extern bool Available();
    }
}

namespace Signalis
{
    public static class VitaTrophies
    {
        public const int TrophyCount = 13;

        // Index 0..12 matches the shipped PS4 PSAchievements trophy IDs and trophies.lock.
        static readonly string[] InternalIds =
        {
            "all", // 0  - Platinum (ACH_13)
            "pen", // 1  - ACH_1
            "det", // 2  - ACH_2
            "med", // 3  - ACH_3
            "res", // 4  - ACH_4
            "lab", // 5  - ACH_5
            "mem", // 6  - ACH_6
            "end", // 7  - ACH_7
            "die", // 8  - ACH_8
            "gun", // 9  - ACH_9
            "rfl", // 10 - ACH_10
            "bad", // 11 - ACH_11
            "hrd", // 12 - ACH_12
        };

        const BindingFlags StaticFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

        static readonly bool[] s_Unlocked = new bool[TrophyCount];
        static bool s_Installed;
        static bool s_HookedGlobalStats;
        static bool s_IcallMissing;

        static bool s_ReflectionLookedUp;
        static Type s_GlobalStatsType;
        static MethodInfo s_LoadAchsMethod;
        static MethodInfo s_GetBoolMethod;

        // Optional hooks for offline C# unit tests (always null in production).
        internal static Func<bool> TestAvailableOverride;
        internal static Func<int, bool> TestUnlockOverride;

        public static int MapAchievementId(string internalId)
        {
            if (string.IsNullOrEmpty(internalId)) return -1;
            string key = internalId.Trim().ToLowerInvariant();
            switch (key)
            {
                case "all": return 0;
                case "pen": return 1;
                case "det": return 2;
                case "med": return 3;
                case "res": return 4;
                case "lab": return 5;
                case "mem": return 6;
                case "end": return 7;
                case "die": return 8;
                case "gun": return 9;
                case "rfl": return 10;
                case "bad": return 11;
                case "hrd": return 12;
                default: return -1;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static bool AvailableCore()
        {
            return Radical.Trophy.Available();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static bool UnlockCore(int trophyId)
        {
            return Radical.Trophy.Unlock(trophyId);
        }

        public static bool Available()
        {
            Func<bool> testAvail = TestAvailableOverride;
            if (testAvail != null) return testAvail();
            if (s_IcallMissing) return false;
            try
            {
                return AvailableCore();
            }
            catch (MissingMethodException)
            {
                s_IcallMissing = true;
                return false;
            }
            catch
            {
                return false;
            }
        }

        public static bool Unlock(int trophyId)
        {
            if (trophyId < 0 || trophyId >= TrophyCount) return false;
            if (s_Unlocked[trophyId]) return true;
            if (!Available()) return false;

            bool ok = false;
            Func<int, bool> testUnlock = TestUnlockOverride;
            if (testUnlock != null)
            {
                ok = testUnlock(trophyId);
            }
            else if (!s_IcallMissing)
            {
                try
                {
                    ok = UnlockCore(trophyId);
                }
                catch (MissingMethodException)
                {
                    s_IcallMissing = true;
                    return false;
                }
                catch
                {
                    return false;
                }
            }

            if (ok) s_Unlocked[trophyId] = true;
            return ok;
        }

        public static bool UnlockByInternalId(string internalId)
        {
            int trophyId = MapAchievementId(internalId);
            if (trophyId < 0) return false;
            bool ok = Unlock(trophyId);
            if (trophyId > 0 && AllRegularUnlocked())
                Unlock(0);
            return ok;
        }

        static bool AllRegularUnlocked()
        {
            for (int i = 1; i < TrophyCount; i++)
            {
                if (!s_Unlocked[i]) return false;
            }
            return true;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void OnBeforeSceneLoad()
        {
            EnsureInitialized();
        }

        public static void EnsureInitialized()
        {
            if (s_Installed) return;
            if (!Available()) return;
            s_Installed = true;

            SceneManager.sceneLoaded += OnSceneLoaded;
            TryHookGlobalStats();
            SyncFromPrefs();
        }

        static void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            if (!Available()) return;
            if (!s_HookedGlobalStats) TryHookGlobalStats();
            SyncFromPrefs();
        }

        static void OnAchievementWon(string internalId)
        {
            try
            {
                UnlockByInternalId(internalId);
            }
            catch
            {
                // Never break achievement updates if trophy dispatch throws.
            }
        }

        static void LookupGameTypes()
        {
            if (s_ReflectionLookedUp && s_GlobalStatsType != null && s_GetBoolMethod != null)
                return;
            s_ReflectionLookedUp = true;

            if (s_GlobalStatsType == null)
                s_GlobalStatsType = FindGameType("GlobalStats");
            if (s_GlobalStatsType != null && s_LoadAchsMethod == null)
                s_LoadAchsMethod = s_GlobalStatsType.GetMethod("LoadAchs", StaticFlags, null, Type.EmptyTypes, null);

            if (s_GetBoolMethod == null)
            {
                Type fbpType = FindGameType("FileBasedPrefs");
                if (fbpType != null)
                {
                    s_GetBoolMethod = fbpType.GetMethod(
                        "GetBool",
                        StaticFlags,
                        null,
                        new Type[] { typeof(string), typeof(bool) },
                        null);
                }
            }
        }

        static void TryHookGlobalStats()
        {
            if (s_HookedGlobalStats) return;
            try
            {
                LookupGameTypes();
                if (s_GlobalStatsType == null) return;

                EventInfo ev = s_GlobalStatsType.GetEvent("onAchievement", StaticFlags);
                Type delegateType = ev != null ? ev.EventHandlerType : null;
                if (delegateType == null)
                    delegateType = s_GlobalStatsType.GetNestedType("achievementWon", BindingFlags.Public | BindingFlags.NonPublic);
                if (delegateType == null) return;

                MethodInfo handler = typeof(VitaTrophies).GetMethod(
                    "OnAchievementWon",
                    StaticFlags,
                    null,
                    new Type[] { typeof(string) },
                    null);
                if (handler == null) return;

                Delegate del = Delegate.CreateDelegate(delegateType, handler, false);
                if (del == null) return;

                MethodInfo addMethod = ev != null ? ev.GetAddMethod(true) : null;
                if (addMethod == null)
                    addMethod = s_GlobalStatsType.GetMethod("add_onAchievement", StaticFlags, null, new Type[] { delegateType }, null);
                if (addMethod == null) return;

                addMethod.Invoke(null, new object[] { del });
                s_HookedGlobalStats = true;
            }
            catch
            {
                // Keep gameplay unaffected if reflection binding fails.
            }
        }

        // Backfills any already-earned ach_* entries from FileBasedPrefs after calling GlobalStats.LoadAchs().
        // Session deduplication (s_Unlocked) + Radical's native SceNpTrophy worker prevent duplicate toasts.
        public static void SyncFromPrefs()
        {
            if (!Available()) return;
            try
            {
                LookupGameTypes();
                if (s_LoadAchsMethod != null)
                    s_LoadAchsMethod.Invoke(null, null);
                if (s_GetBoolMethod == null) return;

                int earnedRegular = 0;
                for (int id = 1; id < TrophyCount; id++)
                {
                    if (s_Unlocked[id])
                    {
                        earnedRegular++;
                        continue;
                    }
                    if (ReadPrefBool("ach_" + InternalIds[id]))
                    {
                        earnedRegular++;
                        Unlock(id);
                    }
                }

                if (earnedRegular == TrophyCount - 1 || ReadPrefBool("ach_all"))
                    Unlock(0);
            }
            catch
            {
                // Never break save loading or scene transitions if prefs sync fails.
            }
        }

        static bool ReadPrefBool(string key)
        {
            if (s_GetBoolMethod == null) return false;
            try
            {
                object res = s_GetBoolMethod.Invoke(null, new object[] { key, false });
                return res is bool && (bool)res;
            }
            catch
            {
                return false;
            }
        }

        static Type FindGameType(string fullName)
        {
            return Type.GetType(fullName + ", Assembly-CSharp", false)
                ?? Type.GetType(fullName + ", Assembly-CSharp-firstpass", false)
                ?? Type.GetType(fullName, false);
        }

        internal static void ResetForTests()
        {
            for (int i = 0; i < s_Unlocked.Length; i++) s_Unlocked[i] = false;
            s_Installed = false;
            s_HookedGlobalStats = false;
            s_IcallMissing = false;
            s_ReflectionLookedUp = false;
            s_GlobalStatsType = null;
            s_LoadAchsMethod = null;
            s_GetBoolMethod = null;
            TestAvailableOverride = null;
            TestUnlockOverride = null;
        }
    }
}
