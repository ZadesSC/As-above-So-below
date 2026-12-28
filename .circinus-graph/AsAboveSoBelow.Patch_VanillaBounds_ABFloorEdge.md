---
class: AsAboveSoBelow.Patch_VanillaBounds_ABFloorEdge
file: Source/V2/ABFloorGenScope.cs
code: e6fbee6c18b7
---
Ends the map at the floor's edge for the vanilla code that sizes ruins, shrines, archean soil, caves and road exits by the map's bounds. It swaps ClipInsideMap and InBounds for versions that use ABBandScope.Rect while FloorIsMap is set for that map, and behave as vanilla otherwise. Two targets are compiler generated methods found by name, so a game update can break the lookup. A new step that measures the map's bounds has to be added to TargetMethods.
