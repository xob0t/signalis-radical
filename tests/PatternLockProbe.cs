using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using Mono.Cecil;
using UnityEngine;

namespace UnityEngine
{
    public class Material {}
    public class Renderer { public Material material { get; set; } }
    public class MeshRenderer : Renderer {}
    public class GameObject { public bool Active; public void SetActive(bool active) { Active = active; } }
    public struct Vector3 {}
    public class WaitForSeconds { public float Time; public WaitForSeconds(float time) { Time = time; } }
    public class Coroutine {}
    public class MonoBehaviour
    {
        public IEnumerator Pending;
        public Coroutine StartCoroutine(IEnumerator routine) { Pending = routine; return null; }
    }
}
namespace UnityEngine.Events
{
    public class UnityEvent { public int Calls; public void Invoke() { ++Calls; } }
}
namespace Sirenix.OdinInspector
{
    public class SerializedMonoBehaviour : MonoBehaviour {}
}
namespace FMODUnity
{
    public static class RuntimeManager
    {
        public static int Clicks;
        public static void PlayOneShot(string sound, Vector3 position) { ++Clicks; }
    }
}

class PatternProbe
{
    // Retain only the lock and its coroutine. Redirect external dependencies
    // to this harness and load the result in memory. The tested method bodies are unchanged.
    static Type Isolate(string path)
    {
        using (var module = ModuleDefinition.ReadModule(path))
        using (var image = new MemoryStream())
        {
            var t = module.GetType("LAB_PatternLock");
            var scope = module.ImportReference(typeof(MonoBehaviour)).Scope;
            foreach (var r in module.GetTypeReferences())
                if (r.Namespace == "UnityEngine" || r.Namespace == "UnityEngine.Events" ||
                    r.Namespace == "Sirenix.OdinInspector" || r.Namespace == "FMODUnity")
                    r.Scope = scope;
            t.Interfaces.Clear();
            foreach (var m in t.Methods.Where(m => m.Name == "Start" || m.Name == "ApplyPattern" ||
                                                   m.Name == "ReadPuzzle").ToArray())
                t.Methods.Remove(m);
            foreach (var f in t.Fields.Where(f => f.Name == "pond" || f.Name == "pattern").ToArray())
                t.Fields.Remove(f);
            t.NestedTypes.Remove(t.NestedTypes.Single(n => n.Name == "patterns"));
            var routines = t.Methods.Concat(t.NestedTypes.SelectMany(n => n.Methods));
            foreach (var m in routines)
                if (m.Body.Instructions.Any(i => i.Operand is MethodReference &&
                    ((MethodReference)i.Operand).DeclaringType.Name == "__Rewind"))
                    throw new InvalidOperationException("Unrepaired pattern lock method: " + m.FullName);
            for (int k = module.Types.Count - 1; k >= 0; --k)
                if (module.Types[k] != t && module.Types[k].Name != "<Module>")
                    module.Types.RemoveAt(k);
            module.Assembly.CustomAttributes.Clear();
            module.CustomAttributes.Clear();
            module.Assembly.Name.Name = "PatternLockProbe";
            module.Write(image);
            return Assembly.Load(image.ToArray()).GetType(t.FullName, true);
        }
    }

    static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }

    static void Wait(IEnumerator routine, string stage)
    {
        Check(routine.MoveNext() && routine.Current is WaitForSeconds &&
              ((WaitForSeconds)routine.Current).Time == 0.1f, stage + " should yield for 0.1s");
    }

    static int Main(string[] args)
    {
        try { Run(args[0]); return 0; }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    static void Run(string path)
    {
        var t = Isolate(path);
        var host = (MonoBehaviour)Activator.CreateInstance(t);
        var states = (bool[,])t.GetField("states").GetValue(host);
        var busy = (bool[,])t.GetField("busy", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(host);
        var goal = (bool[,])t.GetField("solution").GetValue(host);
        var buttons = (MeshRenderer[,])t.GetField("Buttons").GetValue(host);
        var lights = (GameObject[,])t.GetField("Lights").GetValue(host);
        var on = new Material();
        var off = new Material();
        var solved = new UnityEngine.Events.UnityEvent();
        t.GetField("On").SetValue(host, on);
        t.GetField("Off").SetValue(host, off);
        t.GetField("onSolved").SetValue(host, solved);
        Func<int, IEnumerator> press = button => {
            host.Pending = null;
            t.GetMethod("toggleButton").Invoke(host, new object[] { button });
            return host.Pending;
        };

        // Asymmetric synthetic goal. Introduce exactly one mismatch at a
        // time so skipping any cell or transposing the grid fails the test.
        var expected = new bool[3,3];
        for (int n = 0; n < 9; n++)
        {
            int x = n % 3, y = n / 3;
            buttons[x,y] = new MeshRenderer();
            lights[x,y] = new GameObject();
            bool bit = expected[x,y] = goal[x,y] = n == 1 || n == 5 || n == 6;
            t.GetMethod("setButtonState").Invoke(host, new object[] { x, y, bit });
        }
        int clicks = 0;
        for (int n = 0; n < 9; n++)
        for (int pass = 0; pass < 2; pass++)
        {
            int x = n % 3, y = n / 3;
            string label = "button " + n + ", pass " + pass + ": ";
            var routine = press(n);
            Wait(routine, label + "press");
            Check(busy[x,y] && states[x,y] == expected[x,y], label + "debounce before toggle");
            Check(!press(n).MoveNext(), label + "duplicate press before click");
            Wait(routine, label + "toggle");
            expected[x,y] = !expected[x,y];
            Check(!press(n).MoveNext(), label + "duplicate press after click");
            ++clicks;
            Check(FMODUnity.RuntimeManager.Clicks == clicks, label + "click count");
            for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
            {
                bool bit = expected[i,j];
                Check(busy[i,j] == (i == x && j == y), label + "busy cell");
                Check(states[i,j] == bit && buttons[i,j].material == (bit ? on : off) &&
                      lights[i,j].Active == bit, label + "state/material/light at " + i + "," + j);
            }
            Check((bool)t.GetField("solved").GetValue(host) == (pass == 1), label + "solution");
            Check(solved.Calls == n, label + "premature callback");
            Check(!routine.MoveNext() && !busy[x,y], label + "release");
            Check(solved.Calls == n + pass, label + "callback count");
        }
    }
}
