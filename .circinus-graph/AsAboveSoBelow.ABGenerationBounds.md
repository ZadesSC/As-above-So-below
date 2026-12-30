---
class: AsAboveSoBelow.ABGenerationBounds
file: Source/V2/ABGenerationBounds.cs
code: 7efb908599f6
---
Makes generation code that measures the whole map see the ground floor only. ConfineToGround is for gravship destinations and attack maps: it fills the map with plain terrain and holds ABBandScope through every step, so ABBandedGeneration has to pop it before the carve. The nested patches cover GenGrid.BoundsRect, the search for clear rectangles, and rectangles that vanilla outposts, Vanilla Expanded Framework and Vanilla Gravship Expanded build from the map's size. All of them ask ABRandomFloors.TryGenerationRect and do nothing on ordinary maps.
