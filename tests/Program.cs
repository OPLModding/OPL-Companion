using OPLServerBanners;
using UnityEngine;

var tests = new (string Name, Action Run)[]
{
    ("B1692 despawn clears goalie role before disconnect callback", () =>
    {
        using var game = new Fixture();
        var goalie = game.Join(PlayerRole.Goalie);
        GoalieDisconnectPauseServer.Tick();
        game.Disconnect(goalie);
        Check(GoalieDisconnectPauseServer.IsEmergencyPauseActive, "Goalie removal did not pause");
        Check(!game.Clock.IsTicking && game.Clock.Stops == 1, "Clock must stop exactly once");
    }),
    ("Goalie departure works before first polling tick", () =>
    {
        using var game = new Fixture();
        var goalie = game.Join(PlayerRole.Goalie, notifySpawn: false);
        game.Disconnect(goalie);
        Check(GoalieDisconnectPauseServer.IsEmergencyPauseActive, "Departure requires no polling delay");
    }),
    ("Disabled setting leaves gameplay running", () =>
    {
        using var game = new Fixture();
        ServerConfigManager.GoalieDisconnectPause.Enabled = false;
        game.Disconnect(game.Join(PlayerRole.Goalie));
        Check(!GoalieDisconnectPauseServer.IsEmergencyPauseActive && game.Clock.IsTicking, "Disabled feature paused");
    }),
    ("Skater and spectator departures do not pause", () =>
    {
        using var game = new Fixture();
        game.Disconnect(game.Join(PlayerRole.Attacker));
        var spectator = game.Join(PlayerRole.None);
        spectator.Team = PlayerTeam.Spectator;
        game.Disconnect(spectator);
        Check(game.Clock.IsTicking && !GoalieDisconnectPauseServer.IsEmergencyPauseActive, "Non-goalie triggered pause");
    }),
    ("Warmup, faceoff, replay and intermission departures do not pause", () =>
    {
        foreach (var phase in new[] { GamePhase.Warmup, GamePhase.FaceOff, GamePhase.Replay, GamePhase.Intermission })
        {
            using var game = new Fixture();
            game.Clock.Phase = phase;
            game.Disconnect(game.Join(PlayerRole.Goalie));
            Check(game.Clock.IsTicking && !GoalieDisconnectPauseServer.IsEmergencyPauseActive, $"Paused during {phase}");
        }
    }),
    ("Server shutdown does not create an emergency pause", () =>
    {
        using var game = new Fixture();
        Unity.Netcode.NetworkManager.Singleton!.ShutdownInProgress = true;
        game.Disconnect(game.Join(PlayerRole.Goalie));
        Check(game.Clock.IsTicking && !GoalieDisconnectPauseServer.IsEmergencyPauseActive, "Shutdown triggered pause");
    }),
    ("Player vote restores body, stick and puck momentum", () =>
    {
        using var game = new Fixture();
        var skater = game.Join(PlayerRole.Attacker);
        var bodies = game.AddPhysics(skater);
        game.Disconnect(game.Join(PlayerRole.Goalie));
        foreach (var body in bodies)
        {
            Check(body.constraints == RigidbodyConstraints.FreezeAll, "Body not frozen");
            body.linearVelocity = default;
            body.angularVelocity = default;
        }
        game.Router.Route(skater, "/resume", Array.Empty<string>());
        Check(game.Votes.Proposal != null && game.Votes.Votes.Count == 1, "/resume did not create vote");
        Check(!game.Router.NativeResumeUsed && !game.Clock.IsTicking, "Vote request bypassed emergency pause");
        game.Votes.PassVote();
        Check(game.Clock.IsTicking && !GoalieDisconnectPauseServer.IsEmergencyPauseActive, "Vote did not resume");
        foreach (var body in bodies)
        {
            Check(body.linearVelocity == Fixture.Linear && body.angularVelocity == Fixture.Angular, "Momentum not restored");
            Check(body.constraints == RigidbodyConstraints.FreezeRotation, "Original constraints not restored");
        }
    }),
    ("Subsequent goalie disconnect pauses again without duplicate callback", () =>
    {
        using var game = new Fixture();
        var skater = game.Join(PlayerRole.Attacker);
        var goalie = game.Join(PlayerRole.Goalie);
        game.Disconnect(goalie);
        game.Router.Route(skater, "/resume", Array.Empty<string>());
        game.Votes.PassVote();
        EventManager.Trigger(new ClientDisconnectedFromServer(goalie.OwnerClientId));
        Check(!GoalieDisconnectPauseServer.IsEmergencyPauseActive, "Same departure re-triggered pause");
        game.Disconnect(game.Join(PlayerRole.Goalie));
        Check(GoalieDisconnectPauseServer.IsEmergencyPauseActive && game.Clock.Stops == 2, "Next disconnect did not re-arm");
    }),
    ("Switching to skater before leaving does not trigger pause", () =>
    {
        using var game = new Fixture();
        var player = game.Join(PlayerRole.Goalie);
        player.Role = PlayerRole.Attacker;
        EventManager.Trigger(new PlayerGameStateChanged(player));
        game.Disconnect(player);
        Check(game.Clock.IsTicking && !GoalieDisconnectPauseServer.IsEmergencyPauseActive, "Former goalie triggered pause");
    }),
    ("MuteMod admin aliases resume and reject ordinary players", () =>
    {
        using var game = new Fixture();
        game.Router.commandsByName.Add("/resumeall", new ChatCommand());
        var player = game.Join(PlayerRole.Attacker);
        game.Disconnect(game.Join(PlayerRole.Goalie));
        game.Router.Route(player, "/adminresume", Array.Empty<string>());
        Check(GoalieDisconnectPauseServer.IsEmergencyPauseActive, "Ordinary player resumed as admin");
        player.IsListedAdmin = true;
        game.Router.Route(player, "/adresume", Array.Empty<string>());
        Check(!GoalieDisconnectPauseServer.IsEmergencyPauseActive && game.Clock.IsTicking, "Admin alias failed");
    }),
};

int failures = 0;
foreach (var (name, run) in tests)
{
    try { run(); Console.WriteLine($"PASS {name}"); }
    catch (Exception error) { failures++; Console.WriteLine($"FAIL {name}: {error.Message}"); }
}
Console.WriteLine($"{tests.Length - failures}/{tests.Length} passed");
return failures == 0 ? 0 : 1;

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

sealed class Fixture : IDisposable
{
    public static readonly Vector3 Linear = new(3, 1, -8);
    public static readonly Vector3 Angular = new(0, 5, 2);
    public GameManager Clock = new();
    public VoteManager Votes = new();
    public ChatCommandRouter Router;
    private EventListener gameModeListener = new();
    private ulong nextClientId = 1;

    public Fixture()
    {
        UnityEngine.Object.Scene.Clear();
        EventManager.Listeners.Clear();
        HarmonyLib.Harmony.Prefixes.Clear();
        PlayerRegistry.Players.Clear();
        PlayerRegistry.Bodies.Clear();
        PlayerRegistry.Sticks.Clear();
        PuckRegistry.Pucks.Clear();
        Plugin.Errors.Clear();
        Unity.Netcode.NetworkManager.Singleton = new();
        ServerConfigManager.GoalieDisconnectPause.Enabled = true;
        var modes = new GameModeManager();
        Router = ((TestGameMode)modes.selectedGameMode).ChatCommands;
        UnityEngine.Object.Scene.AddRange(new UnityEngine.Object[] { Clock, Votes, modes, new ChatManager() });
        // B1692 StandardGameMode is subscribed before the plugin. During
        // PlayerDespawned it unclaims the position and resets Role to None.
        gameModeListener.Subscribe<PlayerDespawned>(message =>
        {
            message.Player.Role = PlayerRole.None;
            EventManager.Trigger(new PlayerGameStateChanged(message.Player));
        });
        GoalieDisconnectPauseServer.Initialize();
        GoalieDisconnectPauseServer.ApplyPatches(new HarmonyLib.Harmony());
    }
    public Player Join(PlayerRole role, bool notifySpawn = true)
    {
        var player = new Player { OwnerClientId = nextClientId++, Role = role, Team = PlayerTeam.Blue, Username = "Test" };
        player.SteamId = player.OwnerClientId.ToString();
        PlayerRegistry.Players.Add(player);
        if (notifySpawn) EventManager.Trigger(new PlayerSpawned(player));
        return player;
    }
    public void Disconnect(Player player)
    {
        player.OnNetworkDespawn();
        EventManager.Trigger(new ClientDisconnectedFromServer(player.OwnerClientId));
    }
    public Rigidbody[] AddPhysics(Player player)
    {
        var body = new PlayerBody { Player = player };
        var stick = new Stick { Player = player };
        var puck = new Puck();
        PlayerRegistry.Bodies.Add(body);
        PlayerRegistry.Sticks.Add(stick);
        PuckRegistry.Pucks.Add(puck);
        Rigidbody[] bodies = { body.Rigidbody, stick.Rigidbody, puck.Rigidbody };
        foreach (var rigidbody in bodies)
        {
            rigidbody.constraints = RigidbodyConstraints.FreezeRotation;
            rigidbody.linearVelocity = Linear;
            rigidbody.angularVelocity = Angular;
        }
        return bodies;
    }
    public void Dispose()
    {
        GoalieDisconnectPauseServer.Shutdown();
        gameModeListener.Dispose();
    }
}
