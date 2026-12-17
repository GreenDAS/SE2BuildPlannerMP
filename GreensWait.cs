// Waits for greensutil (GreensUtil.dll), the shared helper plugin Build Planner MP is built on.
// This file holds only the GreensWait class.
//
// Why this can't live in greensutil itself: its job is to notice when GreensUtil.dll is MISSING, and
// code inside a missing DLL can't run. So each plugin keeps this small check of its own (the pattern
// from greensutil's README, "Waiting for greensutil").
using System.Runtime.CompilerServices;
using SE2Core;

namespace SE2BuildPlannerMP;

/// <summary>
/// Answers "can the plugin use greensutil yet?" once a second, from the plugin's pump.
///
/// Rules (GreenDAS, 2026-12-15): greensutil goes first in the -plugins: line and installs its hooks a
/// second or so after the engine starts. The plugin waits for it; if GreensUtil.dll can't be found
/// it tries 5 times (once a second, every failed try logged), then stops, logs
/// "put GreensUtil.dll first" (in the log; the planner's HUD stays off too, so nothing shows in game).
/// </summary>
internal sealed class GreensWait
{
    private const int MaxTries = 5;
    private int _tries;
    private bool _gaveUp, _readyLogged;

    /// <summary>True once the plugin gave up waiting (greensutil missing). The plugin then stays idle.</summary>
    public bool GaveUp => _gaveUp;

    /// <summary>
    /// Pump thread, once a second, only after the game engine exists. True when greensutil is loaded
    /// and ready, so every greensutil class is safe to use.
    /// </summary>
    public bool Ready()
    {
        if (_gaveUp)
            return false;
        string why;
        try
        {
            if (ReadyCore())
            {
                if (!_readyLogged)
                {
                    _readyLogged = true;
                    Log.Write($"greensutil {VersionCore()} is ready" + (_tries > 0 ? $" (after {_tries} failed tr{(_tries == 1 ? "y" : "ies")})." : "."));
                }
                return true;
            }
            // Loaded but not ready yet is normal for the first second or two: not counted as a try.
            if (LoadedCore())
                return false;
            why = "GreensUtil.dll is not loaded as a plugin (its constructor never ran)";
        }
        catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or TypeLoadException or BadImageFormatException)
        {
            why = $"GreensUtil.dll couldn't be loaded ({ex.GetType().Name}: {ex.Message})";
        }

        _tries++;
        Log.Write($"Waiting for greensutil, try {_tries} of {MaxTries} failed: {why}." + (_tries < MaxTries ? " Trying again." : ""));
        if (_tries >= MaxTries)
        {
            _gaveUp = true;
            const string msg = "Build Planner MP needs greensutil: put GreensUtil.dll first in the -plugins: line.";
            // Logged only: the planner's HUD is part of the planner, which stays off without greensutil.
            Log.Write(msg + " Build Planner stays off this session.");
        }
        return false;
    }

    // Each in its own never-inlined method: a missing GreensUtil.dll then throws when the method is
    // called (inside the try above), not when Ready() is compiled.
    [MethodImpl(MethodImplOptions.NoInlining)] private static bool ReadyCore() => GreensUtil.Greens.Ready;
    [MethodImpl(MethodImplOptions.NoInlining)] private static bool LoadedCore() => GreensUtil.Greens.Loaded;
    [MethodImpl(MethodImplOptions.NoInlining)] private static string VersionCore() => GreensUtil.Greens.Version;
}
