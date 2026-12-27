using System.Runtime.CompilerServices;
using HarmonyLib;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Items;

namespace TAMA;

internal static class CatalogAmmunition
{
    private static readonly ConditionalWeakTable<Inventory, object> BackpackContents = new();
    private static ModContext? context;

    internal static void Install(ModContext mod)
    {
        context = mod;
        SafePatch.Apply(mod.Harmony, AccessTools.PropertySetter(typeof(ItemInstance), nameof(ItemInstance.Contents)),
            postfix: new HarmonyMethod(typeof(CatalogAmmunition), nameof(RememberBag)));
        SafePatch.Apply(mod.Harmony, AccessTools.Method(typeof(Inventory), nameof(Inventory.LimitOf)),
            postfix: new HarmonyMethod(typeof(CatalogAmmunition), nameof(BackpackLimit)));
        SafePatch.Apply(mod.Harmony, AccessTools.Method(typeof(CombatSystem), "ApplyReload"),
            prefix: new HarmonyMethod(typeof(CatalogAmmunition), nameof(LoadMagazine)));
    }

    private static void RememberBag(Inventory? __0)
    {
        if (__0 != null) BackpackContents.GetOrCreateValue(__0);
    }

    private static void BackpackLimit(Inventory __instance, ItemInstance item, ref int __result)
    {
        if (ItemCatalog.Data.Ammo.TryGetValue(item.Record, out var ammo) && ammo.BackpackStack is int limit
            && BackpackContents.TryGetValue(__instance, out _)) __result = limit;
    }

    private static bool LoadMagazine(CombatSystem __instance, World world, in Effect e)
    {
        var cold = world.Characters.Cold(e.Source);
        if (cold?.Fighter?.Crossbow is not { } bow || ItemCatalog.Weapon(bow.Data.StringId) is not { } w)
            return true;

        ref var state = ref __instance._write[e.Source];
        LoadIntoSlot(world, e.Source, cold, ref state, bow, w);
        return false;
    }

    internal static int LoadIntoSlot(World world, int slot, CharacterCold cold, ref CombatSlot state,
        CrossbowInstance bow, WeaponEntry w)
    {
        string ammo = state.LoadedKind?.StringId ?? bow.Data.AmmoId;
        // Use the same main inventory and worn backpack searched by Ammunition.UseOne.
        int available = cold.Inventory?.Searched(false).Where(item => item.Record == ammo)
            .Sum(item => (int)item.Charges + (item.Quantity - 1) * Math.Max(1, (int)item.MaxCharges)) ?? 0;
        int rounds = Math.Min(w.MagazineCapacity, available / w.ChargesPerShot);
        int charges = rounds * w.ChargesPerShot;
        var shooter = world.Characters.IdOf(slot);
        for (int i = 0; i < charges; i++)
        {
            if (!Ammunition.UseOne(cold.Inventory, ammo, out bool gone))
            {
                rounds = i / w.ChargesPerShot;
                break;
            }
            ItemUseObservers.Report(world, ItemUseKind.Ammunition, ammo, shooter, null, 1, gone);
        }
        state.Loaded = rounds;
        cold.CrossbowShots = rounds;
        if (rounds > 0 && w.ReloadSound is { Length: > 0 } sound)
            context?.PostSound(sound, EffectAnchor.At(world.Characters.Previous[slot].Position));
        return rounds;
    }
}
