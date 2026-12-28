---
class: AsAboveSoBelow.PlaceWorker_ABLinkApproach
file: Source/V2/PlaceWorker_ABLinkApproach.cs
code: fc175dc6daec
---
Checks where stairs, ladders and elevators may be placed: a pawn must be able to walk in from a straight side, and the landing on the other floor must be free. The landing rules are ABLinkLanding's, the same ones used when the link is built, and only explored cells are checked, so unexplored ground gives a hint and no refusal. DrawGhost outlines the cells to walk in from and marks blocked landing cells in red on the floor being viewed. The message at the pointer stands on a dark box, because red text is hard to read on pale floors. The art of a link can reach past its cells: that comes from the draw offsets in AB2_Stairs.xml, which are exported from the link tagger tool and must not be changed here.
