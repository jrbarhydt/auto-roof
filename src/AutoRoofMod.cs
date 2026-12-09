using Kiln;

namespace AutoRoof;

/// <summary>
/// Builds a whole roof over a building at once.
///
/// In the player's game, in build mode with any roof piece in the Construction Hammer (roof mode):
///   Shift+R: a roof over the walls you aim at, in the roof material picked in the game's own picker.
///   Ctrl+R: the style (gable, hip, shed). Ctrl+P: the pitch (45°, low, steep).
///   Ctrl+Z: take back your last roof and get its blocks back.
/// Eaves and overhang are the mod's settings (<see cref="Settings"/>). Hints for the keys sit beside the game's own.
/// Commands: /roof [style] [pitch] [out] [down] [overhang], /roofundo; for tests (admin) /roofprobe and /rooftest.
/// Commands run on the server, but only the player's game knows where they aim: the server asks it (<see cref="AimRequest"/>).
/// </summary>
public sealed class AutoRoofMod : Mod
{
    private const string ChannelName = "auto-roof:main";
    private const ulong ModeEverySteps = 6;   // about four times a second
    private static readonly TimeSpan AimWait = TimeSpan.FromSeconds(5);

    private NetChannel? _channel;
    private Probe? _probe;
    private RoofTest? _test;
    private Roofer? _roofer;
    private BuildSelection? _selection;
    private History? _history;
    private Materials? _materials;

    // On the server (tick thread): what each player was asked to aim for, and when; what each player's game was last told.
    private readonly Dictionary<EntityId, (AimPurpose Purpose, DateTime Asked, RoofShape Shape)> _asked = [];
    private readonly Dictionary<EntityId, RoofMode> _told = [];

    // In the player's game. Written on the main thread, read on the render thread: one reference, swapped whole.
    private volatile RoofMode? _mode;
    private ModConfig<Settings>? _settings;
    private KeyBinding? _roofKey, _styleKey, _pitchKey, _undoKey;

    public override void OnLoad()
    {
        var materials = _materials = new Materials(Log);
        _history = new History(Log);
        _selection = new BuildSelection(materials, Log);
        _probe = new Probe(materials, Log);
        _test = new RoofTest(materials, _history, Log);
        _roofer = new Roofer(materials, _selection, _history, Log);

        // Raise the version when a message changes.
        _channel = Network.Channel(ChannelName, "3")
            .Register<AimRequest>((m, _) => SendAim(m.Purpose), NetDirection.ToClient)
            .Register<Aim>((m, ctx) => Context.Scheduler.Post(() => OnAim(ctx.Player, m)), NetDirection.ToServer)
            .Register<RoofRequest>((m, ctx) => Context.Scheduler.Post(() => _ = BuildByKey(ctx.Player, m)), NetDirection.ToServer)
            .Register<UndoRequest>((m, ctx) => Context.Scheduler.Post(() => _ = UndoByKey(ctx.Player)), NetDirection.ToServer)
            .Register<RoofMode>((m, _) => _mode = m, NetDirection.ToClient)
            .Register<Notice>((m, _) => Hud.Toast(m.Text, (ToastKind)m.Kind), NetDirection.ToClient);

        Commands.Register("roof", AskRoof, CommandPermission.Everyone,
            usage: "[gable|hip|shed] [45|low|steep] [out 0-4] [down 0-8] [overhang 0-4]",
            description: "builds a roof over the walls you aim at, in the roof material picked in build mode");
        Commands.Register("roofundo", ctx =>
        {
            if (!ctx.Source.IsPlayer) { ctx.Fail("Run it in the game."); return; }
            _ = Undo(ctx.Source.Player, toast: false);
        }, CommandPermission.Everyone, usage: "", description: "takes back your last roof and gives its blocks back");
        Commands.Register("roofprobe", ctx => AskAim(ctx, AimPurpose.Probe, default), CommandPermission.Admin,
            usage: "", description: "logs the cells of the roof piece you aim at");
        Commands.Register("rooftest", ctx => AskAim(ctx, AimPurpose.Test, default), CommandPermission.Admin,
            usage: "", description: "builds sample roof slopes on the ground you aim at, in your base");

        Context.Tick.Post += (in TickInfo tick) =>
        {
            if (tick.Step % ModeEverySteps == 0) TellModes();
        };

        if (Ui.Available)
        {
            _settings = Config.Register<Settings>(ConfigKind.Client);
            _roofKey = KeyBindings.Register("auto-roof.build", "Shift+R", BuildRoof, "Build a roof over the walls you aim at");
            _styleKey = KeyBindings.Register("auto-roof.style", "Ctrl+R", NextStyle, "Switch the roof style: gable, hip, shed");
            _pitchKey = KeyBindings.Register("auto-roof.pitch", "Ctrl+P", NextPitch, "Switch the roof pitch: 45°, low, steep");
            _undoKey = KeyBindings.Register("auto-roof.undo", "Ctrl+Z", UndoRoof, "Take back your last roof");
            // Build mode is a game screen of its own, where Kiln holds back letter keys unless asked. UpdateKeys switches
            // the keys on only in roof mode, so they never take a key from chat or the rest of the game.
            foreach (var key in Keys)
            {
                key.OnGameScreens = true;
                key.Enabled = false;
            }
            Events.On<RenderFrameEvent>(DrawHints);
        }
        Log.Info("loaded");
    }

    [Subscribe]
    private void OnLeft(PlayerLeftEvent e)
    {
        _asked.Remove(e.Player.Entity);
        _told.Remove(e.Player.Entity);
        _history?.Forget(e.Player.Entity);
        _selection?.Forget(e.Player.Entity);
    }

    // ---- On the server ----

    /// <summary>
    /// The hammer's own place and remove, as Kiln reports them, with Kiln's facts about the block there: to find out
    /// why roof cells this mod wrote can't be removed with the hammer after a restart.
    /// </summary>
    [Subscribe]
    private void OnBuild(BuildEvent e)
    {
        if (e.TerraformType != 0) return;
        var item = e.ItemId == 0 ? "none" : Items.Get(new ItemId(e.ItemId))?.Name ?? $"{e.ItemId:x8}";
        var block = Build.Available ? Probe.Describe(Build.BlockAt(e.Position), _materials!) : "unreadable";
        Log.Info($"player {e.Player.Value}: hammer {e.Kind} {(e.IsRemoval ? "(removal) " : "")}{item} at {e.Position}: {e.Outcome}" +
                 $"{(e.DeniedByZone != 0 ? $", zone {e.ZoneName}" : "")}; block there now {block}");
    }

    /// <summary>Tells each player's game whether it's in roof mode, when that changes, so the keys and hints follow.</summary>
    private void TellModes()
    {
        foreach (var player in Players.All)
        {
            var now = _selection!.Read(player.Entity);
            // Undo Roof is greyed while another mod's change is the newest: Ctrl+Z would take that back first.
            var undos = _history!.NewestOther(player.Entity) is null ? _history.Count(player.Entity) : 0;
            var message = new RoofMode(now.RoofShape, now.Material == 0 ? "" : _materials!.NameOf(now.Material), (byte)Math.Min(255, undos));
            if (_told.TryGetValue(player.Entity, out var had) && had == message) continue;
            if (_channel!.SendTo(player.Entity, message)) _told[player.Entity] = message;
        }
    }

    /// <summary>/roof [style] [pitch] [out] [down] [overhang]: the defaults for what's left out.</summary>
    private void AskRoof(CommandContext ctx)
    {
        var shape = RoofShape.Default;
        var style = ctx.ArgOrDefault(0, "gable")!.ToLowerInvariant();
        shape = shape with
        {
            Style = style switch
            {
                "hip" => RoofStyle.Hip,
                "shed" => RoofStyle.Shed,
                "gable" => RoofStyle.Gable,
                _ => throw ctx.Usage($"'{style}' isn't a style: gable, hip or shed"),
            },
        };
        var pitch = ctx.ArgOrDefault(1, "45")!.ToLowerInvariant();
        shape = shape with
        {
            Pitch = pitch switch
            {
                "low" or "27" => RoofPitch.Low,
                "steep" or "63" => RoofPitch.Steep,
                "45" => RoofPitch.Normal,
                _ => throw ctx.Usage($"'{pitch}' isn't a pitch: 45, low or steep"),
            },
        };
        var @out = ctx.Count > 2 ? ctx.Int(2) : shape.Out;
        var down = ctx.Count > 3 ? ctx.Int(3) : RoofShape.StraightDown(shape.Pitch, @out);
        var overhang = ctx.Count > 4 ? ctx.Int(4) : shape.Overhang;
        AskAim(ctx, AimPurpose.Roof, (shape with { Out = @out, Down = down, Overhang = overhang }).Clamped());
    }

    private void AskAim(CommandContext ctx, AimPurpose purpose, RoofShape shape)
    {
        if (!ctx.Source.IsPlayer) { ctx.Fail("Run it in the game, aiming at a wall, a roof piece or the ground."); return; }
        var player = ctx.Source.Player;
        _asked[player] = (purpose, DateTime.UtcNow, shape);
        if (!_channel!.SendTo(player, new AimRequest(purpose)))
        {
            _asked.Remove(player);
            ctx.Fail("Your game doesn't have Auto Roof.");
            return;
        }
        Log.Info($"player {player.Value}: /{ctx.Label} {ctx.ArgText}, asked their game for its aim");
    }

    private void OnAim(EntityId player, Aim aim)
    {
        // Only an answer to a question we asked, and not a stale one.
        if (!_asked.Remove(player, out var asked) || asked.Purpose != aim.Purpose || DateTime.UtcNow - asked.Asked > AimWait)
        {
            Log.Info($"player {player.Value}: aim for {aim.Purpose} that wasn't asked for, ignored");
            return;
        }
        switch (aim.Purpose)
        {
            case AimPurpose.Probe: _ = _probe!.Run(player, aim); break;
            case AimPurpose.Test: _ = _test!.Run(player, aim); break;
            case AimPurpose.Roof: _ = BuildByCommand(player, aim, asked.Shape); break;
        }
    }

    private async Task BuildByCommand(EntityId player, Aim aim, RoofShape shape)
    {
        var (text, _) = await _roofer!.Run(player, aim, shape);
        Log.Info($"player {player.Value}: told \"{text}\"");
        Chat.Tell(player, text);
    }

    private async Task BuildByKey(EntityId player, RoofRequest request)
    {
        // The keys are for build mode with a roof piece in the hammer; the server checks, whatever the player's game says.
        if (!_selection!.Read(player).RoofShape)
        {
            Tell(player, "Pick a roof piece in the Construction Hammer first.", ToastKind.Warning);
            return;
        }
        var (text, built) = await _roofer!.Run(player, request.Aim, request.Shape);
        Tell(player, text, built ? ToastKind.Success : ToastKind.Warning);
    }

    /// <summary>Ctrl+Z, which other mods may share: only when the player's newest building change is a roof.</summary>
    private async Task UndoByKey(EntityId player)
    {
        Log.Info($"player {player.Value}: undo pressed; journal {History.Journal(player)}");
        if (_history!.NewestOther(player) is { } other)
        {
            Log.Info($"player {player.Value}: undo pressed, but their newest change is journal {other.Id} \"{other.Label}\" ({other.Owner}), not a roof: left to its mod");
            return;
        }
        await Undo(player, toast: true);
    }

    private async Task Undo(EntityId player, bool toast)
    {
        try
        {
            var text = await _history!.Undo(player, () => Roofer.Chests(player, World.Position(player) is { } at ? Bases.At(at) : null));
            if (toast) Tell(player, text, ToastKind.Info);
            else Chat.Tell(player, text);
        }
        catch (Exception e)
        {
            Log.Warn($"undo: {e.GetType().Name}: {e.Message}");
        }
    }

    private void Tell(EntityId player, string text, ToastKind kind)
    {
        Log.Info($"player {player.Value}: told \"{text}\"");
        _channel!.SendTo(player, new Notice(text, (byte)kind));
    }

    // ---- In the player's game ----

    private void SendAim(AimPurpose purpose)
    {
        var answer = ReadAim(purpose);
        Log.Info($"aim for {purpose}: {answer.Problem}, at {answer.At}, material {answer.Material}");
        _channel!.SendToServer(answer);
    }

    private static Aim ReadAim(AimPurpose purpose)
    {
        if (!Crosshair.Available) return new Aim(purpose, AimProblem.Unavailable, default, 0, 0, 0, 0);
        if (!Crosshair.TryGet(out var hit) || !hit.IsHit || hit.Position is not { } at)
            return new Aim(purpose, AimProblem.NoHit, default, 0, 0, 0, 0);
        var n = hit.Normal ?? new System.Numerics.Vector3(0, 1, 0);
        return new Aim(purpose, AimProblem.None, at, n.X, n.Y, n.Z, hit.VoxelMaterial ?? 0);
    }

    private RoofShape Shape
    {
        get
        {
            var s = _settings?.Value ?? new Settings();
            var down = s.MatchEaveToPitch ? RoofShape.StraightDown(s.Pitch, s.EaveOut) : s.EaveDown;
            return new RoofShape(s.Style, s.Pitch, s.EaveOut, down, s.GableOverhang).Clamped();
        }
    }

    private void BuildRoof()
    {
        var aim = ReadAim(AimPurpose.Roof);
        Log.Info($"roof pressed: {Shape}; aim {aim.Problem}, at {aim.At}, material {aim.Material}");
        if (aim.Problem != AimProblem.None)
        {
            Hud.Toast(aim.Problem == AimProblem.Unavailable ? "This Kiln can't tell what you're aiming at. Try updating Kiln." : "Aim at the top of a wall.");
            return;
        }
        Send(new RoofRequest(aim, Shape));
    }

    /// <summary>Saving a config is for the tick thread.</summary>
    private void NextStyle()
    {
        if (_settings is not { } settings) return;
        settings.Value.Style = (RoofStyle)(((int)settings.Value.Style + 1) % 3);
        Log.Info($"style: {settings.Value.Style}");
        Context.Scheduler.Post(settings.Save);
    }

    private void NextPitch()
    {
        if (_settings is not { } settings) return;
        settings.Value.Pitch = (RoofPitch)(((int)settings.Value.Pitch + 1) % 3);
        Log.Info($"pitch: {settings.Value.Pitch}");
        Context.Scheduler.Post(settings.Save);
    }

    private void UndoRoof()
    {
        Log.Info("undo pressed");
        Send(new UndoRequest(0));
    }

    private void Send<T>(T message) where T : INetMessage<T>
    {
        if (_channel!.SendToServer(message)) return;
        Hud.Toast(Network.ServerHasKiln ? "This world doesn't have Auto Roof." : "Auto Roof needs Kiln on the world you're in.", ToastKind.Warning);
    }

    private IEnumerable<KeyBinding> Keys => new[] { _roofKey, _styleKey, _pitchKey, _undoKey }.OfType<KeyBinding>();

    /// <summary>The keys work only in roof mode, and the log says when that changes.</summary>
    private void UpdateKeys(bool on, HudScreen hud)
    {
        if (_roofKey is not { } roof || roof.Enabled == on) return;
        foreach (var key in Keys) key.Enabled = on;
        Log.Info($"keys {(on ? "on" : "off")}: screen {hud}, roof mode {_mode?.On ?? false}, material {_mode?.Material ?? "none"}");
    }

    // ---- The hints (render thread) ----

    // Measured for Material Replacer on the game's build hints at 2560 x 1440, in screen heights. Its lines take the rows
    // up to 0.2438 above the game's "F  Sample Material"; ours stack above those, at the same spacing.
    private const float HintLeft = 0.2951f;
    private const float FirstRow = 0.2723f;
    private const float RowStep = 0.0285f;
    private const float CapHeight = 0.0194f;    // a key cap: 28 px
    private const float CapRound = 0.0028f;
    private const float CapLetters = 0.0190f;   // the font size that makes a cap's letters 14 px high
    private const float CapPad = 0.0035f;       // beside the letters in a wide cap ("ALT", "TAB")
    private const float TextSize = 0.0280f;     // the font size that makes "Sample Material" 21 px high
    private const float TextGap = 0.0104f;      // from a cap to its text
    private const float Bold = 0.0007f;         // the game's text is heavier than Kiln's font: draw it twice, this far apart

    private static readonly Color White = new(255, 255, 255, 255);
    private static readonly Color Grey = new(255, 255, 255, 115);
    private static readonly Color CapInk = new(0, 4, 19, 255);

    /// <summary>From the bottom: Undo Roof, Roof Pitch, Roof Style, and Auto Roof with the style and pitch it would build.
    /// Auto Roof is greyed while the crosshair isn't on a building block; Undo while there's nothing to take back.</summary>
    private void DrawHints(RenderFrameEvent e)
    {
        var on = _mode is { On: true } && e.Screen.InGame && e.Screen.Hud is HudScreen.BlueprintMultiTool;
        UpdateKeys(on, e.Screen.Hud);
        if (!on || _mode is not { } mode || e.MenuOpen || e.Capturing) return;

        var shape = Shape;
        var aimed = Crosshair.TryGet(out var hit) && hit.IsHit && hit.VoxelMaterial is >= 128;
        Line(e, FirstRow, _undoKey, "Ctrl+Z", "Undo Roof", mode.Undos > 0);
        Line(e, FirstRow + RowStep, _pitchKey, "Ctrl+P", "Roof Pitch", true);
        Line(e, FirstRow + 2 * RowStep, _styleKey, "Ctrl+R", "Roof Style", true);
        Line(e, FirstRow + 3 * RowStep, _roofKey, "Shift+R", $"Auto Roof: {RoofShape.Name(shape.Style)}, {RoofShape.Name(shape.Pitch)}", aimed);
    }

    /// <summary>One hint: a cap per key of the chord with "+" between them, as the game writes "Z + SPACE", then the text.</summary>
    private static void Line(RenderFrameEvent e, float row, KeyBinding? binding, string fallback, string text, bool bright)
    {
        var h = e.Height;
        var x = e.Width / 2f + HintLeft * h;
        var mid = h - row * h;
        var cap = CapHeight * h;
        var colour = bright ? White : Grey;

        var keys = (binding?.Key.ToString() ?? fallback).Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var k = 0; k < keys.Length; k++)
        {
            if (k > 0) x = Write(e, x + TextGap * h * 0.5f, mid, "+", TextSize * h, colour) + TextGap * h * 0.5f;
            var label = keys[k].ToUpperInvariant();
            var letters = e.Draw.MeasureText(label, CapLetters * h);
            var width = Math.Max(cap, letters.Width + 2 * CapPad * h);
            e.Draw.FillRect(x, mid - cap / 2, x + width, mid + cap / 2, colour, CapRound * h);
            Write(e, x + (width - letters.Width) / 2, mid, label, CapLetters * h, CapInk);
            x += width;
        }
        Write(e, x + TextGap * h, mid, text, TextSize * h, colour);
    }

    /// <summary>Heavier text, centred on <paramref name="mid"/>; returns where it ends.</summary>
    private static float Write(RenderFrameEvent e, float x, float mid, string text, float size, Color colour)
    {
        var measured = e.Draw.MeasureText(text, size);
        var top = mid - measured.Height / 2;
        var bold = Math.Max(1f, Bold * e.Height);
        e.Draw.Text(x, top, text, colour, size, TextAlign.Left, TextStyle.Plain, false);
        e.Draw.Text(x + bold, top, text, colour, size, TextAlign.Left, TextStyle.Plain, false);
        return x + measured.Width + bold;
    }
}

/// <summary>The mod's settings in the player's game (auto-roof-client.json in Kiln's config folder, and the Kiln menu).</summary>
public sealed class Settings
{
    [Comment("The roof Shift+R builds: Gable, Hip or Shed. Ctrl+R switches it.")]
    public RoofStyle Style { get; set; } = RoofStyle.Gable;

    [Comment("The roof's pitch: Normal (45°, as the game's roof pieces), Low (about 27°) or Steep (about 63°). Ctrl+P switches it.")]
    public RoofPitch Pitch { get; set; } = RoofPitch.Normal;

    [Comment("How many blocks the eaves reach out past the top outer edge of the walls."), Range(0, 4, 1)]
    public int EaveOut { get; set; } = 2;

    [Comment("The eaves carry the roof's slope straight on. Off: they end Eave Down blocks below the wall top instead (less gives a flared eave, more a skirt).")]
    public bool MatchEaveToPitch { get; set; } = true;

    [Comment("How many blocks below the wall top the eaves end, when they don't match the pitch."), Range(0, 8, 1)]
    public int EaveDown { get; set; } = 2;

    [Comment("How many blocks a gable or shed roof reaches past its end walls."), Range(0, 4, 1)]
    public int GableOverhang { get; set; } = 1;
}
