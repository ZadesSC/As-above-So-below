using System;
using HarmonyLib;
using Verse;

namespace AsAboveSoBelow;

/// <summary>Section.TryUpdate zeroes the section's dirty flags when it returns, so flags set on
/// a section while it updates, from inside one of its layers' Regenerate, are lost, and the
/// layers it has already run that pass stay stale. <see cref="Dirty"/> holds such flags and sets
/// them once the section's update has returned, so the layers rebuild on the next update.
///
/// Updates can nest (a layer of one section updating another). Every section with an update
/// running is tracked, and a held flag waits for the outermost update of its section to return,
/// by exception too, and once only, even if Harmony runs the finalizer twice. With no update
/// running, Dirty sets the flags at once.</summary>
[HarmonyPatch(typeof(Section), nameof(Section.TryUpdate))]
public static class ABSectionUpdate
{
    // The sections with an update running, outermost first, and the flags held for each.
    private static Section[] active = new Section[4];
    private static ulong[] held = new ulong[4];
    private static int depth;

    /// <summary>Sets <paramref name="flags"/> on the section, or after its outermost update if
    /// one is running.</summary>
    internal static void Dirty(Section s, ulong flags)
    {
        if (s == null)
        {
            return;
        }
        for (int i = 0; i < depth; i++)
        {
            if (active[i] == s)
            {
                held[i] |= flags;
                return;
            }
        }
        s.dirtyFlags |= flags;
    }

    // __state is this call's frame number (index + 1), or 0 when the call isn't tracked or once popped. The finalizer takes it by
    // ref and clears it first, so it pops once even if Harmony runs it again after a later
    // finalizer throws.
    public static void Prefix(Section __instance, out int __state)
    {
        // TryUpdate returns at once on a clean section and runs no layer, so there is nothing to track.
        if (__instance.dirtyFlags == 0)
        {
            __state = 0;
            return;
        }
        if (depth == active.Length)
        {
            Array.Resize(ref active, depth * 2);
            Array.Resize(ref held, depth * 2);
        }
        active[depth] = __instance;
        held[depth] = 0;
        depth++;
        __state = depth;
    }

    // Returns void, so Harmony rethrows any exception from the update with its trace intact.
    public static void Finalizer(Section __instance, ref int __state)
    {
        int frame = __state;
        __state = 0;
        if (frame <= 0 || frame > depth || active[frame - 1] != __instance)
        {
            return;
        }
        // Frames above this one belong to updates whose finalizer never ran; they end here too.
        while (depth >= frame)
        {
            depth--;
            Section s = active[depth];
            ulong flags = held[depth];
            active[depth] = null;
            held[depth] = 0;
            if (flags != 0)
            {
                // Held for an outer update of the same section, if there is one; Dirty finds it.
                Dirty(s, flags);
            }
        }
    }
}
