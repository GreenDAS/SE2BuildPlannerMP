// The game hooks this plugin uses, grouped into features. SE2Core checks each feature's hooks
// against the installed game at startup; if an update renamed something, only that feature is
// switched off (with a line in the log) instead of crashing the game.
using System.Reflection;
using Keen.Game2.Client.GameSystems.Interaction;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Input;
using GreensUtil;
using SE2Core;

namespace SE2BuildPlannerMP.Game;

/// <summary>
/// Features:
///  - Planner: client Scene.Tick postfix - aim reading, queueing, pulling, production. Runs only on
///             this computer (guest, host or single player alike); no host plugin is needed.
///  - Input:   raw key polling + a guarded InputContext.Dispatch prefix that blocks the game's
///             right/middle-mouse action only for a press the planner handled.
///  - HUD:     Avalonia overlay with the queue and notifications.
/// Input and HUD depend on Planner: if Planner is off, they are off too.
/// </summary>
[FeatureDeclarations]
internal static class Hooks
{
    // Set by Declare(). Feature.Run(...) only runs code while that feature is ON.
    public static Feature Planner = null!, Input = null!, Hud = null!;

    /// <summary>Called once by SE2Core at install time to declare the features and their hooks.</summary>
    public static void Declare()
    {

        Planner = Feature.Define("Build planner (queue + withdraw)", f =>
        {
            // After every simulation tick of every scene: where all the game-side work happens
            // (PlannerGame only uses the client scene's ticks).
            f.Postfix(typeof(Scene), "Tick", typeof(Hooks), nameof(SceneTickPostfix));
            // The block's prepaid parts are no longer read from the block (that field exists only on
            // the server): WelderView reads them from the game's own welder HUD, optional, by name.
            // Optional: degrade instead of switching the feature off.
            PlannerGame.UseActionField = Bind.Field(typeof(InteractorEntityComponent), "_useAction", out var why1);
            if (PlannerGame.UseActionField == null)
                Log.Write($"Conveyor-port detection off ({why1}); inventory blocks still work as access points.");
            // Optional: lets the planner tell when the terminal or the Esc menu is open.
            var uiType = typeof(Keen.Game2.Client.UI.InGame.SessionInGameUISessionComponent);
            PlannerGame.TerminalScreenField = Bind.Field(uiType, "_terminalScreen", out _);
            PlannerGame.GameMenuField = Bind.Field(uiType, "_inGameMenuScreen", out _);
        });

        Input = Feature.Define("Planner keys", f =>
        {
            // Before the game runs an input action (such as "right mouse = secondary tool action"),
            // so a press the planner used can be kept from also reaching the game. A "prefix"
            // runs BEFORE the original method and can skip it by returning false.
            f.Prefix(typeof(InputContext), "Dispatch", typeof(Hooks), nameof(DispatchPrefix));
        }, Planner);

        // No hooks of its own: the HUD is an overlay we add to the game window.
        Hud = Feature.Define("Planner HUD", f => { }, Planner);
    }

    /// <summary>Engine thread, 1 Hz (called by the plugin's pump, only once greensutil is ready).</summary>
    public static void Tick()
    {
        _ = PlannerConfig.Current; // load settings once, here, before the input/UI threads read them
        // Start listening to the keyboard and mouse once the input system exists.
        Input.Run(PlannerInput.EnsureSubscribed);
        // Touch Avalonia only once a world is loaded: using Dispatcher.UIThread before the game's UI
        // is up can bind it to the wrong thread (black main menu).
        Hud.Run(() =>
        {
            if (Greens.Client != null && PlannerHud.InWorld)
                PlannerHud.EnsureStarted();
        });

        Planner.Run(() =>
        {
            // World closed: forget its queue (it is in memory only).
            if (Greens.Client == null && Greens.Server == null)
                PlannerGame.Reset();
        });
    }

    // Harmony passes "__instance": the scene that just ticked (client or server).
    private static void SceneTickPostfix(Scene __instance) => PlannerGame.OnSceneTick(__instance);

    // Returns true to let the game run the action, false to block it.
    private static bool DispatchPrefix(InputActionDefinition action, ControlActivation activation) =>
        PlannerInput.ShouldDispatch(action, activation);
}
