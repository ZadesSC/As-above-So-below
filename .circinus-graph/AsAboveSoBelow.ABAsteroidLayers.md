---
class: AsAboveSoBelow.ABAsteroidLayers
file: Source/V2/ABAsteroidLayers.cs
code: 3378761e3d87
---
Fills the floors above and below an asteroid's surface with vacstone during the carve, each floor smaller than the one next to it. In space nothing else fills those floors, so a map skipped here has open space on them. It uses ABOrbitRules.IsAsteroid, the same rule that allows floors below, which covers vanilla's orbital item stash and modded asteroids that use GenStep_Asteroid. The footprint is read from the surface's vacstone terrain, not its walls, so caves and ruins do not cut tunnels through every floor.
