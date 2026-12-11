using System;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>
    /// Keeps UI section layers (zones, plans, the power grid, pipe overlays) out of the lower
    /// floors' images (#169). Every floor's sections draw all their layers, and a UI layer draws
    /// whenever its own gate is on: <see cref="DebugViewSettings.drawWorldOverlays"/> (zones,
    /// plans), <see cref="OverlayDrawHandler"/> (zones, the power grid) or the selected
    /// designator (most mods' pipe and conduit overlays). For the lower floors' passes those
    /// gates read as off, so any layer built on them stays out, mods' included, and every other
    /// layer draws as before. Layers with a gate of their own are listed by name in
    /// <see cref="ABStackedUiLayerList"/>.
    /// </summary>
    public static class ABStackedUiLayers
    {
        private static AccessTools.FieldRef<int> powerGridFrameRef, zoneFrameRef;
        private static AccessTools.FieldRef<DesignatorManager, Designator> selectedRef;
        private static AccessTools.FieldRef<Section, bool> anyDirtyRef;
        private static Action<Section> regenerateDirty;

        /// <summary>0 until the lookups are tried, then 1 when they resolved and -1 when they
        /// failed (the rule is off for the session).</summary>
        private static int lookupState;

        /// <summary>Whether the rule runs: the vanilla members it reads and writes resolve.
        /// Looked up on first use; if the engine renamed one, one error, and the lower floors
        /// draw their UI layers as they did before #169.</summary>
        internal static bool On => lookupState > 0 || (lookupState == 0 && Resolve());

        private static bool Resolve()
        {
            try
            {
                powerGridFrameRef = AccessTools.StaticFieldRefAccess<int>(Field(typeof(OverlayDrawHandler), "lastPowerGridDrawFrame"));
                zoneFrameRef = AccessTools.StaticFieldRefAccess<int>(Field(typeof(OverlayDrawHandler), "lastZoneDrawFrame"));
                selectedRef = AccessTools.FieldRefAccess<DesignatorManager, Designator>(Field(typeof(DesignatorManager), "selectedDesignator"));
                anyDirtyRef = AccessTools.FieldRefAccess<Section, bool>(Field(typeof(Section), "anyLayerDirty"));
                MethodInfo regen = AccessTools.Method(typeof(Section), "RegenerateDirtyLayers")
                    ?? throw new MissingMethodException(nameof(Section), "RegenerateDirtyLayers");
                regenerateDirty = AccessTools.MethodDelegate<Action<Section>>(regen);
                lookupState = 1;
            }
            catch (Exception e)
            {
                lookupState = -1;
                Log.Error(ABLog.Tag + " Lower floors will show zones, plans and overlays for this session: "
                    + "a vanilla member the hiding rule uses was not found. Details: " + e);
            }
            return lookupState > 0;
        }

        private static FieldInfo Field(Type type, string name) =>
            AccessTools.Field(type, name) ?? throw new MissingFieldException(type.Name, name);

        /// <summary>Spike: the section's dirty flag.</summary>
        internal static bool IsDirty(Section section) => On && anyDirtyRef(section);

        /// <summary>Rebuilds a lower floor's dirty section with the real gates, before
        /// <see cref="Hide"/>. Vanilla's RegenerateDirtyLayers clears the section's dirty flag
        /// and skips the layers that are not Visible, so a zone or plan change rebuilt behind
        /// hidden gates would stay stale when that floor is viewed. Nothing happens when the
        /// section is clean.</summary>

        internal static void RegenerateIfDirty(Section section)
        {
            if (anyDirtyRef(section))
            {
                regenerateDirty(section);
            }
        }

        /// <summary>True while the gates read as off.</summary>
        internal static bool Hidden;

        private static bool worldOverlays, showZones;
        private static int powerGridFrame, zoneFrame;
        private static Designator selected;
        private static DesignatorManager manager;
        private static PlaySettings playSettings;

        /// <summary>Sets the gates to off. Fields are written directly: the designator manager's
        /// Select and Deselect would run the designator's own hooks.</summary>
        internal static void Hide()
        {
            if (Hidden || !On)
            {
                return;
            }
            manager = Find.DesignatorManager;
            playSettings = Find.PlaySettings;
            worldOverlays = DebugViewSettings.drawWorldOverlays;
            powerGridFrame = powerGridFrameRef();
            zoneFrame = zoneFrameRef();
            Hidden = true;
            DebugViewSettings.drawWorldOverlays = false;
            // Both checks are "the stamp is this frame or the last".
            powerGridFrameRef() = int.MinValue;
            zoneFrameRef() = int.MinValue;
            if (playSettings != null)
            {
                showZones = playSettings.showZones;
                playSettings.showZones = false;
            }
            if (manager != null)
            {
                selected = selectedRef(manager);
                selectedRef(manager) = null;
            }
        }

        /// <summary>Puts back the values <see cref="Hide"/> found.</summary>
        internal static void Restore()
        {
            if (!Hidden)
            {
                return;
            }
            Hidden = false;
            DebugViewSettings.drawWorldOverlays = worldOverlays;
            powerGridFrameRef() = powerGridFrame;
            zoneFrameRef() = zoneFrame;
            if (playSettings != null)
            {
                playSettings.showZones = showZones;
            }
            if (manager != null)
            {
                selectedRef(manager) = selected;
            }
            selected = null;
            manager = null;
            playSettings = null;
        }
    }

    /// <summary>UI layers and things whose gate is their own rather than one of
    /// <see cref="ABStackedUiLayers"/>' gates: they draw nothing while the gates are hidden.
    /// A type that is not loaded is skipped without a word.</summary>
    [StaticConstructorOnStartup]
    public static class ABStackedUiLayerList
    {
        private static readonly string[] Names =
        {
            // Vanilla Expanded Framework: drawn for a frame after a pipe tool or pipe asks.
            "PipeSystem.SectionLayer_Resource",
            // Project RimFactory: its own overlay switch.
            "ProjectRimFactory.AutoMachineTool.SectionLayer_UGConveyor",
            // Signs and Comments: world-space comment labels, a setting and a toggle.
            "Dark.Signs.SectionLayer_SignLabels",
        };

        /// <summary>Things drawn each frame whose draw is a UI mark.</summary>
        private static readonly string[] ThingNames =
        {
            // Odyssey's landing outline: hidden while its move tool is selected, so the pass's
            // "no designator" would show it.
            "RimWorld.GravshipLandingMarker",
        };

        static ABStackedUiLayerList()
        {
            HarmonyMethod skip = new HarmonyMethod(AccessTools.Method(typeof(ABStackedUiLayerList), nameof(DrawLayerPrefix)));
            HarmonyMethod hide = new HarmonyMethod(AccessTools.Method(typeof(ABStackedUiLayerList), nameof(VisiblePostfix)));
            foreach (string name in Names)
            {
                Type t = AccessTools.TypeByName(name);
                if (t == null)
                {
                    continue;
                }
                MethodInfo draw = AccessTools.DeclaredMethod(t, nameof(SectionLayer.DrawLayer), Type.EmptyTypes);
                if (draw != null)
                {
                    HarmonyBoot.Harmony.Patch(draw, prefix: skip);
                }
                // A layer that keeps DrawLayer as is may have its items kept; kept items follow Visible.
                MethodInfo visible = AccessTools.DeclaredPropertyGetter(t, nameof(SectionLayer.Visible));
                if (visible != null)
                {
                    HarmonyBoot.Harmony.Patch(visible, postfix: hide);
                }
            }
            foreach (string name in ThingNames)
            {
                MethodInfo drawAt = AccessTools.TypeByName(name) is Type t ? AccessTools.DeclaredMethod(t, "DrawAt") : null;
                if (drawAt != null)
                {
                    HarmonyBoot.Harmony.Patch(drawAt, prefix: skip);
                }
            }
        }

        private static bool DrawLayerPrefix() => !ABStackedUiLayers.Hidden;

        private static void VisiblePostfix(ref bool __result)
        {
            if (ABStackedUiLayers.Hidden)
            {
                __result = false;
            }
        }
    }
}
