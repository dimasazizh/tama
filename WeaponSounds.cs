using System.Numerics;
using System.Reflection.Emit;
using HarmonyLib;
using Meitou.Data.Audio;
using Meitou.Game.Audio;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Combat;

namespace TAMA;

internal static class WeaponSounds
{
    private sealed record FiringSounds(string First, string Second);

    private static readonly Dictionary<string, FiringSounds> Weapons = new()
    {
        [LasgunItems.LasgunId] = new("Lasgun/lasgun-shot.wav", "Lasgun/LasgunFire02.wav"),
        [LasgunItems.LasgunV2Id] = new("LasgunV2/LasgunV2Fire01.wav", "LasgunV2/LasgunV2Fire02.wav"),
        [RifleItems.BolterId] = new("Bolter/BoltgunFire01.wav", "Bolter/BoltgunFire02.wav"),
        [RifleItems.StillpiercerId] = new("Stillpiercer/StillpiercerFire01.wav", "Stillpiercer/StillpiercerFire02.wav"),
        [RifleItems.MeltaGunId] = new("MeltaGun/tama-meltagun-shot.wav", "MeltaGun/MeltaFire02.wav"),
        [RifleItems.FlamethrowerId] = new("Flamethrower/FlameBurst01.wav", "Flamethrower/FlameBurst02.wav")
    };
    private static HashSet<string> firingPaths = new(StringComparer.OrdinalIgnoreCase);
    private static ModContext? context;

    internal static void Install(ModContext mod)
    {
        context = mod;
        firingPaths = Weapons.Values.SelectMany(pair => new[] { pair.First, pair.Second })
            .Select(path => Path.GetFullPath(Path.Combine(mod.Folder, path)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        mod.Harmony.Patch(AccessTools.Method(typeof(CombatSystem), "Sound"),
            prefix: new HarmonyMethod(typeof(WeaponSounds), nameof(PlayShot)));
        mod.Harmony.Patch(AccessTools.Method(typeof(WwisePlayer), "PlayLoose"),
            transpiler: new HarmonyMethod(typeof(WeaponSounds), nameof(PitchLooseVoice)));
    }

    private static bool PlayShot(World __0, SoundKind __1, int __2, Vector3 __4)
    {
        if (__1 != SoundKind.Shot || __0.Characters.Cold(__2)?.Fighter?.Crossbow?.Data.StringId is not { } id ||
            !Weapons.TryGetValue(id, out var pair)) return true;

        string file = Random.Shared.Next(2) == 0 ? pair.First : pair.Second;
        return context?.PostSound(file, EffectAnchor.At(__4)) != true;
    }

    private static IEnumerable<CodeInstruction> PitchLooseVoice(IEnumerable<CodeInstruction> source)
    {
        var createNode = AccessTools.Method(typeof(WwisePlayer), "LooseNode");
        var setPitch = AccessTools.Method(typeof(WeaponSounds), nameof(WithShotPitch));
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
        if (!firingPaths.Contains(path)) return node;

        int cents = (Random.Shared.Next(3) - 1) * 50;
        if (cents == 0) return node;
        var values = new Dictionary<byte, uint>(node.Properties.Values)
        {
            [WwisePropertyId.Pitch] = BitConverter.SingleToUInt32Bits(cents)
        };
        return node with { Properties = node.Properties with { Values = values } };
    }
}
