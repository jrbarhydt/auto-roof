# Auto Roof

An Enshrouded mod for [Kiln](https://github.com/frostdev-ops/kiln). Build a whole roof over a building at once.

In build mode, pick any roof piece in the Construction Hammer and a roof material, aim at the top of a wall and press **Shift+R**. The mod finds the walls around the room and roofs them in one go, in the material you picked.

While you aim, a see-through preview shows the roof (blue) and the wall it adds under the roof's ends (amber).

| Key | What it does |
|---|---|
| Shift+R | Build a roof over the walls you aim at |
| Ctrl+R | Switch the style: gable, hip or shed |
| Ctrl+P | Switch the pitch: 45° (as the game's roofs), low or steep |
| Ctrl+Z | Take back your last roof and get its blocks back |
| Shift+P | Show or hide the preview |
| Shift+X | Remove the roof you aim at and get its blocks back |

- **Gable:** two slopes meeting at a ridge along the long side. The end walls are built up to the roof in their own material.
- **Hip:** four slopes. On a square room it's a pyramid.
- **Shed:** one slope, rising from the wall you aim at.

The walls must have the same height all round. Any outline of straight walls works (a rectangle, an L, a T): each wing gets its own roof and they meet in valleys. On an L or a T, a shed roofs only the part you aim at, such as a lean-to against the house. The hammer's right-click can't remove blocks of a roof the mod built; use Shift+X, which also works after a restart. It removes only what the mod built, gable ends included; blocks you changed since stay. The keys work in build mode only, while a roof piece is in the hammer. You can change them in the Kiln menu (Insert), Keys tab.

## Settings

In the Kiln menu (Insert), or in `auto-roof-client.json` in Kiln's config folder:

- How far the eaves reach out past the walls (2 blocks to start with), and whether they carry the roof's slope straight on (on) or end a set number of blocks below the wall top: fewer gives a flared eave, more a skirt.
- How far a gable or shed roof reaches past its end walls (1 block).

## Cost

Each block of roof costs one block of its material, as with the game's own roof pieces, taken from your bag first and then the base's Magic chests. Blocks already in the way (a chimney, say) are left as they are and cost nothing. Taking a roof back gives its blocks back.

Roofs are built inside a base only. You need the server's right to edit bases, and Kiln's protected areas keep strangers out. In Kiln's creative mode, roofs are free.

## Commands

- `/roof [gable|hip|shed] [45|low|steep] [out] [down] [overhang]`: the same, from chat.
- `/roofundo`: take back your last roof.
