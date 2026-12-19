using System.Text.Json.Serialization;
using Unity.Netcode;
using UnityEngine;

namespace OPLServerBanners;

public sealed class GoalieSpeedCapSettings
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("maxSpeed")]
    public float MaxSpeed { get; set; } = 9.25f;
}

internal static class GoalieSpeedCapRuntime
{
    // Game members are resolved once and never from a static initializer: a failure there becomes a
    // TypeInitializationException on every FixedUpdate of every player, which also stops other mods'
    // FixedUpdate postfixes from running. If anything is missing, the cap logs once and turns itself off.
    private static bool _resolved;
    private static bool _available;
    private static HarmonyLib.AccessTools.FieldRef<PlayerBody, float>? _dashVelocity;
    private static System.Action<PlayerBody, float>? _setSpeed;

    private static bool EnsureResolved()
    {
        if (_resolved)
        {
            return _available;
        }

        _resolved = true;
        try
        {
            _dashVelocity = HarmonyLib.AccessTools.FieldRefAccess<PlayerBody, float>("dashVelocity");
            _setSpeed = ResolveSpeedSetter();
            _available = true;
        }
        catch (System.Exception ex)
        {
            _available = false;
            Plugin.LogError($"Goalie speed cap disabled: this Puck build is not supported ({ex.GetBaseException().Message}).");
        }

        return _available;
    }

    private static System.Action<PlayerBody, float> ResolveSpeedSetter()
    {
        // B1692+: `speed` is a plain float written by the private PlayerBody.SetSpeed(float).
        System.Reflection.MethodInfo? setSpeed = HarmonyLib.AccessTools.Method(typeof(PlayerBody), "SetSpeed", new[] { typeof(float) });
        if (setSpeed != null)
        {
            return HarmonyLib.AccessTools.MethodDelegate<System.Action<PlayerBody, float>>(setSpeed);
        }

        // B1572: `speed` is a CompressedNetworkVariable<float, byte>.
        System.Reflection.FieldInfo? field = HarmonyLib.AccessTools.Field(typeof(PlayerBody), "speed");
        if (field != null && field.FieldType == typeof(CompressedNetworkVariable<float, byte>))
        {
            var networkSpeed = HarmonyLib.AccessTools.FieldRefAccess<PlayerBody, CompressedNetworkVariable<float, byte>>(field);
            return (body, value) => networkSpeed(body).Value = value;
        }

        throw new System.MissingMemberException(nameof(PlayerBody), "SetSpeed(float) or speed network variable");
    }

    public static bool Applies(PlayerBody? body)
    {
        if (!ServerConfigManager.GoalieSpeedCap.Enabled || body == null || !EnsureResolved())
        {
            return false;
        }

        Rigidbody rigidbody = body.Rigidbody;
        if (rigidbody == null || rigidbody.isKinematic)
        {
            return false;
        }

        Player? player = body.Player;
        return player != null && player.Role == PlayerRole.Goalie;
    }

    public static Vector3 ClampHorizontal(Vector3 velocity)
    {
        float maxSpeed = Mathf.Max(0f, ServerConfigManager.GoalieSpeedCap.MaxSpeed);
        Vector3 horizontal = new(velocity.x, 0f, velocity.z);
        if (horizontal.sqrMagnitude <= maxSpeed * maxSpeed)
        {
            return velocity;
        }

        horizontal = horizontal.normalized * maxSpeed;
        return new Vector3(horizontal.x, velocity.y, horizontal.z);
    }

    public static void ClampBody(PlayerBody body)
    {
        if (!Applies(body))
        {
            return;
        }

        body.Rigidbody.linearVelocity = ClampHorizontal(body.Rigidbody.linearVelocity);

        if (NetworkManager.Singleton != null && NetworkManager.Singleton.IsServer && body.Movement != null)
        {
            _setSpeed!(body, body.Movement.Speed);
        }
    }

    public static void CompensateDash(PlayerBody body, float staminaBefore, Vector3 direction)
    {
        if (body.Stamina >= staminaBefore || !Applies(body))
        {
            return;
        }

        Vector3 dashVelocity = direction * _dashVelocity!(body);
        Vector3 velocityBeforeDash = body.Rigidbody.linearVelocity + dashVelocity;
        Vector3 compensatedVelocity = ClampHorizontal(velocityBeforeDash) - dashVelocity;
        body.Rigidbody.linearVelocity = ClampHorizontal(compensatedVelocity);
    }
}
