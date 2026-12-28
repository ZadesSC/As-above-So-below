using System;
using RimWorld.Planet;
using Verse;

namespace AsAboveSoBelow;

internal static class ABFloorPlan
{
    internal const int StandardLimit = 7;

    // Floor indices also index the fixed arrays in the stacked renderer.
    internal const int TechnicalLimit = ABStackedWaylith.MaxFloors;

    internal static int Limit(bool allowMore) => allowMore ? TechnicalLimit : StandardLimit;

    internal static (int above, int below) Normalize(int above, int below, bool allowMore)
    {
        int extraFloors = Limit(allowMore) - 1;
        above = Math.Clamp(above, 0, extraFloors);
        return (above, Math.Clamp(below, 0, extraFloors - above));
    }

    /// <summary>The player's default floors: the current game's, or the starting choice without a game.</summary>
    internal static (int above, int below) Defaults => Current.Game?.GetComponent<ABGameComp>()?.Floors
        ?? (ABMod.Settings?.upperLevels ?? 1, ABMod.Settings?.lowerLevels ?? 1);

    internal static (int above, int below) CountsFor(PlanetTile tile)
    {
        if (!ABV2.Enabled || (ABOrbitRules.IsSpaceTile(tile) && !ABOrbitRules.SupportsStart()))
            return (0, 0);

        var (above, below) = Defaults;
        if (!ABOrbitRules.AllowsFloorsBelow(tile))
            below = 0;
        return Normalize(above, below, ABMod.Settings?.allowMoreFloors ?? false);
    }
}
