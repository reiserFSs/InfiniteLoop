namespace AscNet.Common.Database
{
    /// <summary>
    /// A scope in which the player documents' saves (player, characters, inventory, stages, commander and Big World
    /// data) write nothing. The database tool works out what a bulk step would change by running the step itself on a
    /// player's loaded documents inside this scope, so its preview is exactly what applying it does, and nothing is stored.
    /// The scope follows the current call flow only (AsyncLocal), so other sessions keep saving as usual.
    /// </summary>
    public static class DryRun
    {
        private static readonly AsyncLocal<bool> active = new();

        /// <summary>True while a dry run is active on this call flow: saves return without writing.</summary>
        public static bool Active => active.Value;

        public static IDisposable Begin()
        {
            bool previous = active.Value;
            active.Value = true;
            return new Scope(previous);
        }

        private sealed class Scope(bool previous) : IDisposable
        {
            private bool disposed;

            public void Dispose()
            {
                if (disposed)
                    return;
                disposed = true;
                active.Value = previous;
            }
        }
    }
}
