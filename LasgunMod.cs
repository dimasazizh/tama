using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Reflection.Emit;
using HarmonyLib;
using Meitou.Data;
using Meitou.Data.Characters;
using Meitou.Data.World;
using Meitou.Game.Rendering.Characters;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Combat;

namespace TAMA;

public sealed partial class LasgunMod : IMod, IModDataPhase
{
    private static readonly ConcurrentQueue<VisualShot> PendingShots = new();
    private static readonly ConcurrentQueue<VisualImpact> PendingImpacts = new();

    private sealed record FlashStyle(string Effect, int Variants, Vector3 Tint)
    {
        public string Pick() => Variants == 1 ? Effect : $"{Effect}{Random.Shared.Next(1, Variants + 1)}";
    }

    private sealed record ShotStyle(float Cadence, Vector3 Muzzle, TrailStyle Trail, Vector3 LightColour, float LightRange, FlashStyle Flash,
        string Type, string? Mesh, string? Impact);
    private readonly record struct VisualShot(int Id, CharacterId Shooter, Vector3 Origin, Vector3 Direction,
        float AimDistance, float Speed, ShotStyle Style);
    private readonly record struct VisualImpact(int Id, CharacterId Shooter, Vector3 Point,
        Vector3 Feet = default, Vector3 HullHalf = default);

    private sealed class VisibleTrail(VisualShot shot, Vector3 muzzle)
    {
        public VisualShot Shot { get; } = shot;
        private WorldLight? lamp;
        private float flightSeconds;
        public void Advance(ModFrame frame)
        {
            if (!frame.Paused)
                flightSeconds += (float)Math.Min(0.04, frame.Seconds * frame.Speed);
        }

        public Vector3 BoltPosition(Vector3 limit)
        {
            var segment = limit - muzzle;
            float distance = segment.Length();
            if (distance < 0.0001f) return limit;
            float fraction = Math.Min(flightSeconds / 0.12f, flightSeconds * Shot.Speed / distance);
            return fraction >= 1f ? limit : muzzle + segment * fraction;
        }

        private bool IsBolt => Shot.Style.Type == "bolter";
        public void Draw(ModContext context, Vector3 point)
        {
            lamp ??= CreateShotLight(point, Shot.Style, $"TAMA/bolt/{Shot.Id}");
            BoltLamps.Add(lamp with { Position = point });
            var at = At(point);
            context.KeepTrail(at, Shot.Style.Trail, seconds: IsBolt ? 0.1f : 1f);
            if (!IsBolt) return;
            var axis = Project(Shot.Origin + Shot.Direction * Shot.AimDistance) - muzzle;
            if (Shot.Style.Mesh is { } mesh && axis.LengthSquared() > 0.0001f)
            {
                var direction = Vector3.Normalize(axis);
                var rotation = direction.Z < -0.99999f ? Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI)
                    : Quaternion.Normalize(new Quaternion(Vector3.Cross(Vector3.UnitZ, direction), 1f + direction.Z));
                var transform = Matrix4x4.CreateFromQuaternion(rotation) * Matrix4x4.CreateTranslation(point);
                context.Meshes.Draw($"bolter-{Shot.Id}", [new ModMesh(Path.Combine(context.Folder, mesh), transform)]);
            }
            context.KeepEffect("TAMA_BolterTracerHalo", at, seconds: 0.1f, tint: new Vector3(4f, 3f, 0.3f));
        }

        public void Stop(ModContext context)
        {
            if (IsBolt) context.StopEffect("TAMA_BolterTracerHalo", At(muzzle));
            context.StopTrail(At(muzzle));
        }
        public long Started { get; } = Stopwatch.GetTimestamp();
        public bool ReachedProjectile { get; set; }
        public bool Finished { get; set; }
        public EffectAnchor At(Vector3 point) => EffectAnchor.Tracked($"rifle-{Shot.Id}", point);

        public Vector3 Project(Vector3 point)
        {
            // A single visual ray meets the simulation ray at the intended target's depth.
            float distance = Math.Max(0f, Vector3.Dot(point - Shot.Origin, Shot.Direction));
            var aim = Shot.Origin + Shot.Direction * Shot.AimDistance;
            return muzzle + (aim - muzzle) * (distance / Shot.AimDistance);
        }

        public Vector3 ProjectImpact(VisualImpact impact)
        {
            var end = Project(impact.Point);
            var segment = end - muzzle;
            // The rendered line starts at the muzzle, so it can enter the hull before the simulation ray.
            return impact.HullHalf != Vector3.Zero &&
                CombatSystem.HitHull(muzzle, segment, impact.Feet, impact.HullHalf, out float enter)
                ? muzzle + segment * enter
                : end;
        }
    }

    // Both the visual feed and the carried-lamp collection run on the host's render thread.
    private static readonly List<WorldLight> BoltLamps = new();

    private static WorldLight CreateShotLight(Vector3 position, ShotStyle style, string key) =>
        new(position, style.LightColour, 1.1f, style.LightRange, WorldLightType.Point,
            Vector3.UnitY, 0, 0, 1, WorldLightEffect.None, WorldLightRule.WhenBuildingOn,
            false, 0, "TAMA/ProjectileLight", "", key, PowerOn: true);

    private static void AddBoltLamps(List<WorldLight> into) => into.AddRange(BoltLamps);

    private static readonly TrailStyle BoltBody = new()
    {
        Width = 1.1f, EndWidth = 0.18f, Seconds = 0.055f,
        Colour = new Vector4(3.5f, 2.6f, 0.14f, 0.65f),
        EndColour = new Vector4(1.4f, 0.8f, 0.02f, 0f),
        Material = "TAMA/BolterBody"
    };

    // The native tracer pass colours every bolt white. Give it only the bolts it owns.
    private static IEnumerable<CodeInstruction> ExcludeCustomBolts(IEnumerable<CodeInstruction> source)
    {
        var snapshot = AccessTools.PropertyGetter(typeof(WorldSnapshot), nameof(WorldSnapshot.Projectiles));
        var nativeBolts = AccessTools.Method(typeof(LasgunMod), nameof(NativeBolts));
        if (snapshot is null || nativeBolts is null)
        {
            foreach (var instruction in source) yield return instruction;
            yield break;
        }
        foreach (var instruction in source)
        {
            yield return instruction;
            if (instruction.Calls(snapshot))
                yield return new CodeInstruction(OpCodes.Call, nativeBolts);
        }
    }

    private static IReadOnlyList<ProjectileSnapshot> NativeBolts(IReadOnlyList<ProjectileSnapshot> bolts)
    {
        for (int i = 0; i < bolts.Count; i++)
            if (IsBolterMesh(bolts[i].Mesh))
                return bolts.Where(b => !IsBolterMesh(b.Mesh)).ToArray();
        return bolts;
    }

    private static readonly TrailStyle Laser = new()
    {
        // The ribbon covers the halo. The texture concentrates brightness along its axis.
        Width = 2.5f,
        EndWidth = 1.05f,
        Seconds = 0.75f,
        Colour = new Vector4(4f, 1.9f, 1.5f, 1f),
        EndColour = new Vector4(3.2f, 0.72f, 0.50f, 0f),
        Material = "TAMA/LasgunTracer"
    };

    private static readonly Dictionary<string, ShotStyle> Styles = ItemCatalog.Data.Weapons.ToDictionary(
        pair => pair.Key, pair => CreateStyle(pair.Value));

    private static ShotStyle CreateStyle(WeaponEntry w)
    {
        static Vector3 V(float[] v) => new(v[0], v[1], v[2]);
        var template = w.ProjectileType == "lasgun" ? Laser : BoltBody;
        var c = w.ProjectileColor;
        var trail = template with { Width = w.TrailWidth, EndWidth = w.TrailEndWidth, Seconds = w.TrailSeconds,
            Colour = new(c[0], c[1], c[2], c[3]) };
        return new(w.RoundsPerSecond, V(w.MuzzleOffset), trail, V(w.LightColor), w.LightRadius,
            new(w.FlashEffect, w.FlashVariants, V(w.FlashTint)), w.ProjectileType, ItemCatalog.Data.Ammo[w.Ammo].LiveMesh, w.ImpactEffect);
    }

    private static ShotStyle? StyleFor(string? id) => id == null ? null : Styles.GetValueOrDefault(id);

    public void EditData(ModDataContext data)
    {
        CombatMovement.ConfigureShotAnimations(data);
        BolterCarryAnimation.Register(data);
        ItemCatalog.Data.Register(data);
    }

    public void Initialize(ModContext context)
    {
        CatalogAmmunition.Install(context);
        ManualReload.Install(context);
        WeaponIcons.Install(context);
        AmmoHud.Install(context);
        WeaponSounds.Install(context);
        SafePatch.Apply(context.Harmony, 
            AccessTools.Method(typeof(CombatSystem), "ApplyFire"),
            transpiler: new HarmonyMethod(typeof(LasgunMod), nameof(TrackRifleProjectile)));
        SafePatch.Apply(context.Harmony, 
            AccessTools.Method(typeof(CombatSystem), nameof(CombatSystem.BoltHit)),
            postfix: new HarmonyMethod(typeof(LasgunMod), nameof(RecordBodyImpact)));
        SafePatch.Apply(context.Harmony, 
            AccessTools.Method(typeof(ProjectileFlight), "Land"),
            prefix: new HarmonyMethod(typeof(LasgunMod), nameof(RecordSurfaceImpact)));
        SafePatch.Apply(context.Harmony, 
            AccessTools.Method(typeof(CharacterAppearance), "AddCrossbow"),
            postfix: new HarmonyMethod(typeof(LasgunMod), nameof(PlaceStowedRifle)));
        SafePatch.Apply(context.Harmony, AccessTools.Method(typeof(CombatSystem), "StickBolt"),
            prefix: new HarmonyMethod(typeof(LasgunMod), nameof(AllowEmbeddedBolt)));
        InstallRangedCombat(context);
        ForcedRangedMode.Install(context);
        CombatMovement.Install(context);
        BolterCarryAnimation.Install(context);
        SafePatch.Apply(context.Harmony, AccessTools.Method("Meitou.Game.Effects.Debris:AddBolts"),
            transpiler: new HarmonyMethod(typeof(LasgunMod), nameof(ExcludeCustomBolts)));
        SafePatch.Apply(context.Harmony, AccessTools.Method("Meitou.Game.Effects.Debris:AddTracers"),
            transpiler: new HarmonyMethod(typeof(LasgunMod), nameof(ExcludeCustomBolts)));
        SafePatch.Apply(context.Harmony, AccessTools.Method(typeof(CharacterRenderer), nameof(CharacterRenderer.CollectLamps)),
            postfix: new HarmonyMethod(typeof(LasgunMod), nameof(AddBoltLamps)));
        SafePatch.Apply(context.Harmony, AccessTools.Method(typeof(ProjectileFlight), nameof(ProjectileFlight.Fly)),
            postfix: new HarmonyMethod(typeof(LasgunMod), nameof(UpdateFlameExposure)));
        InstallShotVisuals(context);
    }

    private static void InstallShotVisuals(ModContext context)
    {
        var trails = new List<VisibleTrail>();
        var flameBursts = new Dictionary<CharacterId, (float Left, ShotStyle Style)>();
        var endpoints = new Dictionary<(int Id, CharacterId Shooter), VisualImpact>();
        context.AddProjectileFeed(shots =>
        {
            foreach (var shot in shots)
            {
                if (shot.Change == ProjectileChange.Landed)
                    endpoints.TryAdd((shot.Id, shot.Shooter), new VisualImpact(shot.Id, shot.Shooter, shot.Position));
            }
        });
        context.AddFrame(frame =>
        {
            BoltLamps.Clear();
            while (PendingImpacts.TryDequeue(out var impact))
                endpoints[(impact.Id, impact.Shooter)] = impact;

            for (int i = trails.Count - 1; i >= 0; i--)
            {
                var trail = trails[i];
                var shot = trail.Shot;
                trail.Advance(frame);
                if (trail.Finished)
                {
                    trail.Stop(context);
                    trails.RemoveAt(i);
                }
                else if (endpoints.TryGetValue((shot.Id, shot.Shooter), out var hit))
                {
                    // Finish along the same visual ray when the simulation reports an impact.
                    var projectedHit = trail.ProjectImpact(hit);
                    var head = trail.BoltPosition(projectedHit);
                    trail.Draw(context, head);
                    if (head != projectedHit) continue;
                    endpoints.Remove((shot.Id, shot.Shooter));
                    if (shot.Style.Impact is { } effect && context.HasEffect(effect))
                    {
                        bool bodyHit = hit.HullHalf != Vector3.Zero;
                        var rebound = Vector3.Normalize(-shot.Direction + Vector3.UnitY * 0.45f);
                        var position = projectedHit - shot.Direction * 0.35f;
                        var anchor = EffectAnchor.At(position, AlongShot(rebound));
                        if (bodyHit) anchor = anchor.Sized(1.55f);
                        context.PlayEffect(effect, anchor, seconds: 0.06f);

                        if (bodyHit)
                        {
                            // Overlap the flashes and send the second spray sideways to widen the sparks.
                            var side = Vector3.Transform(rebound, Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.45f));
                            context.PlayEffect(effect, EffectAnchor.At(position, AlongShot(side)), seconds: 0.06f);
                        }
                    }
                    trail.Finished = true;
                }
                else if (SnapshotPosition(frame, shot) is { } point)
                {
                    var projected = trail.Project(point);
                    trail.Draw(context, trail.BoltPosition(projected));
                    trail.ReachedProjectile = true;
                }
                else if (trail.ReachedProjectile || Stopwatch.GetElapsedTime(trail.Started).TotalSeconds > 0.3)
                {
                    trail.Stop(context);
                    trails.RemoveAt(i);
                }
            }

            for (int i = 0; i < 16 && PendingShots.TryDequeue(out var shot); i++)
            {
                var muzzle = EffectAnchor.Bone(shot.Shooter, "Bip01 Prop2", shot.Style.Muzzle);
                if (shot.Style.Type == "flamer")
                {
                    flameBursts[shot.Shooter] = (FlameBurstSeconds, shot.Style);
                    continue;
                }
                var position = context.DrawnAt(muzzle) ?? shot.Origin;
                // Choose on the rendering thread so flash variation does not affect simulation.
                var flash = shot.Style.Flash;
                string effect = flash.Pick();
                if (context.HasEffect(effect))
                {
                    // Flame particles fly along the shot; the other rifles use stationary flashes.
                    var anchor = EffectAnchor.At(position, shot.Style.Type == "melta" ? AlongShot(shot.Direction) : null);
                    context.PlayEffect(effect, anchor, seconds: 0.06f, tint: flash.Tint);
                }

                var trail = new VisibleTrail(shot, position);
                trail.Draw(context, position);
                trails.Add(trail);
            }

            foreach (var shooter in flameBursts.Keys.ToArray())
            {
                var (remaining, flameStyle) = flameBursts[shooter];
                var effect = flameStyle.Flash.Effect;
                var anchor = EffectAnchor.Tracked($"flame-{shooter}", Vector3.Zero);
                var offset = flameStyle.Muzzle;
                var tip = context.DrawnAt(EffectAnchor.Bone(shooter, "Bip01 Prop2", offset));
                var rear = context.DrawnAt(EffectAnchor.Bone(shooter, "Bip01 Prop2", offset - Vector3.UnitY));
                float left = remaining - (frame.Paused ? 0f : (float)(frame.Seconds * frame.Speed));
                if (left <= 0 || !RifleAims.TryGetValue(shooter, out var aim) || StyleFor(aim.Weapon) != flameStyle ||
                    tip is not { } nozzle || rear is not { } basePoint || Vector3.DistanceSquared(nozzle, basePoint) < 0.0001f)
                {
                    context.StopEffect(effect, anchor);
                    flameBursts.Remove(shooter);
                    continue;
                }
                // Move the emitter with the nozzle while previously emitted smoke drifts in world space.
                flameBursts[shooter] = (left, flameStyle);
                var direction = Vector3.Normalize(nozzle - basePoint);
                context.KeepEffect(effect, EffectAnchor.Tracked($"flame-{shooter}", nozzle,
                    AlongShot(direction)), seconds: 0.12f);
                // Let the light travel into the flame as the first particles leave the nozzle.
                float lightDistance = Math.Min(48f, (FlameBurstSeconds - left) * 165f);
                BoltLamps.Add(CreateShotLight(nozzle + direction * lightDistance, flameStyle,
                    $"TAMA/flame/{shooter.Slot}/{shooter.Generation}"));
            }

            // Keep impacts for one frame so a projectile that hit before its first render still draws a segment.
            foreach (var key in endpoints.Keys.ToArray())
            {
                if (!trails.Any(trail => (trail.Shot.Id, trail.Shot.Shooter) == key))
                    endpoints.Remove(key);
            }
        });
    }

    private static Vector3? SnapshotPosition(ModFrame frame, VisualShot shot)
    {
        foreach (var bolt in frame.Snapshot.Projectiles)
        {
            if (bolt.Id != shot.Id || bolt.Shooter != shot.Shooter) continue;
            foreach (var previous in frame.PreviousSnapshot.Projectiles)
                if (previous.Id == shot.Id && previous.Shooter == shot.Shooter)
                    return Vector3.Lerp(previous.Position, bolt.Position, frame.Alpha);
            return Vector3.Lerp(shot.Origin, bolt.Position, frame.Alpha);
        }
        return null;
    }

    private static Quaternion AlongShot(Vector3 direction)
    {
        float dot = Vector3.Dot(Vector3.UnitY, direction);
        return dot < -0.9999f ? Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI)
            : Quaternion.Normalize(new Quaternion(Vector3.Cross(Vector3.UnitY, direction), 1f + dot));
    }

    private static void PlaceStowedRifle(CharacterAppearance __instance, GameRecord bow)
    {
        if (StyleFor(bow.StringId) is null) return;

        float stowedOffset = bow.StringId switch
        {
            LasgunItems.LasgunV2Id => 0.65f,
            RifleItems.BolterId => 0.525f,
            RifleItems.StillpiercerId => -0.4f,
            RifleItems.MeltaGunId => -0.65f,
            _ => 1.55f
        };

        for (int i = __instance.Parts.Count - 1; i >= 0; i--)
        {
            var part = __instance.Parts[i];
            if (part.Record != bow || part.Field != "mesh" || part.Point == "hands") continue;

            __instance.Parts[i] = part with
            {
                PointOffset = new Vector3(0f, 0f, 0.5f),
                Local = Matrix4x4.CreateRotationY(-MathF.PI / 2f) *
                    Matrix4x4.CreateTranslation(0f, stowedOffset, 0f)
            };
            break;
        }
    }

    private static IEnumerable<CodeInstruction> TrackRifleProjectile(IEnumerable<CodeInstruction> source)
    {
        var add = AccessTools.Method(typeof(ProjectileFlight), nameof(ProjectileFlight.Add));
        var track = AccessTools.Method(typeof(LasgunMod), nameof(AddProjectile));
        if (add is null || track is null) return source;
        var instructions = source.ToList();
        int index = instructions.FindIndex(instruction => instruction.Calls(add));
        if (index < 0) throw new InvalidOperationException("ApplyFire no longer calls ProjectileFlight.Add.");

        var call = instructions[index];
        var loadWorld = new CodeInstruction(OpCodes.Ldarg_1);
        loadWorld.labels.AddRange(call.labels);
        call.labels.Clear();
        instructions.Insert(index, loadWorld);
        call.opcode = OpCodes.Call;
        call.operand = track;
        return instructions;
    }

    private static void AddProjectile(ProjectileFlight flight, in Projectile shot, World world)
    {
        var weaponId = world.Characters.Cold(shot.Shooter)?.Fighter?.Crossbow?.Data.StringId;
        if (StyleFor(weaponId) is { } style)
        {
            var shooter = new CharacterId(shot.Shooter, shot.ShooterGeneration);
            var aim = world.Characters.Previous[shot.Target].Position +
                Vector3.UnitY * CombatSystem.AimHeightOf(world.Characters.Cold(shot.Target));
            float aimDistance = Math.Max(1f, Vector3.Dot(aim - shot.Position, shot.Direction));
            if (style.Type == "flamer")
                StartFlameExposure(world, shooter, shot);
            PendingShots.Enqueue(new VisualShot(shot.Id, shooter, shot.Position, shot.Direction, aimDistance, shot.Speed, style));
            while (PendingShots.Count > 16) PendingShots.TryDequeue(out _);
        }
        flight.Add(shot);
        if (StyleFor(weaponId)?.Type is not ("melta" or "flamer")) return;

        // The engine consumes one charge and fires the center pulse. Add six more on the cone rim.
        for (int index = 0; index < ItemCatalog.Data.Effects.ConeExtraProjectiles; index++)
        {
            var pulse = shot;
            pulse.Id = flight.NextId();
            pulse.Direction = RangedFormulas.Deviate(shot.Direction, ItemCatalog.Data.Effects.ConeHalfAngleDegrees, (float)index / ItemCatalog.Data.Effects.ConeExtraProjectiles);
            flight.Add(pulse);
        }
    }

    private static bool IsBolterTracer(in Projectile p) => IsBolterMesh(p.Mesh);

    private static readonly HashSet<string> BolterMeshes = ItemCatalog.Data.Weapons.Values
        .Where(w => w.ProjectileType == "bolter")
        .SelectMany(w => (w.AlternateAmmo ?? []).Prepend(w.Ammo))
        .Select(id => ItemCatalog.Data.Ammo[id].LiveMesh)
        .OfType<string>().Select(path => Path.GetFileName(path)).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static bool IsBolterMesh(string mesh) => BolterMeshes.Contains(Path.GetFileName(mesh));

    private static bool AllowEmbeddedBolt(in Projectile p) => !IsBolterTracer(p);

    private static void RecordBodyImpact(World world, in Projectile p, int v, bool __result)
    {
        if (!__result || p.Turret || (p.Mesh is { Length: > 0 } && !IsBolterTracer(p)) ||
            world.Characters.Cold(v) is not { } victim) return;

        // Match the flight step's swept body test, including any drop applied this tick.
        var feet = world.Characters.Previous[v].Position;
        var half = CombatSystem.HullHalf(victim);
        var segment = p.Direction * (p.Speed * world.TickSeconds);
        if (!CombatSystem.HitHull(p.Position, segment, feet, half, out float enter)) return;

        QueueImpact(p, p.Position + segment * enter, feet, half);
    }

    private static void RecordSurfaceImpact(ref Projectile p, Vector3 at)
    {
        // A grazing shot can be discarded without ever publishing a Landed event.
        if (IsBolterTracer(p)) p.Mesh = string.Empty;
        if (!p.Turret && p.Mesh is not { Length: > 0 }) QueueImpact(p, at);
    }

    private static void QueueImpact(in Projectile projectile, Vector3 point, Vector3 feet = default, Vector3 half = default)
    {
        var shooter = new CharacterId(projectile.Shooter, projectile.ShooterGeneration);
        PendingImpacts.Enqueue(new VisualImpact(projectile.Id, shooter, point, feet, half));
        while (PendingImpacts.Count > 256) PendingImpacts.TryDequeue(out _);
    }
}
