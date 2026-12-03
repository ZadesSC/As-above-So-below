# Cross-floor psycast targeting

Royalty primary targets use the existing verb rules. Royalty second targets measure from the selected pawn or item. Skip keeps its route through an opening, its existing arc range budget, and its native landing checks. A destination with sight disabled uses straight-line distance between the floors if it declares a positive range. Word of Love leaves both range and sight unrestricted for its second pawn and still applies the game's eligibility rules.

Royalty approach casts use the game's touch reachability check and casting job. A reachable pawn on another floor can be approached by stairs. A disconnected pawn gets the game's usual rejection. VEF approach jobs keep their normal walking and interaction toils and require arrival on the target's floor before the cast can start.

Local targeters use the same cursor resolution as the rest of the map. Over open air the cursor descends to the first surface this column shows. Solid terrain, covering buildings and fog determine that visible surface. The targeting preview and the click use the resolved cell.

Vanilla Expanded Framework local ranged abilities use straight-line distance between the caster and each candidate, including both stages of Vanilla Psycasts Expanded Skip. This combines the horizontal distance in the floor layout with two cells of height per storey. That distance governs the same strict minimum and maximum regardless of the sight setting. When required, sight follows a straight ray through an opening. VEF retains its original target parameters and ability extension checks. The cross-floor portion of the range preview shows geometry. The targeter applies the remaining rules to the selected target.

The VEF integration includes manual selectors with explicit target parameters, which VEF calls mode `None`. VPE Transmutation uses its own item selector and cross-floor sight. Its native value checks and item exclusions still apply.

The shared local area selectors in Royalty and VEF gather targets on the selected floor. Chain Bolt searches for bounces on the impact floor, using VEF's normal hostility and eligibility rules. Killskip's automatic follow-ups search the arrival floor. Frost Ray's damage follows the portions of the ray that have actually travelled on each floor. World, weather and self casts use their original scope.

The optional VEF patches recognize the shared local validator in the tested RimWorld 1.7 build. Unrecognized validator instructions use the framework's own behavior. Other abilities with custom targeting, damage or movement logic may still need individual verification.
