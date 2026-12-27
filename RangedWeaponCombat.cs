using System.Runtime.CompilerServices;
using HarmonyLib;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Movement;

namespace TAMA;

public sealed partial class LasgunMod
{
    private const float RaiseTime = 0.35f;

    private static readonly ConditionalWeakTable<CharacterCold, RaiseDelay> RaiseDelays = new();

    private sealed class RaiseDelay
    {
        public int StartedAt;
    }

    private static void InstallRangedCombat(ModContext context)
    {
        InstallRifleAim(context);
        SafePatch.Apply(context.Harmony, AccessTools.Method(typeof(CombatSystem), "Aim"),
            prefix: new HarmonyMethod(typeof(LasgunMod), nameof(CanFireNow)));
        SafePatch.Apply(context.Harmony, AccessTools.Method(typeof(CombatSystem), "ApplyFire"),
            prefix: new HarmonyMethod(typeof(LasgunMod), nameof(CancelInterruptedShot)));
        context.AddSystem("lasgun-reload", _ => new AutomaticReload(), SystemAnchor.AfterPart(StandardParts.Combat));
        SafePatch.Apply(context.Harmony, 
            AccessTools.Method(typeof(MovementSystem), "MoveCharacter"),
            postfix: new HarmonyMethod(typeof(LasgunMod), nameof(AlignRangedFacing)));
        SafePatch.Apply(context.Harmony, 
            AccessTools.Method(typeof(CombatSystem), "TickRanged"),
            prefix: new HarmonyMethod(typeof(LasgunMod), nameof(StartRaiseDelay)));
        SafePatch.Apply(context.Harmony, 
            AccessTools.Method(typeof(CombatSystem), "Aim"),
            prefix: new HarmonyMethod(typeof(LasgunMod), nameof(ControlFireCadence)));
        SafePatch.Apply(context.Harmony, 
            AccessTools.Method(typeof(CombatSystem), "Reload"),
            prefix: new HarmonyMethod(typeof(LasgunMod), nameof(CompleteInterruptedReload)));
        SafePatch.Apply(context.Harmony, 
            AccessTools.PropertyGetter(typeof(Fighter), nameof(Fighter.Factors)),
            postfix: new HarmonyMethod(typeof(LasgunMod), nameof(RemoveRangedGearPenalty)));
        SafePatch.Apply(context.Harmony, 
            AccessTools.Method(typeof(StatGetter), nameof(StatGetter.Get)),
            postfix: new HarmonyMethod(typeof(LasgunMod), nameof(RemoveCrossbowPenalty)));
    }

    private static void AlignRangedFacing(World world, int i, ref CharacterHot n, CharacterCold cold)
    {
        if (n.Task != (byte)CharacterTask.Attack || !cold.CarriedBy.IsNone ||
            cold.Medical is not { Incapacitated: false } ||
            world.SystemOf<CombatSystem>() is not { } combat)
            return;

        var id = new CharacterId(i, n.Generation);
        if (!BolterCarryAnimation.IsAttackingWithRifle(cold, n) &&
            combat.RangedPoseOf(id, world.Tick, world.TickSeconds) is not { Pose: RangedPose.Aim or RangedPose.Shot })
            return;

        var state = combat.StateOf(id);
        var previous = world.Characters.Previous;
        if ((uint)state.TargetSlot >= (uint)previous.Length) return;
        ref readonly var target = ref previous[state.TargetSlot];
        if (!target.Alive || target.Generation != state.TargetGeneration) return;

        FaceOpponent(ref n, cold, target.Position);
    }

    private static void FaceOpponent(ref CharacterHot n, CharacterCold cold, System.Numerics.Vector3 target)
    {
        var facing = target - n.Position;
        if (facing.X * facing.X + facing.Z * facing.Z <= 1e-4f) return;

        // Movement may turn the body along its path. Aim after that step, and align the
        // rendered pose before animation samples movement relative to the new facing.
        n.Yaw = MathF.Atan2(facing.X, facing.Z);
        if (cold.Animation is { } animation)
        {
            animation.DrawYaw = n.Yaw;
            animation.HasDrawYaw = true;
        }
    }

    private static bool IsLasgun(Fighter? fighter) => fighter?.Crossbow?.Data.StringId is LasgunItems.LasgunId or LasgunItems.LasgunV2Id;

    private static bool IsLasgunId(string? id) => ItemCatalog.Weapon(id)?.InstantReload == true;

    private static bool FireInterrupted(CombatSystem combat, World world, CharacterCold cold, in CombatSlot state)
    {
        if (!BolterCarryAnimation.HasModRifle(cold) && !ForcedRangedMode.Active(cold)) return false;
        if (ManualReload.IsReloading(cold)) return true;
        if (state.ReloadLeft > 0 && state.RangedState == (byte)RangedStates.Reloading) return true;
        // EndReaction clears ReactTech on the dodge recovery tick before TickRanged runs.
        if (state.ReactTech >= 0 && combat.Techniques[state.ReactTech].IsDodge) return true;
        return world.Tick < state.StunUntil || state.HitTick >= 0 &&
            world.Tick - state.HitTick < Math.Ceiling(CombatTuning.InterruptPause / world.TickSeconds);
    }

    private static bool CanFireNow(CombatSystem __instance, World world, CharacterCold cold, ref CombatSlot s) =>
        !FireInterrupted(__instance, world, cold, in s);

    private static bool CancelInterruptedShot(CombatSystem __instance, World world, in Effect e)
    {
        // Recheck the current write slot before committing the reserved round.
        var cold = world.Characters.Cold(e.Source);
        ref var state = ref __instance._write[e.Source];
        if (cold is null || !FireInterrupted(__instance, world, cold, in state)) return true;
        if (state.Shots == e.Arg + 1 && state.ShotTick == world.Tick)
        {
            state.Shots--;
            state.Loaded++;
            cold.CrossbowShots = state.Loaded;
            state.ShotTick = __instance._read[e.Source].ShotTick;
        }
        return false;
    }

    private static void StartRaiseDelay(CharacterCold cold, ref CombatSlot s, int now)
    {
        if (StyleFor(cold.Fighter?.Crossbow?.Data.StringId) is null) return;
        if (!cold.RangedCombatMode || (s.RangedState == (byte)RangedStates.NoTarget && s.TargetSlot >= 0))
            RaiseDelays.GetValue(cold, _ => new RaiseDelay()).StartedAt = now;
    }

    private static void ControlFireCadence(World world, CharacterCold cold, ref CombatSlot s, int now, float dt)
    {
        var weaponId = cold.Fighter?.Crossbow?.Data.StringId;
        if (StyleFor(weaponId) is not { } style) return;

        float raiseRemaining = RaiseDelays.TryGetValue(cold, out var raise)
            ? RaiseTime - (now - raise.StartedAt) * world.TickSeconds
            : 0f;
        if (s.Shots == 0)
        {
            if (raiseRemaining > 0.000001f)
                s.Steady = Math.Max(s.Steady, dt + raiseRemaining);
            return;
        }

        // Use the existing shot tick so reloading and switching targets respect the same fire interval.
        float elapsed = (now - s.ShotTick) * world.TickSeconds;
        var entry = ItemCatalog.Data.Weapons[weaponId!];
        float interval = entry.BurstSize > 0 && s.Loaded % entry.BurstSize == 0
            ? entry.BurstPause
            : 1f / style.Cadence;
        float remaining = Math.Max(raiseRemaining, interval - elapsed);
        // Aim ticks down Steady before checking the line of fire and still grants normal aiming XP.
        s.Steady = remaining > 0.000001f ? dt + remaining : 0f;
    }

    private static void CompleteInterruptedReload(CharacterCold cold, ref CombatSlot s, float dt)
    {
        if (s.ReloadLeft <= dt || !IsLasgunId(cold.Fighter?.Crossbow?.Data.StringId)) return;

        s.ReloadTime = dt;
        s.ReloadLeft = dt;
    }

    private static void RemoveRangedGearPenalty(Fighter __instance, ref StatFactors __result)
    {
        if (IsLasgun(__instance))
        {
            __result = __result with { Ranged = Math.Max(1f, __result.Ranged) };
        }
    }

    private static void RemoveCrossbowPenalty(CharacterCold c, StatsEnumerated stat, bool unmodified, ref float __result)
    {
        if (!unmodified && stat == StatsEnumerated.Crossbows && IsLasgun(c.Fighter) && c.Stats is { } stats)
        {
            __result = Math.Max(__result, stats.Stored(stat));
        }
    }

    private sealed class AutomaticReload : ICombatSpeedFilter, IWorldReady
    {
        public void Ready(World world, bool fromSave)
        {
            RifleAims.Clear();
            PendingShots.Clear();
            PendingImpacts.Clear();
        }

        public float Rate(World world, in CombatSpeedAsk ask)
        {
            if (ask.Kind != CombatSpeedKind.Reload ||
                !world.Characters.TryResolveNext(ask.Character, out int slot) ||
                world.Characters.Cold(slot) is not { Fighter.Crossbow: { } crossbow } shooter ||
                !IsLasgunId(crossbow.Data.StringId))
            {
                return ask.Rate;
            }

            float crossbows = StatGetter.Get(shooter, StatsEnumerated.Crossbows, unmodified: false);
            float dexterity = StatGetter.Get(shooter, StatsEnumerated.Dexterity, unmodified: false);
            float skill = RangedFormulas.SkillBlend(crossbows, dexterity);
            float normalTime = RangedFormulas.ReloadTime(skill, crossbow.Stats.ReloadMin, crossbow.Stats.ReloadMax);

            // Chamber within one simulation tick. Meitou still checks for and consumes the original ammunition.
            return Math.Max(ask.Rate, normalTime / (world.TickSeconds * 0.5f));
        }
    }
}
