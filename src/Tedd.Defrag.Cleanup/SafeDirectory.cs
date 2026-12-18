using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Tedd.Defrag.Cleanup;

/// <summary>Raised when a path cannot be opened safely, for example because a component is a link.</summary>
public sealed class UnsafePathException(string message) : IOException(message);

/// <summary>Metadata read from an open handle.</summary>
public readonly record struct HandleInfo(FileAttributes Attributes, DateTime CreationUtc, DateTime LastWriteUtc, uint VolumeSerial, long Length, uint Links)
{
    public bool IsReparsePoint => (Attributes & FileAttributes.ReparsePoint) != 0;
    public bool IsDirectory => (Attributes & FileAttributes.Directory) != 0;
    /// <summary>Cloud placeholders and offline files: opening their data can start a download.</summary>
    public bool IsOffline => (Attributes & (FileAttributes.Offline | RecallOnOpen | RecallOnDataAccess)) != 0;
    internal const FileAttributes RecallOnOpen = (FileAttributes)0x40000;
    internal const FileAttributes RecallOnDataAccess = (FileAttributes)0x400000;
}

/// <summary>One entry of a directory listing, read through the directory handle.</summary>
public readonly record struct DirectoryEntry(string Name, FileAttributes Attributes, long Length, DateTime CreationUtc, DateTime LastWriteUtc)
{
    public bool IsDirectory => (Attributes & FileAttributes.Directory) != 0;
    public bool IsReparsePoint => (Attributes & FileAttributes.ReparsePoint) != 0;
}

public enum DeleteOutcome { Deleted, NotFound, Failed }

/// <summary>
/// A directory held open by handle. Children are opened relative to this handle, one name at a
/// time, with FILE_OPEN_REPARSE_POINT. A link (junction, symbolic link, mount point or any other
/// reparse point) is opened as itself and then refused, and a change of volume is refused. After a
/// child is open, renames or link swaps on its path have no effect on the handle; this closes the
/// check-then-use race of path-based deletion. Files are deleted through their own handle.
/// </summary>
public sealed class SafeDirectory : IDisposable
{
    private readonly SafeFileHandle _handle;

    public string Path { get; }
    public HandleInfo Info { get; }
    /// <summary>True when the folder was opened with delete access.</summary>
    public bool CanDelete { get; }

    private SafeDirectory(SafeFileHandle handle, string path, HandleInfo info, bool canDelete = false)
    {
        _handle = handle; Path = path; Info = info; CanDelete = canDelete;
    }

    public void Dispose() => _handle.Dispose();

    /// <summary>
    /// Opens a directory from the drive root, one component at a time. Any link on the way is refused,
    /// so the result is the literal path and not a redirected location. Only local drive-letter paths are accepted.
    /// </summary>
    public static SafeDirectory Open(string path)
    {
        string full = System.IO.Path.GetFullPath(path);
        string root = System.IO.Path.GetPathRoot(full) ?? "";
        if (root.Length != 3 || root[1] != ':' || root[2] != '\\' || !char.IsAsciiLetter(root[0]))
            throw new UnsafePathException($"Only local drive paths are accepted: {path}");
        var handle = Native.CreateFileW(@"\\?\" + root, Native.FILE_LIST_DIRECTORY | Native.FILE_TRAVERSE | Native.FILE_READ_ATTRIBUTES | Native.SYNCHRONIZE,
            Native.FILE_SHARE_ALL, 0, Native.OPEN_EXISTING, Native.FILE_FLAG_BACKUP_SEMANTICS | Native.FILE_FLAG_OPEN_REPARSE_POINT, 0);
        if (handle.IsInvalid) throw new IOException($"Unable to open {root}: {Marshal.GetPInvokeErrorMessage(Marshal.GetLastPInvokeError())}");
        var current = new SafeDirectory(handle, root, Native.Query(handle));
        string[] parts = full[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        try
        {
            for (int i = 0; i < parts.Length; i++)
            {
                // Intermediate folders need no listing right; the final folder is listed.
                var next = current.OpenDirectory(parts[i], list: i == parts.Length - 1);
                current.Dispose();
                current = next;
            }
            return current;
        }
        catch
        {
            current.Dispose();
            throw;
        }
    }

    /// <summary>Opens a child directory by name. Throws <see cref="UnsafePathException"/> for a link or another volume.</summary>
    public SafeDirectory OpenDirectory(string name, bool forDelete = false, bool list = true)
    {
        uint access = Native.FILE_TRAVERSE | Native.FILE_READ_ATTRIBUTES | Native.SYNCHRONIZE | (list ? Native.FILE_LIST_DIRECTORY : 0) | (forDelete ? Native.DELETE : 0);
        int status = OpenChild(name, access, Native.FILE_SHARE_ALL, Native.FILE_DIRECTORY_FILE, out var handle);
        if (status < 0) throw Native.Exception(status, Combine(name));
        try
        {
            var info = Native.Query(handle);
            Validate(info, Combine(name));
            return new SafeDirectory(handle, Combine(name), info, forDelete);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>Reads the directory listing through the handle. Names are single components.</summary>
    public List<DirectoryEntry> List()
    {
        var entries = new List<DirectoryEntry>();
        var buffer = new byte[64 * 1024];
        bool first = true;
        while (true)
        {
            bool ok;
            unsafe
            {
                fixed (byte* p = buffer)
                    ok = Native.GetFileInformationByHandleEx(_handle, first ? Native.FileFullDirectoryRestartInfo : Native.FileFullDirectoryInfo, p, (uint)buffer.Length);
            }
            first = false;
            if (!ok)
            {
                int error = Marshal.GetLastPInvokeError();
                if (error is Native.ERROR_NO_MORE_FILES or Native.ERROR_FILE_NOT_FOUND) return entries;
                throw new IOException($"Unable to read {Path}: {Marshal.GetPInvokeErrorMessage(error)}");
            }
            int offset = 0;
            while (true)
            {
                var entry = buffer.AsSpan(offset);
                int next = (int)BinaryPrimitives.ReadUInt32LittleEndian(entry);
                int nameLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(entry[60..]);
                string name = MemoryMarshal.Cast<byte, char>(entry.Slice(68, nameLength)).ToString();
                if (name is not ("." or ".."))
                    entries.Add(new DirectoryEntry(name,
                        (FileAttributes)BinaryPrimitives.ReadUInt32LittleEndian(entry[56..]),
                        BinaryPrimitives.ReadInt64LittleEndian(entry[40..]),
                        Native.Time(BinaryPrimitives.ReadInt64LittleEndian(entry[8..])),
                        Native.Time(BinaryPrimitives.ReadInt64LittleEndian(entry[24..]))));
                if (next == 0) break;
                offset += next;
            }
        }
    }

    /// <summary>
    /// Opens a child file for deletion, lets <paramref name="approve"/> check the metadata read from that
    /// same handle, and marks the file for deletion through the handle. A refused or uncertain file stays.
    /// </summary>
    public DeleteOutcome DeleteFile(string name, Func<HandleInfo, string?> approve, out HandleInfo info, out string? reason)
    {
        info = default; reason = null;
        // Readers may continue; writers and deleters must be absent (conservative sharing).
        int status = OpenChild(name, Native.DELETE | Native.FILE_READ_ATTRIBUTES | Native.SYNCHRONIZE, Native.FILE_SHARE_READ, Native.FILE_NON_DIRECTORY_FILE, out var handle);
        if (Native.IsNotFound(status)) return DeleteOutcome.NotFound;
        if (status < 0) { reason = Native.Message(status); return DeleteOutcome.Failed; }
        using (handle)
        {
            try { info = Native.Query(handle); }
            catch (IOException e) { reason = e.Message; return DeleteOutcome.Failed; }
            reason = info.IsReparsePoint ? "it is a link" : info.IsDirectory ? "it is a folder" : info.VolumeSerial != Info.VolumeSerial ? "it is on another volume" : approve(info);
            if (reason != null) return DeleteOutcome.Failed;
            return Native.MarkForDeletion(handle, out reason) ? DeleteOutcome.Deleted : DeleteOutcome.Failed;
        }
    }

    /// <summary>Marks this directory for deletion. It must have been opened for delete and must be empty.</summary>
    public bool TryDelete(out string? reason) => Native.MarkForDeletion(_handle, out reason);

    private string Combine(string name) => System.IO.Path.Combine(Path, name);

    private void Validate(HandleInfo info, string path)
    {
        if (info.IsReparsePoint) throw new UnsafePathException($"{path} is a link and is not followed.");
        if (!info.IsDirectory) throw new UnsafePathException($"{path} is not a folder.");
        if (info.VolumeSerial != Info.VolumeSerial) throw new UnsafePathException($"{path} is on another volume.");
    }

    private unsafe int OpenChild(string name, uint access, uint share, uint options, out SafeFileHandle handle)
    {
        if (name.Length == 0 || name.Length > 255 || name is "." or ".." || name.AsSpan().IndexOfAny('\\', '/', '\0') >= 0 || name.Contains(':'))
            throw new UnsafePathException($"Refused name '{name}' in {Path}.");
        bool added = false;
        _handle.DangerousAddRef(ref added);
        try
        {
            fixed (char* p = name)
            {
                var unicode = new Native.UNICODE_STRING { Length = (ushort)(name.Length * 2), MaximumLength = (ushort)(name.Length * 2), Buffer = p };
                var attributes = new Native.OBJECT_ATTRIBUTES
                {
                    Length = (uint)sizeof(Native.OBJECT_ATTRIBUTES), RootDirectory = _handle.DangerousGetHandle(),
                    ObjectName = &unicode, Attributes = Native.OBJ_CASE_INSENSITIVE
                };
                Native.IO_STATUS_BLOCK io;
                return Native.NtCreateFile(out handle, access, &attributes, &io, null, 0, share, Native.FILE_OPEN,
                    options | Native.FILE_OPEN_REPARSE_POINT | Native.FILE_SYNCHRONOUS_IO_NONALERT, null, 0);
            }
        }
        finally { if (added) _handle.DangerousRelease(); }
    }
}

internal static unsafe partial class Native
{
    public const uint DELETE = 0x10000, SYNCHRONIZE = 0x100000, FILE_READ_ATTRIBUTES = 0x80, FILE_LIST_DIRECTORY = 0x1, FILE_TRAVERSE = 0x20;
    public const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, FILE_SHARE_DELETE = 4, FILE_SHARE_ALL = 7;
    public const uint OPEN_EXISTING = 3, FILE_FLAG_BACKUP_SEMANTICS = 0x02000000, FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
    public const uint FILE_OPEN = 1, FILE_DIRECTORY_FILE = 0x1, FILE_NON_DIRECTORY_FILE = 0x40, FILE_SYNCHRONOUS_IO_NONALERT = 0x20, FILE_OPEN_REPARSE_POINT = 0x200000;
    public const uint OBJ_CASE_INSENSITIVE = 0x40;
    public const int FileDispositionInfo = 4, FileFullDirectoryInfo = 14, FileFullDirectoryRestartInfo = 15, FileDispositionInfoEx = 21;
    public const int ERROR_FILE_NOT_FOUND = 2, ERROR_NO_MORE_FILES = 18, ERROR_INVALID_FUNCTION = 1, ERROR_NOT_SUPPORTED = 50, ERROR_INVALID_PARAMETER = 87;
    private const uint FILE_DISPOSITION_FLAG_DELETE = 0x1, FILE_DISPOSITION_FLAG_POSIX_SEMANTICS = 0x2, FILE_DISPOSITION_FLAG_IGNORE_READONLY_ATTRIBUTE = 0x10;
    private const int STATUS_OBJECT_NAME_NOT_FOUND = unchecked((int)0xC0000034), STATUS_OBJECT_PATH_NOT_FOUND = unchecked((int)0xC000003A), STATUS_DELETE_PENDING = unchecked((int)0xC0000056);

    [StructLayout(LayoutKind.Sequential)]
    public struct UNICODE_STRING { public ushort Length; public ushort MaximumLength; public char* Buffer; }

    [StructLayout(LayoutKind.Sequential)]
    public struct OBJECT_ATTRIBUTES
    {
        public uint Length; public nint RootDirectory; public UNICODE_STRING* ObjectName; public uint Attributes;
        public void* SecurityDescriptor; public void* SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct IO_STATUS_BLOCK { public nint Status; public nuint Information; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BY_HANDLE_FILE_INFORMATION
    {
        public uint FileAttributes;
        public uint CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint VolumeSerialNumber, SizeHigh, SizeLow, NumberOfLinks, IndexHigh, IndexLow;
    }

    [LibraryImport("ntdll.dll")]
    public static partial int NtCreateFile(out SafeFileHandle handle, uint access, OBJECT_ATTRIBUTES* attributes, IO_STATUS_BLOCK* io,
        long* allocationSize, uint fileAttributes, uint share, uint disposition, uint options, void* eaBuffer, uint eaLength);

    [LibraryImport("ntdll.dll")]
    private static partial int RtlNtStatusToDosError(int status);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandle(SafeFileHandle handle, BY_HANDLE_FILE_INFORMATION* info);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, void* buffer, uint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileInformationByHandle(SafeFileHandle handle, int infoClass, void* buffer, uint size);

    public static HandleInfo Query(SafeFileHandle handle)
    {
        BY_HANDLE_FILE_INFORMATION info;
        if (!GetFileInformationByHandle(handle, &info)) throw new IOException(Marshal.GetPInvokeErrorMessage(Marshal.GetLastPInvokeError()));
        return new HandleInfo((FileAttributes)info.FileAttributes,
            Time(((long)info.CreationHigh << 32) | info.CreationLow), Time(((long)info.WriteHigh << 32) | info.WriteLow),
            info.VolumeSerialNumber, ((long)info.SizeHigh << 32) | info.SizeLow, info.NumberOfLinks);
    }

    /// <summary>
    /// POSIX-semantics delete removes the name at once and ignores the read-only attribute without changing it.
    /// File systems without that support fall back to the classic delete disposition.
    /// </summary>
    public static bool MarkForDeletion(SafeFileHandle handle, out string? reason)
    {
        uint flags = FILE_DISPOSITION_FLAG_DELETE | FILE_DISPOSITION_FLAG_POSIX_SEMANTICS | FILE_DISPOSITION_FLAG_IGNORE_READONLY_ATTRIBUTE;
        if (SetFileInformationByHandle(handle, FileDispositionInfoEx, &flags, sizeof(uint))) { reason = null; return true; }
        int error = Marshal.GetLastPInvokeError();
        if (error is ERROR_INVALID_PARAMETER or ERROR_NOT_SUPPORTED or ERROR_INVALID_FUNCTION)
        {
            byte delete = 1;
            if (SetFileInformationByHandle(handle, FileDispositionInfo, &delete, 1)) { reason = null; return true; }
            error = Marshal.GetLastPInvokeError();
        }
        reason = Marshal.GetPInvokeErrorMessage(error);
        return false;
    }

    public static DateTime Time(long fileTime) => fileTime <= 0 ? DateTime.MinValue : DateTime.FromFileTimeUtc(fileTime);
    public static bool IsNotFound(int status) => status is STATUS_OBJECT_NAME_NOT_FOUND or STATUS_OBJECT_PATH_NOT_FOUND or STATUS_DELETE_PENDING;
    public static string Message(int status) => Marshal.GetPInvokeErrorMessage(RtlNtStatusToDosError(status));
    public static IOException Exception(int status, string path) =>
        IsNotFound(status) ? new DirectoryNotFoundException($"{path} was not found.") : new IOException($"Unable to open {path}: {Message(status)}", new Win32Exception(RtlNtStatusToDosError(status)));
}
