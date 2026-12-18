using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading.Channels;
using Google.Protobuf;
using Microsoft.AspNetCore.Builder;
using PeerSync.Net.Relay;
using PeerSync.Net;
using PeerSync.Net.Rendezvous;
using PeerSync.Net.Security;
using PeerSync.Net.Quic;
using PeerSync.Crypto;
using PeerSync.Core.Diagnostics;
using PeerSync.Core.Sync;
using PeerSync.Protocol.Handshake;
using PeerSync.Protocol.Wire;
using PeerSync.Rendezvous.Contracts.V1;
using PeerSync.Rendezvous.Hosting;
using Shouldly;
using Xunit;

namespace PeerSync.Rendezvous.Tests;

public sealed class RendezvousFlowTests
{
    [Fact]
    public async Task TrackerAndServerJournalsShareTheObservedSessionId()
    {
        using X509Certificate2 server = Certificate(server: true);
        using X509Certificate2 device = Certificate(server: false);
        int port = RendezvousTestPort.Allocate();
        var origin = new Uri($"https://127.0.0.1:{port}");
        string root = Path.GetFullPath(Path.Combine("artifacts", "tests", "tracker-session-correlation",
            Guid.NewGuid().ToString("N")));
        string serverLogs = Path.Combine(root, "server");
        string clientLogs = Path.Combine(root, "client");
        await using WebApplication app = RendezvousHost.Build(
            ["--Rendezvous:Port=" + port, "--Rendezvous:PublicUrl=" + origin,
                "--Rendezvous:LogDirectory=" + serverLogs], server, IPAddress.Loopback);
        await app.StartAsync(TestContext.Current.CancellationToken);
        using var journal = new DiagnosticJournal(clientLogs, "tracker");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var messages = Channel.CreateUnbounded<ServerMessage>();
        var announcement = new Announce { ListenPort = 47821 };
        await using (var tracker = new TrackerClient(origin, device, () => announcement.Clone(),
            (message, _) => { messages.Writer.TryWrite(message.Clone()); return ValueTask.CompletedTask; },
            diagnostics: journal, loopbackServerCertificate: server))
        {
            tracker.Start();
            ServerMessage observed = await ReadUntilAsync(messages.Reader,
                message => message.ObservedAddress is not null, timeout.Token);
            observed.ObservedAddress.SessionId.Length.ShouldBe(16);
            Guid sessionId = new(observed.ObservedAddress.SessionId.Span);
            Event(clientLogs, "tracker.session_identified")
                .GetProperty("sessionId").GetGuid().ShouldBe(sessionId);
            Event(serverLogs, "rendezvous.session_opened")
                .GetProperty("sessionId").GetGuid().ShouldBe(sessionId);
        }
        await app.StopAsync(timeout.Token);
        Guid closedSession = Event(serverLogs, "rendezvous.session_closed")
            .GetProperty("sessionId").GetGuid();
        Event(clientLogs, "tracker.session_disconnected")
            .GetProperty("sessionId").GetGuid().ShouldBe(closedSession);
        string.Join('\n', ReadJournalLines(Path.Combine(clientLogs, "debug.jsonl")))
            .ShouldNotContain("\"eventName\":\"tracker.session_failed\"");
        Event(serverLogs, "rendezvous.session_closed")
            .GetProperty("elapsedMs").GetDouble().ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task TwoDeviceTrackersIsolateFoldersAndRelayCarriesEndToEndTls()
    {
        if (!System.Net.Quic.QuicListener.IsSupported) return;
        using X509Certificate2 server = Certificate(server: true);
        using X509Certificate2 alice = Certificate(server: false);
        using X509Certificate2 bob = Certificate(server: false);
        using X509Certificate2 charlie = Certificate(server: false);
        byte[] shared = RandomNumberGenerator.GetBytes(32);
        byte[] separate = RandomNumberGenerator.GetBytes(32);
        int port = RendezvousTestPort.Allocate();
        var origin = new Uri($"https://127.0.0.1:{port}");
        string logs = Path.GetFullPath(Path.Combine("artifacts", "tests", "rendezvous-flow", Guid.NewGuid().ToString("N")));
        using var aliceJournal = new DiagnosticJournal(Path.Combine(logs, "alice-client"), "net");
        await using WebApplication app = RendezvousHost.Build(
            ["--Rendezvous:Port=" + port, "--Rendezvous:PublicUrl=" + origin,
                "--Rendezvous:LogDirectory=" + logs], server, IPAddress.Loopback);
        await app.StartAsync(TestContext.Current.CancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));

        var aliceMessages = Channel.CreateUnbounded<ServerMessage>();
        var bobMessages = Channel.CreateUnbounded<ServerMessage>();
        var charlieMessages = Channel.CreateUnbounded<ServerMessage>();
        await using var aliceTracker = Client(origin, server, alice, shared, aliceMessages, aliceJournal);
        await using var bobTracker = Client(origin, server, bob, shared, bobMessages);
        await using var charlieTracker = Client(origin, server, charlie, separate, charlieMessages);
        aliceTracker.Start(); bobTracker.Start(); charlieTracker.Start();
        byte[] aliceId = PeerTls.DeviceId(alice);
        byte[] bobId = PeerTls.DeviceId(bob);
        await ReadUntilAsync(aliceMessages.Reader, message =>
            message.PeerList?.Peers.Any(peer => peer.DeviceId.Span.SequenceEqual(bobId)) == true, timeout.Token);
        await ReadUntilAsync(bobMessages.Reader, message =>
            message.PeerList?.Peers.Any(peer => peer.DeviceId.Span.SequenceEqual(aliceId)) == true, timeout.Token);
        ServerMessage isolated = await ReadUntilAsync(charlieMessages.Reader,
            message => message.PeerList is not null, timeout.Token);
        isolated.PeerList.Peers.ShouldBeEmpty();
        string folderFingerprint = DiagnosticFingerprint.FromId(shared);
        SpinWait.SpinUntil(() =>
        {
            string[] serverEvents = Directory.GetFiles(logs, "debug.jsonl", SearchOption.AllDirectories)
                .Where(path => !path.Contains("alice-client", StringComparison.OrdinalIgnoreCase))
                .SelectMany(ReadJournalLines).ToArray();
            return new[] { aliceId, bobId }.All(id => serverEvents.Any(line =>
            {
                using JsonDocument record = JsonDocument.Parse(line);
                JsonElement root = record.RootElement;
                return root.GetProperty("eventName").GetString() == "rendezvous.folder_announced"
                    && root.GetProperty("folderFingerprint").GetString() == folderFingerprint
                    && root.GetProperty("peerFingerprint").GetString() == DiagnosticFingerprint.FromId(id);
            }));
        }, TimeSpan.FromSeconds(5)).ShouldBeTrue();
        aliceTracker.Refresh();
        SpinWait.SpinUntil(() => ReadJournalLines(Path.Combine(logs, "alice-client", "debug.jsonl"))
            .Count(line => line.Contains("\"eventName\":\"tracker.announcement_sent\"", StringComparison.Ordinal)) >= 2,
            TimeSpan.FromSeconds(5)).ShouldBeTrue();

        aliceTracker.RequestRelay(bobId, shared).ShouldBeTrue();
        RelayOffer aliceOffer = (await ReadUntilAsync(aliceMessages.Reader,
            message => message.RelayOffer is not null, timeout.Token)).RelayOffer;
        RelayOffer bobOffer = (await ReadUntilAsync(bobMessages.Reader,
            message => message.RelayOffer is not null, timeout.Token)).RelayOffer;
        aliceOffer.Initiator.ShouldBeTrue();
        bobOffer.Initiator.ShouldBeFalse();
        aliceOffer.Token.ShouldBe(bobOffer.Token);
        aliceJournal.DroppedEvents.ShouldBe(0);
        string aliceLog = string.Join('\n', ReadJournalLines(Path.Combine(logs, "alice-client", "debug.jsonl")));
        aliceLog.ShouldContain("tracker.announcement_sent");
        aliceLog.ShouldContain("tracker.relay_request_sent");
        aliceLog.ShouldContain(DiagnosticFingerprint.FromId(shared));
        aliceLog.ShouldContain(DiagnosticFingerprint.FromId(bobId));

        using var connectionAttempt = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        Task<RelayTransport> dial = RelayClient.ConnectAsync(origin, aliceOffer, alice,
            peer => peer.AsSpan().SequenceEqual(bobId), connectionAttempt.Token, server).AsTask();
        Task<RelayTransport> accept = RelayClient.ConnectAsync(origin, bobOffer, bob,
            peer => peer.AsSpan().SequenceEqual(aliceId), connectionAttempt.Token, server).AsTask();
        await Task.WhenAll(dial, accept);
        await using RelayTransport left = await dial;
        await using RelayTransport right = await accept;
        connectionAttempt.Cancel();
        byte[] payload = "end-to-end relay proof"u8.ToArray();
        await left.Stream.WriteAsync(payload, timeout.Token);
        byte[] received = new byte[payload.Length];
        await right.Stream.ReadExactlyAsync(received, timeout.Token);
        received.ShouldBe(payload);

        await left.DisposeAsync();
        await right.DisposeAsync();
        aliceTracker.RequestRelay(bobId, shared).ShouldBeTrue();
        RelayOffer protocolAlice = (await ReadUntilAsync(aliceMessages.Reader,
            message => message.RelayOffer is not null, timeout.Token)).RelayOffer;
        RelayOffer protocolBob = (await ReadUntilAsync(bobMessages.Reader,
            message => message.RelayOffer is not null, timeout.Token)).RelayOffer;
        Task<RelayTransport> protocolDial = RelayClient.ConnectAsync(origin, protocolAlice, alice,
            peer => peer.AsSpan().SequenceEqual(bobId), timeout.Token, server).AsTask();
        Task<RelayTransport> protocolAccept = RelayClient.ConnectAsync(origin, protocolBob, bob,
            peer => peer.AsSpan().SequenceEqual(aliceId), timeout.Token, server).AsTask();
        await Task.WhenAll(protocolDial, protocolAccept);
        using FolderKeys keys = FolderKeys.CreateNew();
        byte[] block = [1, 2, 3, 4];
        byte[] hash = Blake3.Hasher.Hash(block).AsSpan().ToArray();
        using FolderKeys other = FolderKeys.CreateNew();
        byte[] otherBlock = [6, 5, 4];
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        PeerFolderRegistration[] aliceFolders =
        [
            new(keys, _ => AuthDecision.Allowed, _ => new TestHandler(aliceId, block)),
            new(other, _ => AuthDecision.Allowed, _ => new TestHandler(aliceId, otherBlock))
        ];
        PeerFolderRegistration[] bobFolders =
        [
            new(keys, _ => AuthDecision.Allowed, _ => new TestHandler(bobId, block, started, finish)),
            new(other, _ => AuthDecision.Allowed, _ => new TestHandler(bobId, otherBlock))
        ];
        Func<Hello> hello = () => new Hello { ProtocolVersion = 1, UtcTicks = DateTime.UtcNow.Ticks };
        Task<RelayPeerProtocolSession> startAlice = RelayPeerProtocolSession.StartAsync(await protocolDial,
            hello, aliceFolders, null, null, TimeSpan.FromSeconds(15), timeout.Token).AsTask();
        Task<RelayPeerProtocolSession> startBob = RelayPeerProtocolSession.StartAsync(await protocolAccept,
            hello, bobFolders, null, null, TimeSpan.FromSeconds(15), timeout.Token).AsTask();
        await Task.WhenAll(startAlice, startBob);
        await using RelayPeerProtocolSession aliceSession = await startAlice;
        await using RelayPeerProtocolSession bobSession = await startBob;
        aliceSession.AuthenticatedFolders.Count.ShouldBe(2);
        bobSession.AuthenticatedFolders.Count.ShouldBe(2);
        static IPeerTransport Find(RelayPeerProtocolSession peer, FolderKeys folder)
            => peer.AuthenticatedFolders.Single(f => f.FolderId.AsSpan().SequenceEqual(folder.FolderId())).Transport!;
        IPeerTransport aliceFolder = Find(aliceSession, keys);
        IPeerTransport second = Find(aliceSession, other);
        (await aliceFolder.ReadIndexTargetAsync(timeout.Token)).ShouldBe(0);
        using var duplicate = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var attempt = aliceFolder.ReadBlockAsync(hash, block.Length, duplicate.Token).AsTask();
        await started.Task.WaitAsync(timeout.Token);
        duplicate.Cancel();
        try
        {
            await Should.ThrowAsync<OperationCanceledException>(() => attempt);
            (await second.ReadIndexTargetAsync(timeout.Token)).ShouldBe(0);
        }
        finally { finish.TrySetResult(); }
        byte[] otherHash = Blake3.Hasher.Hash(otherBlock).AsSpan().ToArray();
        (await second.ReadBlockAsync(otherHash, otherBlock.Length, timeout.Token)).ToArray().ShouldBe(otherBlock);
        aliceSession.Closed.IsCompleted.ShouldBeFalse();
        (await aliceFolder.ReadBlockAsync(hash, block.Length, timeout.Token)).ToArray().ShouldBe(block);
        IPeerTransport bobFolder = Find(bobSession, keys);
        (await bobFolder.ReadIndexTargetAsync(timeout.Token)).ShouldBe(0);
        (await bobFolder.ReadBlockAsync(hash, block.Length, timeout.Token)).ToArray().ShouldBe(block);
    }

    [Fact]
    public async Task DisconnectedTrackerRetriesImmediatelyAfterNetworkReturn()
    {
        using var device = Certificate(server: false);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        stop.CancelAfter(TimeSpan.FromSeconds(55));
        string root = Path.GetFullPath(Path.Combine("artifacts", "tests", "tracker-recovery", Guid.NewGuid().ToString("N")));
        using var journal = new DiagnosticJournal(root, "tracker");
        int attempts = 0;
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retried = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        journal.EntryWritten += (entry, _) =>
        {
            if (entry.Event == "tracker.session_failed" && Volatile.Read(ref attempts) == 4) waiting.TrySetResult();
        };
        using var blocked = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork,
            System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
        blocked.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        await using var tracker = new TrackerClient(new Uri($"https://{blocked.LocalEndPoint}"), device, () =>
        {
            if (Interlocked.Increment(ref attempts) == 5) retried.TrySetResult();
            return new Announce { ListenPort = 47821 };
        }, (_, _) => ValueTask.CompletedTask, journal);
        tracker.Start();
        await waiting.Task.WaitAsync(stop.Token);
        tracker.Refresh();
        await Task.Delay(200, stop.Token);
        retried.Task.IsCompleted.ShouldBeFalse();
        tracker.NetworkRestored();
        await retried.Task.WaitAsync(TimeSpan.FromSeconds(4), stop.Token);
    }

    [Fact]
    public async Task NetworkReturnInterruptsStalledTrackerHandshake()
    {
        using var device = Certificate(server: false);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        stop.CancelAfter(TimeSpan.FromSeconds(15));
        using var blocked = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        blocked.Start();
        await using var tracker = new TrackerClient(new Uri($"https://{blocked.LocalEndpoint}"), device,
            () => new Announce { ListenPort = 47821 }, (_, _) => ValueTask.CompletedTask);
        tracker.Start();
        using var original = await blocked.AcceptTcpClientAsync(stop.Token);
        byte[] header = new byte[1];
        await original.GetStream().ReadExactlyAsync(header, stop.Token);
        header[0].ShouldBe((byte)22); // TLS handshake, deliberately left unanswered.
        tracker.IsConnected.ShouldBeFalse();
        tracker.NetworkRestored();
        using var retry = await blocked.AcceptTcpClientAsync(stop.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), stop.Token);
        await retry.GetStream().ReadExactlyAsync(header, stop.Token);
        header[0].ShouldBe((byte)22);
    }

    [Fact]
    public async Task NetworkReturnInterruptsMaximumTrackerBackoffAndCoalescesSignals()
    {
        using var device = Certificate(server: false);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        stop.CancelAfter(TimeSpan.FromSeconds(5));
        await using var tracker = new TrackerClient(new Uri("https://127.0.0.1:47821"), device,
            () => new Announce { ListenPort = 47821 }, (_, _) => ValueTask.CompletedTask, null);
        Task<bool> delay = tracker.WaitToReconnectAsync(TimeSpan.FromSeconds(256), stop.Token);
        tracker.Refresh();
        delay.IsCompleted.ShouldBeFalse();
        tracker.NetworkRestored();
        (await delay).ShouldBeTrue();
        for (int i = 0; i < 50; i++) tracker.NetworkRestored();
        (await tracker.WaitToReconnectAsync(TimeSpan.Zero, stop.Token)).ShouldBeTrue();
        (await tracker.WaitToReconnectAsync(TimeSpan.Zero, stop.Token)).ShouldBeFalse();
    }

    private static TrackerClient Client(Uri origin, X509Certificate2 server, X509Certificate2 identity, byte[] folderId,
        Channel<ServerMessage> messages, DiagnosticJournal? diagnostics = null)
    {
        var announce = new Announce { ListenPort = 47821 };
        announce.FolderIds.Add(ByteString.CopyFrom(folderId));
        return new TrackerClient(origin, identity, () => announce.Clone(),
            (message, _) => { messages.Writer.TryWrite(message.Clone()); return ValueTask.CompletedTask; },
            diagnostics: diagnostics, loopbackServerCertificate: server);
    }

    private static async Task<ServerMessage> ReadUntilAsync(ChannelReader<ServerMessage> messages,
        Func<ServerMessage, bool> match, CancellationToken cancellationToken)
    {
        await foreach (ServerMessage message in messages.ReadAllAsync(cancellationToken))
            if (match(message)) return message;
        throw new EndOfStreamException("Tracker session closed before the expected message.");
    }

    private static JsonElement Event(string directory, string eventName)
    {
        foreach (string line in ReadJournalLines(Path.Combine(directory, "debug.jsonl")))
        {
            using JsonDocument document = JsonDocument.Parse(line);
            if (document.RootElement.GetProperty("eventName").GetString() == eventName)
                return document.RootElement.Clone();
        }
        throw new InvalidOperationException($"Missing diagnostic event {eventName}.");
    }

    private static string[] ReadJournalLines(string path)
    {
        // These assertions observe a live writer. ReadAllLines denies writes
        // while its reader is open, causing TryWrite to drop the very event
        // being awaited. Only parse records whose newline has been written.
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            string snapshot = reader.ReadToEnd();
            int end = snapshot.LastIndexOf('\n');
            return end < 0 ? [] : snapshot[..end].Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }
        catch (FileNotFoundException) { return []; }
    }

    private static X509Certificate2 Certificate(bool server)
    {
        if (server)
        {
            using RSA key = RSA.Create(2048);
            var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
            var names = new SubjectAlternativeNameBuilder();
            names.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(names.Build());
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
            using X509Certificate2 ephemeral = request.CreateSelfSigned(
                DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            return X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx, "server-test"),
                "server-test", X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable);
        }
        using ECDsa deviceKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var deviceRequest = new CertificateRequest("CN=PeerSync Device", deviceKey, HashAlgorithmName.SHA256);
        deviceRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        using X509Certificate2 temporary = deviceRequest.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(temporary.Export(X509ContentType.Pfx, "device-test"),
            "device-test", X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable);
    }

    private sealed class TestHandler(byte[] localId, byte[] block,
        TaskCompletionSource? start = null, TaskCompletionSource? finish = null) : IPeerRequestHandler
    {
        public ValueTask<Hello> ExchangeHelloAsync(Hello hello, CancellationToken cancellationToken)
            => ValueTask.FromResult(new Hello { ProtocolVersion = 1, DeviceId = ByteString.CopyFrom(localId),
                UtcTicks = DateTime.UtcNow.Ticks, Response = true, RequestId = hello.RequestId });
        public ValueTask<long> ReadIndexTargetAsync(CancellationToken cancellationToken)
            => ValueTask.FromResult(0L);
        public ValueTask<PeerIndexPage> ReadIndexAsync(long afterSequence, int limit, CancellationToken cancellationToken)
            => ValueTask.FromResult(new PeerIndexPage(afterSequence, afterSequence, []));
        public async ValueTask<ReadOnlyMemory<byte>> ReadBlockAsync(ReadOnlyMemory<byte> hash, int length,
            CancellationToken cancellationToken)
        {
            start?.TrySetResult();
            if (finish is not null) await finish.Task.WaitAsync(cancellationToken);
            return block;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
