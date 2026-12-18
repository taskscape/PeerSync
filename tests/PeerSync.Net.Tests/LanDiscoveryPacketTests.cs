using System.Net;
using PeerSync.Core.Diagnostics;
using PeerSync.Net.Discovery;
using Shouldly;
using Xunit;
using System.Security.Cryptography;
using System.Net.Sockets;

namespace PeerSync.Net.Tests;

public sealed class LanDiscoveryPacketTests
{
    private static readonly DateTimeOffset Epoch = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    [Fact]
    public void AnnouncementMatchesSharedFolderAndExposesOnlyRotatingTags()
    {
        byte[] device = Enumerable.Range(0, 32).Select(value => (byte)value).ToArray();
        byte[] folder = Enumerable.Range(32, 32).Select(value => (byte)value).ToArray();
        byte[] otherFolder = Enumerable.Repeat((byte)0xA5, 32).ToArray();

        byte[] packet = LanDiscoveryPacket.Create(device, 47821,
            [folder, folder, otherFolder], Epoch);

        packet.Length.ShouldBe(48 + 2 * LanDiscoveryPacket.TagLength);
        packet.AsSpan().IndexOf(folder).ShouldBe(-1);
        LanDiscoveryPacket.TryDecode(packet, out var decoded).ShouldBeTrue();
        decoded.ShouldNotBeNull();
        decoded!.DeviceId.ShouldBe(device);
        decoded.ListenPort.ShouldBe(47821);
        decoded.Hour.ShouldBe(Epoch.ToUnixTimeSeconds() / 3600);
        decoded.FolderTags.Count.ShouldBe(2);
        LanDiscoveryPacket.MatchesAnyFolder(decoded, [folder], Epoch).ShouldBeTrue();
        LanDiscoveryPacket.MatchesAnyFolder(decoded, [Enumerable.Repeat((byte)1, 32).ToArray()], Epoch).ShouldBeFalse();
    }

    [Fact]
    public void RotatingTagAcceptsAdjacentHourButRejectsOlderAnnouncements()
    {
        byte[] device = new byte[32];
        byte[] folder = Enumerable.Repeat((byte)0x81, 32).ToArray();
        DateTimeOffset now = Epoch.AddMinutes(2);
        byte[] previousHour = LanDiscoveryPacket.Create(device, 47821, [folder], Epoch);
        LanDiscoveryPacket.TryDecode(previousHour, out var decoded).ShouldBeTrue();
        LanDiscoveryPacket.MatchesAnyFolder(decoded!, [folder], now).ShouldBeTrue();
        LanDiscoveryPacket.MatchesAnyFolder(decoded!, [folder], now.AddHours(2)).ShouldBeFalse();
    }

    [Fact]
    public void DecoderRejectsTruncatedOversizedAndInvalidPortPackets()
    {
        byte[] valid = LanDiscoveryPacket.Create(new byte[32], 47821, [], Epoch);
        LanDiscoveryPacket.TryDecode(valid.AsSpan(0, valid.Length - 1), out _).ShouldBeFalse();
        LanDiscoveryPacket.TryDecode(new byte[LanDiscoveryPacket.MaximumPacketBytes + 1], out _).ShouldBeFalse();
        valid[13] = 0;
        valid[14] = 0;
        LanDiscoveryPacket.TryDecode(valid, out _).ShouldBeFalse();
    }

    [Fact]
    public void EncoderRejectsInvalidIdentityPortAndTooManyFolders()
    {
        Should.Throw<ArgumentException>(() => LanDiscoveryPacket.Create(new byte[31], 47821, [], Epoch));
        Should.Throw<ArgumentOutOfRangeException>(() => LanDiscoveryPacket.Create(new byte[32], 0, [], Epoch));
        var folders = Enumerable.Range(0, LanDiscoveryPacket.MaximumFolderTags + 1)
            .Select(index => (ReadOnlyMemory<byte>)Enumerable.Repeat((byte)index, 32).ToArray());
        Should.Throw<ArgumentException>(() => LanDiscoveryPacket.Create(new byte[32], 47821, folders, Epoch));
    }

    [Fact]
    public async Task LiveMulticastDiscoversBothPeersOnSelectedInterfaceWithinFiveSeconds()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        byte[] folder = RandomNumberGenerator.GetBytes(32);
        byte[] firstDevice = RandomNumberGenerator.GetBytes(32);
        byte[] secondDevice = RandomNumberGenerator.GetBytes(32);
        var firstFound = new TaskCompletionSource<DiscoveredLanPeer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondFound = new TaskCompletionSource<DiscoveredLanPeer>(TaskCreationOptions.RunContinuationsAsynchronously);
        int? localPort = null;
        if (Environment.GetEnvironmentVariable("PEERSYNC_TEST_LOOPBACK_ONLY") == "1")
        {
            using var reservation = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            localPort = ((IPEndPoint)reservation.Client.LocalEndPoint!).Port;
        }
        await using var first = new LanDiscovery(firstDevice, 47821, () => [(ReadOnlyMemory<byte>)folder])
            { LoopbackPort = localPort };
        await using var second = new LanDiscovery(secondDevice, 47822, () => [(ReadOnlyMemory<byte>)folder])
            { LoopbackPort = localPort };
        first.PeerDiscovered += peer =>
        {
            if (peer.DeviceId.AsSpan().SequenceEqual(secondDevice)) firstFound.TrySetResult(peer);
        };
        second.PeerDiscovered += peer =>
        {
            if (peer.DeviceId.AsSpan().SequenceEqual(firstDevice)) secondFound.TrySetResult(peer);
        };

        first.Start();
        second.Start();
        Task<DiscoveredLanPeer> firstResult = firstFound.Task.WaitAsync(timeout.Token);
        Task<DiscoveredLanPeer> secondResult = secondFound.Task.WaitAsync(timeout.Token);
        await Task.WhenAll(firstResult, secondResult);

        firstResult.Result.DeviceId.ShouldBe(secondDevice);
        firstResult.Result.Port.ShouldBe(47822);
        secondResult.Result.DeviceId.ShouldBe(firstDevice);
        secondResult.Result.Port.ShouldBe(47821);
        IPAddress.IsLoopback(firstResult.Result.Address).ShouldBe(localPort.HasValue);
        IPAddress.IsLoopback(secondResult.Result.Address).ShouldBe(localPort.HasValue);
    }

    [Theory]
    [InlineData(64)]
    [InlineData(65)]
    [InlineData(256)]
    public void RotatingAnnouncementsCoverEveryFolderAndStayWithinPacketBounds(int count)
    {
        var folders = Enumerable.Range(0, count).Select(_ => (ReadOnlyMemory<byte>)RandomNumberGenerator.GetBytes(32)).ToArray();
        int offset = 0;
        var covered = new HashSet<ReadOnlyMemory<byte>>();
        while (offset < count)
        {
            var page = LanDiscovery.NextAnnouncement(folders, ref offset);
            var packet = LanDiscoveryPacket.Create(new byte[32], 47821, page, Epoch);
            LanDiscoveryPacket.TryDecode(packet, out var decoded).ShouldBeTrue();
            foreach (var id in page)
            {
                LanDiscoveryPacket.MatchesAnyFolder(decoded!, [id], Epoch).ShouldBeTrue();
                covered.Add(id).ShouldBeTrue();
            }
        }
        covered.Count.ShouldBe(count);
        LanDiscovery.NextAnnouncement(folders, ref offset).First().ShouldBe(folders[0]);
    }

    [Fact]
    public async Task InitialBindFailureRecoversWhileOtherFamilyIsUnavailable()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var owner = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
            { ExclusiveAddressUse = true };
        owner.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        await using var lan = new LanDiscovery(new byte[32], 47821, () => [])
        {
            SupportsFamily = family => family == AddressFamily.InterNetwork,
            LoopbackPort = ((IPEndPoint)owner.LocalEndPoint!).Port,
        };
        lan.Start();
        lan.IsListening.ShouldBeFalse();
        owner.Dispose();
        while (!lan.IsListening) await Task.Delay(50, timeout.Token);
        lan.Receiver(AddressFamily.InterNetworkV6).ShouldBeNull();
        lan.Receiver(AddressFamily.InterNetwork).ShouldNotBeNull();
    }

    [Fact]
    public async Task ReceiverSurvivesFolderRemovalAndReopensFailedSocket()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        byte[] folder = RandomNumberGenerator.GetBytes(32);
        var found = new TaskCompletionSource<DiscoveredLanPeer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var removed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int fail = 0;
        await using var lan = new LanDiscovery(new byte[32], 47821, () =>
        {
            if (Interlocked.Exchange(ref fail, 0) != 0)
            {
                removed.TrySetResult();
                throw new ObjectDisposedException("folder removed");
            }
            return [folder];
        }) { LoopbackPort = 0 };
        lan.PeerDiscovered += peer => found.TrySetResult(peer);
        lan.Start();
        var original = lan.Receiver(AddressFamily.InterNetwork)!;
        var other = lan.Receiver(AddressFamily.InterNetworkV6);
        original.Dispose();
        while (lan.Receiver(AddressFamily.InterNetwork) is null || lan.Receiver(AddressFamily.InterNetwork) == original)
            await Task.Delay(50, timeout.Token);
        ReferenceEquals(lan.Receiver(AddressFamily.InterNetworkV6), other).ShouldBeTrue();
        using var client = new UdpClient();
        var address = (IPEndPoint)lan.Receiver(AddressFamily.InterNetwork)!.LocalEndPoint!;
        byte[] packet = LanDiscoveryPacket.Create(RandomNumberGenerator.GetBytes(32), 47822, [folder]);
        Interlocked.Exchange(ref fail, 1);
        await client.SendAsync(packet, address, timeout.Token);
        await removed.Task.WaitAsync(timeout.Token);
        await client.SendAsync(packet, address, timeout.Token);
        (await found.Task.WaitAsync(timeout.Token)).Port.ShouldBe(47822);
    }

    [Fact]
    public async Task AddressRefreshRejoinsUnchangedInterfacesAndRetriesFailedMemberships()
    {
        await using var discovery = new LanDiscovery(new byte[32], 47821, static () => []);
        var joined = new HashSet<int> { 7, 8 };
        var desired = new HashSet<int> { 7, 9 };
        var dropped = new List<int>();
        var added = new List<int>();

        discovery.ReconcileMemberships(joined, desired, dropped.Add, added.Add, "ipv4");
        dropped.ShouldBe([7, 8]);
        added.ShouldBe([7, 9]);
        joined.SetEquals(desired).ShouldBeTrue();

        desired = [9];
        discovery.ReconcileMemberships(joined, desired, dropped.Add,
            _ => throw new SocketException((int)SocketError.NetworkDown), "ipv4");
        joined.ShouldBeEmpty();

        discovery.ReconcileMemberships(joined, desired, dropped.Add, added.Add, "ipv4");
        joined.SetEquals(desired).ShouldBeTrue();
    }

    [Fact]
    public async Task ShutdownDuringLanAnnouncementDoesNotLogDisposedSocketAsFailure()
    {
        string root = Path.Combine(Path.GetTempPath(), "PeerSync-LanShutdown-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string log = Path.Combine(root, "debug.jsonl");
            using var journal = new DiagnosticJournal(root, "lan_shutdown", debugEnabled: true);
            int port;
            using (var reservation = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
                port = ((IPEndPoint)reservation.Client.LocalEndPoint!).Port;
            var discovery = new LanDiscovery(RandomNumberGenerator.GetBytes(32), 47821,
                static () => [], journal) { LoopbackPort = port };
            discovery.Start();
            await discovery.DisposeAsync();

            string records = File.ReadAllText(log);
            records.ShouldContain("discovery.lan_stopped");
            records.ShouldNotContain("discovery.lan_announce_failed");
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
