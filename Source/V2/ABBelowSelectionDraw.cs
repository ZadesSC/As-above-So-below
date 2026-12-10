using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>World-space UI for a thing on a floor below, seen through an opening: its
    /// real position is in another band, so the mark is drawn at the position the viewed
    /// floor shows it at. Used by the selection brackets.</summary>
    public static class ABBelowSelectionDraw
    {
        /// <summary>Shift a world position up into the current view band, when the thing is
        /// below and visible through open air.</summary>
        public static bool TryLocalize(Map map, Vector3 world, out Vector3 localized)
        {
            return ABBelowOverlays.TryLocalizeToView(map, world, out localized);
        }
    }
}
