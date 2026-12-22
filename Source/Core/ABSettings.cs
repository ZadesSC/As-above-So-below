using System;
using System.Collections.Generic;
using RimWorld;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    public class ABSettings : ModSettings
    {
        // ---- diagnostics ---------------------------------------------------

        /// <summary>Chatty logging through ABLog.Dev. Off by default.</summary>
        public bool verboseLogging;

        // ---- performance ---------------------------------------------------

        /// <summary>Multiplier on the A* heuristic for pawns on a banded map. 1.0 is vanilla
        /// accuracy; higher searches greedily, expanding far fewer cells for a path that may
        /// be slightly longer. See ABPathBandScope for the heuristic policy.</summary>
        public float pathHeuristic = 1f;

        public List<float> skyWindFactors;

        public void EnsureWindFactors()
        {
            var defaults = ABBandEnv.DefaultSkyWindFactors;
            if (skyWindFactors == null)
            {
                skyWindFactors = new List<float>(defaults);
                return;
            }
            while (skyWindFactors.Count < defaults.Length)
            {
                skyWindFactors.Add(defaults[skyWindFactors.Count]);
            }
            if (skyWindFactors.Count > defaults.Length)
            {
                skyWindFactors.RemoveRange(defaults.Length, skyWindFactors.Count - defaults.Length);
            }
        }

        // ---- level plan ----------------------------------------------------
        //
        // Chosen per colony on the advanced-config screen; stored here so the choice
        // persists as the default for the next colony. The GENERATED layout is scribed on
        // ABBandMap, so an existing save never depends on these.

        public int upperLevels = 1;
        public int lowerLevels = 1;
        public bool allowMoreFloors;

        // ---- camera ---------------------------------------------------------
        //
        // Nothing here any more, deliberately. `freeCameraPan` was a binary between two
        // unsatisfying extremes that asked the player to reason about rendering internals.
        // How the view behaves at the edge of a level is an authored, per-level decision:
        // see ABCameraBounds for the baked table and the in-game calibration tool that
        // produced its numbers.

        // ---- visuals ---------------------------------------------------------
        //
        // Presentation only: nothing here changes what generates or what a pawn can reach,
        // so it may be flipped mid-colony. Settings files from older versions may still hold
        // keys that are no longer read (stackedRender, belowPawnCache, perspective mode);
        // RimWorld ignores unknown keys.

        private bool renderLowerFloors = true;

        public bool RenderLowerFloors
        {
            get => renderLowerFloors;
            set
            {
                if (renderLowerFloors == value) return;
                renderLowerFloors = value;
                ABStacked.RefreshLayers();
                Log.Message(ABLog.Tag + " Render lower floors: " + value);
            }
        }

        /// <summary>Lower levels seen through an opening are dimmed, once more per level
        /// down (ABStacked.TintPerLevel). The key keeps its old name, from when this was a
        /// shrink, so existing settings files keep their choice.</summary>
        public bool depthFalloff = true;

        /// <summary>Brightness per level down, read every frame.</summary>
        public float depthFalloffPerLevel = ABStacked.DefaultFalloff;

        /// <summary>Keep lower floors' section draws from frame to frame instead of making
        /// them again every frame (ABStackedWaylith.State). Off draws them live.</summary>
        public bool cacheLowerFloors = true;

        /// <summary>Seconds in which every kept lower-floor section is recorded again, so a
        /// change the cache doesn't follow shows within that time. 0 is never.</summary>
        public float lowerFloorRefreshSeconds = DefaultRefreshSeconds;

        public const float DefaultRefreshSeconds = 1f, MinRefreshSeconds = 0.25f, MaxRefreshSeconds = 5f;

        /// <summary>The refresh period to use for a stored value: 0 (never) below the
        /// minimum, otherwise clamped to the range.</summary>
        public static float RefreshSeconds(float stored)
        {
            return stored < MinRefreshSeconds ? 0f : Mathf.Min(stored, MaxRefreshSeconds);
        }

        /// <summary>§73 transit clips: tread-step stairs, peek-and-drop ladders, the
        /// freight elevator, plus the short post-hop hold that gives them time to read.
        /// Off = the old instant hop: no clips, no hold, no stagger.</summary>
        public bool transitAnim = true;

        /// <summary>
        /// Whether the camera may zoom out further than the level being viewed can fill.
        ///
        /// ON is the shipped behaviour and the right default: a level is only ever a band of
        /// the map, so past half its height the extra screen is guaranteed to be backdrop.
        /// OFF exists because camera mods that widen the zoom range (Simple Camera Setting,
        /// Perspective Shift and friends) are widening it on purpose, and a player who has
        /// installed one would rather see the curtain than have the zoom refuse to move.
        /// Nothing leaks either way - Patch_CameraDriver_ABClipViewToBand keeps the
        /// neighbouring level from drawing and ABBandCurtain paints what is left with
        /// vanilla's own map-edge material.
        /// </summary>
        public bool clampZoomToLevel = true;

        /// <summary>Perspective Shift only: freeze the avatar while the player is looking at
        /// a level the avatar is not standing on. Implemented with PS's own
        /// State.CameraLockPosition, which is the same lever PS uses when its camera is sent
        /// somewhere other than the avatar.</summary>
        public bool psFreezeAvatarWhilePeeking = true;

        /// <summary>Immersive Opening only. Off = the opening cinematic stays on the
        /// colony's level (ferny's design, just aimed correctly). On = it walks the
        /// viewable bands top-down, ending on the colony.</summary>
        public int progressRendererLevel = ProgressRendererCompat.LevelTopmost;

        public bool ioStackTour;

        // ---- sky band generation -------------------------------------------

        /// <summary>Meadow-Perlin peaks (varied ledges and plateaus) rather than a plain
        /// projection of the solid mass below.</summary>
        public bool naturalPeaks = true;

        /// <summary>Sky band inherits the surface tile's biome for plants and temperature.</summary>
        public bool skyBiomeInherit = true;

        /// <summary>Share of peak surface that is soil rather than bare rock.</summary>
        public float peakSoilFraction = 0.15f;

        /// <summary>Rock-vs-meadow noise threshold.</summary>
        public float peakMeadowCutoff = 0.60f;

        /// <summary>Meadow noise frequency, i.e. feature size.</summary>
        public float peakMeadowScale = 0.024f;

        /// <summary>Deepest walkable edge band, in cells.</summary>
        public int peakTerraceMax = 4;

        /// <summary>Multiplier on the plateau's starting vegetation. 0 leaves the summit
        /// bare (the pre-2026-07-28 behaviour, which was not a choice so much as a
        /// missing feature).</summary>
        public float skyVegetationDensity = 1f;

        // ---- band dressing (§99) --------------------------------------------

        /// <summary>Re-run the map's own feature gensteps once per non-surface band, so
        /// upper and lower levels get the geysers, gas vents, rock chunks and boulders the
        /// ground level gets. Also confines the ORIGINAL generation-time pass to the surface
        /// band, which is what finally gives the ground level its full count - see
        /// ABBandDressing for why it was only ever receiving a seventh of it.</summary>
        public bool bandFeatures = true;

        /// <summary>Run vanilla's own initial plant pass on every band, at the band biome's
        /// real density, instead of our thinner hand-rolled seeders. Off falls back to the
        /// pre-§99 behaviour (sparse, with an alpine rim curve on summits).</summary>
        public bool bandVegetationParity = true;

        /// <summary>Re-run the tile's SAFE landmark mutators (hot springs, terrain patch
        /// families, obsidian) on every level, so a landmark tile reads as a landmark from
        /// top to bottom. Water, coast, river, cave-shape, elevation-shape and man-made
        /// families are deliberately never re-run - see ABBandMutators for the per-family
        /// reasoning.</summary>
        public bool bandLandmarks = true;

        // ---- basement generation -------------------------------------------

        /// <summary>Ore lumps per 10k basement cells.</summary>
        public float basementOreDensity = 6f;

        /// <summary>The saved biome defName or a sentinel for random, vanilla or solid rock.</summary>
        public string basementBiomeChoice = ABBasementBiomes.RandomChoice;

        /// <summary>How much of the basement the tunnel network opens up.</summary>
        public float cavernOpenness = 0.3f;

        /// <summary>Chance per worm step of widening into a chamber.</summary>
        public float cavernChamberFreq = 0.02f;

        /// <summary>How many passes of Biomes! Caverns' stalagmite scatterer to run.</summary>
        public float cavernFormations = 1f;

        // ---- map edges (arrivals and departures) ------------------------------
        // Which floors' edges are map edges on a banded map: every floor (the default) or
        // the ground floor only. One setting for entries and exits alike. Applied the
        // moment it changes (ABFloorEdges.ApplyMode re-flags the live regions in place),
        // so it is safe to flip mid-save. Replaces the old master switch and its twelve
        // per-category arrive/leave toggles; configs that still carry those keys load
        // fine, the keys are simply not read any more.

        public ABEdgeMode edgeMode = ABEdgeMode.AllFloors;

        // Which floors random cells come from on a banded map (ABRandomFloors): a random
        // floor (the default) or the ground floor only. Read on every pick, so a change
        // applies at once. Independent of edgeMode.
        public ABRandomFloorMode randomFloorMode = ABRandomFloorMode.AllFloors;

        // --------------------------------------------------------------------

        /// <summary>Display label for the current basement-biome choice, resolving a stored
        /// defName to its in-game label so the button never shows a raw defName.</summary>
        private string LabelForBiomeChoice()
        {
            if (basementBiomeChoice == ABBasementBiomes.NoneChoice)
            {
                return "AB_BasementBiomeNone".Translate();
            }
            if (basementBiomeChoice == ABBasementBiomes.VanillaChoice)
            {
                return "AB_BasementBiomeVanilla".Translate();
            }
            ABBasementBiomeDef selected = ABBasementBiomes.Options()
                .Find(def => def.biome.defName == basementBiomeChoice);
            if (selected != null)
            {
                return selected.biome.LabelCap.ToString();
            }
            return ABBasementBiomes.HasRandomChoice
                ? "AB_BasementBiomeRandom".Translate()
                : "AB_BasementBiomeVanilla".Translate();
        }

        private static readonly Color WarnRed = new Color(1f, 0.25f, 0.25f);
        private static readonly Color NoteDim = new Color(1f, 1f, 1f, 0.62f);

        public override void ExposeData()
        {
            base.ExposeData();
            Scribe_Values.Look(ref verboseLogging, "verboseLogging", false);
            Scribe_Values.Look(ref pathHeuristic, "pathHeuristic", 1f);
            Scribe_Values.Look(ref upperLevels, "upperLevels", 1);
            Scribe_Values.Look(ref lowerLevels, "lowerLevels", 1);
            Scribe_Values.Look(ref allowMoreFloors, "allowMoreFloors", false);
            if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                bool legacyEnabled = true;
                Scribe_Values.Look(ref legacyEnabled, "multiLevel", true);
                if (!legacyEnabled)
                    upperLevels = lowerLevels = 0;

                // Orbit can change the upper count independently of the saved ground basements.
                // Apply the shared limit when deriving the active plan.
                upperLevels = Math.Clamp(upperLevels, 0, ABFloorPlan.Limit(allowMoreFloors) - 1);
                lowerLevels = Math.Clamp(lowerLevels, 0, ABFloorPlan.TechnicalLimit - 1);
            }
            Scribe_Values.Look(ref naturalPeaks, "naturalPeaks", true);
            Scribe_Values.Look(ref skyBiomeInherit, "skyBiomeInherit", true);
            Scribe_Values.Look(ref peakSoilFraction, "peakSoilFraction", 0.15f);
            Scribe_Values.Look(ref peakMeadowCutoff, "peakMeadowCutoff", 0.60f);
            Scribe_Values.Look(ref peakMeadowScale, "peakMeadowScale", 0.024f);
            Scribe_Values.Look(ref peakTerraceMax, "peakTerraceMax", 4);
            Scribe_Values.Look(ref skyVegetationDensity, "skyVegetationDensity", 1f);
            Scribe_Values.Look(ref bandFeatures, "bandFeatures", true);
            Scribe_Values.Look(ref bandVegetationParity, "bandVegetationParity", true);
            Scribe_Values.Look(ref bandLandmarks, "bandLandmarks", true);
            Scribe_Values.Look(ref basementOreDensity, "basementOreDensity", 6f);
            Scribe_Values.Look(ref basementBiomeChoice, "basementBiomeChoice",
                ABBasementBiomes.RandomChoice);
            Scribe_Values.Look(ref cavernOpenness, "cavernOpenness", 0.3f);
            Scribe_Values.Look(ref cavernChamberFreq, "cavernChamberFreq", 0.02f);
            Scribe_Values.Look(ref cavernFormations, "cavernFormations", 1f);
            Scribe_Values.Look(ref edgeMode, "edgeMode", ABEdgeMode.AllFloors);
            Scribe_Values.Look(ref randomFloorMode, "randomFloorMode", ABRandomFloorMode.AllFloors);
            Scribe_Values.Look(ref renderLowerFloors, "renderLowerFloors", true);
            Scribe_Values.Look(ref depthFalloff, "depthFalloff", true);
            Scribe_Values.Look(ref depthFalloffPerLevel, "depthFalloffPerLevel",
                ABStacked.DefaultFalloff);
            Scribe_Values.Look(ref cacheLowerFloors, "cacheLowerFloors", true);
            Scribe_Values.Look(ref lowerFloorRefreshSeconds, "lowerFloorRefreshSeconds", DefaultRefreshSeconds);
            Scribe_Values.Look(ref transitAnim, "transitAnim", true);
            Scribe_Values.Look(ref clampZoomToLevel, "clampZoomToLevel", true);
            Scribe_Values.Look(ref progressRendererLevel, "progressRendererLevel", ProgressRendererCompat.LevelTopmost);
            Scribe_Values.Look(ref ioStackTour, "ioStackTour", false);
            Scribe_Values.Look(ref psFreezeAvatarWhilePeeking, "psFreezeAvatarWhilePeeking",
                true);
            Scribe_Collections.Look(ref skyWindFactors, "skyWindFactors", LookMode.Value);
            if (Scribe.mode == LoadSaveMode.PostLoadInit || Scribe.mode == LoadSaveMode.LoadingVars)
            {
                EnsureWindFactors();
            }
        }

        // ---- window ---------------------------------------------------------

        private enum Tab
        {
            Performance,
            Visuals,
            Wind,
            Sky,
            Basement,
            Arrivals,
            Diagnostics
        }

        private Tab tab = Tab.Performance;

        private Vector2 scroll;

        /// <summary>Content height PER TAB, measured from the previous frame's listing. A
        /// scroll view needs its content height up front and a Listing_Standard only knows
        /// how tall it was after drawing, so the value always lags a frame. Kept per tab
        /// rather than shared: one shared value meant switching from a short tab to a tall
        /// one sized the scroll region from the WRONG tab for a frame.</summary>
        private readonly float[] viewHeights = { 600f, 600f, 600f, 600f, 600f, 600f, 600f };

        /// <summary>Rebuilt every frame because <see cref="TabRecord.selected"/> is captured
        /// by value at construction. One reused list rather than seven allocations a frame.</summary>
        private readonly List<TabRecord> tabRecords = new List<TabRecord>(7);

        /// <summary>
        /// VANILLA TABS, DRAWN THE WAY EVERY VANILLA WINDOW DRAWS THEM.
        ///
        /// ⚠ THIS WAS A HAND-DRAWN BUTTON ROW AND THE NOTE EXPLAINING WHY WAS WRONG. The
        /// old comment blamed <c>TabDrawer.DrawTabs</c> for tabs that "rendered but never
        /// switched", on the theory that its layout contract is owned by the host dialog.
        /// It was not TabDrawer: the blank panes were the scroll-view height latch fixed
        /// further down this method, which clipped every tab that did not happen to fit the
        /// initial 600px on its first frame. Swapping the widget out only hid the real bug
        /// behind a row of buttons that does not look like tabs - the selected one was a
        /// flat tinted box with no tab shape at all, which is exactly what the report showed.
        ///
        /// TabDrawer paints its row in the strip ABOVE the rect it is handed, so the body
        /// rect starts one tab-height down and the row lands INSIDE inRect rather than over
        /// the dialog's own header. That is the same two lines vanilla uses in every
        /// MainTabWindow and ITab, and it is the whole of the layout contract.
        /// </summary>
        public void DoWindowContents(Rect inRect)
        {
            EnsureWindFactors();

            Rect body = new Rect(inRect.x, inRect.y + TabDrawer.TabHeight,
                inRect.width, inRect.height - TabDrawer.TabHeight);
            Widgets.DrawMenuSection(body);

            tabRecords.Clear();
            AddTab("AB_TabPerformance", Tab.Performance);
            AddTab("AB_TabVisuals", Tab.Visuals);
            AddTab("AB_TabWind", Tab.Wind);
            AddTab("AB_TabSky", Tab.Sky);
            AddTab("AB_TabBasement", Tab.Basement);
            AddTab("AB_TabArrivals", Tab.Arrivals);
            AddTab("AB_TabDiagnostics", Tab.Diagnostics);
            TabDrawer.DrawTabs(body, tabRecords);

            int index = (int)tab;
            Rect inner = body.ContractedBy(10f);


            Rect view = new Rect(0f, 0f, inner.width - 20f, viewHeights[index]);
            Widgets.BeginScrollView(inner, ref scroll, view);
            Listing_Standard list = new Listing_Standard();
            list.Begin(view);
            // A settings panel that shows its own failure beats one that silently draws
            // nothing. RimWorld catches exceptions per-window and, depending on which GUI
            // event they land in, a pane can come up blank with nothing reaching the log at
            // all - which is precisely the state this panel was in.
            try
            {
                switch (tab)
                {
                    case Tab.Performance: DoPerformance(list); break;
                    case Tab.Visuals: DoVisuals(list); break;
                    case Tab.Wind: DoWind(list); break;
                    case Tab.Sky: DoSky(list); break;
                    case Tab.Basement: DoBasement(list); break;
                    case Tab.Arrivals: DoArrivals(list); break;
                    default: DoDiagnostics(list); break;
                }
            }
            catch (Exception e)
            {
                Color prev = GUI.color;
                GUI.color = WarnRed;
                list.Label("Settings tab '" + tab + "' failed to draw:");
                list.Label(e.GetType().Name + ": " + e.Message);
                GUI.color = prev;
                Log.ErrorOnce(ABLog.Tag + " settings tab " + tab + " threw: " + e,
                    0x5E77 ^ (int)tab);
            }
            // Keep the scroll content at least as tall as the viewport so short frames
            // cannot clip the rest of the tab on subsequent frames.
            viewHeights[index] = Mathf.Max(list.CurHeight + 16f, inner.height);
            list.End();
            Widgets.EndScrollView();
        }

        private void AddTab(string key, Tab which)
        {
            Tab target = which; // captured by the closure, so it must be a local
            tabRecords.Add(new TabRecord(key.Translate(), delegate
            {
                tab = target;
                scroll = Vector2.zero; // a fresh tab starts at its top, not where the last one sat
            }, tab == which));
        }

        // ---- performance tab -------------------------------------------------

        private void DoPerformance(Listing_Standard list)
        {
            Text.Font = GameFont.Medium;
            list.Label("AB_TabPerformance".Translate());
            Text.Font = GameFont.Small;

            Color dim = GUI.color;
            list.Label("AB_PathHeadingLabel".Translate());
            list.Label("AB_PathHeuristicAmount".Translate(
                Mathf.Approximately(pathHeuristic, 1f)
                    ? "AB_PathHeuristicOff".Translate().ToString()
                    : pathHeuristic.ToString("0.00") + "x"));
            pathHeuristic = Mathf.Round(list.Slider(pathHeuristic,
                ABPathBandScope.MinHeuristic, ABPathBandScope.MaxHeuristic) * 20f) / 20f;

            GUI.color = NoteDim;
            list.Label("AB_PathHeuristicTip".Translate());
            GUI.color = dim;
        }

        // ---- visuals tab -----------------------------------------------------

        private void DoVisuals(Listing_Standard list)
        {
            Text.Font = GameFont.Medium;
            list.Label("AB_TabVisuals".Translate());
            Text.Font = GameFont.Small;

            Color dim = GUI.color;
            GUI.color = NoteDim;
            list.Label("AB_VisualsNote".Translate());
            GUI.color = dim;
            list.Gap(8f);

            DoProgressRenderer(list);

            list.CheckboxLabeled("AB_TransitAnim".Translate(), ref transitAnim,
                "AB_TransitAnimTip".Translate());

            bool render = RenderLowerFloors;
            list.CheckboxLabeled("AB_RenderLowerFloors".Translate(), ref render,
                "AB_RenderLowerFloorsTip".Translate());
            RenderLowerFloors = render;
            if (render) DoLowerFloors(list);

            list.Gap(10f);
            list.CheckboxLabeled("AB_ClampZoom".Translate(), ref clampZoomToLevel,
                "AB_ClampZoomTip".Translate());
            // Only shown to players who actually run Perspective Shift: a checkbox about a
            // mod you do not have is noise.
            if (PerspectiveShiftCompat.Present)
            {
                list.CheckboxLabeled("AB_PSFreezePeek".Translate(),
                    ref psFreezeAvatarWhilePeeking, "AB_PSFreezePeekTip".Translate());
            }
            if (ImmersiveOpeningCompat.Present)
            {
                list.CheckboxLabeled("AB_IOStackTour".Translate(), ref ioStackTour,
                    "AB_IOStackTourTip".Translate());
            }
        }

        /// <summary>The depth dim compounds per level, so the readout spells out the value
        /// three levels down.</summary>
        private void DoLowerFloors(Listing_Standard list)
        {
            list.CheckboxLabeled("AB_DepthDim".Translate(), ref depthFalloff,
                "AB_DepthDimTip".Translate());
            if (depthFalloff)
            {
                float three = depthFalloffPerLevel * depthFalloffPerLevel * depthFalloffPerLevel;
                list.Label("AB_DepthDimAmount".Translate(
                    depthFalloffPerLevel.ToStringPercent(), three.ToStringPercent()));
                depthFalloffPerLevel = list.Slider(depthFalloffPerLevel,
                    ABStacked.MinFalloff, ABStacked.MaxFalloff);
            }

            list.CheckboxLabeled("AB_CacheLowerFloors".Translate(), ref cacheLowerFloors,
                "AB_CacheLowerFloorsTip".Translate());
            if (cacheLowerFloors)
            {
                // The slider's left end is "never"; the rest runs from the minimum to the maximum
                // in quarter seconds.
                float refresh = RefreshSeconds(lowerFloorRefreshSeconds);
                list.Label(refresh <= 0f
                    ? "AB_LowerFloorRefreshNever".Translate()
                    : "AB_LowerFloorRefresh".Translate(refresh.ToString("0.##")),
                    tooltip: "AB_LowerFloorRefreshTip".Translate());
                float picked = list.Slider(refresh <= 0f ? 0f : refresh, 0f, MaxRefreshSeconds);
                picked = Mathf.Round(picked * 4f) / 4f;
                lowerFloorRefreshSeconds = picked < MinRefreshSeconds ? 0f : picked;
            }
        }

        // ---- wind tab --------------------------------------------------------

        private void DoWind(Listing_Standard list)
        {
            Color old = GUI.color;
            GUI.color = NoteDim;
            list.Label("AB_WindNewColonyNote".Translate());
            list.Label("AB_WindNote".Translate());
            GUI.color = old;
            list.Gap(6f);

            for (int i = 0; i < skyWindFactors.Count; i++)
            {
                list.Label("AB_WindLevel".Translate("+" + (i + 1),
                    Mathf.RoundToInt((skyWindFactors[i] - 1f) * 100f).ToString()));
                skyWindFactors[i] = Mathf.Round(list.Slider(skyWindFactors[i], 1f, 3f) * 20f) / 20f;
            }
        }

        // ---- sky tab ---------------------------------------------------------

        private void DoSky(Listing_Standard list)
        {
            Text.Font = GameFont.Medium;
            list.Label("AB_SkyHeading".Translate());
            Text.Font = GameFont.Small;

            list.CheckboxLabeled("AB_NaturalPeaks".Translate(), ref naturalPeaks,
                "AB_NaturalPeaksTip".Translate());
            list.CheckboxLabeled("AB_SkyBiomeInherit".Translate(), ref skyBiomeInherit,
                "AB_SkyBiomeInheritTip".Translate());

            if (naturalPeaks)
            {
                list.Label("AB_PeakSoilFraction".Translate(peakSoilFraction.ToStringPercent()));
                peakSoilFraction = list.Slider(peakSoilFraction, 0f, 0.5f);

                list.Label("AB_PeakMeadowCutoff".Translate(peakMeadowCutoff.ToString("0.00")));
                peakMeadowCutoff = list.Slider(peakMeadowCutoff, 0.2f, 0.9f);

                list.Label("AB_PeakMeadowScale".Translate(peakMeadowScale.ToString("0.000")));
                peakMeadowScale = list.Slider(peakMeadowScale, 0.005f, 0.08f);

                list.Label("AB_PeakTerraceMax".Translate(peakTerraceMax));
                peakTerraceMax = Mathf.RoundToInt(list.Slider(peakTerraceMax, 1f, 12f));
            }

            list.Label("AB_SkyVegetationDensity".Translate(skyVegetationDensity.ToString("0.0")));
            skyVegetationDensity = list.Slider(skyVegetationDensity, 0f, 2f);

            list.GapLine();
            list.CheckboxLabeled("AB_BandFeatures".Translate(), ref bandFeatures,
                "AB_BandFeaturesDesc".Translate());
            list.CheckboxLabeled("AB_BandVegetationParity".Translate(), ref bandVegetationParity,
                "AB_BandVegetationParityDesc".Translate());
            list.CheckboxLabeled("AB_BandLandmarks".Translate(), ref bandLandmarks,
                "AB_BandLandmarksDesc".Translate());
        }

        // ---- basement tab ----------------------------------------------------

        private void DoBasement(Listing_Standard list)
        {
            Text.Font = GameFont.Medium;
            list.Label("AB_BasementHeading".Translate());
            Text.Font = GameFont.Small;

            list.Label("AB_BasementOreDensity".Translate(basementOreDensity.ToString("0.#")));
            basementOreDensity = list.Slider(basementOreDensity, 0f, 12f);

            // The cave options are ALWAYS shown now. They used to be gated on Biomes!
            // Caverns being loaded, on the reasoning that dead sliders imply capabilities the
            // mod does not have - correct in itself, but it hid the whole feature from every
            // player without that mod and left them with a solid rock basement and no visible
            // reason why. Vanilla caves need no dependency, so the cave controls are core;
            // only the cavern BIOMES are conditional.
            list.Gap(6f);
            if (list.ButtonText("AB_BasementBiome".Translate(LabelForBiomeChoice())))
            {
                List<FloatMenuOption> opts = new List<FloatMenuOption>
                {
                    new FloatMenuOption("AB_BasementBiomeVanilla".Translate(),
                        () => basementBiomeChoice = ABBasementBiomes.VanillaChoice),
                    new FloatMenuOption("AB_BasementBiomeNone".Translate(),
                        () => basementBiomeChoice = ABBasementBiomes.NoneChoice)
                };
                if (ABBasementBiomes.HasRandomChoice)
                {
                    opts.Insert(0, new FloatMenuOption("AB_BasementBiomeRandom".Translate(),
                        () => basementBiomeChoice = ABBasementBiomes.RandomChoice));
                }
                foreach (ABBasementBiomeDef profile in ABBasementBiomes.Options())
                {
                    BiomeDef biome = profile.biome;
                    opts.Add(new FloatMenuOption(biome.LabelCap,
                        () => basementBiomeChoice = biome.defName));
                }
                Find.WindowStack.Add(new FloatMenu(opts));
            }

            if (basementBiomeChoice != ABBasementBiomes.NoneChoice)
            {
                list.Label("AB_CavernOpenness".Translate(cavernOpenness.ToString("0.00")));
                cavernOpenness = list.Slider(cavernOpenness, 0.1f, 0.6f);

                list.Label("AB_CavernChamberFreq".Translate(cavernChamberFreq.ToString("0.000")),
                    tooltip: "AB_CavernChamberFreqDesc".Translate());
                cavernChamberFreq = list.Slider(cavernChamberFreq, 0.01f, 0.05f);

                if (ABBasementBiomes.HasAdjustableFormations
                    && basementBiomeChoice != ABBasementBiomes.VanillaChoice)
                {
                    list.Label("AB_CavernFormations".Translate(cavernFormations.ToString("0.0")));
                    cavernFormations = list.Slider(cavernFormations, 0f, 2f);
                }
            }
        }

        // ---- diagnostics tab -------------------------------------------------

        /// <summary>
        /// Map edges: which floors' edges raiders, visitors, traders and animals may walk in
        /// and out by. One choice for entries and exits alike. Clicking applies it at once
        /// to every loaded map (no region rebuild, so room temperatures survive). Below it,
        /// which floors random events and sky arrivals use.
        /// </summary>
        private void DoArrivals(Listing_Standard list)
        {
            Text.Font = GameFont.Medium;
            list.Label("AB_EdgeModeHeading".Translate());
            Text.Font = GameFont.Small;
            if (list.RadioButton("AB_EdgeModeAll".Translate(),
                    edgeMode == ABEdgeMode.AllFloors, 8f, "AB_EdgeModeAllTip".Translate())
                && edgeMode != ABEdgeMode.AllFloors)
            {
                ABFloorEdges.ApplyMode(ABEdgeMode.AllFloors);
            }
            if (list.RadioButton("AB_EdgeModeGround".Translate(),
                    edgeMode == ABEdgeMode.GroundFloorOnly, 8f, "AB_EdgeModeGroundTip".Translate())
                && edgeMode != ABEdgeMode.GroundFloorOnly)
            {
                ABFloorEdges.ApplyMode(ABEdgeMode.GroundFloorOnly);
            }
            list.Gap(6f);
            Text.Font = GameFont.Tiny;
            GUI.color = Color.gray;
            list.Label("AB_EdgeModeNote".Translate());
            GUI.color = Color.white;
            Text.Font = GameFont.Small;

            list.Gap(18f);
            Text.Font = GameFont.Medium;
            list.Label("AB_RandomModeHeading".Translate());
            Text.Font = GameFont.Small;
            if (list.RadioButton("AB_RandomModeAll".Translate(),
                    randomFloorMode == ABRandomFloorMode.AllFloors, 8f, "AB_RandomModeAllTip".Translate())
                && randomFloorMode != ABRandomFloorMode.AllFloors)
            {
                ABRandomFloors.ApplyMode(ABRandomFloorMode.AllFloors);
            }
            if (list.RadioButton("AB_RandomModeGround".Translate(),
                    randomFloorMode == ABRandomFloorMode.GroundFloorOnly, 8f, "AB_RandomModeGroundTip".Translate())
                && randomFloorMode != ABRandomFloorMode.GroundFloorOnly)
            {
                ABRandomFloors.ApplyMode(ABRandomFloorMode.GroundFloorOnly);
            }
            list.Gap(6f);
            Text.Font = GameFont.Tiny;
            GUI.color = Color.gray;
            list.Label("AB_RandomModeNote".Translate());
            GUI.color = Color.white;
            Text.Font = GameFont.Small;
        }

        private void DoDiagnostics(Listing_Standard list)
        {
            Text.Font = GameFont.Medium;
            list.Label("AB_TabDiagnostics".Translate());
            Text.Font = GameFont.Small;

            list.Label($"GPU diagnostics {ABGpuTrace.Build} (session only)");
            list.Label("Leave these defaults for the first test. Skipping draws can hide objects or effects.");
            void Toggle(string label, ref bool value)
            {
                bool before = value;
                list.CheckboxLabeled(label, ref value);
                if (before != value) Log.Message($"[AASB GPU] {label} = {value}");
            }
            Toggle("Mark individual GPU draws", ref ABGpuTrace.DrawMarkers);
            Toggle("Draw lower floors without per-draw settings (fades and wounds look wrong)", ref ABGpuTrace.NoSettings);
            Toggle("Skip lower-floor draws that have per-draw settings", ref ABGpuTrace.NoSettingsDraws);
            Toggle("Draw lower floors separately and wait for the GPU (slow)", ref ABGpuTrace.Separate);
            Toggle("Use normal blending on lower floors (may look wrong)", ref ABGpuTrace.NormalBlend);
            Toggle("Skip lower-floor water effects", ref ABGpuTrace.NoWater);
            Toggle("Skip lower-floor scene copies", ref ABGpuTrace.NoGrabs);
            Toggle("Skip lower-floor dynamic objects", ref ABGpuTrace.NoDynamic);
            Toggle("Skip lower-floor flecks (smoke, vapour, sleeping Zs)", ref ABGpuTrace.NoFlecks);
            Toggle("Skip all lower-floor visual effects (flecks, particles, modded effects)", ref ABGpuTrace.NoEffects);
            Toggle("Skip lower-floor lighting (lower floors look too bright)", ref ABGpuTrace.NoLight);
            Toggle("Skip viewed-floor redirection and compositing", ref ABGpuTrace.NoRedirect);
            Toggle("Wait for GPU idle before lower-floor capture (slow)", ref ABGpuTrace.Sync);
            list.GapLine();

            if (ModsConfig.OdysseyActive)
            {
                list.CheckboxLabeled("AB_FloorsAllowMore".Translate(ABFloorPlan.StandardLimit), ref allowMoreFloors,
                    "AB_FloorsPerformanceWarning".Translate());
            }

            list.CheckboxLabeled("AB_VerboseLogging".Translate(), ref verboseLogging,
                "AB_VerboseLoggingTip".Translate());

            Color oldColor = GUI.color;
            GUI.color = NoteDim;
            list.Label("AB_SettingsGenerationNote".Translate());
            GUI.color = oldColor;

            // ---- subsystem health -------------------------------------------------
            //
            // The V1 panel had this and the V2 rework only rebuilt the DATA half:
            // ABGuard.AllSwitches / LastContext / LastCulprit / ReArm sat with ZERO
            // consumers while their doc comments claimed a settings readout existed.
            // This block is that readout, wired at last - which retroactively makes
            // those comments true. One row per kill switch: vanilla's checkbox texture
            // as the health tick (a Unicode tick glyph is a font gamble in RimWorld's
            // UI face), the trip context and culprit when down, and a re-arm button
            // that gives the subsystem another chance - if the fault persists it trips
            // again on the next error with a fresh report, which is ABGuard.ReArm's
            // documented contract.
            list.GapLine();
            Text.Font = GameFont.Medium;
            list.Label("AB_GuardHealthTitle".Translate());
            Text.Font = GameFont.Small;
            GUI.color = NoteDim;
            list.Label("AB_GuardHealthNote".Translate());
            GUI.color = oldColor;
            list.Gap(4f);
            ABGuardSwitch[] switches = ABGuard.AllSwitches;
            for (int i = 0; i < switches.Length; i++)
            {
                ABGuardSwitch s = switches[i];
                Rect row = list.GetRect(26f);
                Widgets.CheckboxDraw(row.x, row.y + 3f, s.IsOn, disabled: false, 20f);
                Rect name = new Rect(row.x + 26f, row.y, 150f, row.height);
                Widgets.Label(name, s.Name);
                if (s.IsOn)
                {
                    GUI.color = NoteDim;
                    Widgets.Label(new Rect(name.xMax + 4f, row.y,
                        row.width - name.xMax - 4f, row.height),
                        "AB_GuardRunning".Translate());
                    GUI.color = oldColor;
                    continue;
                }
                Rect btn = new Rect(row.xMax - 90f, row.y + 1f, 88f, 24f);
                Rect info = new Rect(name.xMax + 4f, row.y,
                    btn.x - name.xMax - 10f, row.height);
                string why = s.LastContext.NullOrEmpty()
                    ? "AB_GuardTrippedUnknown".Translate().ToString()
                    : s.LastContext;
                if (!s.LastCulprit.NullOrEmpty())
                {
                    why += " (" + "AB_GuardCulprit".Translate(s.LastCulprit) + ")";
                }
                GUI.color = WarnRed;
                Widgets.Label(info, why.Truncate(info.width));
                GUI.color = oldColor;
                TooltipHandler.TipRegion(info, why);
                if (Widgets.ButtonText(btn, "AB_GuardReArm".Translate()))
                {
                    ABGuard.ReArm(s);
                }
            }
        }

        private void DoProgressRenderer(Listing_Standard list)
        {
            if (!ProgressRendererCompat.Present)
            {
                return;
            }

            list.Label("AB_PRLevel".Translate());
            Color previousColor = GUI.color;
            GUI.color = NoteDim;
            list.Label("AB_PRLevelNote".Translate());
            string targetDescription = ProgressRendererCompat.DescribeTarget();
            if (!string.IsNullOrEmpty(targetDescription))
            {
                list.Label(targetDescription);
            }

            GUI.color = previousColor;
            if (list.RadioButton("AB_PRLevelTopmost".Translate(), progressRendererLevel == ProgressRendererCompat.LevelTopmost, 8f, "AB_PRLevelTopmostTip".Translate()))
            {
                progressRendererLevel = ProgressRendererCompat.LevelTopmost;
            }

            if (list.RadioButton("AB_PRLevelSurface".Translate(), progressRendererLevel == ProgressRendererCompat.LevelSurface, 8f, "AB_PRLevelSurfaceTip".Translate()))
            {
                progressRendererLevel = ProgressRendererCompat.LevelSurface;
            }

            if (list.RadioButton("AB_PRLevelViewed".Translate(), progressRendererLevel == ProgressRendererCompat.LevelViewed, 8f, "AB_PRLevelViewedTip".Translate()))
            {
                progressRendererLevel = ProgressRendererCompat.LevelViewed;
            }

            list.GapLine(10f);
        }
    }
}
