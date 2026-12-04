using System.Diagnostics;

namespace TileDesk
{
    internal static class Clock
    {
        private static readonly double freq = Stopwatch.Frequency;
        private static readonly long t0 = Stopwatch.GetTimestamp();

        public static double Now => (Stopwatch.GetTimestamp() - t0) / freq;
        public static int NowMs => unchecked((int)((Stopwatch.GetTimestamp() - t0) * 1000L / (long)freq));
        public static bool Passed(int stampMs, int ms) => unchecked(NowMs - stampMs) >= ms;
    }
}
