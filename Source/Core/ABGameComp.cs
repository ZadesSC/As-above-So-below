using System;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>
    /// Global per-game logic: the game's default floors, save hooks and kill switch reset.
    /// Auto-discovered by RimWorld via the (Game) constructor.
    /// </summary>
    public class ABGameComp : GameComponent
    {
        private (int above, int below)? floors;

        public ABGameComp(Game game)
        {
        }

        /// <summary>The default floors for this game's new maps. They follow the starting choice in the
        /// mod settings until the game is loaded from a save or the player changes them.</summary>
        internal (int above, int below) Floors
        {
            get => floors ?? (ABMod.Settings?.upperLevels ?? 1, ABMod.Settings?.lowerLevels ?? 1);
            set => floors = value;
        }

        public override void FinalizeInit()
        {
            base.FinalizeInit();
            ABGuard.Reset();
            // Per-game static state (combat handoffs, turret orders, ritual/
            // hospitality caches, etc.) is self-registered via [ABGameReset] and
            // cleared here (refactor R1) - Core no longer lists each feature.
            ABGameHooks.RunResets();
            ABLadderAccess.Verify();
        }

        /// <summary>
        /// The LAST thing Game.InitNewGame does, and therefore the only hook that runs after
        /// vanilla's own <c>JumpToCurrentMapLoc(MapGenerator.PlayerStartSpot)</c>.
        ///
        /// That ordering is the whole reason this lives here rather than in FinalizeInit:
        /// a camera move made during FinalizeInit is simply overwritten a few lines later.
        /// See ABBandView.LandOnColony for why the start spot can disagree with where the
        /// colony actually is on a banded map.
        /// </summary>
        public override void StartedNewGame()
        {
            base.StartedNewGame();
            try
            {
                ABBandView.LandOnColony(Find.CurrentMap);
            }
            catch (Exception e)
            {
                Log.Warning(ABLog.Tag + " V2: new-game camera anchor failed: " + e);
            }
        }

        public override void ExposeData()
        {
            base.ExposeData();
            // Scribe hooks self-register via [ABGameExpose] (refactor R1); e.g.
            // pet food-trip records must survive save/load or a pet saved between
            // its meal and the walk home would be stranded for good.
            ABGameHooks.RunExposes();

            var (above, below) = Floors;
            Scribe_Values.Look(ref above, "floorsAbove", above, forceSave: true);
            Scribe_Values.Look(ref below, "floorsBelow", below, forceSave: true);
            if (Scribe.mode == LoadSaveMode.LoadingVars)
                floors = (above, below);
        }

        public override void GameComponentTick()
        {
            base.GameComponentTick();
            // Per-tick feature work is self-registered via [ABGameTick] and run
            // here in a fixed order (refactor R1). Each callee self-guards and
            // early-outs cheaply when idle, exactly as the old explicit list did.
            ABGameHooks.RunTicks();
        }

        // GameComponentOnGUI REMOVED with V1.
        //
        // It hosted the level-view hotkeys (AB_ViewLevelUp/Down, camera lock, ctrl+wheel),
        // all of which drove LevelCamera.JumpPreservingView between pocket maps via
        // Map.UpperMap()/LowerMap(). None of that model exists in V2: bands are ranges of one
        // map, and the equivalent input lives in ABBandInput (PageUp/PageDown, ctrl+wheel)
        // driving ABBandView.SetBand. Keeping a second input path would have meant two
        // handlers competing for the same wheel events.
    }
}
