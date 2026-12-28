using System.Runtime.CompilerServices;
using HarmonyLib;
using Meitou.Data.Gameplay;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Combat;

namespace TAMA;

internal sealed record ManualReloadCommand(CharacterId Character) : SimCommand;

internal static class ManualReload
{
    private sealed class ReloadState
    {
        public string WeaponId = "";
        public float Time;
        public float Left;
    }

    private static readonly ConditionalWeakTable<CharacterCold, ReloadState> States = new();
    private static readonly Dictionary<CharacterId, ReloadState> Active = new();
    private static readonly List<CharacterId> Finished = new();

    internal static void Install(ModContext context)
    {
        context.AddSystem("tama-manual-reload", _ => new ReloadTicker(), SystemAnchor.AfterPart(StandardParts.Combat));
        SafePatch.Apply(context.Harmony, AccessTools.Method(typeof(CombatSystem), nameof(CombatSystem.Inputs)),
            prefix: new HarmonyMethod(typeof(ManualReload), nameof(HandleCommands)));
        SafePatch.Apply(context.Harmony, AccessTools.Method(typeof(CombatSystem), "Disengage", [typeof(World), typeof(int)]),
            prefix: new HarmonyMethod(typeof(ManualReload), nameof(AdoptOnDisengage)));
    }

    internal static bool IsReloading(CharacterCold cold) => States.TryGetValue(cold, out var state) && state.Left > 0;

    internal static bool IsReloadClip(AnimationDefinition def, CharacterCold cold) =>
        def.Name == AnimationLibrary.RangedReloadRecord ||
        cold.Fighter?.Crossbow is { Data.ReloadAnimId: { Length: > 0 } id } && def.Id == id;

    internal static float? ProgressOf(CharacterCold cold) =>
        States.TryGetValue(cold, out var state) && state.Time > 0 && state.Left > 0
            ? Math.Clamp(1f - state.Left / state.Time, 0f, 1f)
            : null;

    internal static bool HasReserveAmmo(CharacterCold cold, WeaponEntry w, CrossbowInstance bow)
    {
        if (bow.InfiniteAmmo) return true;
        if (cold.Inventory is null) return false;
        int kind = Ammunition.FirstCarried(cold.Inventory, bow.Data);
        if (kind < 0) return false;
        string ammo = bow.Data.Ammo is null ? bow.Data.AmmoId : bow.Data.KindAt(kind)?.StringId ?? bow.Data.AmmoId;
        int charges = 0;
        foreach (var item in cold.Inventory.Searched(false))
        {
            if (item.Record != ammo) continue;
            charges += (int)item.Charges + (item.Quantity - 1) * Math.Max(1, (int)item.MaxCharges);
            if (charges >= w.ChargesPerShot) return true;
        }
        return false;
    }

    private static bool CanReload(CharacterCold cold, out CrossbowInstance bow, out WeaponEntry weapon)
    {
        bow = null!;
        weapon = null!;
        if (cold.Fighter?.Crossbow is not { } equipped ||
            ItemCatalog.Weapon(equipped.Data.StringId) is not { } entry)
            return false;
        if (!cold.CarriedBy.IsNone || cold.WaterState == 3 ||
            cold.Medical is { BothArmsWork: false } or { Incapacitated: true } or { Prone: true })
            return false;
        bow = equipped;
        weapon = entry;
        return true;
    }

    private static void HandleCommands(World world, IReadOnlyList<SimCommand> commands)
    {
        for (int i = 0; i < commands.Count; i++)
        {
            if (commands[i] is ManualReloadCommand command)
                Start(world, command.Character);
        }
    }

    private static void Start(World world, CharacterId id)
    {
        var table = world.Characters;
        if (!table.TryResolveNext(id, out int slot) || table.Cold(slot) is not { } cold) return;
        if (!CanReload(cold, out var bow, out var weapon)) return;
        if (world.SystemOf<CombatSystem>() is not { } combat) return;
        if (slot >= combat._read.Length) return;

        ref var read = ref combat._read[slot];
        ref var write = ref combat._write[slot];
        if (IsReloading(cold) || read.RangedState == (byte)RangedStates.Reloading && read.ReloadLeft > 0) return;
        if (read.Loaded >= weapon.MagazineCapacity || !HasReserveAmmo(cold, weapon, bow)) return;

        float crossbows = StatGetter.Get(cold, StatsEnumerated.Crossbows, unmodified: false);
        float dexterity = StatGetter.Get(cold, StatsEnumerated.Dexterity, unmodified: false);
        float skill = RangedFormulas.SkillBlend(crossbows, dexterity);
        float time = Math.Max(world.TickSeconds, RangedFormulas.ReloadTime(skill, bow.Stats.ReloadMin, bow.Stats.ReloadMax));

        read.ReloadTime = time;
        read.ReloadLeft = time;
        write.ReloadTime = time;
        write.ReloadLeft = time;

        var state = new ReloadState { WeaponId = bow.Data.StringId, Time = time, Left = time };
        States.AddOrUpdate(cold, state);
        Active[id] = state;
    }

    private static void AdoptOnDisengage(CombatSystem __instance, World world, int slot)
    {
        var table = world.Characters;
        if (slot < 0 || slot >= __instance._read.Length || slot >= table.HighWater) return;
        if (table.Cold(slot) is not { } cold || !CanReload(cold, out var bow, out _)) return;

        // Match CombatSystem.Disengage: inputs can arrive between Schedule and the slow-world swap.
        bool between = __instance._scheduledTick == world.Tick && __instance._swappedTick != world.Tick;
        ref readonly var live = ref (between ? ref __instance._write[slot] : ref __instance._read[slot]);
        if (live.RangedState != (byte)RangedStates.Reloading || live.ReloadLeft <= 0 || live.ReloadTime <= 0) return;

        var id = table.IdOf(slot);
        var state = States.TryGetValue(cold, out var existing) ? existing : new ReloadState();
        state.WeaponId = bow.Data.StringId;
        state.Time = live.ReloadTime;
        state.Left = live.ReloadLeft;
        States.AddOrUpdate(cold, state);
        Active[id] = state;
    }

    private static void Cancel(CharacterId id, CharacterCold cold, CombatSystem? combat, int slot)
    {
        Active.Remove(id);
        States.Remove(cold);
        if (combat is not null && slot >= 0 && slot < combat._write.Length)
        {
            combat._write[slot].ReloadLeft = 0;
            combat._write[slot].ReloadTime = 0;
            combat._read[slot].ReloadLeft = 0;
            combat._read[slot].ReloadTime = 0;
        }
    }

    private sealed class ReloadTicker : ITickSystem, IWorldReady
    {
        public void Ready(World world, bool fromSave)
        {
            Active.Clear();
        }

        public void Schedule(World world)
        {
            if (Active.Count == 0 || world.SystemOf<CombatSystem>() is not { } combat) return;
            var table = world.Characters;
            Finished.Clear();

            foreach (var (id, state) in Active)
            {
                if (!table.TryResolveNext(id, out int slot) || table.Cold(slot) is not { } cold)
                {
                    Finished.Add(id);
                    continue;
                }
                if (!CanReload(cold, out var bow, out var weapon) || bow.Data.StringId != state.WeaponId)
                {
                    Cancel(id, cold, combat, slot);
                    continue;
                }
                if (slot >= combat._write.Length)
                {
                    Finished.Add(id);
                    continue;
                }

                ref var slotState = ref combat._write[slot];
                // While CombatSystem.Reload is actively running in combat, let it own the countdown.
                bool nativeTicking = slotState.Ranged && cold.InCombat && slotState.Loaded <= 0 &&
                    slotState.RangedState == (byte)RangedStates.Reloading;
                if (nativeTicking)
                {
                    state.Time = slotState.ReloadTime;
                    state.Left = slotState.ReloadLeft;
                    if (slotState.ReloadLeft <= 0)
                        Finished.Add(id);
                    continue;
                }

                // CombatSystem.Reload finished (or cleared the reload) this tick and already applied its shot load.
                if (state.Left > 0f && slotState.ReloadLeft <= 0f)
                {
                    Finished.Add(id);
                    continue;
                }

                float dt = world.StepSeconds(slot);
                state.Left -= dt;
                slotState.ReloadTime = state.Time;
                slotState.ReloadLeft = Math.Max(0f, state.Left);

                if (state.Left > 0f) continue;

                slotState.ReloadLeft = 0f;
                slotState.ReloadTime = 0f;
                if (slotState.RangedState == (byte)RangedStates.Reloading)
                    slotState.RangedState = (byte)RangedStates.Aiming;
                slotState.Steady = RangedFormulas.SteadyAim;
                if (bow.Data.Ammo is not null)
                {
                    int kind = Ammunition.FirstCarried(cold.Inventory, bow.Data);
                    slotState.LoadedKind = bow.Data.KindAt(Math.Max(kind, 0));
                }
                else
                {
                    slotState.LoadedKind = null;
                }
                if (bow.InfiniteAmmo)
                {
                    slotState.Loaded = weapon.MagazineCapacity;
                    cold.CrossbowShots = slotState.Loaded;
                }
                else
                {
                    CatalogAmmunition.LoadIntoSlot(world, slot, cold, ref slotState, bow, weapon);
                }
                Finished.Add(id);
            }

            for (int i = 0; i < Finished.Count; i++)
            {
                var id = Finished[i];
                Active.Remove(id);
                if (table.TryResolveNext(id, out int slot) && table.Cold(slot) is { } cold)
                    States.Remove(cold);
            }
        }
    }
}
