using System.Threading.Channels;

namespace AscNet.Logging
{
    public class Logger : ILogger
    {
        private const int LogChannelCapacity = 8192;

        private sealed record ConsoleTarget(ConsoleColor Color);
        private sealed record FileTarget(string LoggerNamespace);

        private static readonly ConsoleTarget[] CachedConsoleTargets = Enumerable.Range(0, 16)
            .Select(c => new ConsoleTarget((ConsoleColor)c))
            .ToArray();

        private static ConsoleTarget GetConsoleTarget(ConsoleColor color)
        {
            uint idx = (uint)color;
            return idx < (uint)CachedConsoleTargets.Length ? CachedConsoleTargets[idx] : new ConsoleTarget(color);
        }

        private abstract record LogWorkItem
        {
            public sealed record Write(
                DateTime Timestamp,
                LogLevel Level,
                string LoggerName,
                string? MemberName,
                string Message,
                ConsoleTarget? Console,
                FileTarget? File) : LogWorkItem;

            public sealed record Flush(TaskCompletionSource Signal) : LogWorkItem;
        }

        private abstract record LoggerState
        {
            public sealed record Active(Type? LoggerType) : LoggerState;

            public sealed record Disposed : LoggerState
            {
                public static readonly Disposed Instance = new();
            }
        }

        private static readonly Channel<LogWorkItem> LogChannel = Channel.CreateBounded<LogWorkItem>(
            new BoundedChannelOptions(LogChannelCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait
            });

        private static readonly Task WriterTask;

        static Logger()
        {
            WriterTask = Task.Run(ProcessQueueAsync);
            AppDomain.CurrentDomain.ProcessExit += static (_, _) => DrainOnExit();
        }

        private static async Task ProcessQueueAsync()
        {
            ChannelReader<LogWorkItem> reader = LogChannel.Reader;
            while (await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (reader.TryRead(out LogWorkItem? item))
                {
                    switch (item)
                    {
                        case LogWorkItem.Flush(var signal):
                            signal.TrySetResult();
                            break;

                        case LogWorkItem.Write entry:
                            WriteEntry(entry);
                            break;
                    }
                }
            }
        }

        private static void WriteEntry(LogWorkItem.Write entry)
        {
            try
            {
                string prefixedMessage = !string.IsNullOrWhiteSpace(entry.MemberName)
                    ? $"[{entry.MemberName}][{entry.LoggerName}]: {entry.Message}"
                    : $"[{entry.LoggerName}]: {entry.Message}";

                if (entry.Console is { } console)
                {
                    string line = $"[{entry.Timestamp:HH:mm:ss.fff}][{entry.Level}]{prefixedMessage}";
                    if (Console.IsOutputRedirected)
                    {
                        Console.WriteLine(line);
                    }
                    else
                    {
                        Console.ForegroundColor = console.Color;
                        Console.WriteLine(line);
                        Console.ResetColor();
                    }
                }

                if (entry.File is { } file)
                {
                    ThreadSafeStreamWriter.Instance.AppendLine(
                        $"[{entry.Timestamp:dd.MM.yyyy HH:mm:ss.fff}][{file.LoggerNamespace}][{entry.LoggerName}][{entry.Level}]{prefixedMessage}");
                }
            }
            catch
            {
                // Never let a transient console/file I/O error terminate the background log consumer.
            }
        }

        public static void Flush()
        {
            if (WriterTask.IsCompleted)
                return;

            TaskCompletionSource signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));
                LogChannel.Writer.WriteAsync(new LogWorkItem.Flush(signal), cts.Token).AsTask().GetAwaiter().GetResult();
                signal.Task.Wait(TimeSpan.FromSeconds(5));
            }
            catch (ChannelClosedException)
            {
                WriterTask.Wait(TimeSpan.FromSeconds(5));
            }
            catch (OperationCanceledException)
            {
            }
        }

        private static void DrainOnExit()
        {
            LogChannel.Writer.TryComplete();
            try
            {
                WriterTask.Wait(TimeSpan.FromSeconds(5));
            }
            catch
            {
            }

            ThreadSafeStreamWriter.DisposeIfCreated();
        }

        #region Members

        private readonly string _logFilePath = "log.log";
        private readonly string _loggerName = "DefaultLogger";
        private readonly LogLevel _logLevel = LogLevel.ALL;
        private readonly LogLevel _fileLogLevel = LogLevel.ALL;
        private LoggerState _state = new LoggerState.Active(null);
        private FileTarget? _cachedFileTarget;

        #endregion

        #region Instantiation

        public Dictionary<LogLevel, ConsoleColor> LogLevelColor { get; set; } = new Dictionary<LogLevel, ConsoleColor>()
        {
            { LogLevel.FATAL , ConsoleColor.DarkRed },
            { LogLevel.ERROR , ConsoleColor.Red },
            { LogLevel.WARN , ConsoleColor.Yellow },
            { LogLevel.INFO , ConsoleColor.Green },
            { LogLevel.DEBUG , ConsoleColor.Magenta }
        };

        public Logger(string logFilePath)
        {
            _logFilePath = logFilePath;
        }

        public Logger(string logFilePath, LogLevel logLevel) : this(logFilePath) => _logLevel = logLevel;

        public Logger(Type loggerType, string logFilePath, LogLevel logLevel) : this(logFilePath, logLevel)
        {
            _state = new LoggerState.Active(loggerType);
            _loggerName = (loggerType.Namespace ?? throw new ArgumentException("The logger type must have a namespace.", nameof(loggerType))).RemoveBefore('.');
        }

        public Logger(Type loggerType, LogLevel logLevel, LogLevel fileLogLevel)
        {
            _logLevel = logLevel;
            _fileLogLevel = fileLogLevel;
            _state = new LoggerState.Active(loggerType);
            _loggerName = loggerType.Name;
        }

        public Logger(Type loggerType, string loggerName, LogLevel logLevel, LogLevel fileLogLevel)
        {
            _logLevel = logLevel;
            _fileLogLevel = fileLogLevel;
            _state = new LoggerState.Active(loggerType);
            _loggerName = loggerName;
        }

        #endregion

        #region Methods

        public void Debug(string? message, string? memberName = "")
        {
            if (!string.IsNullOrWhiteSpace(message))
            {
                Append(message, memberName, LogLevel.DEBUG);
            }
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        public void Error(string? message, Exception? ex = null, string? memberName = "")
        {
            if (!string.IsNullOrWhiteSpace(message))
            {
                if (ex == null)
                {
                    Append(message, memberName, LogLevel.ERROR);
                }
                else
                {
                    Append(message + Environment.NewLine + ex.Message + Environment.NewLine + ex.StackTrace, memberName,
                        LogLevel.ERROR);
                }
            }
        }

        public void Fatal(string? message, Exception? ex = null, string? memberName = "")
        {
            if (!string.IsNullOrWhiteSpace(message))
            {
                if (ex == null)
                {
                    Append(message, memberName, LogLevel.FATAL);
                }
                else
                {
                    Append(message + Environment.NewLine + ex.Message + Environment.NewLine + ex.StackTrace, memberName,
                        LogLevel.FATAL);
                }
            }
        }

        public void Info(string? message, string? memberName = "")
        {
            if (!string.IsNullOrWhiteSpace(message))
            {
                Append(message, memberName, LogLevel.INFO);
            }
        }

        public void Trace(string message, Exception ex)
        {
            // TODO
            throw new NotImplementedException();
        }

        public void Warn(string? message, Exception? ex = null, string? memberName = "")
        {
            if (!string.IsNullOrWhiteSpace(message))
            {
                if (ex == null)
                {
                    Append(message, memberName, LogLevel.WARN);
                }
                else
                {
                    Append(message + Environment.NewLine + ex.Message + Environment.NewLine + ex.StackTrace, memberName,
                        LogLevel.WARN);
                }
            }
        }

        protected virtual void Dispose(bool disposing)
        {
            if (Interlocked.Exchange(ref _state, LoggerState.Disposed.Instance) is LoggerState.Disposed)
                return;

            // Process-wide ThreadSafeStreamWriter.Instance is shared across all loggers and closed only on process exit.
            if (disposing)
            {
                Flush();
            }
        }

        public bool IsEnabled(LogLevel logLevel) =>
            Volatile.Read(ref _state) is LoggerState.Active
            && (logLevel <= _logLevel || (EnableFileLogging && logLevel <= _fileLogLevel));

        private void Append(string message, string? memberName, LogLevel logLevel)
        {
            if (Volatile.Read(ref _state) is not LoggerState.Active active)
                return;

            bool writeConsole = logLevel <= _logLevel;
            bool writeFile = EnableFileLogging && logLevel <= _fileLogLevel;
            if (!writeConsole && !writeFile)
                return;

            ConsoleTarget? console = writeConsole
                ? GetConsoleTarget(LogLevelColor.TryGetValue(logLevel, out ConsoleColor configured)
                    ? configured
                    : ConsoleColor.Gray)
                : null;

            FileTarget? file = null;
            if (writeFile)
            {
                file = _cachedFileTarget;
                if (file is null)
                {
                    string loggerNamespace = active.LoggerType?.Namespace
                        ?? throw new InvalidOperationException("File logging requires a logger type with a namespace.");
                    file = new FileTarget(loggerNamespace);
                    _cachedFileTarget = file;
                }
            }

            LogChannel.Writer.TryWrite(new LogWorkItem.Write(
                DateTime.Now,
                logLevel,
                _loggerName,
                memberName,
                message,
                console,
                file));
        }

        public static bool EnableFileLogging { get; set; } = Environment.GetEnvironmentVariable("ASCNET_FILE_LOG") == "1";

        #endregion
    }

}
