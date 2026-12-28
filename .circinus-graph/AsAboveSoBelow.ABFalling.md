---
class: AsAboveSoBelow.ABFalling
file: Source/V2/ABFalling.cs
code: 59d0ae5a5f6b
---
Decides what happens to pawns when the cell under them opens or becomes a bare wall top. Over an opening they drop to the first solid floor below and take crush damage per floor; when the floor was taken up by hand (Deconstructing) or the cell is a wall top they are moved aside. Callers ask CanClear before they change a cell and Settle after it. Pawns larger than one cell are never moved, so their cell has to wait, and nobody falls while a map loads. All of it stands down when ABGuard.RoofSync has tripped. Items and buildings do not fall.
