using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using MongoDB.Bson;
using MongoDB.Driver;

namespace AscNet.Common.Database.Transfer
{
    /// <summary>One collection inside a database archive.</summary>
    public sealed class ArchiveCollection
    {
        public string Name { get; set; } = "";
        public long Count { get; set; }
        public long Bytes { get; set; }
        public string Sha256 { get; set; } = "";
        /// <summary>Index specifications other than <c>_id_</c>, as relaxed Extended JSON.</summary>
        public List<string> Indexes { get; set; } = new();
    }

    public sealed class ArchiveManifest
    {
        public string Format { get; set; } = DatabaseArchive.FormatName;
        public int Version { get; set; } = DatabaseArchive.FormatVersion;
        public DateTime CreatedUtc { get; set; }
        public string Database { get; set; } = "";
        /// <summary>Where the archive was made: <c>android</c>, <c>windows</c>, <c>macos</c> or <c>linux</c>.</summary>
        public string Platform { get; set; } = "";
        public string Reason { get; set; } = "";
        public List<ArchiveCollection> Collections { get; set; } = new();

        [JsonIgnore]
        public long DocumentCount => Collections.Sum(c => c.Count);
    }

    public sealed class ArchiveException : Exception
    {
        public ArchiveException(string message) : base(message) { }
        public ArchiveException(string message, Exception inner) : base(message, inner) { }
    }

    public sealed record ImportResult(ArchiveManifest Imported, string? BackupPath, IReadOnlyList<string> DroppedCollections);

    /// <summary>
    /// A portable copy of the whole game database: a zip with one raw BSON stream per collection (the mongodump layout)
    /// and a manifest written last with each stream's document count and SHA-256. The same file moves between the PC
    /// and Android servers. An import verifies everything before it writes, backs the current database up first, stages
    /// every collection under a temporary name and only then swaps them in, so a failed import changes nothing.
    /// </summary>
    public static class DatabaseArchive
    {
        public const string FormatName = "cradle-db-archive";
        public const int FormatVersion = 1;
        public const string Extension = ".ildb";
        public const string ManifestEntry = "manifest.json";
        public const string StagingPrefix = "__import_";

        /// <summary>Collections that belong to this machine's tooling, never to the save itself.</summary>
        public static readonly IReadOnlySet<string> LocalOnlyCollections = new HashSet<string>(StringComparer.Ordinal)
        {
            "dbtool_access", "dbtool_history", "dbtool_presets",
        };

        public const long MaxDocumentBytes = 16 * 1024 * 1024 + 16 * 1024;
        public const long MaxTotalBytes = 8L * 1024 * 1024 * 1024;
        private const int MaxCollections = 1000;
        private const int InsertBatchBytes = 4 * 1024 * 1024;
        private static readonly Regex CollectionName = new(@"^[A-Za-z0-9_][A-Za-z0-9_.-]{0,119}\z", RegexOptions.CultureInvariant);

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        };

        public static string CurrentPlatform =>
            Environment.GetEnvironmentVariable("ASCNET_ANDROID_LOCAL_MODE") == "1" ? "android"
            : OperatingSystem.IsWindows() ? "windows"
            : OperatingSystem.IsMacOS() ? "macos"
            : "linux";

        public static bool IsTransferable(string name) =>
            CollectionName.IsMatch(name)
            && !name.StartsWith("system.", StringComparison.Ordinal)
            && !name.StartsWith(StagingPrefix, StringComparison.Ordinal)
            && !LocalOnlyCollections.Contains(name);

        private static string EntryName(string collection) => "collections/" + collection + ".bson";

        public static async Task<List<string>> TransferableCollectionsAsync(IMongoDatabase db, CancellationToken ct = default)
        {
            using var cursor = await db.ListCollectionNamesAsync(cancellationToken: ct);
            List<string> names = (await cursor.ToListAsync(ct)).Where(IsTransferable).ToList();
            names.Sort(StringComparer.Ordinal);
            return names;
        }

        /// <summary>Writes the whole database to <paramref name="output"/>, which need not be seekable.</summary>
        public static async Task<ArchiveManifest> ExportAsync(IMongoDatabase db, Stream output, string reason = "export",
            CancellationToken ct = default)
        {
            ArchiveManifest manifest = new()
            {
                CreatedUtc = DateTime.UtcNow,
                Database = db.DatabaseNamespace.DatabaseName,
                Platform = CurrentPlatform,
                Reason = reason,
            };
            using (ZipArchive zip = new(output, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (string name in await TransferableCollectionsAsync(db, ct))
                {
                    ArchiveCollection entry = new() { Name = name };
                    IMongoCollection<RawBsonDocument> collection = db.GetCollection<RawBsonDocument>(name);
                    using (Stream stream = zip.CreateEntry(EntryName(name), CompressionLevel.Fastest).Open())
                    using (IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                    {
                        // _id order keeps two exports of the same data byte-identical.
                        FindOptions<RawBsonDocument> options = new() { Sort = new BsonDocument("_id", 1), BatchSize = 500 };
                        using IAsyncCursor<RawBsonDocument> cursor = await collection.FindAsync(FilterDefinition<RawBsonDocument>.Empty, options, ct);
                        while (await cursor.MoveNextAsync(ct))
                        {
                            foreach (RawBsonDocument document in cursor.Current)
                            {
                                using (document)
                                {
                                    byte[] bytes = new byte[document.Slice.Length];
                                    document.Slice.GetBytes(0, bytes, 0, bytes.Length);
                                    hash.AppendData(bytes);
                                    await stream.WriteAsync(bytes, ct);
                                    entry.Count++;
                                    entry.Bytes += bytes.Length;
                                }
                            }
                        }
                        entry.Sha256 = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
                    }
                    entry.Indexes = await IndexSpecsAsync(collection, ct);
                    manifest.Collections.Add(entry);
                }
                using Stream manifestStream = zip.CreateEntry(ManifestEntry, CompressionLevel.Fastest).Open();
                await JsonSerializer.SerializeAsync(manifestStream, manifest, JsonOptions, ct);
            }
            return manifest;
        }

        public static async Task<ArchiveManifest> ExportToFileAsync(IMongoDatabase db, string path, string reason = "export",
            CancellationToken ct = default)
        {
            string directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
            Directory.CreateDirectory(directory);
            string temporary = Path.Combine(directory, "." + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                ArchiveManifest manifest;
                await using (FileStream file = DatabaseBackups.CreatePrivateFile(temporary))
                {
                    manifest = await ExportAsync(db, file, reason, ct);
                    await file.FlushAsync(ct);
                    file.Flush(flushToDisk: true);
                }
                File.Move(temporary, path, overwrite: true);
                return manifest;
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
        }

        private static async Task<List<string>> IndexSpecsAsync(IMongoCollection<RawBsonDocument> collection, CancellationToken ct)
        {
            List<string> specs = new();
            using IAsyncCursor<BsonDocument> cursor = await collection.Indexes.ListAsync(ct);
            foreach (BsonDocument index in await cursor.ToListAsync(ct))
            {
                if (index.GetValue("name", "").AsString == "_id_")
                    continue;
                index.Remove("v");
                index.Remove("ns");
                specs.Add(index.ToJson(new MongoDB.Bson.IO.JsonWriterSettings { OutputMode = MongoDB.Bson.IO.JsonOutputMode.CanonicalExtendedJson }));
            }
            return specs;
        }

        /// <summary>
        /// Reads and checks the whole archive without touching any database: the manifest, every collection's name, size,
        /// document count and SHA-256, and that each document is well-formed BSON.
        /// </summary>
        public static ArchiveManifest Verify(string path, CancellationToken ct = default)
        {
            using FileStream file = File.OpenRead(path);
            return Verify(file, ct);
        }

        public static ArchiveManifest Verify(Stream seekable, CancellationToken ct = default)
        {
            try
            {
                return VerifyCore(seekable, ct);
            }
            catch (Exception ex) when (IsDamage(ex))
            {
                // A broken deflate stream, BSON the driver cannot read, a manifest with missing parts: the file is damaged.
                throw new ArchiveException("The archive is damaged: " + ex.Message, ex);
            }
        }

        private static bool IsDamage(Exception ex) =>
            ex is InvalidDataException or BsonException or FormatException or ArgumentException or NullReferenceException
                or InvalidOperationException or EndOfStreamException or OverflowException or JsonException;

        private static ArchiveManifest VerifyCore(Stream seekable, CancellationToken ct)
        {
            using ZipArchive zip = OpenForRead(seekable);
            ArchiveManifest manifest = ReadManifest(zip);
            foreach (ArchiveCollection collection in manifest.Collections)
            {
                long count = 0, bytes = 0;
                using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                foreach (byte[] document in ReadDocuments(zip, collection, ct))
                {
                    _ = new RawBsonDocument(document).ElementCount;
                    hash.AppendData(document);
                    count++;
                    bytes += document.Length;
                }
                string sha = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
                if (count != collection.Count || bytes != collection.Bytes || sha != collection.Sha256)
                    throw new ArchiveException($"Collection '{collection.Name}' does not match the manifest (the file is damaged or was changed).");
            }
            return manifest;
        }

        private static ZipArchive OpenForRead(Stream seekable)
        {
            try
            {
                return new ZipArchive(seekable, ZipArchiveMode.Read, leaveOpen: true);
            }
            catch (InvalidDataException ex)
            {
                throw new ArchiveException("The file is not a database archive.", ex);
            }
        }

        private static ArchiveManifest ReadManifest(ZipArchive zip)
        {
            ZipArchiveEntry entry = zip.GetEntry(ManifestEntry) ?? throw new ArchiveException("The file is not a database archive (no manifest).");
            if (entry.Length > 4 * 1024 * 1024)
                throw new ArchiveException("The archive manifest is too large.");
            ArchiveManifest? manifest;
            try
            {
                using Stream stream = entry.Open();
                byte[] bytes = ReadBounded(stream, 4 * 1024 * 1024);
                manifest = JsonSerializer.Deserialize<ArchiveManifest>(bytes, JsonOptions);
            }
            catch (JsonException ex)
            {
                throw new ArchiveException("The archive manifest is unreadable.", ex);
            }
            if (manifest is null || manifest.Format != FormatName)
                throw new ArchiveException("The file is not a database archive.");
            if (manifest.Collections is null || manifest.Collections.Any(c => c is null))
                throw new ArchiveException("The archive manifest is invalid.");
            if (manifest.Version > FormatVersion)
                throw new ArchiveException($"The archive was made by a newer version (format {manifest.Version}); update this server first.");
            if (manifest.Collections.Count > MaxCollections)
                throw new ArchiveException("The archive has too many collections.");
            HashSet<string> seen = new(StringComparer.Ordinal);
            long total = 0;
            foreach (ArchiveCollection collection in manifest.Collections)
            {
                if (collection.Name is null || !IsTransferable(collection.Name) || !seen.Add(collection.Name))
                    throw new ArchiveException($"The archive names an invalid collection '{collection.Name}'.");
                if (collection.Count < 0 || collection.Bytes < 0 || collection.Sha256 is null || !Sha256Hex.IsMatch(collection.Sha256))
                    throw new ArchiveException($"The archive manifest is invalid for '{collection.Name}'.");
                collection.Indexes ??= new();
                if (collection.Indexes.Count > 64)
                    throw new ArchiveException($"Collection '{collection.Name}' has too many indexes.");
                foreach (string spec in collection.Indexes)
                    _ = SafeIndex(collection.Name, spec);
                total += collection.Bytes;
                if (total > MaxTotalBytes)
                    throw new ArchiveException("The archive is too large.");
                if (zip.GetEntry(EntryName(collection.Name)) is not { } data || data.Length != collection.Bytes)
                    throw new ArchiveException($"Collection '{collection.Name}' is missing or has the wrong size.");
            }
            return manifest;
        }

        private static byte[] ReadBounded(Stream stream, int maxBytes)
        {
            using MemoryStream buffer = new();
            byte[] chunk = new byte[64 * 1024];
            while (true)
            {
                int read = stream.Read(chunk, 0, chunk.Length);
                if (read == 0)
                    return buffer.ToArray();
                if (buffer.Length + read > maxBytes)
                    throw new ArchiveException("The archive manifest is too large.");
                buffer.Write(chunk, 0, read);
            }
        }

        /// <summary>Peeks at an archive's manifest only; use <see cref="Verify(string, CancellationToken)"/> before trusting its data.</summary>
        public static ArchiveManifest ReadManifest(string path)
        {
            using FileStream file = File.OpenRead(path);
            using ZipArchive zip = OpenForRead(file);
            return ReadManifest(zip);
        }

        private static IEnumerable<byte[]> ReadDocuments(ZipArchive zip, ArchiveCollection collection, CancellationToken ct)
        {
            ZipArchiveEntry entry = zip.GetEntry(EntryName(collection.Name))!;
            using Stream stream = entry.Open();
            byte[] header = new byte[4];
            long read = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int got = ReadFully(stream, header, 0, 4);
                if (got == 0)
                    yield break;
                if (got != 4)
                    throw new ArchiveException($"Collection '{collection.Name}' ends in the middle of a document.");
                int length = BinaryPrimitives.ReadInt32LittleEndian(header);
                if (length < 5 || length > MaxDocumentBytes || read + length > collection.Bytes)
                    throw new ArchiveException($"Collection '{collection.Name}' has a document of invalid size.");
                byte[] document = new byte[length];
                header.CopyTo(document, 0);
                if (ReadFully(stream, document, 4, length - 4) != length - 4 || document[length - 1] != 0)
                    throw new ArchiveException($"Collection '{collection.Name}' has a damaged document.");
                read += length;
                yield return document;
            }
        }

        private static int ReadFully(Stream stream, byte[] buffer, int offset, int count)
        {
            int total = 0;
            while (total < count)
            {
                int n = stream.Read(buffer, offset + total, count - total);
                if (n == 0)
                    break;
                total += n;
            }
            return total;
        }

        /// <summary>
        /// Replaces the database's save with the archive's. The archive is verified first; then, when
        /// <paramref name="backupDirectory"/> is given, the current database is exported there; then every collection is
        /// staged and swapped in. Collections that are not in the archive are dropped, except local tooling ones.
        /// </summary>
        public static async Task<ImportResult> ImportAsync(IMongoDatabase db, string archivePath, string? backupDirectory,
            CancellationToken ct = default, Action? onSwap = null)
        {
            ArchiveManifest manifest = Verify(archivePath, ct);
            string? backupPath = null;
            if (backupDirectory is not null)
                backupPath = (await DatabaseBackups.CreateAsync(db, backupDirectory, "before-import", ct, inUse: archivePath)).Path;

            await DropStagingAsync(db, ct);
            try
            {
                await using FileStream file = File.OpenRead(archivePath);
                using ZipArchive zip = OpenForRead(file);
                foreach (ArchiveCollection collection in manifest.Collections)
                    await StageAsync(db, zip, collection, ct);
            }
            catch
            {
                await DropStagingAsync(db, CancellationToken.None);
                throw;
            }

            List<string> dropped = new();
            // From here the live collections change (and are put back on failure): the caller's caches are stale either way.
            onSwap?.Invoke();
            try
            {
                // Past this point a failure leaves a mix of old and new collections: put the backup back.
                foreach (ArchiveCollection collection in manifest.Collections)
                    await db.RenameCollectionAsync(StagingPrefix + collection.Name, collection.Name,
                        new RenameCollectionOptions { DropTarget = true }, CancellationToken.None);
                HashSet<string> imported = manifest.Collections.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
                foreach (string name in await TransferableCollectionsAsync(db, CancellationToken.None))
                {
                    if (imported.Contains(name))
                        continue;
                    await db.DropCollectionAsync(name, CancellationToken.None);
                    dropped.Add(name);
                }
            }
            catch (Exception ex)
            {
                if (backupPath is null)
                    throw;
                try
                {
                    await ImportAsync(db, backupPath, backupDirectory: null, CancellationToken.None);
                }
                catch (Exception restoreError)
                {
                    throw new ArchiveException($"Import failed and restoring the backup {Path.GetFileName(backupPath)} also failed: {restoreError.Message}", ex);
                }
                throw new ArchiveException("Import failed; the previous data was restored from the backup.", ex);
            }
            return new ImportResult(manifest, backupPath, dropped);
        }

        private static async Task StageAsync(IMongoDatabase db, ZipArchive zip, ArchiveCollection collection, CancellationToken ct)
        {
            string staging = StagingPrefix + collection.Name;
            await db.CreateCollectionAsync(staging, cancellationToken: ct);
            IMongoCollection<RawBsonDocument> target = db.GetCollection<RawBsonDocument>(staging);
            List<RawBsonDocument> batch = new();
            long batchBytes = 0;
            async Task FlushAsync()
            {
                if (batch.Count == 0)
                    return;
                await target.InsertManyAsync(batch, new InsertManyOptions { IsOrdered = true, BypassDocumentValidation = true }, ct);
                foreach (RawBsonDocument document in batch)
                    document.Dispose();
                batch.Clear();
                batchBytes = 0;
            }
            foreach (byte[] bytes in ReadDocuments(zip, collection, ct))
            {
                batch.Add(new RawBsonDocument(bytes));
                batchBytes += bytes.Length;
                if (batchBytes >= InsertBatchBytes || batch.Count >= 1000)
                    await FlushAsync();
            }
            await FlushAsync();
            foreach (string spec in collection.Indexes)
            {
                BsonDocument index = SafeIndex(collection.Name, spec);
                await db.RunCommandAsync<BsonDocument>(new BsonDocument
                {
                    { "createIndexes", staging },
                    { "indexes", new BsonArray { index } },
                }, cancellationToken: ct);
            }
        }

        private static readonly Regex Sha256Hex = new(@"^[0-9a-f]{64}\z", RegexOptions.CultureInvariant);

        /// <summary>Index options an archive may carry; anything else (a TTL that deletes documents, storage settings) is dropped.</summary>
        private static readonly IReadOnlySet<string> IndexOptions = new HashSet<string>(StringComparer.Ordinal)
        {
            "key", "name", "unique", "sparse", "partialFilterExpression", "weights", "default_language", "language_override",
        };

        private static readonly IReadOnlySet<string> IndexKinds = new HashSet<string>(StringComparer.Ordinal) { "hashed", "text", "2dsphere", "2d" };

        /// <summary>
        /// The index as it will be created: only <see cref="IndexOptions"/> are kept, and the key must be a plain index
        /// specification. A file could otherwise add, say, a TTL index that empties a collection after the import.
        /// </summary>
        internal static BsonDocument SafeIndex(string collection, string spec)
        {
            BsonDocument parsed;
            try
            {
                parsed = BsonDocument.Parse(spec);
            }
            catch (Exception ex) when (ex is FormatException or BsonException or ArgumentException)
            {
                throw new ArchiveException($"Collection '{collection}' has an invalid index.", ex);
            }
            if (!parsed.TryGetValue("key", out BsonValue key) || key is not BsonDocument keys || keys.ElementCount is 0 or > 32
                || keys.Any(k => !(k.Value.IsNumeric && Math.Abs(k.Value.ToDouble()) == 1) && !(k.Value.IsString && IndexKinds.Contains(k.Value.AsString))))
                throw new ArchiveException($"Collection '{collection}' has an invalid index.");
            BsonDocument index = new();
            foreach (BsonElement element in parsed)
            {
                if (!IndexOptions.Contains(element.Name))
                    continue;
                bool ok = element.Name switch
                {
                    "key" => true,
                    "name" or "default_language" or "language_override" => element.Value.IsString && element.Value.AsString.Length is > 0 and <= 128,
                    "unique" or "sparse" => element.Value.IsBoolean,
                    "partialFilterExpression" or "weights" => element.Value.IsBsonDocument,
                    _ => false,
                };
                if (!ok)
                    throw new ArchiveException($"Collection '{collection}' has an invalid index option '{element.Name}'.");
                index.Add(element);
            }
            return index;
        }

        private static async Task DropStagingAsync(IMongoDatabase db, CancellationToken ct)
        {
            using var cursor = await db.ListCollectionNamesAsync(cancellationToken: ct);
            foreach (string name in await cursor.ToListAsync(ct))
                if (name.StartsWith(StagingPrefix, StringComparison.Ordinal))
                    await db.DropCollectionAsync(name, ct);
        }
    }
}
