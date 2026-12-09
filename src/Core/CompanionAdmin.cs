using HarmonyLib;
using UnityEngine;

namespace OPLServerBanners;

internal static class CompanionAdmin
{
    private static readonly AccessTools.FieldRef<AdminManager, ModerationListFile> Admins =
        AccessTools.FieldRefAccess<AdminManager, ModerationListFile>("adminSteamIds");

    private static AdminManager? manager;

    internal static bool IsListed(Player player)
    {
        if (!player || string.IsNullOrWhiteSpace(player.SteamId)) return false;
        if (!manager) manager = Object.FindFirstObjectByType<AdminManager>();
        return manager && Admins(manager)?.Contains(player.SteamId) == true;
    }
}
