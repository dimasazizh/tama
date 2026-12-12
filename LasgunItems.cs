using Meitou.Data.Fcs;
using Meitou.Modding;

namespace TAMA;

internal static class LasgunItems
{
    internal const string LasgunId = "1-TAMA.mod";
    internal const string LasgunV2Id = "9-TAMA.mod";
    internal const string AssetFolder = "Lasgun";
    private const string ToothPickId = "66534-Newwworld.mod";
    private const string StandardCell = "2-TAMA.mod";
    private const string OverchargeCell = "3-TAMA.mod";
    private const string Material = "4-TAMA.mod";
    private const string MaterialV2 = "10-TAMA.mod";

    public static void Register(ModDataContext data)
    {
        AddCell(data, StandardCell, "Lasgun Power Cell", "Standard lasgun ammunition.", "power-cell", 60);
        var overcharge = AddCell(data, OverchargeCell, "Lasgun Overcharge Cell",
            "An experimental lasgun cell that deals more damage at shorter range.", "overcharge-cell", 95);
        overcharge.Floats["meitou damage mult"] = 1.25f;
        overcharge.Floats["meitou range mult"] = 0.8f;

        RegisterLasgun(data, LasgunId, "Lasgun", Material, $"{AssetFolder}/tama-lasgun");
        RegisterLasgun(data, LasgunV2Id, "Lasgun V2", MaterialV2, "LasgunV2/tama-lasgun-v2");
    }

    private static void RegisterLasgun(ModDataContext data, string id, string name, string materialId, string asset)
    {
        var material = data.Add(materialId, FcsRecordType.MaterialSpecsWeapon, $"TAMA {name} Finish");
        material.Filenames["texture map"] = $"{asset}.dds";
        material.Floats["overall scale"] = 1f;

        var lasgun = data.Add(id, FcsRecordType.Crossbow, name);
        lasgun.Strings["description"] = "An automatic laser rifle powered by interchangeable cells.";
        lasgun.Filenames["mesh"] = $"{asset}.mesh";
        lasgun.Filenames["live ammo"] = "";
        lasgun.Bools["auto icon image"] = false;
        lasgun.Filenames["icon"] = $"{asset}-icon.png";
        lasgun.References["material"] = [new(materialId, 0, 0, 0)];
        lasgun.References["ammo"] = [new(StandardCell, 0, 0, 0)];
        lasgun.References["meitou ammo"] = [new(OverchargeCell, 0, 0, 0)];
        var toothPick = data.Data.Find(ToothPickId);
        lasgun.Ints["slot"] = toothPick?.GetInt("slot", 0) ?? 0;
        RifleItems.FillWeaponOne(lasgun);
        lasgun.Ints["value"] = 1200;
        lasgun.Ints["value 1"] = 2500;
        lasgun.Ints["num shots"] = 100;
        lasgun.Ints["range"] = 500;
        lasgun.Ints["range 1"] = 700;
        lasgun.Ints["accuracy perfect skill"] = 75;
        lasgun.Floats["weight kg"] = 4f;
        lasgun.Floats["pierce damage min 0"] = 8f;
        lasgun.Floats["pierce damage max 0"] = 12f;
        lasgun.Floats["pierce damage min 1"] = 14f;
        lasgun.Floats["pierce damage max 1"] = 20f;
        lasgun.Floats["accuracy deviation at 0 skill"] = 4f;
        lasgun.Floats["accuracy deviation at 0 skill 1"] = 2.5f;
        lasgun.Floats["shot speed"] = 1_400f;
        lasgun.Floats["shot speed 1"] = 1_700f;
        lasgun.Floats["reload time min"] = 1f;
        lasgun.Floats["reload time min 1"] = 1f;
        lasgun.Floats["reload time max"] = 3f;
        lasgun.Floats["reload time max 1"] = 3f;
    }

    private static FcsRecord AddCell(ModDataContext data, string id, string name, string description, string icon, int value)
    {
        var cell = data.Add(id, FcsRecordType.Item, name);
        cell.Strings["description"] = description;
        cell.Bools["auto icon image"] = false;
        cell.Filenames["icon"] = $"{AssetFolder}/tama-{icon}.png";
        cell.Ints["item function"] = 16; // FCS ItemFunction.Ammo
        cell.Ints["inventory footprint width"] = 1;
        cell.Ints["inventory footprint height"] = 2;
        cell.Ints["stackable"] = 8;
        cell.Ints["value"] = value;
        cell.Floats["weight kg"] = 0.2f;
        return cell;
    }
}
