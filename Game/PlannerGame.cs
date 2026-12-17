// Everything that reads or changes game state for the build planner.
//
// FULLY CLIENT-SIDE (rewrite 2026-12-15, GreenDAS's request): the planner runs only in the local
// player's own CLIENT world, the same way whether this computer is a multiplayer guest, the host,
// or single player. No host plugin is needed and nothing is sent between plugins.
//
//   - What a block still needs: its synced build progress, minus the parts the welder's own HUD
//     says are already in the block (WelderView.cs). Holograms (projections): the full cost.
//   - Pulling components at a conveyor port: the game's terminal inventory request
//     (ITerminalInventory, PlannerPull.cs), the same request the inventory screen sends.
//   - Sending the queue to assemblers: the game's terminal production request
//     (ITerminalProduction, PlannerProduce.cs), the same request the production screen sends.
//   The server checks every request exactly as it checks the player's own terminal clicks.
//
// The queue lives only in this game's memory (Planner.Local): no files, nothing saved per world.
// It is cleared when the world closes.
//
// Threads:
// Built on greensutil (2026-12-16): the local player and their character come from greensutil's
// Player class, the world sessions from Greens.Client / Greens.Server, the port's grid from Grid.
//
//   client Scene.Tick postfix -> finds the local character (by the game's player id), what it aims
//                                at and holds, whether a menu is open; publishes Aim; runs the key
//                                presses waiting in Requests.
//   input thread              -> reads Aim, adds key presses to Requests (PlannerInput).
//   terminal request replies  -> pulls/production run as async steps (PlannerPull/PlannerProduce);
//                                they only touch the queue (locked) and the game's streamed models.
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using Keen.Game2.Client.GameSystems.CameraSystems.Adapters;
using Keen.Game2.Client.GameSystems.Interaction;
using Keen.Game2.Client.WorldObjects.Tools;
using Keen.Game2.Simulation.WorldObjects.Characters;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.Items;
using Keen.Game2.Simulation.WorldObjects.Tools;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Library.Definitions;
using Keen.VRage.Library.Memory;
using Keen.VRage.Library.Utils;
using GreensUtil;
using SE2Core;

namespace SE2BuildPlannerMP.Game;

/// <summary>What the player aims at, as last seen by the client tick. Immutable.</summary>
internal sealed record AimState(bool CanQueue, bool CanUnqueue, bool AtPort, string Label, string Why = "", string Detail = "")
{
    // Why: why the queue key would do nothing right now (empty when it would queue).
    // Detail: extra numbers for the log only (build progress, what is still needed, what the
    // block already holds), so a disputed "already holds all its components" can be checked.
    public static readonly AimState None = new(false, false, false, "", "not aiming at a block");
}

/// <summary>What a key press asks the client tick to do:
/// Queue / Unqueue the aimed block, Withdraw (WithdrawKeep = keep the queue), Produce 1 or 10 sets,
/// Clear the queue, RemoveLast queued block.</summary>
internal enum RequestKind { Queue, Unqueue, Withdraw, WithdrawKeep, Produce, Produce10, Clear, RemoveLast }

internal static partial class PlannerGame
{
    // Set by Hooks.Declare (optional private members; each one missing only turns off its feature).
    internal static FieldInfo? UseActionField;      // InteractorEntityComponent._useAction (client)
    internal static FieldInfo? TerminalScreenField; // SessionInGameUISessionComponent._terminalScreen (client)
    internal static FieldInfo? GameMenuField;       // SessionInGameUISessionComponent._inGameMenuScreen (client)
    // The game's current "E" action type name ("none" when empty), for the log when the withdraw key
    // misses. Written by the client tick, read by the input thread.
    internal static volatile string UseActionName = "none";

    // Published for the input thread: what the player aims at, and whether a menu/terminal is open.
    public static volatile AimState Aim = AimState.None;
    public static volatile bool UiOpen;
    /// <summary>Why the planner keys are paused ("" when active), for the log and the HUD.</summary>
    public static volatile string PauseReason = "";

    // Key presses waiting for the client tick (input thread adds, client tick takes).
    private static readonly ConcurrentQueue<RequestKind> Requests = new();
    // Item GUID (as text) -> the game's item definition, for every item the queue mentions.
    // Concurrent: the client tick adds, terminal request replies read.
    private static readonly ConcurrentDictionary<string, ItemDefinition> ItemDefs = new();

    // Client tick state (client thread only).
    private static int _clientTicks;                 // counts every client tick
    private static Entity? _lastCharacter;           // last local character found (to log changes once)
    private static bool _loggedClientTick, _cursorIgnoredLogged, _readyAnnounced, _wasInWorld;

    // Local-character lookup, following the project's ID rule (see FindLocalCharacter).
    private static int _lookupFailures;              // failed tries in a row
    private static int _nextLookupTick;              // after 5 failures: retry only every few seconds
    private static bool _lookupStatusShown;          // the "can't find your character" status was shown
    private static bool _idLookupMissing;            // this game build has no player-id lookup on the client

    /// <summary>True when we joined someone else's game (a client world but no server world here).
    /// Only used in log lines now: the planner works the same way either way.</summary>
    public static bool IsGuest => Greens.Server == null && Greens.Client != null;

    /// <summary>Input thread: ask the next client tick to carry out a key press.</summary>
    public static void Request(RequestKind kind) => Requests.Enqueue(kind);

    /// <summary>Harmony postfix on Scene.Tick (every scene). Only the CLIENT scene is used: in single
    /// player the server scene ticks in the same process, but the planner ignores it so single
    /// player, host and guest all run exactly the same code.</summary>
    public static void OnSceneTick(Scene scene)
    {
        var client = Greens.Client;
        if (client == null || !ReferenceEquals(scene, client.Scene))
            return;
        _clientTicks++;
        // Every 4th tick is plenty for aiming and menu checks; a waiting key press runs at once.
        if (!Requests.IsEmpty || _clientTicks % 4 == 0)
            ClientTick(client);
    }

    // ------------------------------------------------------------------ client tick

    /// <summary>
    /// Client thread. Works out what the planner needs, then runs waiting key presses:
    ///   1. the local character (by the game's player id),
    ///   2. whether the player looks at a conveyor port (the game's "use" action says so),
    ///   3. whether a menu, the terminal or another window has the mouse (keys paused),
    ///   4. what the player aims at and holds (Aim, for the input thread),
    ///   5. the key presses waiting in Requests,
    ///   6. now and then, the "carried / needed" counts on the HUD.
    /// </summary>
    private static void ClientTick(Session client)
    {
        if (!_loggedClientTick)
        {
            _loggedClientTick = true;
            Log.Write("Client tick hook running (planner runs on this computer only; no host plugin needed).");
        }
        // Tell the HUD we're in a running world.
        PlannerHud.InWorld = true;
        Interlocked.Exchange(ref PlannerHud.LastWorldTick, Environment.TickCount64);
        _wasInWorld = true;

        // 1. The local character.
        var character = FindLocalCharacter(client);
        if (character != null && !ReferenceEquals(character, _lastCharacter))
        {
            _lastCharacter = character;
            Log.Write("Local character found.");
        }
        if (character != null && !_readyAnnounced)
        {
            _readyAnnounced = true;
            Planner.Local.Notify("Build Planner ready");
            Log.Write($"Build Planner ready ({(IsGuest ? "guest" : Greens.Server != null ? "host or single player" : "client")}).");
        }

        // 2. The character's interactor holds the action "E" would do now; UseConveyorAction means
        //    the player looks at a conveyor port. We keep the action itself: it carries the port's
        //    block and its model dummy, which say which conveyor node the port is.
        UseConveyorAction? portAction = null;
        if (character != null && UseActionField != null)
        {
            var interactor = Find<InteractorEntityComponent>(character);
            if (interactor != null)
            {
                object? action = UseActionField.GetValue(interactor);
                portAction = action as UseConveyorAction;
                UseActionName = action?.GetType().Name ?? "none";
            }
        }

        // 3. Should the planner keys pause?
        UpdatePause(client);

        // 4. What is aimed at, and what it would do.
        Target target = character != null ? ReadTarget(client, character, portAction) : new Target();
        Aim = character != null ? BuildAim(target) : AimState.None with { Why = "your character wasn't found" };

        // 5. Key presses.
        while (Requests.TryDequeue(out var request))
            RunRequest(request, client, character, target);

        // 6. HUD counts, every ~30 client ticks (about half a second).
        if (character != null && _clientTicks % 32 == 0)
            PublishCarried(client, character);
    }

    /// <summary>
    /// Client thread: the local character, by the game's own player id (greensutil Player.Local).
    /// The retry counting stays here instead of greensutil's Lookup: Lookup stops for good after 5
    /// failures, but the planner must keep looking (every respawn removes the character for a while).
    /// Project rule (GreenDAS, 2026-12-15): the game's ID first; a fallback only where the game build
    /// has no ID lookup; retry up to 5 times, then a status message; log every failed try. After the
    /// 5th failure it keeps trying, but only every ~5 seconds (still logging each try), so a long
    /// respawn screen doesn't flood the log.
    /// </summary>
    private static Entity? FindLocalCharacter(Session client)
    {
        if (_lookupFailures >= 5 && _clientTicks < _nextLookupTick)
            return null;

        Entity? found = null;
        string why;
        if (!_idLookupMissing)
        {
            try
            {
                found = LocalCharacterById(client, out why);
            }
            catch (Exception ex) when (ex is MissingMemberException or TypeLoadException)
            {
                // This game build has no player-id lookup on the client: use the fallback from now on.
                _idLookupMissing = true;
                why = $"no player-id lookup in this game build ({ex.GetType().Name})";
                Log.Write($"Character lookup: {why}; using the character with the local HUD instead.");
            }
        }
        else
            why = "";
        if (found == null && _idLookupMissing)
            found = LocalCharacterByHud(client, out why);

        if (found != null)
        {
            if (_lookupFailures > 0)
                Log.Write($"Character lookup: found after {_lookupFailures} failed tr{(_lookupFailures == 1 ? "y" : "ies")}.");
            _lookupFailures = 0;
            _lookupStatusShown = false;
            return found;
        }

        _lookupFailures++;
        Log.Write($"Character lookup try {_lookupFailures} failed: {why}.");
        if (_lookupFailures >= 5)
        {
            _nextLookupTick = _clientTicks + 300;   // about 5 s at 60 ticks/s
            if (!_lookupStatusShown)
            {
                _lookupStatusShown = true;
                Planner.Local.Notify("Build Planner: waiting for your character");
                Log.Write("Character lookup: 5 tries failed; status shown, retrying every few seconds.");
            }
        }
        return null;
    }

    /// <summary>
    /// The ID-based lookup through greensutil: greensutil learns the local player's id from the game
    /// once a second (ClientPlayersSessionComponent.LocalPlayerIdentity), and Player.LocalCharacter
    /// asks the game for the bottom of that player's control stack, which is always their character
    /// (seated or not). In its own never-inlined method so a game build without these members fails
    /// when it is called (caught above), not when FindLocalCharacter is compiled.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Entity? LocalCharacterById(Session client, out string why)
    {
        var me = Player.Local;
        if (me == null)
        {
            why = "greensutil doesn't know the local player yet (it asks the game once a second)";
            return null;
        }
        var character = me.LocalCharacter(client);
        why = character == null ? $"{me} controls nothing yet (loading or respawning)" : "";
        return character;
    }

    /// <summary>Fallback for game builds without the client player-id lookup: the character that has
    /// the HUD component. The client builds that HUD for its own player only.</summary>
    private static Entity? LocalCharacterByHud(Session client, out string why)
    {
        foreach (var e in client.GetEntitiesOfType<CharacterHUDComponent>())
        {
            why = "";
            return e;
        }
        why = "no character with a HUD in the client world";
        return null;
    }

    /// <summary>
    /// Client thread: should the planner keys pause? Reasons, checked in this order: the Esc menu,
    /// the terminal (their private screen fields are null when closed), the game window not being in
    /// front. A visible mouse cursor alone doesn't pause: it stayed "on" after some screens closed and
    /// blocked the keys for minutes. Typing in the terminal is covered because the terminal pauses.
    /// </summary>
    private static void UpdatePause(Session client)
    {
        string reason = "";
        bool gameMenu = false, terminal = false;
        if (TerminalScreenField != null || GameMenuField != null)
        {
            foreach (var sc in client.SessionComponents.Components)
            {
                if (sc.GetType().Name != "SessionInGameUISessionComponent")
                    continue;
                gameMenu = GameMenuField?.GetValue(sc) != null;
                terminal = TerminalScreenField?.GetValue(sc) != null;
                break;
            }
        }
        bool cursor = false;
        if (gameMenu)
            reason = "Esc menu open";
        else if (terminal)
            reason = "terminal open";
        try
        {
            var window = Singleton<VRageCore>.Instance.Engine?.Single<Keen.VRage.Core.Platform.IPlatformWindows>()?.Window;
            if (window != null)
            {
                if (reason.Length == 0 && !window.IsActive)
                    reason = "game window not in front";
                cursor = window.ShowCursor;
            }
        }
        catch { }
        // Log (once per change) when the cursor shows outside the menu/terminal, to learn which
        // screens do that. It doesn't pause the keys.
        if (cursor && reason.Length == 0)
        {
            if (!_cursorIgnoredLogged)
            {
                _cursorIgnoredLogged = true;
                Log.Write("Mouse cursor is showing outside the menu/terminal; planner keys stay active.");
            }
        }
        else
            _cursorIgnoredLogged = false;

        bool uiOpen = reason.Length > 0;
        if (uiOpen != UiOpen || (uiOpen && reason != PauseReason))
            Log.Write(uiOpen ? $"Planner keys paused: {reason}." : "Planner keys active.");
        PauseReason = reason;
        UiOpen = uiOpen;
        PlannerHud.GameMenuOpen = gameMenu;
        PlannerHud.PauseReason = gameMenu || terminal ? "" : reason;   // the HUD is hidden/covered in those
    }

    // ------------------------------------------------------------------ what is aimed at

    /// <summary>What the player aims at and holds, worked out on the client.</summary>
    private sealed class Target
    {
        public string Label = "";          // the block's name, for messages and the log
        public string? QueueKind;          // "block" | "projection" | null
        public string BlockKey = "";       // block definition GUID: queue entries match by block type
        public string BlockName = "";
        public List<(ItemDefinition Def, int Amount)> Missing = new();   // items the block still needs
        public string MissingNote = "";    // how Missing was worked out (pool used / estimate and why)
        public Entity? Port;               // block whose conveyor network we pull from / produce on
        public Keen.VRage.Core.Model.ModelDummy? PortDummy; // the port's model dummy (says which conveyor node)
        public CubeBlockComponent? Block;  // the real (unfinished) block aimed at, for log details
        public WelderView Welder = WelderView.None;
        public bool HandsEmpty;            // nothing in hand (for QueueTools = "welderOrEmptyHands")
    }

    /// <summary>
    /// Client thread: reads what the character aims at.
    ///   - Queueing uses the welder's own target (its HUD knows the exact block, holograms included,
    ///     and only within welding range); without a welder target, the block the player looks at.
    ///   - A real block is queueable while not fully built; a hologram block with its full cost.
    ///   - A port: the game's conveyor "E" action, or (setting) any block with an inventory.
    /// </summary>
    private static Target ReadTarget(Session client, Entity character, UseConveyorAction? portAction)
    {
        var t = new Target();
        try
        {
            t.Welder = WelderView.Read(client, character);
        }
        catch (Exception ex) when (ex is TypeLoadException or MissingMemberException)
        {
            // A game build without the welder types: no welder info (queueing then needs QueueTools = "any").
            t.Welder = WelderView.None;
        }
        t.HandsEmpty = HandsEmpty(character);

        // The game's own "what am I looking at" component on the client character.
        Entity? aimed = Find<InteractedEntityProviderComponent>(character)?.InteractedEntity;

        // The welder's own target wins. When it targets a hologram (TargetDef set, no TargetBlock),
        // a real block behind the hologram must not be picked instead (review, 2026-12-15).
        var block = t.Welder.TargetBlock ?? (t.Welder.TargetDef == null ? aimed?.TryGet<CubeBlockComponent>() : null);
        if (block != null)
        {
            t.Label = Name(block.Definition);
            if (block.EffectiveBuildProgress < 1f)
            {
                t.QueueKind = "block";
                t.BlockKey = block.Definition.Guid.ToString();
                t.BlockName = t.Label;
                t.Missing = MissingForBlock(block, t.Welder, out t.MissingNote);
                t.Block = block;
            }
        }
        else if (t.Welder.TargetDef is { } def)
        {
            // The welder aims at a hologram block of a projection: nothing built yet, so it needs
            // every component (amounts rounded up).
            t.Label = Name(def) + " (projected)";
            t.QueueKind = "projection";
            t.BlockKey = def.Guid.ToString();
            t.BlockName = Name(def);
            t.Missing = Merge(def.Items.Select(i => (i.Item, (int)Math.Ceiling((double)i.Amount))));
            t.MissingNote = "hologram: full cost";
        }

        // A port: the game's conveyor "E" action (an actual port, small ones included), or (setting
        // AnyInventoryBlockIsPort) a block with an inventory. GreenDAS's choice (2026-12-15): real
        // ports, not any conveyor tube; the HUD says why when it misses. The server checks the
        // conveyor connection of every transfer.
        if (portAction != null)
        {
            t.Port = portAction.Entity;
            t.PortDummy = portAction.ModelDummy;
            if (t.Label.Length == 0 && portAction.Entity.TryGet<CubeBlockComponent>() is { } pb)
                t.Label = Name(pb.Definition);
        }
        else if (PlannerConfig.Current.AnyInventoryBlockIsPort && aimed != null
                 && aimed.TryGet<CubeBlockComponent>() != null && Find<InventoryComponent>(aimed) != null)
            t.Port = aimed;
        return t;
    }

    /// <summary>Client thread: Aim (for the input thread) from the target.</summary>
    private static AimState BuildAim(Target t)
    {
        bool toolOk = ToolAllowsQueue(t);
        // Why the queue key would do nothing here (shown and logged when it's pressed anyway).
        string why =
            t.QueueKind == null ? (t.Label.Length == 0 ? "not aiming at a block" : $"{t.Label} is fully built")
            : !toolOk ? "hold a welder to queue blocks"
            : t.Missing.Count == 0 ? $"{t.Label} already holds all its components - just weld it"
            : "";
        // Log detail only when the answer is "nothing missing" (GreenDAS disputed it, 2026-12-13).
        string detail = t.Block != null && t.Missing.Count == 0 ? DescribeBlockItems(t.Block, t.Welder) : "";
        // CanQueue: an unfinished block that still needs items. CanUnqueue: any queueable block (to
        // remove its type from the queue). AtPort: somewhere we can pull from.
        return new AimState(
            t.QueueKind != null && t.Missing.Count > 0 && toolOk,
            t.QueueKind != null && toolOk,
            t.Port != null, t.Label, why, detail);
    }

    /// <summary>
    /// Items still needed = items for (current progress .. 1) minus the parts already in the block's
    /// prepaid pool. The progress is synced to every client; the pool is read from the welder's HUD
    /// (WelderView) and only used when the welder targets this very block. Without it, the result is
    /// an estimate that may count a few parts too many; <paramref name="note"/> says which.
    /// </summary>
    private static List<(ItemDefinition Def, int Amount)> MissingForBlock(CubeBlockComponent block, WelderView welder, out string note)
    {
        // Ask the block definition which items take it from its current progress to fully built
        // (the same call the game's welder uses). Buffer is the game's pooled list type.
        var merged = Merge(ItemsToFinish(block));

        List<ItemAmount>? pool = ReferenceEquals(welder.TargetBlock, block) ? welder.Prepaid : null;
        if (pool == null)
        {
            note = "estimate from build progress: " + (welder.TargetBlock == null
                ? (welder.PrepaidWhy.Length > 0 ? welder.PrepaidWhy : "no welder aimed at the block")
                : !ReferenceEquals(welder.TargetBlock, block) ? "the welder targets another block"
                : welder.PrepaidWhy);
            return merged;
        }
        // Subtract components already handed to the block but not yet welded in.
        foreach (var p in pool)
        {
            int idx = merged.FindIndex(m => ReferenceEquals(m.Def, p.Item) || m.Def.Guid == p.Item.Guid);
            if (idx >= 0)
                merged[idx] = (merged[idx].Def, merged[idx].Amount - (int)Math.Floor((double)p.Amount));
        }
        merged.RemoveAll(m => m.Amount <= 0);
        note = pool.Count > 0 ? "prepaid parts from the welder subtracted" : "welder pool empty";
        return merged;
    }

    /// <summary>The items that take a block from its current (synced) progress to fully built.</summary>
    private static List<(ItemDefinition, int)> ItemsToFinish(CubeBlockComponent block)
    {
        var need = new List<(ItemDefinition, int)>();
        using (Buffer<ItemAmount> buffer = default)
        {
            BufferReference<ItemAmount> items = buffer;
            block.Definition.GetItemsForProgress(items, block.EffectiveBuildProgress, 1f);
            for (int i = 0; i < buffer.Count; i++)
                need.Add((buffer[i].Item, (int)Math.Ceiling((double)buffer[i].Amount)));
        }
        return need;
    }

    /// <summary>
    /// For the log: the block's build progress, the items it needs to finish (before subtracting its
    /// pool) and the items in its pool as the welder's HUD reports them. The pool is filled by a
    /// welder: each weld moves every component the welding player carries that the block still needs
    /// into it at once, so a block can hold all its parts while still looking unwelded.
    /// </summary>
    private static string DescribeBlockItems(CubeBlockComponent block, WelderView welder)
    {
        try
        {
            string needText = string.Join(", ", Merge(ItemsToFinish(block)).Select(n => $"{Name(n.Def)} x{n.Amount}"));
            string poolText = !ReferenceEquals(welder.TargetBlock, block) || welder.Prepaid == null
                ? $"unknown ({(welder.PrepaidWhy.Length > 0 ? welder.PrepaidWhy : "welder not aimed at it")})"
                : welder.Prepaid.Count == 0 ? "empty"
                : string.Join(", ", welder.Prepaid.Select(p => $"{Name(p.Item)} x{(double)p.Amount:0.##}"));
            return $"progress {block.BuildProgress:0.###} (effective {block.EffectiveBuildProgress:0.###}); to finish: {(needText.Length > 0 ? needText : "nothing")}; in block's pool: {poolText}";
        }
        catch (Exception ex)
        {
            return $"details failed: {ex.GetType().Name}";
        }
    }

    /// <summary>Combines duplicate items into one line each and drops empty ones.</summary>
    private static List<(ItemDefinition Def, int Amount)> Merge(IEnumerable<(ItemDefinition Def, int Amount)> items)
    {
        var list = new List<(ItemDefinition Def, int Amount)>();
        foreach (var (def, amount) in items)
        {
            if (def == null || amount <= 0)
                continue;
            int idx = list.FindIndex(m => ReferenceEquals(m.Def, def));
            if (idx >= 0)
                list[idx] = (def, list[idx].Amount + amount);
            else
                list.Add((def, amount));
        }
        return list;
    }

    /// <summary>
    /// Does what the character holds allow queueing (QueueTools in planner.json)?
    ///   "any": always; "welderOrEmptyHands": a welder or nothing; default "welder": a welder only.
    /// A welder is a tool that adds integrity (WelderView reads it from the game's welder HUD).
    /// </summary>
    private static bool ToolAllowsQueue(Target t)
    {
        string mode = PlannerConfig.Current.QueueTools;
        if (string.Equals(mode, "any", StringComparison.OrdinalIgnoreCase))
            return true;
        if (t.Welder.IsWelder)
            return true;
        return t.HandsEmpty && string.Equals(mode, "welderOrEmptyHands", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Nothing in the character's hands, as far as the client can tell (the tools component
    /// on the client character). False when it can't be told, so "empty hands" never opens up by mistake.</summary>
    private static bool HandsEmpty(Entity character)
    {
        try
        {
            var tools = Find<ToolsComponent>(character);
            return tools != null && tools.CurrentTool == null;
        }
        catch
        {
            return false;
        }
    }

    // ------------------------------------------------------------------ key presses

    /// <summary>Client thread: carries out one key press. Without a character (dead, respawning,
    /// loading) only the presses that need none (clear, remove-last) run; the rest are dropped.</summary>
    private static void RunRequest(RequestKind request, Session client, Entity? character, Target target)
    {
        var queue = Planner.Local;
        switch (request)
        {
            case RequestKind.Clear:
                int had = queue.Count;
                queue.Clear();
                queue.Notify("Build planner cleared");
                Log.Write($"Clear: {had} block(s) removed.");
                return;
            case RequestKind.RemoveLast:
                string? removed = queue.RemoveLast();
                queue.Notify(removed != null ? $"Removed {removed} from the queue" : "Build planner queue is empty");
                Log.Write($"Remove-last: {removed ?? "queue was empty"}.");
                return;
        }
        if (character == null)
        {
            Log.Write($"{request} dropped: your character wasn't found.");
            return;
        }
        switch (request)
        {
            case RequestKind.Queue:
                DoQueue(client, character, target, queue);
                break;
            case RequestKind.Unqueue:
                if (target.QueueKind == null)
                    Log.Write("Unqueue: not aiming at a block.");
                else
                {
                    string m = queue.RemoveOne(target.BlockKey, target.BlockName);
                    queue.Notify(m);
                    Log.Write($"Unqueue: {m}");
                }
                break;
            // Pull and produce use the game's terminal services; a game build without them fails when
            // the method is first called, so that is caught here instead of losing the whole tick.
            case RequestKind.Withdraw:
            case RequestKind.WithdrawKeep:
                try { StartPull(client, character, target, keepQueue: request == RequestKind.WithdrawKeep); }
                catch (Exception ex) when (ex is TypeLoadException or MissingMemberException)
                {
                    queue.Notify("Can't pull: not supported by this game version");
                    Log.Write($"Withdraw not supported here: {ex.GetType().Name}: {ex.Message}");
                }
                break;
            case RequestKind.Produce:
            case RequestKind.Produce10:
                try { StartProduce(client, character, target, request == RequestKind.Produce10 ? 10 : 1); }
                catch (Exception ex) when (ex is TypeLoadException or MissingMemberException)
                {
                    queue.Notify("Can't produce: not supported by this game version");
                    Log.Write($"Produce not supported here: {ex.GetType().Name}: {ex.Message}");
                }
                break;
        }
    }

    /// <summary>Queue key: add the aimed block and its missing items to the queue. Items you already
    /// carry that no queued block has claimed are credited to the queue right away (oldest block
    /// first), unless SubtractCarried is off in planner.json.</summary>
    private static void DoQueue(Session client, Entity character, Target target, PlannerQueue queue)
    {
        if (target.QueueKind == null)
        {
            queue.Notify("Nothing to queue there");
            return;
        }
        if (!ToolAllowsQueue(target))
        {
            queue.Notify("Hold a welder to queue blocks");
            return;
        }
        // Turn game definitions into plain data for the queue, and remember each definition by id
        // so a pull or production request can find it again.
        var needs = new List<ItemNeed>();
        foreach (var (def, amount) in target.Missing)
        {
            string id = def.Guid.ToString();
            ItemDefs[id] = def;
            needs.Add(new ItemNeed(id, Name(def), amount));
        }
        // Read after ItemDefs has the new block's items, so they are counted too.
        var carried = PlannerConfig.Current.SubtractCarried ? CarriedNow(client, character) : null;
        if (PlannerConfig.Current.SubtractCarried && carried == null)
            Log.Write("Queue: couldn't read what you carry; nothing credited from your inventory.");
        bool added = queue.TryAdd(new PlannerEntry(target.BlockKey, target.BlockName, needs), carried, out string msg);
        // A full queue looked like "the planner stopped working" in a test (2026-12-13). Say how to make room.
        if (!added && queue.Count >= PlannerConfig.Current.QueueLimit)
            msg += $" - withdraw at a conveyor port, or press {PluginKeys.Label("clearQueue", PlannerInput.ClearDefault)} to clear it";
        queue.Notify(msg);
        // The note says whether the welder's prepaid parts were subtracted or the amounts are an estimate.
        Log.Write($"Queue: {msg} [{string.Join(", ", needs.Select(n => $"{n.Name} x{n.Amount}"))}] ({target.MissingNote})");
    }

    // ------------------------------------------------------------------ carried counts

    /// <summary>Client thread: refreshes the HUD's "carried / needed" counts (skipped while the queue is empty).</summary>
    private static void PublishCarried(Session client, Entity character)
    {
        if (Planner.Local.Count == 0)
            return;
        var carried = CarriedNow(client, character);
        if (carried != null)
            Planner.Local.SetCarried(carried);
    }

    /// <summary>
    /// How many of each queued item the local player carries, by item id. Read from the game's own
    /// streamed copy of the local character's inventory (ILocalInventory, the one the inventory
    /// screen shows), which a guest receives too. Falls back to the client character's inventory
    /// components. Null when neither can be read.
    /// </summary>
    private static Dictionary<string, int>? CarriedNow(Session client, Entity character)
    {
        try
        {
            var fromModel = CarriedFromLocalInventory(client);
            if (fromModel != null)
                return fromModel;
        }
        catch (Exception ex) when (ex is MissingMemberException or TypeLoadException)
        {
            // Game build without ILocalInventory: use the fallback below.
        }
        var invs = All<InventoryComponent>(character);
        if (invs.Count == 0)
            return null;
        var map = new Dictionary<string, int>();
        foreach (var (id, def) in ItemDefs)
        {
            double sum = 0;
            foreach (var inv in invs)
                sum += (double)inv.CountItem(def);
            map[id] = (int)Math.Floor(sum);
        }
        return map;
    }

    /// <summary>ILocalInventory part of <see cref="CarriedNow"/>, never inlined (see LocalCharacterById).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Dictionary<string, int>? CarriedFromLocalInventory(Session client)
    {
        foreach (var sc in client.SessionComponents.Components)
        {
            if (sc is not Keen.Game2.Client.WorldObjects.Items.ILocalInventory local)
                continue;
            var container = local.CurrentInventory;
            if (container == null)
                return null;
            var map = new Dictionary<string, int>();
            foreach (var (id, def) in ItemDefs)
            {
                double sum = 0;
                foreach (var inv in container.Inventories)
                    sum += (double)inv.CountItem(def);
                map[id] = (int)Math.Floor(sum);
            }
            return map;
        }
        return null;
    }

    // ------------------------------------------------------------------ small helpers

    // entity.TryGet<T>() throws for component types without a default tag (InventoryComponent):
    // scan the components instead.
    /// <summary>
    /// Client thread: the entity the terminal requests attach to for a conveyor port, which is the
    /// port's whole grid (greensutil Grid.FromEntity: the block's own grid, found through the game's
    /// block-to-grid link, never by name or position). If the port isn't on a grid any more, the port
    /// itself is used and the reason is logged.
    /// </summary>
    private static Entity PortGridRoot(Entity port, string what)
    {
        var grid = GreensUtil.Grid.FromEntity(port, out var why);
        if (grid != null)
            return grid.Entity;
        Log.Write($"{what}: the port's grid wasn't found ({why}); using the port block itself.");
        return port;
    }

    private static T? Find<T>(Entity e) where T : class
    {
        foreach (var c in e.Components)
            if (c is T t)
                return t;
        return null;
    }

    /// <summary>Every component of type T (or a subclass) on an entity; a character can have several inventories.</summary>
    private static List<T> All<T>(Entity e) where T : class
    {
        var list = new List<T>();
        foreach (var c in e.Components)
            if (c is T t)
                list.Add(t);
        return list;
    }

    /// <summary>A block type's display name, with fallbacks if the localised name is missing.</summary>
    private static string Name(CubeBlockDefinition def)
    {
        try
        {
            string s = def.LocalizableBlockTypeDisplayName.ToString();
            if (!string.IsNullOrWhiteSpace(s))
                return s;
        }
        catch { }
        try { return def.UIData.Name.ToString(); } catch { return "Block"; }
    }

    /// <summary>An item's display name; falls back to the first 8 characters of its GUID.</summary>
    private static string Name(ItemDefinition def)
    {
        try
        {
            string s = def.DisplayName.ToString();
            if (!string.IsNullOrWhiteSpace(s))
                return s;
        }
        catch { }
        return def.Guid.ToString()[..8];
    }

    /// <summary>World unloaded: forget everything tied to it. The queue is in memory only, so it is
    /// simply emptied (nothing is saved).</summary>
    public static void Reset()
    {
        if (_wasInWorld)
        {
            _wasInWorld = false;
            Planner.Local.Reset();
            ItemDefs.Clear();
            Log.Write("Left the world: queue cleared (the queue isn't saved).");
        }
        _lastCharacter = null;
        Aim = AimState.None;
        UiOpen = false;
        PlannerHud.InWorld = false;
        PlannerHud.GameMenuOpen = false;
        PlannerHud.PauseReason = "";
        PlannerHud.Hidden = false;   // a panel hidden with the HUD key comes back in the next world
        PauseReason = "";
        _readyAnnounced = false;
        _lookupFailures = 0;
        _lookupStatusShown = false;
        _nextLookupTick = 0;
        ResetTransfers();
        while (Requests.TryDequeue(out _)) { }
    }
}
