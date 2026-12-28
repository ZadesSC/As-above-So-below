---
class: AsAboveSoBelow.Dialog_ABSettlementFloors
file: Source/V2/ABCaravanFloors.cs
code: bd25bffe7118
---
Asks how many floors a new settlement gets when a caravan settles on an empty ground tile. ABCaravanFloors opens it from its prefix on vanilla's Settle, after vanilla's own warnings, and runs Settle again with the chosen counts once the player confirms. It starts from ABFloorPlan.Defaults and changes neither the save's default floors nor the settings. The rows come from ABFloorChooser.DrawControls, which puts back the font it was given, so the font has to be set to Small before the buttons are drawn or they can come out tiny.
