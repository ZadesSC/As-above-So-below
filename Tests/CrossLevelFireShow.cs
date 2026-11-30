using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using HarmonyLib;
using RimWorld;
using Rwtf;
using UnityEngine;
using Verse;

// Shared by the cross-level fire scenarios: fire a weapon through its verb's real
// TryCastShot, follow the round, and (under `rwtf run --rendered`) save a real rendered frame
// per game frame while it flies. Frames go to "<run folder>.frames/" beside the run, each with
// a JSON sidecar giving the screen position of the marked points, so they can be labelled
// afterwards. Uses no mod types, so it also runs against older builds of the mod.
public static class CrossLevelFireShow
{
    public static bool Enabled =>
        Environment.GetEnvironmentVariable("RWTF_RENDERED") == "1"
        && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("RWTF_OUTPUT"));

    public static string Dir =>
        Environment.GetEnvironmentVariable("RWTF_OUTPUT").TrimEnd('/', '\\') + ".frames";

    /// <summary>Generated colonists are sometimes incapable of violence, and the game logs an
    /// error when such a pawn's shooting accuracy is read. Give a shooter peaceable-free
    /// backstories and drop any trait that forbids violence.</summary>
    public static void MakeAbleToShoot(Pawn pawn)
    {
        if (!pawn.WorkTagIsDisabled(WorkTags.Violent))
            return;
        var story = pawn.story;
        BackstoryDef Clean(BackstorySlot slot) => DefDatabase<BackstoryDef>.AllDefsListForReading
            .First(b => b.slot == slot && b.workDisables == WorkTags.None && b.requiredWorkTags == WorkTags.None);
        if (story.Childhood != null && story.Childhood.workDisables != WorkTags.None)
            story.Childhood = Clean(BackstorySlot.Childhood);
        if (story.Adulthood != null && story.Adulthood.workDisables != WorkTags.None)
            story.Adulthood = Clean(BackstorySlot.Adulthood);
        foreach (var trait in story.traits.allTraits.ToList())
            if ((trait.def.disabledWorkTags & WorkTags.Violent) != 0)
                story.traits.RemoveTrait(trait);
        pawn.Notify_DisabledWorkTypesChanged();
    }

    /// <summary>Fire the verb's real TryCastShot at <paramref name="target"/>.</summary>
    public static bool CastShot(Verb verb, LocalTargetInfo target)
    {
        AccessTools.Field(typeof(Verb), "currentTarget").SetValue(verb, target);
        var destination = AccessTools.Field(typeof(Verb), "currentDestination");
        if (destination != null)
            destination.SetValue(verb, target);
        return (bool)AccessTools.Method(typeof(Verb), "TryCastShot").Invoke(verb, null);
    }

    /// <summary>Daylight for the photographs only: the fixture's clock starts at midnight.
    /// Rendered runs only; the shots themselves do not read the sun.</summary>
    public static void Daylight(bool on)
    {
        if (!Enabled)
            return;
        var harmony = new Harmony("aasb.test.cross-level-fire-daylight");
        var sun = AccessTools.Method(typeof(GenCelestial), nameof(GenCelestial.CurCelestialSunGlow), new[] { typeof(Map) });
        if (on)
            harmony.Patch(sun, postfix: new HarmonyMethod(typeof(CrossLevelFireShow), nameof(FullSun)));
        else
            harmony.Unpatch(sun, HarmonyPatchType.Postfix, harmony.Id);
    }

    private static void FullSun(ref float __result) => __result = 1f;

    /// <summary>Show one level, the way the player switches levels. The mod draws one level
    /// at a time and holds the camera to it.</summary>
    public static void ViewLevel(Map map, int band)
    {
        var view = AccessTools.TypeByName("AsAboveSoBelow.ABBandView");
        AccessTools.Method(view, "SetBand").Invoke(null, new object[] { map, band, true });
    }

    /// <summary>Startup dialogs (Combat Extended opens one) would cover the photographs.</summary>
    public static void CloseDialogs()
    {
        if (!Enabled)
            return;
        foreach (var window in Find.WindowStack.Windows.Where(w => w.layer == WindowLayer.Dialog).ToList())
            Find.WindowStack.TryRemove(window, doCloseSound: false);
    }

    public static HashSet<Thing> Projectiles(Map map) =>
        new HashSet<Thing>(map.listerThings.AllThings.Where(t => t.def.projectile != null && t.Spawned));

    public static void Capture(Context c, string name, params object[] marks)
    {
        if (!Enabled)
            return;
        Directory.CreateDirectory(Dir);
        var capture = AppDomain.CurrentDomain.GetAssemblies()
            .Select(a => a.GetType("UnityEngine.ScreenCapture", false))
            .FirstOrDefault(t => t != null);
        if (capture == null)
        {
            c.Event("show-frame-unavailable", new { name });
            return;
        }
        capture.GetMethod("CaptureScreenshot", new[] { typeof(string), typeof(int) })
            .Invoke(null, new object[] { Path.Combine(Dir, name + ".png"), 1 });

        var camera = Find.Camera;
        var inv = CultureInfo.InvariantCulture;
        var json = new StringBuilder();
        json.Append("{\"file\":\"").Append(name).Append(".png\",\"tick\":").Append(Find.TickManager.TicksGame)
            .Append(",\"screen\":[").Append(Screen.width).Append(',').Append(Screen.height).Append(']')
            .Append(",\"camera\":[")
            .Append(camera.transform.position.x.ToString("R", inv)).Append(',')
            .Append(camera.transform.position.z.ToString("R", inv)).Append(',')
            .Append(camera.orthographicSize.ToString("R", inv)).Append("],\"marks\":[");
        for (int i = 0; i + 1 < marks.Length; i += 2)
        {
            var world = (Vector3)marks[i + 1];
            Vector3 screen = camera.WorldToScreenPoint(world);
            if (i > 0)
                json.Append(',');
            json.Append("{\"label\":\"").Append(((string)marks[i]).Replace("\"", "'")).Append("\",\"world\":[")
                .Append(world.x.ToString("R", inv)).Append(',').Append(world.z.ToString("R", inv))
                .Append("],\"screen\":[").Append(screen.x.ToString("R", inv)).Append(',')
                .Append(screen.y.ToString("R", inv)).Append("]}");
        }
        json.Append("]}");
        File.WriteAllText(Path.Combine(Dir, name + ".json"), json.ToString());
    }
}

/// <summary>
/// One shot, played over native frames: point the camera, let it settle, fire through the
/// verb's real TryCastShot, then follow the round frame by frame until it is gone.
/// </summary>
public sealed class CrossLevelShot
{
    public readonly string Name;
    private readonly int band;
    private readonly Vector3 cameraAt;
    private readonly float cameraSize;
    private readonly Func<bool> fire;
    private readonly Func<object[]> marks;
    private int step;
    private int wait;
    private int frame;

    public bool Fired;
    public Thing Round;
    public Vector3 RoundStart;
    public readonly List<string> Flight = new List<string>();

    public CrossLevelShot(string name, int band, Vector3 cameraAt, float cameraSize, Func<bool> fire, Func<object[]> marks)
    {
        Name = name;
        this.band = band;
        this.cameraAt = cameraAt;
        this.cameraSize = cameraSize;
        this.fire = fire;
        this.marks = marks;
    }

    private object[] Marks()
    {
        var list = new List<object>(marks());
        if (Round != null)
        {
            list.Add("round started here");
            list.Add(RoundStart);
            if (Round.Spawned)
            {
                list.Add("round");
                list.Add(Round.DrawPos);
            }
        }
        return list.ToArray();
    }

    /// <summary>Returns true when the shot is over.</summary>
    public bool Advance(Context c)
    {
        switch (step)
        {
            case 0:
                CrossLevelFireShow.CloseDialogs();
                CrossLevelFireShow.ViewLevel(c.Map, band);
                Find.CameraDriver.SetRootPosAndSize(cameraAt, cameraSize);
                wait = 30;
                step = 1;
                return false;
            case 1:
                if (--wait > 0)
                    return false;
                var before = CrossLevelFireShow.Projectiles(c.Map);
                Fired = fire();
                Round = CrossLevelFireShow.Projectiles(c.Map).FirstOrDefault(t => !before.Contains(t));
                if (Round != null)
                    RoundStart = Round.DrawPos;
                c.Event("show-shot", new { name = Name, fired = Fired, round = Round?.def.defName, start = RoundStart.ToString("F2") });
                CrossLevelFireShow.Capture(c, Name + "-00", Marks());
                frame = 1;
                step = 2;
                return false;
            case 2:
                if (Round != null && Round.Spawned && frame < 30)
                {
                    Flight.Add(Round.DrawPos.ToString("F2"));
                    CrossLevelFireShow.Capture(c, Name + "-" + frame.ToString("00"), Marks());
                    frame++;
                    return false;
                }
                CrossLevelFireShow.Capture(c, Name + "-end", Marks());
                c.Event("show-flight", new { name = Name, frames = frame, positions = Flight.ToArray() });
                wait = 10;
                step = 3;
                return false;
            default:
                return --wait <= 0;
        }
    }
}
