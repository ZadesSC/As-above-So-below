using System.Linq;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Rwtf;
using UnityEngine;
using Verse;

// Build with MortarFlight.cs and CrossLevelFireShow.cs.
public sealed class CeWorldShellScenario : Rwtf.Scenario
{
    private const int Slot = 32;
    private static readonly IntVec3 Aim = new(64, 0, 14 + Slot);
    private bool fired;

    public override string Id => "aasb.ce-world-shell";
    public override string Intent => "CE shells arriving from another map land where CE aims them";
    public override string EvidenceLevel => "direct-api";
    public override string ProgressionMode => "native-frames-v1";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2", "CETeam.CombatExtended" };
    public override string[] RequiredDefs => new[] { "Turret_Mortar" };
    public override FixtureProvider Fixture => new MortarFlightFixture(128, surface: 1);

    public override bool AdvanceNative(Context c)
    {
        CrossLevelFireShow.CloseDialogs(always: true);
        if (fired)
            return !c.Map.listerThings.AllThings.Any(thing => thing is Explosion);
        fired = true;
        for (int band = 0; band < 4; band++)
            foreach (IntVec3 cell in new CellRect(3, 3 + band * Slot, 120, 24))
                MortarFlightScenario.Clear(c, cell, c.Def<TerrainDef>(band < 2 ? "Concrete" : "AB_OpenAir"));

        int tile = Enumerable.Range(0, Find.WorldGrid.TilesCount).First(i => Find.WorldGrid[i].PrimaryBiome == c.Map.Biome
            && !Find.WorldObjects.AnyMapParentAt(i));
        Map from = GetOrGenerateMapUtility.GetOrGenerateMap(tile, new IntVec3(75, 1, 75), WorldObjectDefOf.Camp);
        ThingDef def = c.Def<ThingDef>("Turret_Mortar");
        var launcher = ThingMaker.MakeThing(def, GenStuff.DefaultStuffFor(def));
        launcher.SetFaction(Find.FactionManager.AllFactions.First(f => f.HostileTo(Faction.OfPlayer)));
        GenSpawn.Spawn(launcher, CellFinder.RandomClosewalkCellNear(from.Center, from, 10), from);
        c.Check("the launcher stands on another map", launcher.Spawned && launcher.Map == from && from != c.Map);

        // CE starts an arriving shell three quarters of the way to the map's edge.
        // Known gap: shells from the north or south start on another floor's rows and vanish at its edge.
        Arrive("the east", Aim + IntVec3.East * 46);
        Arrive("the west", Aim + IntVec3.West * 46);
        MapParent camp = from.Parent;
        Current.Game.DeinitAndRemoveMap(from, false);
        camp.Destroy();
        return false;

        void Arrive(string side, IntVec3 source)
        {
            WorldObject traveller = WorldObjectMaker.MakeWorldObject(c.Def<WorldObjectDef>("TravelingShell"));
            var type = traveller.GetType();
            AccessTools.Field(type, "shellDef").SetValue(traveller, c.Def<ThingDef>("Bullet_81mmMortarShell_HE"));
            AccessTools.Field(type, "launcher").SetValue(traveller, launcher);
            var before = CrossLevelFireShow.Projectiles(c.Map);
            AccessTools.Method(type, "LaunchProjectile").Invoke(traveller, new object[] { source, new LocalTargetInfo(Aim), c.Map });
            Thing shell = CrossLevelFireShow.Projectiles(c.Map).Except(before).Single();
            var tick = AccessTools.Method(shell.GetType(), "Tick");
            var blasts = c.Map.listerThings.AllThings.Where(t => t is Explosion).ToArray();
            for (int i = 0; i < 2000 && shell.Spawned; i++)
                tick.Invoke(shell, null);
            var blast = c.Map.listerThings.AllThings.Except(blasts).FirstOrDefault(t => t is Explosion && t.Position.DistanceTo(shell.Position) < 3f);
            c.Check("a shell arriving from " + side + " explodes on its target",
                !shell.Spawned && blast != null && shell.Position.DistanceTo(Aim) < 4f,
                new { source = source.ToString(), last = shell.Position.ToString(), blast = blast?.Position.ToString() });
            if (shell.Spawned)
                shell.Destroy();
        }
    }

    public override void Assert(Context c) { }
}
