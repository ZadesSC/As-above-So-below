---
class: AsAboveSoBelow.ABSettings
file: Source/Core/ABSettings.cs
code: 0f43a4b0cb90
---
The mod's settings and the window that edits them, one method for each tab. The floor counts here are the defaults for new games; during a game the Floors tab edits the save's own defaults in ABGameComp instead, with the controls from ABFloorChooser, while the checkboxes for asking and for more than 7 floors stay global. In a game the first checkbox row is narrowed with labelPct so that it lines up with the one in those controls; Listing_Standard adds 24 pixels after that scaling. Each tab remembers its own height from the last frame, because one shared height cut off taller tabs. The Diagnostics tab lists ABGuard's switches and can re-arm one that has tripped.
