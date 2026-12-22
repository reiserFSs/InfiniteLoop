namespace AscNet.Common.Database.Transfer
{
    /// <summary>
    /// Keeps the game closed while the database tool writes. A write only starts when nobody is connected, because a live
    /// session would save its in-memory copy over the change. After an import or restore the game stays closed until the
    /// server restarts, so nothing plays against caches that no longer match the database.
    /// </summary>
    public static class DbMaintenance
    {
        private static int writers;
        private static volatile bool restartRequired;
        private static readonly object Gate = new();

        public static bool BlocksGame => Volatile.Read(ref writers) > 0 || restartRequired;

        public static bool RestartRequired => restartRequired;

        public static void RequireRestart() => restartRequired = true;

        /// <summary>
        /// Closes the game for one write when <paramref name="activeSessions"/> reports nobody connected once the game is
        /// closed; null when someone is playing.
        /// </summary>
        public static IDisposable? TryBegin(Func<int> activeSessions)
        {
            lock (Gate)
            {
                Interlocked.Increment(ref writers);
                // Checked after closing the game, so a connection that slipped in before is still seen.
                if (activeSessions() == 0)
                    return new Release();
                Interlocked.Decrement(ref writers);
                return null;
            }
        }

        private sealed class Release : IDisposable
        {
            private int disposed;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) == 0)
                    Interlocked.Decrement(ref writers);
            }
        }
    }
}
