// #458. Append to Tests/MountainRim.cs and run aasb.load-gap on its pinned tile 13
// (finite-no-pawn-v2, width 126, seed 71001), rendered or not.
//
// Loading a save clears the map list and then resets the current map index, on the loading
// thread, while the main thread keeps running frames. Find.CurrentMap throws in between. The
// real gap is a few instructions long, so this test holds the loading thread there until the
// main thread has run "frames" (default 30) camera updates and captures. Nothing else about
// the load changes. Rendered runs also take screenshots.
public sealed class LoadGap : Rwtf.Scenario
{
    public override string Id => "aasb.load-gap";
    public override string Intent => "Nothing in the mod reads the current map while a load is replacing the maps";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2", "brrainz.harmony" };
    public override string[] RequiredCapabilities => new[] { "generated-map", "save-reload" };
    public override FixtureProvider Fixture => new MountainRimFixture();

    static readonly Harmony hooks = new Harmony("aasb.tests.load-gap");
    static readonly SortedDictionary<string, int> thrown = new SortedDictionary<string, int>(StringComparer.Ordinal);
    static readonly AccessTools.FieldRef<CameraDriver, Vector3> rootPos = AccessTools.FieldRefAccess<CameraDriver, Vector3>("rootPos");
    static readonly AccessTools.FieldRef<CameraDriver, float> rootSize = AccessTools.FieldRefAccess<CameraDriver, float>("rootSize");
    static string output, firstErrors = "";
    static bool watching, heldStale, switchesOn, timedOut;
    static volatile bool open;
    static int wanted, cameraFrames, captures, logged, mainThread;
    static int checkpoints, after, lowerPasses, composites;
    static float north, south, half, minZ, maxZ;
    static Game outgoing;

    public override void Checkpoint(Context c)
    {
        // The same view as after the load, to compare.
        if (++checkpoints == 1) ViewOpening(c.Map);
        if (checkpoints == 10) Shot(c.Output, "before-load");
    }

    public override void Assert(Context c)
    {
        output = c.Output;
        wanted = int.Parse(c.Parameter("frames", "30"));
        if (wanted < 10) throw new Unsupported("frames must be at least 10");
        outgoing = Current.Game;
        mainThread = Environment.CurrentManagedThreadId;
        hooks.Patch(AccessTools.Method(typeof(Verse.Profile.MemoryUtility), "ClearAllMapsAndWorld"),
            transpiler: new HarmonyMethod(typeof(LoadGap), nameof(HoldAfterClear)));
        hooks.Patch(AccessTools.Method(typeof(CameraDriver), nameof(CameraDriver.Update)),
            postfix: new HarmonyMethod(typeof(LoadGap), nameof(CameraUpdated)) { priority = Priority.Last, after = new[] { "astryl.asabovesobelow" } });
        hooks.Patch(AccessTools.Method(AccessTools.Inner(typeof(ABStackedWaylith), "Feature"), "CaptureFrame"),
            postfix: new HarmonyMethod(typeof(LoadGap), nameof(Captured)));
        hooks.Patch(AccessTools.Method(typeof(LongEventHandler), nameof(LongEventHandler.LongEventsOnGUI)),
            postfix: new HarmonyMethod(typeof(LoadGap), nameof(Label)));
        AppDomain.CurrentDomain.FirstChanceException += Thrown;
        Application.logMessageReceivedThreaded += Logged;
        watching = true;
    }

    // Not an iterator: its generated class would need a Harmony type before Harmony has loaded.
    static IEnumerable<CodeInstruction> HoldAfterClear(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        var clear = AccessTools.Method(typeof(List<Map>), "Clear");
        int at = code.FindIndex(i => i.Calls(clear));
        if (at < 0 || code.FindLastIndex(i => i.Calls(clear)) != at) throw new InvalidOperationException("Expected one maps.Clear()");
        code.Insert(at + 1, new CodeInstruction(System.Reflection.Emit.OpCodes.Call, AccessTools.Method(typeof(LoadGap), nameof(Hold))));
        return code;
    }

    static void Hold()
    {
        if (!watching || Current.Game != outgoing) return;
        heldStale = Environment.CurrentManagedThreadId != mainThread && Find.Maps.Count == 0 && Current.Game.currentMapIndex >= 0;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        open = true;
        while ((System.Threading.Volatile.Read(ref cameraFrames) < wanted || System.Threading.Volatile.Read(ref captures) < wanted) && !timedOut)
        {
            System.Threading.Thread.Sleep(1);
            timedOut = clock.Elapsed.TotalSeconds > 30;
        }
        open = false;
        switchesOn = ABGuard.On(ABGuard.Camera) && ABGuard.On(ABGuard.Rendering);
    }

    // Sees exceptions that are caught without a log line too.
    static void Thrown(object sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e)
    {
        if (!watching || Environment.CurrentManagedThreadId != mainThread) return;
        string where = Environment.StackTrace.Split('\n').FirstOrDefault(l => l.Contains(" AsAboveSoBelow."))?.Trim();
        if (where == null) return;
        string key = (open ? "in the gap: " : "") + e.Exception.GetType().Name + " " + where;
        thrown[key] = thrown.TryGetValue(key, out int n) ? n + 1 : 1;
    }

    static void Logged(string text, string stack, LogType type)
    {
        if (type == LogType.Error && text.Contains("[As above, So below]")) System.Threading.Interlocked.Increment(ref logged);
        else return;
        firstErrors += string.Join("\n", text.Split('\n').Where(l => !l.StartsWith("[Ref")).Select(l => l.Length > 150 ? l.Substring(0, 150) + "..." : l).Take(5)) + "\n\n";
    }

    static void Label()
    {
        if (!open || Event.current.type != EventType.repaint) return;
        Text.Font = GameFont.Medium;
        Widgets.Label(new Rect(20, 20, 1200, 60), "TEST: loading thread held between maps.Clear() and currentMapIndex = -1\n"
            + "Frame " + cameraFrames + " of " + wanted + ". Errors logged by the mod so far: " + logged);
        Text.Font = GameFont.Tiny;
        Widgets.Label(new Rect(20, 80, 900, 300), firstErrors);
        Text.Font = GameFont.Small;
    }

    static void Captured()
    {
        if (open) System.Threading.Interlocked.Increment(ref captures);
        else if (after > 5 && after < 18 && ABStackedWaylith.PassCount > 0) lowerPasses++;
    }

    static void CameraUpdated(CameraDriver __instance)
    {
        if (!watching) return;
        if (open)
        {
            if (System.Threading.Interlocked.Increment(ref cameraFrames) == wanted - 8) Shot(output, "in-the-gap");
            return;
        }
        if (Current.Game == outgoing || LongEventHandler.ShouldWaitForEvent || Current.ProgramState != ProgramState.Playing) return;
        var map = Find.CurrentMap;
        if (map == null) return;
        switch (++after)
        {
            case 1: ViewOpening(map); break;
            case 6: composites = -ABStackedWaylith.SlotComposites.Sum(); break;
            case 18:
                composites += ABStackedWaylith.SlotComposites.Sum();
                ABBandView.SetBand(map, ABBands.CompOf(map).surfaceBand, false);
                ABBandView.TryBandBounds(map, out minZ, out maxZ);
                __instance.SetRootPosAndSize(new Vector3(63f, 0f, maxZ + 30f), 14f);
                break;
            case 24:
                half = rootSize(__instance);
                north = rootPos(__instance).z;
                Shot(output, "after-load-north-limit");
                break;
            case 30: __instance.SetRootPosAndSize(new Vector3(63f, 0f, minZ - 30f), 14f); break;
            case 36:
                south = rootPos(__instance).z;
                ViewOpening(map);
                break;
            case 44: Shot(output, "after-load"); break; // the load's fade has ended
        }
    }

    // An edge of the upper floor, half open air and half ground.
    static void ViewOpening(Map map)
    {
        var bands = ABBands.CompOf(map);
        int band = bands.surfaceBand + 1;
        CellRect floor = bands.RectOfBand(band);
        IntVec3 centre = floor.ContractedBy(16).Cells.Where(p => p.x % 4 == 0 && p.z % 4 == 0)
            .OrderBy(p => Math.Abs(CellRect.CenteredOn(p, 12).Cells.Count(q => q.GetTerrain(map) == ABDefOf.AB_OpenAir) - 312)).First();
        ABBandView.SetBand(map, band, false);
        Find.CameraDriver.SetRootPosAndSize(centre.ToVector3Shifted(), 14f);
    }

    static void Shot(string folder, string name)
    {
        if (Environment.GetEnvironmentVariable("RWTF_RENDERED") == "1")
            ScreenCapture.CaptureScreenshot(Path.Combine(folder, name + ".png"));
    }

    public override void AfterReload(Context c)
    {
        watching = false;
        c.Event("load-gap", new { heldStale, timedOut, cameraFrames, captures, logged, switchesOn, thrown, after, lowerPasses, composites,
            minZ, maxZ, half, north, south });
        c.Check("frames ran while the map list was empty and the index stale",
            heldStale && !timedOut && cameraFrames >= wanted && captures >= wanted, new { heldStale, timedOut, cameraFrames, captures });
        c.Check("the mod threw nothing on the main thread during the load", thrown.Count == 0, thrown);
        c.Check("the camera and rendering switches stayed on", switchesOn);
        c.Check("lower floors draw after the load", after >= 18 && lowerPasses >= 5 && composites > 0, new { after, lowerPasses, composites });
        c.Check("the camera stops at the floor's edges after the load", after >= 36 && half > 0
            && north <= maxZ + half * 0.5f + 0.01f && south >= minZ - half * 0.5f - 0.01f && north > south, new { minZ, maxZ, half, north, south });
    }

    public override void Teardown(Context c)
    {
        watching = false;
        AppDomain.CurrentDomain.FirstChanceException -= Thrown;
        Application.logMessageReceivedThreaded -= Logged;
        hooks.UnpatchAll(hooks.Id);
    }
}
