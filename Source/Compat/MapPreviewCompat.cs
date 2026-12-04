using System;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>
    /// Soft compat with Map Preview (m00nl1ght.MapPreview): make the world-map preview show
    /// what the colony's SURFACE LEVEL will actually look like.
    ///
    /// WHY IT WAS WRONG, AND WHY IT IS SUBTLE. Map Preview does not go through
    /// <c>MapGenerator.GenerateMap</c> at all - it builds its own bare Map and runs a short
    /// list of gensteps (ElevationFertility, Terrain, the Mutator passes) on a background
    /// thread. So our banding prefix never fires, and it previewed an ordinary square map.
    /// That would be harmless if the surface band were an ordinary square map, but it is
    /// NOT: it is a horizontal SLICE of a much taller generated map, at rows
    /// [surfaceBand*Slot, +bandHeight). Every genstep here samples POSITION-BASED noise, so
    /// rows 384-510 of a 190x768 map bear no relation to rows 0-189 of a 190x190 one. The
    /// preview was not slightly off; it was a different map.
    ///
    /// Hence the shape of the fix: generate at the FULL STACKED HEIGHT, exactly as the real
    /// map does, then show only the surface band's rows. Same size, same seed, same noise
    /// coordinates - so the preview is the real thing by construction rather than by
    /// approximation. Our carve never touches the surface band, which is what makes the
    /// crop honest.
    ///
    /// MOST OF THIS IS NOT HARMONY. Map Preview ships public integration points for exactly
    /// this scenario, so the size half uses two of them:
    ///   <c>MapSizeUtility.MaxMapSize</c>        - the clamp, and also the size new preview
    ///                                             widget textures are built at.
    ///   <c>MapSizeUtility.MapSizeTransforms</c> - a list of size transforms applied inside
    ///                                             <c>DetermineMapSize</c> before the clamp.
    /// Only the parts with no public hook are patched, and each patch is independent: any
    /// one failing to resolve leaves the others working.
    ///
    /// As with the Dubs bridge, no foreign type appears in any signature here - HarmonyBoot's
    /// class processor resolves parameter types when it walks a patch class, so a MapPreview
    /// type in a signature would be logged as a broken patch class on every load where the
    /// mod is absent.
    /// </summary>
    public static class MapPreviewCompat
    {
        private const string SizeUtilTypeName = "MapPreview.MapSizeUtility";

        private const string ResultTypeName = "MapPreview.MapPreviewResult";

        private const string WindowTypeName = "MapPreview.MapPreviewWindow";

        private const string WidgetTypeName = "MapPreview.MapPreviewWidget";

        private const string RerollWindowTypeName = "MapPreview.MapSeedRerollWindow";

        private const string ApiTypeName = "MapPreview.MapPreviewAPI";

        private const string GeneratorTypeName = "MapPreview.MapPreviewGenerator";

        // MapSeedRerollWindow's own layout constants, reproduced because the postfix has to
        // re-derive the row count from a corrected element height. Their names, their values:
        // WindowMargin 20, ElementSpacing 20, and a 70px header strip (a 50px toolbar plus
        // one spacing). If they ever change, the grid gets slightly too many or too few rows
        // - it does not break.
        private const float RerollWindowMargin = 20f;

        private const float RerollElementSpacing = 20f;

        private const float RerollHeaderStrip = 70f;

        /// <summary>Starting height for Map Preview's size cap, which is 500 by default.
        ///
        /// <c>DetermineMapSize</c> clamps to <c>MaxMapSize</c> after the size transforms, and
        /// the preview window builds its widget texture at <c>MaxMapSize</c>. 1024 covers
        /// every plan inside the cell budget (the tallest is 7 x 128 = 896 rows). With the
        /// budget lifted a stack can be any height, so <see cref="RaiseMaxMapSize"/> and
        /// <see cref="PrepareWindow"/> grow the cap and the texture when a taller one is
        /// asked for.</summary>
        private const int MaxStackedZ = 1024;

        private static bool resolved;

        private static Type sizeUtilType;

        private static MethodInfo determineMapSize;

        private static MethodInfo texCoordsGetter;

        private static MethodInfo onWorldTileSelected;

        /// <summary>The 3-argument <c>DetermineMapSize</c>, bound to the same signature as
        /// <c>OnWorldTileSelected</c>. Null when either signature has changed.</summary>
        private static Func<RimWorld.Planet.World, RimWorld.Planet.PlanetTile, MapParent, IntVec2> sizeForTile;

        private static bool sizeLookupFailureLogged;

        private static bool growthFailureLogged;

        /// <summary>The cap after the startup raise. The cap only goes above this while the
        /// window texture can be grown to match.</summary>
        private static IntVec2 startupCap;

        /// <summary>Set when growing a window texture failed. The cap then stays where it
        /// is, so Map Preview clamps tall stacks as it would without this bridge.</summary>
        private static bool textureGrowthFailed;

        private static bool textureGrowthInstalled;

        private static bool capHeldLogged;

        private static FieldInfo awaitingRequestField;

        private static PropertyInfo requestMapSize;

        private static MethodInfo mapPosFromScreenPos;

        private static MethodInfo widgetPreviewMap;

        private static MethodInfo widgetTexture;

        private static FieldInfo windowPreviewWidget;

        private static FieldInfo maxMapSizeField;

        private static MethodInfo rerollUpdateElementSize;

        private static MethodInfo rerollTryAddElement;

        private static FieldInfo rerollElementSize;

        private static FieldInfo rerollGridSize;

        private static FieldInfo rerollMapSize;

        private static PropertyInfo apiIsGeneratingPreview;

        private static Func<Map> previewMapOnCurrentThread;

        internal static bool IsGeneratingMap(Map map)
        {
            return previewMapOnCurrentThread != null && ReferenceEquals(previewMapOnCurrentThread(), map);
        }

        private static PropertyInfo resultMapSize;

        private static PropertyInfo resultTextureSize;

        public static bool Active
        {
            get
            {
                Resolve();
                return sizeUtilType != null;
            }
        }

        internal static MethodBase DetermineMapSizeTarget
        {
            get
            {
                Resolve();
                return determineMapSize;
            }
        }

        internal static MethodBase TexCoordsTarget
        {
            get
            {
                Resolve();
                return texCoordsGetter;
            }
        }

        internal static MethodBase OnWorldTileSelectedTarget
        {
            get
            {
                Resolve();
                return onWorldTileSelected;
            }
        }

        internal static MethodBase MapPosFromScreenPosTarget
        {
            get
            {
                Resolve();
                return mapPosFromScreenPos;
            }
        }

        internal static MethodBase RerollGridTarget
        {
            get
            {
                Resolve();
                return rerollUpdateElementSize;
            }
        }

        private static readonly Type[] WindowArgs =
            { typeof(RimWorld.Planet.World), typeof(RimWorld.Planet.PlanetTile), typeof(MapParent) };

        /// <summary>
        /// ⚠⚠ EVERY LOOKUP IS ISOLATED, AND THE CLASS BANNER'S INDEPENDENCE CLAIM DEPENDS
        /// ON IT.
        ///
        /// This method used to be one big try/catch. The banner above promised "each patch
        /// is independent: any one failing to resolve leaves the others working" - and that
        /// was FALSE in practice, because the FIRST failing lookup jumped straight to the
        /// catch and skipped everything after it, including <c>RaiseSizeCaps</c>.
        ///
        /// It cost the entire bridge. `AccessTools.Method(sizeUtilType, "DetermineMapSize")`
        /// throws AmbiguousMatchException on the shipped 1.6 assembly (two overloads survive
        /// there), so Resolve aborted at its second statement, MaxMapSize was never raised,
        /// no size hook was ever installed, and every preview on a banded save was generated
        /// at vanilla's 250x250 while the colony was 126x896. It failed SILENTLY behind a
        /// verboseLogging-only line, which is why it survived so long (rule 64).
        ///
        /// Each step now stands alone: one dead lookup disables one feature and says which.
        /// </summary>
        private static void Resolve()
        {
            if (resolved)
            {
                return;
            }
            resolved = true;
            sizeUtilType = AccessTools.TypeByName(SizeUtilTypeName);
            if (sizeUtilType == null)
            {
                // Not an error: their components live under Lunar/Components and are
                // loaded by LunarLoader, so absence just means the mod is not installed.
                ABLog.Dev("Map Preview compat: not present.");
                return;
            }

            Step("DetermineMapSize", () => determineMapSize = FindDetermineMapSize());

            Step("MapPreviewResult", () =>
            {
                Type resultType = AccessTools.TypeByName(ResultTypeName);
                if (resultType != null)
                {
                    texCoordsGetter = AccessTools.PropertyGetter(resultType, "TexCoords");
                    resultMapSize = AccessTools.Property(resultType, "MapSize");
                    resultTextureSize = AccessTools.Property(resultType, "TextureSize");
                }
            });

            Step("MapPreviewWindow", () =>
            {
                Type windowType = AccessTools.TypeByName(WindowTypeName);
                if (windowType != null)
                {
                    // Exact signatures only. The window patch reads these arguments by
                    // position and passes them straight to DetermineMapSize, so a changed
                    // signature must leave the patch unarmed rather than bind the wrong thing.
                    onWorldTileSelected = AccessTools.Method(windowType, "OnWorldTileSelected", WindowArgs);
                    windowPreviewWidget = AccessTools.Field(windowType, "_previewWidget");
                }
                MethodInfo determine = AccessTools.Method(sizeUtilType, "DetermineMapSize", WindowArgs);
                if (determine != null && determine.ReturnType == typeof(IntVec2))
                {
                    sizeForTile = (Func<RimWorld.Planet.World, RimWorld.Planet.PlanetTile, MapParent, IntVec2>)
                        Delegate.CreateDelegate(
                            typeof(Func<RimWorld.Planet.World, RimWorld.Planet.PlanetTile, MapParent, IntVec2>),
                            determine, false);
                }
                ABLog.Dev("Map Preview compat: OnWorldTileSelected="
                    + (onWorldTileSelected != null ? "FOUND" : "absent")
                    + " window size lookup=" + (sizeForTile != null ? "FOUND" : "absent") + ".");
            });

            Step("MapPreviewWidget", () =>
            {
                Type widgetType = AccessTools.TypeByName(WidgetTypeName);
                if (widgetType != null)
                {
                    mapPosFromScreenPos = AccessTools.Method(widgetType, "MapPosFromScreenPos");
                    widgetPreviewMap = AccessTools.PropertyGetter(widgetType, "PreviewMap");
                    widgetTexture = AccessTools.PropertyGetter(widgetType, "Texture");
                    FieldInfo awaiting = AccessTools.Field(widgetType, "AwaitingRequest");
                    requestMapSize = awaiting == null ? null : AccessTools.Property(awaiting.FieldType, "MapSize");
                    awaitingRequestField = awaiting;
                }
            });

            // The seed-reroll grid. Everything here is optional: the reroll feature is
            // OFF by default in their settings, and any one of these resolving to null
            // simply leaves the grid patch unarmed rather than breaking the rest.
            Step("MapSeedRerollWindow", () =>
            {
                Type rerollType = AccessTools.TypeByName(RerollWindowTypeName);
                if (rerollType != null)
                {
                    rerollUpdateElementSize = AccessTools.Method(rerollType, "UpdateElementSize");
                    rerollTryAddElement = AccessTools.Method(rerollType, "TryAddElement");
                    rerollElementSize = AccessTools.Field(rerollType, "_elementSize");
                    rerollGridSize = AccessTools.Field(rerollType, "_gridSize");
                    rerollMapSize = AccessTools.Field(rerollType, "_mapSize");
                }
            });

            Step("MapPreviewAPI", () =>
            {
                Type apiType = AccessTools.TypeByName(ApiTypeName);
                if (apiType != null)
                {
                    apiIsGeneratingPreview = AccessTools.Property(apiType, "IsGeneratingPreview");
                }
            });

            Step("MapPreviewGenerator", () =>
            {
                Type generatorType = AccessTools.TypeByName(GeneratorTypeName);
                MethodInfo getter = generatorType == null ? null
                    : AccessTools.PropertyGetter(generatorType, "GeneratingMapOnCurrentThread");
                if (getter != null)
                {
                    previewMapOnCurrentThread = (Func<Map>)getter.CreateDelegate(typeof(Func<Map>));
                }
            });

            // ⚠ LAST AND UNCONDITIONAL. This is the step that actually installs the size
            // hook, and it must not depend on any lookup above it succeeding.
            Step("sizeCaps", RaiseSizeCaps);

            ABLog.Dev("Map Preview compat: ACTIVE (determineMapSize="
                + (determineMapSize != null ? "FOUND" : "absent")
                + " texCoords=" + (texCoordsGetter != null ? "FOUND" : "absent")
                + " sizeTransform=" + (sizeTransformRegistered ? "REGISTERED" : "no") + ").");
        }

        /// <summary>Run one resolve step; a failure disables that feature only and names it.</summary>
        private static void Step(string what, Action body)
        {
            try
            {
                body();
            }
            catch (Exception e)
            {
                ABLog.Dev("Map Preview compat: step '" + what + "' failed (" + e.Message
                    + ") - that part stays inactive, the rest continues.");
            }
        }

        /// <summary>
        /// Pick the right <c>DetermineMapSize</c> overload WITHOUT letting Harmony guess.
        ///
        /// ⚠ THE BARE `AccessTools.Method(type, name)` CALL THIS REPLACED THREW
        /// AmbiguousMatchException AND TOOK THE WHOLE BRIDGE DOWN WITH IT. The shipped 1.6
        /// assembly carries both the 1.6 form (World, PlanetTile, MapParent) and the legacy
        /// one (World, MapParent), and a name-only lookup cannot choose between them.
        ///
        /// Selection is by SHAPE, not arity alone: returns IntVec2, last parameter is a
        /// MapParent. Prefers the longest match, i.e. the 1.6 form when present. Never
        /// throws - a null result just leaves the fallback postfix unarmed, which is
        /// harmless now that the transform is the primary path.
        /// </summary>
        private static MethodInfo FindDetermineMapSize()
        {
            MethodInfo best = null;
            int bestLen = -1;
            foreach (MethodInfo m in sizeUtilType.GetMethods(BindingFlags.Public | BindingFlags.Static))
            {
                if (m.Name != "DetermineMapSize" || m.ReturnType != typeof(IntVec2))
                {
                    continue;
                }
                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length == 0 || ps[ps.Length - 1].ParameterType != typeof(MapParent))
                {
                    continue;
                }
                if (ps.Length > bestLen)
                {
                    best = m;
                    bestLen = ps.Length;
                }
            }
            ABLog.Dev("Map Preview compat: DetermineMapSize -> "
                + (best == null ? "NONE" : bestLen + "-arg overload"));
            return best;
        }

        /// <summary>
        /// The no-Harmony half, using their own public integration points.
        ///
        /// The preview window's widget is a field initialiser, so its texture is built at
        /// whatever MaxMapSize is when the window is constructed. Raising the cap at startup
        /// means that texture already fits every plan inside the cell budget.
        /// </summary>
        private static void RaiseSizeCaps()
        {
            maxMapSizeField = AccessTools.Field(sizeUtilType, "MaxMapSize");
            if (maxMapSizeField != null && maxMapSizeField.GetValue(null) is IntVec2 max)
            {
                RaiseMaxMapSize(new IntVec2(max.x, MaxStackedZ));
                startupCap = (IntVec2)maxMapSizeField.GetValue(null);
            }

            TryRegisterSizeTransform();
        }

        /// <summary>Raise Map Preview's size cap so it does not clamp <paramref name="size"/>.
        /// Never lowers it. A clamped stack is no use: the gensteps would run on a map of
        /// the wrong height, and neither the generation patches nor the crop would
        /// recognise it as a stack.</summary>
        private static void RaiseMaxMapSize(IntVec2 size)
        {
            if (maxMapSizeField == null || !(maxMapSizeField.GetValue(null) is IntVec2 max)
                || (max.x >= size.x && max.z >= size.z))
            {
                return;
            }
            maxMapSizeField.SetValue(null, new IntVec2(Math.Max(max.x, size.x), Math.Max(max.z, size.z)));
        }

        /// <summary>
        /// Whether a preview window's texture can be grown to a raised cap. Only the window
        /// prefix grows it, so every piece that prefix uses must have resolved and the prefix
        /// must actually be installed. Otherwise an open window built at the startup cap would
        /// get a request taller than its texture, and Map Preview throws on that.
        /// </summary>
        private static bool CanGrowWindowTexture()
        {
            if (textureGrowthFailed || onWorldTileSelected == null || sizeForTile == null
                || windowPreviewWidget == null || widgetTexture == null)
            {
                return false;
            }
            if (!textureGrowthInstalled)
            {
                // Patching has finished by the time any preview asks for a size.
                textureGrowthInstalled = Harmony.GetPatchInfo(onWorldTileSelected)?.Prefixes
                    .Any(p => p.PatchMethod.DeclaringType == typeof(Patch_MapPreview_ABWindowAspect)) ?? false;
            }
            return textureGrowthInstalled;
        }

        /// <summary>
        /// Runs before <c>MapPreviewWindow.OnWorldTileSelected</c>, with that call's own
        /// arguments. Returns the size that call is about to preview, or (0, 0) if it can't
        /// be worked out.
        ///
        /// The window sets the request's TextureSize from its widget texture, and
        /// <c>QueuePreviewRequest</c> throws when MapSize exceeds TextureSize. The texture
        /// was sized when the window was built, so grow it here if the cap has risen since.
        ///
        /// The size comes from the same <c>DetermineMapSize(world, tile, parent)</c> call the
        /// window makes next, so the two agree. When the lookup is unavailable or fails, the
        /// texture and window are left alone and the failure is logged once.
        /// </summary>
        internal static IntVec2 PrepareWindow(object window, RimWorld.Planet.World world,
            RimWorld.Planet.PlanetTile tile, MapParent parent)
        {
            if (sizeForTile == null)
            {
                LogOnce(ref sizeLookupFailureLogged, "could not work out the preview size"
                    + " (DetermineMapSize(World, PlanetTile, MapParent) was not found)");
                return default;
            }
            if (world == null || !tile.Valid)
            {
                return default;
            }
            IntVec2 capBefore = maxMapSizeField?.GetValue(null) is IntVec2 cap ? cap : default;
            IntVec2 size;
            try
            {
                size = sizeForTile(world, tile, parent);
            }
            catch (Exception e)
            {
                // Our transform may already have raised the cap during the failed call.
                textureGrowthFailed = true;
                HoldCapToWindow(window, capBefore);
                LogOnce(ref sizeLookupFailureLogged, "could not work out the preview size ("
                    + e.GetType().Name + ": " + e.Message + "). The cap is no longer raised");
                return default;
            }
            if (size.x <= 0 || size.z <= 0)
            {
                return default;
            }

            if (!TryGrowTexture(window, size, out string why))
            {
                // Put the cap back so the window's own DetermineMapSize call clamps the size
                // to fit, and stop raising it from now on.
                textureGrowthFailed = true;
                HoldCapToWindow(window, capBefore);
                LogOnce(ref growthFailureLogged, "could not grow the preview texture (" + why
                    + "). The cap is no longer raised, so tall stacks are left to Map Preview's size cap");
                return default;
            }
            return size;
        }

        private static Texture2D TextureOf(object window)
        {
            try
            {
                object widget = windowPreviewWidget?.GetValue(window);
                return widget == null ? null : widgetTexture?.Invoke(widget, null) as Texture2D;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>Set the cap so it fits this window's texture: per axis, the smaller of
        /// the cap before our call and the texture, or the startup cap if the texture can't
        /// be read. Map Preview's own size call then clamps to something the window can
        /// take.</summary>
        private static void HoldCapToWindow(object window, IntVec2 capBefore)
        {
            if (maxMapSizeField == null)
            {
                return;
            }
            Texture2D texture = TextureOf(window);
            IntVec2 fit = texture == null || capBefore.x <= 0 || capBefore.z <= 0
                ? startupCap
                : new IntVec2(Math.Min(capBefore.x, texture.width), Math.Min(capBefore.z, texture.height));
            if (fit.x > 0 && fit.z > 0)
            {
                maxMapSizeField.SetValue(null, fit);
            }
        }

        private static bool TryGrowTexture(object window, IntVec2 size, out string why)
        {
            why = null;
            try
            {
                Texture2D texture = TextureOf(window);
                if (texture == null)
                {
                    why = "the window has no texture";
                    return false;
                }
                if (texture.width >= size.x && texture.height >= size.z)
                {
                    return true;
                }
                texture.Reinitialize(Math.Max(texture.width, size.x), Math.Max(texture.height, size.z));
                if (texture.width < size.x || texture.height < size.z)
                {
                    why = "the texture is still " + texture.width + "x" + texture.height;
                    return false;
                }
                return true;
            }
            catch (Exception e)
            {
                why = e.GetType().Name + ": " + e.Message;
                return false;
            }
        }

        /// <summary>The size of the request a widget is waiting on, or (0, 0).</summary>
        private static IntVec2 AwaitingSize(object window)
        {
            try
            {
                object widget = windowPreviewWidget?.GetValue(window);
                object request = widget == null ? null : awaitingRequestField?.GetValue(widget);
                return request != null && requestMapSize?.GetValue(request) is IntVec2 size ? size : default;
            }
            catch
            {
                return default;
            }
        }

        private static void LogOnce(ref bool logged, string message)
        {
            if (logged)
            {
                return;
            }
            logged = true;
            ABLog.Dev("Map Preview compat: " + message + ".");
        }

        /// <summary>
        /// §56q  THE SUPPORTED SIZE HOOK, AND WHY IT REPLACED BOTH OF THE OLD ONES.
        ///
        /// Map Preview 1.6 added <c>MapSizeUtility.MapSizeTransforms</c> - a public list of
        /// <c>(World, PlanetTile, IntVec2) -&gt; IntVec2</c> delegates, aggregated inside
        /// <c>DetermineMapSize</c> before the clamp. It is the same hook their own VEF bridge
        /// uses, and it is strictly better than what we were doing:
        ///
        ///   - <c>MapSizeOverride</c> (and <c>GameInitMapSizeOverride</c>) only feed
        ///     <c>DetermineMapSizeRaw</c> before a game exists, so they can't size a preview
        ///     in play. The transform runs in both cases.
        ///   - The postfix REPLACED <c>__result</c> outright, discarding whatever the
        ///     transform chain had just agreed on. A player running Vanilla Expanded's
        ///     tile-mutator size overrides had them silently dropped on banded maps. A
        ///     transform COMPOSES: we receive their answer and inflate it.
        ///
        /// Registered by reflection because the delegate type is theirs; our target method is
        /// all vanilla types, so <c>Delegate.CreateDelegate</c> binds cleanly.
        ///
        /// Rule 33: if the list is absent (an older Map Preview), we say so and the Harmony
        /// postfix stays armed as the fallback. Exactly one of the two is ever live.
        /// </summary>
        private static void TryRegisterSizeTransform()
        {
            try
            {
                FieldInfo listField = AccessTools.Field(sizeUtilType, "MapSizeTransforms");
                Type delegateType = sizeUtilType.GetNestedType("MapSizeTransform");
                if (listField == null || delegateType == null
                    || !(listField.GetValue(null) is System.Collections.IList list))
                {
                    ABLog.Dev("Map Preview compat: MapSizeTransforms absent - falling back"
                        + " to the DetermineMapSize postfix.");
                    return;
                }
                MethodInfo mine = AccessTools.Method(typeof(MapPreviewCompat), nameof(TransformMapSize));
                Delegate d = Delegate.CreateDelegate(delegateType, mine, false);
                if (d == null)
                {
                    ABLog.Dev("Map Preview compat: MapSizeTransform signature changed -"
                        + " falling back to the DetermineMapSize postfix.");
                    return;
                }
                list.Add(d);
                sizeTransformRegistered = true;
                ABLog.Dev("Map Preview compat: registered a MapSizeTransform.");
            }
            catch (Exception e)
            {
                sizeTransformRegistered = false;
                ABLog.Dev("Map Preview compat: could not register a MapSizeTransform ("
                    + e.Message + ") - falling back to the DetermineMapSize postfix.");
            }
        }

        /// <summary>True once our transform is in their list; disarms the Harmony
        /// fallback so the inflation can never be applied twice.</summary>
        internal static bool SizeTransformRegistered
        {
            get { Resolve(); return sizeTransformRegistered; }
        }

        private static bool sizeTransformRegistered;

        /// <summary>
        /// Their contract: take the size agreed so far, return the size we want.
        ///
        /// ⚠ Signature is bound by <c>Delegate.CreateDelegate</c> against THEIR delegate
        /// type, so these parameter types are load-bearing and all three are vanilla
        /// (<c>PlanetTile</c> is 1.6's tile handle, not a Map Preview type).
        ///
        /// Their aggregate does not hand us the MapParent, so it is looked up from the tile
        /// with <c>MapParentAt</c> - see ShouldInflateForTile. No parent means a landing site.
        /// </summary>
        private static IntVec2 TransformMapSize(RimWorld.Planet.World world,
            RimWorld.Planet.PlanetTile tile, IntVec2 size)
        {
            try
            {
                // ⚠ TEMPORARY DIAGNOSTIC (w18). Everything upstream of this method checks
                // out on paper, so the only unanswered question is whether the transform is
                // REACHED and what it decides. Behind verboseLogging like every other compat
                // line, i.e. off for players.
                bool inflate = ShouldInflateForTile(world, tile);
                bool already = AlreadyStacked(size);
                if (!inflate || already)
                {
                    ABLog.Dev("Map Preview transform CALLED: in=" + size.x + "x" + size.z
                        + " banding=" + Banding + " bands=" + ABV2.BandCount
                        + " inflate=" + inflate + " alreadyStacked=" + already
                        + " -> UNCHANGED");
                    return size;
                }
                IntVec2 stacked = Stacked(tile, size.x, size.z);
                // Their clamp runs straight after the transforms. Only raise the cap when an
                // open window's texture can be grown to match: a window's texture may be
                // smaller than the startup cap if another mod set the cap after us.
                if (CanGrowWindowTexture())
                {
                    RaiseMaxMapSize(stacked);
                }
                else if (!capHeldLogged && (maxMapSizeField?.GetValue(null) is IntVec2 cap)
                    && (stacked.x > cap.x || stacked.z > cap.z))
                {
                    capHeldLogged = true;
                    ABLog.Dev("Map Preview compat: can't grow the preview window texture, so a "
                        + stacked.x + "x" + stacked.z + " stack is left to Map Preview's size cap.");
                }
                ABLog.Dev("Map Preview transform CALLED: in=" + size.x + "x" + size.z
                    + " bands=" + ABV2.BandCount + " -> " + stacked.x + "x" + stacked.z);
                return stacked;
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " Map Preview size transform threw: " + e, 762195893);
                return size;
            }
        }

        /// <summary>
        /// The transform runs before we know the MapParent, so resolve it from the world
        /// object at that tile - the same question <see cref="ShouldInflateFor"/> answers,
        /// asked one step earlier.
        /// </summary>
        private static bool ShouldInflateForTile(RimWorld.Planet.World world,
            RimWorld.Planet.PlanetTile tile)
        {
            if (!Banding)
            {
                return false;
            }
            try
            {
                MapParent parent = world?.worldObjects?.MapParentAt(tile);
                return ShouldInflateFor(parent);
            }
            catch
            {
                // No world object yet is the ordinary pre-game landing site.
                return true;
            }
        }

        // ---- the layout ----------------------------------------------------

        private static bool Banding => ABV2.Enabled && ABV2.BandCount > 1;

        /// <summary>The layout of the last stack we sized a preview at. The crop, tooltip,
        /// window and reroll patches use it to recognise that stack and find its surface rows,
        /// and the generation patches use it to find the surface band while the preview
        /// generates. Replaced whole, never mutated, because the preview generates on another
        /// thread.</summary>
        private static volatile ABBandPlan previewLayout;

        /// <summary>
        /// The stacked size to preview at: what <c>ABBandedGeneration</c>'s prefix makes of a
        /// colony map asked for at <paramref name="x"/> by <paramref name="z"/> on this tile.
        /// The two share <see cref="ABBandedGeneration.PlanLayout"/>, so the preview has the
        /// real map's width, level height, level count and surface level.
        /// </summary>
        internal static IntVec2 Stacked(RimWorld.Planet.PlanetTile tile, int x, int z)
        {
            ABBandPlan layout = ABBandedGeneration.PlanLayout(tile, x, z);
            if (!layout.Banded)
            {
                previewLayout = null;
                return new IntVec2(layout.width, layout.bandHeight);
            }
            previewLayout = layout;
            return new IntVec2(layout.width, layout.StackedZ);
        }

        /// <summary>The preview layout, if a map of this size is its stack.</summary>
        internal static ABBandPlan PreviewLayoutFor(int x, int z)
        {
            ABBandPlan layout = previewLayout;
            return Banding && layout != null && layout.IsStack(x, z) ? layout : null;
        }

        /// <summary>Is this size already the stack we last produced? Stops a size that has
        /// been through our transform once from being stacked again.</summary>
        private static bool AlreadyStacked(IntVec2 size)
        {
            return PreviewLayoutFor(size.x, size.z) != null;
        }

        /// <summary>Only PLAYER COLONY maps are banded, mirroring
        /// <c>ABBandedGeneration.ShouldBand</c>. A null parent is the pre-game landing site
        /// (which will become a player settlement); a quest Site is not banded and must keep
        /// its own PreferredMapSize or its preview would be garbage.</summary>
        internal static bool ShouldInflateFor(MapParent parent)
        {
            if (!Banding)
            {
                return false;
            }
            if (parent == null)
            {
                return true;
            }
            Settlement s = parent as Settlement;
            return s != null && s.Faction != null && s.Faction.IsPlayer;
        }

        /// <summary>
        /// SEED REROLL: make the candidate grid usable on a banded map.
        ///
        /// ⚠ WITHOUT THIS THE REROLL WINDOW OPENS COMPLETELY EMPTY, and the arithmetic is
        /// worth writing down because the symptom looks like the feature is missing rather
        /// than mis-sized.
        ///
        /// <c>MapSeedRerollWindow.PreOpen</c> takes its size from
        /// <c>MapSizeUtility.DetermineMapSize</c>, where our size transform runs, so it
        /// correctly gets the STACKED size, and that is exactly right: the thumbnails must
        /// generate at full stacked height or their noise would not match the real map (the
        /// whole §6d lesson). But <c>UpdateElementSize</c> then shapes each thumbnail with
        /// <c>y = width / mapSize.x * mapSize.z</c> and derives the row count from it:
        ///
        ///     126x896 stack, 2560px window, 6 per row
        ///       elementSize.y = 403 / 126 * 896 = 2,866 px      (a 7:1 sliver)
        ///       gridSize.y    = floor(1330 / 2886) = 0
        ///       DesiredCount  = 6 * 0 = 0
        ///
        /// The method's own trim loop then disposes every element, and <c>TryAddElement</c>
        /// opens with <c>if (_elements.Count >= DesiredCount) return;</c> - 0 >= 0 - so it
        /// returns immediately and nothing is ever queued.
        ///
        /// This is the SECOND consumer of the stacked size to be caught out by it; the first
        /// was their main preview window, fixed by FixWindowAspect above. The fix is the
        /// same shape: keep the stacked size for GENERATION, use the band's aspect for
        /// LAYOUT. Deliberately not solved by suppressing the inflation while the reroll
        /// window is open - that would make every thumbnail a picture of a map that will
        /// never generate.
        ///
        /// Their cropping already works here for free: <c>MapPreviewWidget.OnPromiseResolved</c>
        /// copies <c>result.TexCoords</c> and <c>DrawGenerated</c> draws through it, so the
        /// existing CropTexCoords patch trims each thumbnail to the surface band.
        /// </summary>
        internal static void FixRerollGrid(object window, int elementsPerRow)
        {
            if (rerollElementSize == null || rerollGridSize == null || rerollMapSize == null)
            {
                return;
            }
            Window w = window as Window;
            if (w == null || w.windowRect.height <= 0f || elementsPerRow <= 0)
            {
                return;
            }
            if (!(rerollMapSize.GetValue(window) is IntVec2 mapSize) || mapSize.x <= 0)
            {
                return;
            }
            // Only claim sizes that are OUR stack. An ordinary map (or a quest site) reaches
            // this with a size TryBandRows refuses, and their own arithmetic was already
            // correct for it - so the untouched path is the common one.
            if (!TryBandRows(mapSize, out int _, out int bandHeight) || bandHeight <= 0)
            {
                return;
            }
            if (!(rerollElementSize.GetValue(null) is Vector2 size) || size.x <= 0f)
            {
                return;
            }

            // Width is theirs and already right; only the height was derived from the stack.
            float y = size.x / mapSize.x * bandHeight;
            rerollElementSize.SetValue(null, new Vector2(size.x, y));

            int rows = Mathf.FloorToInt(
                (w.windowRect.height - 2f * RerollWindowMargin - RerollHeaderStrip)
                / (y + RerollElementSpacing));
            rerollGridSize.SetValue(null, new Vector2Int(elementsPerRow, Mathf.Max(1, rows)));

            // Their trim loop and TryAddElement call both already ran against the OLD (zero)
            // DesiredCount, so the list was emptied and nothing was queued. Kick it once now
            // that the grid is real; TryAddElement chains itself from each promise, so one
            // call fills the whole grid.
            if (rerollTryAddElement != null && !IsGeneratingPreview())
            {
                rerollTryAddElement.Invoke(window, null);
            }
        }

        /// <summary>Mirrors the guard their own UpdateElementSize puts on TryAddElement.
        /// Absent or unreadable resolves to "not busy", which fails toward populating the
        /// grid rather than leaving it blank.</summary>
        private static bool IsGeneratingPreview()
        {
            try
            {
                return apiIsGeneratingPreview != null
                    && apiIsGeneratingPreview.GetValue(null) is bool busy
                    && busy;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>The map a preview widget is showing, or null while it has none.</summary>
        internal static Map PreviewMapOf(object widget)
        {
            return widget == null || widgetPreviewMap == null
                ? null
                : widgetPreviewMap.Invoke(widget, null) as Map;
        }

        /// <summary>The surface band's first row and height, if a map of this size is the
        /// stack we last sized a preview at. Anything else (a quest site, an ordinary map,
        /// another mod's oversized map) is left alone.</summary>
        internal static bool TryBandRows(IntVec2 mapSize, out int minZ, out int height)
        {
            ABBandPlan layout = PreviewLayoutFor(mapSize.x, mapSize.z);
            minZ = layout?.SurfaceMinZ ?? 0;
            height = layout?.bandHeight ?? 0;
            return layout != null;
        }

        // ---- display crop ---------------------------------------------------

        /// <summary>
        /// Crop the drawn region to the surface band.
        ///
        /// Their <c>TexCoords</c> already exists to draw a SUB-RECT of an oversized buffer -
        /// the buffer is MaxMapSize while the map is usually smaller - so cropping to a band
        /// needs no new drawing code at all, just a different rect. The v axis maps straight
        /// to cell z: pixels are written as <c>Pixels[z * TextureSize.x + x]</c> and
        /// <c>SetPixels</c> treats index 0 as bottom-left, the same origin GUI texture
        /// coordinates use.
        /// </summary>
        internal static bool CropTexCoords(object result, ref Rect texCoords)
        {
            if (resultMapSize == null || resultTextureSize == null)
            {
                return false;
            }
            if (!(resultMapSize.GetValue(result) is IntVec2 mapSize)
                || !(resultTextureSize.GetValue(result) is IntVec2 texSize)
                || texSize.x <= 0 || texSize.z <= 0)
            {
                return false;
            }
            if (!TryBandRows(mapSize, out int minZ, out int height))
            {
                return false;
            }
            texCoords = new Rect(
                0f,
                minZ / (float)texSize.z,
                mapSize.x / (float)texSize.x,
                height / (float)texSize.z);
            return true;
        }

        /// <summary>
        /// Undo their aspect calculation for the preview window.
        ///
        /// They size the window from the map's proportions:
        /// <c>scale = PreviewWindowSize / max(x, z)</c>, then <c>(x*scale, z*scale)</c>. For a
        /// stack that is a tall narrow sliver. We show one level, so redo the same sum with
        /// the level's width and height. The longer side stays PreviewWindowSize, which is
        /// already the longer side of their window.
        ///
        /// <paramref name="mapSize"/> is the size being previewed, from
        /// <see cref="PrepareWindow"/>. If that is unknown, the size of the request the
        /// widget is now waiting on is used. A preview that is not our stack, or whose size
        /// is still unknown, keeps their window.
        /// </summary>
        internal static void FixWindowAspect(object windowObj, IntVec2 mapSize)
        {
            if (mapSize.z <= 0)
            {
                mapSize = AwaitingSize(windowObj);
            }
            Window window = windowObj as Window;
            if (window == null || mapSize.z <= 0)
            {
                return;
            }
            ABBandPlan layout = PreviewLayoutFor(mapSize.x, mapSize.z);
            if (layout == null || layout.width <= 0 || layout.bandHeight <= 0)
            {
                return;
            }
            Rect r = window.windowRect;
            float side = Mathf.Max(r.width, r.height);
            if (side <= 0f)
            {
                return;
            }
            float scale = side / Mathf.Max(layout.width, layout.bandHeight);
            window.windowRect = GenUI.Rounded(new Rect(r.x, r.y, layout.width * scale, layout.bandHeight * scale));
        }
    }

    /// <summary>Generate the preview at the full stacked height so its noise matches the real
    /// map. See <see cref="MapPreviewCompat"/>.
    ///
    /// ⚠ FALLBACK ONLY (§56q). When <c>MapSizeTransforms</c> exists we register there
    /// instead and this patch stays unarmed - two live inflations would compound, and the
    /// postfix additionally discards other mods' transforms, which is why the hook is
    /// preferred whenever it is available.</summary>
    [HarmonyPatch]
    public static class Patch_MapPreview_ABStackedSize
    {
        private static bool Prepare()
        {
            return MapPreviewCompat.Active
                && !MapPreviewCompat.SizeTransformRegistered
                && MapPreviewCompat.DetermineMapSizeTarget != null;
        }

        private static MethodBase TargetMethod()
        {
            return MapPreviewCompat.DetermineMapSizeTarget;
        }

        private static void Postfix(MapParent mapParent, object[] __args, ref IntVec2 __result)
        {
            try
            {
                // ⚠ TEMPORARY DIAGNOSTIC (w18): says WHICH of the two size paths is live.
                ABLog.Dev("Map Preview FALLBACK postfix fired: in=" + __result.x + "x"
                    + __result.z + " inflate=" + MapPreviewCompat.ShouldInflateFor(mapParent));
                if (!MapPreviewCompat.ShouldInflateFor(mapParent))
                {
                    return;
                }
                // This runs after their clamp, so the stacked height survives it.
                RimWorld.Planet.PlanetTile tile = mapParent != null ? mapParent.Tile
                    : Array.Find(__args, a => a is RimWorld.Planet.PlanetTile) is RimWorld.Planet.PlanetTile t ? t
                    : RimWorld.Planet.PlanetTile.Invalid;
                __result = MapPreviewCompat.Stacked(tile, __result.x, __result.z);
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " Map Preview size patch threw: " + e, 762195891);
            }
        }
    }

    /// <summary>Show only the surface band's rows - see
    /// <see cref="MapPreviewCompat.CropTexCoords"/>.</summary>
    [HarmonyPatch]
    public static class Patch_MapPreview_ABCropToSurfaceBand
    {
        private static bool Prepare()
        {
            return MapPreviewCompat.Active && MapPreviewCompat.TexCoordsTarget != null;
        }

        private static MethodBase TargetMethod()
        {
            return MapPreviewCompat.TexCoordsTarget;
        }

        private static void Postfix(object __instance, ref Rect __result)
        {
            try
            {
                MapPreviewCompat.CropTexCoords(__instance, ref __result);
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " Map Preview crop patch threw: " + e, 762195892);
            }
        }
    }

    /// <summary>Before the window queues a preview, make its texture big enough - see
    /// <see cref="MapPreviewCompat.PrepareWindow"/>. Afterwards, give the window the surface level's shape
    /// instead of a tall sliver - see <see cref="MapPreviewCompat.FixWindowAspect"/>.</summary>
    [HarmonyPatch]
    public static class Patch_MapPreview_ABWindowAspect
    {
        private static bool Prepare()
        {
            return MapPreviewCompat.Active && MapPreviewCompat.OnWorldTileSelectedTarget != null;
        }

        private static MethodBase TargetMethod()
        {
            return MapPreviewCompat.OnWorldTileSelectedTarget;
        }

        // Arguments by position: Resolve only arms this patch for the exact
        // (World, PlanetTile, MapParent) signature.
        private static void Prefix(object __instance, RimWorld.Planet.World __0,
            RimWorld.Planet.PlanetTile __1, MapParent __2, out IntVec2 __state)
        {
            __state = default;
            try
            {
                if (ABV2.Enabled && ABV2.BandCount > 1)
                {
                    __state = MapPreviewCompat.PrepareWindow(__instance, __0, __1, __2);
                }
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " Map Preview window size patch threw: " + e, 762195908);
            }
        }

        private static void Postfix(object __instance, IntVec2 __state)
        {
            try
            {
                if (ABV2.Enabled && ABV2.BandCount > 1)
                {
                    MapPreviewCompat.FixWindowAspect(__instance, __state);
                }
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " Map Preview window aspect patch threw: " + e, 762195917);
            }
        }
    }

    /// <summary>Make the seed-reroll candidate grid usable on a banded map - see
    /// <see cref="MapPreviewCompat.FixRerollGrid"/> for the arithmetic that otherwise leaves
    /// the window empty.
    ///
    /// A POSTFIX that repairs two of their statics, rather than a prefix that reimplements
    /// the method: their layout maths (element width, the trim loop) is correct and only the
    /// aspect is wrong, so replacing the body would duplicate work that can silently drift
    /// out of step on their next update.</summary>
    [HarmonyPatch]
    public static class Patch_MapPreview_ABRerollGrid
    {
        private static bool Prepare()
        {
            return MapPreviewCompat.Active && MapPreviewCompat.RerollGridTarget != null;
        }

        private static MethodBase TargetMethod()
        {
            return MapPreviewCompat.RerollGridTarget;
        }

        private static void Postfix(object __instance, int elementsPerRow)
        {
            try
            {
                if (ABV2.Enabled && ABV2.BandCount > 1)
                {
                    MapPreviewCompat.FixRerollGrid(__instance, elementsPerRow);
                }
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " Map Preview reroll grid patch threw: " + e, 762195895);
            }
        }
    }

    /// <summary>
    /// The widget maps the cursor through the full height of its map. A stacked preview is
    /// drawn cropped to the surface band, so move the row into that band. A preview that is
    /// not a stack of the current layout keeps the widget's own answer.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_MapPreview_ABTooltipCell
    {
        private static bool Prepare()
        {
            return MapPreviewCompat.Active && MapPreviewCompat.MapPosFromScreenPosTarget != null;
        }

        private static MethodBase TargetMethod()
        {
            return MapPreviewCompat.MapPosFromScreenPosTarget;
        }

        private static void Postfix(object __instance, Rect mapRect, Vector2 screenPos, ref IntVec3 __result)
        {
            try
            {
                if (!ABV2.Enabled || ABV2.BandCount <= 1 || mapRect.height <= 0f)
                {
                    return;
                }
                Map map = MapPreviewCompat.PreviewMapOf(__instance);
                if (map == null)
                {
                    return;
                }
                // The caller reads the terrain grid at this cell with no bounds check.
                if (!MapPreviewCompat.TryBandRows(new IntVec2(map.Size.x, map.Size.z), out int minZ, out int height) || height <= 1)
                {
                    return;
                }
                float f = Mathf.Clamp01(1f - screenPos.y / mapRect.height);
                int z = minZ + Mathf.Clamp(Mathf.RoundToInt(f * (height - 1)), 0, height - 1);
                __result = new IntVec3(__result.x, 0, Mathf.Clamp(z, 0, map.Size.z - 1));
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " Map Preview tooltip patch threw: " + e, 762195894);
            }
        }
    }
}
