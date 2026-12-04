using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>
    /// Selection link lines (issue #110). Each target draws a line between two things with
    /// <c>GenDraw.DrawLineBetween(Vector3, Vector3)</c>; when the things are on different
    /// floors that line runs a whole Slot off the viewed floor. This swaps each such call for
    /// <see cref="ABUIGeometry.DrawLinkLine"/>, which has the same signature, so base calls
    /// and other mods' patches on these methods still run.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_LinkLines_ABLiftToView
    {
        private static readonly MethodInfo VanillaLine = AccessTools.Method(typeof(GenDraw),
            nameof(GenDraw.DrawLineBetween), new[] { typeof(Vector3), typeof(Vector3) });

        private static readonly MethodInfo LinkLine = AccessTools.Method(typeof(ABUIGeometry),
            nameof(ABUIGeometry.DrawLinkLine));

        /// <summary>Calls swapped per patched method, for tests.</summary>
        internal static readonly Dictionary<string, int> Swapped = new Dictionary<string, int>();

        private static readonly (string type, string method)[] Targets =
        {
            ("RimWorld.Blueprint_Install", "DrawExtraSelectionOverlays"),
            ("Verse.Building", "DrawExtraSelectionOverlays"),
            ("RimWorld.MinifiedThing", "DrawExtraSelectionOverlays"),
            ("Verse.UnfinishedThing", "DrawExtraSelectionOverlays"),
            ("RimWorld.Genepack", "DrawExtraSelectionOverlays"),
            ("RimWorld.Xenogerm", "DrawExtraSelectionOverlays"),
            ("RimWorld.Building_Enterable", "DrawExtraSelectionOverlays"),
            ("RimWorld.Building_GrowthVat", "DrawExtraSelectionOverlays"),
            ("RimWorld.CompGenepackContainer", "PostDrawExtraSelectionOverlays"),
            ("RimWorld.CompMechCarrier", "PostDrawExtraSelectionOverlays"),
        };

        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach ((string typeName, string methodName) in Targets)
            {
                Type type = AccessTools.TypeByName(typeName);
                MethodInfo method = type == null ? null : AccessTools.DeclaredMethod(type, methodName, Type.EmptyTypes);
                if (method != null)
                {
                    yield return method;
                }
            }
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions,
            MethodBase __originalMethod)
        {
            List<CodeInstruction> codes = new List<CodeInstruction>(instructions);
            int swapped = 0;
            foreach (CodeInstruction code in codes)
            {
                if (code.Calls(VanillaLine))
                {
                    code.opcode = OpCodes.Call;
                    code.operand = LinkLine;
                    swapped++;
                }
            }
            string name = __originalMethod.DeclaringType?.Name + "." + __originalMethod.Name;
            Swapped[name] = swapped;
            if (swapped == 0)
            {
                Log.WarningOnce(ABLog.Tag + " link lines: no GenDraw.DrawLineBetween(Vector3, Vector3) call found in "
                    + name + "; its link line to another floor will run off the viewed floor.",
                    name.GetHashCode() ^ 762195993);
            }
            return codes;
        }
    }

    /// <summary>
    /// The "Level N" tags on link line ends that are on another floor. Lines are drawn during
    /// the map update, but text can only be drawn in OnGUI, so the update queues them here
    /// and the OnGUI pass later in the same frame draws them.
    /// </summary>
    internal static class ABLinkLineLabels
    {
        private static readonly List<(Vector3 pos, string text)> Pending = new List<(Vector3, string)>();

        private static readonly Dictionary<int, string> TextByLevel = new Dictionary<int, string>();

        private static int frame = -1;

        private static int mapId = -1;

        private static readonly Color TextColor = new Color(0.55f, 0.95f, 1f);

        internal static void Add(Map onMap, Vector3 pos, int level)
        {
            if (frame != Time.frameCount)
            {
                Pending.Clear();
                frame = Time.frameCount;
            }
            mapId = onMap.uniqueID;
            if (!TextByLevel.TryGetValue(level, out string text))
            {
                text = "AB_LinkLineLevel".Translate(level);
                TextByLevel[level] = text;
            }
            for (int i = 0; i < Pending.Count; i++)
            {
                if (Pending[i].text == text && (Pending[i].pos - pos).sqrMagnitude < 0.01f)
                {
                    return; // both ends of one link selected: one tag is enough
                }
            }
            Pending.Add((pos, text));
        }

        internal static void DrawOnGUI()
        {
            if (Pending.Count == 0)
            {
                return;
            }
            if (frame != Time.frameCount)
            {
                Pending.Clear(); // a frame with no link lines: drop the stale tags
                return;
            }
            Map map = Find.CurrentMap;
            if (map == null || map.uniqueID != mapId)
            {
                return;
            }
            for (int i = 0; i < Pending.Count; i++)
            {
                Vector3 pos = Pending[i].pos;
                pos.z -= 0.4f;
                Vector2 screen = Find.Camera.WorldToScreenPoint(pos) / Prefs.UIScale;
                screen.y = UI.screenHeight - screen.y;
                GenMapUI.DrawThingLabel(screen, Pending[i].text, TextColor);
            }
        }
    }

    /// <summary>Draws the tags with the other thing labels, so the HUD draws over them.</summary>
    [HarmonyPatch(typeof(ThingOverlays), nameof(ThingOverlays.ThingOverlaysOnGUI))]
    public static class Patch_ThingOverlays_ABLinkLineLabels
    {
        private static void Postfix()
        {
            if (Event.current.type != EventType.Repaint)
            {
                return;
            }
            try
            {
                ABLinkLineLabels.DrawOnGUI();
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " link line labels threw: " + e, 762195991);
            }
        }
    }
}
