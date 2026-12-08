using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    public class ABMod : Mod
    {
        public static ABSettings Settings { get; private set; }

        /// <summary>The mod's content pack, exposed so dev tools can resolve
        /// RootDir for writing self-test reports back into the mod folder.</summary>
        public static ModContentPack ModContent { get; private set; }

        public ABMod(ModContentPack content) : base(content)
        {
            Settings = GetSettings<ABSettings>();
            ModContent = content;
            // Before defs load (HarmonyBoot runs only after startup): the planned-landing defs for each landing
            // size are generated alongside vanilla's implied defs.
            ABPlannedLandingDefs.Register();
        }

        public override string SettingsCategory() => "As above, So below";

        public override void DoSettingsWindowContents(Rect inRect)
        {
            Settings.DoWindowContents(inRect);
        }

        /// <summary>
        /// Rebake the map mesh when a setting that lives in VERTICES changed.
        ///
        /// The depth falloff is baked at print time (that is the whole reason it is free
        /// per frame), so the running map keeps drawing the old scale until its sections
        /// regenerate. Doing it here rather than in the slider means one regeneration when
        /// the window closes instead of one per frame of a drag - RegenerateEverythingNow
        /// rebuilds every section of a map that may be seven levels tall.
        /// </summary>
        public override void WriteSettings()
        {
            // The mode is committed before the save so the file gets the new value.
            bool modeChanged = ABSettings.CommitStackedMode();
            base.WriteSettings();
            // The master toggle or the offset sliders may have changed what the band
            // temperature patch has to do - converge its applied/idle state now rather
            // than waiting for the next sweep.
            ABPatchLifecycle.Recheck("write-settings");
            bool bakedDirty = ABSettings.ConsumeBakedVisualDirty();
            if (Current.ProgramState != ProgramState.Playing)
            {
                return;
            }
            if (modeChanged)
            {
                // Every banded map, not just the current one: each carries layers that read the mode.
                ABStacked.Rebuild();
                ABBandMap bands = Find.CurrentMap == null ? null : ABBands.CompOf(Find.CurrentMap);
                if (bands != null && bands.Banded)
                {
                    return;
                }
            }
            if (!bakedDirty)
            {
                return;
            }
            try
            {
                Map map = Find.CurrentMap;
                if (map?.mapDrawer != null)
                {
                    map.mapDrawer.RegenerateEverythingNow();
                }
            }
            catch (System.Exception e)
            {
                Log.Warning(ABLog.Tag + " could not rebake the map mesh after a visual"
                    + " setting change (it will refresh as sections dirty): " + e.Message);
            }
        }
    }

    public static class ABLog
    {
        public const string Tag = "[As above, So below]";

        /// <summary>Ask BEFORE building an expensive diagnostic string. C# evaluates
        /// arguments first, so `Dev("..." + Census(map))` pays for the census on every
        /// player's machine even when nothing is logged - the §56.9 lesson, made reusable.
        /// </summary>
        public static bool DevEnabled => ABMod.Settings != null && ABMod.Settings.verboseLogging;

        public static void Dev(string msg)
        {
            if (ABMod.Settings != null && ABMod.Settings.verboseLogging)
            {
                Log.Message(Tag + " " + msg);
            }
        }
    }
}
