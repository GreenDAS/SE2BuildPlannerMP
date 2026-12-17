// Shift + withdraw key at a conveyor port (SE1's Shift+withdraw; Shift+Ctrl = 10 sets): puts the
// queued components into production in the production blocks of the port's grid. The planner
// queue is left as it is.
//
// Client-side (2026-12-15): this uses the game's terminal production request, ITerminalProduction,
// exactly as the production screen does:
//   1. Attach(grid, port, null): the server answers with a streamed copy of the production screen,
//      including the list of production blocks on the grid (assemblers of every type, refineries...).
//   2. For each block: SelectEntityAsync(model, block) - the copy then shows that block's recipes.
//   3. TryEnqueueAsync(model, recipe, times) on the selected block. The server checks the player,
//      that the recipe belongs to the selected block, and that its queue isn't full.
//   4. Detach.
// Only the shortfall is produced: what the player already carries is taken off first (GreenDAS's
// bug report, 2026-12-15). SubtractCarried = false in planner.json produces the full amount.
// SpreadProduction (default on) splits each item evenly over every block that can make it.
using Keen.Game2.Simulation.StreamedUI.Terminal.Production;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.Production.ItemConverters;
using Keen.Game2.Simulation.WorldObjects.Items;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using Keen.VRage.Multiplayer.SecureIds;
using SE2Core;

namespace SE2BuildPlannerMP.Game;

internal static partial class PlannerGame
{
    /// <summary>One production block as the production screen lists it: its id (the server's), its
    /// name and its definition (recipes, queue size), learned by selecting it once.</summary>
    private sealed record Maker(EntityId Id, string Name, ItemConverterDefinition Def);

    /// <summary>Client thread: checks the press, counts what is carried, then starts the run.</summary>
    private static void StartProduce(Session client, Entity character, Target target, int sets)
    {
        var queue = Planner.Local;
        if (target.Port == null)
        {
            queue.Notify("Not at a conveyor port");
            return;
        }
        var needs = queue.TotalRemaining();   // what the queued blocks still need
        if (needs.Count == 0)
        {
            queue.Notify("Build planner queue is empty");
            return;
        }
        var production = TerminalService<ITerminalProduction>(client);
        if (production == null)
        {
            queue.Notify("Can't produce: this game version has no production request");
            return;
        }
        // What the player carries now, by item id (taken off the amounts below).
        // Only items no queued block has claimed yet; claimed ones are already off TotalRemaining.
        var carried = PlannerConfig.Current.SubtractCarried ? CarriedNow(client, character) : null;
        if (carried != null)
            carried = queue.Unclaimed(carried);
        if (PlannerConfig.Current.SubtractCarried && carried == null)
            Log.Write("Produce: couldn't read what you carry; producing the full amounts.");
        // The production screen is attached to the grid, with the port as the block being used.
        Entity root = PortGridRoot(target.Port, "Produce");
        Entity port = target.Port;
        RunTransfer("Production", gen => ProduceAsync(production, root, port, needs, sets, carried, gen));
    }

    /// <summary>The production run itself (async: each await is one answer from the server).</summary>
    private static async Task ProduceAsync(ITerminalProduction prod, Entity root, Entity port, List<ItemNeed> needs,
        int sets, Dictionary<string, int>? carried, int gen)
    {
        var queue = Planner.Local;
        var model = await prod.Attach(root, port, null);
        try
        {
            if (!StillCurrent(gen))
                return;
            // The port block first when it is a producer (the server preselects it), then the rest.
            var preselected = model.CurrentEntity;
            // OrderByDescending is stable: the rest keep the production screen's order.
            var listed = model.Entities.Select(e => (Id: e.EntityId, Name: Text(e.DisplayName)))
                .OrderByDescending(x => x.Id.Equals(preselected)).ToList();
            if (listed.Count == 0)
            {
                queue.Notify("No assembler on this grid");
                Log.Write("Produce: the production screen lists no production block on the port's grid.");
                return;
            }

            // Learn each block's recipes by selecting it once (the copy then holds its definition).
            var makers = new List<Maker>();
            EntityId? selected = null;
            foreach (var (id, name) in listed)
            {
                model = await prod.SelectEntityAsync(model, id).Task;
                selected = id;
                if (model.Definition != null)
                    makers.Add(new Maker(id, name, model.Definition));
                else
                    Log.Write($"Produce: '{name}' has no production definition; skipped.");
            }
            if (!StillCurrent(gen))
                return;

            // Selecting a block, then enqueueing on it: one recipe request as the production screen sends it.
            async Task<bool> Enqueue(Maker m, ItemRecipeDefinition recipe, int times)
            {
                try
                {
                    if (!selected.HasValue || !selected.Value.Equals(m.Id))
                    {
                        model = await prod.SelectEntityAsync(model, m.Id).Task;
                        selected = m.Id;
                    }
                    return await prod.TryEnqueueAsync(model, recipe, times).Task;
                }
                catch (Exception ex)
                {
                    // One refused block must not end the whole run: treat it as "queue full".
                    Log.Write($"Produce: '{m.Name}' refused a recipe ({times} run(s)): {ex.GetType().Name}: {ex.Message}");
                    selected = null;   // selection state unknown now: select again next time
                    return false;
                }
            }

            // For each needed item: either spread it over every block that can make it (default), or
            // give it all to the first block that has a recipe and room in its queue.
            var queued = new List<string>();
            var cannot = new List<string>();
            var covered = new List<string>();   // items the player already carries enough of
            string? where = null;
            bool spread = PlannerConfig.Current.SpreadProduction;
            var usedBlocks = new HashSet<EntityId>();
            foreach (var need in needs)
            {
                if (!ItemDefs.TryGetValue(need.Id, out var def))
                    continue;
                // Needed for all the sets, minus what the player already carries (once, not per set).
                // Example: 2 blocks need 10 Steel Plate, you carry 6 -> 4 are made (10 sets: 100 - 6 = 94).
                int amount = need.Amount * sets;
                if (carried != null && carried.TryGetValue(need.Id, out int have))
                    amount -= have;
                if (amount <= 0)
                {
                    covered.Add(need.Name);
                    continue;
                }
                if (spread)
                {
                    int placed = await SpreadAsync(makers, def, amount, usedBlocks, Enqueue);
                    if (placed > 0)
                        queued.Add($"{placed} {need.Name}");
                    if (placed < amount)
                        cannot.Add(placed > 0 ? $"{need.Name} (queues full, {amount - placed} left)" : need.Name);
                    continue;
                }
                bool done = false;
                foreach (var m in makers)
                {
                    var recipe = FindRecipe(m.Def, def, out double perRun);
                    if (recipe == null)
                        continue;   // this block can't make the item
                    // A recipe run may make several items: run it enough times to cover the amount.
                    int times = Math.Max(1, (int)Math.Ceiling(amount / perRun));
                    if (!await Enqueue(m, recipe, times))
                        continue;   // that block's queue is full (or the server refused): try the next one
                    queued.Add($"{amount} {need.Name}");
                    where ??= m.Name;
                    done = true;
                    break;
                }
                if (!done)
                    cannot.Add(need.Name);
            }
            if (!StillCurrent(gen))
                return;

            if (spread && usedBlocks.Count > 0)
                where = usedBlocks.Count == 1 ? makers.First(m => usedBlocks.Contains(m.Id)).Name : $"{usedBlocks.Count} production blocks";
            string msg = queued.Count > 0
                ? $"Queued in {where ?? "assembler"}{(sets > 1 ? $" (x{sets})" : "")}: " + string.Join(", ", queued.Take(6)) + (queued.Count > 6 ? ", ..." : "")
                : covered.Count > 0 && cannot.Count == 0 ? "You already carry everything the queue needs"
                : "Nothing could be queued for production";
            if (cannot.Count > 0)
                msg += ". No assembler here makes: " + string.Join(", ", cannot.Take(5)) + (cannot.Count > 5 ? ", ..." : "");
            queue.Notify(msg);
            Log.Write($"Produce (sets={sets}, {makers.Count} producer(s)): {msg}");
        }
        finally
        {
            try { prod.Detach(model); }
            catch (Exception ex) { Log.Write($"Produce: detaching the production copy failed: {ex.GetType().Name}: {ex.Message}"); }
        }
    }

    /// <summary>
    /// Splits <paramref name="amount"/> of one item evenly across every production block that has a
    /// recipe for it (whatever the block type). Each block gets amount/n (the remainder goes one each
    /// to the first blocks), rounded up to whole recipe runs. A block whose queue is full is skipped
    /// and its share is handed to the blocks that accepted theirs. Returns how many items were queued.
    /// </summary>
    private static async Task<int> SpreadAsync(List<Maker> all, ItemDefinition def, int amount, HashSet<EntityId> used,
        Func<Maker, ItemRecipeDefinition, int, Task<bool>> enqueue)
    {
        // The blocks that can make this item, with their recipe and how many one run makes.
        var makers = new List<(Maker M, ItemRecipeDefinition Recipe, double PerRun)>();
        foreach (var m in all)
        {
            var recipe = FindRecipe(m.Def, def, out double perRun);
            if (recipe != null)
                makers.Add((m, recipe, perRun));
        }
        int placed = 0;
        int left = amount;
        // Pass 1 splits across all makers; later passes re-split what full queues refused among the
        // makers that still accept. Stops when everything is placed or nobody accepts any more.
        while (left > 0 && makers.Count > 0)
        {
            // Example: 10 items over 3 blocks -> shares 4, 3, 3.
            int n = makers.Count, share = left / n, extra = left % n;
            var accepted = new List<(Maker, ItemRecipeDefinition, double)>();
            int placedThisPass = 0;
            for (int i = 0; i < n; i++)
            {
                int want = share + (i < extra ? 1 : 0);
                if (want <= 0)
                {
                    accepted.Add(makers[i]);
                    continue;
                }
                var (m, recipe, perRun) = makers[i];
                int times = Math.Max(1, (int)Math.Ceiling(want / perRun));
                if (!await enqueue(m, recipe, times))
                    continue;   // queue full: drop this maker, its share is re-split next pass
                int made = (int)Math.Min(int.MaxValue, Math.Round(times * perRun));
                placedThisPass += Math.Min(made, left - placedThisPass);
                used.Add(m.Id);
                accepted.Add(makers[i]);
            }
            placed += placedThisPass;
            left = amount - placed;
            if (accepted.Count == makers.Count && placedThisPass == 0)
                break;   // nothing changed this pass: stop rather than loop forever
            if (accepted.Count == makers.Count)
                continue; // nobody refused: loop ends because left <= 0 (rounding up covers it)
            makers = accepted;
        }
        Log.Write($"Spread {Name(def)}: {placed}/{amount} over {used.Count} block(s) total so far.");
        return Math.Min(placed, amount);
    }

    /// <summary>The first recipe of this production block type that outputs <paramref name="item"/>,
    /// and how many of it one run makes (<paramref name="perRun"/>). Null if it can't make it.</summary>
    private static ItemRecipeDefinition? FindRecipe(ItemConverterDefinition def, ItemDefinition item, out double perRun)
    {
        perRun = 1;
        foreach (var list in def.RecipeDefinitions.Values)
            foreach (var recipes in list)
                foreach (var recipe in recipes.Recipes)
                    foreach (var output in recipe.Outputs)
                        if (SameItem(output.Item, item))
                        {
                            perRun = Math.Max(1e-6, (double)output.Amount);
                            return recipe;
                        }
        return null;
    }

    /// <summary>A game text (block name in the production list) as plain text, "" if it can't be read.</summary>
    private static string Text(object? localizable)
    {
        try { return localizable?.ToString() ?? ""; }
        catch { return ""; }
    }
}
