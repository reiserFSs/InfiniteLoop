using System.Runtime.CompilerServices;
using Config.Net;
using MongoDB.Bson.Serialization.Conventions;
using MongoDB.Driver;
using AscNet.Common.Database;

namespace AscNet.Common
{
    internal static class BsonConventionBootstrap
    {
        // Register before any AscNet type can be serialized or mapped, even before Common.config/db is touched.
#pragma warning disable CA2255
        [ModuleInitializer]
#pragma warning restore CA2255
        internal static void RegisterConventions()
        {
            ConventionRegistry.Register("AscNetIgnoreExtraElements",
                new ConventionPack
                {
                    new IgnoreExtraElementsConvention(true),
                    new AscNetSparseBsonConvention()
                },
                type => type.Namespace?.StartsWith("AscNet", StringComparison.Ordinal) == true);
        }
    }

    public static class Common
    {
        public static readonly IConfig config;
        private static readonly MongoClient mongoClient;
        public static readonly IMongoDatabase db;

        static Common()
        {
            config = new ConfigurationBuilder<IConfig>().UseJsonFile("Configs/config.json").Build();
            
            string? androidPasswordFile = Environment.GetEnvironmentVariable("ASCNET_ANDROID_MONGO_PASSWORD_FILE");
            mongoClient = new(
               new MongoClientSettings
               {
                   Server = new MongoServerAddress(config.Database.Host, config.Database.Port),
                   ServerSelectionTimeout = TimeSpan.FromSeconds(2),
                   ClusterConfigurator = MongoCommandMetrics.Configure,
                   Credential = string.IsNullOrEmpty(androidPasswordFile) ? null
                       : MongoCredential.CreateCredential(config.Database.Name, "cradle_local",
                           File.ReadAllText(androidPasswordFile).Trim())
               }
           );
           db = mongoClient.GetDatabase(config.Database.Name);
        }

        /*
        public static void DumpTables()
        {
            IEnumerable<Type> tableTypes = Assembly.GetAssembly(typeof(Table.V2.client.activity.ActivityGroupTable))!.GetTypes().Where(t => typeof(ITable).IsAssignableFrom(t));
            string baseSavePath = "/PGR_Data/";

            Console.WriteLine($"Found {tableTypes.Count()} types!");
            foreach (Type type in tableTypes)
            {
                try
                {
                    object? values = typeof(TableReaderV2).GetMethod("Parse")?.MakeGenericMethod(type).Invoke(null, null);
                    if (values is not null)
                    {
                        // this will create the folder on ur drive root sorry
                        string savePath = baseSavePath + string.Join("/", type.FullName!.Split(".").Skip(3));
                        if (!Directory.Exists(Path.GetDirectoryName(savePath)))
                            Directory.CreateDirectory(Path.GetDirectoryName(savePath)!);
                        File.WriteAllText(new string(savePath.Take(savePath.Length - 5).ToArray()) + ".json", JsonConvert.SerializeObject(values, Formatting.Indented));
                        Console.WriteLine(type.FullName);
                    }

                }
                catch (Exception ex)
                {
                    Console.WriteLine($"{type.FullName} failed!, {ex.Message}");
                }
            }
        }
        */
    }

    public class ServerCodeException : Exception
    {
        public int Code { get; set; }

        public ServerCodeException(string message, int code)
            : base(message)
        {
            Code = code;
        }
    }
}
