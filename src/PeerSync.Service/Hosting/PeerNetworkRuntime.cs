using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Quic;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Google.Protobuf;
using PeerSync.Core.Diagnostics;
using PeerSync.Core.Settings;
using PeerSync.Engine.Sync;
using PeerSync.Net.Connections;
using PeerSync.Net.Discovery;
using PeerSync.Net.Quic;
using PeerSync.Net.Rendezvous;
using PeerSync.Net.Relay;
using PeerSync.Net.Nat;
using PeerSync.Net.Security;
using PeerSync.Net.Tcp;
using PeerSync.Protocol.Handshake;
using PeerSync.Protocol.Wire;
using PeerSync.Service.Control;
using PeerSync.Storage.FolderDb;
using PeerSync.Rendezvous.Contracts.V1;
using RendezvousEndpoint = PeerSync.Rendezvous.Contracts.V1.Endpoint;

namespace PeerSync.Service.Hosting;

/// <summary>Owns the installed service's authenticated peer listener, discovery, reconnects and folder passes.</summary>
internal sealed class PeerNetworkRuntime : IAsyncDisposable
{
    private static readonly TimeSpan SyncInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ListenerBindRetryWindow = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ListenerBindRetryDelay = TimeSpan.FromMilliseconds(250);
    private readonly X509Certificate2 certificate;
    private readonly byte[] localDeviceId;
    private readonly Func<IReadOnlyList<InstalledFolderHost.FolderRuntime>> getFolders;
    private readonly DiagnosticJournal? diagnostics;
    private readonly ControlStatusRuntime status;
    private readonly TimeProvider timeProvider;
    private readonly QuicPeerOptions options;
    private readonly RegistrationList relayRegistrations;
    private readonly TcpPeerProtocolOptions tcpProtocolOptions;
    private readonly TcpPeerOptions tcpOptions;
    private readonly ConnectionManager connections;
    private readonly CancellationTokenSource stopping = new();
    private readonly PeerEndpointCatalog endpoints;
    private sealed record Maintainer(Task Worker, SemaphoreSlim RouteChanged);
    private readonly ConcurrentDictionary<string, Maintainer> maintainers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, Task> sessionWorkers = new();
    private readonly ConcurrentDictionary<Guid, Task> relayAcceptWorkers = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<RelayOffer>> pendingRelayOffers = new(StringComparer.Ordinal);
    private readonly RelayPresenceCatalog relayPresence = new();
    private readonly ConcurrentDictionary<Guid, IAsyncDisposable> sessions = new();
    private readonly object networkRecoveryGate = new();
    private readonly object maintainerGate = new();
    private Task? networkRecoveryTask;
    private bool networkRecoveryRequested;
    private bool networkChanged;
    private ICollection<Guid>? pendingSessionResets;
    private readonly SemaphoreSlim discoveryGate = new(1, 1);
    private DeviceSettings discoverySettings = new();
    internal bool LoopbackDiscoveryOnly { get; set; }
    internal bool HasLanDiscovery => discovery?.IsListening == true;
    private string? pendingNetworkRecoveryReason;
    private int coalescedNetworkRecoveryRequests;
    private QuicPeerListener? listener;
    private TcpPeerListener? tcpListener;
    private LanDiscovery? discovery;
    private PredefinedHosts? predefinedHosts;
    private readonly List<TrackerClient> trackers = [];
    private bool useRelay;
    private PortMapper? portMapper;
    private Task? acceptTask;
    private int disposed;

    public Task Completion => acceptTask ?? Task.CompletedTask;

    private PeerNetworkRuntime(X509Certificate2 certificate, byte[] localDeviceId,
        Func<IReadOnlyList<InstalledFolderHost.FolderRuntime>> getFolders, ControlStatusRuntime status,
        Action<byte[], byte[]> recordPending, DiagnosticJournal? diagnostics, TimeProvider? timeProvider)
    {
        this.certificate = certificate;
        this.localDeviceId = localDeviceId.ToArray();
        this.getFolders = getFolders;
        this.status = status;
        this.diagnostics = diagnostics;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        endpoints = new PeerEndpointCatalog(this.timeProvider, diagnostics: diagnostics);
        options = new QuicPeerOptions
        {
            Certificate = certificate,
            CreateHello = () => new Hello { ProtocolVersion = 1, UtcTicks = this.timeProvider.GetUtcNow().UtcTicks },
            Folders = new RegistrationList(getFolders, recordPending),
            IsDevicePinned = IsDevicePinned,
            Diagnostics = diagnostics,
            DeviceName = Environment.MachineName,
        };
        relayRegistrations = new RegistrationList(
            () => getFolders().Where(folder => folder.Settings.UseTracker && folder.Settings.UseRelay).ToArray(),
            recordPending);
        tcpProtocolOptions = new TcpPeerProtocolOptions
        {
            CreateHello = options.CreateHello, Folders = options.Folders, Diagnostics = diagnostics,
            AddStrike = options.AddStrike, DeviceName = options.DeviceName, ClientVersion = options.ClientVersion,
            RequestTimeout = options.RequestTimeout,
            MaximumConcurrentBlockRequests = TcpPeerSession.MaximumDataConnections,
        };
        tcpOptions = new TcpPeerOptions
        {
            Certificate = certificate, IsDevicePinned = IsDevicePinned, Diagnostics = diagnostics,
        };
        connections = new ConnectionManager(localDeviceId, diagnostics);
        connections.Authenticated += OnAuthenticated;
    }

    public static async Task<PeerNetworkRuntime> StartAsync(X509Certificate2 certificate, byte[] deviceId,
        Func<IReadOnlyList<InstalledFolderHost.FolderRuntime>> getFolders, DeviceSettings deviceSettings, ControlStatusRuntime status,
        Action<byte[], byte[]> recordPending, DiagnosticJournal? diagnostics, CancellationToken cancellationToken, TimeProvider? timeProvider = null)
    {
        var runtime = new PeerNetworkRuntime(certificate, deviceId, getFolders, status, recordPending, diagnostics, timeProvider);
        runtime.useRelay = deviceSettings.UseRelay;
        runtime.discoverySettings = deviceSettings;
        try
        {
            if (!QuicListener.IsSupported)
            {
                diagnostics?.TryWrite(new("service.quic_unavailable", "peer_network")
                    { Level = DiagnosticLevel.Error, ErrorCode = "platform_not_supported" });
                throw new PlatformNotSupportedException("The installed service requires Windows QUIC support.");
            }

            (runtime.listener, runtime.tcpListener) = await BindListenersAsync(deviceSettings.ListenPort,
                runtime.options, runtime.tcpOptions, diagnostics, cancellationToken).ConfigureAwait(false);
            runtime.acceptTask = SuperviseListenersAsync(runtime.AcceptQuicLoopAsync,
                runtime.AcceptTcpLoopAsync, runtime.stopping.Token);
            diagnostics?.TryWrite(new("service.quic_listener_ready", "peer_network")
                { Transport = DiagnosticTransport.Quic, ItemsChanged = deviceSettings.ListenPort });
            diagnostics?.TryWrite(new("service.tcp_listener_ready", "peer_network")
                { Transport = DiagnosticTransport.Tcp, ItemsChanged = deviceSettings.ListenPort });

            await runtime.RefreshLanDiscoveryAsync(deviceSettings, cancellationToken).ConfigureAwait(false);

            runtime.predefinedHosts = new PredefinedHosts(() => getFolders().SelectMany(folder => folder.Settings.PredefinedHosts)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), runtime.DialPredefinedHostAsync, diagnostics);
            runtime.predefinedHosts.Start();
            if (deviceSettings.UsePortMapping)
            {
                runtime.portMapper = new PortMapper(deviceSettings.ListenPort, diagnostics, runtime.timeProvider);
                runtime.portMapper.MappingsChanged += runtime.RefreshTrackerAnnouncements;
                runtime.portMapper.Start();
            }
            foreach (string serverText in deviceSettings.RendezvousServers.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!Uri.TryCreate(serverText, UriKind.Absolute, out Uri? server))
                {
                    diagnostics?.TryWrite(new("tracker.server_invalid", "rendezvous")
                    { Level = DiagnosticLevel.Warning, ErrorCode = "invalid_uri" });
                    continue;
                }
                try
                {
                    var tracker = new TrackerClient(server, certificate,
                        () => runtime.CreateAnnouncement(deviceSettings.ListenPort),
                        (message, token) => runtime.OnTrackerMessageFromServerAsync(server, message, token), diagnostics);
                    runtime.trackers.Add(tracker);
                    tracker.Start();
                }
                catch (ArgumentException error)
                {
                    diagnostics?.TryWrite(new("tracker.server_invalid", "rendezvous")
                    { Level = DiagnosticLevel.Warning, ErrorCode = error.GetType().Name, Exception = error, HResult = error.HResult });
                }
            }
            return runtime;
        }
        catch
        {
            await runtime.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<(QuicPeerListener Quic, TcpPeerListener Tcp)> BindListenersAsync(int port,
        QuicPeerOptions quicOptions, TcpPeerOptions tcpOptions, DiagnosticJournal? diagnostics,
        CancellationToken cancellationToken)
    {
        long started = Stopwatch.GetTimestamp();
        int retries = 0;
        var endpoint = new IPEndPoint(Socket.OSSupportsIPv6 ? IPAddress.IPv6Any : IPAddress.Any, port);
        while (true)
        {
            QuicPeerListener? quic = null;
            TcpPeerListener? tcp = null;
            try
            {
                quic = await QuicPeerListener.ListenAsync(endpoint, quicOptions, cancellationToken).ConfigureAwait(false);
                tcp = TcpPeerListener.Listen(endpoint, tcpOptions);
                if (retries != 0)
                    diagnostics?.TryWrite(new("service.listener_bind_recovered", "peer_network")
                    { ItemsVisited = retries, ElapsedMilliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds });
                return (quic, tcp);
            }
            catch (SocketException error) when (endpoint.Address.Equals(IPAddress.IPv6Any) && Socket.OSSupportsIPv4
                && error.SocketErrorCode is SocketError.AddressFamilyNotSupported or SocketError.AddressNotAvailable
                    or SocketError.ProtocolNotSupported or SocketError.OperationNotSupported)
            {
                if (tcp is not null) await tcp.DisposeAsync().ConfigureAwait(false);
                if (quic is not null) await quic.DisposeAsync().ConfigureAwait(false);
                diagnostics?.TryWrite(new("service.listener_ipv4_only", "peer_network")
                { Level = DiagnosticLevel.Warning, ErrorCode = error.SocketErrorCode.ToString() });
                endpoint = new IPEndPoint(IPAddress.Any, port);
            }
            catch (SocketException error) when (error.SocketErrorCode == SocketError.AddressAlreadyInUse
                && Stopwatch.GetElapsedTime(started) < ListenerBindRetryWindow)
            {
                if (tcp is not null) await tcp.DisposeAsync().ConfigureAwait(false);
                if (quic is not null) await quic.DisposeAsync().ConfigureAwait(false);
                if (++retries == 1)
                    diagnostics?.TryWrite(new("service.listener_bind_retry", "peer_network")
                    { Level = DiagnosticLevel.Warning, ErrorCode = "address_in_use", NativeError = error.NativeErrorCode,
                        RetryInMilliseconds = (int)ListenerBindRetryDelay.TotalMilliseconds });
                await Task.Delay(ListenerBindRetryDelay, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                if (tcp is not null) await tcp.DisposeAsync().ConfigureAwait(false);
                if (quic is not null) await quic.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
    }

    private static AuthDecision Authorize(InstalledFolderHost.FolderRuntime folder, byte[] deviceId,
        Action<byte[], byte[]> recordPending)
    {
        DeviceRow? row = folder.Index.Devices.Find(deviceId);
        if (row?.Approval == DeviceApproval.Blocked || row is { Approval: DeviceApproval.Approved, Pinned: false })
            return AuthDecision.Denied;
        if (row is { Approval: DeviceApproval.Approved, Pinned: true }) return AuthDecision.Allowed;
        if (!folder.Settings.RequireApproval) return AuthDecision.Allowed;
        recordPending(folder.Keys.FolderId(), deviceId);
        return AuthDecision.Pending;
    }

    private bool IsDevicePinned(byte[] deviceId) => getFolders().Any(folder =>
    {
        DeviceRow? row = folder.Index.Devices.Find(deviceId);
        // Device identity is certificate-bound; folder membership and its approval policy
        // are checked only after the folder proof. Unknown peers must reach that decision
        // so RequireApproval can report Pending rather than making approval impossible.
        return row?.Approval != DeviceApproval.Blocked && row is not { Approval: DeviceApproval.Approved, Pinned: false };
    });

    internal static async Task SuperviseListenersAsync(Func<CancellationToken, Task> quic,
        Func<CancellationToken, Task> tcp, CancellationToken token)
    {
        using var listeners = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task first = quic(listeners.Token), second = tcp(listeners.Token);
        Task finished = await Task.WhenAny(first, second).ConfigureAwait(false);
        // The host observes the pair as one component. Stop the surviving loop
        // immediately, then drain both before releasing their shared resources.
        await listeners.CancelAsync().ConfigureAwait(false);
        try { await Task.WhenAll(first, second).ConfigureAwait(false); }
        catch (OperationCanceledException) when (finished.IsCompletedSuccessfully || token.IsCancellationRequested) { }
        if (!token.IsCancellationRequested)
            throw new InvalidOperationException("A peer listener stopped unexpectedly.");
    }

    private async Task AcceptQuicLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                QuicPeerSession session;
                try { session = await listener!.AcceptAsync(cancellationToken).ConfigureAwait(false); }
                catch (Exception error) when (!cancellationToken.IsCancellationRequested &&
                    (error is AuthenticationException or OperationCanceledException or InvalidDataException or TimeoutException
                     || error is IOException and not QuicException
                     || error is QuicException { QuicError: QuicError.StreamAborted or QuicError.ConnectionAborted
                         or QuicError.ConnectionIdle or QuicError.ConnectionTimeout }))
                {
                    // AcceptAsync has already disposed the accepted connection. A
                    // peer can reset Hello or never open its authenticated folder
                    // stream. Reject only that connection and keep listening.
                    diagnostics?.TryWrite(new("service.incoming_peer_rejected", "peer_network")
                        { Level = DiagnosticLevel.Debug, Transport = DiagnosticTransport.Quic,
                            ErrorCode = error.GetType().Name, Exception = error, HResult = error.HResult });
                    continue;
                }
                TrackSession(session);
                try { await connections.RegisterIncomingAsync(ManagedPeerConnection.FromQuic(session), cancellationToken).ConfigureAwait(false); }
                catch (Exception error) when (error is AuthenticationException or IOException or OperationCanceledException
                    or ObjectDisposedException)
                {
                    diagnostics?.TryWrite(new("service.incoming_peer_rejected", "peer_network")
                        { Level = DiagnosticLevel.Debug, ErrorCode = error.GetType().Name, Exception = error, HResult = error.HResult });
                    try { await session.DisposeAsync().ConfigureAwait(false); } catch { }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        // The folder-stream wait wraps cancellation in TimeoutException, even
        // when network recovery or shutdown cancelled the listener's token.
        catch (TimeoutException) when (cancellationToken.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested) { }
        catch (QuicException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception error)
        {
            diagnostics?.TryWrite(new("service.peer_accept_failed", "peer_network")
                { Level = DiagnosticLevel.Error, ErrorCode = error.GetType().Name, Exception = error, HResult = error.HResult });
            throw;
        }
    }

    private async Task AcceptTcpLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                TcpPeerSession raw = await tcpListener!.AcceptAsync(cancellationToken).ConfigureAwait(false);
                TcpPeerProtocolSession session;
                try
                {
                    session = await TcpPeerProtocolSession.StartAsync(raw, tcpProtocolOptions,
                        initiator: false, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception error) when (error is AuthenticationException or IOException or OperationCanceledException
                    or ObjectDisposedException or InvalidDataException)
                {
                    diagnostics?.TryWrite(new("service.incoming_peer_rejected", "peer_network")
                        { Level = DiagnosticLevel.Debug, Transport = DiagnosticTransport.Tcp,
                            ErrorCode = error.GetType().Name, Exception = error, HResult = error.HResult });
                    try { await raw.DisposeAsync().ConfigureAwait(false); } catch { }
                    continue;
                }
                TrackSession(session.SessionId, session, session.Closed);
                try { await connections.RegisterIncomingAsync(ManagedPeerConnection.FromTcp(session), cancellationToken).ConfigureAwait(false); }
                catch (Exception error) when (error is AuthenticationException or IOException or OperationCanceledException
                    or ObjectDisposedException)
                {
                    diagnostics?.TryWrite(new("service.incoming_peer_rejected", "peer_network")
                        { Level = DiagnosticLevel.Debug, Transport = DiagnosticTransport.Tcp,
                            ErrorCode = error.GetType().Name, Exception = error, HResult = error.HResult });
                    try { await session.DisposeAsync().ConfigureAwait(false); } catch { }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception error)
        {
            diagnostics?.TryWrite(new("service.peer_accept_failed", "peer_network")
                { Level = DiagnosticLevel.Error, Transport = DiagnosticTransport.Tcp,
                    ErrorCode = error.GetType().Name, Exception = error, HResult = error.HResult });
            throw;
        }
    }

    private void OnLanPeerDiscovered(DiscoveredLanPeer peer)
    {
        if (peer.DeviceId.AsSpan().SequenceEqual(localDeviceId)) return;
        var endpoint = new IPEndPoint(peer.Address, peer.Port);
        string id = Convert.ToHexString(peer.DeviceId);
        bool changed = RememberEndpoint(id, endpoint, ConnectionSource.Lan);
        diagnostics?.TryWrite(new("service.lan_peer_discovered", "peer_network")
            { Transport = DiagnosticTransport.Quic, RemoteAddress = peer.Address });
        EnsureMaintainer(id, peer.DeviceId, changed);
    }

    private Announce CreateAnnouncement(int port)
    {
        var announce = new Announce { ListenPort = (uint)port };
        foreach (InstalledFolderHost.FolderRuntime folder in getFolders().Where(item => item.Settings.UseTracker).Take(500))
            announce.FolderIds.Add(ByteString.CopyFrom(folder.Keys.FolderId()));
        try
        {
            foreach (IPAddress address in SelectLocalAddresses(NetworkInterface.GetAllNetworkInterfaces()
                .Where(nic => nic.OperationalStatus == OperationalStatus.Up)
                .SelectMany(nic => nic.GetIPProperties().UnicastAddresses)
                .Select(unicast => unicast.Address), SupportsFamily))
                announce.LocalEndpoints.Add(new RendezvousEndpoint { Address = address.ToString(), Port = (uint)port });
        }
        catch (NetworkInformationException error)
        {
            diagnostics?.TryWrite(new("tracker.local_addresses_unavailable", "rendezvous")
            { Level = DiagnosticLevel.Warning, ErrorCode = error.GetType().Name, Exception = error, HResult = error.HResult });
        }
        if (portMapper is not null)
            foreach (IPEndPoint endpoint in portMapper.PublicEndpoints.Where(endpoint =>
                SupportsFamily(endpoint.Address.AddressFamily) && IsDialableUnicast(endpoint.Address)).Take(4))
                announce.LocalEndpoints.Add(new RendezvousEndpoint
                { Address = endpoint.Address.ToString(), Port = (uint)endpoint.Port });
        return announce;
    }

    private void RefreshTrackerAnnouncements()
    {
        foreach (TrackerClient tracker in trackers) tracker.Refresh();
    }

    private ValueTask OnTrackerMessageAsync(Uri server, ServerMessage message, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        switch (message.PayloadCase)
        {
            case ServerMessage.PayloadOneofCase.ObservedAddress:
                diagnostics?.TryWrite(new("tracker.observed_address", "rendezvous")
                { Transport = DiagnosticTransport.Http2,
                    SessionId = message.ObservedAddress.SessionId.Length == 16
                        ? new Guid(message.ObservedAddress.SessionId.Span) : null,
                    RemoteAddress = IPAddress.TryParse(message.ObservedAddress.Endpoint.Address, out IPAddress? observed)
                        ? observed : null,
                    RemotePort = (int)message.ObservedAddress.Endpoint.Port });
                break;
            case ServerMessage.PayloadOneofCase.PeerList:
                if (!getFolders().Any(folder => folder.Settings.UseTracker
                    && folder.Keys.FolderId().AsSpan().SequenceEqual(message.PeerList.FolderId.Span))) break;
                bool relayEnabled = useRelay && getFolders().Any(folder => folder.Settings.UseTracker
                    && folder.Settings.UseRelay
                    && folder.Keys.FolderId().AsSpan().SequenceEqual(message.PeerList.FolderId.Span));
                var present = new HashSet<string>(StringComparer.Ordinal);
                var discovered = new List<(string Key, byte[] DeviceId, bool HasDirectEndpoint, bool Changed)>();
                string folderFingerprint = DiagnosticFingerprint.FromId(message.PeerList.FolderId.Span);
                if (message.PeerList.FolderFull)
                {
                    diagnostics?.TryWrite(new("tracker.folder_full", "rendezvous")
                    { Level = DiagnosticLevel.Warning, FolderFingerprint = folderFingerprint, ErrorCode = "folder_capacity" });
                    relayPresence.Update(server, message.PeerList.FolderId.Span, present, false, timeProvider.GetUtcNow());
                    break;
                }
                foreach (Peer peer in message.PeerList.Peers.Take(1024))
                {
                    if (peer.DeviceId.Length != 32 || peer.DeviceId.Span.SequenceEqual(localDeviceId)) continue;
                    string key = Convert.ToHexString(peer.DeviceId.Span);
                    present.Add(key);
                    int accepted = 0;
                    bool changed = false;
                    foreach (RendezvousEndpoint endpoint in peer.Endpoints.Take(16))
                    {
                        if (!IPAddress.TryParse(endpoint.Address, out IPAddress? address)
                            || endpoint.Port is < 1 or > 65535 || !IsDialableUnicast(address)) continue;
                        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
                        changed |= RememberEndpoint(key, new IPEndPoint(address, (int)endpoint.Port), ConnectionSource.Public);
                        accepted++;
                    }
                    discovered.Add((key, peer.DeviceId.ToByteArray(), accepted != 0, changed));
                }
                var newRelays = relayPresence.Update(server, message.PeerList.FolderId.Span, present,
                    relayEnabled, timeProvider.GetUtcNow());
                foreach (var peer in discovered)
                {
                    diagnostics?.TryWrite(new("tracker.peer_seen", "rendezvous")
                    { FolderFingerprint = folderFingerprint,
                        PeerFingerprint = DiagnosticFingerprint.FromId(peer.DeviceId),
                        ItemsVisited = peer.HasDirectEndpoint ? 1 : 0,
                        ItemsChanged = relayEnabled ? 1 : 0 });
                    if (peer.HasDirectEndpoint || relayEnabled)
                        EnsureMaintainer(peer.Key, peer.DeviceId, peer.Changed || newRelays.Contains(peer.Key));
                    else diagnostics?.TryWrite(new("tracker.peer_without_route", "rendezvous")
                    { Level = DiagnosticLevel.Warning, FolderFingerprint = folderFingerprint,
                        PeerFingerprint = DiagnosticFingerprint.FromId(peer.DeviceId),
                        ErrorCode = "no_direct_endpoint_or_relay" });
                }
                diagnostics?.TryWrite(new("tracker.peer_list_received", "rendezvous")
                { FolderFingerprint = folderFingerprint, ItemsVisited = message.PeerList.Peers.Count,
                    ItemsChanged = discovered.Count, ItemsDeferred = discovered.Count(peer => !peer.HasDirectEndpoint && !relayEnabled) });
                break;
            case ServerMessage.PayloadOneofCase.PunchNow:
                diagnostics?.TryWrite(new("tracker.punch_introduction_received", "rendezvous")
                { ItemsVisited = message.PunchNow.Endpoints.Count });
                break;
            case ServerMessage.PayloadOneofCase.RelayOffer:
                diagnostics?.TryWrite(new("tracker.relay_offer_received", "rendezvous")
                { SessionId = message.RelayOffer.SessionId.Length == 16
                    ? new Guid(message.RelayOffer.SessionId.Span) : null,
                    PeerFingerprint = message.RelayOffer.PeerDeviceId.Length == 32
                    ? DiagnosticFingerprint.FromId(message.RelayOffer.PeerDeviceId.Span) : null });
                break;
        }
        return ValueTask.CompletedTask;
    }

    private bool SupportsFamily(AddressFamily family) => family == AddressFamily.InterNetwork
        ? Socket.OSSupportsIPv4 : family == AddressFamily.InterNetworkV6
            && tcpListener?.LocalEndPoint.AddressFamily == family && listener?.LocalEndPoint.AddressFamily == family;

    // Reserve room for both families even on multi-adapter systems.
    internal static IEnumerable<IPAddress> SelectLocalAddresses(IEnumerable<IPAddress> addresses, Func<AddressFamily, bool> bound)
        => addresses.Select(address => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address)
            .Where(address => bound(address.AddressFamily) && IsDialableUnicast(address)).Distinct()
            .GroupBy(address => address.AddressFamily)
            .SelectMany(group => group.Select((address, rank) => (address, rank)))
            .OrderBy(item => item.rank).Take(4).Select(item => item.address);

    internal static bool IsDialableUnicast(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any)
            || address.Equals(IPAddress.IPv6Any)) return false;
        if (address.AddressFamily == AddressFamily.InterNetwork)
            return address.GetAddressBytes()[0] is > 0 and < 224;
        return !address.IsIPv6Multicast && !address.IsIPv6LinkLocal && !address.IsIPv6SiteLocal;
    }

    private ValueTask OnTrackerMessageFromServerAsync(Uri server, ServerMessage message,
        CancellationToken cancellationToken)
    {
        ValueTask result = OnTrackerMessageAsync(server, message, cancellationToken);
        if (message.PayloadCase != ServerMessage.PayloadOneofCase.RelayOffer
            || !useRelay || relayRegistrations.Count == 0) return result;
        RelayOffer offer = message.RelayOffer;
        if (offer.PeerDeviceId.Length != 32 || offer.Token.Length != 32 || offer.SessionId.Length != 16
            || offer.PeerDeviceId.Span.SequenceEqual(localDeviceId)) return result;
        string key = RelayOfferKey(server, offer.PeerDeviceId.Span);
        if (offer.Initiator)
        {
            if (pendingRelayOffers.TryGetValue(key, out TaskCompletionSource<RelayOffer>? pending))
                pending.TrySetResult(offer.Clone());
            return result;
        }
        Guid id = new(offer.SessionId.Span);
        if (relayAcceptWorkers.Count >= 16 || relayAcceptWorkers.ContainsKey(id)) return result;
        Task worker = AcceptRelayAsync(server, offer.Clone(), stopping.Token);
        if (!relayAcceptWorkers.TryAdd(id, worker)) return result;
        _ = worker.ContinueWith(completed =>
        {
            relayAcceptWorkers.TryRemove(new KeyValuePair<Guid, Task>(id, completed));
            if (completed.IsFaulted)
                diagnostics?.TryWrite(new("service.relay_accept_failed", "relay")
                { Level = DiagnosticLevel.Warning, SessionId = id, Exception = completed.Exception,
                    ErrorCode = completed.Exception?.GetBaseException().GetType().Name,
                    HResult = completed.Exception?.GetBaseException().HResult });
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return result;
    }

    private async Task AcceptRelayAsync(Uri server, RelayOffer offer, CancellationToken cancellationToken)
    {
        if (!useRelay || relayRegistrations.Count == 0) return;
        if (connections.TryGetConnected(offer.PeerDeviceId.Span, out var current) && current is not null) return;
        RelayTransport transport = await RelayClient.ConnectAsync(server, offer, certificate, IsDevicePinned,
            cancellationToken).ConfigureAwait(false);
        RelayPeerProtocolSession session = await RelayPeerProtocolSession.StartAsync(transport, options.CreateHello,
            relayRegistrations, diagnostics, options.AddStrike, options.RequestTimeout, cancellationToken)
            .ConfigureAwait(false);
        TrackSession(session.SessionId, session, session.Closed);
        try { await connections.RegisterIncomingAsync(new ManagedPeerConnection(session.SessionId,
            session.LocalDeviceId, session.RemoteDeviceId, false, session, session.Closed), cancellationToken)
                .ConfigureAwait(false); }
        catch { await session.DisposeAsync().ConfigureAwait(false); throw; }
    }

    private async ValueTask<ManagedPeerConnection> DialRelayAsync(TrackerClient tracker, Uri server,
        byte[] peerId, byte[] folderId, CancellationToken cancellationToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        string key = RelayOfferKey(server, peerId);
        var completion = new TaskCompletionSource<RelayOffer>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!pendingRelayOffers.TryAdd(key, completion)) throw new IOException("A relay offer is already pending.");
        try
        {
            string peerFingerprint = DiagnosticFingerprint.FromId(peerId);
            string folderFingerprint = DiagnosticFingerprint.FromId(folderId);
            if (!tracker.RequestRelay(peerId, folderId))
            {
                diagnostics?.TryWrite(new("service.relay_request_rejected", "relay")
                { Level = DiagnosticLevel.Warning, PeerFingerprint = peerFingerprint,
                    FolderFingerprint = folderFingerprint, ErrorCode = "tracker_unavailable_or_queue_full" });
                throw new IOException("Tracker is not connected or its outgoing queue is full.");
            }
            diagnostics?.TryWrite(new("service.relay_request_queued", "relay")
            { PeerFingerprint = peerFingerprint, FolderFingerprint = folderFingerprint });
            RelayOffer offer;
            try
            {
                offer = await completion.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException error)
            {
                diagnostics?.TryWrite(new("service.relay_offer_timeout", "relay")
                { Level = DiagnosticLevel.Warning, PeerFingerprint = peerFingerprint,
                    FolderFingerprint = folderFingerprint, ErrorCode = "offer_timeout",
                    HResult = error.HResult, Exception = error });
                throw;
            }
            RelayTransport transport = await RelayClient.ConnectAsync(server, offer, certificate,
                IsDevicePinned, cancellationToken).ConfigureAwait(false);
            RelayPeerProtocolSession session = await RelayPeerProtocolSession.StartAsync(transport,
                options.CreateHello, relayRegistrations, diagnostics, options.AddStrike, options.RequestTimeout,
                cancellationToken).ConfigureAwait(false);
            TrackSession(session.SessionId, session, session.Closed);
            return new ManagedPeerConnection(session.SessionId, session.LocalDeviceId, session.RemoteDeviceId,
                true, session, session.Closed);
        }
        finally { pendingRelayOffers.TryRemove(key, out _); }
    }

    private static string RelayOfferKey(Uri server, ReadOnlySpan<byte> peerId)
        => server.AbsoluteUri + "|" + Convert.ToHexString(peerId);

    internal int MaintainerCount => maintainers.Count;

    private void EnsureMaintainer(string key, byte[] deviceId, bool wake = false)
    {
        Task task;
        SemaphoreSlim routeChanged;
        lock (maintainerGate)
        {
            if (stopping.IsCancellationRequested) return;
            if (maintainers.TryGetValue(key, out var existing) && !existing.Worker.IsCompleted)
            {
                // Refreshing an unchanged address must not defeat backoff.
                if (wake && existing.RouteChanged.CurrentCount == 0) existing.RouteChanged.Release();
                return;
            }
            routeChanged = new SemaphoreSlim(0, 1);
            task = connections.MaintainConnectionAsync(deviceId, token =>
            {
                token.ThrowIfCancellationRequested();
                var candidates = endpoints.Snapshot(key).SelectMany(CreateTransportCandidates).ToList();
                if (useRelay)
                    foreach (TrackerClient tracker in trackers.Where(item => item.IsConnected))
                    {
                        Uri server = tracker.Server;
                        if (relayPresence.TryGetFolder(server, key, folderKey =>
                            getFolders().Any(folder => folder.Settings.UseTracker && folder.Settings.UseRelay
                                && Convert.ToHexString(folder.Keys.FolderId()) == folderKey),
                            timeProvider.GetUtcNow(), out byte[]? folderId))
                        {
                            candidates.Add(new ConnectionCandidate(ConnectionSource.Relay,
                                token => DialRelayAsync(tracker, server, deviceId, folderId!, token)));
                        }
                    }
                diagnostics?.TryWrite(new("service.peer_candidate_inventory", "peer_network")
                { PeerFingerprint = DiagnosticFingerprint.FromId(deviceId), ItemsVisited = candidates.Count,
                    ItemsChanged = candidates.Count(candidate => candidate.Source == ConnectionSource.Relay),
                    ItemsDeferred = trackers.Count(tracker => !tracker.IsConnected) });
                return ValueTask.FromResult<IReadOnlyList<ConnectionCandidate>>(candidates);
            }, routeChanged, stopping.Token);
            maintainers[key] = new(task, routeChanged);
        }
        _ = task.ContinueWith(completed =>
        {
            lock (maintainerGate)
            {
                if (maintainers.TryGetValue(key, out var current) && ReferenceEquals(current.Worker, completed))
                {
                    maintainers.TryRemove(key, out _);
                    // An announcement can arrive after the idle wait expires
                    // but before its worker publishes completion.
                    if (completed.IsCompletedSuccessfully && routeChanged.CurrentCount != 0)
                        EnsureMaintainer(key, deviceId);
                }
            }
            routeChanged.Dispose();
            if (completed.IsFaulted)
                diagnostics?.TryWrite(new("service.peer_reconnect_stopped", "peer_network")
                    { Level = DiagnosticLevel.Error, Exception = completed.Exception,
                        ErrorCode = completed.Exception?.GetBaseException().GetType().Name,
                        HResult = completed.Exception?.GetBaseException().HResult });
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    internal void RequestNetworkRecovery(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        lock (networkRecoveryGate)
        {
            if (Volatile.Read(ref disposed) != 0 || stopping.IsCancellationRequested) return;
            if (networkRecoveryRequested || networkRecoveryTask is { IsCompleted: false })
                coalescedNetworkRecoveryRequests++;
            bool changed = reason is "network_change" or "power_resume";
            // A fresh dial during the delay already uses the new network.
            // Policy changes also need to reset handshakes still in flight
            // at the event, even when coalesced with an address change.
            if (!networkRecoveryRequested || pendingSessionResets is not null)
                pendingSessionResets = changed ? sessions.Keys : null;
            networkRecoveryRequested = true;
            networkChanged |= changed;
            pendingNetworkRecoveryReason = reason;
            if (networkRecoveryTask is null || networkRecoveryTask.IsCompleted)
                networkRecoveryTask = Task.Run(RecoverNetworkLoopAsync);
        }
    }

    internal Task RefreshPredefinedHostsAsync(CancellationToken cancellationToken = default)
        => (predefinedHosts ?? throw new InvalidOperationException("Predefined host resolver is not running."))
            .RefreshNowAsync(cancellationToken);

    internal async Task<bool> RefreshFolderPolicyAsync(DeviceSettings deviceSettings, CancellationToken cancellationToken)
    {
        discoverySettings = deviceSettings;
        bool lanAvailable = await RefreshLanDiscoveryAsync(deviceSettings, cancellationToken).ConfigureAwait(false);
        foreach (TrackerClient tracker in trackers) tracker.Refresh();
        await RefreshPredefinedHostsAsync(cancellationToken).ConfigureAwait(false);
        RequestNetworkRecovery("folder_policy_change");
        return lanAvailable;
    }

    private async Task<bool> RefreshLanDiscoveryAsync(DeviceSettings deviceSettings, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await discoveryGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await UpdateLanDiscoveryAsync(deviceSettings).ConfigureAwait(false); }
        finally { discoveryGate.Release(); }
    }

    private async Task<bool> UpdateLanDiscoveryAsync(DeviceSettings deviceSettings)
    {
        bool wanted = deviceSettings.LanDiscovery && getFolders().Any(folder => folder.Settings.UseLan);
        if (!wanted)
        {
            LanDiscovery? old = discovery;
            discovery = null;
            if (old is not null)
            {
                old.PeerDiscovered -= OnLanPeerDiscovered;
                await old.DisposeAsync().ConfigureAwait(false);
            }
            return true;
        }
        if (discovery is not null) return discovery.IsListening;
        var next = new LanDiscovery(localDeviceId, deviceSettings.ListenPort,
            () => getFolders().Where(folder => folder.Settings.UseLan)
                .Select(folder => (ReadOnlyMemory<byte>)folder.Keys.FolderId()).ToArray(), diagnostics, timeProvider)
        { SupportsFamily = SupportsFamily, LoopbackPort = LoopbackDiscoveryOnly ? 0 : null };
        try
        {
            next.PeerDiscovered += OnLanPeerDiscovered;
            next.Start();
            discovery = next;
            return next.IsListening;
        }
        catch (Exception error) when (error is SocketException or InvalidOperationException or PlatformNotSupportedException)
        {
            next.PeerDiscovered -= OnLanPeerDiscovered;
            await next.DisposeAsync().ConfigureAwait(false);
            diagnostics?.TryWrite(new("service.lan_discovery_unavailable", "peer_network")
                { Level = DiagnosticLevel.Warning, ErrorCode = error.GetType().Name, HResult = error.HResult });
            return false;
        }
    }

    internal async Task RefreshFolderMembershipAsync(CancellationToken cancellationToken)
    {
        await RefreshLanDiscoveryAsync(discoverySettings, cancellationToken).ConfigureAwait(false);
        foreach (TrackerClient tracker in trackers) tracker.Refresh();
        foreach (var session in sessions.ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { await session.Value.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error)
            {
                diagnostics?.TryWrite(new("service.peer_session_reset_failed", "folder_membership")
                    { Level = DiagnosticLevel.Warning, SessionId = session.Key,
                        ErrorCode = error.GetType().Name, Exception = error, HResult = error.HResult });
            }
        }
        try { await Task.WhenAll(sessionWorkers.Values.ToArray()).WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            diagnostics?.TryWrite(new("service.peer_session_worker_failed", "folder_membership")
                { Level = DiagnosticLevel.Warning, ErrorCode = error.GetType().Name, Exception = error, HResult = error.HResult });
        }
        RequestNetworkRecovery("folder_membership_change");
    }

    internal async Task NotifyFolderMembershipExpandedAsync()
    {
        await RefreshLanDiscoveryAsync(discoverySettings, stopping.Token).ConfigureAwait(false);
        foreach (TrackerClient tracker in trackers) tracker.Refresh();
        RequestNetworkRecovery("folder_membership_change");
    }

    private async Task RecoverNetworkLoopAsync()
    {
        while (true)
        {
            string reason;
            int coalescedRequests;
            bool changed;
            ICollection<Guid>? sessionResets;
            lock (networkRecoveryGate)
            {
                if (!networkRecoveryRequested || stopping.IsCancellationRequested)
                {
                    networkRecoveryTask = null;
                    return;
                }
                reason = pendingNetworkRecoveryReason ?? "network_change";
                pendingNetworkRecoveryReason = null;
                networkRecoveryRequested = false;
                changed = networkChanged;
                networkChanged = false;
                sessionResets = pendingSessionResets;
                pendingSessionResets = null;
                coalescedRequests = coalescedNetworkRecoveryRequests;
                coalescedNetworkRecoveryRequests = 0;
            }
            await RecoverNetworkAsync(reason, coalescedRequests, changed, sessionResets).ConfigureAwait(false);
        }
    }

    private async Task RecoverNetworkAsync(string reason, int coalescedRequests, bool changed, ICollection<Guid>? sessionResets)
    {
        CancellationToken token = stopping.Token;
        try
        {
            diagnostics?.TryWrite(new("service.network_recovery_started", reason)
                { ItemsSkipped = coalescedRequests });
            // Coalesce address/availability callbacks and let LAN announcements
            // refresh endpoints before the immediate reconnect pass.
            await Task.Delay(TimeSpan.FromSeconds(1), timeProvider, token).ConfigureAwait(false);
            if (changed) portMapper?.NetworkChanged();
            await RefreshLanDiscoveryAsync(discoverySettings, token).ConfigureAwait(false);
            if (changed)
                foreach (TrackerClient tracker in trackers) tracker.NetworkRestored();
            else RefreshTrackerAnnouncements();
            foreach (Guid id in sessionResets ?? sessions.Keys)
            {
                if (!sessions.TryGetValue(id, out var active)) continue;
                diagnostics?.TryWrite(new("service.peer_session_reset", "network_recovery")
                    { SessionId = id, ErrorCode = reason });
                try { await active.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error)
                {
                    diagnostics?.TryWrite(new("service.peer_session_reset_failed", "network_recovery")
                        { Level = DiagnosticLevel.Warning, SessionId = id,
                            ErrorCode = error.GetType().Name, Exception = error, HResult = error.HResult });
                }
            }

            // Relay-only peers can be waiting in backoff without a direct address.
            string[] knownPeers = endpoints.KnownPeerKeys().Union(maintainers.Keys, StringComparer.Ordinal).ToArray();
            foreach (string peerKey in knownPeers)
            {
                token.ThrowIfCancellationRequested();
                EnsureMaintainer(peerKey, Convert.FromHexString(peerKey), wake: true);
            }
            // A long sleep can expire every route. Wake the resolver without
            // holding up recovery on DNS or an unreachable configured host.
            if (changed || reason == "folder_membership_change") predefinedHosts?.RequestRefresh();
            diagnostics?.TryWrite(new("service.network_recovery_complete", reason)
                { ItemsVisited = knownPeers.Length, ItemsSkipped = coalescedRequests });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            diagnostics?.TryWrite(new("service.network_recovery_failed", reason)
                { Level = DiagnosticLevel.Error, ErrorCode = error.GetType().Name, Exception = error, HResult = error.HResult });
        }
    }

    private ValueTask DialPredefinedHostAsync(IPEndPoint endpoint, CancellationToken cancellationToken)
        => DialEndpointAsync(endpoint, ConnectionSource.Public, cancellationToken);

    private async ValueTask DialEndpointAsync(IPEndPoint endpoint, ConnectionSource source, CancellationToken cancellationToken)
    {
        if (TryFindConnectedEndpoint(endpoint, out string? existingKey, out byte[]? existingPeer))
        {
            EnsureMaintainer(existingKey!, existingPeer!);
            return;
        }

        ManagedPeerConnection initial = await connections.ConnectAnyAsync(
        [new(source, DiagnosticTransport.Quic, endpoint, async candidateToken =>
            {
                QuicPeerSession session = await QuicPeerSession.ConnectAsync(endpoint, options, cancellationToken: candidateToken).ConfigureAwait(false);
                TrackSession(session);
                return ManagedPeerConnection.FromQuic(session);
            }),
         new(source, DiagnosticTransport.Tcp, endpoint, async candidateToken =>
            {
                TcpPeerSession raw = await tcpListener!.ConnectAsync(endpoint, candidateToken).ConfigureAwait(false);
                try
                {
                    TcpPeerProtocolSession session = await TcpPeerProtocolSession.StartAsync(raw, tcpProtocolOptions,
                        initiator: true, candidateToken).ConfigureAwait(false);
                    TrackSession(session.SessionId, session, session.Closed);
                    return ManagedPeerConnection.FromTcp(session);
                }
                catch { await raw.DisposeAsync().ConfigureAwait(false); throw; }
            })], cancellationToken).ConfigureAwait(false);

        byte[] peerId = initial.RemoteDeviceId;
        string key = Convert.ToHexString(peerId);
        bool changed = RememberEndpoint(key, endpoint, source);
        EnsureMaintainer(key, peerId, changed);
    }

    private bool TryFindConnectedEndpoint(IPEndPoint endpoint, out string? peerKey, out byte[]? peerId)
    {
        foreach (string knownPeer in endpoints.KnownPeerKeys())
        {
            if (!endpoints.Contains(knownPeer, endpoint)) continue;
            byte[] id;
            try { id = Convert.FromHexString(knownPeer); }
            catch (FormatException) { continue; }
            if (!connections.TryGetConnected(id, out var current) || current is null) continue;
            peerKey = knownPeer; peerId = id; return true;
        }
        peerKey = null; peerId = null; return false;
    }

    private bool RememberEndpoint(string peerKey, IPEndPoint endpoint, ConnectionSource source)
        => endpoints.Remember(peerKey, endpoint, source);

    private IEnumerable<ConnectionCandidate> CreateTransportCandidates(PeerEndpointCatalog.PeerEndpoint peerEndpoint)
    {
        IPEndPoint endpoint = peerEndpoint.Address;
        ConnectionSource source = peerEndpoint.Source;
        return
        [new(source, DiagnosticTransport.Quic, endpoint, async candidateToken =>
            {
                QuicPeerSession session = await QuicPeerSession.ConnectAsync(endpoint, options,
                    cancellationToken: candidateToken).ConfigureAwait(false);
                TrackSession(session);
                return ManagedPeerConnection.FromQuic(session);
            }),
         new(source, DiagnosticTransport.Tcp, endpoint, async candidateToken =>
            {
                TcpPeerSession raw = await tcpListener!.ConnectAsync(endpoint, candidateToken).ConfigureAwait(false);
                try
                {
                    TcpPeerProtocolSession session = await TcpPeerProtocolSession.StartAsync(raw,
                        tcpProtocolOptions, initiator: true, candidateToken).ConfigureAwait(false);
                    TrackSession(session.SessionId, session, session.Closed);
                    return ManagedPeerConnection.FromTcp(session);
                }
                catch { await raw.DisposeAsync().ConfigureAwait(false); throw; }
            })];
    }

    public ValueTask ConnectToPeerForTestAsync(IPEndPoint endpoint, CancellationToken cancellationToken)
        => DialPredefinedHostAsync(endpoint, cancellationToken);

    internal void SetPeerEndpointsForTest(byte[] deviceId,
        IReadOnlyList<(IPEndPoint Address, ConnectionSource Source)> peerEndpoints)
    {
        ArgumentNullException.ThrowIfNull(deviceId);
        ArgumentNullException.ThrowIfNull(peerEndpoints);
        string key = Convert.ToHexString(deviceId);
        bool changed = false;
        foreach ((IPEndPoint address, ConnectionSource source) in peerEndpoints)
            changed |= RememberEndpoint(key, address, source);
        EnsureMaintainer(key, deviceId, changed);
    }

    public async ValueTask ConnectToPeerOverTcpForTestAsync(IPEndPoint endpoint, CancellationToken cancellationToken)
    {
        TcpPeerSession raw = await tcpListener!.ConnectAsync(endpoint, cancellationToken).ConfigureAwait(false);
        TcpPeerProtocolSession session;
        try
        {
            session = await TcpPeerProtocolSession.StartAsync(raw, tcpProtocolOptions,
                initiator: true, cancellationToken).ConfigureAwait(false);
        }
        catch { await raw.DisposeAsync().ConfigureAwait(false); throw; }
        TrackSession(session.SessionId, session, session.Closed);
        byte[] peerId = session.RemoteDeviceId;
        string key = Convert.ToHexString(peerId);
        RememberEndpoint(key, endpoint, ConnectionSource.Lan);
        ManagedPeerConnection? unclaimed = ManagedPeerConnection.FromTcp(session);
        try
        {
            await connections.ConnectAsync(peerId,
                [new(ConnectionSource.Lan, _ => ValueTask.FromResult(
                    Interlocked.Exchange(ref unclaimed, null)
                    ?? throw new IOException("Preconnected TCP session was already claimed.")))], cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            if (unclaimed is not null) await unclaimed.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        if (unclaimed is not null) await unclaimed.DisposeAsync().ConfigureAwait(false);
        EnsureMaintainer(key, peerId);
    }

    private void OnAuthenticated(ManagedPeerConnection connection)
    {
        if (!sessions.ContainsKey(connection.SessionId)) return;
        (IReadOnlyList<AuthenticatedFolder> folders, DiagnosticTransport transport) = connection.Session switch
        {
            QuicPeerSession session => (session.AuthenticatedFolders, DiagnosticTransport.Quic),
            TcpPeerProtocolSession session => (session.AuthenticatedFolders, DiagnosticTransport.Tcp),
            RelayPeerProtocolSession session => (session.AuthenticatedFolders, DiagnosticTransport.Relay),
            _ => throw new InvalidOperationException("Unsupported authenticated peer session type."),
        };
        Task worker = SuperviseSessionAsync(connection, folders, transport, stopping.Token);
        if (!sessionWorkers.TryAdd(connection.SessionId, worker)) return;
        _ = worker.ContinueWith(completed =>
        {
            sessionWorkers.TryRemove(new KeyValuePair<Guid, Task>(connection.SessionId, completed));
            if (completed.IsFaulted)
                diagnostics?.TryWrite(new("service.peer_session_failed", "peer_network")
                    { Level = DiagnosticLevel.Warning, SessionId = connection.SessionId, Exception = completed.Exception,
                        ErrorCode = completed.Exception?.GetBaseException().GetType().Name,
                        HResult = completed.Exception?.GetBaseException().HResult });
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void TrackSession(QuicPeerSession session)
        => TrackSession(session.SessionId, session, session.Closed);

    private void TrackSession(Guid sessionId, IAsyncDisposable session, Task closed)
    {
        if (!sessions.TryAdd(sessionId, session)) throw new InvalidOperationException("Duplicate peer session identifier.");
        _ = closed.ContinueWith(_ => sessions.TryRemove(new KeyValuePair<Guid, IAsyncDisposable>(sessionId, session)),
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private sealed record PeerEndpoint(IPEndPoint Address, ConnectionSource Source);

    private async Task SuperviseSessionAsync(ManagedPeerConnection managed, IReadOnlyList<AuthenticatedFolder> authenticatedFolders,
        DiagnosticTransport transport,
        CancellationToken cancellationToken)
    {
        using var sessionStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var folderConnections = new List<PeerFolderConnection>();
        var workers = new List<Task>();
        try
        {
            foreach (AuthenticatedFolder authenticated in authenticatedFolders)
            {
                InstalledFolderHost.FolderRuntime? folder = getFolders().FirstOrDefault(item =>
                    item.Keys.FolderId().AsSpan().SequenceEqual(authenticated.FolderId));
                if (folder is null || authenticated.Transport is null) continue;
                PeerFolderConnection connection = await folder.Transport.ConnectAsync(authenticated.Transport, sessionStop.Token).ConfigureAwait(false);
                folderConnections.Add(connection);
                status.SetPeerSessionActive(managed.SessionId, true);
                Guid sessionId = connection.SharedSessionId ?? managed.SessionId;
                string folderFingerprint = DiagnosticFingerprint.FromId(folder.Keys.FolderId());
                string peerFingerprint = DiagnosticFingerprint.FromId(managed.RemoteDeviceId);
                workers.Add(SynchronizeFolderAsync(folder, connection, transport, sessionId,
                    folderFingerprint, peerFingerprint, sessionStop.Token));
                diagnostics?.TryWrite(new("service.folder_peer_ready", "peer_network")
                    { SessionId = sessionId, Transport = transport, FolderFingerprint = folderFingerprint,
                        PeerFingerprint = peerFingerprint });
            }
            if (folderConnections.Count == 0)
                diagnostics?.TryWrite(new("service.peer_no_common_approved_folders", "peer_network")
                    { Level = DiagnosticLevel.Information, SessionId = managed.SessionId, Transport = transport });
            else status.SetPeerTransport(managed.SessionId, managed.RemoteDeviceId, transport);
            await managed.Closed.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch
        {
            // A failed folder handshake (including clock admission) invalidates this
            // authenticated session. Closing it lets the manager perform a fresh Hello.
            await managed.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            await sessionStop.CancelAsync().ConfigureAwait(false);
            try { await Task.WhenAll(workers).ConfigureAwait(false); } catch { }
            foreach (PeerFolderConnection connection in folderConnections)
                try { await connection.DisposeAsync().ConfigureAwait(false); } catch { }
            if (folderConnections.Count != 0) status.SetPeerSessionActive(managed.SessionId, false);
            status.ClearPeerTransport(managed.SessionId);
        }
    }

    private async Task SynchronizeFolderAsync(InstalledFolderHost.FolderRuntime folder,
        PeerFolderConnection peer, DiagnosticTransport transport, Guid sessionId,
        string folderFingerprint, string peerFingerprint, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    PeerIndexSyncResult result = await peer.SynchronizeAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
                    PullPassResult pull = await folder.Transport.RunPassAsync(cancellationToken).ConfigureAwait(false);
                    diagnostics?.TryWrite(new("service.folder_sync_pass", "peer_network")
                        { SessionId = sessionId, Transport = transport, FolderFingerprint = folderFingerprint,
                            PeerFingerprint = peerFingerprint, ItemsVisited = result.Pages, ItemsChanged = pull.Applied,
                            ItemsDeferred = pull.Deferred + pull.Failed });
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception error)
                {
                    diagnostics?.TryWrite(new("service.folder_sync_failed", "peer_network")
                        { SessionId = sessionId, Transport = transport, Level = DiagnosticLevel.Warning,
                            FolderFingerprint = folderFingerprint, PeerFingerprint = peerFingerprint,
                            ErrorCode = error.GetType().Name, Exception = error, HResult = error.HResult });
                }
                await Task.Delay(SyncInterval, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        connections.Authenticated -= OnAuthenticated;
        await stopping.CancelAsync().ConfigureAwait(false);
        Task? recovery;
        lock (networkRecoveryGate) recovery = networkRecoveryTask;
        if (recovery is not null)
            try { await recovery.ConfigureAwait(false); } catch { }
        if (predefinedHosts is not null) await predefinedHosts.DisposeAsync().ConfigureAwait(false);
        foreach (TrackerClient tracker in trackers) await tracker.DisposeAsync().ConfigureAwait(false);
        if (portMapper is not null)
        {
            portMapper.MappingsChanged -= RefreshTrackerAnnouncements;
            await portMapper.DisposeAsync().ConfigureAwait(false);
        }
        if (discovery is not null)
        {
            discovery.PeerDiscovered -= OnLanPeerDiscovered;
            await discovery.DisposeAsync().ConfigureAwait(false);
        }
        if (listener is not null) await listener.DisposeAsync().ConfigureAwait(false);
        if (tcpListener is not null) await tcpListener.DisposeAsync().ConfigureAwait(false);
        Exception? acceptFailure = null;
        if (acceptTask is not null)
            try { await acceptTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (Exception error) { acceptFailure = error; }
        await connections.DisposeAsync().ConfigureAwait(false);
        Task[] workers = sessionWorkers.Values.Concat(maintainers.Values.Select(item => item.Worker)).Concat(relayAcceptWorkers.Values).ToArray();
        try { await Task.WhenAll(workers).ConfigureAwait(false); } catch (OperationCanceledException) { } catch { }
        foreach (IAsyncDisposable session in sessions.Values)
            try { await session.DisposeAsync().ConfigureAwait(false); } catch { }
        CryptographicOperations.ZeroMemory(localDeviceId);
        discoveryGate.Dispose();
        stopping.Dispose();
        diagnostics?.TryWrite(new("service.peer_network_stopped", "shutdown"));
        if (acceptFailure is not null) ExceptionDispatchInfo.Capture(acceptFailure).Throw();
    }

    private sealed class RegistrationList(Func<IReadOnlyList<InstalledFolderHost.FolderRuntime>> getFolders,
        Action<byte[], byte[]> recordPending)
        : IReadOnlyList<PeerFolderRegistration>
    {
        public int Count => getFolders().Count;
        public PeerFolderRegistration this[int index]
        {
            get
            {
                InstalledFolderHost.FolderRuntime folder = getFolders()[index];
                return new(folder.Keys, peer => Authorize(folder, peer, recordPending), peer => folder.Transport.CreateHandler(peer));
            }
        }
        public IEnumerator<PeerFolderRegistration> GetEnumerator()
        {
            foreach (InstalledFolderHost.FolderRuntime folder in getFolders())
                yield return new(folder.Keys, peer => Authorize(folder, peer, recordPending), peer => folder.Transport.CreateHandler(peer));
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
