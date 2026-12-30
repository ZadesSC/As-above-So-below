using System;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Rwtf;
using UnityEngine;
using Verse;
using Verse.Sound;

// Build with MortarFlight.cs, MortarTargeting.cs and CrossLevelFireShow.cs. Run with --rendered, with and without Combat Extended.
public sealed class MortarShellViewScenario : Rwtf.Scenario
{
    private const int Slot = 32;
    private static readonly IntVec3 Source = new(84, 0, 12);
    private static readonly IntVec3 Aim = new(20, 0, 12);
    private static readonly CellRect Strip = new(40, 3, 40, 18);
    private static readonly System.Reflection.FieldInfo Draws =
        AccessTools.Field(AccessTools.TypeByName("AsAboveSoBelow.ABCombatRelay"), "relayDraws");
    private static readonly System.Reflection.FieldInfo HumRoot = AccessTools.Field(typeof(Sustainer), "worldRootObject");

    private static readonly (string name, string above, RoofDef roof, bool fogged, bool shown, bool heard)[] Covers =
    {
        ("open", "AB_OpenAir", null, false, true, true),
        ("roof", "AB_RoofSurface", RoofDefOf.RoofConstructed, false, true, true),
        ("mountain", "Soil", RoofDefOf.RoofRockThick, false, true, true),
        ("fogged-mountain", "Soil", RoofDefOf.RoofRockThick, true, false, true),
        ("built-floor", "Concrete", RoofDefOf.RoofConstructed, false, false, false),
    };

    private Building_Turret mortar;
    private Thing shell;
    private int cover, wait, drawsBefore, frames;
    private bool captured;

    public override string Id => "aasb.mortar-shell-view";
    public override string Intent => "Watch and hear a same-floor shell from the ground as it passes over roofs, mountain and a built floor";
    public override string EvidenceLevel => "direct-api";
    public override string ProgressionMode => "native-frames-v1";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2" };
    public override string[] RequiredDefs => new[] { "Turret_Mortar", "Shell_HighExplosive" };
    public override FixtureProvider Fixture => new MortarFlightFixture();

    public override void Setup(Context c)
    {
        foreach (IntVec3 cell in new CellRect(4, 2, 110, 20))
        {
            for (int band = 0; band < 4; band++)
            {
                IntVec3 here = cell + IntVec3.North * (band * Slot);
                MortarFlightScenario.Clear(c, here, c.Def<TerrainDef>(band == 0 ? "Sand" : "AB_OpenAir"));
                c.Map.fogGrid.Unfog(here);
            }
        }
        CrossLevelFireShow.Daylight(true);
    }

    public override bool AdvanceNative(Context c)
    {
        if (cover == Covers.Length)
            return true;
        var (name, above, roof, fogged, shown, heard) = Covers[cover];
        if (wait == 0)
        {
            CrossLevelFireShow.CloseDialogs();
            foreach (IntVec3 cell in Strip)
            {
                c.Map.roofGrid.SetRoof(cell, roof);
                c.Map.terrainGrid.SetTerrain(cell + IntVec3.North * Slot, c.Def<TerrainDef>(above));
                if (!fogged)
                    c.Map.fogGrid.Unfog(cell);
            }
            if (fogged)
                c.Map.fogGrid.Refog(Strip);
            CrossLevelFireShow.ViewLevel(c.Map, 0);
            Find.CameraDriver.SetRootPosAndSize(new Vector3(60f, 0f, AccessTools.TypeByName("CombatExtended.ProjectileCE") == null ? 26f : 38f), 26f);
        }
        if (wait++ < 20)
            return false;
        if (shell == null)
        {
            // A CE mortar that has fired has an empty magazine.
            mortar?.Destroy();
            var def = c.Def<ThingDef>("Turret_Mortar");
            mortar = (Building_Turret)GenSpawn.Spawn(
                ThingMaker.MakeThing(def, def.MadeFromStuff ? GenStuff.DefaultStuffFor(def) : null), Source, c.Map, Rot4.North);
            mortar.SetFaction(Faction.OfPlayer);
            MortarTargetingScenario.Load(c, mortar);
            var before = CrossLevelFireShow.Projectiles(c.Map);
            bool fired;
            Rand.PushState(412);
            try { fired = CrossLevelFireShow.CastShot(mortar.AttackVerb, Aim); }
            finally { Rand.PopState(); }
            shell = CrossLevelFireShow.Projectiles(c.Map).Except(before).Single();
            c.Check(name + " fires one shell", fired);
            // Skip the climb. CE's shells take longer than the run allows to watch in full.
            var step = AccessTools.Method(shell.GetType(), shell is Projectile ? "TickInterval" : "Tick");
            while (shell.Spawned && shell.Position.x > 74)
                step.Invoke(shell, shell is Projectile ? new object[] { 1 } : null);
            frames = 0;
            captured = false;
            return false;
        }

        // Watch only while the shell is well inside the covered strip and in view.
        if (shell.Spawned && shell.Position.x > 70)
        {
            drawsBefore = (int)Draws.GetValue(null);
            return false;
        }
        if (shell.Spawned && shell.Position.x > 58)
        {
            frames++;
            if (!captured && shell.Position.x <= 62)
            {
                captured = true;
                IntVec3 under = new(shell.Position.x, 0, shell.Position.z % Slot);
                CrossLevelFireShow.Capture(c, "shell-over-" + name, "shell's ground cell", under.ToVector3Shifted());
                c.Check(name + " column is as arranged", shell.Position.z / Slot == 3
                    && (under + IntVec3.North * Slot).GetTerrain(c.Map).defName == above && under.GetRoof(c.Map) == roof);
                Vector3 seen = shell.DrawPos - Vector3.forward * (3 * Slot);
                Vector3 onScreen = Find.Camera.WorldToViewportPoint(seen);
                c.Check(name + " shell is in the camera's view", Rect.MinMaxRect(0f, 0f, 1f, 1f).Contains(onScreen),
                    new { seen = seen.ToString("F1"), onScreen = onScreen.ToString("F2") });
                CheckHum(c, name, heard);
            }
            return false;
        }

        int drawn = (int)Draws.GetValue(null) - drawsBefore;
        c.Check(name + (shown ? " shows" : " hides") + " the shell from the ground",
            captured && frames > 3 && (shown ? drawn >= frames - 2 : drawn <= 1), new { drawn, frames });
        if (shell.Spawned)
            shell.Destroy();
        shell = null;
        wait = 0;
        cover++;
        return false;
    }

    private void CheckHum(Context c, string name, bool heard)
    {
        var hum = (Sustainer)AccessTools.Field(shell.GetType(), "ambientSustainer").GetValue(shell);
        var root = hum == null ? null : (GameObject)HumRoot.GetValue(hum);
        c.Check(name + " shell has a hum", root != null, new { ambient = shell.def.projectile.soundAmbient?.defName });
        if (root == null)
            return;
        Vector3 at = root.transform.position;
        c.Check(name + (heard ? " brings" : " keeps") + " the hum " + (heard ? "to the viewed floor" : "on the shell's floor"),
            Mathf.Abs(at.z - shell.DrawPos.z + (heard ? 3 * Slot : 0)) < 3f && Mathf.Abs(at.x - shell.DrawPos.x) < 3f,
            new { hum = at.ToString("F2"), shell = shell.DrawPos.ToString("F2") });
    }

    public override void Assert(Context c)
    {
        c.Check("watched every cover", cover == Covers.Length);

        var type = AccessTools.TypeByName("AsAboveSoBelow.ABBandMap");
        var bands = c.Map.components.Single(type.IsInstanceOfType);
        var surface = AccessTools.Field(type, "surfaceBand");
        object saved = surface.GetValue(bands);
        IntVec3 ground = Strip.CenterCell + IntVec3.North * Slot;
        var perceived = AccessTools.Method("AsAboveSoBelow.ABMortarFlight:PerceivedBelow");
        bool Perceived() => (bool)perceived.Invoke(null,
            new object[] { c.Map, bands, ground + IntVec3.North * (2 * Slot), 3, 0 });
        foreach (string terrain in new[] { "AB_MountainTop", "Granite_Rough", "Granite_RoughHewn", "WaterShallow", "Soil" })
        {
            c.Map.terrainGrid.SetTerrain(ground, c.Def<TerrainDef>(terrain));
            c.Check(terrain + " on a mountain doesn't hide the shell", Perceived());
        }
        c.Map.terrainGrid.SetTerrain(ground, c.Def<TerrainDef>("Concrete"));
        c.Check("a floor laid on a mountain hides the shell", !Perceived());
        c.Map.terrainGrid.SetTerrain(ground, c.Def<TerrainDef>("Soil"));
        try
        {
            surface.SetValue(bands, 1);
            c.Check("surface ground hides the shell from a basement", !Perceived());
        }
        finally { surface.SetValue(bands, saved); }
    }

    public override void Teardown(Context c)
    {
        CrossLevelFireShow.Daylight(false);
        if (shell?.Spawned == true)
            shell.Destroy();
    }
}
