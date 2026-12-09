using System.Text;
using Kiln;

namespace AutoRoof;

/// <summary>A rectangle of cells, both ends included.</summary>
internal readonly record struct Rect(int MinX, int MaxX, int MinZ, int MaxZ)
{
    public int SizeX => MaxX - MinX + 1;
    public int SizeZ => MaxZ - MinZ + 1;
    public int Area => SizeX * SizeZ;
    public bool Contains(int x, int z) => x >= MinX && x <= MaxX && z >= MinZ && z <= MaxZ;
    public override string ToString() => $"x {MinX}..{MaxX} z {MinZ}..{MaxZ} ({SizeX} x {SizeZ})";
}

/// <summary>What a roof goes on: the area the walls close round, walls included (<see cref="Inside"/>), as overlapping
/// <see cref="Wings"/> (one for a rectangle, two for an L), the wall top layer, and the top cell of each outer wall
/// column (copied up for gable ends).</summary>
internal sealed record Footprint(Rect Bounds, int Top, HashSet<(int X, int Z)> Inside, List<Rect> Wings,
    Dictionary<(int X, int Z), Voxel> Edge)
{
    public bool IsRectangle => Inside.Count == Bounds.Area;
    public override string ToString() => $"{Bounds}, top y {Top}, {Inside.Count} cells, {(IsRectangle ? "a rectangle" : $"{Wings.Count} wings: {string.Join("; ", Wings)}")}";
}

/// <summary>
/// Finds the walls from the one the player aims at: up to that wall's top, then along every building cell at that
/// height with no building cell above it, joined at edges or corners. The footprint is what those wall tops close
/// round: every cell the outside can't reach without crossing them. A ceiling flush with the wall tops joins in and
/// changes nothing. The log shows a map of what it found.
/// </summary>
internal sealed class WallFinder(Logger log)
{
    public const int Reach = 64;     // cells each way from the aimed wall: buildings up to 32 m across
    private const int MaxClimb = 32; // cells from the aimed cell up to the wall top

    /// <summary>The footprint, or null and why not, in words for the player. <paramref name="quiet"/>: no log lines
    /// (the preview asks several times a second).</summary>
    public async Task<(Footprint? Footprint, string Why)> Find(CellPos aimed, bool quiet = false)
    {
        void Note(string line) { if (!quiet) log.Info(line); }

        // Up the aimed column to its top.
        var column = new CellBox(aimed.X, aimed.Y, aimed.Z, 1, MaxClimb + 1, 1);
        if (!await Build.Load(column)) return (null, "That area isn't loaded. Try again.");
        var up = Build.Read(column);
        if (!up[0].IsBuilding) return (null, "Aim at the top of a wall.");
        var climb = 0;
        while (climb < MaxClimb && up[climb + 1].IsBuilding) climb++;
        if (climb == MaxClimb) return (null, "That wall is too tall to find its top. Aim at its top edge.");
        var top = aimed.Y + climb;

        // The top layer and the one above it, around the wall.
        var box = new CellBox(aimed.X - Reach, top, aimed.Z - Reach, 2 * Reach + 1, 2, 2 * Reach + 1);
        if (!await Build.Load(box)) return (null, "That area isn't loaded. Try again.");
        var cells = Build.Read(box);
        var (sx, sz) = (box.SizeX, box.SizeZ);
        int Index(int x, int y, int z) => x + sx * (y + box.SizeY * z);
        bool IsTop(int x, int z) => cells[Index(x, 0, z)].IsBuilding && !cells[Index(x, 1, z)].IsBuilding;

        // The wall tops joined to the aimed one.
        var wall = new bool[sx * sz];
        var queue = new Queue<(int X, int Z)>();
        queue.Enqueue((Reach, Reach));
        wall[Reach + sx * Reach] = true;
        var count = 0;
        while (queue.TryDequeue(out var c))
        {
            count++;
            if (c.X == 0 || c.Z == 0 || c.X == sx - 1 || c.Z == sz - 1)
            {
                Note($"walls: the wall tops at y {top} reach the edge of the {sx}-cell search");
                return (null, $"These walls are bigger than {Reach / 2} m each way from where you aim, or joined to something that is.");
            }
            for (var dz = -1; dz <= 1; dz++)
                for (var dx = -1; dx <= 1; dx++)
                {
                    var (x, z) = (c.X + dx, c.Z + dz);
                    if ((dx == 0 && dz == 0) || wall[x + sx * z] || !IsTop(x, z)) continue;
                    wall[x + sx * z] = true;
                    queue.Enqueue((x, z));
                }
        }

        // The outside: everything reachable from the edge of the search without crossing a wall top (side by side
        // only, so a gap at a corner where two walls touch diagonally doesn't let it in).
        var outside = new bool[sx * sz];
        for (var i = 0; i < sx; i++) { Seed(i, 0); Seed(i, sz - 1); }
        for (var j = 0; j < sz; j++) { Seed(0, j); Seed(sx - 1, j); }
        void Seed(int x, int z)
        {
            if (outside[x + sx * z] || wall[x + sx * z]) return;
            outside[x + sx * z] = true;
            queue.Enqueue((x, z));
        }
        while (queue.TryDequeue(out var c))
            foreach (var (x, z) in new[] { (c.X - 1, c.Z), (c.X + 1, c.Z), (c.X, c.Z - 1), (c.X, c.Z + 1) })
                if (x >= 0 && z >= 0 && x < sx && z < sz) Seed(x, z);

        // Inside: the rooms, and the wall tops that touch them (a wall stub sticking out doesn't count).
        bool Room(int x, int z) => !outside[x + sx * z] && !wall[x + sx * z];
        var inside = new HashSet<(int X, int Z)>();
        for (var z = 1; z < sz - 1; z++)
            for (var x = 1; x < sx - 1; x++)
            {
                if (outside[x + sx * z]) continue;
                var touches = Room(x, z);
                for (var dz = -1; dz <= 1 && !touches; dz++)
                    for (var dx = -1; dx <= 1 && !touches; dx++)
                        touches = Room(x + dx, z + dz);
                if (touches) inside.Add((x, z));
            }

        if (!quiet) Map(top, count, wall, outside, inside, sx, sz, box);
        if (!inside.Any(c => Room(c.X, c.Z)))
            return (null, "The walls don't go all the way round a room at the same height. The log has a map.");

        var bounds = new Rect(inside.Min(c => c.X), inside.Max(c => c.X), inside.Min(c => c.Z), inside.Max(c => c.Z));
        if (bounds.SizeX < 3 || bounds.SizeZ < 3) return (null, "That room is too small for a roof.");
        var wings = Wings(inside);

        // In world cells: the outer wall columns (next to the outside) keep their top cell for the gable ends.
        var edge = new Dictionary<(int, int), Voxel>();
        foreach (var (x, z) in inside)
        {
            var outer = false;
            for (var dz = -1; dz <= 1 && !outer; dz++)
                for (var dx = -1; dx <= 1 && !outer; dx++)
                    outer = outside[x + dx + sx * (z + dz)];
            if (outer) edge[(box.X + x, box.Z + z)] = cells[Index(x, 0, z)];
        }
        var footprint = new Footprint(Shift(bounds, box), top, inside.Select(c => (box.X + c.X, box.Z + c.Z)).ToHashSet(),
            wings.Select(w => Shift(w, box)).ToList(), edge);
        Note($"walls: from cell {aimed} up {climb} to the top; footprint {footprint}");
        return (footprint, "");
    }

    private static Rect Shift(Rect r, CellBox box) => new(box.X + r.MinX, box.X + r.MaxX, box.Z + r.MinZ, box.Z + r.MaxZ);

    /// <summary>
    /// Overlapping rectangles that cover the footprint, biggest first: an L gives its two wings, both running through the
    /// corner they share. Each cell offers its widest row stretched as far up and down as it goes, and its tallest column
    /// stretched sideways; the rectangle covering most of what's left is taken until all is covered.
    /// </summary>
    private static List<Rect> Wings(HashSet<(int X, int Z)> inside)
    {
        var candidates = new HashSet<Rect>();
        foreach (var (x, z) in inside)
        {
            int x0 = x, x1 = x, z0 = z, z1 = z;
            while (inside.Contains((x0 - 1, z))) x0--;
            while (inside.Contains((x1 + 1, z))) x1++;
            while (Row(z0 - 1)) z0--;
            while (Row(z1 + 1)) z1++;
            candidates.Add(new Rect(x0, x1, z0, z1));
            bool Row(int zz) { for (var xx = x0; xx <= x1; xx++) if (!inside.Contains((xx, zz))) return false; return true; }

            int a0 = z, a1 = z, b0 = x, b1 = x;
            while (inside.Contains((x, a0 - 1))) a0--;
            while (inside.Contains((x, a1 + 1))) a1++;
            while (Col(b0 - 1)) b0--;
            while (Col(b1 + 1)) b1++;
            candidates.Add(new Rect(b0, b1, a0, a1));
            bool Col(int xx) { for (var zz = a0; zz <= a1; zz++) if (!inside.Contains((xx, zz))) return false; return true; }
        }

        var left = new HashSet<(int, int)>(inside);
        var wings = new List<Rect>();
        while (left.Count > 0)
        {
            var best = candidates
                .Select(r => (Rect: r, New: left.Count(c => r.Contains(c.Item1, c.Item2))))
                .OrderByDescending(r => r.New).ThenByDescending(r => r.Rect.Area).First();
            if (best.New == 0) break;
            wings.Add(best.Rect);
            left.RemoveWhere(c => best.Rect.Contains(c.Item1, c.Item2));
        }
        return wings;
    }

    /// <summary>A top view of what was found: # wall top, o room, + a wall top that isn't round the room, . outside.</summary>
    private void Map(int top, int count, bool[] wall, bool[] outside, HashSet<(int X, int Z)> inside, int sx, int sz, CellBox box)
    {
        int minX = sx, maxX = 0, minZ = sz, maxZ = 0;
        for (var z = 0; z < sz; z++)
            for (var x = 0; x < sx; x++)
                if (wall[x + sx * z] || !outside[x + sx * z])
                    (minX, maxX, minZ, maxZ) = (Math.Min(minX, x), Math.Max(maxX, x), Math.Min(minZ, z), Math.Max(maxZ, z));
        log.Info($"walls: {count} wall-top cells at y {top}; map x {box.X + minX}..{box.X + maxX} (left to right), z {box.Z + maxZ}..{box.Z + minZ} (top to bottom): " +
                 "# wall top, o room, + wall top not round a room, . outside");
        var line = new StringBuilder();
        for (var z = maxZ; z >= minZ; z--)
        {
            line.Clear().Append($"walls:   z {box.Z + z,6}  ");
            for (var x = minX; x <= maxX; x++)
            {
                var i = x + sx * z;
                line.Append(wall[i] ? (inside.Contains((x, z)) ? '#' : '+') : outside[i] ? '.' : 'o');
            }
            log.Info(line.ToString());
        }
    }
}
