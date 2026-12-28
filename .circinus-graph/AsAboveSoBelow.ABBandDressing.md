---
class: AsAboveSoBelow.ABBandDressing
file: Source/V2/ABBandDressing.cs
code: fe7084a08a36
---
Repeats the map's own decoration steps (geysers, chunks, debris, mutators, plants, snow, pollution) on every floor but the ground. CaptureSteps stores the map's step list before generation; ABBasementGen and ABFloorCover read the same list. It leaves out site steps but not steps vanilla drops later through preventsGenSteps, so a cancelled step can still run on other floors. Eligible decides what repeats: known scatterer types or steps with ABBandScatterExtension, never junk, item scatterers or those near the start or centre. Dress must run after the gaps between floors exist and before the basements are fogged again.
