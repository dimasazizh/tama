using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Meitou.Data.Gameplay;
using Meitou.Game;
using Meitou.Game.Host;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;

namespace TAMA;

internal sealed class CombatMovement : ITickSystem, IStateHashed
{
    private const double DoubleClickSeconds = 0.35;
    private const float DoubleClickRadius = 12f;
    private static readonly ConditionalWeakTable<PlayerInterface, MoveGesture> Gestures = new();
    // OrderGiver can clone the move while filtering recipients. A shared empty Points map survives that copy.
    private static readonly IReadOnlyDictionary<CharacterId, Vector3> CombatOrderMarker =
        new Dictionary<CharacterId, Vector3>();
    private static readonly IReadOnlyDictionary<CharacterId, Vector3> RetreatOrderMarker =
        new Dictionary<CharacterId, Vector3>();

    private readonly Dictionary<CharacterId, Reposition> moves = new();
    private readonly Dictionary<MoveOrder, MoveOrder?> ordinaryMoves = new(ReferenceEqualityComparer.Instance);
    private readonly List<CharacterId> ended = new();
    private readonly HashSet<CharacterId> retreats = new();

    internal static bool IsRetreating(World world, CharacterId id) =>
        world.SystemOf<CombatMovement>()?.retreats.Contains(id) == true;

    private sealed class MoveGesture
    {
        public World? World;
        public long ClickAt;
        public Vector2 Pixel;
        public IReadOnlyList<CharacterId> Selection = [];
        public bool KeepCombat;
    }

    private sealed class Reposition(CharacterId target, Vector3 point)
    {
        public CharacterId Target { get; set; } = target;
        public Vector3 Point { get; } = point;
        public bool Started { get; set; }
        public int PathRetries { get; set; }
        public Vector2 LastRequestPosition { get; set; }
    }

    public static void Install(ModContext context)
    {
        context.AddSystem("combat-movement", _ => new CombatMovement(), SystemAnchor.Before(StandardParts.Pursuit));
        var harmony = context.Harmony;
        SafePatch.Apply(harmony, AccessTools.Method(typeof(MovementSystem), "Drive"),
            prefix: new HarmonyMethod(typeof(CombatMovement), nameof(CapAttackJog)));
        SafePatch.Apply(harmony, AccessTools.Method(typeof(PlayerInterface), nameof(PlayerInterface.Move)),
            prefix: new HarmonyMethod(typeof(CombatMovement), nameof(MarkPlayerMove)));
        SafePatch.Apply(harmony, AccessTools.Method(typeof(MovementSystem), "GiveMove", [typeof(World), typeof(MoveOrder)]),
            prefix: new HarmonyMethod(typeof(CombatMovement), nameof(KeepAttackOrders)));
        SafePatch.Apply(harmony, AccessTools.Method(typeof(CombatSystem), nameof(CombatSystem.Inputs)),
            prefix: new HarmonyMethod(typeof(CombatMovement), nameof(KeepCombatOnReposition)));
        SafePatch.Apply(harmony, AccessTools.Method(typeof(PursuitSystem), "Pursue"),
            prefix: new HarmonyMethod(typeof(CombatMovement), nameof(KeepRepositionPath)));
        SafePatch.Apply(harmony, AccessTools.Method(typeof(MovementSystem), "FaceOf"),
            postfix: new HarmonyMethod(typeof(CombatMovement), nameof(FaceWhileRunning)));
        SafePatch.Apply(harmony, AccessTools.Method(typeof(AnimationSystem), "PickGait"),
            postfix: new HarmonyMethod(typeof(CombatMovement), nameof(UseRifleTravelGait)));
    }

    private static void CapAttackJog(ref CharacterHot n, CharacterCold cold, ref MovementSystem.StepState s)
    {
        if (cold.InCombat && BolterCarryAnimation.IsAttackingWithRifle(cold, n))
            s.Desired = MathF.Min(s.Desired, n.WalkSpeed * 1.35f);
    }

    private static void UseRifleTravelGait(AnimationSystem __instance, CharacterCold cold, in AnimationStance stance,
        int technique, float speed, List<(int Index, float Weight)> lower, List<(int Index, float Weight)> upper,
        ref int legs, ref float legsShare)
    {
        BolterCarryAnimation.ClearDefaultArmSwing(__instance.Library, cold, technique, lower, upper);
        if (BolterCarryAnimation.CombatClip(cold) is { } clip &&
            __instance.Library.IndexOf(clip) is var gait && gait >= 0 &&
            (__instance.Rigs is null || __instance.Rigs.Plays(cold.Appearance!, clip)))
        {
            // SideStep appends its strafe clip after the base leg layers.
            if (legsShare < 1f && legs < lower.Count && lower[legs].Index == __instance.Library.Strafe(in stance))
                lower.RemoveAt(legs);
            legsShare = 1f;
            lower.RemoveRange(0, legs);
            lower.Insert(0, (gait, legsShare));
            legs = 1;
            return;
        }

        // During a retreat the host can still report combat stance and omit the travel torso layer.
        if (stance.Combat && MathF.Abs(speed) >= AnimationSystem.MovingSpeed &&
            BolterCarryAnimation.IsPistolCarry(__instance.Library, technique))
        {
            var travel = stance with { Combat = false, Right = HandHold.Empty };
            __instance.Library.Movement(AnimationArea.Upper, MathF.Abs(speed), travel, upper);
            lower.AddRange(upper);
        }

        if (!stance.Combat || !cold.RangedCombatMode || cold.Fighter?.Crossbow is null ||
            legsShare <= 0f || MathF.Abs(speed) < AnimationSystem.MovingSpeed) return;

        // Use the travel gait during rifle movement. Keep the existing strafe and upper-body layers.
        upper.Clear(); // PickGait already copied any upper clips to the combined list.
        var walking = stance with { Combat = false, Right = HandHold.Empty };
        __instance.Library.Movement(AnimationArea.Lower, MathF.Abs(speed), walking, upper);
        if (upper.Count == 0) return;

        for (int k = 0; k < upper.Count; k++)
            upper[k] = (upper[k].Index, upper[k].Weight * legsShare);
        lower.RemoveRange(0, legs);
        lower.InsertRange(0, upper);
        legs = upper.Count;
    }

    // Release 0.27 exposes Session as a field. Nightlies expose the active client session via a getter.
    private static readonly System.Reflection.PropertyInfo? SessionProperty = AccessTools.Property(typeof(PlayerInterface), "Session");
    private static readonly System.Reflection.FieldInfo? SessionField = SessionProperty == null
        ? AccessTools.Field(typeof(PlayerInterface), "Session") : null;

    private static bool MarkPlayerMove(PlayerInterface __instance, Vector3 target, bool queued)
    {
        var activeSession = SessionProperty?.GetValue(__instance) ?? SessionField?.GetValue(__instance);
        if (activeSession is not WorldSession session) return true;
        var world = session.World;
        var gesture = Gestures.GetValue(__instance, _ => new MoveGesture());
        if (queued || world.Player.InstantMove)
        {
            gesture.ClickAt = 0;
            gesture.KeepCombat = false;
            return true;
        }

        if (!__instance.Steering || gesture.World != world)
        {
            long now = Stopwatch.GetTimestamp();
            var selection = __instance.SelectedIds();
            bool doubleClick = gesture.World == world && gesture.ClickAt != 0 &&
                Stopwatch.GetElapsedTime(gesture.ClickAt, now).TotalSeconds <= DoubleClickSeconds &&
                Vector2.DistanceSquared(gesture.Pixel, __instance.Mouse) <= DoubleClickRadius * DoubleClickRadius &&
                gesture.Selection.SequenceEqual(selection);
            gesture.World = world;
            gesture.ClickAt = doubleClick ? 0 : now;
            gesture.Pixel = __instance.Mouse;
            gesture.Selection = selection;
            gesture.KeepCombat = !doubleClick;
        }

        // Held-right steering reissues Move each tick. Those updates inherit the click's mode.
        __instance.Say(new MoveOrder([], target)
        {
            Tick = world.Tick,
            Points = gesture.KeepCombat ? CombatOrderMarker : RetreatOrderMarker
        });
        return false;
    }

    private static bool KeepAttackOrders(World world, ref MoveOrder order)
    {
        if (order.Queued || world.SystemOf<CombatMovement>() is not { } movement) return true;

        var table = world.Characters;
        var selection = order.Characters.Count > 0 ? order.Characters : world.Player.Selection.ToArray();
        var combat = world.SystemOf<CombatSystem>();
        if (!ReferenceEquals(order.Points, CombatOrderMarker) || combat is null)
        {
            bool retreat = ReferenceEquals(order.Points, RetreatOrderMarker);
            foreach (var id in selection)
            {
                if (retreat && table.TryResolveNext(id, out int slot) &&
                    table.Cold(slot) is { IsPlayer: true } cold &&
                    BolterCarryAnimation.HasModRifle(cold))
                    movement.retreats.Add(id);
                else
                    movement.retreats.Remove(id);
                movement.Cancel(world, id);
            }
            return true;
        }

        var fighters = new List<CharacterId>();
        var targets = new List<CharacterId>();
        var slots = new List<int>();
        var ordinary = new List<CharacterId>();
        foreach (var id in selection)
        {
            movement.retreats.Remove(id);
            var state = combat.StateOf(id);
            var enemy = new CharacterId(state.TargetSlot, state.TargetGeneration);
            if (CanReposition(table, id, enemy, out int slot))
            {
                fighters.Add(id);
                targets.Add(enemy);
                slots.Add(slot);
            }
            else
            {
                movement.Cancel(world, id);
                ordinary.Add(id);
            }
        }

        if (fighters.Count == 0) return true;
        var points = MovementSystem.MovePoints(world, slots, order.Target);
        for (int i = 0; i < fighters.Count; i++)
        {
            var id = fighters[i];
            if (!movement.moves.TryGetValue(id, out var current) || current.Point != points[i])
                movement.moves[id] = new Reposition(targets[i], points[i]);
            else
                current.Target = targets[i];
        }

        var forwarded = ordinary.Count == 0 ? null : order with { Characters = ordinary };
        movement.ordinaryMoves[order] = forwarded;
        if (forwarded is null) return false;
        order = forwarded;
        return true;
    }

    private static void KeepCombatOnReposition(World world, ref IReadOnlyList<SimCommand> commands)
    {
        if (world.SystemOf<CombatMovement>() is not { } movement || movement.ordinaryMoves.Count == 0) return;

        // CombatSystem normally disengages everyone named by a move, even when MovementSystem skipped it.
        var filtered = new List<SimCommand>(commands.Count);
        foreach (var command in commands)
        {
            if (command is not MoveOrder move || !movement.ordinaryMoves.TryGetValue(move, out var forwarded))
                filtered.Add(command);
            else if (forwarded is not null)
                filtered.Add(forwarded);
        }
        movement.ordinaryMoves.Clear();
        commands = filtered;
    }

    public void Schedule(World world)
    {
        var table = world.Characters;
        if (retreats.Count > 0)
            retreats.RemoveWhere(id => !table.TryResolveNext(id, out int slot) ||
                table.Next[slot].Task != (byte)CharacterTask.GoTo);
        if (moves.Count == 0 || world.SystemOf<CombatSystem>() is not { } combat) return;
        ended.Clear();
        foreach (var (id, move) in moves)
        {
            if (!table.TryResolveNext(id, out int slot) || table.Cold(slot) is not { } cold)
            {
                ended.Add(id);
                continue;
            }

            var state = combat.StateOf(id);
            var currentTarget = new CharacterId(state.TargetSlot, state.TargetGeneration);
            if (ValidTarget(table, currentTarget)) move.Target = currentTarget;

            ref var next = ref table.Next[slot];
            var destination = new Vector2(move.Point.X, move.Point.Z);
            var position = new Vector2(next.Position.X, next.Position.Z);
            bool noPath = (next.Flags & (ushort)MoveFlags.AnyPath) == 0;
            bool atDestination =
                Vector2.DistanceSquared(position, destination) <= MovementSystem.FinalArrive * MovementSystem.FinalArrive &&
                MathF.Abs(next.Position.Y - move.Point.Y) <= MovementSystem.ArriveRadius;
            if (move.Started && noPath && atDestination)
            {
                ended.Add(id);
                continue;
            }

            if (!CanReposition(table, slot, cold, move.Target))
            {
                // A shot can down the opponent, a new opponent can take over, or the
                // character can leave the attack task before it reaches the point. Keep
                // the player's move order by handing the remaining walk to the native move.
                if (CanTakeMove(cold))
                    FinishAsMove(world, slot, move.Point);
                ended.Add(id);
                continue;
            }
            // Combat can clear or replace a path between shots. Keep an outstanding
            // request for our destination, even if the previous search failed.
            bool replaced = next.Goal != destination;
            bool retry = move.Started && noPath && !replaced;
            if (retry && next.TaskTime > 0)
                next.TaskTime -= world.StepSeconds(slot);

            if (!move.Started || replaced || retry && next.TaskTime <= 0)
            {
                if (move.Started)
                {
                    if (Vector2.DistanceSquared(position, move.LastRequestPosition) >=
                        MovementSystem.FinalArrive * MovementSystem.FinalArrive)
                        move.PathRetries = 0;
                    else if (move.PathRetries >= 2)
                    {
                        // Let the native move order handle blocked or unreachable goals.
                        // Release the pursuit override even if the order is refused.
                        ended.Add(id);
                        if (CanTakeMove(cold))
                            FinishAsMove(world, slot, move.Point);
                        continue;
                    }
                    else
                        move.PathRetries++;
                }
                DropPath(ref next, cold);
                MovementSystem.AimAt(table, slot, move.Point, next.Mode);
                cold.PathFailed = false;
                move.LastRequestPosition = position;
                move.Started = true;
            }

            cold.FaceSlot = move.Target.Slot;
            cold.CombatRunning = BolterCarryAnimation.HasModRifle(cold) &&
                                 BolterCarryAnimation.RifleInHands(cold);
            if (cold.Steer is { } steer) steer.Active = false;
            var facing = table.Previous[move.Target.Slot].Position - next.Position;
            if (facing.X * facing.X + facing.Z * facing.Z > 1e-4f)
                next.Yaw = MathF.Atan2(facing.X, facing.Z);
        }

        foreach (var id in ended) Cancel(world, id);
    }

    private static bool CanReposition(CharacterTable table, CharacterId id, CharacterId target, out int slot) =>
        table.TryResolveNext(id, out slot) && table.Cold(slot) is { } cold && CanReposition(table, slot, cold, target);

    private static bool CanReposition(CharacterTable table, int slot, CharacterCold cold, CharacterId target) =>
        table.Next[slot].Task == (byte)CharacterTask.Attack &&
        cold is { IsPlayer: true, InSomething: HeldState.None,
            Bashing: null, CarriedBy.IsNone: true, Aboard: null, Medical.Incapacitated: false } &&
        cold.InCombat && ValidTarget(table, target);

    private static bool CanTakeMove(CharacterCold cold) =>
        cold is { IsPlayer: true, Medical.Incapacitated: false, CarriedBy.IsNone: true, Aboard: null };

    private static bool ValidTarget(CharacterTable table, CharacterId target) =>
        table.TryResolveNext(target, out int enemy) &&
        table.Cold(enemy) is { Medical.Incapacitated: false, CarriedBy.IsNone: true, IsImprisoned: false };

    private static void FinishAsMove(World world, int slot, Vector3 point)
    {
        world.Characters.Cold(slot)!.FaceSlot = -1;
        world.SystemOf<MovementSystem>()?.GiveMove(world, slot, point, queued: false);
    }

    private void Cancel(World world, CharacterId id)
    {
        if (!moves.Remove(id) ||
            !world.Characters.TryResolveNext(id, out int slot) ||
            world.Characters.Cold(slot) is not { } cold)
        {
            return;
        }

        ref var next = ref world.Characters.Next[slot];
        cold.FaceSlot = -1;
        if (next.Task == (byte)CharacterTask.Attack)
            cold.CombatRunning = false;
    }

    private static void DropPath(ref CharacterHot next, CharacterCold cold)
    {
        next.Flags &= (ushort)~MoveFlags.AnyPath;
        next.PathCursor = 0;
        next.TaskTime = 0;
        cold.PathRequest = 0;
    }

    private static bool KeepRepositionPath(World world, CharacterTable table, int i) =>
        world.SystemOf<CombatMovement>()?.moves.ContainsKey(table.IdOf(i)) != true;

    private static void FaceWhileRunning(ReadOnlySpan<CharacterHot> prev, in CharacterHot n, CharacterCold cold,
        ref Vector2? __result)
    {
        // Combat running normally disables target-facing path movement. For an explicit
        // mod rifle reposition, keep the path direction independent of the aim direction.
        int target = cold.FaceSlot;
        if (__result.HasValue || !cold.CombatRunning || !cold.InCombat ||
            n.Task != (byte)CharacterTask.Attack || !BolterCarryAnimation.HasModRifle(cold) ||
            !BolterCarryAnimation.RifleInHands(cold) || (uint)target >= (uint)prev.Length || !prev[target].Alive)
            return;

        var delta = prev[target].Position - n.Position;
        var facing = new Vector2(delta.X, delta.Z);
        if (facing.LengthSquared() > 1e-4f)
            __result = Vector2.Normalize(facing);
    }

    public void Hash(ref StateHasher hasher)
    {
        foreach (var (id, move) in moves.OrderBy(pair => pair.Key.Slot).ThenBy(pair => pair.Key.Generation))
        {
            hasher.Add(id);
            hasher.Add(move.Target);
            hasher.Add(move.Point);
            hasher.Add(move.Started);
            hasher.Add(move.PathRetries);
            hasher.Add(move.LastRequestPosition.X);
            hasher.Add(move.LastRequestPosition.Y);
        }
    }
}
