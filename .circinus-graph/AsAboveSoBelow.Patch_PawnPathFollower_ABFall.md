---
class: AsAboveSoBelow.Patch_PawnPathFollower_ABFall
file: Source/V2/ABFalling.cs
code: 9d73df76ca07
---
Makes a pawn that starts to walk while over an opening fall, where vanilla would move it to a walkable cell. It catches pawns that got there in a way ABFalling.Settle did not see. When the pawn falls it answers false, since the path being started belonged to the job the fall ended. If there is nowhere to land, vanilla's own recovery runs.
