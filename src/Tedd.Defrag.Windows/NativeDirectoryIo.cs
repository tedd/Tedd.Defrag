using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Storage.FileSystem;

namespace Tedd.Defrag.Windows;

internal static unsafe class NativeDirectoryIo
{
    internal const int StatusSuccess = 0;
    internal const int StatusNoMoreFiles = unchecked((int)0x80000006);
    internal const int StatusNoSuchFile = unchecked((int)0xC000000F);
    internal const int StatusInvalidInfoClass = unchecked((int)0xC0000003);
    internal const int StatusInvalidParameter = unchecked((int)0xC000000D);
    internal const int StatusNotSupported = unchecked((int)0xC00000BB);

    private const uint FileListDirectory = 0x00000001u;
    private const uint FileReadAttributes = 0x00000080u;
    private const uint Synchronize = 0x00100000u;
    private const uint FileShareAll = 0x00000007u; // READ | WRITE | DELETE

    private const uint ObjCaseInsensitive = 0x00000040u;
    private const uint FileOpen = 0x00000001u;
    private const uint FileSynchronousIoNonAlert = 0x00000020u;
    private const uint FileNonDirectoryFile = 0x00000040u;
    private const uint FileOpenForBackupIntent = 0x00004000u;
    private const uint FileOpenReparsePoint = 0x00200000u;

    internal const int FileFullDirectoryInformationClass = 2;
    internal const int FileIdExtdDirectoryInformationClass = 60;
    private const int FileBasicInformationClass = 4;

    // new DateTime(1601, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks
    private const long FileTimeOffset = 504_911_232_000_000_000L;

    internal static long FileTimeToUtcTicks(long fileTime)
    {
        if (fileTime <= 0) return 0;
        long max = DateTime.MaxValue.Ticks - FileTimeOffset;
        return fileTime > max ? DateTime.MaxValue.Ticks : fileTime + FileTimeOffset;
    }

    internal static SafeFileHandle OpenDirectory(string extendedPath, out int win32Error)
    {
        var flags = FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OPEN_REPARSE_POINT;
        var handle = PInvoke.CreateFile(
            extendedPath,
            FileListDirectory | Synchronize,
            FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE | FILE_SHARE_MODE.FILE_SHARE_DELETE,
            null,
            FILE_CREATION_DISPOSITION.OPEN_EXISTING,
            flags,
            null);
        if (handle.IsInvalid)
        {
            win32Error = Marshal.GetLastWin32Error();
            handle.Dispose();
            return handle;
        }
        win32Error = 0;
        return handle;
    }

    internal static int QueryDirectory(SafeFileHandle directoryHandle, byte[] buffer, int fileInformationClass, bool restartScan, out int bytesReturned)
    {
        bool addedRef = false;
        try
        {
            directoryHandle.DangerousAddRef(ref addedRef);
            fixed (byte* pBuf = buffer)
            {
                int status = NtQueryDirectoryFile(
                    directoryHandle.DangerousGetHandle(),
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    out var iosb,
                    pBuf,
                    (uint)buffer.Length,
                    fileInformationClass,
                    ReturnSingleEntry: false,
                    FileName: null,
                    RestartScan: restartScan);
                bytesReturned = status >= 0 ? checked((int)iosb.Information) : 0;
                return status;
            }
        }
        finally
        {
            if (addedRef) directoryHandle.DangerousRelease();
        }
    }

    internal static bool IsInfoClassUnsupported(int status)
        => status is StatusInvalidInfoClass or StatusInvalidParameter or StatusNotSupported;

    /// <summary>
    /// Opens a file relative to an open parent directory handle with FILE_READ_ATTRIBUTES | SYNCHRONIZE only.
    /// Avoids full path re-traversal, managed string allocations, and data-read minifilter triggers.
    /// </summary>
    internal static int OpenRelativeFileForAttributes(
        SafeFileHandle parentDirectory,
        byte* utf16NameBytes,
        int utf16NameByteLength,
        out IntPtr fileHandle)
    {
        fileHandle = IntPtr.Zero;
        if (utf16NameByteLength <= 0 || utf16NameByteLength > ushort.MaxValue || (utf16NameByteLength & 1) != 0)
            return unchecked((int)0xC0000033); // STATUS_OBJECT_NAME_INVALID

        bool addedRef = false;
        try
        {
            parentDirectory.DangerousAddRef(ref addedRef);
            var name = new UnicodeString
            {
                Length = (ushort)utf16NameByteLength,
                MaximumLength = (ushort)utf16NameByteLength,
                Buffer = (char*)utf16NameBytes
            };
            var oa = new ObjectAttributes
            {
                Length = (uint)sizeof(ObjectAttributes),
                RootDirectory = parentDirectory.DangerousGetHandle(),
                ObjectName = &name,
                Attributes = ObjCaseInsensitive,
                SecurityDescriptor = null,
                SecurityQualityOfService = null
            };
            return NtCreateFile(
                out fileHandle,
                FileReadAttributes | Synchronize,
                ref oa,
                out _,
                AllocationSize: null,
                FileAttributes: 0,
                ShareAccess: FileShareAll,
                CreateDisposition: FileOpen,
                CreateOptions: FileNonDirectoryFile | FileOpenReparsePoint | FileOpenForBackupIntent | FileSynchronousIoNonAlert,
                EaBuffer: null,
                EaLength: 0);
        }
        finally
        {
            if (addedRef) parentDirectory.DangerousRelease();
        }
    }

    internal static bool TryQueryBasicAttributes(IntPtr fileHandle, out uint fileAttributes)
    {
        FileBasicInformation info = default;
        int status = NtQueryInformationFile(fileHandle, out _, &info, (uint)sizeof(FileBasicInformation), FileBasicInformationClass);
        if (status >= 0)
        {
            fileAttributes = info.FileAttributes;
            return true;
        }
        fileAttributes = 0;
        return false;
    }

    internal static int Control(IntPtr handle, uint code, ReadOnlySpan<byte> input, Span<byte> output, out int error)
    {
        fixed (byte* pIn = input)
        fixed (byte* pOut = output)
        {
            bool ok = DeviceIoControlRaw(handle, code, pIn, (uint)input.Length, pOut, (uint)output.Length, out uint returned, IntPtr.Zero);
            error = ok ? 0 : Marshal.GetLastWin32Error();
            return checked((int)returned);
        }
    }

    internal static void CloseHandle(IntPtr handle)
    {
        if (handle != IntPtr.Zero && handle != new IntPtr(-1))
            _ = NtClose(handle);
    }

    internal static Win32Exception ExceptionFromNtStatus(int status)
        => new((int)RtlNtStatusToDosError(status));

    internal static bool IsDotOrDotDot(ReadOnlySpan<byte> utf16Bytes)
    {
        if (utf16Bytes.Length == 2) return utf16Bytes[0] == (byte)'.' && utf16Bytes[1] == 0;
        if (utf16Bytes.Length == 4) return utf16Bytes[0] == (byte)'.' && utf16Bytes[1] == 0 && utf16Bytes[2] == (byte)'.' && utf16Bytes[3] == 0;
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public char* Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ObjectAttributes
    {
        public uint Length;
        public IntPtr RootDirectory;
        public UnicodeString* ObjectName;
        public uint Attributes;
        public void* SecurityDescriptor;
        public void* SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct IoStatusBlock
    {
        public IntPtr Status;
        public nuint Information;
    }

    internal const int FileFullDirInformationFileNameOffset = 68;
    internal const int FileIdExtdDirInformationFileNameOffset = 88;

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct FileId128(ulong Low, ulong High)
    {
        public bool IsValid => (Low | High) != 0 && !(Low == ulong.MaxValue && High == ulong.MaxValue);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FileFullDirInformationHeader
    {
        public uint NextEntryOffset;
        public uint FileIndex;
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public long EndOfFile;
        public long AllocationSize;
        public uint FileAttributes;
        public uint FileNameLength;
        public uint EaSize;
        // WCHAR FileName[1] begins immediately at offset 68 (note: sizeof(struct) is padded to 72).
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FileIdExtdDirInformationHeader
    {
        public uint NextEntryOffset;
        public uint FileIndex;
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public long EndOfFile;
        public long AllocationSize;
        public uint FileAttributes;
        public uint FileNameLength;
        public uint EaSize;
        public uint ReparsePointTag;
        public FileId128 FileId;
        // WCHAR FileName[1] begins immediately at offset 88.
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileBasicInformation
    {
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public uint FileAttributes;
        private uint _reserved;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryDirectoryFile(
        IntPtr fileHandle,
        IntPtr eventHandle,
        IntPtr apcRoutine,
        IntPtr apcContext,
        out IoStatusBlock ioStatusBlock,
        byte* fileInformation,
        uint length,
        int fileInformationClass,
        [MarshalAs(UnmanagedType.U1)] bool ReturnSingleEntry,
        UnicodeString* FileName,
        [MarshalAs(UnmanagedType.U1)] bool RestartScan);

    [DllImport("ntdll.dll")]
    private static extern int NtCreateFile(
        out IntPtr fileHandle,
        uint desiredAccess,
        ref ObjectAttributes objectAttributes,
        out IoStatusBlock ioStatusBlock,
        long* AllocationSize,
        uint FileAttributes,
        uint ShareAccess,
        uint CreateDisposition,
        uint CreateOptions,
        void* EaBuffer,
        uint EaLength);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationFile(
        IntPtr fileHandle,
        out IoStatusBlock ioStatusBlock,
        void* fileInformation,
        uint length,
        int fileInformationClass);

    [DllImport("ntdll.dll")]
    private static extern int NtClose(IntPtr handle);

    [DllImport("ntdll.dll")]
    private static extern uint RtlNtStatusToDosError(int status);

    [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControlRaw(
        IntPtr hDevice,
        uint dwIoControlCode,
        byte* lpInBuffer,
        uint nInBufferSize,
        byte* lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);
}
