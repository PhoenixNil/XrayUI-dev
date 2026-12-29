using System;
using System.Collections.Generic;

namespace XrayUI.Models
{
    /// <summary>
    /// The refresh intervals on offer and when a refresh is due. Pure, so the timer, the edit UI and
    /// the tests share it.
    /// </summary>
    public static class SubscriptionRefreshSchedule
    {
        private static readonly int[] Intervals = [0, 60, 360, 720, 1440];

        public static IReadOnlyList<int> AllowedIntervalsMinutes => Intervals;

        public static int NormalizeInterval(int minutes) =>
            Intervals[GetIndex(minutes)];

        // The first choice (disabled) also handles unsupported values from older settings.
        public static int GetIndex(int minutes) =>
            Math.Max(0, Array.IndexOf(Intervals, minutes));

        public static int GetIntervalAt(int index) =>
            (uint)index < (uint)Intervals.Length ? Intervals[index] : 0;

        /// <summary>Goes through <see cref="GetNextRefreshAt"/>, so the two can't disagree on the
        /// boundary.</summary>
        public static bool IsDue(
            int intervalMinutes,
            DateTimeOffset? lastRefreshAttempt,
            DateTimeOffset now) =>
            GetNextRefreshAt(intervalMinutes, lastRefreshAttempt) is { } next && next <= now;

        /// <summary>The instant <see cref="IsDue"/> starts returning true; null when no schedule
        /// is enabled or none has been anchored yet.</summary>
        public static DateTimeOffset? GetNextRefreshAt(
            int intervalMinutes,
            DateTimeOffset? lastRefreshAttempt)
        {
            var normalized = NormalizeInterval(intervalMinutes);
            return normalized > 0 ? lastRefreshAttempt?.AddMinutes(normalized) : null;
        }
    }
}
