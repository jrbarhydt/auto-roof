using Kiln;

namespace AutoRoof;

/// <summary>
/// Builds a roof over the walls a player aims at, on the server: finds what they close round (<see cref="WallFinder"/>), works out
/// the cells (<see cref="RoofPlanner"/>), checks who may build there, pays from the bag then the base's magic chests
/// (free in creative mode), and writes it all in one transaction, so one undo takes it back (<see cref="History"/>).
/// Cells already built (a chimney, say) stay as they are and cost nothing, as with the game's own pieces.
/// </summary>
internal sealed class Roofer(Materials materials, BuildSelection selection, History history, Logger log)
{
    public const string What = "roof";
    private const double MaxDistance = 40;  // metres from the player to the aimed point
    private const int MaxCells = 40000;     // cells one roof may set

    private readonly WallFinder _walls = new(log);
    private readonly HashSet<EntityId> _busy = [];

    /// <summary>Builds the roof; returns the line to show the player and whether it was built.</summary>
    public async Task<(string Text, bool Built)> Run(EntityId player, Aim aim, RoofShape shape)
    {
        if (!_busy.Add(player)) return ("Still building your last roof.", false);
        try
        {
            return await BuildRoof(player, aim, shape.Clamped());
        }
        catch (Exception e)
        {
            log.Warn($"roof: {e.GetType().Name}: {e.Message}");
            return ("The roof failed; the log says why.", false);
        }
        finally
        {
            _busy.Remove(player);
        }
    }

    private async Task<(string, bool)> BuildRoof(EntityId player, Aim aim, RoofShape shape)
    {
        log.Info($"roof: player {player.Value} asks for {shape} at {aim.At} (normal {aim.NormalX:0.##}, {aim.NormalY:0.##}, {aim.NormalZ:0.##})");
        if (aim.Problem != AimProblem.None)
            return (aim.Problem == AimProblem.Unavailable ? "This Kiln can't tell what you're aiming at. Try updating Kiln." : "Aim at the top of a wall.", false);
        var me = World.Position(player);
        if (me is { } p && p.DistanceTo(aim.At) > MaxDistance) return ("That's too far away. Move closer.", false);
        if (!Kiln.Build.Available || !Kiln.Build.TransactionsAvailable)
        {
            log.Info($"roof: Build is off ({Kiln.Build.Status?.Detail}), transactions {Kiln.Build.TransactionsAvailable}");
            return ("This Kiln can't build here.", false);
        }

        var picked = selection.Read(player);
        if (picked.Material == 0) return ("Pick a roof material in build mode first.", false);

        // The walls, and the roof over them.
        var inside = new WorldPosition(aim.At.X - aim.NormalX * 0.1, aim.At.Y - aim.NormalY * 0.1, aim.At.Z - aim.NormalZ * 0.1);
        var aimed = Kiln.Build.CellOf(inside);
        var (footprint, why) = await _walls.Find(aimed);
        if (footprint is null)
        {
            log.Info($"roof: no walls: {why}");
            return (why, false);
        }
        if (shape.Style == RoofStyle.Shed && !footprint.IsRectangle)
            return ("A shed roof needs walls round a rectangle. Try a gable or hip roof (Ctrl+R).", false);
        var (dx, dz) = me is { } at ? (aim.At.X - at.X, aim.At.Z - at.Z) : (1.0, 0.0);
        var gable = GableWall(footprint);
        var plan = RoofPlanner.Plan(footprint, shape, picked.Material, gable, Math.Abs(dx) >= Math.Abs(dz), NearestSide(footprint.Bounds, aimed));
        log.Info($"roof: plan {plan.Summary}");
        if (plan.Cells.Count > MaxCells) return ($"That roof is too big ({plan.Cells.Count} blocks; {MaxCells} at most).", false);

        // Who may build: one base, the player may edit it, and no protected zone says no.
        var home = Bases.At(aim.At);
        if (home is null) return ("Roofs are only built inside a base.", false);
        var who = Players.Find(player);
        if (who is { PermissionsKnown: true } && !who.Can(PlayerPermissions.EditBase))
        {
            log.Info("roof: refused: the player may not edit bases");
            return ("You may not build in this base.", false);
        }
        foreach (var corner in Corners(plan.Box))
        {
            var where = Kiln.Build.CenterOf(corner);
            if (Bases.At(where)?.Id is not { } id || !id.Equals(home.Id))
            {
                log.Info($"roof: refused: corner {corner} is outside the base");
                return ("The roof would reach outside the base.", false);
            }
            if (Gameplay.IsDenied(player, where, GameplayActions.Build, out var zone))
            {
                log.Info($"roof: refused: zone {zone} denies building at {corner}");
                return ("This area is protected.", false);
            }
        }

        // What it takes: one block per cell that's air now.
        if (!await Kiln.Build.Load(plan.Box)) return ("That area isn't loaded. Try again.", false);
        var before = Kiln.Build.Read(plan.Box);
        var cells = new Voxel[before.Length];
        var mask = new bool[before.Length];
        var needs = new Dictionary<byte, int>();
        var inTheWay = 0;
        foreach (var (c, v) in plan.Cells)
        {
            var i = Index(plan.Box, c);
            if (!before[i].IsAir) { inTheWay++; continue; }
            cells[i] = v;
            mask[i] = true;
            needs[v.Material] = needs.GetValueOrDefault(v.Material) + 1;
        }
        var total = needs.Values.Sum();
        log.Info($"roof: {total} new cells ({string.Join(", ", needs.Select(n => $"{n.Value} {materials.NameOf(n.Key)}"))}), {inTheWay} already built");
        if (total == 0) return ("There's a roof there already.", false);

        // Paying: the bag, then the base's magic chests the player may open. Free in creative mode.
        var creative = Creative.IsOn(player);
        var chests = Chests(player, home);
        var ledger = new Ledger(log);
        var paid = new List<(ItemId, int)>();
        if (!creative)
        {
            var bill = new List<(ItemId Item, int Count, string Name)>();
            foreach (var (material, count) in needs)
            {
                var item = material == picked.Material ? new ItemId(picked.RoofItem) : materials.ItemFor(material)?.Id;
                if (item is not { } id)
                {
                    log.Info($"roof: no block item places material {material}");
                    return ($"Nothing pays for {materials.NameOf(material)}, so the roof can't be built.", false);
                }
                bill.Add((id, count, materials.NameOf(material)));
            }
            var short1 = bill.Select(b => (b, Have: Ledger.Have(player, chests, b.Item))).Where(x => x.Have < x.b.Count).ToList();
            if (short1.Count > 0)
            {
                var text = string.Join("; ", short1.Select(x => $"needs {x.b.Count} {x.b.Name}, you have {x.Have}"));
                log.Info($"roof: refused: {text} (bag and {chests.Count} magic chests)");
                return ($"Not enough blocks: {text}.", false);
            }
            foreach (var (item, count, _) in bill)
            {
                if (await ledger.Take(player, chests, item, count) != 0)
                {
                    await ledger.Rollback();
                    return ("Couldn't take the blocks; nothing was built. The log says why.", false);
                }
                paid.Add((item, count));
            }
        }

        // One transaction, and only if nothing changed while paying.
        var options = new BuildOptions
        {
            Actor = player,
            Flags = BuildFlags.InBases | BuildFlags.RespectZones | BuildFlags.GameSave,
            Label = "auto-roof",
        };
        var transaction = Kiln.Build.BeginTransaction(options);
        BuildResult? r = null;
        long id0 = 0;
        try
        {
            r = Kiln.Build.WriteIfUnchanged(plan.Box, cells, before, transaction.Options, mask);
            log.Info($"roof: write {total} cells in {plan.Box}: ok {r.Ok}, refusal {r.Refusal}, reason \"{r.Reason}\", changed {r.CellsChanged}, " +
                     $"blocks {r.BlocksWritten}, verified {r.Verified}, kept {r.Kept}, zone {r.Zone}, {r.Milliseconds:0.#} ms");
        }
        finally
        {
            id0 = transaction.Commit();
            log.Info($"roof: transaction {id0}");
        }

        if (r is not { Ok: true })
        {
            if (id0 != 0)
            {
                var u = await Kiln.Build.UndoEntry(id0);
                log.Info($"roof: took back the failed write: restored {u?.CellsRestored}, complete {u?.Complete}, \"{u?.Reason}\"");
            }
            await ledger.Rollback();
            return (r?.Refusal == BuildRefusal.Changed
                ? "Something changed there while building. Try again."
                : $"The roof wasn't built ({r?.Refusal}). Your blocks are back.", false);
        }

        history.Add(player, new History.Entry(id0, What, paid, r.CellsChanged));
        var cost = creative ? "free in creative mode" : string.Join(", ", needs.Select(n => $"{n.Value} {materials.NameOf(n.Key)}"));
        return ($"{RoofShape.Name(shape.Style)} roof built: {total} blocks ({cost}).", true);
    }

    /// <summary>
    /// The cell gable ends are built in: the commonest top cell of the outer walls that isn't a roof material, so a
    /// beam, a trim or roof cells on a wall top don't end up in the gable (roof cells there would mesh as a second roof).
    /// </summary>
    private Voxel GableWall(Footprint footprint)
    {
        var counts = footprint.Edge.Values.GroupBy(v => v.Raw).Select(g => (Cell: g.First(), Count: g.Count()))
            .OrderByDescending(g => g.Count).ToList();
        var pick = counts.FirstOrDefault(g => !materials.IsRoof(g.Cell.Material));
        var cell = pick.Count > 0 ? pick.Cell : counts[0].Cell;
        log.Info($"roof: wall tops {string.Join(", ", counts.Select(g => $"{materials.NameOf(g.Cell.Material)} fill {g.Cell.Fill} x{g.Count}"))}; " +
                 $"gable ends in {materials.NameOf(cell.Material)} fill {cell.Fill}");
        return cell;
    }

    /// <summary>The base's magic chests the player may take from and give to.</summary>
    public static IReadOnlyList<EntityId> Chests(EntityId player, BaseInfo? home)
    {
        if (home?.Id is not { IsNone: false } id) return [];
        if (Players.Find(player) is { PermissionsKnown: true } p && !p.Can(PlayerPermissions.AccessInventories)) return [];
        return Bases.Storage(id)
            .Where(chest => World.Position(chest) is not { } where || !Gameplay.IsDenied(player, where, GameplayActions.Interact, out _))
            .ToList();
    }

    /// <summary>The side of the walls nearest the aimed cell: 0 west, 1 east, 2 south, 3 north.</summary>
    private static int NearestSide(Rect w, CellPos c)
    {
        var d = new[] { Math.Abs(c.X - w.MinX), Math.Abs(w.MaxX - c.X), Math.Abs(c.Z - w.MinZ), Math.Abs(w.MaxZ - c.Z) };
        return Array.IndexOf(d, d.Min());
    }

    private static int Index(CellBox box, CellPos c) => (c.X - box.X) + box.SizeX * ((c.Y - box.Y) + box.SizeY * (c.Z - box.Z));

    private static IEnumerable<CellPos> Corners(CellBox b)
    {
        foreach (var x in new[] { b.X, b.X + b.SizeX - 1 })
            foreach (var y in new[] { b.Y, b.Y + b.SizeY - 1 })
                foreach (var z in new[] { b.Z, b.Z + b.SizeZ - 1 })
                    yield return new CellPos(x, y, z);
    }
}
