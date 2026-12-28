using System.Numerics;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay;
using Meitou.Data.Gameplay.Combat;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;

namespace TAMA;

internal static class BolterCarryAnimation
{
    private const string AnimationId = "13-TAMA.mod";
    private const string FileId = "14-TAMA.mod";
    private const string Skeleton = "Bolter/tama-bolter-carry-female.skeleton";
    internal const string ClipName = "tama_bolter_lowready_female";
    internal static bool IsAimClip(string name) =>
        name is "aimshoot" or "tama_aim_moving" or "tama_aim_moving_fb" or "tama_pistol_aim";
    private const string PistolFileId = "56-TAMA.mod";
    private const string PistolCarryId = "58-TAMA.mod";
    private const double PistolCarrySeconds = 2.5;
    private const string PistolAimId = "57-TAMA.mod";
    private const string StandingLegsClip = "tama_aim_legs_idle";
    private const string StandingLegsId = "27-TAMA.mod";
    private const string CombatLayersFileId = "26-TAMA.mod";
    internal const string DodgeGripClip = "tama_dodge_grip";
    private const string DodgeGripId = "52-TAMA.mod";
    private sealed record DodgeLayer(int Technique);
    private static readonly ConditionalWeakTable<CharacterCold, DodgeLayer> Dodges = new();
    private const string CombatAimId = "25-TAMA.mod";
    private const string CombatAimFbId = "59-TAMA.mod";
    private const string CombatCarryId = "24-TAMA.mod";
    private const string ReloadRecordId = "60-TAMA.mod";
    internal static string ReloadAnimationId => ReloadRecordId;
    internal const string CombatCarryClip = "tama_stand_idle_loop";
    private const double CombatCarrySeconds = 299.0 / 30.0;
    internal static bool IsCarryClip(string name) => name is ClipName or CombatCarryClip;
    private const double LoopSeconds = 74.0 / 30.0;
    private const string FemaleCombatSkeleton = "Bolter/tama-combat-female.skeleton";
    private const string MaleFixedRifleSkeleton = "Bolter/tama-fixed-rifle-male.skeleton";
    private static readonly string[] Directions = ["f", "fr", "rr", "br", "b", "bl", "ll", "fl"];
    private static readonly string[][] CombatClips = new[] { "run", "walk", "crouch", "sprint" }
        .Select(mode => Directions.Select(direction => $"tama_{mode}_loop_{direction}").ToArray()).ToArray();
    private enum GaitMode { Run, Walk, Crouch, Sprint }

    private sealed class CombatGait
    {
        public int Direction = -1;
        public GaitMode Mode;
        public float Speed;
    }

    private static readonly ConditionalWeakTable<CharacterCold, CombatGait> CombatGaits = new();
    internal static string? CombatClip(CharacterCold cold) =>
        CombatGaits.TryGetValue(cold, out var gait)
            ? gait.Direction < 0 ? StandingLegsClip : CombatClips[(int)gait.Mode][gait.Direction]
            : null;

    public static void Register(ModDataContext data)
    {
        RegisterReload(data);
        bool hasCombatGaits = RegisterCombatGaits(data);
        if (!File.Exists(Path.Combine(data.Folder, Skeleton))) return;

        var file = data.Add(FileId, FcsRecordType.AnimationFile, "TAMA Bolter Carry");
        file.Filenames["female animation"] = Skeleton;

        var animation = data.Add(AnimationId, FcsRecordType.Animation, "TAMA Bolter Low Ready");
        animation.Ints["category"] = AnimationLibrary.RangedCategory;
        animation.Strings["layer"] = "upper";
        animation.Strings["anim name"] = ClipName;
        animation.Bools["loop"] = true;
        animation.Bools["override L arm"] = true;
        animation.Bools["override R arm"] = true;

        foreach (var race in data.Data.OfType(FcsRecordType.Race))
        {
            bool femaleHuman = HasHumanMesh(race.GetPath("female mesh"), true);
            bool maleHuman = HasHumanMesh(race.GetPath("male mesh"), false);
            if (!femaleHuman && !(hasCombatGaits && maleHuman)) continue;
            var edit = data.Edit(race.StringId);
            edit.References["animation files"] = [];
            if (femaleHuman)
                edit.References["animation files"].Add(new(FileId, 0, 0, 0));
            if (hasCombatGaits)
            {
                edit.References["animation files"].Add(new(CombatLayersFileId, 0, 0, 0));
                edit.References["animation files"].Add(new(PistolFileId, 0, 0, 0));
            }
        }
    }

    private static void RegisterReload(ModDataContext data)
    {
        // Keep the stock reload clip but play it on the upper body only, so the directional leg gaits keep
        // running underneath it and movement is not disabled. Mod crossbows point their "reload anim" here
        // instead of changing the base "reload 1 phase" record used by every vanilla crossbow.
        var reload = data.Add(ReloadRecordId, FcsRecordType.Animation, "TAMA Rifle Reload");
        reload.Ints["category"] = AnimationLibrary.RangedCategory;
        reload.Strings["anim name"] = "reload 1";
        reload.Strings["layer"] = "upper";
        reload.Bools["delete below waist"] = true;
        reload.Bools["override L arm"] = true;
        reload.Bools["override R arm"] = true;
        reload.Bools["uses left arm"] = true;
        reload.Bools["uses right arm"] = true;
    }

    private static bool RegisterCombatGaits(ModDataContext data)
    {
        if (!File.Exists(Path.Combine(data.Folder, FemaleCombatSkeleton))) return false;

        var layers = data.Add(CombatLayersFileId, FcsRecordType.AnimationFile, "TAMA rifle combat layers");
        layers.Filenames["male animation"] = MaleFixedRifleSkeleton;
        layers.Filenames["female animation"] = FemaleCombatSkeleton;
        var carry = data.Add(CombatCarryId, FcsRecordType.Animation, "TAMA Bolter Combat Low Ready");
        carry.Ints["category"] = AnimationLibrary.RangedCategory;
        // The run keeps its full torso weight; the carry clip overrides only the arms and props.
        carry.Strings["layer"] = "overlay";
        carry.Strings["anim name"] = CombatCarryClip;
        carry.Bools["loop"] = true;
        carry.Bools["override L arm"] = true;
        carry.Bools["override R arm"] = true;
        var pistolFile = data.Add(PistolFileId, FcsRecordType.AnimationFile, "TAMA pistol grip");
        pistolFile.Filenames["male animation"] = "RG4D/pistol-male.skeleton";
        pistolFile.Filenames["female animation"] = "RG4D/pistol-female.skeleton";
        RegisterAim(data, PistolCarryId, "tama_pistol_carry", "overlay", overrideLeftArm: false);
        RegisterAim(data, PistolAimId, "tama_pistol_aim", "upper");
        RegisterAim(data, DodgeGripId, DodgeGripClip, "overlay");
        RegisterAim(data, CombatAimId, "tama_aim_moving", "upper");
        RegisterAim(data, CombatAimFbId, "tama_aim_moving_fb", "upper");
        var idle = data.Add(StandingLegsId, FcsRecordType.Animation, StandingLegsClip);
        idle.Ints["category"] = AnimationLibrary.RangedCategory;
        idle.Strings["anim name"] = StandingLegsClip;
        idle.Strings["layer"] = "lower";
        for (int mode = 0; mode < CombatClips.Length; mode++)
        for (int i = 0; i < Directions.Length; i++)
        {
            if (mode == 3 && i is not (0 or 1 or 7)) continue;
            string clip = CombatClips[mode][i];
            int number = mode == 0 ? 16 + i : 28 + (mode - 1) * Directions.Length + i;
            var animation = data.Add($"{number}-TAMA.mod", FcsRecordType.Animation, clip);
            animation.Ints["category"] = AnimationLibrary.RangedCategory;
            animation.Strings["layer"] = "lower";
            animation.Strings["anim name"] = clip;
            animation.Bools["loop"] = true;
            animation.Bools["synchs"] = true;
            float loopDistance = mode switch { 1 => 64f, 2 => 48f, 3 => 112f, _ => 92f };
            // Nonzero move speed opts into Meitou's normalized, distance-driven stride phase.
            animation.Floats["move speed"] = 1f;
            animation.Floats["play speed"] = 1f / loopDistance;
        }
        return true;
    }

    private static void RegisterAim(ModDataContext data, string id, string clip, string layer, bool overrideLeftArm = true)
    {
        var aim = data.Add(id, FcsRecordType.Animation, clip);
        aim.Ints["category"] = AnimationLibrary.RangedCategory;
        aim.Strings["anim name"] = clip;
        aim.Strings["layer"] = layer;
        aim.Bools["override L arm"] = overrideLeftArm;
        aim.Bools["override R arm"] = true;
    }

    public static void Install(ModContext context)
    {
        SafePatch.Apply(context.Harmony, 
            AccessTools.Method(typeof(AnimationSystem), "ViewOf"),
            postfix: new HarmonyMethod(typeof(BolterCarryAnimation), nameof(ChooseCarry)));
        SafePatch.Apply(context.Harmony, AccessTools.Method(typeof(AnimationSystem), "AddArmOverlay"),
            prefix: new HarmonyMethod(typeof(BolterCarryAnimation), nameof(KeepHandsOnAimedRifle)));
        SafePatch.Apply(context.Harmony, AccessTools.Method(typeof(AnimationSystem), nameof(AnimationSystem.Update)),
            prefix: new HarmonyMethod(typeof(BolterCarryAnimation), nameof(UseDirectionalSpeed)));
        SafePatch.Apply(context.Harmony, 
            AccessTools.Method(typeof(World), "FillIdentity"),
            postfix: new HarmonyMethod(typeof(BolterCarryAnimation), nameof(ShowTravelRifle)));
    }

    internal static bool HasModRifle(CharacterCold cold) => ItemCatalog.Weapon(cold.Fighter?.Crossbow?.Data.StringId) != null;

    internal static bool RifleInHands(CharacterCold cold) =>
        cold.DrawnWeapon == HandHold.OfCategory((int)WeaponCategory.Bow).Weapon;

    private static bool CanUseRifleGaits(CharacterCold cold) =>
        HasModRifle(cold) && cold.Appearance is { } look && HasHumanMesh(look.BodyMesh, look.Female) &&
        cold.CarriedBy.IsNone && cold.Carrying.IsNone && cold.Aboard is null && cold.WaterState != 3 &&
        cold.Medical is not ({ Incapacitated: true } or { Prone: true });

    private static bool IsLowReadyTravel(World world, CharacterId id, CharacterCold cold, in CharacterHot hot)
    {
        if (!CanUseRifleGaits(cold) ||
            new Vector2(hot.Velocity.X, hot.Velocity.Z).LengthSquared() <= 0.25f)
            return false;

        var task = (CharacterTask)hot.Task;
        bool rangedTravelOrder = cold.IsPlayer && (cold.Orders & CharacterOrders.Ranged) != 0 &&
            task is CharacterTask.GoTo or CharacterTask.Follow;
        if (!rangedTravelOrder && !RifleInHands(cold) && !cold.RangedCombatMode) return false;
        if (task != CharacterTask.Attack || world.SystemOf<CombatSystem>() is not { } combat)
            return true;

        var state = combat.StateOf(id);
        var target = new CharacterId(state.TargetSlot, state.TargetGeneration);
        return !world.Characters.TryResolveNext(target, out int slot) ||
            world.Characters.Cold(slot)?.Medical is { Incapacitated: true };
    }

    private static void ShowTravelRifle(World __instance, CharacterSnapshot s, int i)
    {
        // Travel carry is presentation only. It does not enter the combat controller or affect targeting.
        if (__instance.Characters.Cold(i) is not { } cold) return;
        var id = __instance.Characters.IdOf(i);
        ref readonly var hot = ref __instance.Characters.Previous[i];
        if (!ManualReload.IsReloading(cold) &&
            !IsRifleRetreat(__instance, id, cold, hot) && !IsLowReadyTravel(__instance, id, cold, hot)) return;

        s.WeaponDrawn = true;
        s.RangedDrawn = true;
    }

    private static bool HasHumanMesh(string path, bool female) =>
        Path.GetFileName(path.Replace('\\', '/')).Equals(female ? "human_female.mesh" : "human_male.mesh", StringComparison.OrdinalIgnoreCase);

    private static bool IsRifleRetreat(World world, CharacterId id, CharacterCold cold, in CharacterHot hot) =>
        hot.Task == (byte)CharacterTask.GoTo && !cold.Crouched &&
        CanUseRifleGaits(cold) && CombatMovement.IsRetreating(world, id);

    private static bool IsBolterMovingWithRifle(CharacterCold cold, in CharacterHot hot) =>
        cold.Fighter?.Crossbow?.Data.StringId == RifleItems.BolterId && RifleInHands(cold) &&
        CanUseRifleGaits(cold) && !cold.Crouched &&
        new Vector2(hot.Velocity.X, hot.Velocity.Z).LengthSquared() >=
        AnimationSystem.MovingSpeed * AnimationSystem.MovingSpeed;

    internal static bool IsAttackingWithRifle(CharacterCold cold, in CharacterHot hot) =>
        hot.Task == (byte)CharacterTask.Attack && HasModRifle(cold) && RifleInHands(cold) &&
        cold.CarriedBy.IsNone && cold.Aboard is null && cold.WaterState != 3 &&
        cold.Medical is not ({ Incapacitated: true } or { Prone: true });

    private static bool KeepHandsOnAimedRifle(AnimationSystem __instance, CharacterCold cold,
        List<(int Index, float Weight)> wanted)
    {
        if (!cold.Carrying.IsNone) return true;

        if (Dodges.TryGetValue(cold, out var dodge) && wanted.Count > 0 && wanted[^1].Index == dodge.Technique)
        {
            int grip = __instance.Library.IndexOfRecord(DodgeGripId);
            if (grip >= 0 && (__instance.Rigs is null || cold.Appearance is { } look && __instance.Rigs.Plays(look, DodgeGripClip)))
            {
                wanted.Add((grip, 1f));
                return false;
            }
        }

        // AddArmOverlay runs after the technique is appended and can override its hands with a pain hold.
        foreach (var (index, weight) in wanted)
            if (weight > 0 && __instance.Library.Definitions[index].Id is (CombatAimId or CombatAimFbId or CombatCarryId or PistolAimId or PistolCarryId)) return false;
        return true;
    }

    private static void UseDirectionalSpeed(CharacterCold cold, ref float speed)
    {
        if (CombatGaits.TryGetValue(cold, out var gait)) speed = gait.Speed;
    }

    private static void ChooseCarry(AnimationSystem __instance, World world, CharacterId id,
        CharacterCold cold, float tickSeconds, ref CombatView __result)
    {
        Dodges.Remove(cold);
        var table = world.Characters;
        ref readonly var hot = ref table.Next[id.Slot];
        var combat = world.SystemOf<CombatSystem>();
        if (combat is not null && (HasModRifle(cold) || ForcedRangedMode.Active(cold)))
        {
            if (__result.StumbleClip >= 0 && world.Tick < combat.StateOf(id).StunUntil)
            {
                // A ranged technique cancels the stumble action on the very tick Meitou starts it.
                __result = __result with { Technique = -1 };
                CombatGaits.Remove(cold);
                LasgunMod.ClearRifleAim(id);
                return;
            }
            if (combat.Playing(id, world.Tick) is { Technique.IsDodge: true })
            {
                CombatGaits.Remove(cold);
                var state = combat.StateOf(id);
                var target = new CharacterId(state.TargetSlot, state.TargetGeneration);
                if (state.Ranged && IsAttackingWithRifle(cold, hot) && __result.Technique >= 0 &&
                    table.TryResolveNext(target, out int slot))
                {
                    Dodges.Add(cold, new DodgeLayer(__result.Technique));
                    LasgunMod.SetRifleAim(world, id, slot, cold);
                }
                else LasgunMod.ClearRifleAim(id);
                return;
            }
            float? reloadProgress = combat.RangedPoseOf(id, world.Tick, tickSeconds) is { Pose: RangedPose.Reload } nativeReload
                ? nativeReload.Progress
                : ManualReload.ProgressOf(cold);
            if (reloadProgress is { } progress)
            {
                // Keep directional leg animation running when reloading while moving.
                UpdateGait(cold, hot, table.Previous[id.Slot].Position, tickSeconds, keepStanding: false);
                LasgunMod.ClearRifleAim(id);
                int reloadClip = ReloadClipOf(__instance.Library, cold);
                if (reloadClip >= 0 && (__instance.Rigs is null || cold.Appearance is { } look &&
                    __instance.Rigs.Plays(look, __instance.Library.Definitions[reloadClip].Name)))
                    __result = __result with { Technique = reloadClip, Progress = progress, PlayRate = 1f, StumbleClip = -1 };
                return;
            }
        }
        if (IsAttackingWithRifle(cold, hot) && combat is not null)
        {
            var state = combat.StateOf(id);
            var target = new CharacterId(state.TargetSlot, state.TargetGeneration);
            if (state.Ranged && table.TryResolveNext(target, out int slot) && table.Cold(slot)?.Medical is { Incapacitated: false })
            {
                var gait = UpdateGait(cold, hot, table.Previous[id.Slot].Position, tickSeconds, keepStanding: true);

                // The forward/back leg clips use the neutral frame, so they need the aim clip with a
                // level pelvis; strafing and idle keep the original turned-pelvis aim pose.
                bool levelPelvis = gait is { Direction: 0 or 4 };
                string aimId = ItemCatalog.Weapon(cold.Fighter?.Crossbow?.Data.StringId)?.AimPose switch
                {
                    "hip" => CombatCarryId,
                    "pistol" => PistolAimId,
                    _ => levelPelvis ? CombatAimFbId : CombatAimId
                };
                int aim = __instance.Library.IndexOfRecord(aimId);
                if (aim >= 0 && (__instance.Rigs is null || cold.Appearance is { } look &&
                    __instance.Rigs.Plays(look, __instance.Library.Definitions[aim].Name)))
                {
                    LasgunMod.SetRifleAim(world, id, slot, cold);
                    __result = __result with { Technique = aim, Progress = 0.5f, PlayRate = 1f, StumbleClip = -1 };
                }
                return;
            }
        }
        bool bolterMoving = IsBolterMovingWithRifle(cold, hot);
        var pose = bolterMoving ? combat?.RangedPoseOf(id, world.Tick, world.TickSeconds) : null;
        CombatGaits.Remove(cold);
        bool retreat = IsRifleRetreat(world, id, cold, hot);
        bool bolterCarry = retreat || (bolterMoving && pose is null);
        if (!bolterCarry && !IsLowReadyTravel(world, id, cold, hot)) return;
        if (__result.StumbleClip >= 0)
        {
            // The combat slot retains the last hit clip after its stun expires.
            if (combat is null || world.Tick < combat.StateOf(id).StunUntil) return;
            __result = __result with { StumbleClip = -1 };
        }
        ApplyCarry(__instance, world, id, cold, bolterCarry || cold.Appearance?.Female == false || hot.Animation == 2, ref __result);
    }

    private static void ApplyCarry(AnimationSystem system, World world, CharacterId id, CharacterCold cold,
        bool bolterCarry, ref CombatView view)
    {
        bool pistol = ItemCatalog.Weapon(cold.Fighter?.Crossbow?.Data.StringId)?.CarryPose == "pistol";
        int clip = system.Library.IndexOfRecord(pistol ? PistolCarryId : bolterCarry ? CombatCarryId : AnimationId);
        if (clip < 0 || (system.Rigs is { } rigs &&
            !rigs.Plays(cold.Appearance!, system.Library.Definitions[clip].Name))) return;

        LasgunMod.ClearRifleAim(id);
        double elapsed = world.Tick * (double)world.TickSeconds;
        double duration = pistol ? PistolCarrySeconds : bolterCarry ? CombatCarrySeconds : LoopSeconds;
        view = view with { Technique = clip, Progress = (float)(elapsed % duration / duration), PlayRate = 1f };
    }

    internal static bool IsPistolCarry(AnimationLibrary library, int technique) =>
        technique >= 0 && library.Definitions[technique].Id == PistolCarryId;

    private static CombatGait? UpdateGait(CharacterCold cold, in CharacterHot hot, Vector3 previousPos,
        float tickSeconds, bool keepStanding)
    {
        var step = hot.Position - previousPos;
        var travel = new Vector2(step.X, step.Z);
        float speed = tickSeconds > 0 ? travel.Length() / tickSeconds : 0f;
        // Contact pushes move the body even when the shooter is standing still.
        speed = MathF.Min(speed, new Vector2(hot.Velocity.X, hot.Velocity.Z).Length());
        if (!CanUseRifleGaits(cold))
        {
            CombatGaits.Remove(cold);
            return null;
        }

        float angle = MathF.Atan2(travel.X, travel.Y) - hot.Yaw;
        var gait = CombatGaits.GetValue(cold, static _ => new CombatGait());
        float threshold = gait.Direction < 0 ? 0.5f : 0.2f;
        if (speed < threshold)
        {
            if (!keepStanding)
            {
                CombatGaits.Remove(cold);
                return null;
            }
            gait.Direction = -1;
            gait.Speed = 0f;
            return gait;
        }

        const float sector = MathF.PI / 4f;
        // Keep the previous clip near sector boundaries as path steering fluctuates.
        if (gait.Direction < 0 || MathF.Abs(MathF.IEEERemainder(angle - gait.Direction * sector,
            2f * MathF.PI)) > sector * 0.6f)
            gait.Direction = ((int)MathF.Round(angle / sector) % 8 + 8) % 8;
        gait.Mode = cold.Crouched ? GaitMode.Crouch :
            speed <= hot.WalkSpeed + 1f ? GaitMode.Walk :
            GaitMode.Run;
        gait.Speed = speed;
        return gait;
    }

    private static int ReloadClipOf(AnimationLibrary library, CharacterCold cold)
    {
        if (cold.Fighter?.Crossbow is { Data.ReloadAnimId: { Length: > 0 } id } &&
            library.IndexOfRecord(id) is >= 0 and var custom)
            return custom;
        return library.IndexOf(AnimationLibrary.RangedReloadRecord);
    }

    internal static void ClearDefaultArmSwing(AnimationLibrary library, CharacterCold cold, int technique,
        List<(int Index, float Weight)> lower, List<(int Index, float Weight)> upper)
    {
        if (technique < 0 || upper.Count == 0) return;
        var def = library.Definitions[technique];
        if (def.Id is not (AnimationId or CombatAimId or CombatAimFbId or PistolAimId) &&
            !ManualReload.IsReloadClip(def, cold)) return;

        // PickGait appends its default upper-body clips after the legs.
        lower.RemoveRange(lower.Count - upper.Count, upper.Count);
        upper.Clear();
    }
}
