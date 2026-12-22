using System.Security.Cryptography;
using AscNet.Common.Util;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Bson.Serialization.Attributes;

namespace AscNet.Common.Database
{
#pragma warning disable CS8618 // Non-nullable field must contain a non-null value when exiting constructor. Consider declaring as nullable.
    [BsonIgnoreExtraElements]
    public class Account
    {
        public static IMongoCollection<Account> collection = Common.db.GetCollection<Account>("accounts");
        private static IMongoCollection<BsonDocument> counters = Common.db.GetCollection<BsonDocument>("account_counters");
        private static IMongoCollection<BsonDocument> androidSettings = Common.db.GetCollection<BsonDocument>("android_settings");

        public static Account? FromUID(long uid)
        {
            return collection.AsQueryable().FirstOrDefault(x => x.Uid == uid) is { DeletionPending: false } account ? account : null;
        }

        public static Account? FromToken(string token)
        {
            return collection.AsQueryable().FirstOrDefault(x => x.Token == token) is { DeletionPending: false } account ? account : null;
        }

        public static Account? FromUsername(string username)
        {
            return collection.AsQueryable().FirstOrDefault(x => x.Username == username) is { DeletionPending: false } account ? account : null;
        }

        public static List<string> Usernames()
        {
            return collection.AsQueryable().Select(x => x.Username).ToList();
        }

        public static Account? AndroidSelectedAccount()
        {
            BsonDocument? setting = androidSettings.Find(new BsonDocument("_id", "selected_account")).FirstOrDefault();
            return setting is not null && setting.TryGetValue("uid", out BsonValue uid) && (uid.IsInt64 || uid.IsInt32)
                ? FromUID(uid.ToInt64())
                : null;
        }

        public static Account? FromUsername(string username, string password)
        {
            Account? account = FromUsername(username);
            if (account is null || !PasswordHasher.Verify(password, account.Password, out bool needsRehash))
                return null;

            if (needsRehash)
            {
                string upgradedHash = PasswordHasher.Hash(password);
                FilterDefinition<Account> filter = Builders<Account>.Filter.And(
                    Builders<Account>.Filter.Eq(x => x.Id, account.Id),
                    Builders<Account>.Filter.Eq(x => x.Password, account.Password));
                collection.UpdateOne(filter, Builders<Account>.Update.Set(x => x.Password, upgradedHash));
                account.Password = upgradedHash;
            }

            return account;
        }

        /// <exception cref="ArgumentException"></exception>
        public static Account Create(string username, string password)
        {
            if (collection.Find(x => x.Username == username).Any())
                throw new ArgumentException("Username is already registered!", nameof(username));

            string passwordHash = PasswordHasher.Hash(password);
            string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

            const int maxAttempts = 8;
            for (int attempt = 1; ; attempt++)
            {
                Account account = new()
                {
                    Uid = AllocateUid(),
                    Username = username,
                    Password = passwordHash,
                    Token = token
                };

                try
                {
                    collection.InsertOne(account);
                    return account;
                }
                catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
                {
                    if (IsDuplicateUsername(ex, username))
                        throw new ArgumentException("Username is already registered!", nameof(username));

                    if (attempt >= maxAttempts)
                        throw;

                    SyncCounterToMaxUid();
                }
            }
        }

        /// <summary>The next free player uid (also used when the database tool brings in a player from another install).</summary>
        public static long AllocateUid()
        {
            FilterDefinition<BsonDocument> filter = Builders<BsonDocument>.Filter.Eq("_id", "account_uid");
            BsonDocument? counter = counters.FindOneAndUpdate(
                filter,
                Builders<BsonDocument>.Update.Inc("sequence", 1L),
                new FindOneAndUpdateOptions<BsonDocument> { ReturnDocument = ReturnDocument.After });
            if (counter is not null)
                return counter["sequence"].ToInt64();

            SyncCounterToMaxUid();
            counter = counters.FindOneAndUpdate(
                filter,
                Builders<BsonDocument>.Update.Inc("sequence", 1L),
                new FindOneAndUpdateOptions<BsonDocument> { ReturnDocument = ReturnDocument.After });
            return counter["sequence"].ToInt64();
        }

        private static void SyncCounterToMaxUid()
        {
            long currentMax = collection.Find(FilterDefinition<Account>.Empty)
                .SortByDescending(x => x.Uid)
                .Project(x => x.Uid)
                .FirstOrDefault();
            FilterDefinition<BsonDocument> filter = Builders<BsonDocument>.Filter.Eq("_id", "account_uid");
            try
            {
                counters.UpdateOne(
                    filter,
                    Builders<BsonDocument>.Update.Max("sequence", currentMax),
                    new UpdateOptions { IsUpsert = true });
            }
            catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
            {
                // Another allocator initialized the counter concurrently.
            }
        }

        private static bool IsDuplicateUsername(MongoWriteException ex, string username)
        {
            return ex.WriteError.Message?.Contains("accounts_username", StringComparison.Ordinal) == true
                || collection.Find(x => x.Username == username).Any();
        }

        [BsonElement("deletion_pending")]
        [BsonIgnoreIfDefault]
        public bool DeletionPending { get; set; }

        [BsonId]
        public ObjectId Id { get; set; }

        [BsonElement("uid")]
        [BsonRequired]
        public long Uid { get; set; }

        [BsonElement("username")]
        [BsonRequired]
        public string Username { get; set; }

        [BsonElement("password")]
        [BsonRequired]
        public string Password { get; set; }

        [BsonElement("token")]
        [BsonRequired]
        public string Token { get; set; }
    }
}
