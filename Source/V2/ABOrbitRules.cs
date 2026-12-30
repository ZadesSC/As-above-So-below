using System.Linq;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace AsAboveSoBelow;
internal static class ABOrbitRules
{
    internal static bool IsSpaceTile(PlanetTile tile)
    {
        if (!ModsConfig.OdysseyActive || !tile.Valid)
        {
            return false;
        }

        try
        {
            return tile.LayerDef?.isSpace ?? false;
        }
        catch
        {
            return false;
        }
    }

    internal static bool InVacuum(Map map)
    {
        if (!ModsConfig.OdysseyActive || map == null)
        {
            return false;
        }

        try
        {
            return map.Biome?.inVacuum ?? false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Whether a new map on this tile may have floors below. In space only an asteroid has rock to dig into.</summary>
    internal static bool AllowsFloorsBelow(PlanetTile tile) =>
        !IsSpaceTile(tile) || Find.WorldObjects.MapParentAt(tile) is { } parent && IsAsteroid(parent);

    internal static bool IsAsteroid(MapParent parent) =>
        parent.MapGeneratorDef.genSteps.Concat(parent.ExtraGenStepDefs.Select(step => step.def))
            .Any(step => step.genStep is GenStep_Asteroid);

    internal static bool SupportsStart()
    {
        var (space, generator) = Start();
        return !space || generator == MapGeneratorDefOf.OrbitalRelay;
    }

    internal static bool StartsInSpace() => Start().space;

    private static (bool space, MapGeneratorDef generator) Start()
    {
        if (!ModsConfig.OdysseyActive)
            return (false, null);

        GameInitData init = Find.GameInitData;
        if (init != null && init.startingTile.Valid)
            return (IsSpaceTile(init.startingTile), init.mapGeneratorDef);

        // Advanced settings can open before the forced map has picked its tile.
        if (Find.Scenario != null)
        {
            foreach (ScenPart part in Find.Scenario.AllParts)
                if (part is ScenPart_ForcedMap forced && forced.layerDef?.isSpace == true)
                    return (true, forced.mapGenerator);
        }
        return (false, null);
    }
}
