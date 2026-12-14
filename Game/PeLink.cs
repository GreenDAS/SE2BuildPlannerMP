// SHARED FILE - the master copy is Plugins\Multiplayer\_shared\PeLink.cs. Each MP plugin has a copy
// in its Game\ folder with only the namespace line changed (scripts: _shared\copy-link.ps1).
// Edit the master and re-copy; don't edit a plugin's copy on its own.
//
// Host <-> guest plugin link over two existing game calls that carry a free string:
//   guest -> host : ScreenOpeningSessionComponent.ReportScreenOpened(clientSession, text)  (public)
//                   host side: prefix on ScreenOpeningSessionComponent.ScreenOpenedByPlayer(text, player)
//   host -> guest : SafeZoneNotificationServerSessionComponent.NotifyClient(server, clientId, text) (private)
//                   guest side: prefix on SafeZonesNotificationSessionComponent.NotifyActionRejected(text)
//
// Every line starts with this plugin's own prefix, such as "PE1.TP|". A plugin only swallows lines
// with ITS prefix and lets everything else through, so several MP plugins can share the two calls
// without eating each other's messages (Harmony runs every plugin's prefix in turn).
//
// Wire format: <prefix><kind>|<msgId>|<part>/<parts>|<payload chunk>
//   Long payloads are split into chunks of ChunkSize characters and put back together on arrival.
// Kinds used by the link itself: "hello" (guest -> host, payload = version) and
// "welcome" (host -> guest, payload = version). Plugins add their own kinds (e.g. "req" / "rep").
//
// Guest: ~5 s after joining a world, says hello every 10 s until the host welcomes it (up to 12
// tries, about 2 minutes). No answer: HostState = No (a later welcome still turns it to Yes).
// Host: remembers every player who said hello and answers welcome to that player only.
using System.Collections.Concurrent;
using System.Reflection;
using Keen.Game2.Simulation.GameSystems.Identities;
using Keen.Game2.Simulation.GameSystems.Ownership;
using Keen.Game2.Simulation.GameSystems.UI;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Multiplayer;
using Keen.VRage.Multiplayer.NetworkStories;
using SE2Core;

namespace SE2BuildPlannerMP.Game;

internal enum HostState { Unknown, Yes, No }

internal static class PeLink
{
    // ---------------- set up by the plugin (Hooks.Declare) ----------------
    /// <summary>Short tag for this plugin's lines, unique among the MP plugins ("GT", "TP", "BP").</summary>
    public static string Tag = "XX";
    /// <summary>The plugin's name, for the log.</summary>
    public static string PluginName = "Plugin";
    /// <summary>Host side: a guest's message (player, kind, payload). Called on the server thread.</summary>
    public static Action<IdentityId, string, string>? OnHostReceive;
    /// <summary>Guest side: a host's message (kind, payload). Called on the client thread.</summary>
    public static Action<string, string>? OnGuestReceive;
    /// <summary>Guest side: the host answered or gave up (new state).</summary>
    public static Action<HostState>? OnHostStateChanged;

    public static Feature Feature = null!;

    private const int ChunkSize = 180;
    private const int MaxHellos = 12;
    private static string Prefix => "PE1." + Tag + "|";
    private static readonly string Version = typeof(PeLink).Assembly.GetName().Version?.ToString() ?? "0";
    private static MethodInfo? _notifyClient;   // SafeZoneNotificationServerSessionComponent.NotifyClient (private static)

    /// <summary>Declares the link feature. Call from Hooks.Declare; other features may depend on it.</summary>
    public static Feature Define(string tag, string pluginName)
    {
        Tag = tag;
        PluginName = pluginName;
        Feature = Feature.Define("Host-guest link", f =>
        {
            f.NeedMethod(typeof(ScreenOpeningSessionComponent), "ReportScreenOpened");
            f.Prefix(typeof(ScreenOpeningSessionComponent), "ScreenOpenedByPlayer", typeof(PeLink), nameof(ScreenOpenedPrefix));
            f.Prefix(typeof(Keen.Game2.Client.WorldObjects.SafeZones.SafeZonesNotificationSessionComponent), "NotifyActionRejected", typeof(PeLink), nameof(SafeZoneNotifyPrefix));
            _notifyClient = f.NeedMethod(typeof(Keen.Game2.Simulation.WorldObjects.SafeZones.SafeZoneNotificationServerSessionComponent), "NotifyClient") as MethodInfo;
            f.NeedMethod(typeof(IdentitiesSessionComponent), "TryGetClientFromIdentity");
            f.Postfix(typeof(Scene), "Tick", typeof(PeLink), nameof(SceneTickPostfix));
        });
        return Feature;
    }

    // ---------------- guest state ----------------
    private static Session? _clientSession;
    private static DateTime _nextHello;
    private static int _hellos;
    private static volatile HostState _host;
    /// <summary>Guest: does the host run this plugin? Unknown until it answers or we give up.</summary>
    public static HostState Host => _host;
    private static readonly ConcurrentQueue<string> ToHost = new();

    // ---------------- host state ----------------
    private static readonly ConcurrentQueue<(IdentityId Player, string Line)> ToPlayers = new();
    private static readonly HashSet<IdentityId> PlayersWithPlugin = new();
    private static readonly object HostGate = new();

    // ---------------- both: message ids and reassembly ----------------
    private static int _nextId;
    // Partial long messages: (sender, msgId) -> chunks. Sender is the player id on the host, 0 on a guest.
    private static readonly Dictionary<(long Sender, string Id), (string Kind, string?[] Parts, DateTime Started)> Partial = new();
    private static readonly object PartialGate = new();

    // ================= engine thread, 1 Hz =================

    /// <summary>Guest timing: notices joining/leaving a world and says hello until welcomed.</summary>
    public static void Tick()
    {
        var client = Sessions.Client;
        if (!ReferenceEquals(client, _clientSession))
        {
            _clientSession = client;
            _hellos = 0;
            SetHost(HostState.Unknown);
            if (client != null)
            {
                _nextHello = DateTime.UtcNow.AddSeconds(5);
                Log.Write("Link: world joined, will say hello to the host in 5 s.");
            }
            if (Sessions.Server == null)
                lock (HostGate)
                    PlayersWithPlugin.Clear();
            lock (PartialGate)
                Partial.Clear();
        }
        if (client == null || _host == HostState.Yes || DateTime.UtcNow < _nextHello)
            return;
        if (_hellos >= MaxHellos)
        {
            if (_host != HostState.No)
            {
                SetHost(HostState.No);
                Log.Write($"Link: no answer after {MaxHellos} hellos - the host does not run {PluginName}.");
            }
            return;
        }
        _hellos++;
        _nextHello = DateTime.UtcNow.AddSeconds(10);
        SendToHost("hello", Version);
    }

    private static void SetHost(HostState s)
    {
        if (_host == s)
            return;
        _host = s;
        try { OnHostStateChanged?.Invoke(s); }
        catch (Exception ex) { Log.Write($"Link: host-state handler failed: {ex.GetType().Name}: {ex.Message}"); }
    }

    // ================= sending =================

    /// <summary>Guest, any thread: queue a message for the host (sent on the next client tick).</summary>
    public static void SendToHost(string kind, string payload)
    {
        foreach (var line in Frame(kind, payload))
            ToHost.Enqueue(line);
    }

    /// <summary>Host, any thread: queue a message for one player (sent on the next server tick).
    /// Only players who said hello get anything: a player without the plugin would see a popup.</summary>
    public static bool SendToPlayer(IdentityId player, string kind, string payload)
    {
        if (!PlayerHasPlugin(player))
            return false;
        foreach (var line in Frame(kind, payload))
            ToPlayers.Enqueue((player, line));
        return true;
    }

    /// <summary>Host: has this player said hello (so runs this plugin)?</summary>
    public static bool PlayerHasPlugin(IdentityId player)
    {
        lock (HostGate)
            return PlayersWithPlugin.Contains(player);
    }

    private static IEnumerable<string> Frame(string kind, string payload)
    {
        payload ??= "";
        string id = Interlocked.Increment(ref _nextId).ToString(System.Globalization.CultureInfo.InvariantCulture);
        int parts = Math.Max(1, (payload.Length + ChunkSize - 1) / ChunkSize);
        for (int i = 0; i < parts; i++)
        {
            int start = i * ChunkSize;
            string chunk = start < payload.Length ? payload.Substring(start, Math.Min(ChunkSize, payload.Length - start)) : "";
            yield return $"{Prefix}{kind}|{id}|{i + 1}/{parts}|{chunk}";
        }
    }

    // ================= Scene.Tick postfix: actual sends, on each world's own thread =================

    private static void SceneTickPostfix(Scene __instance) => Feature.Run(() =>
    {
        var client = Sessions.Client;
        if (client != null && ReferenceEquals(__instance, client.Scene))
        {
            while (ToHost.TryDequeue(out var line))
            {
                try
                {
                    ScreenOpeningSessionComponent.ReportScreenOpened(client, line).SkipWait();
                    Log.Write($"Link SEND to host: '{Short(line)}'.");
                }
                catch (Exception ex)
                {
                    Log.Write($"Link: sending to the host failed: {ex.GetType().Name}: {ex.Message}");
                }
            }
            return;
        }
        var server = Sessions.Server;
        if (server != null && ReferenceEquals(__instance, server.Scene))
        {
            while (ToPlayers.TryDequeue(out var msg))
                SendNow(server, msg.Player, msg.Line);
        }
    });

    private static void SendNow(Session server, IdentityId player, string line)
    {
        try
        {
            ClientId? clientId = null;
            foreach (var sc in server.SessionComponents.Components)
                if (sc is IdentitiesSessionComponent ids)
                {
                    clientId = ids.TryGetClientFromIdentity(player);
                    break;
                }
            if (clientId == null)
            {
                Log.Write($"Link: no connection for player {player}; message dropped.");
                return;
            }
            if (_notifyClient?.Invoke(null, new object[] { server, clientId.Value, line }) is NetworkStory story)
                story.SkipWait();
            Log.Write($"Link SEND to player {player} (client {clientId.Value}): '{Short(line)}'.");
        }
        catch (Exception ex)
        {
            Log.Write($"Link: message to player {player} failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // ================= receiving =================

    /// <summary>Host, server thread: prefix on ScreenOpeningSessionComponent.ScreenOpenedByPlayer.
    /// Swallows (false) only this plugin's lines; everything else goes on to the game and to other plugins.</summary>
    private static bool ScreenOpenedPrefix(string screenName, IdentityId player)
    {
        bool runOriginal = true;
        Feature.Run(() =>
        {
            if (screenName == null || !screenName.StartsWith(Prefix, StringComparison.Ordinal))
                return;
            runOriginal = false;
            if (!Unframe(screenName, (long)player, out var kind, out var payload))
                return;
            Log.Write($"Link RECV on host from player {player}: {kind} '{Short(payload)}'.");
            if (kind == "hello")
            {
                bool first;
                int count;
                lock (HostGate)
                {
                    first = PlayersWithPlugin.Add(player);
                    count = PlayersWithPlugin.Count;
                }
                Log.Write($"Link: player {player} runs {PluginName} {payload}{(first ? "" : " (again)")}; {count} player(s) with the plugin.");
                SendToPlayer(player, "welcome", Version);
                return;
            }
            if (!PlayerHasPlugin(player))
            {
                Log.Write($"Link: '{kind}' from player {player} before hello; ignored.");
                return;
            }
            OnHostReceive?.Invoke(player, kind, payload);
        });
        return runOriginal;
    }

    /// <summary>Guest, client thread: prefix on SafeZonesNotificationSessionComponent.NotifyActionRejected.
    /// Swallows (no popup) only this plugin's lines.</summary>
    private static bool SafeZoneNotifyPrefix(string rejectMessage)
    {
        bool runOriginal = true;
        Feature.Run(() =>
        {
            if (rejectMessage == null || !rejectMessage.StartsWith(Prefix, StringComparison.Ordinal))
                return;
            runOriginal = false;
            if (!Unframe(rejectMessage, 0, out var kind, out var payload))
                return;
            Log.Write($"Link RECV from host: {kind} '{Short(payload)}'.");
            if (kind == "welcome")
            {
                if (_host != HostState.Yes)
                    Log.Write($"Link OK: the host runs {PluginName} {payload}.");
                SetHost(HostState.Yes);
                return;
            }
            OnGuestReceive?.Invoke(kind, payload);
        });
        return runOriginal;
    }

    /// <summary>Parses one line; returns true once a whole message (all its chunks) is in.</summary>
    private static bool Unframe(string line, long sender, out string kind, out string payload)
    {
        kind = payload = "";
        // [0] prefix+kind, [1] id, [2] part/parts, [3] chunk (may contain '|')
        var f = line.Substring(Prefix.Length).Split('|', 4);
        if (f.Length < 4)
        {
            Log.Write($"Link: malformed line '{Short(line)}'.");
            return false;
        }
        kind = f[0];
        var pp = f[2].Split('/');
        if (pp.Length != 2 || !int.TryParse(pp[0], out int part) || !int.TryParse(pp[1], out int parts) || part < 1 || part > parts || parts > 64)
        {
            Log.Write($"Link: bad part number in '{Short(line)}'.");
            return false;
        }
        if (parts == 1)
        {
            payload = f[3];
            return true;
        }
        lock (PartialGate)
        {
            var key = (sender, f[1]);
            if (!Partial.TryGetValue(key, out var p) || p.Parts.Length != parts)
                p = (kind, new string?[parts], DateTime.UtcNow);
            p.Parts[part - 1] = f[3];
            // Drop partial messages older than 30 s (a chunk was lost).
            foreach (var old in Partial.Where(kv => DateTime.UtcNow - kv.Value.Started > TimeSpan.FromSeconds(30)).Select(kv => kv.Key).ToList())
                Partial.Remove(old);
            if (p.Parts.Any(x => x == null))
            {
                Partial[key] = p;
                return false;
            }
            Partial.Remove(key);
            payload = string.Concat(p.Parts);
            return true;
        }
    }

    private static string Short(string s) => s.Length <= 120 ? s : s.Substring(0, 117) + "...";

    /// <summary>Forget guest-side state (world unloaded).</summary>
    public static void Reset()
    {
        _clientSession = null;
        _hellos = 0;
        _host = HostState.Unknown;
    }
}
