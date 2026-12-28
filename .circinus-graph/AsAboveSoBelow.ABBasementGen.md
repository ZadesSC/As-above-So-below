---
class: AsAboveSoBelow.ABBasementGen
file: Source/V2/ABBasementGen.cs
code: b2736874bbe9
---
Makes one basement floor from the steps vanilla uses for underground maps, inside an ABFloorGenScope with the basement's own biome. The shape steps run at the map's origin and MoveTo then shifts their grids to the floor, because Biomes! Core scales coordinates from the map's centre. Each step has its own seed and its own catch, as in vanilla's MapGenerator, so one failing step does not cost the rest. Ruins cannot be built in fog, so the fog bits are lifted directly and put back; FogGrid.Unfog would mark every rock as seen. With caves false the same steps run without the cave worker, which gives solid rock.
