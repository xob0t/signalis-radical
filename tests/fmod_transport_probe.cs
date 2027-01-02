// The input and output are numeric transport observations. No bank or mixer is used.
using System;
using System.Collections.Generic;
using System.Web.Script.Serialization;
using Radical.Fmod;

static class FmodTransportProbe
{
    static int Position(IntPtr instance)
    {
        int position;
        FmodLiveProbe.Ok(FmodNative.FMOD_Studio_EventInstance_GetTimelinePosition(instance, out position));
        return position;
    }

    static int Main(string[] args)
    {
        try
        {
            IntPtr studio = FmodLiveProbe.Initialize(args[0]);
            var results = new List<object>();
            for (int i = 1; i < args.Length; i += 4)
            {
                string path = args[i];
                int releaseMs = int.Parse(args[i + 1]);
                int priorWraps = int.Parse(args[i + 2]);
                bool shortWindow = args[i + 3] == "edge";
                IntPtr handle = FmodSchedule.Start(studio, path);
                int release = -1, position = 0, sinceRelease = 0;
                var wraps = new List<int[]>();
                for (int frame = 0; frame < 185 * 60; ++frame)
                {
                    FmodSchedule.Tick(1);
                    int state = FmodLiveProbe.State(handle);
                    if (state == FmodInstance.STOPPED) break;
                    int previous = position;
                    position = Position(handle);
                    // Ignore small position corrections during crossfades.
                    if (previous - position > 5000) wraps.Add(new[] { previous, position });
                    if (release >= 0 && shortWindow && ++sinceRelease == 60) break;
                    if (release == -1 && wraps.Count == priorWraps && position >= releaseMs)
                    {
                        if (state != FmodInstance.PLAYING) throw new Exception(path + " ended before release");
                        release = position;
                        FmodLiveProbe.Ok(FmodNative.FMOD_Studio_EventInstance_Stop(handle, 0));
                    }
                }
                if (release < 0 || (shortWindow ? sinceRelease != 60 : FmodLiveProbe.State(handle) != FmodInstance.STOPPED))
                    throw new Exception(path + " did not complete observation for release " + releaseMs);
                results.Add(new { release, wraps, position });
                FmodSchedule.Stop(handle);
            }
            Console.WriteLine(new JavaScriptSerializer().Serialize(results));
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }
}
