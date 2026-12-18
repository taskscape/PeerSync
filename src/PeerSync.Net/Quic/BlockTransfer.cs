using System.Security.Cryptography;
using System.Threading.Channels;
using PeerSync.Net.Security;
using PeerSync.Protocol.Framing;
using PeerSync.Protocol.Validation;
using PeerSync.Protocol.Wire;

namespace PeerSync.Net.Quic;

/// <summary>Shared by dedicated data streams and ordered control/relay batches.</summary>
internal static class BlockTransfer
{
    internal static ValueTask<ReadOnlyMemory<byte>> ReadSourceAsync(IPeerRequestHandler handler,
        BlockRequest item, PeerFrameStream frames, ulong capabilities, CancellationToken token)
        => handler.ReadBlockWithProgressAsync(item.ChunkHash.Memory, checked((int)item.Length),
            (capabilities & PeerHandshake.BlockProgress) == 0 ? null : (bytes, ct) =>
                frames.WriteAsync(new BlockResponse { ChunkHash = item.ChunkHash, ProgressBytes = checked((uint)bytes) }, ct), token);

    internal static async Task<PeerBlockResult[]> ReadBatchAsync(BlockRequestBatch batch,
        PeerFrameStream frames, ChannelReader<BlockResponse>? ordered, CancellationTokenSource idle, TimeSpan timeout)
    {
        void ResetDeadline()
        {
            // The multiplexed reader may already have captured this callback at teardown.
            try { idle.CancelAfter(timeout); }
            catch (ObjectDisposedException) { }
        }

        frames.BlockBytesReceived = ResetDeadline;
        try
        {
            var results = new PeerBlockResult[batch.Requests.Count];
            for (int i = 0; i < results.Length; i++)
            {
                BlockRequest item = batch.Requests[i];
                uint progress = 0;
                while (true)
                {
                    ResetDeadline();
                    idle.Token.ThrowIfCancellationRequested();
                    BlockResponse response;
                    if (ordered is not null)
                        response = await ordered.ReadAsync(idle.Token).ConfigureAwait(false);
                    else
                    {
                        ProtocolFrame? frame = await frames.ReadAsync(idle.Token).ConfigureAwait(false);
                        if (frame is null || WireMessageCodec.Decode(frame.Value) is not BlockResponse decoded)
                            throw new EndOfStreamException("Peer did not complete its block batch.");
                        response = decoded;
                    }

                    MessageValidator.Validate(response);
                    if (!CryptographicOperations.FixedTimeEquals(response.ChunkHash.Span, item.ChunkHash.Span))
                        throw new InvalidDataException("Peer returned a block response out of order.");
                    if (response.PayloadCase == BlockResponse.PayloadOneofCase.ProgressBytes)
                    {
                        if (response.ProgressBytes <= progress || response.ProgressBytes >= item.Length)
                            throw new InvalidDataException("Invalid block progress.");
                        progress = response.ProgressBytes;
                        continue;
                    }
                    if (response.PayloadCase == BlockResponse.PayloadOneofCase.ErrorCode)
                        results[i] = new(ReadOnlyMemory<byte>.Empty, response.ErrorCode);
                    else
                    {
                        if (response.Data.Length != item.Length)
                            throw new InvalidDataException("Peer returned a block with the wrong length.");
                        results[i] = new(response.Data.Memory, null);
                    }
                    break;
                }
            }
            return results;
        }
        catch (ChannelClosedException error)
        {
            throw new EndOfStreamException("The ordered block channel closed before the batch completed.", error);
        }
        finally { frames.BlockBytesReceived = null; }
    }
}

/// <summary>TCP control and relay replies have no request ID. Keep the stream
/// reserved until every reply arrives, even if the caller stops waiting.</summary>
internal sealed class OrderedBlockChannel(PeerFrameStream frames, TimeSpan timeout,
    Func<ValueTask> closeSession, CancellationToken lifetime) : IAsyncDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Channel<BlockResponse> responses = Channel.CreateBounded<BlockResponse>(
        new BoundedChannelOptions(MessageValidator.MaximumBlockRequests) { SingleReader = true, SingleWriter = true });
    private int remaining;
    private int closed;

    internal void Receive(BlockResponse response)
    {
        bool expected = response.PayloadCase == BlockResponse.PayloadOneofCase.ProgressBytes
            ? Volatile.Read(ref remaining) > 0 : Interlocked.Decrement(ref remaining) >= 0;
        if (!expected || !responses.Writer.TryWrite(response))
            throw new InvalidDataException("Unexpected ordered block response.");
    }

    internal async Task<PeerBlockResult[]> SendAsync(BlockRequestBatch batch, CancellationToken caller)
    {
        using var queued = CancellationTokenSource.CreateLinkedTokenSource(caller, lifetime);
        if (!await gate.WaitAsync(timeout, queued.Token).ConfigureAwait(false))
            throw new TimeoutException("Timed out waiting for an ordered block batch.");

        Task<PeerBlockResult[]> exchange = ExchangeAsync(batch, caller);
        try { return await exchange.WaitAsync(caller).ConfigureAwait(false); }
        catch (OperationCanceledException) when (caller.IsCancellationRequested)
        {
            _ = exchange.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }

    private async Task<PeerBlockResult[]> ExchangeAsync(BlockRequestBatch batch, CancellationToken caller)
    {
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref closed) != 0, this);
            // Progress renews the idle timer but never extends a canceled caller's drain.
            using var drain = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            using var cancellation = caller.Register(() => drain.CancelAfter(timeout));
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(drain.Token);
            idle.CancelAfter(timeout);
            Volatile.Write(ref remaining, batch.Requests.Count);
            await frames.WriteAsync(batch, idle.Token).ConfigureAwait(false);
            return await BlockTransfer.ReadBatchAsync(batch, frames, responses.Reader, idle, timeout).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            // Never match a late reply from an incomplete batch to the next caller.
            bool timedOut = error is OperationCanceledException && !lifetime.IsCancellationRequested;
            Complete(error);
            _ = closeSession().AsTask();
            if (timedOut)
                throw new TimeoutException("Ordered block request timed out.", error);
            throw;
        }
        finally { gate.Release(); }
    }

    internal void Complete(Exception? error = null)
    {
        Volatile.Write(ref closed, 1);
        responses.Writer.TryComplete(error);
    }

    public async ValueTask DisposeAsync()
    {
        Complete();
        await gate.WaitAsync().ConfigureAwait(false);
        gate.Dispose();
    }
}
