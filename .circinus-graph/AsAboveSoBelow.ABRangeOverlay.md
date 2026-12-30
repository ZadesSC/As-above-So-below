---
class: AsAboveSoBelow.ABRangeOverlay
file: Source/V2/ABRangeOverlay.cs
code: cddc9cc64900
---
Works out which cells of the viewed floor belong in a range outline, for weapons and jump packs, when the caster may stand on another floor. Each cell is judged as the cell a click there goes to (ABCombatAbilities.TryPreviewCell, shared with the Skip and Flameball outlines), with the same solver the shot or jump uses, so outline and click must agree; over Space down to the lowest floor the click stays on the viewed floor. The list ReachSet returns is the cache itself: draw it, do not keep or change it. Only one outline is cached, so several shooters targeting at once rebuild theirs every frame; the key includes whether the player is targeting, because a click passes over planned work only then. At most 8000 cells on other floors are tested, and an outline with more is cut short at its outer edge. ABShaft's counters are put back after a paint, or the combat report would count outline cells as shots.
