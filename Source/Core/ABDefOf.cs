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
    /// What survives is exactly what V2 reads: the terrain defs the band renderer and
    /// generators key off. The two view keybinds are deliberately NOT here - ABBandInput
    /// resolves them with GetNamedSilentFail so a missing keybind degrades to "hotkey does
    /// nothing" rather than a hard startup failure.
    /// </summary>
    [DefOf]
    public static class ABDefOf
    {
        /// <summary>The see-through terrain on upper floors. In orbit, Space takes its place: use
        /// ABBands.PassesThrough or ABBands.SeesThrough to ask whether a cell is open.</summary>
        public static TerrainDef AB_OpenAir;

        /// <summary>Walkable rooftop above a built roof on the level below.</summary>
        public static TerrainDef AB_RoofSurface;

        /// <summary>No longer placed (#395). Kept for possible later use.</summary>
        public static TerrainDef AB_OrbitalLanding;

        /// <summary>Foundation under the lower end of a link over Space. Null without Odyssey.</summary>
        [MayRequireOdyssey]
        public static TerrainDef AB_TemporaryBridge;

        /// <summary>Walkable rooftop above a thin rock roof on the level below (#68). Same
        /// properties as AB_RoofSurface; test for either with ABBands.IsRooftop.</summary>
        public static TerrainDef AB_ThinRockRooftop;

        /// <summary>Peak surface generated where a mountain rises into the sky band.</summary>
        public static TerrainDef AB_MountainTop;

        /// <summary>Top of a wall on the band below: buildable so walls can stack, but
        /// impassable so it is not a walkway. Maintained by ABSkySync.</summary>
        public static TerrainDef AB_WallTop;

        /// <summary>Dirty flag for SectionLayer_ABStackedShade: a terrain change up to three
        /// cells away, in a neighbouring section, moves the drop shadow.</summary>
        public static MapMeshFlagDef AB_StackedShade;

        /// <summary>With stacked rendering, a change up to two cells away on the same floor, in
        /// another section (Patch_MapDrawer_ABStackedRimSignal). The mountain cap and the rock root
        /// fill listen to it.</summary>
        public static MapMeshFlagDef AB_StackedRim;

        /// <summary>With stacked rendering, a change on a floor below that a floor above can see
        /// (Patch_MapDrawer_ABStackedRimSignal). Only the rock root fill listens to it.</summary>
        public static MapMeshFlagDef AB_StackedBelow;

        /// <summary>A wall, roof or paint change on the floor below a rooftop
        /// (Patch_MapDrawer_ABStackedRimSignal). The roof edge layer and the stacked solid pass
        /// listen to it.</summary>
        public static MapMeshFlagDef AB_StackedRoofEdge;

        /// <summary>Something that may overhang a floor's edge changed. Only
        /// SectionLayer_ABOverhang sends it and listens to it.</summary>
        public static MapMeshFlagDef AB_StackedOverhang;

        static ABDefOf()
        {
            DefOfHelper.EnsureInitializedInCtor(typeof(ABDefOf));
        }
    }
}
