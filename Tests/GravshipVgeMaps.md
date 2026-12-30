# Vanilla Gravship Expanded maps

Run `Tests/GravshipVgeMaps.cs` on the 1.7 rendered runner with all expansions, Harmony, Vanilla Expanded Framework, Vanilla Gravship Expanded Chapter 1 and Chapter 2, then this mod. Reference Harmony and this mod's assembly. Allow 9000 native ticks and 480 seconds of native frames. The runner marks a run invalid if the framework mod's folder still has `System.Buffers.dll`, which the game supplies itself. Remove it from a private copy.

The ship has a 13x13 ground deck and a 9x9 upper deck that hangs one cell over its edge.

| Case | Parameters |
| --- | --- |
| `floors.gravship.vge.sweep` | `LIST`: map names joined by `+`. `~n` picks another tile, and for `VGE_DerelictGravship` one of its four threats. Optional: `below=1` for maps with a basement. |
| `floors.gravship.vge.flight` | `TO`: one map name. Optional: `sample`, `decks=1` for the ground deck alone, `tiled=true` for floors on that deck, `floors=false` with `decks=1` for a map without floors. |
| `floors.gravship.vge.relaunch` | Optional: `anchor=false` to refuse the launch at the confirmation instead. `block=engine` with `decks=1`, or `block=tank` with `decks=1`, puts the wall over that building. `block=optimizer` does so with a fuel optimizer, and `full=true` keeps the tanks full. `gravlift=true` launches with a gravlift on 30 fuel. |
| `floors.gravship.vge.emergency` | Optional: `block=none` for no wall, `block=optimizer` for a fuel optimizer under it, `block=engine` with `decks=1` for a wall over the edge of the engine. `cutscene=true` plays the takeoff. |
| `floors.gravship.vge.fields` | None. |

The sweep generates each map for the ship twice, without floors and then with them. With floors, the map must have a floor for each deck, keep its buildings and creatures on the ground floor, have room for the whole ship, keep the wreck's shuttle pad two cells inside the ground floor's edges, and log no kind of error that the run without floors did not. Errors go to the `vge-errors` events instead of the log. The `vge-map` events record how many cells the suggested spot refuses and how much of the map is free.

The flight goes through the pilot console, the destination picker and the landing marker. It checks both decks and both people after landing, then both decks after 120 ticks and after a reload. If the suggested spot is refused it moves the marker to the nearest one that fits.

The relaunch starts at the pilot console of a ship that has flown before, with a wall on its roof. Vanilla Gravship Expanded asks for the destination before the ritual. The world map must open every time, the last confirmation must warn about the wall, and the ship must fly to the chosen tile without the blocked cell. With the engine or a needed fuel tank blocked, the launch must be refused with vanilla's reason. A ship that leaves its fuel optimizer behind must have, and pay, the full price. A gravlift launch costs 20 fuel, so it must still go.

The emergency case uses the pilot ability that takes off at once, with no confirmation. The ship must leave the blocked cell behind and pay the price of what remains. With the engine blocked, the ability must refuse and the ship must stay.

The fields case checks how far the extender, amplifier and dilutor reach on each floor, and where an extender may be placed.

Vanilla Gravship Expanded makes its attack maps when the attack starts, before any ship goes there: `VGE_ActiveWarplatform`, `VGE_ActiveSalvagerStation`, `VGE_ActiveEnemyGravjumper`, `VGE_ActiveOrbitalCluster` and `VGE_ActiveEnemyGravship`. This mod gives them the floors of the player's tallest gravship and no more. The flight starts those attacks through the mod's own code. It waits for the enemy's ship to land, where the attack has one. The sweep generates the same maps for the ship instead, which does not happen in play.

`VGE_EmptySpace` comes from a developer tool. Include it in the sweep only.

## Known results

Checked on 26 December 2026 with RimWorld 1.7.5041.

- `VGE_ActiveSalvagerStation`, `VGE_ActiveOrbitalCluster`, `VGE_ActiveEnemyGravjumper`, `VGE_ActiveEnemyGravship` and `VGE_SalvagerStronghold` log errors from Vanilla Gravship Expanded, with or without floors, so those flights fail even when the ship lands. A crash landing with `tiled=true` does too.
- On one of its derelict gravship layouts, Vanilla Gravship Expanded finds no walkable cell next to the hull. It then puts the shuttle pad anywhere in open space, and warns "No walkable ground reachable from the shuttle landing pad". It does the same without floors.
- Vanilla Gravship Expanded suggests a landing spot without checking the ship's size, so the marker can start partly off the map.
- A run can be marked invalid by `Could not resolve reference` warnings about pawns left over from the start of the game. Run it again.
