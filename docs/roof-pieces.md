# The game's roof pieces, cell by cell

Read with /roofprobe on 8 December 2026 (Kiln 0.2.0-dev.32.29), Roof Tiles Block (material 159), and a 4 m straight roof
in Desert Shingle Roof Block (200), which had the same pattern.

- **One cell thick.** Every roof piece is a sheet with exactly one cell per column (x, z), at the column's height.
  Neighbouring cells touch only at edges, never at faces. The game's mesh draws that staircase as a slope.
- **Fill 0.** Every roof cell has fill 0 (paint 0), in both materials.
- **45° only.** The height rises one cell for each cell inward.
- **The height is the distance from the eave.** Every piece is `height = steps from the nearest low edge`:
  - straight: from one edge;
  - ridge: from the two long edges, so an even span has a ridge two cells wide at the top;
  - ridge end and hip peak: from three and four edges (rings);
  - outer corner: the nearer of two edges; inner corner: the farther of two.

| Piece | 2 m | 4 m |
|---|---|---|
| Straight | 20 cells, 4 wide x 5 deep x 5 high | 72, 8 x 9 x 9 |
| Ridge (top straight) | 24, 4 x 6 x 3 | 80, 8 x 10 x 5 |
| Ridge end | 30, 5 x 6 x 3 | 90, 9 x 10 x 5 |
| Hip peak | 36, 6 x 6 x 3 | 100, 10 x 10 x 5 |
| Outer and inner corner | 25 each, 5 x 5 x 5 | 81 each, 9 x 9 x 9 |
| Flat | 16, 4 x 4 x 1 | 64, 8 x 8 x 1 |

A 4 m straight piece is 9 cells deep and 9 high, one more than its 8-cell size, so two pieces in a row share a column.
The gable-wall triangle wasn't probed.

## Removing with the hammer

The hammer's right-click doesn't remove cells: it removes the piece under the cursor, which it finds by the piece's
snapping box, a game object the game makes for each piece placed with the hammer. Logged on 8 December 2026
(`NetworkCursor`): over a hand-placed roof piece the server's cursor hovers a `SnappingBox` (dismantle `PickUp`, flags
`IsBlueprintSelected, IsDismantleAllowed`); over cells Kiln wrote it hovers nothing, so the game shows no "Remove" and sends
no request. Kiln reports both kinds of cell the same (`Build.BlockAt`: building, player-placed, fill 0, same hardness),
and has no call to make a snapping box.

So the mod removes its own roofs (Shift+X). Each roof it builds is kept in the world's mod data (`WorldData`, key
`roof-<guid>`): the cells written and what was paid. Shift+X finds the record holding the aimed cell (or a cell next to
it). A roof of this session is taken back through Kiln's journal (`UndoEntry`), as Ctrl+Z does; an older one is written to
air, unjournaled, only where the world still holds what was written, with that share refunded.
