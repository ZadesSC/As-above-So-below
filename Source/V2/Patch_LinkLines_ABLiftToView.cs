using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>
    /// Link lines between two things (issue #110): selection overlays such as blueprint to
    /// building, and gizmo hovers such as band node to mechanitor. When the things are on
    /// different floors the vanilla line runs a whole Slot off the viewed floor. This swaps
    /// each <c>GenDraw.DrawLineBetween</c> call in the targets for the
    /// <see cref="ABUIGeometry.DrawLinkLine(Vector3, Vector3)"/> overload with the same
    /// signature, so base calls and other mods' patches on these methods still run.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_LinkLines_ABLiftToView
    {
        /// <summary>Each vanilla overload the targets call, and its replacement.</summary>
        private static readonly Dictionary<MethodInfo, MethodInfo> Swaps = BuildSwaps();

        /// <summary>Calls swapped per patched method, for tests.</summary>
        internal static readonly Dictionary<string, int> Swapped = new Dictionary<string, int>();

        private static readonly (string type, string method, string[] args)[] Targets =
        {
            ("RimWorld.Blueprint_Install", "DrawExtraSelectionOverlays", null),
            ("Verse.Building", "DrawExtraSelectionOverlays", null),
            ("RimWorld.MinifiedThing", "DrawExtraSelectionOverlays", null),
            ("Verse.UnfinishedThing", "DrawExtraSelectionOverlays", null),
            ("RimWorld.Genepack", "DrawExtraSelectionOverlays", null),
            ("RimWorld.Xenogerm", "DrawExtraSelectionOverlays", null),
            ("RimWorld.Building_Enterable", "DrawExtraSelectionOverlays", null),
            ("RimWorld.Building_GrowthVat", "DrawExtraSelectionOverlays", null),
            ("RimWorld.CompGenepackContainer", "PostDrawExtraSelectionOverlays", null),
            ("RimWorld.CompMechCarrier", "PostDrawExtraSelectionOverlays", null),
            // Colonist to Gauranlen tree, from the pawn's gizmo hover and the tree's selection.
            ("RimWorld.Pawn_ConnectionsTracker", "DrawConnectionLine", new[] { "Verse.Thing" }),
            // Control group gizmo hover: the group's target to each mech.
            ("Verse.WorkModeDrawer", "DrawControlGroupMouseOverExtra", new[] { "RimWorld.MechanitorControlGroup" }),
            ("RimWorld.Building_TurretGun", "DrawExtraSelectionOverlays", null),
        };

        /// <summary>Compiler-generated lambdas, found by the method they were written in.</summary>
        private static readonly (string type, string outer)[] Lambdas =
        {
            // The tune gizmo's hover: band node to the mechanitor it is tuned or tuning to.
            ("RimWorld.CompBandNode", "CompGetGizmosExtra"),
        };

        private static Dictionary<MethodInfo, MethodInfo> BuildSwaps()
        {
            var swaps = new Dictionary<MethodInfo, MethodInfo>();
            Type[][] signatures =
            {
                new[] { typeof(Vector3), typeof(Vector3) },
                new[] { typeof(Vector3), typeof(Vector3), typeof(SimpleColor), typeof(float) },
                new[] { typeof(Vector3), typeof(Vector3), typeof(Material), typeof(float) },
            };
            foreach (Type[] args in signatures)
            {
                MethodInfo vanilla = AccessTools.Method(typeof(GenDraw), nameof(GenDraw.DrawLineBetween), args);
                MethodInfo link = AccessTools.Method(typeof(ABUIGeometry), nameof(ABUIGeometry.DrawLinkLine), args);
                if (vanilla != null && link != null)
                {
                    swaps[vanilla] = link;
                }
            }
            return swaps;
        }

        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach ((string typeName, string methodName, string[] argNames) in Targets)
            {
                Type type = AccessTools.TypeByName(typeName);
                if (type == null)
                {
                    continue; // not in this game version
                }
                Type[] args = argNames == null ? Type.EmptyTypes : argNames.Select(AccessTools.TypeByName).ToArray();
                MethodInfo method = args.Contains(null) ? null : AccessTools.DeclaredMethod(type, methodName, args);
                if (method != null)
                {
                    yield return method;
                }
                else
                {
                    Log.WarningOnce(ABLog.Tag + " link lines: " + typeName + "." + methodName + " not found; its link "
                        + "line to another floor will run off the viewed floor.", (typeName + methodName).GetHashCode() ^ 762195994);
                }
            }
            foreach ((string typeName, string outer) in Lambdas)
            {
                Type type = AccessTools.TypeByName(typeName);
                if (type == null)
                {
                    continue;
                }
                List<MethodInfo> lambdas = FindLambdas(type, outer);
                foreach (MethodInfo lambda in lambdas)
                {
                    yield return lambda;
                }
                if (lambdas.Count == 0)
                {
                    Log.WarningOnce(ABLog.Tag + " link lines: no lambda in " + type.Name + "." + outer
                        + " draws a line; its link line to another floor will run off the viewed floor.",
                        (typeName + outer).GetHashCode() ^ 762195995);
                }
            }
        }

        /// <summary>Every lambda written in <paramref name="outer"/> that calls one of the swapped
        /// overloads. Lambdas that capture only <c>this</c> are methods of the type itself; the
        /// others live in nested closure classes.</summary>
        private static List<MethodInfo> FindLambdas(Type type, string outer)
        {
            string prefix = "<" + outer + ">";
            const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public
                | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            var found = new List<MethodInfo>();
            foreach (Type t in new[] { type }.Concat(type.GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public)))
            {
                foreach (MethodInfo m in t.GetMethods(all))
                {
                    if (m.Name.StartsWith(prefix, StringComparison.Ordinal) && DrawsLine(m))
                    {
                        found.Add(m);
                    }
                }
            }
            return found;
        }

        private static bool DrawsLine(MethodInfo method)
        {
            try
            {
                return PatchProcessor.ReadMethodBody(method)
                    .Any(op => op.Value is MethodInfo called && Swaps.ContainsKey(called));
            }
            catch
            {
                return false;
            }
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions,
            MethodBase __originalMethod)
        {
            List<CodeInstruction> codes = new List<CodeInstruction>(instructions);
            int swapped = 0;
            foreach (CodeInstruction code in codes)
            {
                if (code.operand is MethodInfo called && Swaps.TryGetValue(called, out MethodInfo link)
                    && (code.opcode == OpCodes.Call || code.opcode == OpCodes.Callvirt))
                {
                    code.opcode = OpCodes.Call;
                    code.operand = link;
                    swapped++;
                }
            }
            string name = __originalMethod.DeclaringType?.Name + "." + __originalMethod.Name;
            Swapped[name] = swapped;
            if (swapped == 0)
            {
                Log.WarningOnce(ABLog.Tag + " link lines: no GenDraw.DrawLineBetween call found in "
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

        private static LoadedLanguage textLanguage;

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
            if (textLanguage != LanguageDatabase.activeLanguage)
            {
                TextByLevel.Clear(); // the language changed in this session
                textLanguage = LanguageDatabase.activeLanguage;
            }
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
