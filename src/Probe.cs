using System.Text;
using Kiln;

namespace AutoRoof;

/// <summary>
/// /roofprobe: logs the cells of the building piece the player aims at, layer by layer, so we learn the exact cell
/// patterns of the game's roof pieces. It reads only. The piece is every building cell connected to the aimed one
/// (edges and corners count) within <see cref="Reach"/> cells, so a piece standing on its own shows alone.
/// </summary>
internal sealed class Probe(Materials materials, Logger log)
{
    private const int Reach = 10;          // cells each way from the aimed cell: the game's largest roof piece is 10 across
    private const double MaxDistance = 40; // metres from the player to the aimed point

    public async Task Run(EntityId player, Aim aim)
    {
        try
        {
            await Read(player, aim);
        }
        catch (Exception e)
        {
            log.Warn($"probe: {e.GetType().Name}: {e.Message}");
            Chat.Tell(player, "Roof probe failed; the log says why.");
        }
    }

    private async Task Read(EntityId player, Aim aim)
    {
        if (aim.Problem != AimProblem.None)
        {
            log.Info($"probe: player {player.Value} sent no hit ({aim.Problem})");
            Chat.Tell(player, aim.Problem == AimProblem.Unavailable
                ? "This Kiln can't tell what you're aiming at. Try updating Kiln."
                : "Aim at a roof piece first.");
            return;
        }
        if (World.Position(player) is { } me && me.DistanceTo(aim.At) > MaxDistance)
        {
            log.Info($"probe: the aimed point {aim.At} is {me.DistanceTo(aim.At):0.#} m away");
            Chat.Tell(player, "That's too far away. Move closer.");
            return;
        }
        if (!Build.Available)
        {
            log.Info($"probe: Build is off: {Build.Status?.Detail}");
            Chat.Tell(player, "This Kiln can't read blocks here.");
            return;
        }

        // A point a little inside the surface is in the hit cell.
        var inside = new WorldPosition(aim.At.X - aim.NormalX * 0.1, aim.At.Y - aim.NormalY * 0.1, aim.At.Z - aim.NormalZ * 0.1);
        var hit = Build.CellOf(inside);
        var box = new CellBox(hit.X - Reach, hit.Y - Reach, hit.Z - Reach, 2 * Reach + 1, 2 * Reach + 1, 2 * Reach + 1);
        log.Info($"probe: player {player.Value} aims at {aim.At} (normal {aim.NormalX:0.##}, {aim.NormalY:0.##}, {aim.NormalZ:0.##}, " +
                 $"their game saw material {aim.Material}), cell {hit}, reading {box}");
        if (!await Build.Load(box))
        {
            log.Info("probe: the area didn't load");
            Chat.Tell(player, "That area isn't loaded. Try again.");
            return;
        }
        var cells = Build.Read(box);

        int Index(int x, int y, int z) => x + box.SizeX * (y + box.SizeY * z);
        bool InBox(int x, int y, int z) => x >= 0 && y >= 0 && z >= 0 && x < box.SizeX && y < box.SizeY && z < box.SizeZ;

        // The aimed cell, or a building cell next to it: the point can sit on a cell's edge.
        (int X, int Y, int Z)? seed = null;
        for (var d = 0; d <= 1 && seed is null; d++)
            foreach (var (dx, dy, dz) in Around(d))
            {
                var (x, y, z) = (Reach + dx, Reach + dy, Reach + dz);
                if (cells[Index(x, y, z)].IsBuilding) { seed = (x, y, z); break; }
            }
        if (seed is not { } s)
        {
            log.Info($"probe: no building cell at or next to {hit} (it holds {cells[Index(Reach, Reach, Reach)]})");
            Chat.Tell(player, "That isn't a building block. Aim at a roof piece.");
            return;
        }

        log.Info($"probe: the aimed block: {Describe(Build.BlockAt(Build.CenterOf(new CellPos(box.X + s.X, box.Y + s.Y, box.Z + s.Z))), materials)}");

        // Every building cell connected to it.
        var piece = new bool[cells.Length];
        var queue = new Queue<(int X, int Y, int Z)>();
        piece[Index(s.X, s.Y, s.Z)] = true;
        queue.Enqueue(s);
        int minX = s.X, minY = s.Y, minZ = s.Z, maxX = s.X, maxY = s.Y, maxZ = s.Z, count = 0;
        var touchesEdge = false;
        while (queue.TryDequeue(out var c))
        {
            count++;
            (minX, minY, minZ) = (Math.Min(minX, c.X), Math.Min(minY, c.Y), Math.Min(minZ, c.Z));
            (maxX, maxY, maxZ) = (Math.Max(maxX, c.X), Math.Max(maxY, c.Y), Math.Max(maxZ, c.Z));
            if (c.X == 0 || c.Y == 0 || c.Z == 0 || c.X == box.SizeX - 1 || c.Y == box.SizeY - 1 || c.Z == box.SizeZ - 1) touchesEdge = true;
            foreach (var (dx, dy, dz) in Around(1))
            {
                var (x, y, z) = (c.X + dx, c.Y + dy, c.Z + dz);
                if (!InBox(x, y, z) || piece[Index(x, y, z)] || !cells[Index(x, y, z)].IsBuilding) continue;
                piece[Index(x, y, z)] = true;
                queue.Enqueue((x, y, z));
            }
        }

        // A letter per material, most cells first; the fills seen.
        var byMaterial = new Dictionary<byte, int>();
        var byFill = new SortedDictionary<byte, int>();
        for (var i = 0; i < cells.Length; i++)
        {
            if (!piece[i]) continue;
            byMaterial[cells[i].Material] = byMaterial.GetValueOrDefault(cells[i].Material) + 1;
            byFill[cells[i].Fill] = byFill.GetValueOrDefault(cells[i].Fill) + 1;
        }
        var letters = byMaterial.OrderByDescending(m => m.Value).Select((m, i) => (m.Key, Letter: (char)('A' + Math.Min(i, 25))))
            .ToDictionary(m => m.Key, m => m.Letter);

        var (sizeX, sizeY, sizeZ) = (maxX - minX + 1, maxY - minY + 1, maxZ - minZ + 1);
        log.Info($"probe: the piece has {count} cells in {sizeX} x {sizeY} x {sizeZ} (x, y up, z), " +
                 $"cells x {box.X + minX}..{box.X + maxX}, y {box.Y + minY}..{box.Y + maxY}, z {box.Z + minZ}..{box.Z + maxZ}" +
                 (touchesEdge ? $"; it reaches the edge of the {box.SizeX}-cell read, so it may be cut off or joined to other blocks" : ""));
        foreach (var (material, letter) in letters)
            log.Info($"probe:   {letter} = material {material}, {materials.NameOf(material)}: {byMaterial[material]} cells");
        log.Info($"probe:   fills: {string.Join(", ", byFill.Select(f => $"{f.Key} x{f.Value}"))}");
        log.Info("probe:   . air, # terrain, + a building cell not joined to the piece. Rows: z from high to low; columns: x from low to high");

        var showFills = byFill.Count > 1;
        var line = new StringBuilder();
        for (var y = minY; y <= maxY; y++)
        {
            var inLayer = 0;
            for (var z = minZ; z <= maxZ; z++)
                for (var x = minX; x <= maxX; x++)
                    if (piece[Index(x, y, z)]) inLayer++;
            log.Info($"probe: layer {y - minY + 1} of {sizeY} (y {box.Y + y}): {inLayer} cells");
            for (var z = maxZ; z >= minZ; z--)
            {
                line.Clear().Append($"probe:   z {box.Z + z,6}  ");
                for (var x = minX; x <= maxX; x++)
                {
                    var v = cells[Index(x, y, z)];
                    line.Append(piece[Index(x, y, z)] ? letters[v.Material] : v.IsBuilding ? '+' : v.IsAir ? '.' : '#');
                }
                if (showFills)
                {
                    line.Append("   fills ");
                    for (var x = minX; x <= maxX; x++)
                        line.Append(piece[Index(x, y, z)] ? $"{cells[Index(x, y, z)].Fill:x2} " : "-- ");
                }
                log.Info(line.ToString());
            }
        }

        var names = string.Join(", ", letters.Keys.Select(materials.NameOf));
        Chat.Tell(player, $"Roof probe: {count} cells, {sizeX} x {sizeY} x {sizeZ}, {names}. The pattern is in the log.");
    }

    /// <summary>Kiln's facts about one block, for the log.</summary>
    public static string Describe(BlockQueryResult q, Materials materials) => q.Info is { } b
        ? $"{b.Kind} {materials.NameOf(b.Material)} (material {b.Material}, fill {b.Fill}), {b.Provenance}, hardness {b.Hardness?.ToString() ?? "?"}, " +
          $"health {b.Health?.ToString() ?? "?"}, damage {b.Damage?.ToString() ?? "?"}"
        : $"none ({q.Reason})";

    /// <summary>The 26 neighbours of a cell (d = 1), or the cell itself (d = 0).</summary>
    private static IEnumerable<(int, int, int)> Around(int d)
    {
        if (d == 0) { yield return (0, 0, 0); yield break; }
        for (var dz = -1; dz <= 1; dz++)
            for (var dy = -1; dy <= 1; dy++)
                for (var dx = -1; dx <= 1; dx++)
                    if (dx != 0 || dy != 0 || dz != 0) yield return (dx, dy, dz);
    }
}
