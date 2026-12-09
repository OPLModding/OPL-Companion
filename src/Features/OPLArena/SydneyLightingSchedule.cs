using System;

namespace OPLServerBanners.OPLArena;

internal static class SydneyLightingSchedule
{
    internal static float IntensityFraction(float intensity)
    {
        return Math.Max(0f, Math.Min(500f, intensity)) / 500f;
    }

    internal static float ReflectionSmoothness(float selected, float intensity)
    {
        float amount = IntensityFraction(intensity);
        return selected + (Math.Min(selected, 0.65f) - selected) * amount;
    }

    internal static float NormalizeThreshold(float threshold)
    {
        // The old 90-degree test setting also activates TLAN's night shadow
        // key all day. Preserve normal twilight settings, repair that override.
        return threshold >= 85f ? 3f : threshold;
    }

    internal static float SunElevation(float hours)
    {
        double height = Math.Sin((hours - 6d) / 12d * Math.PI);
        return (float)(Math.Asin(Math.Max(-1d, Math.Min(1d, height))) * 180d / Math.PI);
    }

    internal static bool ShouldEnable(float elevation, float threshold, float hysteresis, bool? previous)
    {
        float offThreshold = threshold + Math.Max(0f, hysteresis);
        if (elevation <= threshold) return true;
        if (elevation >= offThreshold) return false;
        return previous ?? elevation <= (threshold + offThreshold) * 0.5f;
    }
}
