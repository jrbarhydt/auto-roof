using Kiln;

namespace AutoRoof;

/// <summary>The cells a roof sets: where, and what (the roof material, or a wall's own cell in a gable end).</summary>
internal sealed record RoofPlan(Dictionary<CellPos, Voxel> Cells, CellBox Box, string Summary);

/// <summary>
/// Works out a roof over a <see cref="Footprint"/>, the way the game's own roof pieces are made (docs/roof-pieces.md):
/// one cell per column, at fill 0, its height the steps in from the nearest eave. Each wing of the footprint gets its own
/// roof; a later wing's roof runs into the earlier ones and stops where they cover it (<see cref="Join"/>), so where two
/// wings meet their roofs cross in valleys, as the game's inner corner piece does. At the wall's top outer edge the roof sits on the wall top. Eaves run out and down from
/// there; past the end walls the slope carries on (overhang). Outer walls under the roof are built up to it (gable
/// ends), all in one wall cell the caller picks.
/// </summary>
internal static class RoofPlanner
{
    /// <summary>The sides of a wing: 0 west (low x), 1 east, 2 south (low z), 3 north.</summary>
    private static readonly string[] SideNames = ["west", "east", "south", "north"];

    /// <param name="squareRidgeAlongX">Gable on a square wing: the ridge runs along x.</param>
    /// <param name="shedLowSide">Shed: the low side (0-3, as <see cref="SideNames"/>), the wall the player aimed at.</param>
    public static RoofPlan Plan(Footprint footprint, RoofShape shape, byte material, Voxel gableWall, bool squareRidgeAlongX, int shedLowSide)
    {
        var heights = new Dictionary<(int X, int Z), int>();
        var wings = new List<string>();
        var earlier = new List<Rect>();
        foreach (var wing in footprint.Wings)
        {
            var ridgeAlongX = wing.SizeX != wing.SizeZ ? wing.SizeX > wing.SizeZ : squareRidgeAlongX;
            int[] eaves = shape.Style switch
            {
                RoofStyle.Hip => [0, 1, 2, 3],
                RoofStyle.Shed => [shedLowSide],
                _ => ridgeAlongX ? [2, 3] : [0, 1],
            };
            var own = Wing(wing, footprint.Top, shape, eaves).ToDictionary(c => c.Column, c => c.Height);
            var used = Join(heights, own, wing, earlier);
            wings.Add($"{wing} eaves {string.Join("+", eaves.Select(s => SideNames[s]))}{(earlier.Count == 0 ? "" : $", {used} of {own.Count} columns used")}");
            earlier.Add(wing);
        }

        // One cell per column, as the game's pieces, plus as many below as a steep slope or a steep eave needs for its
        // cells to touch at faces (1:2 needs one more), and no more: a low eave beside a high gable overhang must not
        // grow a curtain of roof up the gable.
        var extra = Math.Max(shape.Pitch == RoofPitch.Steep ? 1 : 0,
            shape.Out > 0 ? (shape.Down + shape.Out - 1) / shape.Out - 1 : 0);
        var cells = new Dictionary<CellPos, Voxel>();
        var roof = Voxel.Of(material, 0);   // fill 0, as the game's own roof pieces
        foreach (var ((x, z), h) in heights)
        {
            var highest = h;
            foreach (var n in new[] { (x - 1, z), (x + 1, z), (x, z - 1), (x, z + 1) })
                if (heights.TryGetValue(n, out var nh)) highest = Math.Max(highest, nh);
            for (var y = h; y <= Math.Clamp(highest - 1, h, h + extra); y++) cells[new CellPos(x, y, z)] = roof;
        }

        // Gable ends: each outer wall column goes up to the roof, all in one wall cell.
        var gable = 0;
        foreach (var (x, z) in footprint.Edge.Keys)
            if (heights.TryGetValue((x, z), out var h))
                for (var y = footprint.Top + 1; y < h; y++)
                    if (cells.TryAdd(new CellPos(x, y, z), gableWall)) gable++;

        var (minX, maxX) = (cells.Keys.Min(c => c.X), cells.Keys.Max(c => c.X));
        var (minY, maxY) = (cells.Keys.Min(c => c.Y), cells.Keys.Max(c => c.Y));
        var (minZ, maxZ) = (cells.Keys.Min(c => c.Z), cells.Keys.Max(c => c.Z));
        var box = new CellBox(minX, minY, minZ, maxX - minX + 1, maxY - minY + 1, maxZ - minZ + 1);
        var summary = $"{shape}; {string.Join("; ", wings)}; {cells.Count - gable} roof cells and {gable} gable cells in {box}";
        return new RoofPlan(cells, box, summary);
    }

    /// <summary>
    /// Adds a later wing's roof to the roof so far. It starts from its own columns, the ones no earlier roof reaches
    /// (eaves included), and spreads into the earlier roof only while it is the higher one, so it runs into the main roof and stops where
    /// the main roof covers it. Without that, a wing that reaches across the main roof would come out of the far side
    /// as a gable end sticking out of the eave. Returns how many of its columns it set.
    /// </summary>
    private static int Join(Dictionary<(int X, int Z), int> heights, Dictionary<(int X, int Z), int> own, Rect wing, List<Rect> earlier)
    {
        // A column belongs to the wing's own part when the wall column it hangs off (the nearest one in the wing) is
        // outside every earlier wing: so an eave or overhang of the hidden part never runs along an earlier roof.
        bool OwnPart((int X, int Z) c) =>
            !earlier.Any(r => r.Contains(Math.Clamp(c.X, wing.MinX, wing.MaxX), Math.Clamp(c.Z, wing.MinZ, wing.MaxZ)));
        bool Higher((int X, int Z) c) => heights.TryGetValue(c, out var had) ? own[c] > had : OwnPart(c);
        var queue = new Queue<(int X, int Z)>(own.Keys.Where(c => !heights.ContainsKey(c) && OwnPart(c)));
        var seen = new HashSet<(int, int)>(queue);
        while (queue.TryDequeue(out var c))
        {
            heights[c] = own[c];
            foreach (var n in new[] { (c.X - 1, c.Z), (c.X + 1, c.Z), (c.X, c.Z - 1), (c.X, c.Z + 1) })
                if (own.ContainsKey(n) && !seen.Contains(n) && Higher(n))
                {
                    seen.Add(n);
                    queue.Enqueue(n);
                }
        }
        return seen.Count;
    }

    /// <summary>The roof height of every column one wing covers, eaves and overhangs included.</summary>
    private static IEnumerable<((int X, int Z) Column, int Height)> Wing(Rect wing, int top, RoofShape shape, int[] eaves)
    {
        int Reach(int side) => eaves.Contains(side) ? shape.Out : shape.Overhang;
        var steps = new int[4];
        for (var z = wing.MinZ - Reach(2); z <= wing.MaxZ + Reach(3); z++)
            for (var x = wing.MinX - Reach(0); x <= wing.MaxX + Reach(1); x++)
            {
                // Steps in from the nearest eave: 0 on the wall's outer column, below 0 on the eave.
                steps[0] = x - wing.MinX;
                steps[1] = wing.MaxX - x;
                steps[2] = z - wing.MinZ;
                steps[3] = wing.MaxZ - z;
                var d = eaves.Min(s => steps[s]);
                int h;
                if (d < 0)
                {
                    // The eave: Out cells out and Down cells down, spread evenly, from the wall's top outer edge.
                    var o = Math.Max(shape.Out, 1);
                    h = top + 1 - (int)Math.Round((double)shape.Down * Math.Min(-d, o) / o, MidpointRounding.AwayFromZero);
                }
                else
                {
                    h = top + 1 + shape.Pitch switch
                    {
                        RoofPitch.Low => d / 2,
                        RoofPitch.Steep => 2 * d,
                        _ => d,
                    };
                }
                yield return ((x, z), h);
            }
    }
}
