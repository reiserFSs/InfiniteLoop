using System.Security.Cryptography;
using System.Text.Json;

namespace AscNet.Common.Database.Transfer.P2P
{
    /// <summary>First record of a transfer: what is coming, so the receiver can refuse early and show it to the user.</summary>
    public sealed class TransferHeader
    {
        public long Bytes { get; set; }
        public string Sha256 { get; set; } = "";
        public ArchiveManifest Manifest { get; set; } = new();
        /// <summary>The sending device's name, shown on the receiving screen before the user agrees.</summary>
        public string Sender { get; set; } = "";
    }

    public sealed class TransferAck
    {
        public bool Ok { get; set; }
        public string Message { get; set; } = "";
    }

    public sealed record ReceivedArchive(string Path, TransferHeader Header, ArchiveManifest Verified);

    /// <summary>
    /// Sends one .ildb archive over a <see cref="SecureChannel"/>: header, the receiver's go (after its user agreed), chunks,
    /// end, then the receiver's verdict.
    /// The receiver keeps the file only if its size and SHA-256 match the header and <see cref="DatabaseArchive.Verify(string, CancellationToken)"/>
    /// passes. Importing is left to the caller, after the user confirms on the receiving screen; <see cref="DatabaseArchive.ImportAsync"/>
    /// takes a backup first.
    /// </summary>
    public static class ArchiveTransfer
    {
        public const int ChunkBytes = 64 * 1024;
        public static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(60);
        /// <summary>How long the sender waits for the receiving user to agree.</summary>
        public static readonly TimeSpan DecisionTimeout = TimeSpan.FromMinutes(5);
        private const int MaxHeaderBytes = SecureChannel.MaxPlaintext - 1;

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        };

        public static async Task SendAsync(SecureChannel channel, string archivePath, string senderName, CancellationToken ct = default)
        {
            if (!PairingCode.IsValidLabel(senderName, PairingCode.MaxNameBytes))
                throw new P2PException("Invalid device name.");
            ArchiveManifest manifest = DatabaseArchive.ReadManifest(archivePath);
            string sha;
            long bytes;
            await using (FileStream hashing = File.OpenRead(archivePath))
            {
                bytes = hashing.Length;
                sha = Convert.ToHexString(await SHA256.HashDataAsync(hashing, ct)).ToLowerInvariant();
            }
            byte[] header = JsonSerializer.SerializeToUtf8Bytes(new TransferHeader { Bytes = bytes, Sha256 = sha, Manifest = manifest, Sender = senderName }, JsonOptions);
            if (header.Length > MaxHeaderBytes)
                throw new P2PException("The archive's description is too large to send.");
            await channel.SendAsync(RecordType.Header, header, ct);

            // Nothing of the save leaves this device until the receiver's user has seen the description and agreed.
            // The wait for a person is longer than the idle timeout between records.
            await ExpectOk(await ReceiveWithTimeout(channel, ct, DecisionTimeout), "The other device did not accept the archive");

            byte[] buffer = new byte[ChunkBytes];
            await using (FileStream input = File.OpenRead(archivePath))
            {
                long sent = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, ct)) > 0)
                {
                    await channel.SendAsync(RecordType.Chunk, buffer.AsMemory(0, read), ct);
                    sent += read;
                }
                if (sent != bytes)
                    throw new P2PException("The archive changed while it was being sent.");
            }
            await channel.SendAsync(RecordType.End, ReadOnlyMemory<byte>.Empty, ct);

            await ExpectOk(await ReceiveWithTimeout(channel, ct), "The other device refused the archive");
        }

        private static Task ExpectOk(Record reply, string refused)
        {
            if (reply.Type == RecordType.Abort)
                throw new P2PException("The other device stopped the transfer: " + Text(reply.Payload));
            if (reply.Type != RecordType.Ack)
                throw new P2PException("The other device sent an unexpected reply.");
            TransferAck? ack = Deserialize<TransferAck>(reply.Payload);
            if (ack is null || !ack.Ok)
                throw new P2PException(refused + ": " + (ack?.Message ?? "no reason given"));
            return Task.CompletedTask;
        }

        /// <summary>
        /// Receives one archive into <paramref name="directory"/>. Returns the verified file; anything partial is deleted.
        /// <paramref name="accept"/> can refuse after seeing the header (for example, the user said no).
        /// </summary>
        public static async Task<ReceivedArchive> ReceiveAsync(SecureChannel channel, string directory, long maxBytes,
            Func<TransferHeader, bool>? accept = null, CancellationToken ct = default)
        {
            Directory.CreateDirectory(directory);
            Record first = await ReceiveWithTimeout(channel, ct);
            if (first.Type != RecordType.Header || first.Payload.Length > MaxHeaderBytes)
                throw await Refuse(channel, "the transfer did not start with a description", ct);
            TransferHeader? header = Deserialize<TransferHeader>(first.Payload);
            if (header is null || header.Bytes <= 0 || header.Sha256 is null || header.Sha256.Length != 64
                || !header.Sha256.All(Uri.IsHexDigit) || header.Manifest?.Collections is null || header.Manifest.Collections.Any(c => c?.Name is null)
                || header.Manifest.Collections.GroupBy(c => c.Name, StringComparer.Ordinal).Any(group => group.Count() != 1)
                || !PairingCode.IsValidLabel(header.Sender, PairingCode.MaxNameBytes))
                throw await Refuse(channel, "the description is malformed", ct);
            if (header.Bytes > maxBytes)
                throw await Refuse(channel, $"the archive is {header.Bytes} bytes, over the {maxBytes} byte limit", ct);
            if (accept is not null && !accept(header))
                throw await Refuse(channel, "declined on this device", ct);
            await channel.SendAsync(RecordType.Ack, JsonSerializer.SerializeToUtf8Bytes(new TransferAck { Ok = true, Message = "ready" }, JsonOptions), ct);

            string temp = Path.Combine(directory, $".incoming-{Guid.NewGuid():N}{DatabaseArchive.Extension}.part");
            bool keep = false;
            try
            {
                using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long received = 0;
                await using (FileStream output = DatabaseBackups.CreatePrivateFile(temp))
                {
                    while (true)
                    {
                        Record record = await ReceiveWithTimeout(channel, ct);
                        if (record.Type == RecordType.End)
                            break;
                        if (record.Type == RecordType.Abort)
                            throw new P2PException("The other device stopped the transfer: " + Text(record.Payload));
                        if (record.Type != RecordType.Chunk)
                            throw await Refuse(channel, "unexpected record during the transfer", ct);
                        // An empty chunk moves nothing and would only keep the idle timeout from ever firing.
                        if (record.Payload.Length == 0)
                            throw await Refuse(channel, "an empty record arrived", ct);
                        received += record.Payload.Length;
                        if (received > header.Bytes)
                            throw await Refuse(channel, "more data arrived than announced", ct);
                        hash.AppendData(record.Payload);
                        await output.WriteAsync(record.Payload, ct);
                    }
                }
                if (received != header.Bytes)
                    throw await Refuse(channel, "the archive arrived incomplete", ct);
                string actual = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
                if (!CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(actual),
                        System.Text.Encoding.ASCII.GetBytes(header.Sha256.ToLowerInvariant())))
                    throw await Refuse(channel, "the archive's checksum does not match", ct);

                ArchiveManifest verified;
                try
                {
                    verified = DatabaseArchive.Verify(temp, ct);
                }
                catch (ArchiveException e)
                {
                    throw await Refuse(channel, "the archive is damaged: " + e.Message, ct);
                }
                if (!SameContents(header.Manifest, verified))
                    throw await Refuse(channel, "the archive does not match its description", ct);

                string final = Path.Combine(directory, $"received-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..8]}{DatabaseArchive.Extension}");
                File.Move(temp, final);
                keep = true;
                await channel.SendAsync(RecordType.Ack, JsonSerializer.SerializeToUtf8Bytes(new TransferAck { Ok = true, Message = "received" }, JsonOptions), ct);
                return new ReceivedArchive(final, header, verified);
            }
            finally
            {
                if (!keep && File.Exists(temp))
                    File.Delete(temp);
            }
        }

        /// <summary>The description the user agreed to must be the archive that arrived, in every field they were shown.</summary>
        private static bool SameContents(ArchiveManifest announced, ArchiveManifest verified)
        {
            if (announced.Collections.Count != verified.Collections.Count
                || announced.Format != verified.Format || announced.Version != verified.Version
                || announced.Platform != verified.Platform || announced.Database != verified.Database
                || announced.Reason != verified.Reason || announced.CreatedUtc != verified.CreatedUtc)
                return false;
            Dictionary<string, ArchiveCollection> byName = verified.Collections.ToDictionary(c => c.Name, StringComparer.Ordinal);
            return announced.Collections.All(c => byName.TryGetValue(c.Name, out ArchiveCollection? v)
                && v.Count == c.Count && v.Bytes == c.Bytes && string.Equals(v.Sha256, c.Sha256, StringComparison.OrdinalIgnoreCase));
        }

        private static async Task<P2PException> Refuse(SecureChannel channel, string reason, CancellationToken ct)
        {
            try
            {
                await channel.SendAsync(RecordType.Ack, JsonSerializer.SerializeToUtf8Bytes(new TransferAck { Ok = false, Message = reason }, JsonOptions), ct);
            }
            catch (P2PException)
            {
            }
            return new P2PException("Transfer refused: " + reason);
        }

        private static async Task<Record> ReceiveWithTimeout(SecureChannel channel, CancellationToken ct, TimeSpan? timeout = null)
        {
            using CancellationTokenSource idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
            idle.CancelAfter(timeout ?? IdleTimeout);
            try
            {
                return await channel.ReceiveAsync(idle.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new P2PException("The other device stopped responding.");
            }
        }

        private static T? Deserialize<T>(byte[] json) where T : class
        {
            try
            {
                return JsonSerializer.Deserialize<T>(json, JsonOptions);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static string Text(byte[] payload) =>
            System.Text.Encoding.UTF8.GetString(payload, 0, Math.Min(payload.Length, 512));
    }
}
