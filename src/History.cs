using Kiln;

namespace AutoRoof;

/// <summary>
/// Each player's roofs and roof tests that can be taken back, newest last: the build transaction, what was paid, and
/// how many cells it set. Undo writes the old cells back where nothing changed since and refunds the share it took back.
/// Tick thread. Kept for the session only, like Kiln's own undo journal.
/// </summary>
internal sealed class History(RoofRecords records, Logger log)
{
    /// <summary><paramref name="Record"/>: the roof's key in <see cref="RoofRecords"/>, dropped when it's taken back.</summary>
    public sealed record Entry(long JournalId, string What, IReadOnlyList<Payment> Paid, long Cells, string? Record = null);

    private const int MaxEntries = 32;
    private readonly Dictionary<EntityId, List<Entry>> _entries = [];

    public int Count(EntityId player) => _entries.TryGetValue(player, out var list) ? list.Count : 0;

    public void Add(EntityId player, Entry entry)
    {
        if (!_entries.TryGetValue(player, out var list)) _entries[player] = list = [];
        list.Add(entry);
        if (list.Count > MaxEntries) list.RemoveAt(0);
    }

    public void Forget(EntityId player) => _entries.Remove(player);

    /// <summary>
    /// The player's newest building change in Kiln's journal when it isn't one of ours (another mod's, with the player as
    /// its builder), else null. Ctrl+Z is shared with other mods: each takes back only its own newest change, so one press
    /// undoes one change, newest first.
    /// </summary>
    public JournalInfo? NewestOther(EntityId player)
    {
        if (!_entries.TryGetValue(player, out var list) || list.Count == 0) return null;
        var journal = Build.History(Build.JournalOwner(new BuildOptions { Actor = player }));
        var newest = journal.Count == 0 ? null : journal.MaxBy(e => e.Id);
        return newest is null || IsOurs(newest.Label) || list.Any(e => e.JournalId == newest.Id) ? null : newest;
    }

    /// <summary>The labels this mod writes with (<see cref="Roofer"/>, <see cref="RoofTest"/>).</summary>
    private static bool IsOurs(string? label) => label?.StartsWith("auto-roof", StringComparison.Ordinal) == true;

    /// <summary>The top of the player's journal, newest first, for the log.</summary>
    public static string Journal(EntityId player) => string.Join("; ",
        Build.History(Build.JournalOwner(new BuildOptions { Actor = player })).OrderByDescending(e => e.Id).Take(3)
            .Select(e => $"{e.Id} \"{e.Label}\" {e.Kind} {e.Cells} cells"));

    /// <summary>Takes back the player's newest entry; <paramref name="chests"/> are where a refund goes when the bag is full.</summary>
    public async Task<string> Undo(EntityId player, Func<IReadOnlyList<EntityId>> chests)
    {
        if (!_entries.TryGetValue(player, out var list) || list.Count == 0) return "Nothing to take back.";
        var entry = list[^1];
        list.RemoveAt(list.Count - 1);
        return await TakeBack(player, entry, chests, "taken back");
    }

    /// <summary>
    /// Takes back the player's roof of this session that <paramref name="record"/> names, newest or not (Shift+X); null
    /// when it isn't one of theirs from this session.
    /// </summary>
    public async Task<string?> Remove(EntityId player, string record, Func<IReadOnlyList<EntityId>> chests)
    {
        if (!_entries.TryGetValue(player, out var list) || list.FindIndex(e => e.Record == record) is not (>= 0 and var i)) return null;
        var entry = list[i];
        list.RemoveAt(i);
        return await TakeBack(player, entry, chests, "removed");
    }

    /// <summary>Whether another player built that roof this session (it's theirs to take back with Ctrl+Z).</summary>
    public bool SomeoneElses(EntityId player, string record) =>
        _entries.Any(p => !p.Key.Equals(player) && p.Value.Any(e => e.Record == record));

    private async Task<string> TakeBack(EntityId player, Entry entry, Func<IReadOnlyList<EntityId>> chests, string done)
    {
        // A roof kept in the records: count, by material, the cells still as built, which are the ones the undo takes back.
        var tally = entry.Record is { } kept && records.CellsOf(kept) is { } cells ? await RoofRecords.Count(cells) : null;
        var r = await Build.UndoEntry(entry.JournalId);
        if (r is null)
        {
            log.Info($"undo {entry.JournalId} ({entry.What}): no result");
            return "Undo failed; the log says why.";
        }
        log.Info($"undo {entry.JournalId} ({entry.What}): restored {r.CellsRestored} of {entry.Cells}, kept {r.CellsKept} (changed since), " +
                 $"complete {r.Complete}, reason \"{r.Reason}\"");
        if (entry.Record is { } key) records.Remove(key);

        // A refund for the cells taken back: all of it when complete; else, for a kept roof, each material's share of its
        // cells still as built, and otherwise the same share of each item; rounded down.
        if (tally is not null)
            log.Info($"undo {entry.JournalId}: cells as built by material {string.Join(", ", tally.Written.Select(w => $"{w.Key}: {tally.Intact.GetValueOrDefault(w.Key)} of {w.Value}"))}");
        var ledger = new Ledger(log);
        var lost = 0;
        foreach (var paid in entry.Paid)
        {
            var back = r.Complete ? paid.Count
                : tally is not null && tally.TotalIntact == r.CellsRestored ? tally.Refund(paid)
                : entry.Cells <= 0 ? paid.Count
                : (int)(paid.Count * Math.Min(1.0, (double)r.CellsRestored / entry.Cells));
            log.Info($"undo {entry.JournalId}: refund {back} of {paid.Count} x {paid.Item} (material {paid.Material})");
            if (back > 0) lost += await ledger.Put(player, chests(), paid.Item, back);
        }
        if (lost > 0) log.Warn($"undo {entry.JournalId}: {lost} refunded blocks didn't fit anywhere");
        var name = entry.What == RoofTest.What ? "Roof test" : "Roof";
        return r.Complete
            ? $"{name} {done}."
            : $"{name} {done}, except {r.CellsKept} cells changed since.";
    }
}
