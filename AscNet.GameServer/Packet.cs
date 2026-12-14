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

            public T Deserialize<T>()
            {
                if (_cachedDeserializedType == typeof(T))
                    return (T)_cachedDeserialized!;
                T value = MessagePackSerializer.Deserialize<T>(Content, InboundOptions);
                _cachedDeserialized = value;
                _cachedDeserializedType = typeof(T);
                return value;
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

        private static void LoadRequestPacketHandlers()
        {
            log.Info("Loading Packet Handlers...");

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
                    if (attr == null || ReqHandlers.ContainsKey(attr.Name))
                        continue;
                    ReqHandlers.Add(attr.Name, (RequestPacketHandlerDelegate)Delegate.CreateDelegate(typeof(RequestPacketHandlerDelegate), method));
                }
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
