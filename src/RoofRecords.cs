using System.Buffers.Binary;
using Kiln;

namespace AutoRoof;

/// <summary>One roof this mod built, kept with the world's save, so Shift+X can find and remove it after a restart.</summary>
public sealed class RoofRecord
{
    /// <summary>The box the cells are counted from.</summary>
    public int X { get; set; }
    public int Y { get; set; }
    public int Z { get; set; }

    /// <summary>The cells written, base64, 8 bytes each: x, y, z from the box's corner and the cell written, as UInt16.</summary>
    public string Cells { get; set; } = "";

    /// <summary>What was paid for it (nothing in creative mode).</summary>
    public List<RoofPaid> Paid { get; set; } = [];

    public string Built { get; set; } = "";
}

public sealed class RoofPaid
{
    public uint Item { get; set; }
    public int Count { get; set; }

    /// <summary>The material the item paid for (0 in records kept before it was).</summary>
    public byte Material { get; set; }
}

/// <summary>A payment for one material of a roof.</summary>
public readonly record struct Payment(ItemId Item, int Count, byte Material);

/// <summary>A roof's cells by material: how many were written, and how many still hold what was written.</summary>
public sealed record Tally(Dictionary<byte, int> Written, Dictionary<byte, int> Intact)
{
    public int TotalWritten => Written.Values.Sum();
    public int TotalIntact => Intact.Values.Sum();

    /// <summary>What comes back of a payment when the intact cells go: its material's intact share, rounded down.
    /// A payment without a material gets the share of all cells.</summary>
    public int Refund(Payment paid) => paid.Material != 0 && Written.TryGetValue(paid.Material, out var written) && written > 0
        ? (int)((long)paid.Count * Intact.GetValueOrDefault(paid.Material) / written)
        : (int)((long)paid.Count * TotalIntact / Math.Max(1, TotalWritten));

    /// <summary>The cells of <paramref name="cells"/> that <paramref name="now"/> (read over <paramref name="box"/>) still
    /// holds as written.</summary>
    public static Tally Of(List<(CellPos Cell, Voxel Written)> cells, CellBox box, Voxel[] now)
    {
        var tally = new Tally([], []);
        foreach (var (c, v) in cells)
        {
            tally.Written[v.Material] = tally.Written.GetValueOrDefault(v.Material) + 1;
            if (box.Contains(c) && now[RoofRecords.Index(box, c)].Raw == v.Raw)
                tally.Intact[v.Material] = tally.Intact.GetValueOrDefault(v.Material) + 1;
        }
        return tally;
    }
}

/// <summary>
/// The roofs this mod built in this world, in Kiln's per-world data: the exact cells, gable ends too, so removing a roof
/// takes only what the mod wrote, never a roof piece or a wall placed by hand. Tick thread.
/// </summary>
internal sealed class RoofRecords(Logger log)
{
    private const string Prefix = "roof-";

    /// <summary>Whether the world's data is open (a hosted world opens it when the game loads it).</summary>
    public static bool Ready => Saves.WorldDataReady;

    /// <summary>Keeps a roof just built: the cells where <paramref name="mask"/> is set. Its key, or null when it couldn't.</summary>
    public string? Add(CellBox box, Voxel[] cells, bool[] mask, IEnumerable<Payment> paid)
    {
        if (!Ready)
        {
            log.Warn("roof records: the world's data isn't open, so this roof can't be removed with Shift+X after a restart");
            return null;
        }
        var bytes = new List<byte>();
        Span<byte> one = stackalloc byte[8];
        for (var z = 0; z < box.SizeZ; z++)
            for (var y = 0; y < box.SizeY; y++)
                for (var x = 0; x < box.SizeX; x++)
                {
                    var i = x + box.SizeX * (y + box.SizeY * z);
                    if (!mask[i]) continue;
                    BinaryPrimitives.WriteUInt16LittleEndian(one, (ushort)x);
                    BinaryPrimitives.WriteUInt16LittleEndian(one[2..], (ushort)y);
                    BinaryPrimitives.WriteUInt16LittleEndian(one[4..], (ushort)z);
                    BinaryPrimitives.WriteUInt16LittleEndian(one[6..], cells[i].Raw);
                    bytes.AddRange(one.ToArray());
                }
        var record = new RoofRecord
        {
            X = box.X, Y = box.Y, Z = box.Z,
            Cells = Convert.ToBase64String(bytes.ToArray()),
            Paid = paid.Select(p => new RoofPaid { Item = p.Item.Value, Count = p.Count, Material = p.Material }).ToList(),
            Built = DateTime.UtcNow.ToString("u"),
        };
        var key = Prefix + Guid.NewGuid().ToString("N");
        WorldData.Set(key, record);
        log.Info($"roof records: kept {key}, {bytes.Count / 8} cells, {All().Count()} roofs in this world");
        return key;
    }

    /// <summary>The roof whose cells hold <paramref name="aimed"/>, else one next to it (the crosshair can land in the air
    /// beside a sloped cell). Null when no roof of this mod is there.</summary>
    public (string Key, RoofRecord Record, List<(CellPos Cell, Voxel Written)> Cells)? Find(CellPos aimed)
    {
        (string, RoofRecord, List<(CellPos, Voxel)>)? best = null;
        var bestDistance = int.MaxValue;
        foreach (var (key, record) in All())
        {
            var cells = Decode(record);
            foreach (var (c, _) in cells)
            {
                var d = Math.Max(Math.Abs(c.X - aimed.X), Math.Max(Math.Abs(c.Y - aimed.Y), Math.Abs(c.Z - aimed.Z)));
                if (d > 1 || d >= bestDistance) continue;
                (best, bestDistance) = ((key, record, cells), d);
                if (d == 0) return best;
            }
        }
        return best;
    }

    /// <summary>A kept roof's cells, or null when there's no such record.</summary>
    public List<(CellPos Cell, Voxel Written)>? CellsOf(string key)
    {
        if (!Ready) return null;
        try
        {
            return WorldData.TryGet(key, out RoofRecord? record) && record is not null ? Decode(record) : null;
        }
        catch (Exception e)
        {
            log.Warn($"roof records: {key} unreadable: {e.GetType().Name}: {e.Message}");
            return null;
        }
    }

    /// <summary>Reads the world over a roof's cells and tallies them; null when the area doesn't load.</summary>
    public static async Task<Tally?> Count(List<(CellPos Cell, Voxel Written)> cells)
    {
        var box = Box(cells);
        if (!await Build.Load(box)) return null;
        return Tally.Of(cells, box, Build.Read(box));
    }

    public static IEnumerable<Payment> Payments(RoofRecord record) =>
        record.Paid.Select(p => new Payment(new ItemId(p.Item), p.Count, p.Material));

    public static int Index(CellBox box, CellPos c) => (c.X - box.X) + box.SizeX * ((c.Y - box.Y) + box.SizeY * (c.Z - box.Z));

    public void Remove(string key)
    {
        if (Ready && WorldData.Remove(key)) log.Info($"roof records: dropped {key}");
    }

    /// <summary>The box round a record's cells.</summary>
    public static CellBox Box(List<(CellPos Cell, Voxel Written)> cells) => new(
        cells.Min(c => c.Cell.X), cells.Min(c => c.Cell.Y), cells.Min(c => c.Cell.Z),
        cells.Max(c => c.Cell.X) - cells.Min(c => c.Cell.X) + 1,
        cells.Max(c => c.Cell.Y) - cells.Min(c => c.Cell.Y) + 1,
        cells.Max(c => c.Cell.Z) - cells.Min(c => c.Cell.Z) + 1);

    private IEnumerable<(string Key, RoofRecord Record)> All()
    {
        if (!Ready) yield break;
        foreach (var key in WorldData.Keys.Where(k => k.StartsWith(Prefix, StringComparison.Ordinal)).ToList())
        {
            RoofRecord? record = null;
            try
            {
                if (!WorldData.TryGet(key, out record)) continue;
            }
            catch (Exception e)
            {
                log.Warn($"roof records: {key} unreadable: {e.GetType().Name}: {e.Message}");
            }
            if (record is not null) yield return (key, record);
        }
    }

    private static List<(CellPos, Voxel)> Decode(RoofRecord record)
    {
        var bytes = Convert.FromBase64String(record.Cells);
        var cells = new List<(CellPos, Voxel)>(bytes.Length / 8);
        for (var n = 0; n + 8 <= bytes.Length; n += 8)
        {
            var span = bytes.AsSpan(n);
            cells.Add((new CellPos(record.X + BinaryPrimitives.ReadUInt16LittleEndian(span), record.Y + BinaryPrimitives.ReadUInt16LittleEndian(span[2..]),
                record.Z + BinaryPrimitives.ReadUInt16LittleEndian(span[4..])), new Voxel(BinaryPrimitives.ReadUInt16LittleEndian(span[6..]))));
        }
        return cells;
    }
}
