using Kiln;

namespace AutoRoof;

/// <summary>
/// Builds a whole roof over a building at once. For now, the tools that measure how the game's roofs are made:
///   /roofprobe: aim at a roof piece; the log shows its cells layer by layer (<see cref="Probe"/>).
///   /rooftest, /roofundo (admin): sample slopes at several pitches on the ground you aim at (<see cref="RoofTest"/>).
/// Commands run on the server, but only the player's game knows where they aim: the server asks it (<see cref="AimRequest"/>),
/// and acts on the answer (<see cref="Aim"/>).
/// </summary>
public sealed class AutoRoofMod : Mod
{
    private const string ChannelName = "auto-roof:main";
    private static readonly TimeSpan AimWait = TimeSpan.FromSeconds(5);

    private NetChannel? _channel;
    private Probe? _probe;
    private RoofTest? _test;

    // On the server (tick thread): what each player was asked to aim for, and when.
    private readonly Dictionary<EntityId, (AimPurpose Purpose, DateTime Asked)> _asked = [];

    public override void OnLoad()
    {
        var materials = new Materials(Log);
        _probe = new Probe(materials, Log);
        _test = new RoofTest(materials, Log);

        // Raise the version when a message changes.
        _channel = Network.Channel(ChannelName, "2")
            .Register<AimRequest>((m, _) => SendAim(m.Purpose), NetDirection.ToClient)
            .Register<Aim>((m, ctx) => Context.Scheduler.Post(() => OnAim(ctx.Player, m)), NetDirection.ToServer);

        Commands.Register("roofprobe", ctx => AskAim(ctx, AimPurpose.Probe), CommandPermission.Everyone,
            usage: "", description: "logs the cells of the roof piece you aim at");
        Commands.Register("rooftest", ctx => AskAim(ctx, AimPurpose.Test), CommandPermission.Admin,
            usage: "", description: "builds sample roof slopes on the ground you aim at, in your base");
        Commands.Register("roofundo", ctx =>
        {
            if (!ctx.Source.IsPlayer) { ctx.Fail("Run it in the game."); return; }
            _ = _test!.Undo(ctx.Source.Player);
        }, CommandPermission.Admin, usage: "", description: "takes back your last /rooftest");

        Log.Info("loaded");
    }

    [Subscribe]
    private void OnLeft(PlayerLeftEvent e)
    {
        _asked.Remove(e.Player.Entity);
        _test?.Forget(e.Player.Entity);
    }

    // ---- On the server ----

    private void AskAim(CommandContext ctx, AimPurpose purpose)
    {
        if (!ctx.Source.IsPlayer) { ctx.Fail("Run it in the game, aiming at a roof piece or the ground."); return; }
        var player = ctx.Source.Player;
        _asked[player] = (purpose, DateTime.UtcNow);
        if (!_channel!.SendTo(player, new AimRequest(purpose)))
        {
            _asked.Remove(player);
            ctx.Fail("Your game doesn't have Auto Roof.");
            return;
        }
        Log.Info($"player {player.Value}: /{ctx.Label}, asked their game for its aim");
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
        }
    }

    // ---- In the player's game ----

    private void SendAim(AimPurpose purpose)
    {
        Aim answer;
        if (!Crosshair.Available) answer = new Aim(purpose, AimProblem.Unavailable, default, 0, 0, 0, 0);
        else if (!Crosshair.TryGet(out var hit) || !hit.IsHit || hit.Position is not { } at)
            answer = new Aim(purpose, AimProblem.NoHit, default, 0, 0, 0, 0);
        else
        {
            var n = hit.Normal ?? new System.Numerics.Vector3(0, 1, 0);
            answer = new Aim(purpose, AimProblem.None, at, n.X, n.Y, n.Z, hit.VoxelMaterial ?? 0);
        }
        Log.Info($"aim for {purpose}: {answer.Problem}, at {answer.At}, material {answer.Material}");
        _channel!.SendToServer(answer);
    }
}
