// #153. Append to Tests/MountainRim.cs and run aasb.map-lifetime on its pinned tile 13
// (finite-no-pawn-v2, width 126, seed 71001). The runner's native checkpoint reload
// crosses MemoryUtility on the loader thread. Assert on the main thread before another
// game can mask a missed release. Use singleMap=1 to test individual removal. For
// uninstalled=1, start the disposable profile with both floor counts set to zero before launch.
public sealed class MapLifetimeFixture : MountainRimFixture
{
    internal static readonly Harmony Observer = new("aasb.tests.map-lifetime");
    internal static readonly Type Dressing = AccessTools.TypeByName("AsAboveSoBelow.ABBandDressing");
    internal static int DressingSteps;

    public override FixtureContract Contract
    {
        get
        {
            var contract = base.Contract;
            contract.Id = "aasb-map-lifetime";
            contract.Intent = "Check generation, draw and map cache lifetimes across native reload";
            contract.Interventions = contract.Interventions.Concat(new[] {
                "nested-draw-fault", "pending-transit-record", "teardown-observer", "two-test-pawns",
                "interrupted-capture", "transit-buffers", "optional-uninstalled-shadow-memo"
            }).ToArray();
            return contract;
        }
    }

    protected override void ConfigureLevels(Context c)
    {
        base.ConfigureLevels(c);
    }

    public override void Setup(Context c)
    {
        if (c.Parameter("uninstalled") == "1")
        {
            c.Check("renderer starts uninstalled", !ABStackedWaylith.Installed);
            Observer.Patch(AccessTools.Method(typeof(ABStackedWaylith), nameof(ABStackedWaylith.Ensure)),
                prefix: new HarmonyMethod(typeof(MapLifetimeFixture), nameof(SkipInstallation)));
        }
        DressingSteps = 0;
        Observer.Patch(AccessTools.Method(Dressing, "Dress"),
            prefix: new HarmonyMethod(typeof(MapLifetimeFixture), nameof(DressingStarted)));
        base.Setup(c);
    }

    static bool SkipInstallation(ref bool __result)
    {
        __result = false;
        return false;
    }

    static void DressingStarted() =>
        DressingSteps = ((List<GenStepWithParams>)AccessTools.Field(Dressing, "ranSteps").GetValue(null)).Count;

    public override void Teardown(Context c) => Observer.UnpatchAll(Observer.Id);
}

public sealed class MapLifetime : Rwtf.Scenario
{
    public override string Id => "aasb.map-lifetime";
    public override string Intent => "Release outgoing references without disabling the incoming map";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2", "brrainz.harmony" };
    public override string[] RequiredCapabilities => new[] { "generated-map", "save-reload" };
    public override FixtureProvider Fixture => new MapLifetimeFixture();

    static readonly (Type owner, string field)[] CacheOwners = {
        (typeof(Patch_SunShadows_ABStackedRect), "lastMap"),
        (typeof(ABStackedReach), "map"),
        (typeof(ABStackedCull), "extentMap"),
    };
    static readonly Type RendererState = AccessTools.Inner(typeof(ABStackedWaylith), "State");
    static readonly FieldInfo PayloadImages = AccessTools.Field(AccessTools.Inner(typeof(ABStackedWaylith), "Payload"), "images");
    static string[] retained, beforeClear, atClear, afterMaintenance;
    static System.WeakReference<Map> outgoing;
    static Retirement outgoingImage;

    // Weak keys let an image, texture or map go even if the observer is kept alive.
    // The token contains only counters, and follows the exact image from a real payload.
    sealed class Retirement
    {
        public int Captured, PayloadReleases, Retirements, TextureReleases;
    }

    static System.Runtime.CompilerServices.ConditionalWeakTable<ABStacked.Image, Retirement> images;
    static System.Runtime.CompilerServices.ConditionalWeakTable<RenderTexture, Retirement> textures;

    static bool IsOutgoing(object map) =>
        map != null && outgoing != null && outgoing.TryGetTarget(out Map original) && ReferenceEquals(original, map);

    static void Captured(object __result)
    {
        if (atClear != null || __result == null || !IsOutgoing(Find.CurrentMap)) return;
        foreach (var image in (List<ABStacked.Image>)PayloadImages.GetValue(__result))
        {
            if (image.rt == null) continue;
            var token = images.GetValue(image, _ => new Retirement());
            textures.GetValue(image.rt, _ => token);
            System.Threading.Interlocked.Increment(ref token.Captured);
        }
    }

    static void ReleasedFromPayload(ABStacked.Image __0, bool __runOriginal)
    {
        if (__runOriginal && images.TryGetValue(__0, out var token))
            System.Threading.Interlocked.Increment(ref token.PayloadReleases);
    }

    static void RetiredImage(ABStacked.Image __0, bool __runOriginal)
    {
        if (__runOriginal && images.TryGetValue(__0, out var token))
            System.Threading.Interlocked.Increment(ref token.Retirements);
    }

    static void ReleasedTexture(RenderTexture __instance, bool __runOriginal)
    {
        if (__runOriginal && textures.TryGetValue(__instance, out var token))
            System.Threading.Interlocked.Increment(ref token.TextureReleases);
    }

    static void BeforeClear()
    {
        if (atClear != null) return;
        beforeClear = CacheOwners.Where(x => IsOutgoing(Field(x.owner, x.field))).Select(x => x.field).ToArray();
        if (images == null || !IsOutgoing(Field(typeof(ABStacked), "lastMap"))) return;
        foreach (var image in (ABStacked.Image[])Field(typeof(ABStacked), "images"))
        {
            if (image == null || image.rt == null || !images.TryGetValue(image, out var token) || token.Captured == 0) continue;
            outgoingImage = token;
            break;
        }
    }

    static string[] OutgoingRoots()
    {
        var roots = new List<string>();
        foreach (var (owner, field) in CacheOwners.Concat(new[] {
            (typeof(ABStacked), "lastMap"), (RendererState, "keepMap")
        }))
            if (IsOutgoing(Field(owner, field))) roots.Add(owner.Name + "." + field);
        foreach (Section section in ((System.Collections.IDictionary)Field(RendererState, "entries")).Keys)
            if (IsOutgoing(section.map)) { roots.Add("entries"); break; }
        if (Count(typeof(ABStacked), "plan") != 0) roots.Add("plan");
        return roots.ToArray();
    }

    static void AfterMaintain()
    {
        if (atClear != null && afterMaintenance == null && !IsOutgoing(Find.CurrentMap))
            afterMaintenance = OutgoingRoots();
    }

    static Pawn outer, inner;
    static bool nested, localized, bothLocalized, bothTargets, innerRestored;
    static readonly Func<Stance_Busy, LocalTargetInfo> GameplayFocus =
        AccessTools.MethodDelegate<Func<Stance_Busy, LocalTargetInfo>>(
            AccessTools.Method(typeof(Patch_PawnRenderUtility_ABAimAngle), "GameplayFocus"));
    bool callbacksReleased, focusRestored;

    static object Field(Type owner, string name) => AccessTools.Field(owner, name).GetValue(null);
    static int Count(Type owner, string name) => ((System.Collections.ICollection)Field(owner, name)).Count;

    static void AfterClear()
    {
        if (atClear != null) return;
        var held = new List<string>();
        foreach (var (owner, field) in new[] {
            (typeof(Patch_SunShadows_ABStackedRect), "lastMap"),
            (typeof(ABStackedReach), "map"), (typeof(ABStackedCull), "extentMap"),
            (typeof(ABBands), "memo"),
            (typeof(Patch_MixedBiome_ABBandBiomeAt), "memo"), (typeof(ABRangeOverlay), "cachedMap"),
            (typeof(ABDesignatorClamp), "cachedMap"), (typeof(ABDesignatorClamp), "cachedBands"),
            (typeof(ProgressRendererCompat), "pinnedMap"), (typeof(ProgressRendererCompat), "pinnedMarkers")
        })
            if (Field(owner, field) != null) held.Add(owner.Name + "." + field);
        foreach (string queue in new[] { "reconcileQueue", "restoreQueue", "holding", "crossingsToTick" })
            if (Count(typeof(ABWormholePather), queue) != 0) held.Add(queue);
        foreach (string buffer in new[] { "clips", "pendingWrites" })
            if (Count(typeof(ABStairAnim), buffer) != 0) held.Add(buffer);
        retained = held.ToArray();
        atClear = ABStackedWaylith.Installed ? OutgoingRoots() : Array.Empty<string>();
    }

    sealed class DrawFault : Exception { }

    // Interrupt the outer draw after a recursive invocation. The inner finalizer
    // must leave the localized cell alone until the outer finalizer runs.
    static void DuringDraw(Pawn pawn)
    {
        if (outer == null) return;
        var stance = (Stance_Busy)outer.stances.curStance;
        var other = (Stance_Busy)inner.stances.curStance;
        if (pawn == inner)
        {
            bothLocalized = !stance.focusTarg.HasThing && !other.focusTarg.HasThing;
            bothTargets = GameplayFocus(stance).Thing == inner && GameplayFocus(other).Thing == outer;
            return;
        }
        if (pawn != outer || nested) return;
        nested = true;
        IntVec3 cell = stance.focusTarg.Cell;
        PawnRenderUtility.DrawEquipmentAndApparelExtras(inner, inner.DrawPos, Rot4.North, default);
        innerRestored = other.focusTarg.Thing == outer && !stance.focusTarg.HasThing
            && stance.focusTarg.Cell == cell && GameplayFocus(stance).Thing == inner;
        PawnRenderUtility.DrawEquipmentAndApparelExtras(pawn, pawn.DrawPos, Rot4.North, default);
        localized = !stance.focusTarg.HasThing && stance.focusTarg.Cell == cell
            && ABBands.CompOf(pawn.Map).BandOf(cell) == 1;
        throw new DrawFault();
    }

    // Model a tick interrupted after its scratch buffers were filled. No valid
    // job id is assigned, so this sentinel cannot become a saved order.
    static void StageTransit(Pawn pawn)
    {
        void Stage(Type type, string live, string buffer)
        {
            var records = (System.Collections.IDictionary)Field(type, live);
            var pending = (System.Collections.IList)Field(type, buffer);
            var record = Activator.CreateInstance(records.GetType().GetGenericArguments()[1], true);
            AccessTools.Field(record.GetType(), "pawn").SetValue(record, pawn);
            records.Add(pawn.thingIDNumber, record);
            pending.Add(live == "holding" ? record : Activator.CreateInstance(
                pending.GetType().GetGenericArguments()[0], pawn.thingIDNumber, record));
        }
        Stage(typeof(ABWormholePather), "holding", "crossingsToTick");
        Stage(typeof(ABStairAnim), "clips", "pendingWrites");
    }

    // Look through an opening, so the outgoing map has a lower floor's image to release.
    public override void Checkpoint(Context c)
    {
        var bands = ABBands.CompOf(c.Map);
        if (ABBandView.CurrentBand(c.Map) == 2) return;
        ABBandView.SetBand(c.Map, 2, false);
        Find.CameraDriver.SetRootPosAndSize(bands.RectOfBand(2).ContractedBy(16).Cells
            .First(x => x.GetTerrain(c.Map) == ABDefOf.AB_OpenAir).ToVector3Shifted(), 14f);
    }

    public override void Assert(Context c)
    {
        if (c.Parameter("singleMap") == "1")
        {
            CheckSingleRemoval(c);
            return;
        }
        retained = beforeClear = atClear = afterMaintenance = null;
        outgoingImage = null;
        outgoing = new System.WeakReference<Map>(c.Map);
        var observer = MapLifetimeFixture.Observer;
        // Disposing the old game is the last main-thread step before the load's long event,
        // during which ABStacked.Maintain lets go of the map.
        observer.Patch(AccessTools.Method(typeof(Game), nameof(Game.Dispose)),
            prefix: new HarmonyMethod(typeof(MapLifetime), nameof(BeforeClear)));
        observer.Patch(AccessTools.Method(typeof(Verse.Profile.MemoryUtility), "ClearAllMapsAndWorld"),
            postfix: new HarmonyMethod(typeof(MapLifetime), nameof(AfterClear)));
        if (c.Parameter("uninstalled") != "1")
        {
            images = new();
            textures = new();
            observer.Patch(AccessTools.Method(AccessTools.Inner(typeof(ABStackedWaylith), "Feature"), "CaptureFrame"),
                postfix: new HarmonyMethod(typeof(MapLifetime), nameof(Captured)));
            observer.Patch(AccessTools.Method(typeof(ABStacked), "ReleaseRef"),
                postfix: new HarmonyMethod(typeof(MapLifetime), nameof(ReleasedFromPayload)));
            observer.Patch(AccessTools.DeclaredMethod(typeof(ABStackedWaylith), nameof(ABStackedWaylith.Forget), new[] { typeof(ABStacked.Image) }),
                postfix: new HarmonyMethod(typeof(MapLifetime), nameof(RetiredImage)));
            observer.Patch(AccessTools.DeclaredMethod(typeof(RenderTexture), nameof(RenderTexture.Release), Type.EmptyTypes),
                postfix: new HarmonyMethod(typeof(MapLifetime), nameof(ReleasedTexture)));
        }
        observer.Patch(AccessTools.Method(typeof(ABStacked), "Maintain"),
            postfix: new HarmonyMethod(typeof(MapLifetime), nameof(AfterMaintain)));
        observer.Patch(AccessTools.Method(typeof(PawnRenderUtility), "DrawEquipmentAndApparelExtras"),
            prefix: new HarmonyMethod(typeof(MapLifetime), nameof(DuringDraw)) { priority = Priority.Last });

        var map = c.Map;
        var bands = ABBands.CompOf(map);
        if (c.Parameter("uninstalled") == "1")
        {
            var patch = typeof(Patch_SunShadows_ABStackedRect);
            var rect = AccessTools.Method(AccessTools.TypeByName("Verse.SectionLayer_SunShadows"), "GetSunShadowsViewRect");
            rect.Invoke(null, new object[] { map, bands.RectOfBand(1) });
            c.Check("shadow memo populated without installing the renderer",
                !ABStackedWaylith.Installed && ReferenceEquals(Field(patch, "lastMap"), map));
        }
        var ground = bands.RectOfBand(1).First(x => x.Standable(map) && !x.Fogged(map) && !map.areaManager.BuildRoof[x]);
        var sky = bands.RectOfBand(2).First(x => x.Standable(map) && x.GetTerrain(map) != ABDefOf.AB_OpenAir);
        var pawn = c.SpawnPawn("observer", "Colonist", ground, Faction.OfPlayer);
        var target = c.SpawnPawn("focus", "Colonist", sky, Faction.OfPlayer);
        var prior = pawn.stances.curStance;
        var priorTarget = target.stances.curStance;
        var other = new Stance_Cooldown(60, pawn, null);
        var stance = new Stance_Cooldown(60, target, null);
        bool caught = false;
        nested = localized = bothLocalized = bothTargets = innerRestored = false;
        try
        {
            pawn.stances.SetStance(stance);
            target.stances.SetStance(other);
            outer = pawn;
            inner = target;
            PawnRenderUtility.DrawEquipmentAndApparelExtras(pawn, pawn.DrawPos, Rot4.North, default);
        }
        catch (DrawFault) { caught = true; }
        finally
        {
            outer = inner = null;
            target.stances.SetStance(priorTarget);
            pawn.stances.SetStance(prior);
        }
        c.Check("cross-floor draw reached the injected fault", caught && nested);
        focusRestored = localized && bothLocalized && bothTargets && innerRestored
            && stance.focusTarg.Thing == target && other.focusTarg.Thing == pawn;
        c.Event("nested-focus", new { localized, bothLocalized, bothTargets, innerRestored,
            unwound = stance.focusTarg.Thing == target && other.focusTarg.Thing == pawn });

        c.Check("dressing saw generation parameters", MapLifetimeFixture.DressingSteps > 0);
        callbacksReleased = Count(MapLifetimeFixture.Dressing, "ranSteps") == 0;

        new Designator_AreaBuildRoof().CanDesignateCell(ground);
        c.Check("clamp holds the outgoing map and bands", Field(typeof(ABDesignatorClamp), "cachedMap") == map
            && Field(typeof(ABDesignatorClamp), "cachedBands") == bands);
        // No optional mod required. Use a vanilla designation for the two cached corners.
        var renderer = typeof(ProgressRendererCompat);
        AccessTools.Method(renderer, "NotifyRenderingChanged").Invoke(null, new object[] { bands, true });
        AccessTools.Method(renderer, "BandCorners").Invoke(null, new object[] {
            map.designationManager, bands.RectOfBand(1), DesignationDefOf.Mine });
        c.Check("interrupted capture holds both corners", Field(renderer, "pinnedMap") == map
            && Count(renderer, "pinnedMarkers") == 2);
        StageTransit(pawn);
        c.Check("hold, clip and interrupted tick buffers populated", ABWormholePather.IsCrossing(pawn)
            && Count(typeof(ABWormholePather), "crossingsToTick") == 1
            && Count(typeof(ABStairAnim), "clips") == 1 && Count(typeof(ABStairAnim), "pendingWrites") == 1);
        var cells = ABRangeOverlay.ReachSet(map, bands, 1, null, pawn, ground, 4, 0, ABRangeOverlay.Kind.Verb);
        ABWormholePather.QueueRestore(map, new List<ABWormholePather.TransitRecord> { new() });
        c.Check("outgoing map owns the biome, range and transit state",
            map.BiomeAt(ground) == map.Biome
            && Field(typeof(Patch_MixedBiome_ABBandBiomeAt), "memo") != null
            && cells.Count > 0 && Field(typeof(ABRangeOverlay), "cachedMap") == map
            && Count(typeof(ABWormholePather), "restoreQueue") > 0);
    }

    // Prime each cache through its normal producer, then remove the map with no frame or
    // foreground switch between the precondition and the immediate ownership check.
    static bool PrimeOwners(Map map)
    {
        var bands = ABBands.CompOf(map);
        if (bands?.Banded != true) return false;
        var view = bands.RectOfBand(bands.surfaceBand + 1);
        ABStackedReach.Compute(map, bands, bands.surfaceBand + 1, view);
        var section = map.mapDrawer.SectionAt(view.CenterCell);
        AccessTools.Method(typeof(ABStackedCull), "PrintedExtent").Invoke(null, new object[] { section });
        AccessTools.Method(AccessTools.TypeByName("Verse.SectionLayer_SunShadows"), "GetSunShadowsViewRect")
            .Invoke(null, new object[] { map, view });
        return CacheOwners.All(x => ReferenceEquals(map, Field(x.owner, x.field)))
            && ((Array)Field(typeof(ABStackedReach), "open")).Length > 0
            && ((bool[])Field(typeof(ABStackedCull), "extentValid")).Any(x => x);
    }

    static void CheckSingleRemoval(Context c)
    {
        var active = c.Map;
        foreach (bool matching in new[] { false, true })
        {
            int tile = Enumerable.Range(0, Find.WorldGrid.TilesCount).First(i =>
                !Find.WorldGrid[i].WaterCovered && Find.WorldGrid[i].PrimaryBiome == active.Biome &&
                Find.WorldGrid[i].hilliness == Hilliness.Mountainous && !Find.WorldObjects.AnyWorldObjectAt(i));
            var parent = (MapParent)WorldObjectMaker.MakeWorldObject(WorldObjectDefOf.Settlement);
            parent.Tile = tile;
            parent.SetFaction(Faction.OfPlayer);
            Find.WorldObjects.Add(parent);
            var victim = MapGenerator.GenerateMap(new IntVec3(active.Size.x, 1, active.Size.x), parent, parent.MapGeneratorDef);
            Current.Game.CurrentMap = active;
            Map owner = matching ? victim : active;
            c.Check("populated cache owners before " + (matching ? "matching" : "unrelated") + " removal", PrimeOwners(owner));
            Current.Game.DeinitAndRemoveMap(victim, false);
            var owners = CacheOwners.Select(x => (Map)Field(x.owner, x.field)).ToArray();
            c.Check(matching ? "matching removal cleared every owner immediately" : "unrelated removal preserved every owner",
                Find.CurrentMap == active && Find.Maps.Contains(active) && !Find.Maps.Contains(victim)
                    && owners.All(map => ReferenceEquals(map, matching ? null : active)),
                owners.Select(map => map?.uniqueID).ToArray());
        }
    }

    public override void AfterReload(Context c)
    {
        var bands = ABBands.CompOf(c.Map);
        c.Check("incoming component and surface biome resolve", bands == c.Map.GetComponent<ABBandMap>()
            && c.Map.BiomeAt(bands.RectOfBand(1).CenterCell) == c.Map.Biome);
        if (c.Parameter("singleMap") == "1") return;
        if (c.Parameter("uninstalled") == "1")
            c.Check("shadow memo held until the load without installation",
                beforeClear?.Contains("lastMap") == true && !ABStackedWaylith.Installed);
        else
        {
            string[] later = OutgoingRoots();
            c.Check("all three outgoing cache owners existed before full teardown",
                beforeClear?.Length == CacheOwners.Length, beforeClear);
            int captured = outgoingImage == null ? 0 : System.Threading.Volatile.Read(ref outgoingImage.Captured);
            int payloadReleases = outgoingImage == null ? 0 : System.Threading.Volatile.Read(ref outgoingImage.PayloadReleases);
            int textureReleases = outgoingImage == null ? 0 : System.Threading.Volatile.Read(ref outgoingImage.TextureReleases);
            int retirements = outgoingImage == null ? 0 : System.Threading.Volatile.Read(ref outgoingImage.Retirements);
            // The engine can call Release again when the same wrapper is destroyed.
            c.Check("the outgoing image lost its payload references and retired exactly once",
                captured > 0 && payloadReleases == captured && retirements == 1 && textureReleases > 0,
                new { captured, payloadReleases, retirements, textureReleases });
            c.Check("deferred outgoing roots cleared on maintenance",
                afterMaintenance != null && afterMaintenance.Length == 0 && later.Length == 0,
                new { atClear, afterMaintenance, later });
        }
        c.Check("draw, carve and outgoing game released their references",
            focusRestored && callbacksReleased && retained != null && retained.Length == 0,
            new { focusRestored, callbacksReleased, retained });
    }
}
