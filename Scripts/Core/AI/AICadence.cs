namespace Core.AI
{
    /// <summary>
    /// ENGINE: staggered cadences. Work done for every country (or any id) once per period is spread over the
    /// period's hours by id, so no single hour carries all of it: with a period of N days, an id runs on the days
    /// where day mod N == id mod N, at the hour (id / N) mod 24. A daily cadence (N = 1) is hour id mod 24.
    /// Deterministic: the same id, day and hour always give the same answer, on every client.
    /// </summary>
    public static class AICadence
    {
        /// <summary>Whether the id's turn falls on this day and hour, for a cadence of every <paramref name="days"/> days.</summary>
        public static bool IsDue(int id, int day, int hour, int days = 1)
        {
            if (days < 1) days = 1;
            return id % days == day % days && id / days % 24 == hour;
        }

        /// <summary>Whether the id's turn falls on this hour, for a daily cadence (hour = id mod 24).</summary>
        public static bool IsDueDaily(int id, int hour) => id % 24 == hour;
    }
}
