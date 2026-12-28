---
class: AsAboveSoBelow.ABUpperOre
file: Source/V2/ABRockOreGen.cs
code: 168f2fc50226
---
Puts ore into the rock of an upper floor, called once per floor by ABSkyBandGen after its walls stand. The target is the ground floor's own share of ore in its rock, placed by vanilla's lump step inside an ABFloorGenScope with ABBandScope.LumpCells limiting it to the new walls. Other mods patch that lump step, so any error is logged and the carve goes on; without the catch one error would end the carve of the whole map. Do not trip ABGuard.LevelGen there: ABBandedGeneration asks that switch before digging basement caves, so later maps would get solid basements until a reload. The target is only checked between lumps, so on a tiny peak one lump can exceed the share. It draws from the carve's shared random stream, so what it rolls shifts what is generated after it.
