using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;

return;

[SupportedOSPlatform("browser")]
public static partial class SignalisExports
{
    [JSExport]
    public static int Recover(string dir, string work, string targets)
    {
        // BootFixes supplies the entire rotation check. Recovering it first
        // expands the bitwise expression beyond the browser heap.
        return BrowserIl2Cpp.Recover(dir + "/GameAssembly.dll", dir + "/global-metadata.dat",
            dir + "/unity-2020.3.49f1-windows-x64.sig", work, "2020.3.36f1",
            targets.TrimStart('!').Split(',', StringSplitOptions.RemoveEmptyEntries), targets.StartsWith('!'),
            replacedByPort: method => method.DeclaringType.Assembly.Name == "Assembly-CSharp"
                && method.DeclaringType.Namespace == "Rotorz.Tile" && method.DeclaringType.Name == "OrientationUtility"
                && method.Name == "HasRotationalSymmetry" && method.IsStatic && method.Parameters.Length == 2);
    }

    [JSExport]
    public static int Translate(string dir, string work, string output, string calls, string classes)
    {
        var steps = System.Text.Json.JsonSerializer.Deserialize<BrowserIl2Cpp.Step[]>(
            File.ReadAllText(dir + "/steps.json"));
        var recovered = dir + "/assemblies";
        var il = work + "/il";
        Directory.CreateDirectory(il);
        foreach (var file in Directory.GetFiles(recovered, "*.dll"))
            File.Copy(file, Path.Combine(il, Path.GetFileName(file)), true);
        return BrowserIl2Cpp.Build(steps, recovered, il, dir + "/bcl", dir + "/compat", null,
                                  output, calls, classes, trimReflection: false);
    }
}
