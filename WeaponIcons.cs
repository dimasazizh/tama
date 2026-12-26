using HarmonyLib;
using Meitou.Data.Gameplay;
using Meitou.Modding;

namespace TAMA;

internal static class WeaponIcons
{
    private const string RecordSuffix = "-TAMA.mod";
    private static string modFolder = "";

    public static void Install(ModContext context)
    {
        modFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(context.Folder));
        SafePatch.Apply(context.Harmony, 
            // Meitou 0.29 forwards the three-string overload to this one.
            AccessTools.Method(typeof(ItemIcons), nameof(ItemIcons.Choose),
                [typeof(string), typeof(string), typeof(string), typeof(bool)]),
            prefix: new HarmonyMethod(typeof(WeaponIcons), nameof(ChooseModIcon)));
    }

    private static bool ChooseModIcon(ItemIcons __instance, string record, ref ItemIconChoice __result)
    {
        if (!record.EndsWith(RecordSuffix, StringComparison.Ordinal) ||
            __instance.Database.Find(record) is not { } item ||
            ItemIcons.Renders(item) ||
            ItemIcons.StaticIconOf(item) is not { Length: > 0 } icon)
        {
            return true;
        }

        // Meitou's normal resolver searches the Icons group. Our PNGs live with each weapon.
        var path = Path.GetFullPath(icon.Replace('\\', '/'), modFolder);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!path.StartsWith(modFolder + Path.DirectorySeparatorChar, comparison) || !File.Exists(path))
            return true;

        __result = new ItemIconChoice(ItemIconSource.File, path);
        return false;
    }
}
