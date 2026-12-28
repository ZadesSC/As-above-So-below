---
class: AsAboveSoBelow.ABFloorCover
file: Source/V2/ABFloorCover.cs
code: 714f593639f2
---
Keeps vanilla's snow and pollution steps to one floor at a time. The patch confines the map's own pass to the ground, and ABBandDressing calls Run for each upper floor once it is made; basements get neither. Run repeats the steps ABBandDressing captured, with a seed per floor and a catch per step. It sets FloorIsMap because vanilla places pollution by distance from the map's centre. The floor number in its error is the internal band index, not the number the player sees.
