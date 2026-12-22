// Small B1692 lifecycle doubles. The production pause controller is linked into
// this project so its event ordering, command handling and state can be tested
// without loading Unity's native physics engine.
using System.Reflection;

namespace HarmonyLib
{
    [AttributeUsage(AttributeTargets.Class)]
    public sealed class HarmonyPatch(Type type, string method) : Attribute
    {
        public Type Type = type;
        public string Method = method;
    }
    public sealed class HarmonyPrefix : Attribute;
    public sealed class HarmonyPriority(int priority) : Attribute;
    public static class Priority { public const int First = 800; }
    public static class AccessTools
    {
        public static FieldInfo Field(Type type, string name) => type.GetField(name,
            BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
    }
    public sealed class Harmony
    {
        public static readonly Dictionary<(Type, string), MethodInfo> Prefixes = new();
        public Processor CreateClassProcessor(Type type) => new(type);
        public sealed class Processor(Type type)
        {
            public void Patch()
            {
                var patch = type.GetCustomAttribute<HarmonyPatch>()!;
                Prefixes[(patch.Type, patch.Method)] = type.GetMethod("Prefix",
                    BindingFlags.NonPublic | BindingFlags.Static)!;
            }
        }
        public static bool RunPrefix(Type type, string method, params object[] args)
        {
            if (!Prefixes.TryGetValue((type, method), out var prefix)) return true;
            return prefix.Invoke(null, args) is not false;
        }
    }
}

namespace UnityEngine
{
    public class Object
    {
        public bool Destroyed;
        public static readonly List<Object> Scene = new();
        public static implicit operator bool(Object? value) => value is not null && !value.Destroyed;
        public static T? FindFirstObjectByType<T>() where T : Object =>
            Scene.OfType<T>().FirstOrDefault(value => value);
        public static T? FindAnyObjectByType<T>() where T : Object => FindFirstObjectByType<T>();
    }
    public readonly record struct Vector3(float x, float y, float z)
    {
        public static Vector3 zero => default;
    }
    public enum RigidbodyConstraints { None = 0, FreezeRotation = 112, FreezeAll = 126 }
    public class Rigidbody : Object
    {
        public RigidbodyConstraints constraints;
        public Vector3 position;
        public Vector3 linearVelocity;
        public Vector3 angularVelocity;
    }
}

namespace Unity.Netcode
{
    public class NetworkManager
    {
        public static NetworkManager? Singleton;
        public bool IsServer = true;
        public bool ShutdownInProgress;
    }
}

public enum GamePhase { None, Warmup, PreGame, FaceOff, Play, BlueScore, RedScore, Replay, Intermission, GameOver, PostGame }
public enum PlayerRole { None, Attacker, Goalie }
public enum PlayerTeam { None, Blue, Red, Spectator }
public class Player : UnityEngine.Object
{
    public ulong OwnerClientId;
    public string SteamId = string.Empty;
    public string Username = string.Empty;
    public PlayerRole Role;
    public PlayerTeam Team;
    public bool IsReplay;
    public bool IsBot;
    public bool IsListedAdmin;
    public bool IsSpawned = true;
    public void OnNetworkDespawn()
    {
        HarmonyLib.Harmony.RunPrefix(typeof(Player), nameof(OnNetworkDespawn), this);
        PlayerRegistry.Players.Remove(this);
        EventManager.Trigger(new PlayerDespawned(this));
        IsSpawned = false;
        Destroyed = true;
    }
}
public class PlayerBody : UnityEngine.Object
{
    public Player Player = null!;
    public UnityEngine.Rigidbody Rigidbody = new();
}
public class Stick : UnityEngine.Object
{
    public Player Player = null!;
    public UnityEngine.Rigidbody Rigidbody = new();
    public void FixedUpdate()
    {
        if (HarmonyLib.Harmony.RunPrefix(typeof(Stick), nameof(FixedUpdate)))
            Rigidbody.position = new UnityEngine.Vector3(99, 0, 0);
    }
}
public class Puck : UnityEngine.Object
{
    public bool IsReplay;
    public UnityEngine.Rigidbody Rigidbody = new();
}
public static class PlayerRegistry
{
    public static readonly List<Player> Players = new();
    public static readonly List<PlayerBody> Bodies = new();
    public static readonly List<Stick> Sticks = new();
    public static Player? GetPlayerByClientId(ulong id) => Players.Find(p => p.OwnerClientId == id);
    public static IReadOnlyList<Player> GetPlayers(bool includeReplay) => Players.Where(p => includeReplay || !p.IsReplay).ToList();
    public static IReadOnlyList<PlayerBody> GetPlayerBodies() => Bodies;
    public static IReadOnlyList<Stick> GetSticks() => Sticks;
}
public static class PuckRegistry
{
    public static readonly List<Puck> Pucks = new();
    public static IReadOnlyList<Puck> GetPucks(bool includeReplay) => Pucks.Where(p => includeReplay || !p.IsReplay).ToList();
}
public class GameManager : UnityEngine.Object
{
    public GamePhase Phase = GamePhase.Play;
    public bool IsTicking = true;
    public bool IsSpawned = true;
    public int Stops;
    public int Starts;
    public void Server_StopTicking() { IsTicking = false; Stops++; }
    public void Server_StartTicking() { IsTicking = true; Starts++; }
}
public class GameModeManager : UnityEngine.Object
{
    public object selectedGameMode = new TestGameMode();
}
public class TestGameMode
{
    public ChatCommandRouter ChatCommands { get; } = new();
}
public class ChatCommand;
public class ChatCommandRouter
{
    public readonly Dictionary<string, ChatCommand> commandsByName = new();
    public bool NativeResumeUsed;
    public void Route(Player player, string name, string[] args)
    {
        if (HarmonyLib.Harmony.RunPrefix(typeof(ChatCommandRouter), nameof(Route), player, name, args))
            NativeResumeUsed = true;
    }
}
public class ChatManager : UnityEngine.Object
{
    public readonly List<string> Messages = new();
    public readonly List<string> Errors = new();
    public void Server_BroadcastChatMessage(string message, string? color = null) => Messages.Add(message);
    public void Server_SendErrorMessage(string message, ulong clientId) => Errors.Add(message);
}
public enum VoteCastResult { Cast, VoteNotFound, NotEligible, AlreadyVoted }
public readonly record struct VoteState(int Id);
public record VoteProposal(string Name, string Title, string Description, string Question, PlayerTeam[] Teams, Action Enact);
public class VoteManager : UnityEngine.Object
{
    public VoteProposal? Proposal;
    public readonly HashSet<ulong> Votes = new();
    public VoteCastResult Server_StartVote(Player player, VoteProposal proposal)
    {
        Proposal = proposal;
        return Server_CastVote(1, player);
    }
    public VoteCastResult Server_CastVote(int id, Player player) => Votes.Add(player.OwnerClientId)
        ? VoteCastResult.Cast : VoteCastResult.AlreadyVoted;
    public void Server_CancelVotes(string name) { Proposal = null; Votes.Clear(); }
    public void PassVote()
    {
        var action = Proposal!.Enact;
        Proposal = null;
        Votes.Clear();
        action();
    }
}
public static class VoteRegistry
{
    public static bool TryGetTeamVoteByName(string name, PlayerTeam team, out VoteState vote)
    {
        vote = new VoteState(1);
        return UnityEngine.Object.FindFirstObjectByType<VoteManager>()?.Proposal?.Name == name;
    }
}
public readonly record struct PlayerGameStateChanged(Player Player);
public readonly record struct PlayerSpawned(Player Player);
public readonly record struct PlayerBodySpawned(PlayerBody PlayerBody);
public readonly record struct StickSpawned(Stick Stick);
public readonly record struct PlayerDespawned(Player Player);
public readonly record struct ClientDisconnectedFromServer(ulong ClientId);
public static class EventManager
{
    public static readonly Dictionary<Type, List<Delegate>> Listeners = new();
    public static void Trigger<T>(T message)
    {
        if (Listeners.TryGetValue(typeof(T), out var list))
            foreach (var listener in list.ToArray()) ((Action<T>)listener)(message);
    }
}
public sealed class EventListener : IDisposable
{
    private readonly List<(Type, Delegate)> subscriptions = new();
    public void Subscribe<T>(Action<T> listener)
    {
        if (!EventManager.Listeners.TryGetValue(typeof(T), out var list))
            EventManager.Listeners[typeof(T)] = list = new();
        list.Add(listener);
        subscriptions.Add((typeof(T), listener));
    }
    public void Dispose()
    {
        foreach (var (type, listener) in subscriptions) EventManager.Listeners[type].Remove(listener);
        subscriptions.Clear();
    }
}

namespace OPLServerBanners
{
    public static class ServerConfigManager
    {
        public static GoalieDisconnectPauseSettings GoalieDisconnectPause = new();
    }
    public class GoalieDisconnectPauseSettings { public bool Enabled; }
    public static class CompanionAdmin
    {
        public static bool IsListed(Player player) => player.IsListedAdmin;
    }
    public static class ServerFileSystemPaths
    {
        public static string GetConfigDirectoryPath() => Path.Combine(AppContext.BaseDirectory, "config");
    }
    public static class Plugin
    {
        public static readonly List<string> Errors = new();
        public static readonly List<string> Messages = new();
        public static void LogError(string message) => Errors.Add(message);
        public static void Log(string message) => Messages.Add(message);
    }
}
