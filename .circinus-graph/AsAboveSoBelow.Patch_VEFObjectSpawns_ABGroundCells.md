---
class: AsAboveSoBelow.Patch_VEFObjectSpawns_ABGroundCells
file: Source/Compat/VEFObjectSpawnCompat.cs
code: 7c32d7823911
---
Vanilla Expanded Framework scatters its ObjectSpawnsDef things, such as vehicle wrecks, over every cell once a map is made. This refuses cells in basements, in the gaps between floors, on open air, rooftops and wall tops, which leaves the ground and the mountain tops above it. The target is found by name and Prepare skips the patch without VEF. It only turns a yes into a no.
