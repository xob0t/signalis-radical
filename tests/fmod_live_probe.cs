// Build alongside FmodCompat and the smoke test's numeric Unity stubs (C# 5).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Web.Script.Serialization;
using Radical.Fmod;
using UnityEngine;

static class FmodLiveProbe
{
    static void Ok(int result)
    {
        if (result != 0) throw new Exception("Managed FMOD_RESULT=" + result);
    }

    static Guid EventId(FmodEvent ev)
    {
        var bytes = new byte[16];
        Buffer.BlockCopy(ev.Data.guid, 0, bytes, 0, 16);
        return new Guid(bytes);
    }

    static unsafe string Utf8(IntPtr ptr)
    {
        if (ptr == IntPtr.Zero) throw new Exception("Missing UTF-8 string");
        byte* text = (byte*)ptr;
        for (int i = 0; i < 1024; ++i)
            if (text[i] == 0) return new string((sbyte*)text, 0, i, Encoding.UTF8);
        throw new Exception("Unterminated UTF-8 string");
    }

    static unsafe object Describe(IntPtr studio, FmodEvent ev)
    {
        Guid id = EventId(ev);
        IntPtr desc;
        if (!FmodUnityBridge.TryGetEventDescription(studio, id.ToString("B"), out desc))
            throw new Exception("Cannot resolve event " + id);
        Guid actual = Guid.Empty;
        Ok(FmodNative.FMOD_Studio_EventDescription_GetID(desc, (IntPtr)(&actual)));
        if (actual != id) throw new Exception("Wrong event for " + id);
        string path;
        int lengthMs, count;
        bool IsOneshot, Is3D, IsSnapshot, IsStream, HasCue, IsDopplerEnabled;
        int pathResult = FmodNative.M_EventDescription_GetPath(desc, out path);
        int retrieved;
        byte* buffer = stackalloc byte[1024];
        if (FmodNative.FMOD_Studio_EventDescription_GetPath(desc, (IntPtr)buffer, 1024, out retrieved) != pathResult ||
            (pathResult == 0 && (Utf8((IntPtr)buffer) != path || retrieved != Encoding.UTF8.GetByteCount(path) + 1)))
            throw new Exception("GetPath wrappers disagree for " + id);
        Ok(FmodNative.FMOD_Studio_EventDescription_GetLength(desc, out lengthMs));
        Ok(FmodNative.FMOD_Studio_EventDescription_IsOneshot(desc, out IsOneshot));
        Ok(FmodNative.FMOD_Studio_EventDescription_Is3D(desc, out Is3D));
        Ok(FmodNative.FMOD_Studio_EventDescription_IsSnapshot(desc, out IsSnapshot));
        Ok(FmodNative.FMOD_Studio_EventDescription_IsStream(desc, out IsStream));
        Ok(FmodNative.FMOD_Studio_EventDescription_HasCue(desc, out HasCue));
        Ok(FmodNative.FMOD_Studio_EventDescription_IsDopplerEnabled(desc, out IsDopplerEnabled));
        Ok(FmodNative.FMOD_Studio_EventDescription_GetParameterDescriptionCount(desc, out count));
        var parameters = new List<object>();
        for (int i = 0; i < count; ++i)
        {
            var p = new FmodParameterDescription201();
            Ok(FmodNative.FMOD_Studio_EventDescription_GetParameterDescriptionByIndex(desc, i, (IntPtr)(&p)));
            parameters.Add(new object[] { Utf8(p.name), p.flags, p.type,
                                         (double)p.minimum, (double)p.maximum, (double)p.defaultvalue });
        }
        return new { guid = id.ToString(), path, pathResult, lengthMs, IsOneshot, Is3D, IsSnapshot,
                     IsStream, HasCue, IsDopplerEnabled, parameters };
    }

    // Pin the expected categories independently of the exported placement lists.
    static readonly HashSet<string> Silent = new HashSet<string> {
        "event:/Cutscenes/END/END_Adler", "event:/Cutscenes/PEN/PEN_Intro_Music",
        "event:/Enemy/ARAR/Attack", "event:/Enemy/ARAR/Wake", "event:/Enemy/Chimera/Wake",
        "event:/Environment/Doors/EV/Silent", "event:/Music/ROT Metro Music",
        "event:/Puzzles/RES/MusicBox/OwlBox_TurnHead", "event:/UI/Options/TestSFX",
        "snapshot:/Paused", "snapshot:/Reverb EXC", "snapshot:/Reverb RES_Overflow"
    };
    static readonly HashSet<string> Delayed = new HashSet<string> {
        "event:/Ambience/HandbookAmbience", "event:/Music/LAB Chapel Music",
        "event:/Puzzles/MED/ElementalDoor/RejectCard", "event:/Puzzles/MED/Incinerator/Incinerator_OpenDoor",
        "event:/UI/MainMenuOddity"
    };

    // A fresh process gives both passes the same clocks, globals and RNG seed.
    static void Sweep(IntPtr studio, bool radio)
    {
        if (radio) Ok(FmodNative.M_System_SetParameterByName(studio, "RadioVol", 1f, true));
        int immediate = 0, delayed = 0;
        foreach (var ev in FmodRuntime.Events)
        {
            string path = ev.Data.path;
            bool station = (path.StartsWith("event:/Radio/", StringComparison.Ordinal) &&
                            path != "event:/Radio/RadioSwitch") ||
                           path == "event:/Debug/RadioTest" || path == "event:/Debug/TestEvent";
            string expected = Silent.Contains(path) || (station && !radio) ? "silent" :
                              Delayed.Contains(path) ? "delayed" : "immediate";
            IntPtr h = FmodSchedule.Start(studio, EventId(ev).ToString("B"));
            FmodSchedule.Tick(13); // First tick plus 200 ms
            bool early = FmodSchedule.Requests > 0;
            if (!early) FmodSchedule.Tick(168); // Three seconds after the first tick
            string actual = early ? "immediate" : FmodSchedule.Requests > 0 ? "delayed" : "silent";
            if (actual != expected)
                throw new Exception(path + " expected " + expected + ", got " + actual + " (radio=" + radio + ")");
            if (early) ++immediate;
            else if (FmodSchedule.Requests > 0) ++delayed;
            FmodSchedule.Stop(h);
        }
        if (immediate != (radio ? 488 : 446) || delayed != 5)
            throw new Exception("Scheduling changed: immediate=" + immediate + " delayed=" + delayed);
        Console.WriteLine("Managed requests ({0}): {1} immediate, {2} delayed, {3} silent",
            radio ? "RadioVol=1" : "defaults", immediate, delayed, FmodRuntime.Events.Length - immediate - delayed);
    }

    static unsafe int State(IntPtr handle)
    {
        int state = -1;
        Ok(FmodNative.FMOD_Studio_EventInstance_GetPlaybackState(handle, (IntPtr)(&state)));
        return state;
    }

    // Frame counts are independent of the export. Stop shortly after start,
    // past the original duration, and on both sides of the first loop edge.
    static void CheckRelease(IntPtr studio, string path, int edge, int pastEnd)
    {
        foreach (int frame in new[] { 13, pastEnd, edge - 14, edge - 8, edge - 4, edge - 1, edge, edge + 1, edge + 3 })
        {
            string detail = " release at frame " + frame;
            IntPtr handle = FmodSchedule.Start(studio, path, detail);
            FmodSchedule.Tick(frame);
            if (State(handle) != FmodInstance.PLAYING || FmodSchedule.Requests == 0)
                throw new Exception(path + detail + ": loop ended before release");
            Ok(FmodNative.FMOD_Studio_EventInstance_Stop(handle, 0)); // Allow the authored release.
            int elapsed = 0;
            // The longest release is under 112 s. Fail before the 120 s safety cutoff.
            while (State(handle) != FmodInstance.STOPPED && elapsed < 115 * 60)
            {
                FmodSchedule.Tick(1);
                ++elapsed;
            }
            if (elapsed == 0 || State(handle) != FmodInstance.STOPPED)
                throw new Exception(path + detail + ": expected a finite release, elapsed frames " + elapsed);
            FmodSchedule.Stop(handle); // Only clean up once natural completion was observed.
        }
    }

    static int Main(string[] args)
    {
        try { Run(args); return 0; }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    static void Run(string[] args)
    {
        System.Threading.Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
        SignalisFmodSetup.EnsureConfigured();
        FmodConfig.GetFsb5Key = null;
        FmodConfig.LoadEventsJson = delegate { return File.ReadAllText(args[0]); };
        FmodRuntime.TestSetSourceFiltersSink = delegate {};
        FmodRuntime.TestSetSourceThreeBandEqSink = delegate {};
        FmodRuntime.TestClearBusEffectsSink = delegate {};
        FmodRuntime.TestSetBusSink = delegate {};
        FmodRuntime.TestSetBusSendSink = delegate { return true; };
        FmodRuntime.TestSetSourceBusSink = delegate {};
        IntPtr studio, core;
        Ok(FmodUnityBridge.InitializeStudioSystem(out studio, out core, null));
        if (!FmodRuntime.IsVita || FmodRuntime.MaxStreams != 6 || FmodConfig.AbiVersion != FmodAbiVersion.V201)
            throw new Exception("Expected the Vita FMOD 2.01 configuration");

        // Numeric stand-ins ensure the managed scheduler never opens a bank.
        var field = typeof(FmodRuntime).GetField("clips", BindingFlags.NonPublic | BindingFlags.Static);
        var cache = (AudioClip[])field.GetValue(null);
        for (int i = 0; i < cache.Length; ++i)
        {
            var clip = FmodRuntime.Data.clips[i];
            cache[i] = new AudioClip { samples = clip.samples, frequency = clip.rate };
        }
        if (args[1] == "--defaults" || args[1] == "--radio") { Sweep(studio, args[1] == "--radio"); return; }
        var rows = new List<object>();
        foreach (var ev in FmodRuntime.Events) rows.Add(Describe(studio, ev));
        File.WriteAllText(args[1], new JavaScriptSerializer().Serialize(rows));
        FmodSchedule.Check(studio);
        CheckRelease(studio, "event:/Cutscenes/EXC/EXC_Gestade_Music", 10800, 11040);
        CheckRelease(studio, "event:/Cutscenes/MEM/MEM_Repair", 5400, 6779);
        CheckRelease(studio, "event:/Cutscenes/ROT/ROT_Vineta_Intro", 1248, 2219);
        CheckRelease(studio, "event:/Puzzles/DET/Elevator/ElevatorMoving", 360, 585);
        Console.WriteLine("Managed loop releases OK (36 stop positions)");
    }
}
