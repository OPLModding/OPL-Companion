using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.Json;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;

namespace OPLServerBanners;

internal static class GoalieDisconnectPauseServer
{
    private const string ResumeVoteName = "opl_goalie_resume";
    private const string MuteModResumeCommand = "/resumeall";
    private const string MuteModConfigFileName = "mutemod.json";
    private const string MessagePrefix = "<color=orange><b>OPL Companion</b></color>";
    private const string GoalieDisconnectMessage = "Goalie Disconnected. Vote /unpause to unfreeze game";

    private static readonly FieldInfo GameModeSelectedGameModeField =
        AccessTools.Field(typeof(GameModeManager), "selectedGameMode");

    private static readonly FieldInfo ChatCommandsByNameField =
        AccessTools.Field(typeof(ChatCommandRouter), "commandsByName");

    private static EventListener? eventListener;
    private static readonly HashSet<ulong> knownGoalieClientIds = new();
    private static readonly List<FrozenRigidbody> frozenRigidbodies = new();

    private static bool isInitialized;
    private static bool emergencyPauseActive;
    private static bool resumeCountdownActive;
    private static DateTime resumeCountdownEndUtc;
    private static int lastAnnouncedCountdownSecond;
    private static string resumeCountdownReason = string.Empty;
    private static GameManager? pausedGameManager;
    private static bool missingMuteModCommandLogged;
    private static bool muteModConfigLoaded;
    private static DateTime muteModConfigLastWriteUtc;
    private static readonly HashSet<string> muteModModeratorIds = new(StringComparer.Ordinal);

    public static bool IsEmergencyPauseActive => emergencyPauseActive;

    public static void Initialize()
    {
        isInitialized = true;
        eventListener = new EventListener();
        eventListener.Subscribe<ClientDisconnectedFromServer>(OnClientDisconnectedFromServer);
        eventListener.Subscribe<PlayerGameStateChanged>(OnPlayerGameStateChanged);
        eventListener.Subscribe<PlayerSpawned>(OnPlayerSpawned);
        eventListener.Subscribe<PlayerBodySpawned>(OnPlayerBodySpawned);
        eventListener.Subscribe<StickSpawned>(OnStickSpawned);
    }

    public static void Shutdown()
    {
        isInitialized = false;
        eventListener?.Dispose();
        eventListener = null;
        knownGoalieClientIds.Clear();
        resumeCountdownActive = false;
        muteModModeratorIds.Clear();
        muteModConfigLoaded = false;
        muteModConfigLastWriteUtc = default;

        if (emergencyPauseActive)
        {
            ResumeEmergencyPause(null, "Companion disabled", announce: false);
        }

        pausedGameManager = null;
    }

    public static void ApplyPatches(Harmony harmony)
    {
        harmony.CreateClassProcessor(typeof(GoalieDeparturePatch)).Patch();
        harmony.CreateClassProcessor(typeof(FrozenStickUpdatePatch)).Patch();
        harmony.CreateClassProcessor(typeof(GoalieDisconnectPauseCommandPatch)).Patch();
    }

    public static void Tick() => Tick(DateTime.UtcNow);

    internal static void Tick(DateTime utcNow)
    {
        if (!isInitialized || NetworkManager.Singleton?.IsServer != true)
        {
            return;
        }

        RefreshKnownGoalies();

        if (emergencyPauseActive)
        {
            FreezeLiveObjectsNotAlreadyTracked();
            AdvanceResumeCountdown(utcNow);
        }
    }

    private static void OnPlayerSpawned(PlayerSpawned message)
    {
        UpdateKnownGoalie(message.Player);
        if (emergencyPauseActive)
        {
            FreezeLiveObjectsNotAlreadyTracked();
        }
    }

    private static void OnPlayerBodySpawned(PlayerBodySpawned message)
    {
        if (emergencyPauseActive && message.PlayerBody && message.PlayerBody.Player && !message.PlayerBody.Player.IsReplay)
        {
            CaptureAndFreeze(message.PlayerBody.Rigidbody);
        }
    }

    private static void OnStickSpawned(StickSpawned message)
    {
        if (emergencyPauseActive && message.Stick && message.Stick.Player && !message.Stick.Player.IsReplay)
        {
            CaptureAndFreeze(message.Stick.Rigidbody);
        }
    }

    private static void OnPlayerGameStateChanged(PlayerGameStateChanged message)
    {
        UpdateKnownGoalie(message.Player);
    }

    private static void OnClientDisconnectedFromServer(ClientDisconnectedFromServer message)
    {
        Player? player = PlayerRegistry.GetPlayerByClientId(message.ClientId);
        bool wasGoalie = knownGoalieClientIds.Contains(message.ClientId) || IsLiveGoalie(player);
        knownGoalieClientIds.Remove(message.ClientId);
        TryPauseForDeparture(player, message.ClientId, wasGoalie);
    }

    private static void OnPlayerLeaving(Player player)
    {
        if (!player || player.IsReplay || player.IsBot)
        {
            return;
        }

        ulong clientId = player.OwnerClientId;
        bool wasGoalie = knownGoalieClientIds.Contains(clientId) || IsLiveGoalie(player);
        knownGoalieClientIds.Remove(clientId);
        TryPauseForDeparture(player, clientId, wasGoalie);
    }

    private static void TryPauseForDeparture(Player? player, ulong clientId, bool wasGoalie)
    {
        NetworkManager? networkManager = NetworkManager.Singleton;
        if (!isInitialized || networkManager == null || !networkManager.IsServer ||
            networkManager.ShutdownInProgress || !wasGoalie ||
            !ServerConfigManager.GoalieDisconnectPause.Enabled || emergencyPauseActive)
        {
            return;
        }

        GameManager? gameManager = FindGameManager();
        if (gameManager == null || gameManager.Phase != GamePhase.Play || !gameManager.IsTicking)
        {
            return;
        }

        PauseForGoalieDisconnect(gameManager, player, clientId);
    }

    private static void PauseForGoalieDisconnect(GameManager gameManager, Player? goalie, ulong clientId)
    {
        frozenRigidbodies.Clear();
        pausedGameManager = gameManager;

        try
        {
            gameManager.Server_StopTicking();
            FreezeLiveObjectsNotAlreadyTracked();
            emergencyPauseActive = true;

            Plugin.Log($"Goalie disconnect pause activated for client {clientId}; " +
                       $"phase={gameManager.Phase}, frozen rigidbodies={frozenRigidbodies.Count}.");

            BroadcastMessage(GoalieDisconnectMessage);
        }
        catch (Exception exception)
        {
            emergencyPauseActive = false;
            RestoreFrozenObjects();
            pausedGameManager = null;
            gameManager.Server_StartTicking();
            Plugin.LogError($"Failed to pause after goalie disconnect: {exception}");
        }
    }

    private static void RefreshKnownGoalies()
    {
        foreach (Player player in PlayerRegistry.GetPlayers(false))
        {
            UpdateKnownGoalie(player);
        }
    }

    private static void UpdateKnownGoalie(Player? player)
    {
        if (!player || player.IsReplay)
        {
            return;
        }

        if (IsLiveGoalie(player))
        {
            knownGoalieClientIds.Add(player.OwnerClientId);
        }
        else
        {
            knownGoalieClientIds.Remove(player.OwnerClientId);
        }
    }

    private static bool IsLiveGoalie(Player? player)
    {
        return player && !player.IsReplay && !player.IsBot && player.Role == PlayerRole.Goalie &&
               (player.Team == PlayerTeam.Blue || player.Team == PlayerTeam.Red);
    }

    private static void FreezeLiveObjectsNotAlreadyTracked()
    {
        foreach (PlayerBody body in PlayerRegistry.GetPlayerBodies())
        {
            if (body && body.Player && !body.Player.IsReplay)
            {
                CaptureAndFreeze(body.Rigidbody);
            }
        }

        foreach (Stick stick in PlayerRegistry.GetSticks())
        {
            if (stick && stick.Player && !stick.Player.IsReplay)
            {
                CaptureAndFreeze(stick.Rigidbody);
            }
        }

        foreach (Puck puck in PuckRegistry.GetPucks(false))
        {
            if (puck && !puck.IsReplay)
            {
                CaptureAndFreeze(puck.Rigidbody);
            }
        }
    }

    private static void CaptureAndFreeze(Rigidbody? rigidbody)
    {
        if (!rigidbody || IsAlreadyTracked(rigidbody))
        {
            return;
        }

        frozenRigidbodies.Add(new FrozenRigidbody(
            rigidbody,
            rigidbody.constraints,
            rigidbody.linearVelocity,
            rigidbody.angularVelocity));
        rigidbody.linearVelocity = Vector3.zero;
        rigidbody.angularVelocity = Vector3.zero;
        rigidbody.constraints = RigidbodyConstraints.FreezeAll;
    }

    private static bool IsAlreadyTracked(Rigidbody rigidbody)
    {
        foreach (FrozenRigidbody frozen in frozenRigidbodies)
        {
            if (frozen.Rigidbody == rigidbody)
            {
                return true;
            }
        }

        return false;
    }

    private static void RestoreFrozenObjects()
    {
        foreach (FrozenRigidbody frozen in frozenRigidbodies)
        {
            if (!frozen.Rigidbody)
            {
                continue;
            }

            frozen.Rigidbody.constraints = frozen.Constraints;
            frozen.Rigidbody.linearVelocity = frozen.LinearVelocity;
            frozen.Rigidbody.angularVelocity = frozen.AngularVelocity;
        }

        frozenRigidbodies.Clear();
    }

    private static void HandleResumeVote(Player player)
    {
        if (!emergencyPauseActive)
        {
            return;
        }

        if (resumeCountdownActive)
        {
            SendError(player, "The resume countdown is already underway.");
            return;
        }

        VoteManager? voteManager = FindVoteManager();
        if (voteManager == null)
        {
            SendError(player, "The goalie resume vote is unavailable on this server.");
            return;
        }

        if (VoteRegistry.TryGetTeamVoteByName(ResumeVoteName, player.Team, out VoteState activeVote))
        {
            SendVoteResult(player, voteManager.Server_CastVote(activeVote.Id, player));
            return;
        }

        VoteProposal proposal = new VoteProposal(
            ResumeVoteName,
            "Resume game",
            "use /unpause to vote",
            "Resume the game?",
            new[] { PlayerTeam.None, PlayerTeam.Blue, PlayerTeam.Red, PlayerTeam.Spectator },
            ResumeFromVote);

        SendVoteResult(player, voteManager.Server_StartVote(player, proposal));
    }

    private static void ResumeFromVote()
    {
        StartResumeCountdown("The player resume vote passed");
    }

    private static void HandleAdminResume(Player player)
    {
        if (resumeCountdownActive)
        {
            SendError(player, "The resume countdown is already underway.");
            return;
        }

        if (!IsMuteModResumeAuthorized(player))
        {
            SendError(player, "Only MuteMod admins or moderators can use /adminunpause.");
            return;
        }

        StartResumeCountdown($"{player.Username} resumed the game");
    }

    private static void StartResumeCountdown(string reason)
    {
        if (!emergencyPauseActive || resumeCountdownActive)
        {
            return;
        }

        FindVoteManager()?.Server_CancelVotes(ResumeVoteName);
        resumeCountdownActive = true;
        resumeCountdownEndUtc = DateTime.UtcNow.AddSeconds(3);
        lastAnnouncedCountdownSecond = 3;
        resumeCountdownReason = reason;
        BroadcastMessage("<b>3</b>");
    }

    private static void AdvanceResumeCountdown(DateTime utcNow)
    {
        if (!resumeCountdownActive)
        {
            return;
        }

        int remaining = (int)Math.Ceiling((resumeCountdownEndUtc - utcNow).TotalSeconds);
        if (remaining <= 0)
        {
            string reason = resumeCountdownReason;
            ResumeEmergencyPause(null, reason, announce: false);
            if (!emergencyPauseActive)
            {
                BroadcastMessage("<b>Go</b>!");
            }
        }
        else if (remaining < lastAnnouncedCountdownSecond)
        {
            lastAnnouncedCountdownSecond = remaining;
            BroadcastMessage($"<b>{remaining}</b>");
        }
    }

    private static bool IsMuteModResumeAuthorized(Player player)
    {
        if (!IsMuteModLoaded())
        {
            LogMissingMuteModCommand();
            return false;
        }

        if (CompanionAdmin.IsListed(player))
        {
            return true;
        }

        return LoadMuteModModeratorIds().Contains(player.SteamId);
    }

    private static bool IsMuteModLoaded()
    {
        if (HasRegisteredMuteModResumeCommand())
        {
            return true;
        }

        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            string? name = assembly.GetName().Name;
            if (name != null && name.IndexOf("MuteMod", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasRegisteredMuteModResumeCommand()
    {
        ChatCommandRouter? router = FindSelectedGameModeChatCommands();
        if (router == null || ChatCommandsByNameField == null)
        {
            return false;
        }

        return ChatCommandsByNameField.GetValue(router) is IDictionary commands &&
               commands.Contains(MuteModResumeCommand) &&
               commands[MuteModResumeCommand] is ChatCommand;
    }

    private static HashSet<string> LoadMuteModModeratorIds()
    {
        string path = Path.Combine(ServerFileSystemPaths.GetConfigDirectoryPath(), MuteModConfigFileName);
        DateTime lastWriteUtc;
        try
        {
            lastWriteUtc = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : default;
        }
        catch
        {
            lastWriteUtc = default;
        }

        if (muteModConfigLoaded && lastWriteUtc == muteModConfigLastWriteUtc)
        {
            return muteModModeratorIds;
        }

        muteModConfigLoaded = true;
        muteModConfigLastWriteUtc = lastWriteUtc;
        muteModModeratorIds.Clear();

        if (lastWriteUtc == default)
        {
            return muteModModeratorIds;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return muteModModeratorIds;
            }

            foreach (JsonProperty property in document.RootElement.EnumerateObject())
            {
                if (!string.Equals(property.Name, "ModIds", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(property.Name, "ModeratorIds", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (property.Value.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (JsonElement id in property.Value.EnumerateArray())
                {
                    string value = id.ValueKind == JsonValueKind.String
                        ? id.GetString() ?? string.Empty
                        : id.GetRawText();
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        muteModModeratorIds.Add(value.Trim());
                    }
                }
            }
        }
        catch (Exception exception)
        {
            Plugin.LogError($"Failed to read {MuteModConfigFileName}: {exception.Message}");
        }

        return muteModModeratorIds;
    }

    private static ChatCommandRouter? FindSelectedGameModeChatCommands()
    {
        GameModeManager? gameModeManager = UnityEngine.Object.FindAnyObjectByType<GameModeManager>();
        if (!gameModeManager || GameModeSelectedGameModeField == null)
        {
            return null;
        }

        object? selectedGameMode = GameModeSelectedGameModeField.GetValue(gameModeManager);
        if (selectedGameMode == null)
        {
            return null;
        }

        Type? type = selectedGameMode.GetType();
        while (type != null)
        {
            PropertyInfo? property = type.GetProperty(
                "ChatCommands",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (property != null)
            {
                return property.GetValue(selectedGameMode) as ChatCommandRouter;
            }

            type = type.BaseType;
        }

        return null;
    }

    private static void LogMissingMuteModCommand()
    {
        if (missingMuteModCommandLogged)
        {
            return;
        }

        missingMuteModCommandLogged = true;
        Plugin.LogError(
            "MuteMod /resumeall was not found. /adminunpause and /adunpause remain restricted until MuteMod is loaded.");
    }

    private static void ResumeEmergencyPause(Player? initiator, string message, bool announce)
    {
        if (!emergencyPauseActive)
        {
            return;
        }

        try
        {
            RestoreFrozenObjects();
            pausedGameManager?.Server_StartTicking();
            FindVoteManager()?.Server_CancelVotes(ResumeVoteName);
            emergencyPauseActive = false;
            resumeCountdownActive = false;
            resumeCountdownReason = string.Empty;
            pausedGameManager = null;
            Plugin.Log($"Goalie disconnect pause resolved: {message}.");

            if (announce)
            {
                BroadcastMessage(message);
            }
        }
        catch (Exception exception)
        {
            Plugin.LogError($"Failed to resume after goalie disconnect pause: {exception}");
        }
    }

    private static GameManager? FindGameManager()
    {
        return UnityEngine.Object.FindAnyObjectByType<GameManager>();
    }

    private static VoteManager? FindVoteManager()
    {
        return UnityEngine.Object.FindAnyObjectByType<VoteManager>();
    }

    private static ChatManager? FindChatManager()
    {
        return UnityEngine.Object.FindAnyObjectByType<ChatManager>();
    }

    private static void BroadcastMessage(string message)
    {
        ChatManager? chatManager = FindChatManager();
        if (chatManager && NetworkManager.Singleton?.IsServer == true)
        {
            chatManager.Server_BroadcastChatMessage($"{MessagePrefix} {message}");
        }
    }

    private static void SendError(Player player, string message)
    {
        ChatManager? chatManager = FindChatManager();
        if (chatManager && player)
        {
            chatManager.Server_SendErrorMessage(message, player.OwnerClientId);
        }
    }

    private static void SendVoteResult(Player player, VoteCastResult result)
    {
        switch (result)
        {
            case VoteCastResult.VoteNotFound:
                SendError(player, "The goalie resume vote is no longer active.");
                break;
            case VoteCastResult.NotEligible:
                SendError(player, "You are not eligible to vote on resuming the game.");
                break;
            case VoteCastResult.AlreadyVoted:
                SendError(player, "You have already voted on resuming the game.");
                break;
        }
    }

    // B1692 removes the player from PlayerRegistry and unclaims their position
    // (resetting Role to None) before ClientDisconnectedFromServer is emitted.
    // Capture the role and stop play before that cleanup starts. A PlayerBody
    // despawn is not sufficient: it also happens on normal phase/role changes.
    [HarmonyPatch(typeof(Player), nameof(Player.OnNetworkDespawn))]
    private static class GoalieDeparturePatch
    {
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        private static void Prefix(Player __instance)
        {
            try
            {
                OnPlayerLeaving(__instance);
            }
            catch (Exception exception)
            {
                Plugin.LogError($"Goalie departure detection failed: {exception}");
            }
        }
    }

    // Stick.FixedUpdate calls Rigidbody.MoveRotation and updates the blade even
    // when its Rigidbody has FreezeAll constraints. Keep its server pose fixed
    // until the same countdown that restores the other frozen bodies finishes.
    [HarmonyPatch(typeof(Stick), "FixedUpdate")]
    private static class FrozenStickUpdatePatch
    {
        [HarmonyPrefix]
        private static bool Prefix() => !emergencyPauseActive || NetworkManager.Singleton?.IsServer != true;
    }

    [HarmonyPatch(typeof(ChatCommandRouter), nameof(ChatCommandRouter.Route))]
    private static class GoalieDisconnectPauseCommandPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(Player player, string name, string[] args)
        {
            if (!emergencyPauseActive || !player)
            {
                return true;
            }

            if (string.Equals(name, "/adminunpause", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "/adunpause", StringComparison.OrdinalIgnoreCase))
            {
                HandleAdminResume(player);
                return false;
            }

            if (string.Equals(name, "/unpause", StringComparison.OrdinalIgnoreCase) && args.Length == 0)
            {
                HandleResumeVote(player);
                return false;
            }

            if (string.Equals(name, "/resume", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "/adminresume", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "/adresume", StringComparison.OrdinalIgnoreCase))
            {
                SendError(player, "Use /unpause to vote or /adminunpause if you are an admin/mod.");
                return false;
            }

            return true;
        }
    }

    private readonly struct FrozenRigidbody
    {
        public FrozenRigidbody(
            Rigidbody rigidbody,
            RigidbodyConstraints constraints,
            Vector3 linearVelocity,
            Vector3 angularVelocity)
        {
            Rigidbody = rigidbody;
            Constraints = constraints;
            LinearVelocity = linearVelocity;
            AngularVelocity = angularVelocity;
        }

        public Rigidbody Rigidbody { get; }
        public RigidbodyConstraints Constraints { get; }
        public Vector3 LinearVelocity { get; }
        public Vector3 AngularVelocity { get; }
    }
}
