using System;
using HarmonyLib;
using Verse;

namespace AsAboveSoBelow;

/// <summary>Section.TryUpdate zeroes the section's dirty flags when it returns, so flags set on
/// that section while it updates, from inside one of its layers' Regenerate, are lost, and the
/// layers it has already run that pass stay stale. <see cref="Dirty"/> holds such flags and sets
/// them once the update has returned, so the layers rebuild on the next update.</summary>
[HarmonyPatch(typeof(Section), nameof(Section.TryUpdate))]
public static class ABSectionUpdate
{
    private static Section active;
    private static ulong pending;

    /// <summary>Sets <paramref name="flags"/> on the section, or after its update if it is updating now.</summary>
    internal static void Dirty(Section s, ulong flags)
    {
        if (s == null)
        {
            return;
        }
        if (s == active)
        {
            pending |= flags;
        }
        else
        {
            s.dirtyFlags |= flags;
        }
    }

    public static void Prefix(Section __instance, out (Section, ulong) __state)
    {
        __state = (active, pending);
        active = __instance;
        pending = 0;
    }

    public static Exception Finalizer(Exception __exception, Section __instance, (Section, ulong) __state)
    {
        ulong held = pending;
        (active, pending) = __state;
        if (held != 0)
        {
            __instance.dirtyFlags |= held;
        }
        return __exception;
    }
}
