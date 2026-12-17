using System;

namespace UnityLeanMcp.Mcp;

internal static class AdaptiveBackoff
{
    public static int CalculateDelayMs(int iteration, int maxIntervalMs)
    {
        int delay = iteration switch
        {
            0 => 10,
            1 => 25,
            2 => 50,
            3 => 100,
            4 => 250,
            _ => maxIntervalMs
        };

        return Math.Min(delay, Math.Max(0, maxIntervalMs));
    }
}
