---
class: AsAboveSoBelow.Patch_ShootLine_ABMissStaysInBand
file: Source/V2/ABCombatV2.cs
code: dc74a663a744
---
Keeps wild misses on the floor of the target. For a shot between floors the prefix moves the start of the line to where it enters the target's floor, so vanilla scatters along the real direction; the postfix clamps a result that left the floor. The prefix never skips vanilla, so it is rightly void, although the linter flags it. At a ledge the entry can be the target itself, which would leave no direction, so the muzzle's column is used there. The prefix swallows errors and leaves the line as vanilla had it; an error in the postfix trips ABGuard.Combat.
