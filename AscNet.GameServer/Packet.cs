using System.Reflection;
using AscNet.Logging;
using MessagePack;

namespace AscNet.GameServer
{
#pragma warning disable CS8618 // Non-nullable field must contain a non-null value when exiting constructor. Consider declaring as nullable.
    [MessagePackObject(false)]
    public class Packet
    {
        public static readonly MessagePackSerializerOptions InboundOptions = MessagePackSerializerOptions.Standard
            .WithCompression(MessagePackCompression.Lz4Block)
            .WithSecurity(MessagePackSecurity.UntrustedData.WithMaximumDecompressedSize(64 * 1024 * 1024));

        public static readonly MessagePackSerializerOptions PreLoginInboundOptions = MessagePackSerializerOptions.Standard
            .WithCompression(MessagePackCompression.Lz4Block)
            .WithSecurity(MessagePackSecurity.UntrustedData.WithMaximumDecompressedSize(64 * 1024));

        // CS.XFightNetwork sends plain uncompressed MessagePack without HaruCrypt or LZ4.
        public static readonly MessagePackSerializerOptions PlaintextInboundOptions = MessagePackSerializerOptions.Standard
            .WithCompression(MessagePackCompression.None)
            .WithSecurity(MessagePackSecurity.UntrustedData.WithMaximumDecompressedSize(64 * 1024 * 1024));

        public static readonly MessagePackSerializerOptions PreLoginPlaintextInboundOptions = MessagePackSerializerOptions.Standard
            .WithCompression(MessagePackCompression.None)
            .WithSecurity(MessagePackSecurity.UntrustedData.WithMaximumDecompressedSize(64 * 1024));

        [Key(0)]
        public int No;

        [Key(1)]
        public ContentType Type;

        [Key(2)]
        public byte[] Content;

        [IgnoreMember]
        internal int ContentLength = -1;

        [IgnoreMember]
        internal bool ContentPooled;

        internal int EffectiveContentLength => ContentLength >= 0 ? ContentLength : (Content?.Length ?? 0);

        internal void ReleasePooledContent()
        {
            if (ContentPooled && Content is not null)
            {
                byte[] buf = Content;
                Content = null!;
                ContentPooled = false;
                ContentLength = -1;
                System.Buffers.ArrayPool<byte>.Shared.Return(buf);
            }
        }

        public enum ContentType
        {
            Request,
            Response,
            Push,
            Exception
        }

        [MessagePackObject(false)]
        public class Request
        {
            [Key(0)]
            public int Id;

            [Key(1)]
            public string Name;

            [Key(2)]
            public byte[] Content;

            [IgnoreMember]
            private object? _cachedDeserialized;

            [IgnoreMember]
            private Type? _cachedDeserializedType;

            public T Deserialize<T>() => Deserialize<T>(InboundOptions);

            public T Deserialize<T>(MessagePackSerializerOptions options)
            {
                if (_cachedDeserializedType == typeof(T) && ReferenceEquals(options, InboundOptions))
                    return (T)_cachedDeserialized!;

                // XMessagePack encodes an empty Lua table {} as nil (0xC0) or empty bytes; return a fresh DTO instead of null/throwing.
                bool isEmptyOrNil = Content is null || Content.Length == 0 || (Content.Length == 1 && Content[0] == 0xC0);
                T value;
                if (isEmptyOrNil && TryCreateDefault<T>(out T fallback))
                {
                    value = fallback;
                }
                else
                {
                    value = MessagePackSerializer.Deserialize<T>(Content, options);
                    if (value is null && TryCreateDefault<T>(out T created))
                        value = created;
                }
                if (ReferenceEquals(options, InboundOptions))
                {
                    _cachedDeserialized = value;
                    _cachedDeserializedType = typeof(T);
                }
                return value;
            }

            private static bool TryCreateDefault<T>(out T value)
            {
                if (DefaultDtoFactory<T>.Create is { } create)
                {
                    value = create();
                    return true;
                }
                value = default!;
                return false;
            }

            private static class DefaultDtoFactory<T>
            {
                internal static readonly Func<T>? Create = Build();

                private static Func<T>? Build()
                {
                    System.Type type = typeof(T);
                    if (!type.IsClass || type.IsAbstract || type == typeof(string) || type.IsArray)
                        return null;
                    ConstructorInfo? ctor = type.GetConstructor(System.Type.EmptyTypes);
                    if (ctor is null)
                        return null;
                    return System.Linq.Expressions.Expression.Lambda<Func<T>>(
                        System.Linq.Expressions.Expression.New(ctor)).Compile();
                }
            }
        }

        [MessagePackObject(false)]
        public class Response
        {
            [Key(0)]
            public int Id;

            [Key(1)]
            public string Name;

            [Key(2)]
            public byte[] Content;
        }

        [MessagePackObject(false)]
        public class Push
        {
            [Key(0)]
            public string Name;

            [Key(1)]
            public byte[] Content;
        }

        [MessagePackObject(false)]
        public class Exception
        {
            [Key(0)]
            public int Id;

            [Key(1)]
            public int Code;

            [Key(2)]
            public string Message;
        }
    }
#pragma warning restore CS8618 // Non-nullable field must contain a non-null value when exiting constructor. Consider declaring as nullable.

    [AttributeUsage(AttributeTargets.Method)]
    public class RequestPacketHandler : Attribute
    {
        public string Name { get; }

        public RequestPacketHandler(string name)
        {
            Name = name;
        }
    }

    public delegate void RequestPacketHandlerDelegate(Session session, Packet.Request packet);

    public static class PacketFactory
    {
        public static readonly Dictionary<string, RequestPacketHandlerDelegate> ReqHandlers = new();

        // TODO: Configure based on session?
        static readonly Logger log = new(typeof(PacketFactory), LogLevel.DEBUG, LogLevel.DEBUG);

        public static void LoadPacketHandlers()
        {
            log.LogLevelColor[LogLevel.INFO] = ConsoleColor.White;
            LoadRequestPacketHandlers();
        }

        private static readonly Lazy<(string Name, RequestPacketHandlerDelegate Handler)[]> DiscoveredHandlers = new(DiscoverRequestPacketHandlers);

        private static (string Name, RequestPacketHandlerDelegate Handler)[] DiscoverRequestPacketHandlers()
        {
            List<(string Name, RequestPacketHandlerDelegate Handler)> list = new();
            HashSet<string> seen = new(StringComparer.Ordinal);
            Type[] types = Assembly.GetExecutingAssembly().GetTypes();
            for (int i = 0; i < types.Length; i++)
            {
                Type t = types[i];
                if (!t.IsClass || t.IsNested || t.Namespace is null
                    || !t.Namespace.StartsWith("AscNet.GameServer.Handlers", StringComparison.Ordinal)
                    || t.IsDefined(typeof(MessagePackObjectAttribute), inherit: false))
                    continue;

                MethodInfo[] methods = t.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                for (int j = 0; j < methods.Length; j++)
                {
                    MethodInfo method = methods[j];
                    RequestPacketHandler? attr = method.GetCustomAttribute<RequestPacketHandler>(false);
                    if (attr == null || !seen.Add(attr.Name))
                        continue;
                    list.Add((attr.Name, (RequestPacketHandlerDelegate)Delegate.CreateDelegate(typeof(RequestPacketHandlerDelegate), method)));
                }
            }
            return list.ToArray();
        }

        private static void LoadRequestPacketHandlers()
        {
            (string Name, RequestPacketHandlerDelegate Handler)[] discovered = DiscoveredHandlers.Value;
            if (ReqHandlers.Count == discovered.Length)
                return;

            log.Info("Loading Packet Handlers...");
            for (int i = 0; i < discovered.Length; i++)
            {
                (string name, RequestPacketHandlerDelegate handler) = discovered[i];
                ReqHandlers.TryAdd(name, handler);
            }
            log.Info("Finished loading packet handlers");
        }

        public static RequestPacketHandlerDelegate? GetRequestPacketHandler(string name)
        {
            ReqHandlers.TryGetValue(name, out RequestPacketHandlerDelegate? handler);
            return handler;
        }
    }
}
