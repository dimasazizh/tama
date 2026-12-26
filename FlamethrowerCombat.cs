using System.Numerics;
using System.Runtime.CompilerServices;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Weather;

namespace TAMA;

public sealed partial class LasgunMod
{
    private static float FlameBurstSeconds => ItemCatalog.Data.Effects.FlameBurstSeconds;
    private sealed record FlameExposure(CharacterId Shooter, float Range, float Speed, float Age);
    private static readonly ConditionalWeakTable<World, List<FlameExposure>> FlameExposures = new();

    private static void StartFlameExposure(World world, CharacterId shooter, in Projectile shot)
    {
        var bursts = FlameExposures.GetOrCreateValue(world);
        bursts.RemoveAll(burst => burst.Shooter == shooter);
        bursts.Add(new(shooter, Math.Max(0f, shot.RangeLeft), shot.Speed, 0f));
    }

    private static void UpdateFlameExposure(World world, CombatSystem combat)
    {
        if (!FlameExposures.TryGetValue(world, out var bursts)) return;
        var table = world.Characters;
        for (int i = bursts.Count - 1; i >= 0; i--)
        {
            var burst = bursts[i];
            if (!table.TryResolveNext(burst.Shooter, out int slot) || table.Cold(slot) is not { } shooter ||
                shooter.Medical is not { Incapacitated: false } ||
                StyleFor(shooter.Fighter?.Crossbow?.Data.StringId)?.Type != "flamer")
            {
                bursts.RemoveAt(i);
                continue;
            }
            var state = combat.StateOf(burst.Shooter);
            if (!state.Ranged || FireInterrupted(combat, world, shooter, state) ||
                !table.TryResolveNext(new CharacterId(state.TargetSlot, state.TargetGeneration), out int target))
            {
                bursts.RemoveAt(i);
                continue;
            }
            float dt = Math.Min(world.TickSeconds, FlameBurstSeconds - burst.Age);
            float age = burst.Age + dt;
            var from = CombatSystem.Barrel(table.Previous[slot]);
            var axis = table.Previous[target].Position + Vector3.UnitY * CombatSystem.AimHeightOf(table.Cold(target)) - from;
            if (axis.LengthSquared() > 0.0001f)
                BurnFlameCone(world, combat, slot, from, Vector3.Normalize(axis), Math.Min(burst.Range, age * burst.Speed), dt);
            if (age >= FlameBurstSeconds) bursts.RemoveAt(i);
            else bursts[i] = burst with { Age = age };
        }
    }

    private static void BurnFlameCone(World world, CombatSystem combat, int shooter, Vector3 from,
        Vector3 direction, float reach, float dt)
    {
        var table = world.Characters;
        var mid = from + direction * (reach * 0.5f);
        var candidates = new List<int>();
        world.Grid.Query(mid.X, mid.Z, reach * 0.5f + reach * ItemCatalog.Data.Effects.FlameRadiusPerDistance + RangedTuning.MaxHullReach,
            ref candidates, static (int slot, ref List<int> result) => result.Add(slot));
        foreach (int slot in candidates)
        {
            if (slot == shooter || !table.Previous[slot].Alive || table.Cold(slot) is not { } victim ||
                victim.Medical is not { Dead: false } medical || victim.Race is not { } race ||
                race.ImmuneTo(WeatherAffecting.Burning)) continue;

            var half = CombatSystem.HullHalf(victim);
            var centre = table.Previous[slot].Position + Vector3.UnitY * half.Y;
            float depth = Math.Clamp(Vector3.Dot(centre - from, direction), 0f, reach);
            var onAxis = from + direction * depth;
            var contact = Vector3.Clamp(onAxis, centre - half, centre + half);
            float radius = 1f + depth * ItemCatalog.Data.Effects.FlameRadiusPerDistance;
            if (Vector3.DistanceSquared(onAxis, contact) > radius * radius) continue;
            if (SolidHits.Hit(world.Walkability, combat.Buildings, from, contact - from,
                RangedTuning.FlightTerrainStep, out _, out bool ready) >= 0 || !ready) continue;

            float protection = WeatherSystem.Protection(victim, WeatherAffecting.Burning);
            HealthObservers.Before(world, slot);
            bool burned = medical.Burning(ItemCatalog.Data.Effects.BurnPerSecond * dt, protection);
            HealthObservers.After(world, slot, HealthChangeKind.Environment);
            if (burned)
                world.SystemOf<WeatherSystem>()?.Hurt(world, slot, victim, WeatherNotice.Burning, protection, WeatherSystem.BurningEvent, null);
        }
    }
}
