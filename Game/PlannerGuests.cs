// Build Planner for guests (players who joined someone else's game).
//
// A guest has no server world in its own game, so it can't see what a block still needs (the
// parts a welder already put in a block are kept on the server only) and can't move items. So the
// HOST does all of it, for each guest that runs the plugin, over the shared link (PeLink.cs, tag "BP"):
//
//   guest -> host   "port"  "1"/"0"        the guest looks at a conveyor port (only its game can tell)
//                   "req"   RequestKind     a key press: Queue, Unqueue, Withdraw, ..., Clear, RemoveLast
//                   "sync"  ""              please resend everything (after joining)
//   host -> guest   "aim"   what the guest aims at (can queue? why not?), sent when it changes
//                   "hud"   the guest's queue as panel lines, sent when it changes
//                   "note"  a short message for the panel ("Queued Armor Block (3/16)")
//
// The host keeps one queue per guest, saved next to its own as <world>_p<player id>.json.
// Both players need the plugin; a host without it never answers, and the guest is told so once.
using System.Collections.Concurrent;
using System.Globalization;
using Keen.Game2.Simulation.GameSystems.Ownership;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using SE2Core;

namespace SE2BuildPlannerMP.Game;

internal static partial class PlannerGame
{
    // ------------------------------------------------------------------ host side

    /// <summary>Host: one guest who runs the plugin.</summary>
    private sealed class GuestState
    {
        public readonly IdentityId Id;
        public readonly PlannerQueue Queue;
        // Key presses waiting for the next server tick (link handler adds, server tick takes).
        public readonly ConcurrentQueue<RequestKind> Requests = new();
        // Last "looking at a conveyor port" the guest reported.
        public volatile bool AtPort;
        // What we last sent, so only changes go over the network. Null = send again.
        public AimState? SentAim;
        public string? SentHud;
        // Whether this guest's saved queue has been read for the current world.
        public bool Loaded;
        // Log prefix, such as "Guest 12345: ".
        public readonly string Who;

        public GuestState(IdentityId id)
        {
            Id = id;
            Who = $"Guest {id}: ";
            Queue = new PlannerQueue("_p" + id.ToString());
            // Every panel message for this guest's queue goes to that guest.
            Queue.Notified = msg => PeLink.SendToPlayer(id, "note", msg);
        }
    }

    // Host: every guest who sent us something. Written by the link handler and read by the server
    // tick, both on the server thread, but kept concurrent to be safe.
    private static readonly ConcurrentDictionary<IdentityId, GuestState> Guests = new();

    /// <summary>Wires the link's callbacks (called from Hooks.Declare after PeLink.Define).</summary>
    public static void InitLink()
    {
        PeLink.OnHostReceive = OnHostReceive;
        PeLink.OnGuestReceive = OnGuestReceive;
        PeLink.OnHostStateChanged = OnHostStateChanged;
    }

    /// <summary>Host, server thread: a message from a guest who said hello.</summary>
    private static void OnHostReceive(IdentityId player, string kind, string payload)
    {
        // Our own client also says hello to our own server (single player, or a host who plays).
        // That player is the local player, already served by ServerTick: never treat it as a guest.
        IdentityId? self;
        lock (ClientLock)
            self = _clientIdentity;
        if (self is { } me && me.Equals(player))
            return;
        var g = Guests.GetOrAdd(player, id => new GuestState(id));
        switch (kind)
        {
            case "req":
                // Only known request names; anything else is ignored.
                if (Enum.TryParse<RequestKind>(payload, out var request) && Enum.IsDefined(request))
                    g.Requests.Enqueue(request);
                else
                    Log.Write($"{g.Who}unknown request '{payload}' ignored.");
                break;
            case "port":
                g.AtPort = payload == "1";
                break;
            case "sync":
                g.SentAim = null;
                g.SentHud = null;
                Log.Write($"{g.Who}joined with Build Planner; serving their queue.");
                break;
        }
    }

    /// <summary>
    /// Host, server thread, every 3rd tick (or at once when a guest pressed a key): each guest's
    /// aim, key presses and carried counts, done on that guest's own character, then only what
    /// changed is sent to them.
    /// </summary>
    private static void GuestsTick(Session server) => GuestsTickCore(server);

    /// <summary>Host: does any guest have a key press waiting? (Then the server tick runs at once.)</summary>
    private static bool GuestsHaveRequests()
    {
        foreach (var g in Guests.Values)
            if (!g.Requests.IsEmpty)
                return true;
        return false;
    }

    private static void GuestsTickCore(Session server)
    {
        if (Guests.IsEmpty || _loadedWorld == null)
            return;
        foreach (var g in Guests.Values)
        {
            if (!PeLink.PlayerHasPlugin(g.Id))
                continue;
            if (!g.Loaded)
            {
                g.Loaded = true;
                int skipped = g.Queue.LoadWorld(_loadedWorld, ResolveItem);
                Log.Write($"{g.Who}queue loaded, {g.Queue.Count} entries" + (skipped != 0 ? $" ({skipped} skipped)." : "."));
            }

            AimState aim;
            Entity? character = null;
            try { character = CharacterOf(server, g.Id); }
            catch (Exception ex) { Log.Write($"{g.Who}character lookup failed: {ex.GetType().Name}: {ex.Message}"); }
            if (character == null)
            {
                // Dead, respawning or still loading: drop presses, there's no one to act for.
                while (g.Requests.TryDequeue(out _)) { }
                aim = AimState.None with { Why = "your character wasn't found on the host" };
            }
            else
                aim = ProcessPlayer(character, g.AtPort, g.Queue, g.Requests, g.Who);

            // Aim: only when it changed (the guest decides from it whether a right-click is ours).
            if (g.SentAim == null || !SameAim(aim, g.SentAim))
            {
                g.SentAim = aim;
                PeLink.SendToPlayer(g.Id, "aim", EncodeAim(aim));
            }
            // Panel lines: only when they changed (queue edits, carried counts).
            string hud = g.Queue.Count.ToString(CultureInfo.InvariantCulture) + "\n" + string.Join("\n", g.Queue.Hud.Lines);
            if (hud != g.SentHud)
            {
                g.SentHud = hud;
                PeLink.SendToPlayer(g.Id, "hud", hud);
            }
        }
    }

    // Detail is for the host's log only, so it doesn't count as a change.
    private static bool SameAim(AimState a, AimState b) =>
        a.CanQueue == b.CanQueue && a.CanUnqueue == b.CanUnqueue && a.AtPort == b.AtPort && a.Label == b.Label && a.Why == b.Why;

    // Tab-separated: canQueue, canUnqueue, atPort (1/0), label, why. Tabs never appear in block names.
    private static string EncodeAim(AimState a) =>
        $"{(a.CanQueue ? 1 : 0)}\t{(a.CanUnqueue ? 1 : 0)}\t{(a.AtPort ? 1 : 0)}\t{a.Label.Replace('\t', ' ')}\t{a.Why.Replace('\t', ' ')}";

    private static AimState? DecodeAim(string s)
    {
        var f = s.Split('\t');
        if (f.Length < 5)
            return null;
        return new AimState(f[0] == "1", f[1] == "1", f[2] == "1", f[3], f[4]);
    }

    // ------------------------------------------------------------------ guest side

    private static bool? _sentPort;          // last port state sent to the host (null = none yet)
    private static bool _guestNoticeShown;   // "the host doesn't run Build Planner" shown once per world

    /// <summary>Guest, client thread (every 4th client tick): tell the host when we start or stop
    /// looking at a conveyor port, and keep the aim honest while the host hasn't answered.</summary>
    private static void GuestClientTick(bool atPort)
    {
        switch (PeLink.Host)
        {
            case HostState.Yes:
                if (_sentPort != atPort)
                {
                    _sentPort = atPort;
                    PeLink.SendToHost("port", atPort ? "1" : "0");
                }
                break;
            case HostState.No:
                Aim = AimState.None with { Why = "the host doesn't run Build Planner" };
                break;
            default:
                Aim = AimState.None with { Why = "waiting for the host's Build Planner" };
                break;
        }
    }

    /// <summary>Guest: the host answered the hello (Yes) or never did (No).</summary>
    private static void OnHostStateChanged(HostState state)
    {
        // Our own server answering our own hello (single player / hosting) is not guest mode.
        if (!IsGuest)
            return;
        if (state == HostState.Yes)
        {
            Log.Write("Guest mode: the host runs Build Planner; my queue is kept on the host.");
            _sentPort = null;   // resend on the next client tick
            PeLink.SendToHost("sync", "");
            Planner.Local.Notify("Build Planner ready (queue kept by the host)");
        }
        else if (state == HostState.No && !_guestNoticeShown)
        {
            _guestNoticeShown = true;
            Planner.Local.Notify("Build Planner needs the host to run it too");
            Log.Write("Guest mode: the host doesn't run Build Planner; planner keys do nothing.");
        }
    }

    /// <summary>Guest, client thread: a message from the host.</summary>
    private static void OnGuestReceive(string kind, string payload)
    {
        // Messages to ourselves while hosting would hide the real local queue: guests only.
        if (!IsGuest)
            return;
        switch (kind)
        {
            case "aim":
                if (DecodeAim(payload) is { } aim)
                    Aim = aim;
                break;
            case "hud":
                // First line: how many blocks are queued; the rest: the panel lines.
                var lines = payload.Split('\n');
                int.TryParse(lines[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int count);
                Planner.Local.SetRemote(count, lines.Skip(1).Where(l => l.Length > 0).ToArray());
                break;
            case "note":
                Planner.Local.Notify(payload);
                break;
        }
    }
}
