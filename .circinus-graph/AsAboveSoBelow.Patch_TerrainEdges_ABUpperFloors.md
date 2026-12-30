---
class: AsAboveSoBelow.Patch_TerrainEdges_ABUpperFloors
file: Source/V2/Patch_TerrainEdges_ABUpperFloors.cs
code: 0b136967b4e3
---
Turns off vanilla's space-map rock borders and the asteroid underside on floors above the ground, where the mod draws its own rock lip and edge lines. The ground and basements keep vanilla's. It stands down with ABGuard.Rendering, in which case edges upstairs would be drawn twice.
