---
class: AsAboveSoBelow.ABFloorPlants
file: Source/V2/ABFloorPlants.cs
code: c7b56dad2e9e
---
Gives every floor except the ground its own vanilla WildPlantSpawner, so plant numbers and species are right for each floor. OnFloor swaps the floor's spawner in as the map's while it works, and ReadFloor rewrites vanilla's reads of map size, biome, regions and plant counts to answer for that spawner's floor. Plant counts per floor are kept by the Plant spawn and despawn patches, so anything that bypasses those makes them drift. The ground is planted before the gaps between floors exist, so its regions run into the next floors and TryCut counts only the ground's part (from merryck-wb's PR #10). Never combine it with another patch that ticks plants per floor: they would regrow several times too fast.
