using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Google.Protobuf;
using Grpc.Core;
using PeerSync.Core.Diagnostics;
using PeerSync.Rendezvous.Contracts.V1;
using PeerSync.Rendezvous.Hosting;

namespace PeerSync.Rendezvous.Tracker;

internal sealed class TrackerService(PresenceRegistry presence, Relay.RelayRegistry relays,
    DiagnosticJournal diagnostics) : Contracts.V1.Rendezvous.RendezvousBase
{
    public override async Task Session(IAsyncStreamReader<ClientMessage> requests,
        IServerStreamWriter<ServerMessage> responses, ServerCallContext context)
    {
        byte[] deviceId;
        try { deviceId = await RendezvousRpcIdentity.RequireAsync(context).ConfigureAwait(false); }
        catch (RpcException)
        {
            RendezvousMetrics.AuthenticationRejected.Add(1);
            diagnostics.TryWrite(new("rendezvous.auth_rejected", "tracker")
            { Level = DiagnosticLevel.Warning, Transport = Transport(context), ErrorCode = "unauthenticated",
                RemoteAddress = context.GetHttpContext().Connection.RemoteIpAddress,
                RemotePort = context.GetHttpContext().Connection.RemotePort });
            throw;
        }
        IPEndPoint observed = new(context.GetHttpContext().Connection.RemoteIpAddress ?? IPAddress.None,
            context.GetHttpContext().Connection.RemotePort);
        PresenceSession session = presence.Open(deviceId, observed);
        var elapsed = Stopwatch.StartNew();
        RendezvousMetrics.TrackerSessions.Add(1);
        RendezvousMetrics.ActiveTrackerSessions.Add(1);
        diagnostics.TryWrite(new("rendezvous.session_opened", "tracker")
        { SessionId = session.SessionId, PeerFingerprint = DiagnosticFingerprint.FromId(deviceId),
            Transport = Transport(context), RemoteAddress = observed.Address,
            RemotePort = observed.Port });
        session.Outgoing.Writer.TryWrite(new ServerMessage
        {
            ObservedAddress = new ObservedAddress
            {
                Endpoint = new Contracts.V1.Endpoint { Address = observed.Address.ToString(), Port = (uint)observed.Port },
                SessionId = ByteString.CopyFrom(session.SessionId.ToByteArray()),
            },
        });
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken,
            session.Lifetime.Token);
        Task writer = WriteLoopAsync(session, responses, linked.Token);
        try
        {
            bool first = true;
            while (true)
            {
                bool hasMessage;
                if (first)
                {
                    try
                    {
                        hasMessage = await requests.MoveNext(linked.Token)
                            .WaitAsync(PresenceRegistry.InitialAnnouncementLifetime, linked.Token)
                            .ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        throw new RpcException(new Status(StatusCode.DeadlineExceeded,
                            "Initial announcement was not received."));
                    }
                    first = false;
                }
                else hasMessage = await requests.MoveNext(linked.Token).ConfigureAwait(false);
                if (!hasMessage) break;
                if (session.LastAnnouncedUtc is null
                    && requests.Current.PayloadCase != ClientMessage.PayloadOneofCase.Announce)
                    throw new RpcException(new Status(StatusCode.InvalidArgument,
                        "The first tracker message must be an announcement."));
                if (!presence.TryTakeRequest(session))
                {
                    RendezvousMetrics.RequestsRateLimited.Add(1);
                    diagnostics.TryWrite(new("rendezvous.device_rate_limited", "tracker")
                    { Level = DiagnosticLevel.Warning, SessionId = session.SessionId });
                    throw new RpcException(new Status(StatusCode.ResourceExhausted, "Device request rate exceeded."));
                }
                ClientMessage request = requests.Current;
                switch (request.PayloadCase)
                {
                    case ClientMessage.PayloadOneofCase.Announce:
                        try { presence.Announce(session, request.Announce); }
                        catch (ArgumentException error)
                        { throw new RpcException(new Status(StatusCode.InvalidArgument, error.Message)); }
                        diagnostics.TryWrite(new("rendezvous.announced", "tracker")
                        { SessionId = session.SessionId, PeerFingerprint = DiagnosticFingerprint.FromId(deviceId),
                            ItemsVisited = request.Announce.FolderIds.Count });
                        foreach (ByteString folderId in request.Announce.FolderIds)
                        {
                            bool full = session.FullFolders.Contains(Convert.ToHexString(folderId.Span));
                            diagnostics.TryWrite(new(full ? "rendezvous.folder_full" : "rendezvous.folder_announced", "tracker")
                            { SessionId = session.SessionId, Level = full ? DiagnosticLevel.Warning : DiagnosticLevel.Information,
                                FolderFingerprint = DiagnosticFingerprint.FromId(folderId.Span),
                                PeerFingerprint = DiagnosticFingerprint.FromId(deviceId) });
                        }
                        break;
                    case ClientMessage.PayloadOneofCase.PunchRequest:
                        if (!presence.RequestPunch(session, request.PunchRequest.DeviceId.Span,
                            request.PunchRequest.FolderId.Span))
                            throw new RpcException(new Status(StatusCode.PermissionDenied, "Target is unavailable for this folder."));
                        diagnostics.TryWrite(new("rendezvous.punch_introduced", "tracker")
                        { SessionId = session.SessionId });
                        break;
                    case ClientMessage.PayloadOneofCase.RelayRequest:
                        string? relayFolder = request.RelayRequest.FolderId.Length == 32
                            ? DiagnosticFingerprint.FromId(request.RelayRequest.FolderId.Span) : null;
                        string? relayPeer = request.RelayRequest.DeviceId.Length == 32
                            ? DiagnosticFingerprint.FromId(request.RelayRequest.DeviceId.Span) : null;
                        if (!presence.TryGetShared(session, request.RelayRequest.DeviceId.Span,
                            request.RelayRequest.FolderId.Span, out PresenceSession? target)
                            || target is null)
                        {
                            diagnostics.TryWrite(new("rendezvous.relay_request_rejected", "tracker")
                            { Level = DiagnosticLevel.Warning, SessionId = session.SessionId,
                                FolderFingerprint = relayFolder, PeerFingerprint = relayPeer,
                                ErrorCode = "target_not_present_for_folder" });
                            throw new RpcException(new Status(StatusCode.PermissionDenied, "Target is unavailable for relay."));
                        }
                        if (!relays.TryOffer(session, target))
                        {
                            diagnostics.TryWrite(new("rendezvous.relay_request_rejected", "tracker")
                            { Level = DiagnosticLevel.Warning, SessionId = session.SessionId,
                                FolderFingerprint = relayFolder, PeerFingerprint = relayPeer,
                                ErrorCode = "relay_offer_unavailable" });
                            throw new RpcException(new Status(StatusCode.PermissionDenied, "Target is unavailable for relay."));
                        }
                        diagnostics.TryWrite(new("rendezvous.relay_offered", "tracker")
                        { SessionId = session.SessionId, FolderFingerprint = relayFolder,
                            PeerFingerprint = relayPeer });
                        break;
                    default:
                        throw new RpcException(new Status(StatusCode.InvalidArgument, "Unknown tracker message."));
                }
            }
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            diagnostics.TryWrite(new("rendezvous.session_cancelled", "tracker")
            { SessionId = session.SessionId, Level = DiagnosticLevel.Debug, Transport = Transport(context),
                ErrorCode = context.CancellationToken.IsCancellationRequested ? "client-cancelled" : "presence-ended" });
        }
        catch (RpcException error)
        {
            diagnostics.TryWrite(new("rendezvous.session_failed", "tracker")
            { SessionId = session.SessionId, Level = DiagnosticLevel.Warning, Transport = Transport(context),
                ErrorCode = error.StatusCode.ToString(), HResult = error.HResult,
                NativeError = NativeSocketError(error), ElapsedMilliseconds = elapsed.Elapsed.TotalMilliseconds });
            throw;
        }
        catch (Exception error) when (error is IOException or InvalidOperationException)
        {
            diagnostics.TryWrite(new("rendezvous.transport_failed", "tracker")
            { SessionId = session.SessionId, Level = DiagnosticLevel.Warning, Transport = Transport(context),
                ErrorCode = error.GetType().Name, HResult = error.HResult,
                NativeError = NativeSocketError(error), ElapsedMilliseconds = elapsed.Elapsed.TotalMilliseconds });
            throw;
        }
        finally
        {
            RendezvousMetrics.ActiveTrackerSessions.Add(-1);
            presence.Close(session);
            await linked.CancelAsync().ConfigureAwait(false);
            try { await writer.ConfigureAwait(false); }
            catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
            catch (Exception error) when (error is RpcException or IOException or InvalidOperationException)
            {
                diagnostics.TryWrite(new("rendezvous.transport_failed", "tracker")
                { SessionId = session.SessionId, Level = DiagnosticLevel.Warning, Transport = Transport(context),
                    ErrorCode = error is RpcException rpc ? rpc.StatusCode.ToString() : error.GetType().Name,
                    HResult = error.HResult, NativeError = NativeSocketError(error),
                    ElapsedMilliseconds = elapsed.Elapsed.TotalMilliseconds });
            }
            session.Lifetime.Dispose();
            diagnostics.TryWrite(new("rendezvous.session_closed", "tracker")
            { SessionId = session.SessionId, PeerFingerprint = DiagnosticFingerprint.FromId(deviceId),
                ElapsedMilliseconds = elapsed.Elapsed.TotalMilliseconds });
        }
    }

    private async Task WriteLoopAsync(PresenceSession session,
        IServerStreamWriter<ServerMessage> responses, CancellationToken cancellationToken)
    {
        await foreach (ServerMessage queued in session.Outgoing.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            if (presence.TryMaterialize(session, queued, out ServerMessage? message))
                await responses.WriteAsync(message!, cancellationToken).ConfigureAwait(false);
    }

    private static DiagnosticTransport Transport(ServerCallContext context)
        => context.GetHttpContext().Request.Protocol == "HTTP/3" ? DiagnosticTransport.Http3 : DiagnosticTransport.Http2;

    private static int? NativeSocketError(Exception error)
    {
        for (Exception? current = error is RpcException rpc ? rpc.Status.DebugException ?? error : error;
             current is not null; current = current.InnerException)
            if (current is SocketException socket) return socket.NativeErrorCode;
        return null;
    }
}
