// SE2Core - shared prototype core. VENDORED from the prototype-engineers skill (core\). It changes
// only with a skill update; scripts\update-core.ps1 then refreshes this copy. Do not edit either.
//
// LOCAL PATCH (2026-12-12, multiplayer copy only, not from the skill): the multiplayer playtest
// (4.2.0.1559) removed GameCoreScene.GameClient / GameServer. The client and server entities are now
// found by reflection, so the same code compiles and runs on retail 4.1.1.97 and on the playtest.
// A core update from the skill would overwrite this file: re-apply the patch unless the skill has
// its own fix by then.
using System.Reflection;
using Keen.Game2.Game.SessionComponents;
using Keen.Game2.Simulation.RuntimeSystems.CoreScenes;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using Keen.VRage.Library.Utils;

namespace SE2Core;

/// <summary>
/// Finds the client and server world sessions. Call <see cref="Refresh"/> on the engine thread.
///
/// Single player runs BOTH in one process: the client session (what you see, UI, particles,
/// planets, input) and an in-process server session (authoritative simulation: grid movement,
/// thrust, resources, production, ownership). Most [ServerOnly] gameplay state only exists on the
/// server copy. In single player the game may not name the server entity, so the server world is
/// found by scanning the core scene for the other WorldSessionComponent.
/// When joined to someone else's game there is no server session in this process (Server == null).
/// </summary>
internal static class Sessions
{
    public static Session? Client { get; private set; }
    public static Session? Server { get; private set; }

    public static void Refresh()
    {
        Session? server = null, client = null;
        Entity? engine = Singleton<VRageCore>.Instance.Engine;
        if (engine?.Scene?.UserObject is GameCoreScene coreScene)
        {
            Entity? clientEntity = SceneEntities.Client(coreScene);
            client = clientEntity?.TryGet<WorldSessionComponent>()?.OwnedSession;
            server = SceneEntities.Server(coreScene)?.TryGet<WorldSessionComponent>()?.OwnedSession;
            if (server == null)
            {
                foreach (Entity e in coreScene.Entities)
                {
                    if (ReferenceEquals(e, clientEntity))
                        continue;
                    var s = e.TryGet<WorldSessionComponent>()?.OwnedSession;
                    if (s != null && !ReferenceEquals(s, client))
                    {
                        server = s;
                        break;
                    }
                }
            }
        }

        if (!ReferenceEquals(client, Client))
            Log.Write(client != null ? "Client session attached." : "Client session gone.");
        if (!ReferenceEquals(server, Server))
            Log.Write(server != null ? "Server session attached." : "No server session (menu, or joined someone else's game).");
        Client = client;
        Server = server;
    }

    /// <summary>
    /// LOCAL PATCH. Game-version-tolerant lookup of the game client / server core-scene entities.
    ///   Retail 4.1.x:   GameCoreScene.GameClient / GameServer (Entity properties).
    ///   Playtest 4.2.x: a core-scene feature implementing IGameClientOwner / IGameServerOwner, whose
    ///                   GameClient / GameServer property is a LoadedGame wrapping CoreEntity.
    /// Members are resolved once and cached; any failure just yields null (the caller then scans).
    /// </summary>
    private static class SceneEntities
    {
        private const BindingFlags Inst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        private sealed class Accessor
        {
            public PropertyInfo? Direct;      // retail: GameCoreScene.<Name> : Entity
            public MethodInfo? OwnerLookup;   // playtest: GameCoreScene.SingleOrDefault<IGame<X>Owner>()
            public PropertyInfo? OwnerProp;   // playtest: IGame<X>Owner.<Name> : LoadedGame?
            public PropertyInfo? CoreEntity;  // playtest: LoadedGame.CoreEntity : Entity
        }

        private static Accessor? _client, _server;
        private static bool _loggedFailure;

        public static Entity? Client(GameCoreScene scene) => Get(scene, ref _client, "GameClient", "IGameClientOwner");
        public static Entity? Server(GameCoreScene scene) => Get(scene, ref _server, "GameServer", "IGameServerOwner");

        private static Entity? Get(GameCoreScene scene, ref Accessor? acc, string name, string ownerInterface)
        {
            try
            {
                acc ??= Resolve(name, ownerInterface);
                if (acc.Direct != null)
                    return acc.Direct.GetValue(scene) as Entity;
                if (acc.OwnerLookup != null && acc.OwnerProp != null)
                {
                    object? owner = acc.OwnerLookup.Invoke(scene, null);
                    object? loaded = owner != null ? acc.OwnerProp.GetValue(owner) : null;
                    if (loaded == null)
                        return null;
                    acc.CoreEntity ??= loaded.GetType().GetProperty("CoreEntity", Inst);
                    return acc.CoreEntity?.GetValue(loaded) as Entity;
                }
            }
            catch (Exception ex)
            {
                if (!_loggedFailure)
                {
                    _loggedFailure = true;
                    Log.Write($"Session lookup for {name} failed ({ex.GetType().Name}: {ex.Message}); falling back to a scene scan.");
                }
            }
            return null;
        }

        private static Accessor Resolve(string name, string ownerInterface)
        {
            var acc = new Accessor();
            Type sceneType = typeof(GameCoreScene);
            PropertyInfo? direct = sceneType.GetProperty(name, Inst);
            if (direct != null && typeof(Entity).IsAssignableFrom(direct.PropertyType))
            {
                acc.Direct = direct;
                return acc;
            }
            Type? owner = sceneType.Assembly.GetType("Keen.Game2.Simulation.RuntimeSystems." + ownerInterface);
            MethodInfo? single = sceneType.GetMethod("SingleOrDefault", BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null);
            if (owner != null && single != null && single.IsGenericMethodDefinition)
            {
                acc.OwnerLookup = single.MakeGenericMethod(owner);
                acc.OwnerProp = owner.GetProperty(name, Inst);
            }
            Log.Write(acc.OwnerProp != null
                ? $"Session lookup: {name} via {ownerInterface} (newer game build)."
                : $"Session lookup: no {name} accessor in this game build; using a scene scan.");
            return acc;
        }
    }
}
