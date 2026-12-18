using System.ComponentModel;
using System.Runtime.InteropServices;
using PeerSync.Core.Diagnostics;
using PeerSync.Core.Settings;
using Windows.Networking.Connectivity;

namespace PeerSync.Engine.Sync;

internal sealed class TransferPausedException(string reason) : Exception(reason);

/// <summary>Device settings evaluated at block admission and again before
/// staging bytes. Use the actual folder path, including mounted volumes.</summary>
internal sealed partial class TransferPolicy(DeviceSettings settings, Func<bool> metered, Func<long> freeBytes,
    DiagnosticJournal? journal = null)
{
    private readonly object gate = new();
    private string? uploadPause, downloadPause;

    internal static TransferPolicy? ForFolder(DeviceSettings? settings, string path, DiagnosticJournal? journal)
        => settings is null ? null : new(settings, IsMetered, () => AvailableBytes(path), journal);

    internal bool LimitRate(bool lan) => !lan || settings.LimitLanTraffic;
    internal void RequireUpload() => Check(false, 0);
    internal void RequireDownload(int bytes = 0) => Check(true, bytes);

    private void Check(bool download, int bytes)
    {
        string? reason = null;
        Exception? failure = null;
        try
        {
            if (settings.PauseOnMeteredNetworks && metered()) reason = "metered_network";
            else if (download && settings.PauseDownloadsBelowFreeBytes > 0
                && freeBytes() - bytes < settings.PauseDownloadsBelowFreeBytes) reason = "low_disk_space";
        }
        catch (Exception error) when (error is Win32Exception or COMException or UnauthorizedAccessException
            or IOException or InvalidOperationException or PlatformNotSupportedException)
        {
            reason = "policy_check_unavailable";
            failure = error;
        }
        lock (gate)
        {
            ref string? previous = ref (download ? ref downloadPause : ref uploadPause);
            if (previous != reason)
            {
                previous = reason;
                journal?.TryWrite(new(reason is null ? "transfer.resumed" : "transfer.paused", download ? "download" : "upload")
                { Level = failure is null ? DiagnosticLevel.Information : DiagnosticLevel.Warning,
                    ErrorCode = reason, Exception = failure, HResult = failure?.HResult });
            }
        }
        if (reason is not null) throw new TransferPausedException(reason);
    }

    private static bool IsMetered()
    {
        var cost = NetworkInformation.GetInternetConnectionProfile()?.GetConnectionCost();
        return cost is { NetworkCostType: NetworkCostType.Fixed or NetworkCostType.Variable }
            or { Roaming: true } or { OverDataLimit: true };
    }

    internal static long AvailableBytes(string path)
    {
        if (!GetDiskFreeSpaceEx(path, out ulong available, out _, out _))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return (long)Math.Min(available, long.MaxValue);
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetDiskFreeSpaceEx(string path, out ulong available, out ulong total, out ulong free);
}
