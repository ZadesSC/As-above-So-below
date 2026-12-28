---
class: AsAboveSoBelow.HolstersCompat
file: Source/Compat/HolstersCompat.cs
code: fe913bc2383d
---
Gives weapons drawn by Holsters the pose their pawn has on stairs, ladders and elevators, which it reads from ABStairAnim. Holsters places weapons around SilhouettePos, which is a frame old and on arrival still lies on the other floor, so the pose matrix moves them from there to the current draw position. The pose is kept in statics set per pawn, which works only because Holsters draws on the main thread. Install must run after all static constructors, since it also removes Progression: Verticality's broken patch for the same thing; drop that part once Verticality has removed it.
