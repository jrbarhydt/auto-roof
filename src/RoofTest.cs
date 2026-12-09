using Kiln;

namespace AutoRoof;

/// <summary>
/// /rooftest (admin): writes small sample roof slopes on clear ground the player aims at, inside their base, in the roof
/// material picked in build mode, so we can see which pitches the game's mesh draws as smooth slopes. /roofundo takes
/// the last set back. Like the game's own roof pieces (read with /roofprobe), each column holds one cell, at fill 0.
/// The samples stand in a row across the player's view, each rising away from the player, and are written in one
/// transaction: one undo removes them all.
/// </summary>
internal sealed class RoofTest(Materials materials, Logger log)
{
    private const int Width = 4;           // cells across each sample
    private const int Gap = 2;             // cells between samples
    private const double MaxDistance = 40; // metres from the player to the aimed point
    private const string Label = "auto-roof test";

    /// <summary>A sample slope: how many columns deep, and the heights (cells above the ground) filled in column i,
    /// counted from the low edge.</summary>
    private sealed record Sample(string Name, int Depth, Func<int, int[]> Heights);

    private static readonly Sample[] Samples =
    [
        new("45° (as the game's)", 8, i => [i]),
        new("2:1 low", 12, i => [i / 2]),
        new("1:2 steep, one cell per column", 5, i => [2 * i]),
        new("1:2 steep, two cells per column", 5, i => [2 * i, 2 * i + 1]),
        new("flared eave (2:1, then 45°)", 10, i => [i < 4 ? i / 2 : i - 2]),
    ];

    // Tick thread only: each player's test transactions, newest last.
    private readonly Dictionary<EntityId, Stack<long>> _undo = [];

    public void Forget(EntityId player) => _undo.Remove(player);

    public async Task Run(EntityId player, Aim aim)
    {
        try
        {
            await Write(player, aim);
        }
        catch (Exception e)
        {
            log.Warn($"test: {e.GetType().Name}: {e.Message}");
            Chat.Tell(player, "Roof test failed; the log says why.");
        }
    }

    private async Task Write(EntityId player, Aim aim)
    {
        if (aim.Problem != AimProblem.None)
        {
            log.Info($"test: player {player.Value} sent no hit ({aim.Problem})");
            Chat.Tell(player, aim.Problem == AimProblem.Unavailable
                ? "This Kiln can't tell what you're aiming at. Try updating Kiln."
                : "Aim at clear ground inside your base first.");
            return;
        }
        if (aim.NormalY < 0.7f)
        {
            log.Info($"test: the aimed surface isn't ground (normal {aim.NormalX:0.##}, {aim.NormalY:0.##}, {aim.NormalZ:0.##})");
            Chat.Tell(player, "Aim at flat ground.");
            return;
        }
        var me = World.Position(player);
        if (me is { } at && at.DistanceTo(aim.At) > MaxDistance)
        {
            Chat.Tell(player, "That's too far away. Move closer.");
            return;
        }
        if (!Build.Available || !Build.TransactionsAvailable)
        {
            log.Info($"test: Build is off ({Build.Status?.Detail}), transactions {Build.TransactionsAvailable}");
            Chat.Tell(player, "This Kiln can't write blocks here.");
            return;
        }

        // The roof material picked in build mode.
        uint roofItem = World.TryRead<Ecs.SlotSelection>(player, "SlotSelection", out var slots)
            ? slots.materialSelection.blueprintMaterialRoofItemId : 0;
        var material = roofItem == 0 ? (byte)0 : Build.MaterialOf(roofItem);
        log.Info($"test: player {player.Value}: roof item {roofItem:x8} -> material {material}, {materials.NameOf(material)}");
        if (material < 128)
        {
            Chat.Tell(player, "Pick a roof material in build mode first.");
            return;
        }

        // The first layer above the aimed ground cell. Forward is the axis the player looks along; the row runs across it.
        var inside = new WorldPosition(aim.At.X - aim.NormalX * 0.1, aim.At.Y - aim.NormalY * 0.1, aim.At.Z - aim.NormalZ * 0.1);
        var ground = Build.CellOf(inside);
        var (dx, dz) = me is { } p ? (aim.At.X - p.X, aim.At.Z - p.Z) : (0.0, 1.0);
        var alongX = Math.Abs(dx) > Math.Abs(dz);
        var sign = (alongX ? dx : dz) >= 0 ? 1 : -1;
        var rowLength = Samples.Length * Width + (Samples.Length - 1) * Gap;
        CellPos Cell(int side, int forward, int up) => alongX
            ? new CellPos(ground.X + sign * forward, ground.Y + 1 + up, ground.Z + side)
            : new CellPos(ground.X + side, ground.Y + 1 + up, ground.Z + sign * forward);

        var plans = new List<(Sample Sample, List<CellPos> Cells, CellBox Box)>();
        for (var k = 0; k < Samples.Length; k++)
        {
            var sample = Samples[k];
            var cells = new List<CellPos>();
            for (var j = 0; j < Width; j++)
                for (var i = 0; i < sample.Depth; i++)
                    foreach (var h in sample.Heights(i))
                        cells.Add(Cell(-rowLength / 2 + k * (Width + Gap) + j, 1 + i, h));
            plans.Add((sample, cells, Bounds(cells)));
        }
        var all = Bounds(plans.SelectMany(s => s.Cells));
        log.Info($"test: ground cell {ground}, rising along {(alongX ? "x" : "z")}{(sign > 0 ? "+" : "-")}, {plans.Sum(s => s.Cells.Count)} cells in {all}");

        // Who may build here: one base, the player may edit it, and no protected zone says no.
        var home = Bases.At(aim.At);
        if (home is null)
        {
            log.Info("test: refused: not in a base");
            Chat.Tell(player, "Roof tests are only built inside your base.");
            return;
        }
        if (Players.Find(player) is { PermissionsKnown: true } who && !who.Can(PlayerPermissions.EditBase))
        {
            log.Info("test: refused: the player may not edit bases");
            Chat.Tell(player, "You may not build in this base.");
            return;
        }
        foreach (var corner in Corners(all))
        {
            var where = Build.CenterOf(corner);
            if (Bases.At(where)?.Id is not { } id || !id.Equals(home.Id))
            {
                log.Info($"test: refused: corner {corner} is outside the base");
                Chat.Tell(player, "The samples don't fit inside the base here. Move closer to its middle.");
                return;
            }
            if (Gameplay.IsDenied(player, where, GameplayActions.Build, out var zone))
            {
                log.Info($"test: refused: zone {zone} denies building at {corner}");
                Chat.Tell(player, "This area is protected.");
                return;
            }
        }

        // The spot must be clear: every cell a sample takes must be air.
        if (!await Build.Load(all))
        {
            log.Info("test: the area didn't load");
            Chat.Tell(player, "That area isn't loaded. Try again.");
            return;
        }
        var before = Build.Read(all);
        var blocked = plans.SelectMany(s => s.Cells).Count(c => !before[Index(all, c)].IsAir);
        if (blocked > 0)
        {
            log.Info($"test: refused: {blocked} of the cells aren't air");
            Chat.Tell(player, $"That spot isn't clear ({blocked} blocks in the way). Aim at open, flat ground.");
            return;
        }

        var options = new BuildOptions
        {
            Actor = player,
            Flags = BuildFlags.InBases | BuildFlags.RespectZones | BuildFlags.GameSave,
            Label = Label,
        };
        var transaction = Build.BeginTransaction(options);
        var written = 0;
        try
        {
            foreach (var (sample, cells, box) in plans)
            {
                var voxels = new Voxel[box.Count];
                var mask = new bool[box.Count];
                foreach (var c in cells)
                {
                    voxels[Index(box, c)] = Voxel.Of(material, 0);   // fill 0, as the game's own roof pieces
                    mask[Index(box, c)] = true;
                }
                var r = Build.Write(box, voxels, transaction.Options, mask);
                log.Info($"test: {sample.Name}: {cells.Count} cells in {box}: ok {r.Ok}, refusal {r.Refusal}, reason \"{r.Reason}\", " +
                         $"changed {r.CellsChanged}, blocks {r.BlocksWritten}, verified {r.Verified}, kept {r.Kept}, zone {r.Zone}, {r.Milliseconds:0.#} ms");
                if (!r.Ok) break;
                written++;
            }
        }
        finally
        {
            var id = transaction.Commit();
            log.Info($"test: transaction {id} committed with {written} of {plans.Count} samples");
            if (id != 0)
            {
                if (!_undo.TryGetValue(player, out var stack)) _undo[player] = stack = new Stack<long>();
                stack.Push(id);
            }
        }

        Chat.Tell(player, written == plans.Count
            ? $"Roof test: {written} samples in {materials.NameOf(material)}, left to right: {string.Join("; ", plans.Select(s => s.Sample.Name))}. /roofundo takes them back."
            : $"Roof test stopped after {written} of {plans.Count} samples; the log says why. /roofundo takes them back.");
    }

    public async Task Undo(EntityId player)
    {
        try
        {
            if (!_undo.TryGetValue(player, out var stack) || !stack.TryPop(out var id))
            {
                Chat.Tell(player, "No roof test to undo.");
                return;
            }
            var r = await Build.UndoEntry(id);
            if (r is null)
            {
                log.Info($"test: undo {id}: no result");
                Chat.Tell(player, "Undo failed; the log says why.");
                return;
            }
            log.Info($"test: undo {id}: restored {r.CellsRestored}, kept {r.CellsKept} (changed since), complete {r.Complete}, reason \"{r.Reason}\"");
            Chat.Tell(player, r.Complete ? "Roof test taken back." : $"Roof test taken back, except {r.CellsKept} cells changed since.");
        }
        catch (Exception e)
        {
            log.Warn($"test: undo: {e.GetType().Name}: {e.Message}");
            Chat.Tell(player, "Undo failed; the log says why.");
        }
    }

    private static int Index(CellBox box, CellPos c) => (c.X - box.X) + box.SizeX * ((c.Y - box.Y) + box.SizeY * (c.Z - box.Z));

    private static CellBox Bounds(IEnumerable<CellPos> cells)
    {
        int minX = int.MaxValue, minY = int.MaxValue, minZ = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue, maxZ = int.MinValue;
        foreach (var c in cells)
        {
            (minX, minY, minZ) = (Math.Min(minX, c.X), Math.Min(minY, c.Y), Math.Min(minZ, c.Z));
            (maxX, maxY, maxZ) = (Math.Max(maxX, c.X), Math.Max(maxY, c.Y), Math.Max(maxZ, c.Z));
        }
        return new CellBox(minX, minY, minZ, maxX - minX + 1, maxY - minY + 1, maxZ - minZ + 1);
    }

    private static IEnumerable<CellPos> Corners(CellBox b)
    {
        foreach (var x in new[] { b.X, b.X + b.SizeX - 1 })
            foreach (var y in new[] { b.Y, b.Y + b.SizeY - 1 })
                foreach (var z in new[] { b.Z, b.Z + b.SizeZ - 1 })
                    yield return new CellPos(x, y, z);
    }
}
