// Shared plumbing for the two planner actions that talk to the server through the game's terminal
// requests: pulling components (PlannerPull.cs) and sending the queue to assemblers (PlannerProduce.cs).
//
// Both are a chain of requests the server answers one after another, so they run as async methods:
// the first part runs on the client tick that handled the key press, the rest runs as the server's
// answers come back. Rules kept here:
//   - only one such action at a time (a second press says "still working" instead of mixing two runs);
//   - an action that never gets an answer is given up after TransferTimeout, so the keys don't stay stuck;
//   - answers that arrive after the world closed (Reset) are ignored (the generation number changed).
using Keen.VRage.Core.Game.Components;
using SE2Core;

namespace SE2BuildPlannerMP.Game;

internal static partial class PlannerGame
{
    // 1 while a pull or production run is in progress (Interlocked, read from several threads).
    private static int _transferBusy;
    private static string _transferWhat = "";
    private static long _transferStartedMs;
    // Bumped when the world closes: a run started in the old world sees a different number and stops.
    private static int _transferGeneration;

    /// <summary>A run that hasn't finished after this long is treated as lost (the server never answered).</summary>
    private static readonly TimeSpan TransferTimeout = TimeSpan.FromSeconds(30);

    /// <summary>World closed: forget any run in progress.</summary>
    private static void ResetTransfers()
    {
        Interlocked.Increment(ref _transferGeneration);
        Volatile.Write(ref _transferBusy, 0);
    }

    /// <summary>Client thread: starts <paramref name="work"/> unless another run is still going.
    /// <paramref name="work"/> gets the current generation number and must stop (quietly) when
    /// <see cref="StillCurrent"/> says it changed.</summary>
    private static void RunTransfer(string what, Func<int, Task> work)
    {
        if (Interlocked.CompareExchange(ref _transferBusy, 1, 0) != 0)
        {
            long age = Environment.TickCount64 - Interlocked.Read(ref _transferStartedMs);
            if (age < TransferTimeout.TotalMilliseconds)
            {
                Planner.Local.Notify($"Still working on the last {_transferWhat}");
                Log.Write($"{what} pressed while the last {_transferWhat} is still running ({age / 1000.0:0.0} s); ignored.");
                return;
            }
            // The last run never finished: give up on it and start this one.
            Log.Write($"The last {_transferWhat} got no answer for {age / 1000.0:0} s; giving up on it.");
            Interlocked.Increment(ref _transferGeneration);
        }
        _transferWhat = what.ToLowerInvariant();
        Interlocked.Exchange(ref _transferStartedMs, Environment.TickCount64);
        int gen = Volatile.Read(ref _transferGeneration);

        Task task;
        try
        {
            task = work(gen);
        }
        catch (Exception ex)
        {
            // Thrown before the first request went out (for example a game build without the request).
            Log.Write($"{what} could not start: {ex.GetType().Name}: {ex.Message}");
            Planner.Local.Notify($"{what} failed (see the log)");
            Volatile.Write(ref _transferBusy, 0);
            return;
        }
        // When the run ends (any thread): log a failure, and free the slot if it is still this run's.
        task.ContinueWith(t =>
        {
            if (t.IsFaulted)
            {
                var ex = t.Exception?.GetBaseException();
                Log.Write($"{what} failed: {ex?.GetType().Name}: {ex?.Message}\n{ex?.StackTrace}");
                if (StillCurrent(gen))
                    Planner.Local.Notify($"{what} failed (see the log)");
            }
            if (StillCurrent(gen))
                Volatile.Write(ref _transferBusy, 0);
        }, TaskScheduler.Default);
    }

    /// <summary>True while the run started with this generation number is still the current one.</summary>
    private static bool StillCurrent(int gen) => Volatile.Read(ref _transferGeneration) == gen;

    /// <summary>The client session's terminal service of type T (ITerminalInventory, ITerminalProduction),
    /// the same object the game's terminal screen uses. Null (and logged) when this game build lacks it.</summary>
    private static T? TerminalService<T>(Keen.VRage.Core.Game.Systems.Session client) where T : class
    {
        try
        {
            return client.Get<T>();
        }
        catch (Exception ex)
        {
            Log.Write($"The game's {typeof(T).Name} isn't available: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }
}
