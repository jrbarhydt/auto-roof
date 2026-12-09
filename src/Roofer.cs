using Kiln;

namespace AutoRoof;

/// <summary>
/// Builds a roof over the walls a player aims at, on the server: finds what they close round (<see cref="WallFinder"/>), works out
/// the cells (<see cref="RoofPlanner"/>), checks who may build there, pays from the bag then the base's magic chests
/// (free in creative mode), and writes it all in one transaction, so one undo takes it back (<see cref="History"/>).
/// Cells already built (a chimney, say) stay as they are and cost nothing, as with the game's own pieces.
/// </summary>
internal sealed class Roofer(Materials materials, BuildSelection selection, History history, RoofRecords records, Logger log)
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

    /// <summary>A roof worked out and checked, ready to pay for and write: the cells that are air now, and what they take.</summary>
    private sealed record Ready(RoofPlan Plan, BaseInfo Home, Voxel[] Before, Voxel[] Cells, bool[] Mask, Dictionary<byte, int> Needs,
        int Total, BuildSelection.Current Picked);

    /// <summary>
    /// Everything up to paying: the walls, the plan, who may build there and what's in the way. Null and why not, in
    /// words for the player. <paramref name="quiet"/>: no log lines (the preview asks several times a second).
    /// </summary>
    private async Task<(Ready? Ready, string Why)> Prepare(EntityId player, Aim aim, RoofShape shape, bool quiet)
    {
        void Note(string line) { if (!quiet) log.Info(line); }

        if (aim.Problem != AimProblem.None)
            return (null, aim.Problem == AimProblem.Unavailable ? "This Kiln can't tell what you're aiming at. Try updating Kiln." : "Aim at the top of a wall.");
        var me = World.Position(player);
        if (me is { } p && p.DistanceTo(aim.At) > MaxDistance) return (null, "That's too far away. Move closer.");
        if (!Kiln.Build.Available || !Kiln.Build.TransactionsAvailable)
        {
            Note($"roof: Build is off ({Kiln.Build.Status?.Detail}), transactions {Kiln.Build.TransactionsAvailable}");
            return (null, "This Kiln can't build here.");
        }

        var picked = selection.Read(player);
        if (picked.Material == 0) return (null, "Pick a roof material in build mode first.");

        // The walls, and the roof over them.
        var inside = new WorldPosition(aim.At.X - aim.NormalX * 0.1, aim.At.Y - aim.NormalY * 0.1, aim.At.Z - aim.NormalZ * 0.1);
        var aimed = Kiln.Build.CellOf(inside);
        var (footprint, why) = await _walls.Find(aimed, quiet);
        if (footprint is null)
        {
            Note($"roof: no walls: {why}");
            return (null, why);
        }
        if (shape.Style == RoofStyle.Shed && !footprint.IsRectangle)
        {
            // A shed on a house of several wings roofs only the rectangle the aimed wall belongs to, such as a lean-to.
            var local = LocalRect(footprint, aimed);
            Note($"roof: shed over the part at the aim, {local}");
            footprint = footprint with
            {
                Bounds = local,
                Wings = [local],
                Edge = footprint.Edge.Where(e => local.Contains(e.Key.X, e.Key.Z)).ToDictionary(e => e.Key, e => e.Value),
            };
        }
        var (dx, dz) = me is { } at ? (aim.At.X - at.X, aim.At.Z - at.Z) : (1.0, 0.0);
        var gable = GableWall(footprint, quiet);
        var plan = RoofPlanner.Plan(footprint, shape, picked.Material, gable, Math.Abs(dx) >= Math.Abs(dz), NearestSide(footprint.Bounds, aimed));
        Note($"roof: plan {plan.Summary}");
        if (plan.Cells.Count > MaxCells) return (null, $"That roof is too big ({plan.Cells.Count} blocks; {MaxCells} at most).");

        // Who may build: one base, the player may edit it, and no protected zone says no.
        var home = Bases.At(aim.At);
        if (home is null) return (null, "Roofs are only built inside a base.");
        var who = Players.Find(player);
        if (who is { PermissionsKnown: true } && !who.Can(PlayerPermissions.EditBase))
        {
            Note("roof: refused: the player may not edit bases");
            return (null, "You may not build in this base.");
        }
        foreach (var corner in Corners(plan.Box))
        {
            var where = Kiln.Build.CenterOf(corner);
            if (Bases.At(where)?.Id is not { } id || !id.Equals(home.Id))
            {
                Note($"roof: refused: corner {corner} is outside the base");
                return (null, "The roof would reach outside the base.");
            }
            if (Gameplay.IsDenied(player, where, GameplayActions.Build, out var zone))
            {
                Note($"roof: refused: zone {zone} denies building at {corner}");
                return (null, "This area is protected.");
            }
        }

        // What it takes: one block per cell that's air now.
        if (!await Kiln.Build.Load(plan.Box)) return (null, "That area isn't loaded. Try again.");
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
        Note($"roof: {total} new cells ({string.Join(", ", needs.Select(n => $"{n.Value} {materials.NameOf(n.Key)}"))}), {inTheWay} already built");
        if (total == 0) return (null, "There's a roof there already.");
        return (new Ready(plan, home, before, cells, mask, needs, total, picked), "");
    }

    /// <summary>What pays for each material: the roof item picked, or the block item of a wall's material. Null and why not.</summary>
    private (List<(ItemId Item, int Count, string Name, byte Material)>? Bill, string Why) Bill(Ready ready)
    {
        var bill = new List<(ItemId Item, int Count, string Name, byte Material)>();
        foreach (var (material, count) in ready.Needs)
        {
            var item = material == ready.Picked.Material ? new ItemId(ready.Picked.RoofItem) : materials.ItemFor(material)?.Id;
            if (item is not { } id) return (null, $"Nothing pays for {materials.NameOf(material)}, so the roof can't be built.");
            bill.Add((id, count, materials.NameOf(material), material));
        }
        return (bill, "");
    }

    private async Task<(string, bool)> BuildRoof(EntityId player, Aim aim, RoofShape shape)
    {
        log.Info($"roof: player {player.Value} asks for {shape} at {aim.At} (normal {aim.NormalX:0.##}, {aim.NormalY:0.##}, {aim.NormalZ:0.##})");
        var (ready, why) = await Prepare(player, aim, shape, quiet: false);
        if (ready is null) return (why, false);
        var (plan, needs, total) = (ready.Plan, ready.Needs, ready.Total);

        // Paying: the bag, then the base's magic chests the player may open. Free in creative mode.
        var creative = Creative.IsOn(player);
        var chests = Chests(player, ready.Home);
        var ledger = new Ledger(log);
        var paid = new List<Payment>();
        if (!creative)
        {
            var (bill, cannot) = Bill(ready);
            if (bill is null)
            {
                log.Info($"roof: {cannot}");
                return (cannot, false);
            }
            var short1 = bill.Select(b => (b, Have: Ledger.Have(player, chests, b.Item))).Where(x => x.Have < x.b.Count).ToList();
            if (short1.Count > 0)
            {
                var text = string.Join("; ", short1.Select(x => $"needs {x.b.Count} {x.b.Name}, you have {x.Have}"));
                log.Info($"roof: refused: {text} (bag and {chests.Count} magic chests)");
                return ($"Not enough blocks: {text}.", false);
            }
            foreach (var (item, count, _, material) in bill)
            {
                if (await ledger.Take(player, chests, item, count) != 0)
                {
                    await ledger.Rollback();
                    return ("Couldn't take the blocks; nothing was built. The log says why.", false);
                }
                paid.Add(new Payment(item, count, material));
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
            r = Kiln.Build.WriteIfUnchanged(plan.Box, ready.Cells, ready.Before, transaction.Options, ready.Mask);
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

        var record = records.Add(plan.Box, ready.Cells, ready.Mask, paid);
        history.Add(player, new History.Entry(id0, What, paid, r.CellsChanged, record));
        var cost = creative ? "free in creative mode" : string.Join(", ", needs.Select(n => $"{n.Value} {materials.NameOf(n.Key)}"));
        return ($"{RoofShape.Name(shape.Style)} roof built: {total} blocks ({cost}).", true);
    }

    // ---- Removing (Shift+X) ----

    /// <summary>Removes the roof of this mod the player aims at; returns the line to show and whether it was removed.</summary>
    public async Task<(string Text, bool Removed)> Remove(EntityId player, Aim aim)
    {
        if (!_busy.Add(player)) return ("Still busy with your last roof.", false);
        try
        {
            return await RemoveRoof(player, aim);
        }
        catch (Exception e)
        {
            log.Warn($"remove: {e.GetType().Name}: {e.Message}");
            return ("Removing failed; the log says why.", false);
        }
        finally
        {
            _busy.Remove(player);
        }
    }

    private async Task<(string, bool)> RemoveRoof(EntityId player, Aim aim)
    {
        log.Info($"remove: player {player.Value} aims at {aim.At} (normal {aim.NormalX:0.##}, {aim.NormalY:0.##}, {aim.NormalZ:0.##})");
        if (aim.Problem != AimProblem.None)
            return (aim.Problem == AimProblem.Unavailable ? "This Kiln can't tell what you're aiming at. Try updating Kiln." : "Aim at a roof.", false);
        if (World.Position(player) is { } p && p.DistanceTo(aim.At) > MaxDistance) return ("That's too far away. Move closer.", false);
        if (!Kiln.Build.Available) return ("This Kiln can't build here.", false);
        if (!RoofRecords.Ready) return ("This world's data isn't open yet. Try again.", false);

        var inside = new WorldPosition(aim.At.X - aim.NormalX * 0.1, aim.At.Y - aim.NormalY * 0.1, aim.At.Z - aim.NormalZ * 0.1);
        var aimed = Kiln.Build.CellOf(inside);
        if (records.Find(aimed) is not { } found)
        {
            log.Info($"remove: no roof of this mod at {aimed}");
            return ("That isn't a roof Auto Roof built.", false);
        }
        var (key, record, cells) = found;
        var box = RoofRecords.Box(cells);
        log.Info($"remove: roof {key}, built {record.Built}, {cells.Count} cells in {box}");
        if (history.SomeoneElses(player, key)) return ("Another player built that roof just now; it's theirs to take back.", false);

        // Who may: the player may edit the base, and no protected zone says no.
        var home = Bases.At(aim.At);
        if (home is not null && Players.Find(player) is { PermissionsKnown: true } who && !who.Can(PlayerPermissions.EditBase))
            return ("You may not build in this base.", false);
        foreach (var corner in Corners(box))
            if (Gameplay.IsDenied(player, Kiln.Build.CenterOf(corner), GameplayActions.Break, out var zone))
            {
                log.Info($"remove: refused: zone {zone} denies breaking at {corner}");
                return ("This area is protected.", false);
            }
        var chests = Chests(player, home);

        // Built this session: Kiln's journal takes it back, as Ctrl+Z would.
        if (await history.Remove(player, key, () => chests) is { } text) return (text, true);

        // Built in an earlier session: air where the world still holds what was written; a refund for that share.
        if (!await Kiln.Build.Load(box)) return ("That area isn't loaded. Try again.", false);
        var before = Kiln.Build.Read(box);
        var air = new Voxel[before.Length];
        var mask = new bool[before.Length];
        foreach (var (c, written) in cells)
            if (before[Index(box, c)].Raw == written.Raw) mask[Index(box, c)] = true;
        var tally = Tally.Of(cells, box, before);
        var ours = tally.TotalIntact;
        var changed = cells.Count - ours;
        log.Info($"remove: {ours} cells as written, {changed} changed since");
        if (ours == 0)
        {
            records.Remove(key);
            return ("Nothing of that roof is left as it was built.", false);
        }
        var options = new BuildOptions
        {
            Actor = player,
            Flags = BuildFlags.InBases | BuildFlags.RespectZones | BuildFlags.GameSave,
            Label = "auto-roof remove",
            Journal = false,
        };
        var r = Kiln.Build.WriteIfUnchanged(box, air, before, options, mask);
        log.Info($"remove: write {ours} cells in {box}: ok {r.Ok}, refusal {r.Refusal}, reason \"{r.Reason}\", changed {r.CellsChanged}, " +
                 $"verified {r.Verified}, kept {r.Kept}, zone {r.Zone}, {r.Milliseconds:0.#} ms");
        if (!r.Ok)
            return (r.Refusal == BuildRefusal.Changed ? "Something changed there while removing. Try again." : $"The roof wasn't removed ({r.Refusal}).", false);
        records.Remove(key);

        // The refund: of what was paid for each material, the share of its cells removed, rounded down.
        var ledger = new Ledger(log);
        var lost = 0;
        var back = 0;
        foreach (var paid in RoofRecords.Payments(record))
        {
            var count = tally.Refund(paid);
            log.Info($"remove: refund {count} of {paid.Count} x {paid.Item} (material {paid.Material})");
            if (count <= 0) continue;
            lost += await ledger.Put(player, chests, paid.Item, count);
            back += count;
        }
        if (lost > 0) log.Warn($"remove: {lost} refunded blocks didn't fit anywhere");
        var refund = back == 0 ? "" : $": {back} blocks back";
        return (changed > 0 ? $"Roof removed{refund}. {changed} cells changed since stay." : $"Roof removed{refund}.", true);
    }

    // ---- The preview ----

    public const int MaxPreviewCells = 30000;   // 7 bytes each in RoofPreview
    private readonly Dictionary<EntityId, string> _previewLogged = [];

    /// <summary>
    /// The roof Shift+R would build there, without building it: the cells that are air now (relative to the
    /// <see cref="RoofPreview.Origin"/> cell, 7 bytes each: x, y, z as UInt16, then 0 for roof or 1 for a gable end),
    /// and a line for the player: what it costs and what they have, or why it can't be built.
    /// </summary>
    public async Task<(bool Ok, string Text, WorldPosition Origin, byte[] Cells)> Preview(EntityId player, Aim aim, RoofShape shape)
    {
        var result = await PreviewCore(player, aim, shape.Clamped());
        var line = $"{result.Ok} {result.Text} ({result.Cells.Length / 7} cells)";
        if (!_previewLogged.TryGetValue(player, out var had) || had != line)
        {
            _previewLogged[player] = line;
            log.Info($"preview for player {player.Value}: {shape}: {(result.Ok ? "" : "can't: ")}{result.Text} ({result.Cells.Length / 7} cells shown)");
        }
        return result;
    }

    private async Task<(bool Ok, string Text, WorldPosition Origin, byte[] Cells)> PreviewCore(EntityId player, Aim aim, RoofShape shape)
    {
        var (ready, why) = await Prepare(player, aim, shape, quiet: true);
        if (ready is null) return (false, why, default, []);
        if (ready.Total > MaxPreviewCells) return (true, $"{ready.Total} blocks: too many to preview.", default, []);

        var box = ready.Plan.Box;
        var cells = new byte[ready.Total * 7];
        var n = 0;
        foreach (var (c, v) in ready.Plan.Cells)
        {
            if (!ready.Mask[Index(box, c)]) continue;
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(cells.AsSpan(n), (ushort)(c.X - box.X));
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(cells.AsSpan(n + 2), (ushort)(c.Y - box.Y));
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(cells.AsSpan(n + 4), (ushort)(c.Z - box.Z));
            cells[n + 6] = (byte)(v.Material == ready.Picked.Material ? 0 : 1);
            n += 7;
        }
        // The origin cell's lowest corner: half a metre a cell, its centre a quarter metre in.
        var centre = Kiln.Build.CenterOf(new CellPos(box.X, box.Y, box.Z));
        var origin = new WorldPosition(centre.X - 0.25, centre.Y - 0.25, centre.Z - 0.25);

        if (Creative.IsOn(player)) return (true, $"{ready.Total} blocks, free in creative mode", origin, cells);
        var (bill, cannot) = Bill(ready);
        if (bill is null) return (false, cannot, origin, cells);
        var chests = Chests(player, ready.Home);
        var have = bill.Select(b => (b, Have: Ledger.Have(player, chests, b.Item))).ToList();
        var enough = have.All(x => x.Have >= x.b.Count);
        return (enough, string.Join(", ", have.Select(x => $"{x.b.Count} {x.b.Name} (you have {x.Have})")), origin, cells);
    }

    public void Forget(EntityId player) => _previewLogged.Remove(player);

    /// <summary>
    /// The cell gable ends are built in: the commonest top cell of the outer walls that isn't a roof material, so a
    /// beam, a trim or roof cells on a wall top don't end up in the gable (roof cells there would mesh as a second roof).
    /// </summary>
    private Voxel GableWall(Footprint footprint, bool quiet)
    {
        var counts = footprint.Edge.Values.GroupBy(v => v.Raw).Select(g => (Cell: g.First(), Count: g.Count()))
            .OrderByDescending(g => g.Count).ToList();
        var pick = counts.FirstOrDefault(g => !materials.IsRoof(g.Cell.Material));
        var cell = pick.Count > 0 ? pick.Cell : counts[0].Cell;
        if (!quiet) log.Info($"roof: wall tops {string.Join(", ", counts.Select(g => $"{materials.NameOf(g.Cell.Material)} fill {g.Cell.Fill} x{g.Count}"))}; " +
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

    /// <summary>
    /// The rectangle of a footprint of several wings that holds the aimed wall: of each wing, the part no earlier (bigger)
    /// wing covers, the one nearest the aim. A part that isn't a rectangle gives its whole wing.
    /// </summary>
    private static Rect LocalRect(Footprint footprint, CellPos aimed)
    {
        var earlier = new List<Rect>();
        var (best, bestDistance) = (footprint.Wings[0], int.MaxValue);
        foreach (var wing in footprint.Wings)
        {
            var own = new List<(int X, int Z)>();
            for (var x = wing.MinX; x <= wing.MaxX; x++)
                for (var z = wing.MinZ; z <= wing.MaxZ; z++)
                    if (footprint.Inside.Contains((x, z)) && !earlier.Any(r => r.Contains(x, z))) own.Add((x, z));
            earlier.Add(wing);
            if (own.Count == 0) continue;

            var part = new Rect(own.Min(c => c.X), own.Max(c => c.X), own.Min(c => c.Z), own.Max(c => c.Z));
            if (part.Area != own.Count) part = wing;
            var distance = own.Min(c => Math.Max(Math.Abs(c.X - aimed.X), Math.Abs(c.Z - aimed.Z)));
            if (distance < bestDistance) (best, bestDistance) = (part, distance);
        }
        return best;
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
