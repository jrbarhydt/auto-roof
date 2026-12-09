using Kiln;

namespace AutoRoof;

/// <summary>
/// Each player's roofs and roof tests that can be taken back, newest last: the build transaction, what was paid, and
/// how many cells it set. Undo writes the old cells back where nothing changed since and refunds the share it took back.
/// Tick thread. Kept for the session only, like Kiln's own undo journal.
/// </summary>
internal sealed class History(Logger log)
{
    public sealed record Entry(long JournalId, string What, IReadOnlyList<(ItemId Item, int Count)> Paid, long Cells);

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

    /// <summary>Takes back the player's newest entry; <paramref name="chests"/> are where a refund goes when the bag is full.</summary>
    public async Task<string> Undo(EntityId player, Func<IReadOnlyList<EntityId>> chests)
    {
        if (!_entries.TryGetValue(player, out var list) || list.Count == 0) return "Nothing to take back.";
        var entry = list[^1];
        list.RemoveAt(list.Count - 1);

        var r = await Build.UndoEntry(entry.JournalId);
        if (r is null)
        {
            log.Info($"undo {entry.JournalId} ({entry.What}): no result");
            return "Undo failed; the log says why.";
        }
        log.Info($"undo {entry.JournalId} ({entry.What}): restored {r.CellsRestored} of {entry.Cells}, kept {r.CellsKept} (changed since), " +
                 $"complete {r.Complete}, reason \"{r.Reason}\"");

        // A refund for the cells taken back: all of it when complete, else the same share of each item, rounded down.
        var ledger = new Ledger(log);
        var lost = 0;
        foreach (var (item, count) in entry.Paid)
        {
            var back = r.Complete || entry.Cells <= 0 ? count : (int)(count * Math.Min(1.0, (double)r.CellsRestored / entry.Cells));
            lost += await ledger.Put(player, chests(), item, back);
        }
        if (lost > 0) log.Warn($"undo {entry.JournalId}: {lost} refunded blocks didn't fit anywhere");
        var name = entry.What == RoofTest.What ? "Roof test" : "Roof";
        return r.Complete
            ? $"{name} taken back."
            : $"{name} taken back, except {r.CellsKept} cells changed since.";
    }
}
