namespace AscNet.Logging
{
    public class ThreadSafeStreamWriter : IDisposable
    {
        private abstract record WriterState
        {
            public sealed record Open(StreamWriter Writer) : WriterState;

            public sealed record Closed : WriterState
            {
                public static readonly Closed Instance = new();
            }
        }

        private static readonly Lazy<ThreadSafeStreamWriter> LazyInstance = new(
            static () => new ThreadSafeStreamWriter(),
            LazyThreadSafetyMode.ExecutionAndPublication);

        // TODO: add support for configuring
        private readonly string _logFilePath = "log.log";

        private readonly object _lock = new();

        private WriterState _state;

        private ThreadSafeStreamWriter()
        {
            _state = new WriterState.Open(new StreamWriter(_logFilePath, true));
        }

        public static ThreadSafeStreamWriter Instance => LazyInstance.Value;

        internal static void DisposeIfCreated()
        {
            if (LazyInstance.IsValueCreated)
                LazyInstance.Value.Dispose();
        }

        public void AppendLine(string line)
        {
            lock (_lock)
            {
                if (_state is WriterState.Open open)
                {
                    open.Writer.WriteLine(line);
                }
            }
        }

        protected virtual void Dispose(bool disposing)
        {
            StreamWriter? writerToDispose = null;
            lock (_lock)
            {
                if (_state is not WriterState.Open open)
                    return;

                _state = WriterState.Closed.Instance;
                if (disposing)
                    writerToDispose = open.Writer;
            }

            if (writerToDispose is not null)
            {
                writerToDispose.Flush();
                writerToDispose.Close();
                writerToDispose.Dispose();
            }
        }

        public void Dispose()
        {
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }
    }
}
