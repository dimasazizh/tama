using System.Reflection.Emit;
using HarmonyLib;
using Meitou.Data.Audio;
using Meitou.Game.Audio;
using Meitou.Modding;

namespace TAMA;

internal static class WeaponSounds
{
    private static readonly Dictionary<string, string[]> Weapons = ItemCatalog.Data.Weapons
        .ToDictionary(pair => pair.Key, pair => pair.Value.FiringSounds);
    private static readonly string[] AllSounds = Weapons.Values.SelectMany(files => files)
        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    private static HashSet<string> firingPaths = new(StringComparer.OrdinalIgnoreCase);

    internal static void Install(ModContext mod)
    {
        firingPaths = AllSounds
            .Select(path => Path.GetFullPath(Path.Combine(mod.Folder, path)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Official Meitou shot sound hook: the host preloads the files and plays the chosen WAV itself.
        mod.AddShotSound(ChooseShot, AllSounds);
        try
        {
            var playLoose = AccessTools.Method(typeof(WwisePlayer), "PlayLoose", [
                typeof(string), typeof(WwisePcm), typeof(ulong), typeof(float), typeof(bool), typeof(uint)
            ]);
            SafePatch.Apply(mod.Harmony, playLoose,
                transpiler: new HarmonyMethod(typeof(WeaponSounds), nameof(PitchLooseVoice)));
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"TAMA: skipped shot pitch variation: {error.Message}");
        }
    }

    private static ShotSoundChoice ChooseShot(ShotSound shot, ShotSoundChoice choice)
    {
        if (shot.Weapon is not { } id || !Weapons.TryGetValue(id, out var files) || files.Length == 0)
            return choice;

        string file = files[Random.Shared.Next(files.Length)];
        return ShotSoundChoice.Play(file);
    }

    private static IEnumerable<CodeInstruction> PitchLooseVoice(IEnumerable<CodeInstruction> source)
    {
        var createNode = AccessTools.Method(typeof(WwisePlayer), "LooseNode");
        var setPitch = AccessTools.Method(typeof(WeaponSounds), nameof(WithShotPitch));
        if (createNode is null || setPitch is null)
        {
            foreach (var instruction in source) yield return instruction;
            yield break;
        }
        foreach (var instruction in source)
        {
            yield return instruction;
            if (!instruction.Calls(createNode)) continue;

            // PlayLoose's first argument is the resolved WAV path. The node belongs to this voice.
            yield return new CodeInstruction(OpCodes.Ldarg_1);
            yield return new CodeInstruction(OpCodes.Call, setPitch);
        }
    }

    private static WwiseNodeBase WithShotPitch(WwiseNodeBase node, string path)
    {
        try
        {
            if (!firingPaths.Contains(path) || node.Properties?.Values is not { } current) return node;

            int cents = (Random.Shared.Next(3) - 1) * ItemCatalog.Data.Effects.PitchVariationCents;
            if (cents == 0) return node;
            var values = new Dictionary<byte, uint>(current)
            {
                [WwisePropertyId.Pitch] = BitConverter.SingleToUInt32Bits(cents)
            };
            return node with { Properties = node.Properties with { Values = values } };
        }
        catch
        {
            return node;
        }
    }
}
