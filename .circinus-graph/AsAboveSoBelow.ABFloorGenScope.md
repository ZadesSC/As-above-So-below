---
class: AsAboveSoBelow.ABFloorGenScope
file: Source/V2/ABFloorGenScope.cs
code: e23c5c73ec50
---
Lets vanilla generation steps run on one floor as if it were the whole map. It arms ABBandScope with FloorIsMap and gives MapGenerator blank elevation, fertility, cave and used-rectangle data; Dispose restores all of it, so always use it in a using block. MakeUnderground also swaps in the tile, generator def, rock and biome of a vanilla underground map and suspends Geological Landforms. ABBandScope does not nest, so never open one while a scope is armed. Set ABBandScope fields such as LumpCells after the constructor and again after MoveTo, because popping the scope clears them.
