namespace CronRadar
{
    /// <summary>
    /// Values for how a schedule that restricts both day-of-month and day-of-week is evaluated.
    /// </summary>
    public static class DayMatching
    {
        /// <summary>A day matches when either field matches (Vixie cron).</summary>
        public const string Either = "either";

        /// <summary>A day matches only when both fields match.</summary>
        public const string Both = "both";
    }
}
