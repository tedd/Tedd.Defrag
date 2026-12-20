using System.Buffers.Binary;
using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Tedd.Defrag.Core;

namespace Tedd.Defrag.Windows;

public static class VolumeSnapshotDiscovery
{
    // CTL_CODE('S', 6, METHOD_BUFFERED, FILE_ANY_ACCESS) — read-only query for VolSnap snapshot device names.
    internal const uint IoctlVolsnapQueryNamesOfSnapshots = 0x00530018u;
    private const int MaxVolSnapBufferBytes = 16 * 1024 * 1024;
    private const int ErrorInvalidFunction = 1, ErrorAccessDenied = 5, ErrorNotSupported = 50, ErrorInvalidParameter = 87, ErrorMoreData = 234;

    internal sealed record SnapshotTable(bool Available, Dictionary<string, VolumeSnapshotInfo> ByVolumeKey);

    internal static SnapshotTable QueryAll()
    {
        if (!VolumeDiscovery.IsElevated)
            return new(false, new(StringComparer.OrdinalIgnoreCase));
        return QueryAllWmi();
    }

    public static VolumeSnapshotInfo Query(string volumeId, SafeFileHandle? volumeHandle = null)
        => Query(volumeId, volumeHandle, null);

    internal static VolumeSnapshotInfo Query(string volumeId, SafeFileHandle? volumeHandle, SnapshotTable? cached)
    {
        if (!VolumeDiscovery.IsElevated)
            return VolumeSnapshotInfo.Unknown("Requires administrator privileges; checked automatically when a job runs.");

        var table = cached ?? QueryAllWmi();
        if (table.Available)
        {
            string? key = ExtractVolumeKey(volumeId);
            if (key != null && table.ByVolumeKey.TryGetValue(key, out var found))
                return found;
            return VolumeSnapshotInfo.None();
        }

        if (volumeHandle != null && !volumeHandle.IsInvalid && TryQueryVolSnap(volumeHandle, out var volSnap))
            return volSnap;

        return VolumeSnapshotInfo.Unknown("Volume Shadow Copy status could not be queried.");
    }

    internal static SnapshotTable QueryAllWmi()
    {
        var entries = new Dictionary<string, MutableSnapshotEntry>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using (var copySearch = new ManagementObjectSearcher("SELECT VolumeName, InstallDate FROM Win32_ShadowCopy"))
            using (var copies = copySearch.Get())
            {
                foreach (ManagementObject copy in copies)
                {
                    using (copy)
                    {
                        string? key = ExtractVolumeKey(copy["VolumeName"]?.ToString());
                        if (key == null) continue;
                        if (!entries.TryGetValue(key, out var entry))
                            entries[key] = entry = new MutableSnapshotEntry();
                        entry.Count++;
                        if (TryParseDmtfDateTime(copy["InstallDate"]?.ToString(), out var created))
                        {
                            if (!entry.Oldest.HasValue || created < entry.Oldest.Value) entry.Oldest = created;
                            if (!entry.Newest.HasValue || created > entry.Newest.Value) entry.Newest = created;
                        }
                    }
                }
            }
        }
        catch (Exception e) when (e is ManagementException or UnauthorizedAccessException or COMException or InvalidOperationException)
        {
            return new(false, new(StringComparer.OrdinalIgnoreCase));
        }

        // Win32_ShadowStorage is supplementary; failures here should not discard valid Win32_ShadowCopy counts.
        try
        {
            using (var storageSearch = new ManagementObjectSearcher("SELECT Volume, UsedSpace, AllocatedSpace, MaxSpace FROM Win32_ShadowStorage"))
            using (var storages = storageSearch.Get())
            {
                foreach (ManagementObject storage in storages)
                {
                    using (storage)
                    {
                        string? key = ExtractVolumeKey(storage["Volume"]?.ToString());
                        if (key == null) continue;
                        if (!entries.TryGetValue(key, out var entry))
                            entries[key] = entry = new MutableSnapshotEntry();
                        entry.DiffUsedBytes = checked(entry.DiffUsedBytes + ParseStorageBytes(storage["UsedSpace"]));
                        entry.DiffAllocatedBytes = checked(entry.DiffAllocatedBytes + ParseStorageBytes(storage["AllocatedSpace"]));
                        long max = ParseStorageBytes(storage["MaxSpace"]);
                        if (max > entry.DiffMaxBytes) entry.DiffMaxBytes = max;
                    }
                }
            }
        }
        catch (Exception e) when (e is ManagementException or UnauthorizedAccessException or COMException or InvalidOperationException or OverflowException)
        {
        }

        var result = new Dictionary<string, VolumeSnapshotInfo>(entries.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, entry) in entries)
        {
            result[key] = entry.Count > 0
                ? new VolumeSnapshotInfo(SnapshotDetectionState.Present, entry.Count, entry.DiffUsedBytes,
                    entry.DiffAllocatedBytes, entry.DiffMaxBytes, entry.Oldest, entry.Newest)
                : VolumeSnapshotInfo.None(entry.DiffMaxBytes);
        }
        return new(true, result);
    }

    internal static bool TryQueryVolSnap(SafeFileHandle volumeHandle, out VolumeSnapshotInfo info)
    {
        info = VolumeSnapshotInfo.Unknown();
        byte[] buffer = new byte[4096];
        int returned = NativeIo.Control(volumeHandle, IoctlVolsnapQueryNamesOfSnapshots, [], buffer, out int error);
        if (error == ErrorMoreData && returned >= 4)
        {
            uint needed = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
            if (needed > MaxVolSnapBufferBytes - 8) return false;
            buffer = new byte[checked((int)needed + 8)];
            returned = NativeIo.Control(volumeHandle, IoctlVolsnapQueryNamesOfSnapshots, [], buffer, out error);
        }

        if (error == 0 && TryParseVolSnapNamesCount(buffer.AsSpan(0, returned), out int count))
        {
            info = count > 0
                ? new VolumeSnapshotInfo(SnapshotDetectionState.Present, count, Detail: "Detected via VolSnap.")
                : VolumeSnapshotInfo.None(detail: "Verified via VolSnap.");
            return true;
        }

        if (error is ErrorInvalidFunction or ErrorNotSupported or ErrorInvalidParameter)
        {
            info = VolumeSnapshotInfo.None(detail: "Volume Shadow Copy is not active on this volume.");
            return true;
        }

        if (error == ErrorAccessDenied)
        {
            info = VolumeSnapshotInfo.Unknown("Access denied querying Volume Shadow Copies.");
            return false;
        }

        return false;
    }

    /// <summary>
    /// Extracts a normalized volume identity key (e.g. <c>VOLUME{GUID}</c> or <c>C:\</c>)
    /// from Win32 volume GUID paths and WMI <c>Win32_ShadowStorage</c> object references.
    /// </summary>
    internal static string? ExtractVolumeKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string unescaped = raw.Trim().Replace("\\\\", "\\", StringComparison.Ordinal);
        int volumeIndex = unescaped.IndexOf("Volume{", StringComparison.OrdinalIgnoreCase);
        if (volumeIndex >= 0)
        {
            int endBrace = unescaped.IndexOf('}', volumeIndex + 7);
            if (endBrace > volumeIndex + 7)
                return unescaped[volumeIndex..(endBrace + 1)].ToUpperInvariant();
        }
        string cleaned = unescaped.Trim('"').Replace('/', '\\');
        if (cleaned.Length >= 2 && char.IsAsciiLetter(cleaned[0]) && cleaned[1] == ':')
            return cleaned[..2].ToUpperInvariant() + "\\";
        return null;
    }

    /// <summary>Parses a <c>VOLSNAP_NAMES</c> buffer (<c>ULONG MultiSzLength</c> followed by UTF-16LE multi-sz names).</summary>
    internal static bool TryParseVolSnapNamesCount(ReadOnlySpan<byte> buffer, out int count)
    {
        count = 0;
        if (buffer.Length < 4) return false;
        uint byteLength = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
        if (byteLength == 0) return true;
        if ((byteLength & 1) != 0 || byteLength > (uint)(buffer.Length - 4)) return false;

        ReadOnlySpan<char> chars = MemoryMarshal.Cast<byte, char>(buffer.Slice(4, (int)byteLength));
        int pos = 0;
        while (pos < chars.Length)
        {
            int nul = chars[pos..].IndexOf('\0');
            if (nul == 0) break;
            int len = nul < 0 ? chars.Length - pos : nul;
            if (len > 0) count++;
            if (nul < 0) break;
            pos += nul + 1;
        }
        return true;
    }

    internal static long ParseStorageBytes(object? raw)
    {
        if (raw == null) return 0;
        ulong value;
        if (raw is ulong u) value = u;
        else if (raw is long l) return l > 0 ? l : 0;
        else if (!ulong.TryParse(raw.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
            return 0;
        // WMI reports ulong.MaxValue (0xFFFFFFFFFFFFFFFF) when shadow storage MaxSpace is unbounded.
        return value == ulong.MaxValue || value >= (ulong)long.MaxValue ? 0 : (long)value;
    }

    internal static bool TryParseDmtfDateTime(string? dmtf, out DateTimeOffset result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(dmtf)) return false;
        try
        {
            DateTime dt = ManagementDateTimeConverter.ToDateTime(dmtf);
            result = new DateTimeOffset(dt.ToUniversalTime(), TimeSpan.Zero);
            return true;
        }
        catch (Exception e) when (e is ArgumentOutOfRangeException or FormatException or ArgumentException)
        {
            return false;
        }
    }

    private sealed class MutableSnapshotEntry
    {
        public int Count;
        public long DiffUsedBytes;
        public long DiffAllocatedBytes;
        public long DiffMaxBytes;
        public DateTimeOffset? Oldest;
        public DateTimeOffset? Newest;
    }
}
