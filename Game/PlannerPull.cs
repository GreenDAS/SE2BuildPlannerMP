// Withdraw key at a conveyor port (middle mouse; Ctrl = keep the queue): pulls the queue's
// components from inventories connected to the port into the local character's inventory.
//
// Client-side (2026-12-15): this uses the game's terminal inventory request, ITerminalInventory,
// exactly as the inventory screen does when the player drags items:
//   1. Attach the character and the port's grid: the server answers with streamed copies
//      (models) of their inventories. The server also marks, for each block inventory, whether it
//      is connected over conveyors to the port being used (InventoryModel.IsConnected).
//   2. TransferAsync(item, characterInventory, interaction, amount) for each needed item. The
//      server checks it the same way as a terminal drag: the player is valid, the item isn't locked,
//      the target accepts it, and both inventories are connected through the port's conveyor node.
//   3. Detach everything.
// The "interaction" names the character and the port block plus the port's conveyor node, just as
// the game's terminal does when it is opened at that port. TransferAllAsync is not used: it exists
// only in the playtest build.
using System.Reflection;
using System.Runtime.CompilerServices;
using Keen.Game2.Simulation.StreamedUI.Terminal;
using Keen.Game2.Simulation.StreamedUI.Terminal.Inventories;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeGrids.ResourceDistribution.Conveyors;
using Keen.Game2.Simulation.WorldObjects.Items;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using Keen.VRage.Library.Mathematics;
using SE2Core;

namespace SE2BuildPlannerMP.Game;

internal static partial class PlannerGame
{
    // InventoryItemModel.Locked (the item's "locked" flag) exists only in the multiplayer playtest
    // (4.2); retail 4.1 doesn't have it, and naming it directly stops the plugin building against
    // retail. So it is read by name once, here: on a build without it, no item counts as locked.
    // Made on first use, not in a static initializer: an error there would break all of PlannerGame.
    private static Func<InventoryItemModel, bool>? _lockedReader;

    /// <summary>True when the game marks this inventory item as locked (never on builds without the flag).</summary>
    private static bool IsLocked(InventoryItemModel item)
    {
        try
        {
            _lockedReader ??= MakeLockedReader();
            return _lockedReader(item);
        }
        catch { return false; }
    }

    private static Func<InventoryItemModel, bool> MakeLockedReader()
    {
        try
        {
            return MakeLockedReaderCore();
        }
        catch (Exception ex)
        {
            Log.Write($"Pull: the item Locked flag couldn't be read ({ex.GetType().Name}); items are treated as unlocked.");
            return _ => false;
        }
    }

    private static Func<InventoryItemModel, bool> MakeLockedReaderCore()
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        var type = typeof(InventoryItemModel);
        if (type.GetProperty("Locked", flags) is { } prop && prop.PropertyType == typeof(bool) && prop.GetMethod != null)
            return item => (bool)prop.GetValue(item)!;
        if (type.GetField("Locked", flags) is { } field && field.FieldType == typeof(bool))
            return item => (bool)field.GetValue(item)!;
        Log.Write("Pull: this game build has no item Locked flag (retail 4.1); items are treated as unlocked.");
        return _ => false;
    }

    /// <summary>Client thread: checks the press, then starts the pull (see the file header).</summary>
    private static void StartPull(Session client, Entity character, Target target, bool keepQueue)
    {
        var queue = Planner.Local;
        if (target.Port == null)
        {
            queue.Notify("Not at a conveyor port");
            return;
        }
        // Plain withdraw fetches what the queued blocks still need; Ctrl+withdraw a full set of every
        // queued block (GreenDAS), whatever was already credited.
        var needs = keepQueue ? queue.TotalFullSet() : queue.TotalRemaining();
        if (needs.Count == 0)
        {
            queue.Notify("Build planner queue is empty");
            return;
        }
        var inventory = TerminalService<ITerminalInventory>(client);
        if (inventory == null)
        {
            queue.Notify("Can't pull: this game version has no inventory request");
            return;
        }
        // The terminal attaches the port's whole grid; inventories docked to it come with it.
        Entity root = PortGridRoot(target.Port, "Pull");
        Entity port = target.Port;
        var dummy = target.PortDummy;
        RunTransfer("Pull", gen => PullAsync(inventory, character, port, dummy, root, needs, keepQueue, gen));
    }

    /// <summary>
    /// The pull itself (async: each await is one answer from the server). For each needed item:
    /// take it from connected inventories into the character's inventories until there is enough.
    /// Once the character is full, stop pulling but keep counting what is missing. Then credit what
    /// was pulled to the queued blocks, oldest first, and drop the ones that have everything (unless
    /// <paramref name="keepQueue"/>).
    /// </summary>
    private static async Task PullAsync(ITerminalInventory inv, Entity character, Entity port,
        Keen.VRage.Core.Model.ModelDummy? dummy, Entity root, List<ItemNeed> needs, bool keepQueue, int gen)
    {
        var queue = Planner.Local;
        var info = PortInteraction(character, port, dummy);

        InventoryListModelStreamed? charList = null, gridList = null;
        InventoryContainerModel? charBox = null;
        var boxes = new List<InventoryContainerModel>();
        int pulled = 0;
        var missing = new List<string>();
        var problems = new Dictionary<string, int>();   // transfer refusals by reason, for the log
        bool anyFull = false;   // some item stopped because the character had no room
        var carriedAfter = new Dictionary<string, int>();
        var pulledById = new Dictionary<string, int>();   // what this pull moved, per item GUID
        var carriedBefore = new Dictionary<string, int>();   // what the character held before, per item GUID
        try
        {
            // 1a. The character's own inventories: attach the character, then its container.
            charList = await inv.Attach(character, false, info);
            charBox = await inv.Attach(charList.MainEntity, info);
            // 1b. Every inventory block of the port's grid. All attach requests are sent at once and
            //     awaited afterwards, so a big grid costs about one round trip, not one per block.
            gridList = await inv.Attach(root, false, info);
            var pending = Snapshot(gridList.Entities).Select(id => (Id: id, Answer: inv.Attach(id, info))).ToList();
            int failedAttach = 0;
            foreach (var (id, answer) in pending)
            {
                try { boxes.Add(await answer); }
                catch (Exception ex)
                {
                    failedAttach++;
                    Log.Write($"Pull: inventory {id} couldn't be opened: {ex.GetType().Name}: {ex.Message}");
                }
            }
            if (!StillCurrent(gen))
                return;   // the world closed meanwhile

            // Where items come from: inventories the server says are connected to this port.
            // Where they go: the character's inventories.
            var sources = boxes.SelectMany(b => Snapshot(b.Inventories)).Where(m => m.IsConnected).ToList();
            var targets = Snapshot(charBox.Inventories);
            Log.Write($"Pull: {boxes.Count} block(s) opened ({failedAttach} failed), {sources.Count} connected inventor{(sources.Count == 1 ? "y" : "ies")}, {targets.Count} character inventor{(targets.Count == 1 ? "y" : "ies")}.");
            if (targets.Count == 0)
            {
                queue.Notify("No character inventory found");
                return;
            }

            foreach (var need in needs)
            {
                if (!ItemDefs.TryGetValue(need.Id, out var def))
                    continue;
                int carried = Count(targets, def);
                carriedBefore[need.Id] = carried;
                int want = need.Amount;
                // need.Amount is what the queued blocks still need. Items you carry that no block has
                // claimed yet count towards it; claimed ones are already taken off need.Amount.
                // Ctrl+withdraw pulls a full set every time, whatever is already carried.
                if (PlannerConfig.Current.SubtractCarried && !keepQueue)
                    want -= Math.Max(0, carried - queue.Claimed(need.Id));
                int remaining = Math.Max(0, want);

                // Per item: one item not fitting doesn't stop the others (a partial stack may still take more).
                bool itemFull = false;
                if (remaining > 0)
                {
                    foreach (var source in sources)
                    {
                        // A copy of the list: the server's updates change it while we work.
                        foreach (var item in Snapshot(source.Items))
                        {
                            if (remaining <= 0 || itemFull)
                                break;
                            if (IsLocked(item) || !SameItem(item.Definition, def))
                                continue;
                            // What we still believe is in this stack (the model updates a little later).
                            int left = (int)Math.Floor((double)item.Amount);
                            int destsFull = 0;   // character inventories that said "full" / "doesn't fit"
                            foreach (var dest in targets)
                            {
                                int amount = Math.Min(remaining, left);
                                if (amount <= 0)
                                    break;
                                FixedPoint ask = amount;
                                var answer = await inv.TransferAsync(item, dest, info, ask);
                                int moved = (int)Math.Floor((double)answer.Amount);
                                remaining -= moved;
                                left -= moved;
                                pulled += moved;
                                pulledById[need.Id] = pulledById.GetValueOrDefault(need.Id) + moved;
                                carried += moved;
                                string reason = answer.Reason.ToString();
                                if (reason == "Success")
                                    continue;
                                problems[reason] = problems.GetValueOrDefault(reason) + 1;
                                // Full / doesn't fit: try the character's next inventory; anything
                                // else (no connection, filter, locked) won't change for this stack.
                                if (reason is not ("ErrorFull" or "ErrorFit"))
                                    break;
                                destsFull++;
                            }
                            // Every character inventory refused for lack of room while the stack
                            // still had some: the character is full, stop pulling (keep counting).
                            if (left > 0 && remaining > 0 && destsFull == targets.Count)
                                itemFull = anyFull = true;
                        }
                        if (remaining <= 0 || itemFull)
                            break;
                    }
                }
                carriedAfter[need.Id] = carried;
                if (remaining > 0)
                    missing.Add($"{need.Name} x{remaining}");
            }
        }
        finally
        {
            // 3. Stop the server streaming these copies to us (fire and forget, as the terminal does).
            try
            {
                if (gridList != null)
                {
                    foreach (var box in boxes)
                        inv.Detach(box, gridList);
                    inv.Detach(gridList);
                }
                if (charList != null)
                {
                    if (charBox != null)
                        inv.Detach(charBox, charList);
                    inv.Detach(charList);
                }
            }
            catch (Exception ex)
            {
                Log.Write($"Pull: detaching the inventory copies failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
        if (!StillCurrent(gen))
            return;

        // Credit what was pulled to the queued blocks, oldest first; blocks that now have everything
        // leave the queue. With SubtractCarried on, unclaimed items you already carried count too.
        // Ctrl+withdraw keeps the queue as it is.
        int removed = keepQueue ? 0
            : queue.CreditPull(carriedBefore, pulledById, includeUnclaimed: PlannerConfig.Current.SubtractCarried);
        queue.SetCarried(carriedAfter);

        // Message such as "Pulled 42 items, 2 block(s) done. Missing: Computer x8".
        string msg = $"Pulled {pulled} items";
        if (removed > 0)
            msg += $", {removed} block(s) done";
        if (anyFull)
            msg += " - inventory full";
        if (missing.Count > 0)
            msg += ". Missing: " + string.Join(", ", missing.Take(5)) + (missing.Count > 5 ? ", ..." : "");
        queue.Notify(msg);
        Log.Write($"Withdraw (keep={keepQueue}): {msg}" +
                  (problems.Count > 0 ? $" [refused: {string.Join(", ", problems.Select(p => $"{p.Key} x{p.Value}"))}]" : ""));
    }

    /// <summary>
    /// The interaction the server checks a transfer against: who is pulling (the character), at which
    /// block (the port), and the port's conveyor node. Built the way the game's terminal builds it
    /// when opened at a port (TerminalControllerSessionComponent.OpenTerminalInternal). A block with
    /// an inventory but no port dummy uses its first conveyor node (subgraph 0), the node a conveyor
    /// block normally has.
    /// </summary>
    private static InteractionInfo PortInteraction(Entity character, Entity port, Keen.VRage.Core.Model.ModelDummy? dummy)
    {
        int? subgraph = 0;
        if (dummy != null)
        {
            try
            {
                subgraph = SubgraphFromDummy(dummy, port) ?? 0;
            }
            catch (Exception ex) when (ex is MissingMemberException or TypeLoadException)
            {
                Log.Write($"Pull: this game build can't read the port's conveyor node ({ex.GetType().Name}); using node 0.");
            }
        }
        return new InteractionInfo
        {
            InteractedEntity = port,
            InteractorEntity = character,
            ConveyorSubgraphId = subgraph,
        };
    }

    /// <summary>The port dummy's conveyor node, never inlined so a game build without this call fails
    /// only here (caught in <see cref="PortInteraction"/>).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int? SubgraphFromDummy(Keen.VRage.Core.Model.ModelDummy dummy, Entity port) =>
        ConveyorElementTranslator.TryGetSubgraphNodeIdFromDummy(dummy, port, out int id) ? id : null;

    /// <summary>
    /// A copy of one of the game's streamed lists. The server's updates arrive on the game's own
    /// schedule and can change a list while we copy it ("collection was modified"); then the copy
    /// is simply tried again (a few times) instead of failing the whole pull (review, 2026-12-15).
    /// </summary>
    private static List<T> Snapshot<T>(IEnumerable<T> list)
    {
        for (int attempt = 1; ; attempt++)
        {
            try { return list.ToList(); }
            catch (InvalidOperationException) when (attempt < 5) { Thread.Yield(); }
        }
    }

    /// <summary>How many whole items of this type the given inventory copies hold.</summary>
    private static int Count(IEnumerable<InventoryModel> invs, ItemDefinition def)
    {
        double sum = 0;
        foreach (var inv in invs)
            sum += (double)inv.CountItem(def);
        return (int)Math.Floor(sum);
    }

    /// <summary>Same item type (the definitions are shared objects; the GUID check is a safety net).</summary>
    private static bool SameItem(ItemDefinition? a, ItemDefinition b) =>
        a != null && (ReferenceEquals(a, b) || a.Guid == b.Guid);
}
