using HarmonyLib;
using UnityEngine;

namespace OPLServerBanners;

internal static class GoalieSpeedCapPatches
{
    public static void ApplyPatches(Harmony harmony)
    {
        harmony.CreateClassProcessor(typeof(MovementFixedUpdatePatch)).Patch();
        harmony.CreateClassProcessor(typeof(PlayerBodyFixedUpdatePatch)).Patch();
        harmony.CreateClassProcessor(typeof(GoalieDashPatch)).Patch();
    }

    [HarmonyPatch(typeof(Movement), "FixedUpdate")]
    private static class MovementFixedUpdatePatch
    {
        [HarmonyPostfix]
        private static void Postfix(Movement __instance)
        {
            GoalieSpeedCapRuntime.ClampBody(__instance.GetComponent<PlayerBody>());
        }
    }

    [HarmonyPatch(typeof(PlayerBody), "FixedUpdate")]
    private static class PlayerBodyFixedUpdatePatch
    {
        [HarmonyPostfix]
        private static void Postfix(PlayerBody __instance)
        {
            GoalieSpeedCapRuntime.ClampBody(__instance);
        }
    }

    [HarmonyPatch(typeof(PlayerBody), "Dash")]
    private static class GoalieDashPatch
    {
        [HarmonyPrefix]
        private static void Prefix(PlayerBody __instance, out float __state)
        {
            __state = __instance.Stamina;
        }

        [HarmonyPostfix]
        private static void Postfix(PlayerBody __instance, float direction, float __state)
        {
            GoalieSpeedCapRuntime.CompensateDash(
                __instance,
                __state,
                direction * __instance.transform.right);
        }
    }

}
