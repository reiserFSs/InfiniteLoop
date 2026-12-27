using System.Net.Sockets;
using System.Threading.Channels;

namespace AscNet.GameServer;

internal sealed class PacketWriter
{
    // Account for packet, queue entry and optional completion fence even for tiny payloads.
    private const int PacketOverhead = 256;
    private const int QueueBudget = PacketCodec.MaxFrameLength + PacketOverhead;
    private const int MaxBatchBytes = 256 * 1024;
    private const int MaxBatchPackets = 128;

    private readonly TcpClient client;
    private readonly Action<Exception?> onClosed;
    private volatile bool encrypted;
    private readonly object gate = new();
    private readonly Channel<(Packet Packet, TaskCompletionSource? Written, Action? OnWritten)> outgoing =
        Channel.CreateBounded<(Packet, TaskCompletionSource?, Action?)>(new BoundedChannelOptions(PacketCodec.MaxFrameLength / PacketOverhead)
        { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly CancellationTokenSource closed = new();
    private Task? worker;
    private int queuedBytes;
    private bool completing;
    private bool closedDisposed;

    internal PacketWriter(TcpClient client, Action<Exception?> onClosed, bool encrypted = true)
    {
        this.client = client;
        this.onClosed = onClosed;
        this.encrypted = encrypted;
    }

    internal void SetEncrypted(bool value)
    {
        lock (gate)
        {
            if (worker is not null)
                throw new InvalidOperationException("Cannot change PacketWriter encryption after outbound traffic has started.");
            encrypted = value;
        }
    }

    internal Task? Enqueue(Packet packet, bool trackCompletion = false, Action? onWritten = null)
    {
        TaskCompletionSource? written = trackCompletion ? new(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        lock (gate)
        {
            if (completing)
            {
                packet.ReleasePooledContent();
                written?.TrySetCanceled();
                return written?.Task;
            }
            worker ??= Task.Run(WriteLoopAsync);
            int contentLen = packet.EffectiveContentLength;
            if (contentLen > QueueBudget - queuedBytes - PacketOverhead
                || !outgoing.Writer.TryWrite((packet, written, onWritten)))
            {
                packet.ReleasePooledContent();
                written?.TrySetCanceled();
                Close();
            }
            else queuedBytes += contentLen + PacketOverhead;
        }
        return written?.Task;
    }

    internal Task CompleteAsync()
    {
        lock (gate)
        {
            completing = true;
            outgoing.Writer.TryComplete();
            if (worker is null)
            {
                try { client.Close(); } catch { }
                DisposeClosedLocked();
            }
            return worker ?? Task.CompletedTask;
        }
    }

    internal void Close()
    {
        lock (gate)
        {
            completing = true;
            outgoing.Writer.TryComplete();
            if (!closedDisposed)
            {
                try { closed.Cancel(); }
                catch (ObjectDisposedException) { }
            }
            try { client.Close(); } catch { }
        }
    }

    private void DisposeClosedLocked()
    {
        if (!closedDisposed)
        {
            closedDisposed = true;
            closed.Dispose();
        }
    }

    private async Task WriteLoopAsync()
    {
        Exception? failure = null;
        CancellationTokenSource writeTimeout = new();
        CancellationTokenRegistration closeReg = closed.Token.Register(static state =>
        {
            try { ((CancellationTokenSource)state!).Cancel(); }
            catch (ObjectDisposedException) { }
        }, writeTimeout);
        using PacketCodec.ReusableFrameBufferWriter batchWriter = new(16384);
        List<(Packet Packet, TaskCompletionSource? Written, Action? OnWritten)> batch = new(32);

        try
        {
            bool frameEncrypted = encrypted;
            NetworkStream stream = client.GetStream();
            ChannelReader<(Packet Packet, TaskCompletionSource? Written, Action? OnWritten)> reader = outgoing.Reader;

            while (await reader.WaitToReadAsync(closed.Token).ConfigureAwait(false))
            {
                batch.Clear();
                batchWriter.Reset();
                int batchBytes = 0;

                while (batch.Count < MaxBatchPackets && batchWriter.WrittenCount < MaxBatchBytes && reader.TryRead(out var entry))
                {
                    batch.Add(entry);
                    batchBytes += entry.Packet.EffectiveContentLength + PacketOverhead;
                    batchWriter.AppendPacket(entry.Packet, frameEncrypted);
                    entry.Packet.ReleasePooledContent();
                }

                if (batch.Count == 0)
                    continue;

                if (!writeTimeout.TryReset())
                {
                    closed.Token.ThrowIfCancellationRequested();
                    closeReg.Dispose();
                    writeTimeout.Dispose();
                    writeTimeout = new CancellationTokenSource();
                    closeReg = closed.Token.Register(static state =>
                    {
                        try { ((CancellationTokenSource)state!).Cancel(); }
                        catch (ObjectDisposedException) { }
                    }, writeTimeout);
                }

                writeTimeout.CancelAfter(TimeSpan.FromSeconds(10));
                try
                {
                    await stream.WriteAsync(batchWriter.WrittenMemory, writeTimeout.Token).ConfigureAwait(false);
                }
                finally
                {
                    writeTimeout.CancelAfter(Timeout.Infinite);
                }

                lock (gate) queuedBytes -= batchBytes;
                for (int i = 0; i < batch.Count; i++)
                {
                    var item = batch[i];
                    try { item.OnWritten?.Invoke(); } catch { }
                    item.Written?.TrySetResult();
                }
                batch.Clear();
            }
        }
        catch (Exception exception)
        {
            failure = exception;
            for (int i = 0; i < batch.Count; i++)
            {
                batch[i].Packet.ReleasePooledContent();
                batch[i].Written?.TrySetCanceled();
            }
        }
        finally
        {
            closeReg.Dispose();
            writeTimeout.Dispose();
            try { Close(); } catch { }
            while (outgoing.Reader.TryRead(out var entry))
            {
                entry.Packet.ReleasePooledContent();
                entry.Written?.TrySetCanceled();
            }
            lock (gate) DisposeClosedLocked();
            try { onClosed(failure); } catch { }
        }
    }
}
