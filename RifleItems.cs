using Meitou.Data.Fcs;
using Meitou.Modding;

namespace TAMA;

internal static class RifleItems
{
    internal const string BolterTracerMesh = "Bolter/tama-bolter-tracer.mesh";
    internal const string BolterId = "5-TAMA.mod";
    internal const string StillpiercerId = "7-TAMA.mod";
    internal const string MeltaGunId = "11-TAMA.mod";

    internal const string FlamethrowerId = "53-TAMA.mod";

    public static void Register(ModDataContext data)
    {
        var slugs = AddAmmo(data, "6-TAMA.mod", "Bolter Slug Drum", "Bolter/tama-bolter-ammo.png",
            "A heavy drum holding 60 large slugs.", 2, 2, 2.4f, 280);
        slugs.Filenames["live ammo"] = BolterTracerMesh;
        var cell = AddAmmo(data, "8-TAMA.mod", "Stillpiercer Focus Cell", "Stillpiercer/tama-stillpiercer-ammo.png",
            "A precision laser cell with six shots.", 1, 2, 0.45f, 140);

        var bolter = AddRifle(data, BolterId, "Bolter", "A semi-automatic rifle that fires heavy slugs.",
            "Bolter/tama-bolter.mesh", "Bolter/tama-bolter-icon.png", slugs.StringId, 60, 7f, 2100);
        SetBallistics(bolter, (24f, 38f), (36f, 55f), (500, 680), (480f, 620f), (6f, 3.5f), 85);
        SetReload(bolter, 1.2f, 3.2f);

        var stillpiercer = AddRifle(data, StillpiercerId, "Stillpiercer", "A long-range precision laser rifle.",
            "Stillpiercer/tama-stillpiercer.mesh", "Stillpiercer/tama-stillpiercer-icon.png", cell.StringId, 6, 6f, 2600);
        SetBallistics(stillpiercer, (27f, 42f), (39f, 60f), (900, 1300), (900f, 1150f), (3f, 1.4f), 80);
        SetReload(stillpiercer, 1.6f, 4.2f);

        var fuel = AddAmmo(data, "12-TAMA.mod", "Melta Fuel Canister", "MeltaGun/tama-meltagun-fuel.png",
            "A fuel canister for eight short Melta Gun bursts.", 2, 2, 2f, 200);
        var melta = AddRifle(data, MeltaGunId, "Melta Gun", "A close-range weapon that fires a cone of searing heat.",
            "MeltaGun/tama-meltagun.mesh", "MeltaGun/tama-meltagun-icon.png", fuel.StringId, 8, 7.5f, 2300);
        SetBallistics(melta, (10f, 15f), (14f, 21f), (125, 165), (270f, 335f), (3f, 1.6f), 65);
        SetReload(melta, 1.75f, 4f);

        var flamer = AddRifle(data, FlamethrowerId, "Flamethrower", "A hip-fired projector fueled by Melta Fuel Canisters.",
            "Flamethrower/flamethrower.mesh", "Flamethrower/flamethrower-icon.png", fuel.StringId, 8, 8f, 2200);
        SetBallistics(flamer, (5f, 8f), (8f, 12f), (110, 135), (215f, 260f), (2f, 1f), 65);
        SetReload(flamer, 2f, 4f);
    }

    private static FcsRecord AddAmmo(ModDataContext data, string id, string name, string icon, string description,
        int width, int height, float weight, int value)
    {
        var ammo = data.Add(id, FcsRecordType.Item, name);
        ammo.Strings["description"] = description;
        ammo.Bools["auto icon image"] = false;
        ammo.Filenames["icon"] = icon;
        ammo.Ints["item function"] = 16;
        ammo.Ints["inventory footprint width"] = width;
        ammo.Ints["inventory footprint height"] = height;
        ammo.Ints["stackable"] = 4;
        ammo.Ints["value"] = value;
        ammo.Floats["weight kg"] = weight;
        return ammo;
    }

    private static FcsRecord AddRifle(ModDataContext data, string id, string name, string description, string mesh,
        string icon, string ammo, int shots, float weight, int value)
    {
        var rifle = data.Add(id, FcsRecordType.Crossbow, name);
        rifle.Strings["description"] = description;
        rifle.Filenames["mesh"] = mesh;
        rifle.Bools["auto icon image"] = false;
        rifle.Filenames["icon"] = icon;
        rifle.References["ammo"] = [new(ammo, 0, 0, 0)];
        rifle.Ints["slot"] = data.Data.Find("66534-Newwworld.mod")?.GetInt("slot", 0) ?? 0;
        FillWeaponOne(rifle);
        rifle.Ints["num shots"] = shots;
        rifle.Ints["value"] = value;
        rifle.Ints["value 1"] = value * 2;
        rifle.Floats["weight kg"] = weight;
        return rifle;
    }

    internal static void FillWeaponOne(FcsRecord weapon)
    {
        weapon.Ints["inventory footprint width"] = 10;
        weapon.Ints["inventory footprint height"] = 2;
    }

    private static void SetBallistics(FcsRecord rifle, (float Min, float Max) low, (float Min, float Max) high,
        (int Low, int High) range, (float Low, float High) speed, (float Low, float High) deviation, int perfectSkill)
    {
        rifle.Floats["pierce damage min 0"] = low.Min;
        rifle.Floats["pierce damage max 0"] = low.Max;
        rifle.Floats["pierce damage min 1"] = high.Min;
        rifle.Floats["pierce damage max 1"] = high.Max;
        rifle.Ints["range"] = range.Low;
        rifle.Ints["range 1"] = range.High;
        rifle.Floats["shot speed"] = speed.Low;
        rifle.Floats["shot speed 1"] = speed.High;
        rifle.Floats["accuracy deviation at 0 skill"] = deviation.Low;
        rifle.Floats["accuracy deviation at 0 skill 1"] = deviation.High;
        rifle.Ints["accuracy perfect skill"] = perfectSkill;
    }

    private static void SetReload(FcsRecord rifle, float fastest, float slowest)
    {
        rifle.Floats["reload time min"] = fastest;
        rifle.Floats["reload time min 1"] = fastest;
        rifle.Floats["reload time max"] = slowest;
        rifle.Floats["reload time max 1"] = slowest;
    }
}
