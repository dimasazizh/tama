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
        var prefix = new HarmonyMethod(typeof(WeaponIcons), nameof(ChooseModIcon));
        // Meitou's shorter overloads forward to the full Choose, which the inventory calls directly.
        foreach (var parameters in new[]
        {
            new[] { typeof(string), typeof(string), typeof(string), typeof(bool), typeof(bool?) },
            new[] { typeof(string), typeof(string), typeof(string), typeof(bool) },
        })
        {
            SafePatch.Apply(context.Harmony,
                AccessTools.Method(typeof(ItemIcons), nameof(ItemIcons.Choose), parameters),
                prefix: prefix);
        }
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
