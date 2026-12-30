---
class: AsAboveSoBelow.ABGroundSteps
file: Source/V2/ABGroundSteps.cs
code: d3c552e465f5
---
Runs the vanilla steps that belong to the ground alone (roads, caves, cave hives, large ruins, archean trees) with the ground floor as the whole map. The prefix arms ABBandScope only when no scope is active, and the finalizer pops only what it armed. Terrain writes past the floor's edge are deliberately not guarded, because vanilla repeats some writes until they hold; those rows are rebuilt later. FloorSize and OnFloor serve the road, cave and tree count patches in the same file, and FloorSize also answers during play for the anima tree incident.
