using System;
using System.Collections.Generic;
using GatherBuddy.ForkLogic;

namespace GatherBuddy.Helpers;

// fork: what a run worked around instead of stopping is listed again when it finishes
public static class RunWorkarounds
{
    private static readonly List<string>                     CastForAutoHook = new();
    private static readonly List<(string Fish, int Minimum)> Released        = new();

    public static void CastInsteadOfAutoHook(string fish)
        => CastForAutoHook.Add(fish);

    private static long _lastRelease;

    // the prompt can still read as open on the frame after it was answered
    public static void ReleasedBelowMinimum(string fish, int minimum)
    {
        var now = Environment.TickCount64;
        if (now - _lastRelease < 2000)
            return;
        _lastRelease = now;
        Released.Add((fish, minimum));
    }

    public static void BeginRun()
    {
        CastForAutoHook.Clear();
        Released.Clear();
    }

    public static void ListAtEnd()
    {
        if (TextRules.AutoHookCastInstead(CastForAutoHook) is { } cast)
            ForkChat.List(cast.Header, cast.Fish, 12);
        if (TextRules.ReleasedBelowMinimum(Released) is { } released)
            ForkChat.List(released.Header, released.Fish, 12);
        BeginRun();
    }
}
