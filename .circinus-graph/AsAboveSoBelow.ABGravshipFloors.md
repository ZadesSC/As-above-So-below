---
class: AsAboveSoBelow.ABGravshipFloors
file: Source/V2/ABGravshipFloors.cs
code: 8493c84e636d
---
Lets the player choose the floors of a new map a gravship flies to, and refuses an existing map with too few floors above for the ship's highest deck. The prefix on CheckConfirmSettle wraps vanilla's settle action in Prompt, and the transpiler turns vanilla's own warning into the same dialog, so the player sees one window. The choice is kept per grav engine and saved with it until the map is made; choices that older builds saved in LaunchInfo are not read back, and the save's default floors apply then. LayoutFor checks ABOrbitRules.AllowsFloorsBelow again on arrival, because an older choice or an asteroid that has gone would otherwise leave floors below in open orbit. With askFloors off there is no dialog and the defaults are used. An aborted landing goes through the same prompt and resumes at the tile vanilla had already picked.
