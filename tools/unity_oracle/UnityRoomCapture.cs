// Include in an authorized Unity development project. The route driver calls
// StartCoroutine(UnityRoomCapture.Record(...)) on its target frame, passing
// the observed room/menu identifiers and the active player's Character Root.
// Run once per case. The destination is the port's gitignored work directory.
#if DEVELOPMENT_BUILD || UNITY_EDITOR
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEngine;
using UnityEngine.SceneManagement;

public static class UnityRoomCapture
{
    [Serializable]
    private class Metadata
    {
        public string platform = "unity";
        public string scene, room_env, menu;
        public string @case;
        public int shot_frame;
        public float game_time, unscaled_time, realtime;
        public string random_state_json;
        public bool has_main_camera;
        public Vector3 camera_position;
        public Quaternion camera_rotation;
    }

    // Some stripped players omit Random.state. Leave that measurement absent
    // rather than advancing the generator to sample it.
    private static string ReadRandomState()
    {
        var state = typeof(UnityEngine.Random).GetProperty("state");
        if (state == null || !state.CanRead) return null;
        var value = state.GetValue(null, null);
        return value == null ? null : JsonUtility.ToJson(value);
    }

    private static readonly string[] Bones = {
        "hips", "spine", "head", "upper_arm_L", "forearm_L", "hand_L",
        "upper_arm_R", "forearm_R", "hand_R", "thigh_L", "thigh_R"
    };

    private static string BodyPose(Transform player, int frame)
    {
        if (!player || player.name != "Character Root")
            throw new ArgumentException("Expected the player's Character Root");
        if (!player.gameObject.activeInHierarchy)
            throw new InvalidOperationException("Character Root is inactive in the hierarchy");
        var samples = new Dictionary<string, Transform>();
        foreach (var bone in player.GetComponentsInChildren<Transform>(false))
        {
            if (Array.IndexOf(Bones, bone.name) < 0) continue;
            Transform hips = bone;
            while (hips && hips != player && hips.name != "hips") hips = hips.parent;
            if (!hips || !hips.parent || hips.name != "hips" || hips.parent.name != "Root") continue;
            samples.Add(bone.name, bone);
        }
        var lines = new StringBuilder();
        foreach (string name in Bones)
        {
            Transform bone;
            if (!samples.TryGetValue(name, out bone))
                throw new InvalidOperationException("Character Root missing active bone: " + name);
            Vector3 p = bone.position;
            Quaternion q = bone.rotation;
            lines.AppendFormat(CultureInfo.InvariantCulture,
                "{0} BODYPOSE 1 {1} ({2:R},{3:R},{4:R}) ({5:R},{6:R},{7:R},{8:R})\n",
                frame, name, p.x, p.y, p.z, q.x, q.y, q.z, q.w);
        }
        return lines.ToString();
    }

    public static IEnumerator Record(string portRoot, string caseName, string roomEnv,
                                     string menu, Transform player)
    {
        if (String.IsNullOrEmpty(caseName) || !System.Text.RegularExpressions.Regex.IsMatch(
                caseName, @"\A[a-z0-9-]+\z"))
            throw new ArgumentException("Expected a room suite case name");
        string parent = Path.Combine(portRoot, "work", "unity-oracle", "incoming");
        string dest = Path.Combine(parent, caseName);
        if (Directory.Exists(dest)) throw new IOException("Capture already exists");
        yield return new WaitForEndOfFrame();
        if (Screen.width != 960 || Screen.height != 544)
            throw new InvalidOperationException("Capture requires a 960x544 backbuffer");

        var info = new Metadata {
            @case = caseName, scene = SceneManager.GetActiveScene().name,
            room_env = roomEnv ?? "", menu = menu ?? "", shot_frame = Time.frameCount,
            game_time = Time.time, unscaled_time = Time.unscaledTime, realtime = Time.realtimeSinceStartup,
            random_state_json = ReadRandomState()
        };
        var camera = Camera.main;
        if (camera)
        {
            info.has_main_camera = true;
            info.camera_position = camera.transform.position;
            info.camera_rotation = camera.transform.rotation;
        }
        string pose = String.IsNullOrEmpty(roomEnv) ? null : BodyPose(player, info.shot_frame);
        var texture = new Texture2D(960, 544, TextureFormat.RGB24, false);
        RenderTexture previous = RenderTexture.active;
        byte[] png;
        try
        {
            RenderTexture.active = null;
            texture.ReadPixels(new Rect(0, 0, 960, 544), 0, 0, false);
            png = texture.EncodeToPNG();
        }
        finally
        {
            RenderTexture.active = previous;
            UnityEngine.Object.Destroy(texture);
        }
        string temp = Path.Combine(parent, Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(temp);
            File.WriteAllBytes(Path.Combine(temp, "screenshot.png"), png);
            if (pose != null) File.WriteAllText(Path.Combine(temp, "bodypose.txt"), pose);
            File.WriteAllText(Path.Combine(temp, "capture.json"), JsonUtility.ToJson(info, true));
            Directory.Move(temp, dest);
        }
        catch
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, true);
            throw;
        }
    }
}
#endif
