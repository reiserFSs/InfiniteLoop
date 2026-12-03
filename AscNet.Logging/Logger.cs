using System.Threading.Channels;

namespace AscNet.Logging
{
    public class Logger : ILogger
    {
        private const int LogChannelCapacity = 8192;

        private readonly struct LogEntry
        {
            public readonly DateTime Timestamp;
            public readonly LogLevel Level;
            public readonly ConsoleColor Color;
            public readonly string LoggerName;
            public readonly string? MemberName;
            public readonly string? LoggerNamespace;
            public readonly string Message;
            public readonly bool WriteConsole;
            public readonly bool WriteFile;
            public readonly TaskCompletionSource? FlushSignal;

            public LogEntry(
                DateTime timestamp,
                LogLevel level,
                ConsoleColor color,
                string loggerName,
                string? memberName,
                string? loggerNamespace,
                string message,
                bool writeConsole,
                bool writeFile)
            {
                Timestamp = timestamp;
                Level = level;
                Color = color;
                LoggerName = loggerName;
                MemberName = memberName;
                LoggerNamespace = loggerNamespace;
                Message = message;
                WriteConsole = writeConsole;
                WriteFile = writeFile;
                FlushSignal = null;
            }

            private LogEntry(TaskCompletionSource flushSignal)
            {
                Timestamp = default;
                Level = default;
                Color = default;
                LoggerName = string.Empty;
                MemberName = null;
                LoggerNamespace = null;
                Message = string.Empty;
                WriteConsole = false;
                WriteFile = false;
                FlushSignal = flushSignal;
            }

            public static LogEntry CreateFlush(TaskCompletionSource signal) => new(signal);
        }

        private static readonly Channel<LogEntry> LogChannel = Channel.CreateBounded<LogEntry>(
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
            ChannelReader<LogEntry> reader = LogChannel.Reader;
            while (await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (reader.TryRead(out LogEntry entry))
                {
                    if (entry.FlushSignal is { } signal)
                    {
                        signal.TrySetResult();
                        continue;
                    }

                    try
                    {
                        string prefixedMessage = !string.IsNullOrWhiteSpace(entry.MemberName)
                            ? $"[{entry.MemberName}][{entry.LoggerName}]: {entry.Message}"
                            : $"[{entry.LoggerName}]: {entry.Message}";

                        if (entry.WriteConsole)
                        {
                            string line = $"[{entry.Timestamp:HH:mm:ss.fff}][{entry.Level}]{prefixedMessage}";
                            if (Console.IsOutputRedirected)
                            {
                                Console.WriteLine(line);
                            }
                            else
                            {
                                Console.ForegroundColor = entry.Color;
                                Console.WriteLine(line);
                                Console.ResetColor();
                            }
                        }

                        if (entry.WriteFile)
                        {
                            ThreadSafeStreamWriter.Instance.AppendLine(
                                $"[{entry.Timestamp:dd.MM.yyyy HH:mm:ss.fff}][{entry.LoggerNamespace}][{entry.LoggerName}][{entry.Level}]{prefixedMessage}");
                        }
                    }
                    catch
                    {
                        // Never let a transient console/file I/O error terminate the background log consumer.
                    }
                }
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
                LogChannel.Writer.WriteAsync(LogEntry.CreateFlush(signal), cts.Token).AsTask().GetAwaiter().GetResult();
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
        }

        #region Members

        private readonly string _logFilePath = "log.log";
        private readonly string _loggerName = "DefaultLogger";
        private readonly LogLevel _logLevel = LogLevel.ALL;
        private readonly LogLevel _fileLogLevel = LogLevel.ALL;
        private bool _disposed;
        private Type? _loggerType;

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
            _loggerType = loggerType;
            _loggerName = (loggerType.Namespace ?? throw new ArgumentException("The logger type must have a namespace.", nameof(loggerType))).RemoveBefore('.');
        }

        public Logger(Type loggerType, LogLevel logLevel, LogLevel fileLogLevel)
        {
            _logLevel = logLevel;
            _fileLogLevel = fileLogLevel;
            _loggerType = loggerType;
            _loggerName = loggerType.Name;
        }

        public Logger(Type loggerType, string loggerName, LogLevel logLevel, LogLevel fileLogLevel)
        {
            _logLevel = logLevel;
            _fileLogLevel = fileLogLevel;
            _loggerType = loggerType;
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
            if (!_disposed)
            {
                if (disposing)
                {
                    Flush();
                    if (EnableFileLogging)
                        ThreadSafeStreamWriter.Instance.Dispose();
                }

                _loggerType = null;
                _disposed = true;
            }
        }

        private void Append(string message, string? memberName, LogLevel logLevel)
        {
            bool writeConsole = logLevel <= _logLevel;
            bool writeFile = EnableFileLogging && logLevel <= _fileLogLevel;
            if (!writeConsole && !writeFile)
                return;

            string? loggerNamespace = writeFile
                ? (_loggerType ?? throw new InvalidOperationException("File logging requires a logger type that has not been disposed.")).Namespace
                : null;
            ConsoleColor color = writeConsole && LogLevelColor.TryGetValue(logLevel, out ConsoleColor configured)
                ? configured
                : ConsoleColor.Gray;

            LogChannel.Writer.TryWrite(new LogEntry(
                DateTime.Now,
                logLevel,
                color,
                _loggerName,
                memberName,
                loggerNamespace,
                message,
                writeConsole,
                writeFile));
        }

        public static bool EnableFileLogging { get; set; } = Environment.GetEnvironmentVariable("ASCNET_FILE_LOG") == "1";

        #endregion
    }

}
