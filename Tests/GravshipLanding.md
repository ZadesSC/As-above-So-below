# Stacked gravship landing

Use the [membership configuration](GravshipMembership.md) with the rendered 1.7 runner, adapter `Tests/GravshipFloors.cs` and case `floors.gravship.landing`. Give each run its own tag. Parameters are strings.

| Route | Parameters |
| --- | --- |
| New settlement | `{"rotation":"2"}` |
| Upper equipment only | `{"rotation":"1","abandon":"true","propulsion":"true"}` |
| Two successive settlements | `{"rotation":"1","journey":"true"}` |
| Upper equipment and [passengers](GravshipTransport.md) | `{"rotation":"3","abandon":"true","propulsion":"true","passengers":"true"}` |
| New settlement with extended surface reservation | `{"rotation":"0","longWing":"true"}` |
| Existing colony | `{"rotation":"3","existing":"true"}` |
| Existing colony, then abort | `{"rotation":"0","existing":"true","abort":"true"}` |
| Open orbit | `{"rotation":"0","TO":"open"}` |
| Open orbit rendering | `{"rotation":"0","TO":"open","abandon":"true","renderOrbit":"true"}` |

Run the ground cases with rotations 0 through 3 to cover different final orientations. The abort and orbit cases confirm the default marker in its original orientation. For a single-deck control use `floors.gravship.surface` and the anchored capacity setup. The [in-flight checkpoint](GravshipTransport.md) is a separate case.

The adapter starts after the ritual, uses console targeting, and simulates enabled GUI buttons. Odyssey runs the flight, marker and landing controller with cutscenes disabled. The manual tests call the move designator’s own validation and designation methods. The checkpoint follows landing. Assert the identities and locations of passengers, cargo, upper thruster, areas and stockpiles again after reload.

The anchored source has 100-cell floors. The destination settlement has 150-cell floors and a basement. The ship has 250 foundation cells in 178 projected columns. On ground each orientation must reject an upper roof with its level, allow a roof beneath the upper-only wing, reject a non-surface anchor and reject the map corners. A silver stack below the wing must remain stationary without a surface foundation.

- Generation injects sandstone and a thick roof two cells outside the upper deck after carving, and a thick roof on its wing. Check both before and after the deferred native clear passes. A replacement roof placed after generation must prevent confirmation while preserving the marker.
- The long-wing case temporarily adds a 26×7 surface extension to the foundations and occupied rectangles during Odyssey’s reservation step. The adapter requires an actual surface lump cell outside the extended two-cell margin and beyond the upper deck’s maximum possible reach. It bounds that reach using the first 360 radial offsets from which Odyssey trims its lumps. Before each floor’s clear pass it plants sandstone and a thick natural roof in that column. Both must disappear on the surface and survive on +1. The marker and flight use the original ship.
- The existing colony has its own upper obstruction before arrival. Check that it survives, remove it, retry, and place the ship. A separate colony with no upper floor tests refusal before departure. The abort case checks Back, then a second abort, confirmation, and the resulting map.
- The selector checks the minimum against zero configured upper floors and forces an invalid count through the callback as a negative control. A synthetic seven-upper-floor request checks the one-trip limit and performance warning flag without creating a tall map.
- Open orbit and stations have no basement. Check that the surface is band 0 and deck +1 is band 1 at landing and after reload. The saved ground preference stays at one basement. Orbit checks automatic placement separately from manual placement. The latter still requires contact with land. The non-surface blocker rectangles constrain the anchor. The actual upper roof must still block confirmation.
- The rendering case samples the lower red tank in five screenshots. It checks the direct view, the view through space after a full reach rebuild, a temporary opaque upper deck, the reopened view after an incremental update, and fog on the lower deck. It restores the original terrain and fog before the standard landing and reload checks.
- For the station debris regression, run `floors.gravship` with `{"TO":"station","renderDebris":"true"}` and native rendered frames. The adapter follows finalized Odyssey debris through 0 → +1 → 0, pan and zoom, and checks that lower-floor captures exclude the debris. A temporary surface deck must hide the scrap from +1. PNG pairs with the sampled mesh enabled and disabled isolate its pixels from the moving planet. Run the same parameters with `floors.gravship.surface` for the single-floor control. Both cases check regenerated debris vertices after reload.

All ground cases check that Odyssey packs the active upper thruster and rotates it in the landing preview. The upper equipment case puts the only console, large tank and thruster on +1. It breaks and repairs the thruster using native breakdown methods, waits for a shield generator to charge from a gravcore power cell, and launches via the upper console. At arrival check the packed pilot console, thrust direction and magnitude, fuel cost, shield power connection and the projected exhaust cells in all four orientations.

Check the rotated equipment after landing and reload. The surface deck beneath the exhaust must allow thrust. After reload, add upper substructure in the exhaust and remove it, calling the thruster’s rare tick after each change. Range must drop to zero and return. Despawn the upper tank and check both fuel and capacity drop to zero. Inspect `propulsion.png` for the landed upper deck in the equipment-only run. With passengers, the adapter checks the stacks immediately after landing and skips the extra camera frames. This checks shield charging and power continuity only. Shield activation, interception and piloting jobs are outside this case.

For generated stacked destinations the adapter observes the real upper natural-rock pass. Room updates must be enabled when Odyssey evaluates roof removal, and the updater must return to its entry state after deferred clearance. Check the game log for disabled region updater warnings as well as the semantic assertion. Existing colonies skip generation.

Set `abandon=true` for a new ground or open-space landing without an anchor. This isolates destination clearance from the retained source vacuum rebuild in #273. Anchored runs accept that vanilla error as a known game error. Validate the destination after source removal. This fixture expects the configured 150-cell settlement width on ground and Odyssey’s ship-sized 100-cell width in open space.

## Two successive settlements

Use `journey=true` alone with rotation 1. This enables upper equipment and removes the source anchor. The first trip starts after the ritual, lands facing east and uses one upper floor. After checking the landed ship and cooldown, the adapter expires the cooldown, sets the upstairs passenger’s Intellectual skill to 20 and chooses the pilot console’s float menu option. The pawn must reach the interaction cell and open the launch dialog. Assign the surface colonist as crew and press Begin. Check the new pilot and both occupants at the abandonment warning. The adapter records vanilla’s launch quality and negative outcome roll, then clears the negative outcome for this trip so random landing damage cannot disable the only thruster during the equipment checks. The separate breakdown and repair checks still run before the first departure.

The second trip uses the same ship, keeps its heading and accepts the default two upper floors on another new tile. Check the fresh floor prompt, Back action, fuel consumed on each leg, equipment links, crew and cargo positions, areas, stockpiles and final reload. Inspect `ritual.png`, `again-prompt.png` and `arrival.png`. This case exercises piloting on the upper deck with a crew member already on the surface deck. It does not test boarding from outside the ship.

## Cargo and exclusions

Use `{"cargo":"true","abandon":"true","rotation":"1"}` for a new ground settlement. Omit `abandon` to retain the anchored source and check the original bed and shuttle there by ID. The fixture directly places a potted rose, blood and linked shelves at matching coordinates on both decks. The upper deck also carries a wall blueprint, a partially worked frame and a wall lamp outside the hull. A bed crosses the hull boundary. A shuttle sits entirely aboard but its Def excludes it from transport. Only the bed should appear in Odyssey’s partial-building warning.

Check packed membership, then check the rotated positions, identities, lamp support, shelf settings and clipped zones after landing and reload. Odyssey deletes the entire original zone when transferring its covered cells. The stockpile and growing zone each keep just one cell. The checkpoint is on the landed map because this version of Odyssey cannot construct `MoveableGrowZone` on an in-flight reload. This case does not exercise bills.

## Orbital destination controls

Run `floors.gravship` with `{"TO":"station"}` to check the station quest, surface landing and upper landing blocker. Use `{"TO":"asteroid"}` to check that a destination with rock still gets floors below the surface.

For `{"TO":"station","LINK":"Ladder","OCCUPIED":"true"}`, the fixture adds a platform on +3 after the ship lands. Removing a link down to +2 tests the isolated temporary bridge without requiring a basement. Omit `OCCUPIED` to build from +2 in both directions, down to +1 and up to +3.
