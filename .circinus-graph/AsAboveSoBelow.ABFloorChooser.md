---
class: AsAboveSoBelow.ABFloorChooser
file: Source/V2/ABFloorChooser.cs
code: c6881632b20e
---
Draws the floor count controls, and adds them below vanilla's options in the advanced settings for a new game. DrawControls and ControlsHeight are shared by the settlement dialog, the gravship dialog and the Floors tab in the mod settings, so a change to the rows shows in all four places and both methods must agree on the height. The height always includes the performance warning, so ticking the checkbox moves nothing. With allowBelow off the row for floors below is held at 0 with a tooltip; an orbital start uses this and must not save that 0 over the player's number for ground maps. The section is hidden when the start tile is in space, unless ABOrbitRules supports that start. A disabled step button is dimmed by colour, because the pieces of vanilla's button texture overlap and show a cross when they are transparent.
