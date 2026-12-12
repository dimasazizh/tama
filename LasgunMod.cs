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
    private const float ShotsPerSecond = 3f;
    private const string MuzzleFlash = "TAMA_LasgunMuzzleFlash";
    // Measured from the packaged mesh in the crossbow hand attachment's local coordinates.
    private static readonly Vector3 MuzzleOffset = new(-1.75f, 8.2f, 0f);
    private static readonly ConcurrentQueue<VisualShot> PendingShots = new();
    private static readonly ConcurrentQueue<VisualImpact> PendingImpacts = new();

    private sealed record FlashStyle(string Effect, int Variants, Vector3 Tint)
    {
        public string Pick() => Variants == 1 ? Effect : $"{Effect}{Random.Shared.Next(1, Variants + 1)}";
    }

    private sealed record ShotStyle(float Cadence, Vector3 Muzzle, TrailStyle Trail, Vector3 LightColour, float LightRange, FlashStyle Flash,
        string? Impact = null);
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

        private bool IsBolt => Shot.Style == BolterStyle;
        public void Draw(ModContext context, Vector3 point)
        {
            lamp ??= CreateShotLight(point, Shot.Style, $"TAMA/bolt/{Shot.Id}");
            BoltLamps.Add(lamp with { Position = point });
            var at = At(point);
            context.KeepTrail(at, Shot.Style.Trail, seconds: IsBolt ? 0.1f : 1f);
            if (!IsBolt) return;
            var axis = Project(Shot.Origin + Shot.Direction * Shot.AimDistance) - muzzle;
            if (axis.LengthSquared() > 0.0001f)
            {
                var direction = Vector3.Normalize(axis);
                var rotation = direction.Z < -0.99999f ? Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI)
                    : Quaternion.Normalize(new Quaternion(Vector3.Cross(Vector3.UnitZ, direction), 1f + direction.Z));
                var transform = Matrix4x4.CreateFromQuaternion(rotation) * Matrix4x4.CreateTranslation(point);
                context.Meshes.Draw($"bolter-{Shot.Id}", [new ModMesh(Path.Combine(context.Folder, RifleItems.BolterTracerMesh), transform)]);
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

    private static readonly Vector3 BoltLampColour = new(1f, 0.78f, 0.10f);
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
        foreach (var instruction in source)
        {
            yield return instruction;
            if (instruction.Calls(snapshot))
                yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(LasgunMod), nameof(NativeBolts)));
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

    private static readonly ShotStyle LasgunStyle = new(ShotsPerSecond, MuzzleOffset, Laser, new(1f, 0.12f, 0.06f), 45f,
        new FlashStyle(MuzzleFlash, 3, new Vector3(3.5f, 2.5f, 2f)), "TAMA_LaserImpact");
    private static readonly ShotStyle LasgunV2Style = LasgunStyle with { Muzzle = new(-1.26f, 9.14f, 0f) };
    private static readonly ShotStyle BolterStyle = new(1.65f, new(-1.3875f, 6.7875f, 0f),
        BoltBody, BoltLampColour, 45f,
        new FlashStyle("TAMA_BolterMuzzleFlash", 3, new Vector3(4f, 3.2f, 1.5f)), "TAMA_BolterImpact");
    private static readonly ShotStyle StillpiercerStyle = new(0.65f, new(-0.96f, 12.15f, 0f),
        Laser with { Seconds = 0.6f }, new(0.24f, 0.72f, 1f), 45f,
        new FlashStyle("TAMA_StillpiercerMuzzleFlash", 3, new Vector3(1.7f, 3.4f, 4f)), "TAMA_LaserImpact");
    private static readonly ShotStyle MeltaStyle = new(0.85f, new(-1.632f, 8.0f, 0f),
        BoltBody with { Width = 2.2f, Colour = new(3.5f, 1.8f, 0.15f, 0.7f) }, new(1f, 0.55f, 0.08f), 90f,
        new FlashStyle("TAMA_MeltaBurst", 1, new Vector3(3.5f, 2.6f, 1.45f)));

    private static readonly ShotStyle FlamethrowerStyle = new(0.49f, new(-0.72f, 8.58f, 0f),
        BoltBody, new(1f, 0.45f, 0.08f), 90f,
        new FlashStyle("TAMA_FlamethrowerBurst", 1, Vector3.One));

    private static ShotStyle? StyleFor(string? id) => id switch
    {
        LasgunItems.LasgunId => LasgunStyle,
        LasgunItems.LasgunV2Id => LasgunV2Style,
        RifleItems.BolterId => BolterStyle,
        RifleItems.StillpiercerId => StillpiercerStyle,
        RifleItems.MeltaGunId => MeltaStyle,
        RifleItems.FlamethrowerId => FlamethrowerStyle,
        _ => null
    };

    public void EditData(ModDataContext data)
    {
        CombatMovement.ConfigureShotAnimations(data);
        BolterCarryAnimation.Register(data);
        LasgunItems.Register(data);
        RifleItems.Register(data);
    }

    public void Initialize(ModContext context)
    {
        WeaponIcons.Install(context);
        WeaponSounds.Install(context);
        context.Harmony.Patch(
            AccessTools.Method(typeof(CombatSystem), "ApplyFire"),
            transpiler: new HarmonyMethod(typeof(LasgunMod), nameof(TrackRifleProjectile)));
        context.Harmony.Patch(
            AccessTools.Method(typeof(CombatSystem), nameof(CombatSystem.BoltHit)),
            postfix: new HarmonyMethod(typeof(LasgunMod), nameof(RecordBodyImpact)));
        context.Harmony.Patch(
            AccessTools.Method(typeof(ProjectileFlight), "Land"),
            prefix: new HarmonyMethod(typeof(LasgunMod), nameof(RecordSurfaceImpact)));
        context.Harmony.Patch(
            AccessTools.Method(typeof(CharacterAppearance), "AddCrossbow"),
            postfix: new HarmonyMethod(typeof(LasgunMod), nameof(PlaceStowedRifle)));
        context.Harmony.Patch(AccessTools.Method(typeof(CombatSystem), "StickBolt"),
            prefix: new HarmonyMethod(typeof(LasgunMod), nameof(AllowEmbeddedBolt)));
        InstallRangedCombat(context);
        ForcedRangedMode.Install(context);
        CombatMovement.Install(context);
        BolterCarryAnimation.Install(context);
        context.Harmony.Patch(AccessTools.Method("Meitou.Game.Effects.Debris:AddBolts"),
            transpiler: new HarmonyMethod(typeof(LasgunMod), nameof(ExcludeCustomBolts)));
        context.Harmony.Patch(AccessTools.Method("Meitou.Game.Effects.Debris:AddTracers"),
            transpiler: new HarmonyMethod(typeof(LasgunMod), nameof(ExcludeCustomBolts)));
        context.Harmony.Patch(AccessTools.Method(typeof(CharacterRenderer), nameof(CharacterRenderer.CollectLamps)),
            postfix: new HarmonyMethod(typeof(LasgunMod), nameof(AddBoltLamps)));
        InstallShotVisuals(context);
    }

    private static void InstallShotVisuals(ModContext context)
    {
        var trails = new List<VisibleTrail>();
        var flameBursts = new Dictionary<CharacterId, float>();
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
                if (shot.Style == FlamethrowerStyle)
                {
                    flameBursts[shot.Shooter] = 2f;
                    continue;
                }
                var position = context.DrawnAt(muzzle) ?? shot.Origin;
                // Choose on the rendering thread so flash variation does not affect simulation.
                var flash = shot.Style.Flash;
                string effect = flash.Pick();
                if (context.HasEffect(effect))
                {
                    // Flame particles fly along the shot; the other rifles use stationary flashes.
                    var anchor = EffectAnchor.At(position, shot.Style == MeltaStyle ? AlongShot(shot.Direction) : null);
                    context.PlayEffect(effect, anchor, seconds: 0.06f, tint: flash.Tint);
                }

                var trail = new VisibleTrail(shot, position);
                trail.Draw(context, position);
                trails.Add(trail);
            }

            foreach (var shooter in flameBursts.Keys.ToArray())
            {
                var effect = FlamethrowerStyle.Flash.Effect;
                var anchor = EffectAnchor.Tracked($"flame-{shooter}", Vector3.Zero);
                var offset = FlamethrowerStyle.Muzzle;
                var tip = context.DrawnAt(EffectAnchor.Bone(shooter, "Bip01 Prop2", offset));
                var rear = context.DrawnAt(EffectAnchor.Bone(shooter, "Bip01 Prop2", offset - Vector3.UnitY));
                float left = flameBursts[shooter] - (frame.Paused ? 0f : (float)(frame.Seconds * frame.Speed));
                if (left <= 0 || !RifleAims.TryGetValue(shooter, out var aim) || !aim.HipFire ||
                    tip is not { } nozzle || rear is not { } basePoint || Vector3.DistanceSquared(nozzle, basePoint) < 0.0001f)
                {
                    context.StopEffect(effect, anchor);
                    flameBursts.Remove(shooter);
                    continue;
                }
                // Move the emitter with the nozzle while previously emitted smoke drifts in world space.
                flameBursts[shooter] = left;
                var direction = Vector3.Normalize(nozzle - basePoint);
                context.KeepEffect(effect, EffectAnchor.Tracked($"flame-{shooter}", nozzle,
                    AlongShot(direction)), seconds: 0.12f);
                // Let the light travel into the flame as the first particles leave the nozzle.
                float lightDistance = Math.Min(48f, (2f - left) * 165f);
                BoltLamps.Add(CreateShotLight(nozzle + direction * lightDistance, FlamethrowerStyle,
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
            PendingShots.Enqueue(new VisualShot(shot.Id, shooter, shot.Position, shot.Direction, aimDistance, shot.Speed, style));
            while (PendingShots.Count > 16) PendingShots.TryDequeue(out _);
        }
        flight.Add(shot);
        if (weaponId is not (RifleItems.MeltaGunId or RifleItems.FlamethrowerId)) return;

        // The engine consumes one charge and fires the center pulse. Add six more on the cone rim.
        for (int index = 0; index < 6; index++)
        {
            var pulse = shot;
            pulse.Id = flight.NextId();
            pulse.Direction = RangedFormulas.Deviate(shot.Direction, 13f, index / 6f);
            flight.Add(pulse);
        }
    }

    private static bool IsBolterTracer(in Projectile p) => IsBolterMesh(p.Mesh);

    private static bool IsBolterMesh(string mesh) =>
        string.Equals(Path.GetFileName(mesh), Path.GetFileName(RifleItems.BolterTracerMesh),
            StringComparison.OrdinalIgnoreCase);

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
