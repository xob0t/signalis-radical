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
    public static void Ok(int result)
    {
        if (result != 0) throw new Exception("Managed FMOD_RESULT=" + result);
    }

    public static Guid EventId(FmodEvent ev)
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
            parameters.Add(Fields(p));
        }
        return new { guid = id.ToString(), path, pathResult, lengthMs, IsOneshot, Is3D, IsSnapshot,
                     IsStream, HasCue, IsDopplerEnabled, parameters };
    }

    const string LabEvent = "8ccc903e-9d02-4bd8-a02d-efc65a1cf45d";

    static object[] Fields(FmodParameterDescription201 p)
    {
        return new object[] { Utf8(p.name), p.flags, p.type,
                              (double)p.minimum, (double)p.maximum, (double)p.defaultvalue };
    }

    // Compare the two address modes locally. The port's opaque parameter IDs
    // need to round-trip, but have no numeric relationship to Studio's IDs.
    static unsafe object[] Lookup(IntPtr h, bool system, FmodParameterDescription201 p)
    {
        var results = new List<object>();
        var id = p.id;
        IntPtr pid = (IntPtr)(&id);
        foreach (bool byName in new[] { true, false })
        {
            var q = new FmodParameterDescription201();
            IntPtr dest = (IntPtr)(&q);
            int code = system
                ? byName ? FmodNative.M_System_GetParameterDescriptionByName(h, Utf8(p.name), dest)
                         : FmodNative.FMOD_Studio_System_GetParameterDescriptionByID(h, pid, dest)
                : byName ? FmodNative.M_EventDescription_GetParameterDescriptionByName(h, Utf8(p.name), dest)
                         : FmodNative.FMOD_Studio_EventDescription_GetParameterDescriptionByID(h, pid, dest);
            results.Add(code);
            if (code != 0) continue;
            if (q.id.data1 != id.data1 || q.id.data2 != id.data2)
                throw new Exception("ID mismatch for " + Utf8(p.name));
            results.Add(Fields(q));
        }
        return results.ToArray();
    }

    static unsafe object[] Read(IntPtr h, bool system, FmodParameterDescription201 p)
    {
        var id = p.id;
        IntPtr pid = (IntPtr)(&id);
        float a, b, c, d;
        string name = Utf8(p.name);
        int named = system ? FmodNative.M_System_GetParameterByName(h, name, out a, out b)
                           : FmodNative.M_EventInstance_GetParameterByName(h, name, out a, out b);
        int indexed = system ? FmodNative.FMOD_Studio_System_GetParameterByID(h, pid, out c, out d)
                             : FmodNative.FMOD_Studio_EventInstance_GetParameterByID(h, pid, out c, out d);
        if (named != indexed || (named == 0 && (a != c || b != d)))
            throw new Exception("Getters disagree for " + name + " (system=" + system + ")");
        return named == 0 ? new object[] { named, (double)a, (double)b } : new object[] { named };
    }

    static unsafe int Write(IntPtr h, bool system, FmodParameterDescription201 p, bool byName, float value)
    {
        var id = p.id;
        IntPtr pid = (IntPtr)(&id);
        if (system)
            return byName ? FmodNative.M_System_SetParameterByName(h, Utf8(p.name), value, true)
                          : FmodNative.FMOD_Studio_System_SetParameterByID(h, pid, value, true);
        return byName ? FmodNative.M_EventInstance_SetParameterByName(h, Utf8(p.name), value, true)
                      : FmodNative.FMOD_Studio_EventInstance_SetParameterByID(h, pid, value, true);
    }

    static object Trace(IntPtr studio, IntPtr desc, IntPtr instance, FmodParameterDescription201 p)
    {
        bool system = instance == IntPtr.Zero;
        IntPtr h = system ? studio : instance;
        var row = new Dictionary<string, object>();
        row["system"] = Lookup(studio, true, p);
        row["initial"] = Read(h, system, p);
        if (!system) row["event"] = Lookup(desc, false, p);
        var steps = new List<object>();
        foreach (float v in new[] { p.minimum - 1, p.maximum + 1, p.minimum, p.maximum, p.minimum + 0.75f, p.defaultvalue })
        {
            var step = new List<object> { Write(h, system, p, steps.Count % 2 != 0, v), Read(h, system, p) };
            if (!system && (p.flags & 4) != 0) step.Add(Read(studio, true, p));
            steps.Add(step);
        }
        row["writes"] = steps;
        if (!system)
        {
            float other = p.defaultvalue == p.maximum ? p.minimum : p.maximum;
            var cross = new List<object> { Write(studio, true, p, false, other), Read(studio, true, p), Read(h, false, p) };
            if ((p.flags & 4) != 0)
            {
                IntPtr fresh;
                Ok(FmodNative.FMOD_Studio_EventDescription_CreateInstance(desc, out fresh));
                try { cross.Add(Read(fresh, false, p)); }
                finally { Ok(FmodNative.FMOD_Studio_EventInstance_Release(fresh)); }
            }
            row["cross"] = cross;
            row["restore"] = new object[] { Write(studio, true, p, true, p.defaultvalue), Read(studio, true, p) };
        }
        return row;
    }

    static unsafe object Instances(IntPtr studio)
    {
        var rows = new Dictionary<string, object>();
        var globals = new Dictionary<string, object>();
        int count;
        Ok(FmodNative.FMOD_Studio_System_GetParameterDescriptionCount(studio, out count));
        foreach (var param in FmodRuntime.Data.parameters)
        {
            if (!param.global) continue;
            var p = new FmodParameterDescription201();
            Ok(FmodNative.M_System_GetParameterDescriptionByName(studio, param.name, (IntPtr)(&p)));
            globals.Add(param.name, Trace(studio, IntPtr.Zero, IntPtr.Zero, p));
        }
        if (globals.Count != count) throw new Exception("Wrong global count");
        rows.Add("system", globals);
        foreach (var ev in FmodRuntime.Events)
        {
            string guid = EventId(ev).ToString();
            IntPtr desc, h;
            if (!FmodUnityBridge.TryGetEventDescription(studio, "{" + guid + "}", out desc))
                throw new Exception("Missing event " + guid);
            Ok(FmodNative.FMOD_Studio_EventDescription_CreateInstance(desc, out h));
            try
            {
                int position;
                bool paused, virtualized;
                Ok(FmodNative.FMOD_Studio_EventInstance_GetTimelinePosition(h, out position));
                Ok(FmodNative.FMOD_Studio_EventInstance_GetPaused(h, out paused));
                Ok(FmodNative.FMOD_Studio_EventInstance_IsVirtual(h, out virtualized));
                var row = new Dictionary<string, object> {
                    { "GetPlaybackState", State(h) }, { "GetTimelinePosition", position },
                    { "GetPaused", paused ? 1 : 0 }, { "IsVirtual", virtualized ? 1 : 0 }
                };
                Ok(FmodNative.FMOD_Studio_EventDescription_GetParameterDescriptionCount(desc, out count));
                for (int i = 0; i < count; ++i)
                {
                    var p = new FmodParameterDescription201();
                    Ok(FmodNative.FMOD_Studio_EventDescription_GetParameterDescriptionByIndex(desc, i, (IntPtr)(&p)));
                    row.Add(i + " " + Utf8(p.name), Trace(studio, desc, h, p));
                }
                if (guid == LabEvent)
                {
                    var p = new FmodParameterDescription201();
                    Ok(FmodNative.M_System_GetParameterDescriptionByName(studio, "VoicePitch", (IntPtr)(&p)));
                    row.Add("unrelated", Trace(studio, desc, h, p));
                }
                rows.Add(guid, row);
            }
            finally { Ok(FmodNative.FMOD_Studio_EventInstance_Release(h)); }
        }
        if (FmodSchedule.Requests != 0) throw new Exception("Unexpected playback");
        return rows;
    }

    static object Observe(IntPtr studio, IntPtr h)
    {
        if (State(h) != FmodInstance.STOPPED || FmodSchedule.Requests != 0)
            throw new Exception("Unexpected playback in parameter update");
        float a, b, c, d, e, f;
        Ok(FmodNative.M_System_GetParameterByName(studio, "ElsterHealth", out a, out b));
        Ok(FmodNative.M_EventInstance_GetParameterByName(h, "ElsterHealth", out c, out d));
        Ok(FmodNative.M_EventInstance_GetParameterByName(h, "Chimera", out e, out f));
        return new[] { new[] { a, b }, new[] { c, d }, new[] { e, f } };
    }

    static object ParameterUpdates(IntPtr studio)
    {
        IntPtr h;
        if (!FmodUnityBridge.TryCreateInstance(studio, "{" + LabEvent + "}", out h))
            throw new Exception("Missing LAB event");
        try
        {
            var steps = new List<object> { Observe(studio, h) };
            foreach (var values in new[] { new[] { 50.75f, 0.75f }, new[] { 50f, 1f }, new[] { 100f, 0f } })
            {
                Ok(FmodNative.M_System_SetParameterByName(studio, "ElsterHealth", values[0], true));
                Ok(FmodNative.M_EventInstance_SetParameterByName(h, "Chimera", values[1], true));
                steps.Add(Observe(studio, h));
                ++Time.frameCount;
                Ok(FmodNative.FMOD_Studio_System_Update(studio));
                steps.Add(Observe(studio, h));
            }
            return steps;
        }
        finally { Ok(FmodNative.FMOD_Studio_EventInstance_Release(h)); }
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

    public static unsafe int State(IntPtr handle)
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

    public static IntPtr Initialize(string events)
    {
        System.Threading.Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
        SignalisFmodSetup.EnsureConfigured();
        FmodConfig.GetFsb5Key = null;
        FmodConfig.LoadEventsJson = delegate { return File.ReadAllText(events); };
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
        return studio;
    }

    static void Run(string[] args)
    {
        IntPtr studio = Initialize(args[0]);
        if (args[1] == "--instances" || args[1] == "--updates")
        {
            object trace = args[1] == "--instances" ? Instances(studio) : ParameterUpdates(studio);
            File.WriteAllText(args[2], new JavaScriptSerializer().Serialize(trace));
            return;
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
