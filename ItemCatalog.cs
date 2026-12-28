using System.Text.Json;
using Meitou.Data.Fcs;
using Meitou.Modding;

namespace TAMA;

internal record CatalogItem(string Name, string Description, string Icon, int Width, int Height, float WeightKg, int Value);
internal sealed record AmmoEntry(string Name, string Description, string Icon, int Width, int Height, float WeightKg,
    int Value, int InventoryStack, int? BackpackStack, int ChargesPerUnit, float DamageMultiplier, float RangeMultiplier,
    string? LiveMesh) : CatalogItem(Name, Description, Icon, Width, Height, WeightKg, Value);
internal sealed record WeaponEntry(string Name, string Description, string Icon, int Width, int Height, float WeightKg,
    int Value, int ValueHigh, string Mesh, string Ammo, string[]? AlternateAmmo, int MagazineCapacity, int ChargesPerShot,
    float[] BaseDamageMin, float[] BaseDamageMax, int[] Range, float[] ProjectileSpeed, float[] SpreadDegrees, int PerfectSkill,
    float[] ReloadSeconds, string ProjectileType, float RoundsPerSecond, float[] MuzzleOffset, float TrailWidth,
    float TrailEndWidth, float TrailSeconds, float[] LightColor, float LightRadius, float[] ProjectileColor,
    string AimPose, string CarryPose, string[] FiringSounds, string? ReloadSound, string? MaterialId, string? Texture,
    string FlashEffect, int FlashVariants, float[] FlashTint, string? ImpactEffect, int BurstSize, float BurstPause,
    bool InstantReload) : CatalogItem(Name, Description, Icon, Width, Height, WeightKg, Value);

internal sealed record EffectSettings(float FlameBurstSeconds, float FlameRadiusPerDistance, float BurnPerSecond,
    int ConeExtraProjectiles, float ConeHalfAngleDegrees, int PitchVariationCents);

internal sealed record ItemCatalog(EffectSettings Effects, Dictionary<string, WeaponEntry> Weapons, Dictionary<string, AmmoEntry> Ammo)
{
    internal static readonly ItemCatalog Data = Load();
    internal static WeaponEntry? Weapon(string? id) => id == null ? null : Data.Weapons.GetValueOrDefault(id);

    private static ItemCatalog Load()
    {
        using var stream = typeof(ItemCatalog).Assembly.GetManifestResourceStream("TAMA.catalog.json");
        var data = JsonSerializer.Deserialize<ItemCatalog>(stream!, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        foreach (var (id, ammo) in data.Ammo)
            if (ammo.ChargesPerUnit < 1 || ammo.InventoryStack < 1 || ammo.BackpackStack is < 1)
                throw new InvalidDataException($"Invalid ammunition entry {id}.");
        var ammoOwners = new Dictionary<string, string>();
        foreach (var (id, w) in data.Weapons)
        {
            foreach (var ammoId in (w.AlternateAmmo ?? []).Prepend(w.Ammo))
            {
                if (!data.Ammo.ContainsKey(ammoId))
                    throw new InvalidDataException($"Weapon {id} references missing ammunition {ammoId}.");
                if (!ammoOwners.TryAdd(ammoId, id))
                    throw new InvalidDataException($"Ammunition {ammoId} is already assigned to {ammoOwners[ammoId]} and appears on {id}.");
            }
            if (w.MagazineCapacity < 1 || w.ChargesPerShot < 1 || w.RoundsPerSecond <= 0
                || w.ProjectileType is not ("lasgun" or "bolter" or "melta" or "flamer")
                || w.MuzzleOffset.Length != 3 || w.ProjectileColor.Length != 4 || w.LightColor.Length != 3
                || w.FlashTint.Length != 3 || w.Range.Length != 2 || w.BaseDamageMin.Length != 2
                || w.BaseDamageMax.Length != 2 || w.ReloadSeconds.Length != 2 || w.SpreadDegrees.Length != 2
                || w.ProjectileSpeed.Length != 2)
                throw new InvalidDataException($"Invalid weapon entry {id}.");
        }
        return data;
    }

    internal void Register(ModDataContext data)
    {
        foreach (var (id, a) in Ammo)
        {
            var item = Add(data, id, FcsRecordType.Item, a);
            item.Ints["item function"] = 16;
            item.Ints["stackable"] = a.InventoryStack;
            item.Floats["charges"] = a.ChargesPerUnit;
            item.Floats["meitou damage mult"] = a.DamageMultiplier;
            item.Floats["meitou range mult"] = a.RangeMultiplier;
            if (a.LiveMesh != null) item.Filenames["live ammo"] = a.LiveMesh;
        }
        foreach (var (id, w) in Weapons)
        {
            var item = Add(data, id, FcsRecordType.Crossbow, w);
            item.Filenames["mesh"] = w.Mesh;
            item.Ints["slot"] = data.Data.Find("66534-Newwworld.mod")?.GetInt("slot", 0) ?? 0;
            item.References["ammo"] = [new(w.Ammo, 0, 0, 0)];
            item.References["reload anim"] = [new(BolterCarryAnimation.ReloadAnimationId, 0, 0, 0)];
            if (w.AlternateAmmo != null)
                foreach (var alternate in w.AlternateAmmo)
                {
                    if (!item.References.ContainsKey("meitou ammo")) item.References["meitou ammo"] = [];
                    item.References["meitou ammo"].Add(new(alternate, 0, 0, 0));
                }
            if (w.MaterialId != null)
            {
                var mat = data.Add(w.MaterialId, FcsRecordType.MaterialSpecsWeapon, $"TAMA {w.Name} Finish");
                mat.Filenames["texture map"] = w.Texture!;
                mat.Floats["overall scale"] = 1;
                item.References["material"] = [new(w.MaterialId, 0, 0, 0)];
            }
            item.Ints["value 1"] = w.ValueHigh;
            item.Ints["num shots"] = w.MagazineCapacity;
            item.Ints["accuracy perfect skill"] = w.PerfectSkill;
            for (int i = 0; i < 2; i++)
            {
                var suffix = i == 0 ? "" : " 1";
                item.Ints["range" + suffix] = w.Range[i];
                item.Floats["shot speed" + suffix] = w.ProjectileSpeed[i];
                item.Floats["accuracy deviation at 0 skill" + suffix] = w.SpreadDegrees[i];
                item.Floats[$"pierce damage min {i}"] = w.BaseDamageMin[i];
                item.Floats[$"pierce damage max {i}"] = w.BaseDamageMax[i];
                item.Floats["reload time min" + suffix] = w.ReloadSeconds[0];
                item.Floats["reload time max" + suffix] = w.ReloadSeconds[1];
            }
        }
    }

    private static FcsRecord Add(ModDataContext data, string id, FcsRecordType type, CatalogItem entry)
    {
        var item = data.Add(id, type, entry.Name);
        item.Strings["description"] = entry.Description;
        item.Bools["auto icon image"] = false;
        item.Filenames["icon"] = entry.Icon;
        item.Ints["inventory footprint width"] = entry.Width;
        item.Ints["inventory footprint height"] = entry.Height;
        item.Ints["value"] = entry.Value;
        item.Floats["weight kg"] = entry.WeightKg;
        return item;
    }
}
