---
class: AsAboveSoBelow.ABTemporaryBridgePlacement
file: Source/V2/ABTemporaryBridge.cs
code: 10027ed38e61
---
Lets a real bridge be planned on top of AB_TemporaryBridge, the free bridge put under links over Space. Vanilla refuses any foundation where there already is one, so the transpiler hides only that one foundation, and only from bridge terrain. Vanilla's other placement checks still apply. If vanilla's call is not found it logs an error and changes nothing. AB_OrbitalLanding from older saves is not covered here.
