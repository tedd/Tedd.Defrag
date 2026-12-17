using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Tedd.Defrag.Core;
using Windows.Win32;

namespace Tedd.Defrag.Windows;

public readonly record struct ExtentRefCount(long Vcn, long Lcn, long Length, uint ReferenceCount)
{
    public bool IsSparse => Lcn < 0;
    public bool IsShared => !IsSparse && ReferenceCount > 1;
    public Extent ToExtent() => new(Vcn, Lcn, Length);
}

public static class FileSystemQueries
{
    public const uint FsctlGetRetrievalPointersAndRefCount = 0x000903D3u;

    public static uint Attributes(SafeFileHandle file)
    {
        if (!PInvoke.GetFileInformationByHandle(file, out var info)) throw new Win32Exception(Marshal.GetLastWin32Error());
        return info.dwFileAttributes;
    }

    public static string FinalPath(SafeFileHandle file)
    {
        char[] path = new char[32768]; uint length = PInvoke.GetFinalPathNameByHandle(file, path, 0);
        if (length == 0 || length >= path.Length) throw new Win32Exception(Marshal.GetLastWin32Error());
        string resolved = new(path, 0, (int)length);
        return resolved.StartsWith(@"\\?\") ? resolved[4..] : resolved;
    }

    public static Extent[] RetrievalPointers(SafeFileHandle file, CancellationToken token = default, Action? checkpoint = null)
    {
        byte[] buffer = new byte[65536]; Span<byte> input = stackalloc byte[8]; long vcn = 0;
        var extents = new List<Extent>();
        while (true)
        {
            token.ThrowIfCancellationRequested(); checkpoint?.Invoke();
            BinaryPrimitives.WriteInt64LittleEndian(input, vcn);
            int n = NativeIo.Control(file, PInvoke.FSCTL_GET_RETRIEVAL_POINTERS, input, buffer, out int error);
            if (error == 38) return extents.ToArray(); // Resident or empty.
            if (error != 0 && error != 234) throw new Win32Exception(error);
            if (n < 16) throw new IOException("Short retrieval-pointer response.");
            int count = BinaryPrimitives.ReadInt32LittleEndian(buffer); long current = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(8));
            if (count <= 0 || count > (n - 16) / 16 || current > vcn || current < 0) throw new IOException("Invalid retrieval-pointer response.");
            for (int i = 0; i < count; i++)
            {
                long next = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(16 + i * 16)), lcn = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(24 + i * 16));
                if (next <= current || lcn < -1) throw new IOException("Invalid retrieval extent.");
                extents.Add(new(current, lcn, next - current)); current = next;
            }
            if (current <= vcn) throw new IOException("Retrieval-pointer query did not advance.");
            vcn = current;
            if (error == 0) return extents.ToArray();
            if (extents.Count > 1000000) throw new IOException("Extent count exceeds the scan limit.");
        }
    }

    public static ExtentRefCount[] RetrievalPointersWithRefCount(SafeFileHandle file, CancellationToken token = default, Action? checkpoint = null)
    {
        byte[] buffer = new byte[65536]; Span<byte> input = stackalloc byte[8]; long vcn = 0;
        var extents = new List<ExtentRefCount>();
        while (true)
        {
            token.ThrowIfCancellationRequested(); checkpoint?.Invoke();
            BinaryPrimitives.WriteInt64LittleEndian(input, vcn);
            int n = NativeIo.Control(file, FsctlGetRetrievalPointersAndRefCount, input, buffer, out int error);
            if (error == 38) return extents.ToArray(); // Resident or empty.
            if (error != 0 && error != 234) throw new Win32Exception(error);
            vcn = ParseRetrievalPointersWithRefCountPage(buffer.AsSpan(0, n), vcn, extents);
            if (error == 0) return extents.ToArray();
            if (extents.Count > 1000000) throw new IOException("Extent count exceeds the scan limit.");
        }
    }

    internal static long ParseRetrievalPointersWithRefCountPage(ReadOnlySpan<byte> page, long expectedVcn, List<ExtentRefCount> extents)
    {
        if (page.Length < 16) throw new IOException("Short retrieval-pointer refcount response.");
        int count = BinaryPrimitives.ReadInt32LittleEndian(page);
        long current = BinaryPrimitives.ReadInt64LittleEndian(page[8..]);
        if (count == 0) return expectedVcn;
        if (count < 0 || count > (page.Length - 16) / 24 || current > expectedVcn || current < 0)
            throw new IOException("Invalid retrieval-pointer refcount response.");
        for (int i = 0; i < count; i++)
        {
            int offset = 16 + i * 24;
            long next = BinaryPrimitives.ReadInt64LittleEndian(page[offset..]);
            long lcn = BinaryPrimitives.ReadInt64LittleEndian(page[(offset + 8)..]);
            uint refCount = BinaryPrimitives.ReadUInt32LittleEndian(page[(offset + 16)..]);
            if (next <= current || lcn < -1) throw new IOException("Invalid retrieval extent.");
            extents.Add(new(current, lcn, next - current, refCount));
            current = next;
        }
        if (current <= expectedVcn) throw new IOException("Retrieval-pointer refcount query did not advance.");
        return current;
    }

    /// <summary>
    /// Queries and normalizes retrieval pointers into a caller-owned list using a reusable IOCTL buffer.
    /// Avoids per-file 64 KiB buffer and intermediate array allocations.
    /// </summary>
    internal static void QueryNormalizedExtents(
        IntPtr fileHandle,
        long totalClusters,
        byte[] ioctlBuffer,
        List<Extent> destination,
        out bool hasSparse,
        CancellationToken token = default,
        Action? checkpoint = null)
    {
        destination.Clear();
        hasSparse = false;
        Span<byte> input = stackalloc byte[8];
        long vcn = 0;
        int rawCount = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            checkpoint?.Invoke();
            BinaryPrimitives.WriteInt64LittleEndian(input, vcn);
            int n = NativeDirectoryIo.Control(fileHandle, PInvoke.FSCTL_GET_RETRIEVAL_POINTERS, input, ioctlBuffer, out int error);
            if (error == 38) return; // Resident or empty.
            if (error != 0 && error != 234) throw new Win32Exception(error);
            vcn = ParseAndNormalizeExtentsPage(ioctlBuffer.AsSpan(0, n), vcn, totalClusters, destination, ref rawCount, ref hasSparse);
            if (error == 0) return;
            if (rawCount > 1000000) throw new IOException("Extent count exceeds the scan limit.");
        }
    }

    /// <summary>
    /// Queries and normalizes ReFS retrieval pointers + refcounts into a caller-owned list using a reusable IOCTL buffer.
    /// Returns false (without throwing) when the volume reports ERROR_INVALID_FUNCTION (1) or ERROR_NOT_SUPPORTED (50).
    /// </summary>
    internal static bool TryQueryNormalizedExtentsWithRefCount(
        IntPtr fileHandle,
        long totalClusters,
        byte[] ioctlBuffer,
        List<Extent> destination,
        out bool hasShared,
        out bool hasSparse,
        CancellationToken token = default,
        Action? checkpoint = null)
    {
        destination.Clear();
        hasShared = false;
        hasSparse = false;
        Span<byte> input = stackalloc byte[8];
        long vcn = 0;
        int rawCount = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            checkpoint?.Invoke();
            BinaryPrimitives.WriteInt64LittleEndian(input, vcn);
            int n = NativeDirectoryIo.Control(fileHandle, FsctlGetRetrievalPointersAndRefCount, input, ioctlBuffer, out int error);
            if (error == 38) return true; // Resident or empty.
            if (error is 1 or 50)
            {
                destination.Clear();
                hasShared = false;
                hasSparse = false;
                return false;
            }
            if (error != 0 && error != 234) throw new Win32Exception(error);
            vcn = ParseAndNormalizeExtentsWithRefCountPage(ioctlBuffer.AsSpan(0, n), vcn, totalClusters, destination, ref rawCount, ref hasShared, ref hasSparse);
            if (error == 0) return true;
            if (rawCount > 1000000) throw new IOException("Extent count exceeds the scan limit.");
        }
    }

    internal static long ParseAndNormalizeExtentsPage(
        ReadOnlySpan<byte> page,
        long expectedVcn,
        long totalClusters,
        List<Extent> destination,
        ref int rawCount,
        ref bool hasSparse)
    {
        if (page.Length < 16) throw new IOException("Short retrieval-pointer response.");
        int count = BinaryPrimitives.ReadInt32LittleEndian(page);
        long current = BinaryPrimitives.ReadInt64LittleEndian(page[8..]);
        if (count <= 0 || count > (page.Length - 16) / 16 || current > expectedVcn || current < 0)
            throw new IOException("Invalid retrieval-pointer response.");

        long nextExpected = expectedVcn;
        for (int i = 0; i < count; i++)
        {
            int offset = 16 + i * 16;
            long next = BinaryPrimitives.ReadInt64LittleEndian(page[offset..]);
            long lcn = BinaryPrimitives.ReadInt64LittleEndian(page[(offset + 8)..]);
            if (next <= current || lcn < -1) throw new IOException("Invalid retrieval extent.");

            // FSCTL_GET_RETRIEVAL_POINTERS may round StartingVcn down on continuation pages.
            if (next <= nextExpected)
            {
                current = next;
                continue;
            }
            long startVcn = current;
            long startLcn = lcn;
            if (startVcn < nextExpected)
            {
                long trim = nextExpected - startVcn;
                startVcn = nextExpected;
                if (startLcn >= 0) startLcn = checked(startLcn + trim);
            }

            long length = next - startVcn;
            if (startVcn != nextExpected || startVcn > long.MaxValue - length || (startLcn >= 0 && startLcn > totalClusters - length))
                throw new IOException("Invalid retrieval extent.");
            if (startLcn < 0)
            {
                hasSparse = true;
                destination.Add(new(startVcn, startLcn, length));
            }
            else if (destination.Count > 0 && !destination[^1].IsSparse && destination[^1].End == startLcn)
            {
                destination[^1] = destination[^1] with { Length = checked(destination[^1].Length + length) };
            }
            else
            {
                destination.Add(new(startVcn, startLcn, length));
            }
            current = next;
            nextExpected = next;
            rawCount++;
        }
        if (current <= expectedVcn) throw new IOException("Retrieval-pointer query did not advance.");
        return current;
    }

    internal static long ParseAndNormalizeExtentsWithRefCountPage(
        ReadOnlySpan<byte> page,
        long expectedVcn,
        long totalClusters,
        List<Extent> destination,
        ref int rawCount,
        ref bool hasShared,
        ref bool hasSparse)
    {
        if (page.Length < 16) throw new IOException("Short retrieval-pointer refcount response.");
        int count = BinaryPrimitives.ReadInt32LittleEndian(page);
        long current = BinaryPrimitives.ReadInt64LittleEndian(page[8..]);
        if (count == 0) return expectedVcn;
        if (count < 0 || count > (page.Length - 16) / 24 || current > expectedVcn || current < 0)
            throw new IOException("Invalid retrieval-pointer refcount response.");

        long nextExpected = expectedVcn;
        for (int i = 0; i < count; i++)
        {
            int offset = 16 + i * 24;
            long next = BinaryPrimitives.ReadInt64LittleEndian(page[offset..]);
            long lcn = BinaryPrimitives.ReadInt64LittleEndian(page[(offset + 8)..]);
            uint refCount = BinaryPrimitives.ReadUInt32LittleEndian(page[(offset + 16)..]);
            if (next <= current || lcn < -1) throw new IOException("Invalid retrieval extent.");

            // FSCTL_GET_RETRIEVAL_POINTERS_AND_REFCOUNT may round StartingVcn down on continuation pages.
            if (next <= nextExpected)
            {
                current = next;
                continue;
            }
            long startVcn = current;
            long startLcn = lcn;
            if (startVcn < nextExpected)
            {
                long trim = nextExpected - startVcn;
                startVcn = nextExpected;
                if (startLcn >= 0) startLcn = checked(startLcn + trim);
            }

            long length = next - startVcn;
            if (startVcn != nextExpected || startVcn > long.MaxValue - length || (startLcn >= 0 && startLcn > totalClusters - length))
                throw new IOException("Invalid retrieval extent.");
            if (startLcn < 0)
            {
                hasSparse = true;
                destination.Add(new(startVcn, startLcn, length));
            }
            else
            {
                if (refCount > 1) hasShared = true;
                if (destination.Count > 0 && !destination[^1].IsSparse && destination[^1].End == startLcn)
                    destination[^1] = destination[^1] with { Length = checked(destination[^1].Length + length) };
                else
                    destination.Add(new(startVcn, startLcn, length));
            }
            current = next;
            nextExpected = next;
            rawCount++;
        }
        if (current <= expectedVcn) throw new IOException("Retrieval-pointer refcount query did not advance.");
        return current;
    }

    internal static Extent[] NormalizeExtents(Extent[] extents, long totalClusters)
    {
        var result = new List<Extent>();
        long nextVcn = 0;
        foreach (var extent in extents)
        {
            if (extent.Vcn != nextVcn || extent.Length <= 0 || extent.Lcn < -1 ||
                extent.Vcn > long.MaxValue - extent.Length || !extent.IsSparse && extent.Lcn > totalClusters - extent.Length)
                throw new IOException("Invalid retrieval extent.");
            nextVcn = extent.Vcn + extent.Length;
            if (result.Count > 0 && !extent.IsSparse && !result[^1].IsSparse && result[^1].End == extent.Lcn)
                result[^1] = result[^1] with { Length = checked(result[^1].Length + extent.Length) };
            else result.Add(extent);
        }
        return result.ToArray();
    }
}
