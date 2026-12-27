using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Meitou.Data.Ui;
using Meitou.Game;
using Meitou.Game.Rendering.Ui;
using Meitou.Modding;
using Meitou.Simulation;

namespace TAMA;

internal static class AmmoHud
{
    private sealed class Readout
    {
        public WeaponEntry? Weapon;
        public int Reserve;
        public bool Reloading;
        public float ReloadProgress;
    }

    // Tie the counts to the published frame. The renderer never reads the simulation's live inventory.
    private static readonly ConditionalWeakTable<CharacterSnapshot, Readout> Readouts = new();
    private static string modFolder = "";

    // These native renderer types were added after the 0.27 reference package.
    private sealed class NativeHud(Type composer, Type host, Type dock, Type canvas, Type renderer, Type textures, object options, string modId)
    {
        internal readonly object Options = options;
        internal readonly string ModId = modId;
        internal readonly MethodInfo RegisterDock = AccessTools.Method(host, "RegisterDock");
        internal readonly FieldInfo Canvas = AccessTools.Field(composer, "_canvas");
        internal readonly PropertyInfo Host = AccessTools.Property(composer, "ModHost");
        internal readonly PropertyInfo Docks = AccessTools.Property(host, "Docks");
        internal readonly PropertyInfo FullId = AccessTools.Property(dock, "FullId");
        internal readonly PropertyInfo Bounds = AccessTools.Property(dock, "LastBounds");
        internal readonly MethodInfo Renderer = AccessTools.PropertyGetter(canvas, "Renderer");
        internal readonly MethodInfo Text = AccessTools.Method(renderer, "DrawText");
        internal readonly MethodInfo Image = AccessTools.Method(renderer, "RotatedTexture");
        internal readonly PropertyInfo Textures = AccessTools.Property(typeof(PlayerInterface), "UiTextures");
        internal readonly MethodInfo Sample = AccessTools.Method(textures, "TryGetTextureSampled");
    }

    private const string DockId = "weapon-ammo";
    private const float Width = 256f;
    private const float Height = 74f;
    private static NativeHud? native;
    private static object? currentComposer, registeredDock, renderer;
    private static PlayerInterface? currentPlayer;

    internal static void Install(ModContext context)
    {
        var game = typeof(PlayerInterface).Assembly;
        if (game.GetType("Meitou.Game.Ui.Hud.HudComposer") is not { } composer) return;
        var hostProperty = AccessTools.Property(composer, "ModHost");
        var host = hostProperty?.PropertyType;
        var registerDock = host is null ? null : AccessTools.Method(host, "RegisterDock");
        var docksProperty = host is null ? null : AccessTools.Property(host, "Docks");
        var parameters = registerDock?.GetParameters();
        var optionsType = parameters is { Length: > 2 } ? parameters[2].ParameterType : null;
        var anchorProperty = optionsType?.GetProperty("Anchor");
        var canvasField = AccessTools.Field(composer, "_canvas");
        var rendererProperty = canvasField is null ? null : AccessTools.Property(canvasField.FieldType, "Renderer");
        var texturesProperty = AccessTools.Property(typeof(PlayerInterface), "UiTextures");
        if (registerDock is null || docksProperty is null || optionsType is null || anchorProperty is null ||
            canvasField is null || rendererProperty is null || texturesProperty is null)
        {
            Console.Error.WriteLine("TAMA: HUD types changed; ammo readout disabled.");
            return;
        }
        try
        {
            var anchor = Enum.Parse(anchorProperty.PropertyType, "BottomRight");
            var options = Activator.CreateInstance(optionsType, "Weapon ammo", Width, Height, anchor, -16f, -270f, false);
            if (options is null) return;
            var dock = docksProperty.PropertyType.GetGenericArguments()[0];
            native = new NativeHud(composer, host!, dock, canvasField.FieldType, rendererProperty.PropertyType,
                texturesProperty.PropertyType, options, context.Id);
            modFolder = context.Folder;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"TAMA: HUD options changed; ammo readout disabled: {error.Message}");
            return;
        }

        SafePatch.Apply(context.Harmony, AccessTools.Method(typeof(World), "FillIdentity"),
            postfix: new HarmonyMethod(typeof(AmmoHud), nameof(Publish)));
        SafePatch.Apply(context.Harmony, AccessTools.Method(composer, "DrawHudLayer"),
            prefix: new HarmonyMethod(typeof(AmmoHud), nameof(BeginHud)));
    }

    private static void BeginHud(object __instance, PlayerInterface player)
    {
        var hud = native!;
        currentPlayer = player;
        if (ReferenceEquals(__instance, currentComposer) && registeredDock != null) return;
        currentComposer = __instance;
        // Creating the UI painter can replace the host that received startup registrations.
        // Register on the host that will actually draw this frame and populate the layout editor.
        var host = hud.Host.GetValue(__instance)!;
        var docks = (System.Collections.IEnumerable)hud.Docks.GetValue(host)!;
        string fullId = $"{hud.ModId}:{DockId}";
        object? FindDock() => docks.Cast<object>().FirstOrDefault(d => fullId.Equals(hud.FullId.GetValue(d)));
        registeredDock = FindDock();
        if (registeredDock == null)
        {
            Action<MeitouHudContext, IMeitouCanvas, UiRect> draw = Draw;
            hud.RegisterDock.Invoke(host, [hud.ModId, DockId, hud.Options, draw]);
            registeredDock = FindDock() ?? throw new InvalidOperationException($"HUD host did not register {fullId}.");
        }
        renderer = hud.Renderer.Invoke(hud.Canvas.GetValue(__instance), null);
    }

    // Newer Meitou builds append optional parameters to these native calls; fill defaults so the mod keeps working on them.
    private static object? InvokeOptional(MethodInfo method, object? target, params object?[] args)
    {
        var parameters = method.GetParameters();
        if (args.Length >= parameters.Length) return method.Invoke(target, args);
        var full = new object?[parameters.Length];
        Array.Copy(args, full, args.Length);
        for (int i = args.Length; i < full.Length; i++)
        {
            var value = parameters[i].DefaultValue;
            full[i] = value is DBNull or Missing
                ? (parameters[i].ParameterType.IsValueType ? Activator.CreateInstance(parameters[i].ParameterType) : null)
                : value;
        }
        return method.Invoke(target, full);
    }

    private static void Publish(World __instance, CharacterSnapshot s, int i)
    {
        var cold = __instance.Characters.Cold(i);
        var weapon = ItemCatalog.Weapon(cold?.Fighter?.Crossbow?.Data.StringId);
        if (weapon == null || cold?.IsPlayer != true)
        {
            Readouts.Remove(s);
            return;
        }
        var view = Readouts.GetOrCreateValue(s);
        view.Weapon = weapon;
        view.Reserve = 0;
        view.Reloading = ManualReload.IsReloading(cold);
        view.ReloadProgress = ManualReload.ProgressOf(cold) ?? 0f;
        if (__instance.SystemOf<Meitou.Simulation.Combat.CombatSystem>() is { } combat)
        {
            var id = __instance.Characters.IdOf(i);
            if (!view.Reloading && combat.RangedPoseOf(id, __instance.Tick, __instance.TickSeconds) is { Pose: Meitou.Simulation.Combat.RangedPose.Reload } pose)
            {
                view.Reloading = true;
                view.ReloadProgress = pose.Progress;
            }
        }
        if (cold.Inventory == null) return;
        int Shots(string id)
        {
            int charges = 0;
            foreach (var item in cold.Inventory.Searched(false))
                if (item.Record == id)
                    charges += (int)item.Charges + (item.Quantity - 1) * Math.Max(1, (int)item.MaxCharges);
            return charges / weapon.ChargesPerShot;
        }
        view.Reserve = Shots(weapon.Ammo);
        if (weapon.AlternateAmmo != null)
            foreach (var id in weapon.AlternateAmmo) view.Reserve += Shots(id);
    }

    private static void Draw(MeitouHudContext frame, IMeitouCanvas canvas, UiRect bounds)
    {
        var hud = native!;
        if (registeredDock == null || currentPlayer is not { } player) return;
        var card = bounds.Width > 0f && bounds.Height > 0f ? bounds : (UiRect)hud.Bounds.GetValue(registeredDock)!;
        float scale = card.Width / Width;
        void Text(string label, float x, float y, float size) =>
            InvokeOptional(hud.Text, renderer, label, card.X + x * scale, card.Y + y * scale, size * scale, Vector4.One, 0f, false);
        if (player.Selected().FirstOrDefault() is not { } lead || !Readouts.TryGetValue(lead, out var view)
            || view.Weapon is not { } weapon)
        {
            Text("No ranged weapon selected", 10, 24, 14);
            return;
        }
        Text(weapon.Name, 10, 6, 15);
        bool canReload = !view.Reloading && view.Reserve > 0 && lead.CrossbowShots < weapon.MagazineCapacity;
        string reloadTooltip = view.Reloading ? "Reloading..."
            : lead.CrossbowShots >= weapon.MagazineCapacity ? "Magazine full"
            : view.Reserve <= 0 ? "No reserve ammo"
            : "Reload";
        var reloadButton = new UiRect(card.X + 8 * scale, card.Y + 30 * scale, 30 * scale, 30 * scale);
        if (canvas.Button("manual-reload", reloadButton, "R", selected: view.Reloading, disabled: !canReload, tooltip: reloadTooltip)
            && canReload)
        {
            frame.Enqueue(new ManualReloadCommand(lead.Id) { Tick = frame.Snapshot.Tick });
        }
        Text($"{lead.CrossbowShots} / {view.Reserve}", 135, 35, 20);

        var textures = hud.Textures.GetValue(player);
        if (textures == null) return;
        var key = UiPainter.IconTexture(Path.Combine(modFolder, weapon.Icon));
        if (hud.Sample.Invoke(textures, [key]) is not ITuple sample) return;
        int width = (int)sample[1]!, height = (int)sample[2]!;
        float fit = Math.Min(80f / width, 39f / height);
        var icon = new UiRect(card.X + (86 - width * fit / 2) * scale, card.Y + (48 - height * fit / 2) * scale,
            width * fit * scale, height * fit * scale);
        InvokeOptional(hud.Image, renderer, sample[0], icon, new Vector4(0, 0, 1, 1), 0f, Vector4.One, false);
    }
}
