using RimWorld;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>
    /// Static def handles.
    ///
    /// SLIMMED FOR V2. The V1 version held 19 entries - job defs for cross-level hauling and
    /// capture, the AB_Basement/AB_Sky pocket-map generators, a custom MapMeshFlagDef, and
    /// the camera-lock keybind. Every one of those defs has been deleted along with the code
    /// that used them, and a [DefOf] field whose def no longer exists throws at startup
    /// ("Could not resolve cross-reference" / a null static that fails much later), so the
    /// class has to shrink in lockstep with the XML.
    ///
    /// What survives is exactly what V2 reads: the three terrain defs the band renderer and
    /// generators key off. The two view keybinds are deliberately NOT here - ABBandInput
    /// resolves them with GetNamedSilentFail so a missing keybind degrades to "hotkey does
    /// nothing" rather than a hard startup failure.
    /// </summary>
    [DefOf]
    public static class ABDefOf
    {
        /// <summary>The see-through terrain. Load-bearing: it is `dontRender`, and the whole
        /// band renderer keys visibility off "is the cell above this one AB_OpenAir".</summary>
        public static TerrainDef AB_OpenAir;

        /// <summary>Walkable rooftop above a built roof on the level below.</summary>
        public static TerrainDef AB_RoofSurface;

        /// <summary>Walkable rooftop above a thin rock roof on the level below (#68). Same
        /// properties as AB_RoofSurface; test for either with ABBands.IsRooftop.</summary>
        public static TerrainDef AB_ThinRockRooftop;

        /// <summary>Peak surface generated where a mountain rises into the sky band.</summary>
        public static TerrainDef AB_MountainTop;

        /// <summary>Top of a wall on the band below: buildable so walls can stack, but
        /// impassable so it is not a walkway. Maintained by ABSkySync.</summary>
        public static TerrainDef AB_WallTop;

        /// <summary>Dirty flag the upward mirror sends to the floors above any change below.</summary>
        public static MapMeshFlagDef AB_BelowThings;

        /// <summary>Dirty flag the upward mirror sends to the floors above a terrain, building,
        /// fog or roof change below.</summary>
        public static MapMeshFlagDef AB_BelowStructure;

        /// <summary>Dirty flag for the projected snow and sand, sent by the upward mirror to the
        /// sections beside a column when snow or sand changes below.</summary>
        public static MapMeshFlagDef AB_BelowCover;

        /// <summary>Dirty flag for SectionLayer_ABDepthShade, sent to the next section over
        /// when terrain changes within the drop shadow's reach of its edge.</summary>
        public static MapMeshFlagDef AB_DepthShade;

        /// <summary>Dirty flag for SectionLayer_ABBelowShadows only: the upward mirror's
        /// shadow-only dirty.</summary>
        public static MapMeshFlagDef AB_ShadowMask;

        static ABDefOf()
        {
            DefOfHelper.EnsureInitializedInCtor(typeof(ABDefOf));
        }
    }
}
