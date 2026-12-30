---
class: AsAboveSoBelow.ABFloorPlan
file: Source/V2/ABFloorPlan.cs
code: 09444016f8c5
---
Turns the player's floor defaults into counts for a tile and keeps them within the limit (7, or 16 when allowed). CountsFor gives no floors for a space start the mod does not support, and no floors below in space except on an asteroid (ABOrbitRules.AllowsFloorsBelow). Normalize favours floors above: when both do not fit, the count below shrinks. PlanetTile.Invalid means an ordinary ground colony. Map previews and real generation both use CountsFor and must agree, or a preview is sized wrong.
