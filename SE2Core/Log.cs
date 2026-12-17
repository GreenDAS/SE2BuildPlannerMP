// SE2Core - shared prototype core. VENDORED from the prototype-engineers skill (core\).
//
// LOCAL PATCH (2026-12-16, Build Planner MP's move onto greensutil; same idea as greensutil's own
// SE2Core\Log.cs patch): the skill's Log made a new timestamped file every launch
// (<Short>_<time>_<pid>.log), so logs piled up. GreenDAS's rule: one log per plugin, overwritten each
// session. This Log keeps the members SE2Core uses (Init, Write, Flush, Close, Short, Path) and
// forwards them to greensutil's PluginLog: %APPDATA%\SpaceEngineers2\<Short>\<Short>.log.
//
// Safety net: the plugin's constructor calls Log.Init before anyone knows whether GreensUtil.dll is
// loaded (it may be missing from the -plugins: line, or listed after this plugin). An exception from
// a plugin constructor isn't caught by the game, so a missing GreensUtil.dll must never throw here.
// Every greensutil call sits in its own never-inlined method inside a try/catch; if greensutil can't
// be reached, this Log writes the same single file itself (opened with FileMode.Create, so it is
// still one overwritten log) until greensutil becomes reachable.
// A core update from the skill would overwrite this file: re-apply the patch.
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace SE2Core;

/// <summary>SE2Core's log, forwarding to greensutil's PluginLog (one file, overwritten each launch).</summary>
internal static class Log
{
    // Lines written before greensutil could be reached (or while it is missing).
    private static readonly ConcurrentQueue<string> Pending = new();
    private static readonly object FallbackLock = new();
    private static StreamWriter? _fallback;
    // True once greensutil's PluginLog took over; false while it can't be reached.
    private static volatile bool _forwarding;

    public static string Short { get; private set; } = "Plugin";

    /// <summary>Full path of the log file.</summary>
    public static string? Path { get; private set; }

    public static void Init(string shortName)
    {
        Short = shortName;
        Path = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SpaceEngineers2", shortName, shortName + ".log");
        TryForward();
    }

    /// <summary>Queue a line. Prefixed with the time and [Short] automatically.</summary>
    public static void Write(string message)
    {
        // Only Init and Flush (once a second) try to reach greensutil, so a missing GreensUtil.dll
        // doesn't cost an exception on every line.
        if (_forwarding)
        {
            try { ForwardWrite(Short, message); return; }
            catch { _forwarding = false; }
        }
        Pending.Enqueue($"{DateTime.Now:HH:mm:ss.fff} [{Short}] {message}");
    }

    /// <summary>Write queued lines to disk. greensutil also flushes every plugin's log once a second.</summary>
    public static void Flush()
    {
        if (_forwarding || TryForward())
        {
            try { ForwardFlush(Short); }
            catch { _forwarding = false; }
            return;
        }
        FlushFallback();
    }

    public static void Close()
    {
        Flush();
        lock (FallbackLock)
        {
            try { _fallback?.Dispose(); } catch { }
            _fallback = null;
        }
    }

    /// <summary>Hands the log to greensutil when it can be reached; moves any lines written before
    /// that into greensutil's log. False when GreensUtil.dll isn't loaded (yet).</summary>
    private static bool TryForward()
    {
        try
        {
            ForwardOpen(Short);
        }
        catch
        {
            return false;   // GreensUtil.dll not loadable: keep the fallback file
        }
        // greensutil's PluginLog re-creates the file (FileMode.Create), so drop our own handle first.
        lock (FallbackLock)
        {
            try { _fallback?.Dispose(); } catch { }
            _fallback = null;
        }
        _forwarding = true;
        while (Pending.TryDequeue(out var line))
        {
            try { ForwardRaw(Short, line); } catch { }
        }
        return true;
    }

    // Each greensutil call in its own never-inlined method: a missing GreensUtil.dll then throws
    // when the method is called (inside the try/catch above), not when the caller is compiled.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ForwardOpen(string name) => _ = GreensUtil.PluginLog.For(name);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ForwardWrite(string name, string message) => GreensUtil.PluginLog.For(name).Write(message);

    // A line that already has its time and name (written before greensutil was reachable).
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ForwardRaw(string name, string line) => GreensUtil.PluginLog.For(name).Write("(early) " + line);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ForwardFlush(string name) => GreensUtil.PluginLog.For(name).Flush();

    /// <summary>greensutil missing: write the queued lines to the plugin's one log file ourselves.</summary>
    private static void FlushFallback()
    {
        lock (FallbackLock)
        {
            if (_fallback == null && Path != null)
            {
                try
                {
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
                    var stream = new FileStream(Path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                    _fallback = new StreamWriter(stream) { AutoFlush = true };
                }
                catch
                {
                    _fallback = null;   // logging is best-effort; never take down the game
                }
            }
            while (Pending.TryDequeue(out var line))
            {
                try { _fallback?.WriteLine(line); }
                catch { }
            }
        }
    }
}
