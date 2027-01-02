// Managed scheduling regression checks. The host supplies a synthetic clip cache
// and a deterministic Vita configuration. No samples or native mixer are used.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Radical.Fmod;
using UnityEngine;

public static class FmodSchedule
{
    sealed class Request
    {
        public FmodClipData Clip;
        public AudioClip Original;
        public AudioSource Source;
        public int Busy;
        public int Sample;
        public double Time;
        public double? End;
        public float Pitch;
        public float Volume;
        public FmodThreeBandEqData Eq;
    }

    static readonly List<Request> starts = new List<Request>();
    static readonly Dictionary<AudioSource, FmodThreeBandEqData> filters =
        new Dictionary<AudioSource, FmodThreeBandEqData>();
    static AudioClip[] clips;
    static string scenario;
    internal static int Requests { get; private set; }

    // A pooled source can be stopped and reused before we inspect the starts.
    public static void Record(AudioSource source) { Record(source, AudioSettings.dspTime); }

    public static void Record(AudioSource source, double time)
    {
        ++Requests;
        if (clips == null) return; // The separate default sweep only needs counts.
        FmodThreeBandEqData eq;
        filters.TryGetValue(source, out eq);
        int index = Array.IndexOf(clips, source.clip);
        Require(index >= 0 && source.clip != null, "unknown clip");
        starts.Add(new Request {
            Clip = FmodRuntime.Data.clips[index], Original = source.clip, Source = source,
            Busy = FmodRuntime.BusyVoices, Sample = source.timeSamples,
            Time = time, Pitch = source.pitch, Volume = source.volume, Eq = eq
        });
    }

    internal static void RecordEnd(AudioSource source, double time)
    {
        var start = starts.LastOrDefault(r => r.Source == source);
        if (start != null) start.End = time;
    }

    static void Require(bool ok, string message)
    {
        if (!ok) throw new Exception(scenario + " - " + message + " (" + Requests + " requests: " +
            string.Join(", ", starts.Take(5).Select(r => r.Clip.name)) + ")");
    }

    internal static void Tick(int frames)
    {
        for (int i = 0; i < frames; ++i)
        {
            ++Time.frameCount;
            Time.deltaTime = Time.unscaledDeltaTime = 1f / 60;
            AudioSettings.dspTime += 1.0 / 60;
            Time.unscaledTime = Time.realtimeSinceStartup = (float)AudioSettings.dspTime;
            FmodRuntime.LateTick();
        }
    }

    internal static IntPtr Start(IntPtr studio, string path, string detail = "", Action<IntPtr> configure = null)
    {
        scenario = path + detail;
        Requests = 0;
        starts.Clear();
        IntPtr handle;
        Require(FmodUnityBridge.TryCreateInstance(studio, path, out handle), "create instance");
        if (configure != null) configure(handle);
        Require(FmodNative.FMOD_Studio_EventInstance_Start(handle) == 0, "start");
        return handle;
    }

    internal static void Stop(IntPtr handle)
    {
        int before = Requests;
        Require(FmodNative.FMOD_Studio_EventInstance_Stop(handle, 1) == 0, "immediate stop");
        Require(FmodNative.FMOD_Studio_EventInstance_Release(handle) == 0, "release");
        // Give children time to retire and clear the burst coalescing window.
        Tick(60);
        Require(!FmodNative.FMOD_Studio_EventInstance_IsValid(handle), "released handle still valid");
        Require(FmodNative.LiveInstances().Count == 0, "live instances after release");
        Require(FmodRuntime.BusyVoices == 0, "busy voices after release");
        Require(Requests == before, "unexpected request during stop or cooldown");
    }

    // Expected clip families are independent of the exported selector and gate
    // tables. Water has an empty third selector. Snow and sand have no landing.
    static readonly string[] landings = {
        "Concrete", "Metal", "Water", "Carpet", "MetalGrate", "Flesh", "Ceramic",
        "Linoleum", "Concrete", "Ceramic", "Concrete", "Concrete", null, null
    };
    // With seed 173 and four Vita voices, MetalGrate01 on floor 1 and Rubber
    // on floor 10 lose before dispatch. On 11 Rubber replaces Concrete02.
    static readonly string[] steps = {
        "Base Base02 Concrete Concrete02",
        "Base Base02 Metal Rubber",
        "Water01 Water02",
        "Base Base02 Carpet01",
        "MetalGrate01 MetalGrate02 Rubber Base02",
        "WetFlesh01 WetFlesh02 Rubber",
        "Base Base02 Metal Plastic",
        "Base Base02 Rubber Plastic",
        "Base Base02 Concrete Concrete02",
        "Base Base02 Metal Plastic",
        "Base Base02 Concrete Concrete02",
        "Base Base02 Concrete Concrete02 Rubber",
        "Snow01 Snow02 Snow03",
        "Sand01 Sand02 Sand03"
    };

    // Follow the parent to the anonymous child. Several floor values share
    // clip families, so check the driven value as well as the selected clips.
    static void CheckFloor(string path, int floor)
    {
        var data = FmodRuntime.Data;
        var parent = data.events.Single(e => e.path == path);
        var child = FmodRuntime.Events[data.instruments[parent.placements.Single().instrument].@event];
        int slot = Array.FindIndex(child.Data.parameters,
            p => data.parameters[p].name == "PlayerStepFloorType_LOCAL");
        Require(slot >= 0 && child.Playing.Count == 1 && child.Playing[0].Parameter(slot) == floor,
            "wrong child floor");
    }

    static void Surfaces(IntPtr studio)
    {
        const string step = "event:/Elster/ElsterStep";
        const string land = "event:/Elster/ElsterLand";
        const string prefix = "SGNLS_PLR_Footsteps_";
        const string parameter = "PlayerStepFloorType";
        float initial, final;
        Require(FmodNative.M_System_GetParameterByName(studio, parameter, out initial, out final) == 0,
            "read " + parameter);
        for (int floor = 0; floor < steps.Length; ++floor)
        {
            string detail = " floor " + floor;
            Require(FmodNative.M_System_SetParameterByName(studio, parameter, floor, true) == 0,
                "set " + parameter + detail);
            IntPtr handle = Start(studio, land, detail);
            Tick(13);
            if (landings[floor] != null) CheckFloor(land, floor);
            Require(landings[floor] == null ? starts.Count == 0 :
                starts.Count == 1 && starts[0].Clip.name == prefix + "Land_" + landings[floor],
                "expected landing " + (landings[floor] ?? "silence"));
            Stop(handle);

            handle = Start(studio, step, detail);
            Tick(13);
            CheckFloor(step, floor);
            var layers = new HashSet<string>(steps[floor].Split(' '));
            Require(starts.Count == layers.Count, "expected " + steps[floor]);
            int active = Math.Min(4, layers.Count);
            Require(FmodRuntime.BusyVoices == active && starts.All(r => r.Busy <= 4),
                "expected " + active + " active voices with a peak of at most four");
            foreach (Request r in starts)
            {
                Require(r.Clip.name.StartsWith(prefix, StringComparison.Ordinal), "unexpected step clip");
                string layer = r.Clip.name.Substring(prefix.Length).Split('_')[0];
                Require(layers.Remove(layer), "unexpected or duplicate layer in " + steps[floor]);
                bool replaced = floor == 11 && layer == "Concrete02";
                bool playing = r.Source.isPlaying && r.Source.clip == r.Original;
                Require(playing == !replaced, "wrong active state for " + layer);
            }
            Stop(handle);
        }
        Require(FmodNative.M_System_SetParameterByName(studio, parameter, initial, true) == 0,
            "restore " + parameter);
    }

    static unsafe void ShortMenuClip(IntPtr studio)
    {
        IntPtr handle = Start(studio, "event:/UI/Options/OptionsMenuScroll");
        Tick(1);
        Require(starts.Count == 1, "expected one short scroll on the first tick");
        Request r = starts[0];
        Require(r.Clip.bank == "UI" && r.Clip.samples == 412 && r.Clip.rate == 48000 &&
            r.Sample == 0 && r.Volume > 0, "expected full 412-sample scroll");
        Require(r.Pitch > 0 && r.End.HasValue &&
            r.End.Value - r.Time + 1e-8 >= r.Clip.samples / (double)r.Clip.rate / r.Pitch,
            "scroll cut short or missing scheduled end");
        Tick(12);
        int state = -1;
        Require(FmodNative.FMOD_Studio_EventInstance_GetPlaybackState(handle, (IntPtr)(&state)) == 0 &&
            state == FmodInstance.STOPPED && starts.Count == 1, "scroll repeated or did not finish");
        Stop(handle);
    }

    static void Tune(IntPtr handle)
    {
        Require(FmodNative.M_EventInstance_SetParameterByName(handle, "tuning", 1, true) == 0, "set tuning");
    }

    static void OwlBox(IntPtr studio)
    {
        const string path = "event:/Puzzles/RES/MusicBox/OwlBox_TurnHead";
        foreach (int tuneAt in new[] { -1, 0, 60 })
        {
            IntPtr handle = Start(studio, path, " tune frame " + tuneAt, tuneAt == 0 ? (Action<IntPtr>)Tune : null);
            Tick(60);
            if (tuneAt != 0) Require(starts.Count == 0, "opened before tuning");
            if (tuneAt == 60) Tune(handle);
            Tick(120);
            Require(tuneAt < 0 ? starts.Count == 0 : starts.Count == 1 &&
                starts[0].Clip.name == "SGNLS_OBJ_RES_Owlbox_Open_NX01", "wrong open count or clip");
            Stop(handle);
        }
    }

    static void Pod(IntPtr studio)
    {
        IntPtr handle = Start(studio, "event:/Cutscenes/PEN/PEN_Intro_Pod");
        Tick(1);
        Require(starts.Count == 1 && Math.Abs(starts[0].Time - AudioSettings.dspTime) < 0.001,
            "expected immediate first pod layer");
        Tick(599);
        Require(starts.Count == 2, "expected two pod layers");
        Request first = starts[0], second = starts[1];
        Require(first.Clip.name == "SGNLS_CSC_PEN_Intro" && first.Clip == second.Clip &&
            first.Sample == 0 && second.Sample == 379200, "wrong pod clip or trim");
        Require(Math.Abs(second.Time - first.Time - 7.9) < 0.001, "pod spacing " + (second.Time - first.Time));
        Require(first.Eq != null && first.Eq.highDb == -22 && second.Eq == null, "expected filtered then dry");
        Stop(handle);
    }

    static float Gain(IntPtr handle)
    {
        float volume, gain;
        Require(FmodNative.FMOD_Studio_EventInstance_GetVolume(handle, out volume, out gain) == 0,
            "read instance gain");
        return gain;
    }

    static void Master(IntPtr studio)
    {
        IntPtr handle = Start(studio, "event:/UI/PhotoModeOn");
        IntPtr vca;
        Require(FmodNative.M_System_GetVCA(studio, "vca:/Master", out vca) == 0, "Master VCA");
        Tick(13);
        float full = Gain(handle);
        Require(full > 0 && starts.Count == 1, "expected one active UI voice");
        foreach (float level in new[] { 0.5f, 0f, 1f })
        {
            Require(FmodNative.FMOD_Studio_VCA_SetVolume(vca, level) == 0, "set Master");
            Tick(1);
            float gain = Gain(handle);
            Require(Math.Abs(gain - full * level) < 0.00001f,
                "Master " + level + " expected " + full * level + " got " + gain);
        }
        Stop(handle);
    }

    public static void Check(IntPtr studio)
    {
        clips = (AudioClip[])typeof(FmodRuntime).GetField("clips",
            BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
        var previous = FmodRuntime.TestSetSourceThreeBandEqSink;
        try
        {
            FmodRuntime.TestSetSourceThreeBandEqSink = (source, eq) => filters[source] = eq;
            Surfaces(studio);
            ShortMenuClip(studio);
            OwlBox(studio);
            Pod(studio);
            Master(studio);
        }
        finally
        {
            FmodRuntime.TestSetSourceThreeBandEqSink = previous;
            clips = null;
            filters.Clear();
        }
        Console.WriteLine("Managed schedule OK (14 step and landing surfaces, scroll, OwlBox, pod, Master)");
    }
}
