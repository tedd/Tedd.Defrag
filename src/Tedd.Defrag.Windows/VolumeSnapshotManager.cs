using System.ComponentModel;
using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using Tedd.Defrag.Core;

namespace Tedd.Defrag.Windows;

public static class VolumeSnapshotManager
{
    public static SnapshotActionResult Create(string volumeRoot, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        string root = VolumeDiscovery.Root(volumeRoot);
        if (!VolumeDiscovery.IsElevated)
            throw new UnauthorizedAccessException("Creating a Volume Shadow Copy requires administrator privileges.");

        var volume = VolumeDiscovery.Get(root);
        if (!FileSystemCapabilities.IsNtfs(volume.FileSystem) && !FileSystemCapabilities.IsRefs(volume.FileSystem))
            throw new NotSupportedException($"Volume Shadow Copies are not supported on {volume.FileSystem} volumes ({root}).");

        string? shadowId;
        try
        {
            using var shadowClass = new ManagementClass("Win32_ShadowCopy");
            using var inParams = shadowClass.GetMethodParameters("Create");
            inParams["Volume"] = root;
            inParams["Context"] = "ClientAccessible";
            using var outParams = shadowClass.InvokeMethod("Create", inParams, null);
            uint code = outParams?["ReturnValue"] is { } raw ? Convert.ToUInt32(raw) : 13u;
            if (code != 0)
                throw CreateExceptionForCode(code, root);
            shadowId = outParams?["ShadowID"]?.ToString();
        }
        catch (Exception e) when (e is ManagementException or COMException)
        {
            throw new IOException($"Unable to create a Volume Shadow Copy on {root}: {e.Message}", e);
        }

        var refreshed = VolumeDiscovery.Get(root).Snapshots ?? new VolumeSnapshotInfo(SnapshotDetectionState.Present, 1);
        string message = string.IsNullOrWhiteSpace(shadowId)
            ? $"Created a new Volume Shadow Copy on {root}."
            : $"Created a new Volume Shadow Copy on {root} ({shadowId}).";
        return new SnapshotActionResult(root, refreshed, 1, shadowId, message);
    }

    public static SnapshotActionResult Clear(string volumeRoot, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        string root = VolumeDiscovery.Root(volumeRoot);
        if (!VolumeDiscovery.IsElevated)
            throw new UnauthorizedAccessException("Clearing Volume Shadow Copies requires administrator privileges.");

        var volume = VolumeDiscovery.Get(root);
        int initialCount = volume.Snapshots?.Count ?? 0;
        if (volume.Snapshots is { State: SnapshotDetectionState.None })
        {
            return new SnapshotActionResult(root, volume.Snapshots, 0, null,
                $"No active Volume Shadow Copies were found on {root}.");
        }

        string? targetKey = VolumeSnapshotDiscovery.ExtractVolumeKey(volume.Id);
        int deleted = 0;
        bool wmiFailed = false;
        Exception? wmiError = null;
        if (targetKey != null)
        {
            try
            {
                using var search = new ManagementObjectSearcher("SELECT * FROM Win32_ShadowCopy");
                using var copies = search.Get();
                foreach (ManagementObject copy in copies)
                {
                    using (copy)
                    {
                        token.ThrowIfCancellationRequested();
                        string? copyKey = VolumeSnapshotDiscovery.ExtractVolumeKey(copy["VolumeName"]?.ToString());
                        if (!string.Equals(copyKey, targetKey, StringComparison.OrdinalIgnoreCase)) continue;
                        copy.Delete();
                        deleted++;
                    }
                }
            }
            catch (Exception e) when (e is ManagementException or UnauthorizedAccessException or COMException or InvalidOperationException)
            {
                wmiFailed = true;
                wmiError = e;
            }
        }
        else
        {
            wmiFailed = true;
        }

        var after = VolumeDiscovery.Get(root).Snapshots ?? VolumeSnapshotInfo.Unknown();
        if (wmiFailed || after.HasSnapshots)
        {
            token.ThrowIfCancellationRequested();
            if (!TryRunVssAdminDelete(root, token, out string vssError) && after.HasSnapshots)
            {
                string detail = !string.IsNullOrWhiteSpace(vssError) ? vssError : wmiError?.Message ?? "The Volume Shadow Copy service rejected deletion.";
                throw new IOException($"Unable to clear all Volume Shadow Copies on {root}: {detail}");
            }
            after = VolumeDiscovery.Get(root).Snapshots ?? VolumeSnapshotInfo.Unknown();
        }

        if (after.HasSnapshots)
        {
            throw new IOException($"Could not clear all Volume Shadow Copies on {root}; {after.Count:N0} {(after.Count == 1 ? "snapshot remains" : "snapshots remain")}.");
        }

        int affected = Math.Max(deleted, Math.Max(0, initialCount - after.Count));
        string message = affected == 0
            ? $"No active Volume Shadow Copies were found on {root}."
            : affected == 1
            ? $"Cleared 1 Volume Shadow Copy on {root}."
            : $"Cleared {affected:N0} Volume Shadow Copies on {root}.";
        return new SnapshotActionResult(root, after, affected, null, message);
    }

    public static void OpenWindowsManager()
    {
        var startInfo = BuildManagerStartInfo();
        using var process = Process.Start(startInfo);
        if (process == null)
            throw new IOException("Windows System Protection could not be opened.");
    }

    internal static ProcessStartInfo BuildManagerStartInfo(Func<string, bool>? fileExists = null, string? systemDirectory = null)
    {
        string sysDir = string.IsNullOrWhiteSpace(systemDirectory) ? Environment.SystemDirectory : systemDirectory;
        var exists = fileExists ?? File.Exists;
        string protectionExe = Path.Combine(sysDir, "SystemPropertiesProtection.exe");
        if (exists(protectionExe))
        {
            return new ProcessStartInfo(protectionExe) { UseShellExecute = true };
        }

        string controlExe = Path.Combine(sysDir, "control.exe");
        return new ProcessStartInfo(controlExe, "sysdm.cpl,,4") { UseShellExecute = true };
    }

    internal static Exception CreateExceptionForCode(uint code, string root) => code switch
    {
        1 => new UnauthorizedAccessException($"Access denied creating a Volume Shadow Copy on {root}."),
        4 => new NotSupportedException($"Volume {root} does not support Volume Shadow Copies."),
        5 => new NotSupportedException($"The Volume Shadow Copy context is unsupported on {root}."),
        _ => new IOException(DescribeCreateError(code, root))
    };

    internal static string DescribeCreateError(uint code, string root) => code switch
    {
        1 => $"Access denied creating a Volume Shadow Copy on {root}.",
        2 => $"Invalid argument creating a Volume Shadow Copy on {root}.",
        3 => $"Volume {root} was not found by the Volume Shadow Copy service.",
        4 => $"Volume {root} does not support Volume Shadow Copies.",
        5 => $"Unsupported shadow copy context on {root}.",
        6 => $"Insufficient shadow storage space on {root}. Increase the maximum usage in Windows System Protection.",
        7 => $"Volume {root} is busy; retry creating the Volume Shadow Copy.",
        8 => $"Maximum number of Volume Shadow Copies reached on {root}. Clear older snapshots first.",
        9 => $"Another Volume Shadow Copy operation is already in progress on {root}.",
        10 => $"The Volume Shadow Copy provider vetoed snapshot creation on {root}.",
        11 => "The Volume Shadow Copy provider is not registered.",
        12 => $"Volume Shadow Copy provider failure on {root}.",
        _ => $"Creating a Volume Shadow Copy on {root} failed with VSS error code {code}."
    };

    private static bool TryRunVssAdminDelete(string root, CancellationToken token, out string errorDetail)
    {
        errorDetail = "";
        string vssAdmin = Path.Combine(Environment.SystemDirectory, "vssadmin.exe");
        if (!File.Exists(vssAdmin))
        {
            errorDetail = "vssadmin.exe was not found.";
            return false;
        }

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(vssAdmin)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };
        process.StartInfo.ArgumentList.Add("delete");
        process.StartInfo.ArgumentList.Add("shadows");
        process.StartInfo.ArgumentList.Add($"/for={root[..2]}");
        process.StartInfo.ArgumentList.Add("/all");
        process.StartInfo.ArgumentList.Add("/quiet");

        try
        {
            process.Start();
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            while (!process.WaitForExit(100))
                token.ThrowIfCancellationRequested();
            process.WaitForExit();
            string stdout = stdoutTask.GetAwaiter().GetResult();
            string stderr = stderrTask.GetAwaiter().GetResult();
            if (process.ExitCode == 0) return true;
            errorDetail = !string.IsNullOrWhiteSpace(stderr) ? stderr.Trim() : stdout.Trim();
            if (string.IsNullOrWhiteSpace(errorDetail))
                errorDetail = $"vssadmin.exe exited with code 0x{process.ExitCode:X8}.";
            return false;
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            throw;
        }
        catch (Exception e) when (e is IOException or Win32Exception or InvalidOperationException)
        {
            errorDetail = e.Message;
            return false;
        }
    }
}
