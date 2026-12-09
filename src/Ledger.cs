using Kiln;

namespace AutoRoof;

/// <summary>
/// Item moves for one roof or one undo, recorded so they can be reversed: a roof is paid in full or every item goes
/// back where it came from. Tick thread.
/// </summary>
internal sealed class Ledger(Logger log)
{
    private readonly List<(EntityId Owner, ItemId Item, int Count, bool Given)> _moves = [];

    /// <summary>How many of an item the player has at hand: the bag and the given chests.</summary>
    public static int Have(EntityId player, IReadOnlyList<EntityId> chests, ItemId item) =>
        Held(player, item) + chests.Sum(c => Held(c, item));

    /// <summary>
    /// Takes <paramref name="count"/> of an item from the player's bag, then from <paramref name="chests"/>, all or
    /// nothing. Returns how many were missing: 0 when taken, -1 when the game refused a take (nothing is kept then).
    /// </summary>
    public async Task<int> Take(EntityId player, IReadOnlyList<EntityId> chests, ItemId item, int count)
    {
        if (count <= 0) return 0;
        var sources = new List<(EntityId Owner, int Have)> { (player, Held(player, item)) };
        foreach (var chest in chests) sources.Add((chest, Held(chest, item)));
        var have = sources.Sum(s => s.Have);
        if (have < count) return count - have;

        var mark = _moves.Count;
        var left = count;
        foreach (var (owner, held) in sources)
        {
            if (left == 0) break;
            var take = Math.Min(held, left);
            if (take == 0) continue;
            var r = await Items.Take(owner, item, take);
            log.Info($"ledger: took {take} x {item} from {(owner == player ? "the bag" : $"chest {owner.Value}")}: {r.Status}");
            if (r.Status != ItemsStatus.Done)
            {
                log.Warn($"ledger: taking {take} x {item} from entity {owner.Value} failed: {r.Message}");
                await RollbackTo(mark);
                return -1;
            }
            _moves.Add((owner, item, take, false));
            left -= take;
        }
        return 0;
    }

    /// <summary>Puts <paramref name="count"/> of an item into the player's bag, then into <paramref name="chests"/>.
    /// Returns how many didn't fit anywhere (those weren't given).</summary>
    public async Task<int> Put(EntityId player, IReadOnlyList<EntityId> chests, ItemId item, int count)
    {
        if (count <= 0) return 0;
        var left = count;
        foreach (var owner in chests.Prepend(player))
        {
            if (left == 0) break;
            var r = await Items.Give(owner, item, left, null, owner == player ? GiveOptions.Notify : GiveOptions.None);
            log.Info($"ledger: gave {r.Done} of {left} x {item} to {(owner == player ? "the bag" : $"chest {owner.Value}")}: {r.Status}");
            if (r.Done <= 0) continue;
            _moves.Add((owner, item, r.Done, true));
            left -= r.Done;
        }
        return left;
    }

    /// <summary>Reverses every move, newest first.</summary>
    public Task Rollback() => RollbackTo(0);

    private async Task RollbackTo(int mark)
    {
        for (var i = _moves.Count - 1; i >= mark; i--)
        {
            var (owner, item, n, given) = _moves[i];
            if (given)
            {
                var r = await Items.Take(owner, item, n);
                if (r.Status != ItemsStatus.Done) log.Warn($"ledger: taking back {n} x {item} from entity {owner.Value} failed: {r.Message}");
            }
            else
            {
                var r = await Items.Give(owner, item, n, null, GiveOptions.None);
                if (r.Done < n) log.Warn($"ledger: putting back {n} x {item} into entity {owner.Value} gave only {r.Done}: {r.Message}");
                else log.Info($"ledger: put back {n} x {item} into {owner.Value}");
            }
        }
        _moves.RemoveRange(mark, _moves.Count - mark);
    }

    private static int Held(EntityId owner, ItemId item) =>
        Items.Read(owner)?.Slots.Where(s => s.Item == item).Sum(s => s.Count) ?? 0;
}
