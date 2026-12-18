using PeerSync.App.Dashboard;
using PeerSync.Control.Contracts.V1;
using Grpc.Core;
using System.IO;
using Shouldly;
using Xunit;

namespace PeerSync.App.Tests;

public sealed class DashboardViewModelTests
{
    [Fact]
    public void UnavailableFolderOffersRetryAndRecoversInPlace()
    {
        var model = new DashboardViewModel();
        var update = Snapshot();
        var folder = new FolderInfo { FolderId = new string('A', 64), Path = @"C:\Share", Unavailable = true };
        update.Folders.Add(folder);
        model.Apply(update);
        model.Folders.Single().StatusText.ShouldBe("Unavailable");
        model.Folders.Single().PauseLabel.ShouldBe("Retry");
        folder.Unavailable = false;
        model.Apply(update);
        model.Folders.Single().State.ShouldBe("Active");
    }

    [Fact]
    public async Task ResumeAllAttemptsHealthyFoldersBeforeReportingAnUnavailableOne()
    {
        var attempted = new List<string>();
        FolderInfo[] folders = [
            new() { FolderId = "locked", Unavailable = true },
            new() { FolderId = "active" },
            new() { FolderId = "paused", Paused = true },
        ];
        var error = await Should.ThrowAsync<IOException>(() => DashboardController.ResumeAllAsync(folders, id =>
        {
            attempted.Add(id);
            return id == "locked"
                ? Task.FromException(new RpcException(new Grpc.Core.Status(StatusCode.FailedPrecondition, "locked")))
                : Task.CompletedTask;
        }));
        error.Message.ShouldContain("locked");
        attempted.ShouldBe(["locked", "paused"]);
    }

    [Fact]
    public async Task ResumeAllStillRetriesRegisteredFoldersWhenNewSlotsAreFull()
    {
        var attempted = new List<string>();
        FolderInfo[] folders = [
            new() { FolderId = "paused", Paused = true },
            new() { FolderId = "offline", Unavailable = true },
        ];
        var error = await Should.ThrowAsync<IOException>(() => DashboardController.ResumeAllAsync(folders, id =>
        {
            attempted.Add(id);
            return id == "paused"
                ? Task.FromException(new RpcException(new Grpc.Core.Status(StatusCode.ResourceExhausted, "at capacity")))
                : Task.CompletedTask;
        }));
        error.Message.ShouldContain("at capacity");
        attempted.ShouldBe(["paused", "offline"]);
    }

    [Fact]
    public void PipeAccessDeniedOffersAccountAuthorization()
    {
        DashboardController.IsAuthorizationFailure(new IOException("pipe", new UnauthorizedAccessException())).ShouldBeTrue();
        DashboardController.IsAuthorizationFailure(new RpcException(new Grpc.Core.Status(StatusCode.PermissionDenied, "denied"))).ShouldBeTrue();
        DashboardController.IsAuthorizationFailure(new IOException("service offline")).ShouldBeFalse();
    }
    [Fact]
    public void ReconnectedFullSnapshotsReplaceStateAndNotifyOnlyNewPendingAndOverwrites()
    {
        var model = new DashboardViewModel();
        var notices = new List<string>(); model.Notification += notices.Add;
        var first = Snapshot();
        first.Folders.Add(new FolderInfo { FolderId = new string('A', 64), Path = @"C:\Share", Access = "ReadWrite" });
        first.PendingDevices.Add(new PendingDeviceInfo { FolderId = new string('A', 64),
            DeviceId = new string('B', 64), RequestedUtcTicks = DateTime.UtcNow.Ticks });
        model.Apply(first);
        model.ServiceAvailable.ShouldBeTrue(); model.Folders.Count.ShouldBe(1);
        model.PendingDevices.Count.ShouldBe(1); notices.ShouldBeEmpty();
        model.SelectedFolderId.ShouldBe(new string('A', 64));

        int selectionNotifications = 0;
        model.PropertyChanged += (_, change) =>
        { if (change.PropertyName == nameof(model.SelectedFolderId)) selectionNotifications++; };

        var second = Snapshot(); second.Folders.Add(first.Folders.Single());
        second.Progress.Add(new ControlTransferProgress { FolderId = new string('A', 64),
            UploadedBytes = 1048576, DownloadedBytes = 2097152 });
        second.Errors.Add(new ControlError { Code = "transfer.failed", Source = "peer_network",
            OccurredUtcTicks = DateTime.UtcNow.Ticks });
        second.PendingDevices.Add(first.PendingDevices.Single());
        second.Overwrites.Add(new ArchiveInfo { FolderId = new string('A', 64), Id = 7,
            OriginalPath = "file.txt", ArchivedUtcTicks = DateTime.UtcNow.Ticks, Overwritten = true });
        model.Apply(second); model.Apply(second);
        selectionNotifications.ShouldBe(0);
        notices.Count.ShouldBe(2);
        notices.ShouldContain(notice => notice.Contains("overwritten", StringComparison.Ordinal));
        notices.ShouldContain(notice => notice.Contains("transfer.failed", StringComparison.Ordinal));
        model.Overwrites.Count.ShouldBe(1);
        model.Activity.ShouldContain("MiB");
        model.FolderActivity.ShouldContain("MiB");
        var paused = Snapshot(); paused.Folders.Add(new FolderInfo
            { FolderId = new string('A', 64), Path = @"C:\Share", Access = "ReadWrite", Paused = true });
        model.Apply(paused);
        selectionNotifications.ShouldBe(1);

        model.Disconnected(unauthorized: true);
        model.ServiceAvailable.ShouldBeFalse(); model.NeedsAuthorization.ShouldBeTrue();
        model.Folders.ShouldBeEmpty(); model.PendingDevices.ShouldBeEmpty();
        model.Overwrites.ShouldBeEmpty();
    }

    [Fact]
    public void RepeatedFailuresNotifyOncePerKindUntilCooldownExpires()
    {
        var clock = new AdjustableClock();
        var model = new DashboardViewModel(clock);
        var notices = new List<string>();
        model.Notification += notices.Add;
        model.Apply(Snapshot());

        ControlEvent first = Snapshot();
        first.Errors.Add(new ControlError { Code = "scan_failed", Source = "folder_scan", OccurredUtcTicks = 1 });
        model.Apply(first);
        notices.Count.ShouldBe(1);

        ControlEvent retry = Snapshot();
        retry.Errors.Add(new ControlError { Code = "scan_failed", Source = "folder_scan", OccurredUtcTicks = 2 });
        retry.Errors.Add(new ControlError { Code = "write_failed", Source = "folder_apply", OccurredUtcTicks = 3 });
        model.Apply(retry);
        notices.Count.ShouldBe(2);
        notices.Last().ShouldContain("write_failed");

        model.Disconnected(unauthorized: false);
        model.Apply(retry);
        ControlEvent afterReconnect = Snapshot();
        afterReconnect.Errors.Add(new ControlError
        { Code = "scan_failed", Source = "folder_scan", OccurredUtcTicks = 4 });
        model.Apply(afterReconnect);
        notices.Count.ShouldBe(2);

        clock.Advance(TimeSpan.FromMinutes(30));
        ControlEvent later = Snapshot();
        later.Errors.Add(new ControlError { Code = "scan_failed", Source = "folder_scan", OccurredUtcTicks = 5 });
        model.Apply(later);
        notices.Count.ShouldBe(3);
    }

    [Fact]
    public void MetricsDoNotInventTransferRates()
    {
        var model = new DashboardViewModel();
        model.Apply(new ControlMetrics { TransferMetricsAvailable = false,
            UploadBytesPerSecond = 999_999 });
        model.TransferRates.ShouldBe("Transfer rates unavailable");
        model.Apply(new ControlMetrics { TransferMetricsAvailable = true,
            UploadBytesPerSecond = 1_048_576, DownloadBytesPerSecond = 2_097_152,
            HashingBytesPerSecond = 3_145_728, QueueDepth = 3 });
        string one = 1d.ToString("0.0", System.Globalization.CultureInfo.CurrentCulture);
        string two = 2d.ToString("0.0", System.Globalization.CultureInfo.CurrentCulture);
        model.TransferRates.ShouldContain($"Upload {one} MiB/s");
        model.TransferRates.ShouldContain($"Download {two} MiB/s");
        model.TransferRates.ShouldContain($"Hashing {3d.ToString("0.0", System.Globalization.CultureInfo.CurrentCulture)} MiB/s");
        model.TransferRates.ShouldContain("Queue 3");
    }

    [Fact]
    public void FolderIdentityConflictNotificationExplainsRecoveryOnlyOnce()
    {
        var model = new DashboardViewModel();
        var notices = new List<string>(); model.Notification += notices.Add;
        model.Apply(Snapshot());
        var update = Snapshot();
        update.Errors.Add(new ControlError { Code = "folder_identity_mismatch", Source = "control",
            OccurredUtcTicks = DateTime.UtcNow.Ticks });

        model.Apply(update); model.Apply(update);

        notices.ShouldHaveSingleItem().ShouldContain("Join with the original share key");
        notices.Single().ShouldContain("earlier PeerSync setup");
        notices.Single().ShouldNotContain("Exception");
    }

    [Fact]
    public void PeerRouteReflectsTransportFromControlSnapshot()
    {
        var model = new DashboardViewModel();
        ControlEvent relay = Snapshot();
        relay.Peers.Add(new FolderPeerInfo
        {
            FolderId = new string('A', 64),
            Peer = new PeerInfo { DeviceId = new string('B', 64), Name = "Second PC",
                Approval = "Approved", Transport = "Relay" },
        });
        model.Apply(relay);
        model.Peers.Single().Route.ShouldBe("via relay");

        ControlEvent direct = Snapshot();
        direct.Peers.Add(new FolderPeerInfo
        {
            FolderId = new string('A', 64),
            Peer = new PeerInfo { DeviceId = new string('B', 64), Name = "Second PC",
                Approval = "Approved", Transport = "Quic" },
        });
        model.Apply(direct);
        model.Peers.Single().Route.ShouldBe("direct QUIC");
    }

    [Fact]
    public void ArchiveVersionsFollowTheSelectedFolderAndShowTruncation()
    {
        var model = new DashboardViewModel();
        string firstFolder = new('A', 64), secondFolder = new('B', 64);
        ControlEvent snapshot = Snapshot();
        snapshot.Folders.Add(new FolderInfo { FolderId = firstFolder, Path = @"C:\Share", Access = "ReadWrite" });
        snapshot.Folders.Add(new FolderInfo { FolderId = secondFolder, Path = @"C:\Other", Access = "ReadWrite" });
        model.Apply(snapshot);
        var other = new ListArchiveResponse { FolderId = secondFolder };
        other.Versions.Add(new ArchiveInfo { FolderId = secondFolder, Id = 8, OriginalPath = "other.txt",
            ArchivedUtcTicks = DateTime.UtcNow.Ticks, Size = 1024 });
        model.ApplyArchive(other);
        model.ArchiveVersions.ShouldBeEmpty();

        var selected = new ListArchiveResponse { FolderId = firstFolder, Truncated = true };
        selected.Versions.Add(new ArchiveInfo { FolderId = firstFolder, Id = 7, OriginalPath = "notes.txt",
            ArchivedUtcTicks = DateTime.UtcNow.Ticks, Size = 1048576 });
        model.ApplyArchive(selected);
        model.ArchiveVersions.Single().Path.ShouldBe("notes.txt");
        model.ArchiveVersions.Single().SizeDisplay.ShouldContain("1");
        model.ArchiveStatus.ShouldContain("more versions exist");

        model.SelectedFolderId = secondFolder;
        model.ArchiveVersions.ShouldBeEmpty();
        model.ApplyArchive(other);
        model.ArchiveVersions.Single().Path.ShouldBe("other.txt");
    }

    private static ControlEvent Snapshot() => new()
    { FullSnapshot = true, Status = new ServiceStatus { InstanceId = Guid.NewGuid().ToString("N"), Sequence = 1 } };

    private sealed class AdjustableClock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 10, 24, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => now;
        internal void Advance(TimeSpan duration) => now += duration;
    }
}
