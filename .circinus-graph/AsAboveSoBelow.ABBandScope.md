---
class: AsAboveSoBelow.ABBandScope
file: Source/V2/ABBandScope.cs
code: 9550087cef4b
---
The static switch that confines vanilla placement to one floor's rectangle while a generation step runs; the patches in this file and several others read it. Scopes do not nest: a Push while one is armed logs an error and keeps the first, though each Push still needs its Pop. Pop clears every option, so FloorIsMap and LumpCells must be set after Push. Always check AppliesTo(map), because Map Preview generates other maps on a background thread. FloorIsMap goes further than the rectangle: steps then take the floor's centre and edges for the map's.
