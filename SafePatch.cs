using System.Reflection;
using HarmonyLib;

namespace TAMA;

// Meitou's internals move between releases. A missing target or changed signature should
// disable one hook instead of stopping the mod from loading.
internal static class SafePatch
{
    internal static void Apply(Harmony harmony, MethodBase? target, HarmonyMethod? prefix = null,
        HarmonyMethod? postfix = null, HarmonyMethod? transpiler = null, HarmonyMethod? finalizer = null)
    {
        string name = prefix?.method?.Name ?? postfix?.method?.Name ?? transpiler?.method?.Name ??
            finalizer?.method?.Name ?? "patch";
        if (target is null)
        {
            Console.Error.WriteLine($"TAMA: could not find patch target for {name}; skipped.");
            return;
        }
        try
        {
            harmony.Patch(target, prefix: prefix, postfix: postfix, transpiler: transpiler, finalizer: finalizer);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"TAMA: could not apply patch {name}: {error.Message}");
        }
    }
}
