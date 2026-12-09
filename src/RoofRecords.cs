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
    public string? Add(CellBox box, Voxel[] cells, bool[] mask, IEnumerable<(ItemId Item, int Count)> paid)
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
            Paid = paid.Select(p => new RoofPaid { Item = p.Item.Value, Count = p.Count }).ToList(),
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
