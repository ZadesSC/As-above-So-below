---
class: AsAboveSoBelow.ABOrbitRules
file: Source/V2/ABOrbitRules.cs
code: 7bf0e96cd7af
---
Answers what the mod may do on a tile or map in space. AllowsFloorsBelow is the one rule for floors below: always on the ground, in space only when the map parent on the tile generates an asteroid (any GenStep_Asteroid in its generator or site parts). An empty orbit tile has no map parent and gets none. ABFloorPlan, both gravship paths and ABAsteroidLayers share this rule, so a map never gets floors below that nothing fills with rock. StartsInSpace and SupportsStart are for the new game screen, where the start tile may not be picked yet and the scenario's forced map decides.
