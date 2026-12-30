---
class: AsAboveSoBelow.ABGravshipFloors.DestinationDialog
file: Source/V2/ABGravshipFloors.cs
code: 91d2440b8769
---
The window ABGravshipFloors opens for a new destination: vanilla's message box with the floor controls above it, so vanilla's warning, buttons and keys keep working. The count above cannot go below the ship's highest deck, and more than 7 floors is switched on by itself when the ship needs it. In orbit the count below is held at 0 unless the destination is an asteroid. The controls start at the left edge, in line with the warning text, and LineGap separates the controls, the line about the ship's decks and the warning; TopHeight has to count the same gaps that DoWindowContents draws. Without a warning vanilla still draws an empty text area, so InitialSize leaves one line for it, or a scrollbar appears.
