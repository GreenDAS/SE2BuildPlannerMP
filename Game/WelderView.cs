// What the welder in the local player's hands sees, read from the game's OWN welder HUD.
//
// Why read the HUD instead of the block: on a multiplayer guest the block's "prepaid" pool (parts a
// welder already put into the block but hasn't welded in yet) is kept on the server only
// (CubeBlockComponent._prepaidItems is not synced). The game shows it to a guest anyway: when a
// welder is equipped, the client-side IntegrityToolUIComponent asks the server for a streamed copy
// of the pool (IntegrityToolComponent.TryAttachPrepaidPool) and keeps the answer in its private
// field _prepaidPoolTask. We read that same answer.
//
// We deliberately do NOT call TryAttachPrepaidPool ourselves: the server keeps only ONE pool
// subscription per welder (AttachPrepaidPool detaches the previous one first), so a second call
// from this plugin would steal it from the game's own HUD.
//
// Everything here is found by name with reflection, so a game build that renames or lacks one of
// these private fields (retail 4.1 vs playtest 4.2) only loses that piece: the planner then falls
// back to an estimate and says so in the log. Never throws.
using System.Reflection;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.Items;
using Keen.Game2.Simulation.WorldObjects.Tools;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using SE2Core;

namespace SE2BuildPlannerMP.Game;

/// <summary>
/// A snapshot of the local welder, taken on the client thread. Build it with
/// <see cref="WelderView.Read"/>; it holds no game objects beyond the aimed block and definitions.
/// </summary>
internal sealed class WelderView
{
    /// <summary>A tool is in hand and it adds integrity (a welder, not a grinder).</summary>
    public bool IsWelder;
    /// <summary>The welder works on an area (no single target block; its pool covers the area).</summary>
    public bool AreaMode;
    /// <summary>The block type the welder's HUD shows (also set for a projected/hologram block).</summary>
    public CubeBlockDefinition? TargetDef;
    /// <summary>The real block the welder targets; null for a projected block or no target.</summary>
    public CubeBlockComponent? TargetBlock;
    /// <summary>The server's prepaid pool for the welder's target, when the game has received it.
    /// Null = not available (not received yet, area mode, or a game build without it).</summary>
    public List<ItemAmount>? Prepaid;
    /// <summary>Why <see cref="Prepaid"/> is null, for the log ("" when it is set).</summary>
    public string PrepaidWhy = "";

    /// <summary>Nothing in hand / no welder found.</summary>
    public static readonly WelderView None = new();

    // ------------------------------------------------------------------ reflection, bound once

    private static bool _bound;
    private static Type? _uiType;                 // Keen.Game2.Client.WorldObjects.Tools.IntegrityToolUIComponent
    private static FieldInfo? _fToolDef;          // IntegrityToolDefinition _integrityTool (the server's definition)
    private static FieldInfo? _fUiData;           // UIData? _currentUIData (what the HUD shows now)
    private static FieldInfo? _fPoolTask;         // Task<IntegrityToolPrepaidPoolModelStreamed?> _prepaidPoolTask
    private static FieldInfo? _fArea;             // AreaIntegrityToolEntityDetectorComponent? _areaDetector
    private static MethodInfo? _getEntitiesOfType; // Session.GetEntitiesOfType<T>() closed over _uiType
    private static bool _loggedBindProblems;

    /// <summary>Looks up the private members once. Missing ones are logged once and skipped.</summary>
    private static void Bind()
    {
        if (_bound)
            return;
        _bound = true;
        const BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        var problems = new List<string>();
        try
        {
            // The client welder HUD lives in Game2.Client, the same assembly as InteractorEntityComponent.
            _uiType = typeof(Keen.Game2.Client.GameSystems.Interaction.InteractorEntityComponent).Assembly
                .GetType("Keen.Game2.Client.WorldObjects.Tools.IntegrityToolUIComponent");
            if (_uiType == null)
                problems.Add("IntegrityToolUIComponent type");
            else
            {
                _fToolDef = _uiType.GetField("_integrityTool", F);
                _fUiData = _uiType.GetField("_currentUIData", F);
                _fPoolTask = _uiType.GetField("_prepaidPoolTask", F);
                _fArea = _uiType.GetField("_areaDetector", F);
                if (_fToolDef == null) problems.Add("_integrityTool");
                if (_fUiData == null) problems.Add("_currentUIData");
                if (_fPoolTask == null) problems.Add("_prepaidPoolTask");
                // Session.GetEntitiesOfType<T>() for the HUD component type, to find the welder
                // without depending on how the client world links a tool to its holder.
                var m = typeof(Session).GetMethods(BindingFlags.Instance | BindingFlags.Public)
                    .FirstOrDefault(x => x.Name == "GetEntitiesOfType" && x.IsGenericMethodDefinition && x.GetParameters().Length == 0);
                _getEntitiesOfType = m?.MakeGenericMethod(_uiType);
                if (_getEntitiesOfType == null) problems.Add("Session.GetEntitiesOfType<T>");
            }
        }
        catch (Exception ex)
        {
            problems.Add($"bind failed: {ex.GetType().Name}: {ex.Message}");
        }
        if (problems.Count > 0 && !_loggedBindProblems)
        {
            _loggedBindProblems = true;
            Log.Write("Welder HUD reader: missing " + string.Join(", ", problems) +
                      ". Prepaid parts can't be read from the welder's HUD; queued amounts are estimated from build progress.");
        }
    }

    /// <summary>
    /// Client thread: reads the local welder. <paramref name="character"/> is the local character
    /// (found by player id through greensutil's Player, see PlannerGame.LocalCharacterById); the HUD component found must belong to a
    /// tool held by that character, or (when the holder can't be checked) be the only one in the
    /// client world, which is normal: the client only builds welder HUDs for its own player.
    /// </summary>
    public static WelderView Read(Session client, Entity character)
    {
        Bind();
        object? ui = FindHud(client, character);
        if (ui == null)
            return None;

        var v = new WelderView();
        try
        {
            // Welder or grinder? The HUD keeps the server's tool definition: IntegrityChange > 0 adds integrity.
            if (_fToolDef?.GetValue(ui) is IntegrityToolDefinition def)
                v.IsWelder = def.IntegrityChange > 0f;
            v.AreaMode = _fArea?.GetValue(ui) != null;

            // UIData is a private record struct; a null Nullable<UIData> boxes to null.
            object? data = _fUiData?.GetValue(ui);
            if (data != null)
            {
                var t = data.GetType();
                v.TargetDef = t.GetField("CurrentBlockDef")?.GetValue(data) as CubeBlockDefinition;
                v.TargetBlock = t.GetField("CurrentBlock")?.GetValue(data) as CubeBlockComponent;
            }

            // The prepaid pool, only for a single target: in area mode the pool sums every block in
            // the area, so it can't be subtracted from one block.
            if (v.AreaMode)
                v.PrepaidWhy = "the welder is in area mode (its pool covers several blocks)";
            else
                v.Prepaid = ReadPool(ui, out v.PrepaidWhy);
        }
        catch (Exception ex)
        {
            v.PrepaidWhy = $"welder HUD read failed ({ex.GetType().Name})";
        }
        return v;
    }

    /// <summary>The welder HUD component of the local player's held tool, or null.</summary>
    private static object? FindHud(Session client, Entity character)
    {
        if (_uiType == null || _getEntitiesOfType == null)
            return null;
        object? only = null;
        int count = 0;
        try
        {
            if (_getEntitiesOfType.Invoke(client, null) is not System.Collections.IEnumerable entities)
                return null;
            foreach (var o in entities)
            {
                if (o is not Entity e)
                    continue;
                foreach (var c in e.Components)
                {
                    if (!_uiType.IsInstanceOfType(c))
                        continue;
                    count++;
                    only = c;
                    // Prefer a tool whose top-level parent is our character (tools are attached to the holder).
                    try
                    {
                        if (ReferenceEquals(e.GetTopLevelParent(), character) || ReferenceEquals(e, character))
                            return c;
                    }
                    catch { }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Write($"Welder HUD search failed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
        // Holder couldn't be confirmed: use it only when it's the single welder HUD in our world.
        return count == 1 ? only : null;
    }

    /// <summary>
    /// The finished result of the HUD's pool request (_prepaidPoolTask), copied into a plain list.
    /// The game's Task type is its own struct, so its members are read by name.
    /// </summary>
    private static List<ItemAmount>? ReadPool(object ui, out string why)
    {
        if (_fPoolTask == null)
        {
            why = "this game build's welder HUD has no prepaid pool";
            return null;
        }
        object? task = _fPoolTask.GetValue(ui);
        if (task == null)
        {
            why = "the welder HUD hasn't asked the server for the pool yet";
            return null;
        }
        var tt = task.GetType();
        if (tt.GetProperty("IsCompleted")?.GetValue(task) is not true)
        {
            why = "the server hasn't sent the pool yet";
            return null;
        }
        object? model = null;
        try
        {
            // Prefer .Result; otherwise GetAwaiter().GetResult() (safe: the task is complete).
            var resultProp = tt.GetProperty("Result");
            if (resultProp != null)
                model = resultProp.GetValue(task);
            else
            {
                object? awaiter = tt.GetMethod("GetAwaiter", Type.EmptyTypes)?.Invoke(task, null);
                model = awaiter?.GetType().GetMethod("GetResult", Type.EmptyTypes)?.Invoke(awaiter, null);
            }
        }
        catch (Exception ex)
        {
            why = $"the pool request failed ({(ex.InnerException ?? ex).GetType().Name})";
            return null;
        }
        if (model is not IntegrityToolPrepaidPoolModelStreamed pool)
        {
            why = "the server answered without a pool (welder not ready)";
            return null;
        }
        why = "";
        var list = new List<ItemAmount>();
        foreach (var item in pool.PrepaidItems)
            list.Add(item);
        return list;
    }
}
