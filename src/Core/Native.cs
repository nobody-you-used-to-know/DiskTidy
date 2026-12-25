using System;
using System.Runtime.InteropServices;
using System.Text;

namespace DiskTidy.Core;

/// <summary>Win32 and NT entry points. Everything that touches the file system goes through here.</summary>
internal static unsafe class Native
{
    public const uint FILE_LIST_DIRECTORY = 0x1, FILE_WRITE_DATA = 0x2, FILE_TRAVERSE = 0x20, FILE_READ_ATTRIBUTES = 0x80,
        FILE_WRITE_ATTRIBUTES = 0x100, DELETE = 0x10000, SYNCHRONIZE = 0x100000;
    public const uint SHARE_ALL = 0x7, OPEN_EXISTING = 3;
    public const uint FLAG_BACKUP = 0x02000000, FLAG_OPEN_REPARSE = 0x00200000;

    // NtOpenFile options and object attributes
    public const uint O_DIRECTORY = 0x1, O_SYNC = 0x20, O_NON_DIRECTORY = 0x40, O_BACKUP = 0x4000, O_OPEN_REPARSE = 0x00200000;
    const uint OBJ_CASE_INSENSITIVE = 0x40;
    public const uint OBJ_DONT_REPARSE = 0x1000;

    public const int STATUS_INVALID_INFO_CLASS = unchecked((int)0xC0000003);
    public const int STATUS_INVALID_PARAMETER = unchecked((int)0xC000000D);
    public const int STATUS_INVALID_DEVICE_REQUEST = unchecked((int)0xC0000010);
    public const int STATUS_ACCESS_DENIED = unchecked((int)0xC0000022);
    public const int STATUS_OBJECT_NAME_NOT_FOUND = unchecked((int)0xC0000034);
    public const int STATUS_SHARING_VIOLATION = unchecked((int)0xC0000043);
    public const int STATUS_DELETE_PENDING = unchecked((int)0xC0000056);
    public const int STATUS_NOT_SUPPORTED = unchecked((int)0xC00000BB);
    public const int STATUS_DIRECTORY_NOT_EMPTY = unchecked((int)0xC0000101);
    public const int STATUS_CANNOT_DELETE = unchecked((int)0xC0000121);
    public const int STATUS_REPARSE_POINT_ENCOUNTERED = unchecked((int)0xC000050B);

    [StructLayout(LayoutKind.Sequential)]
    struct UNICODE_STRING { public ushort Length, MaximumLength; public char* Buffer; }

    [StructLayout(LayoutKind.Sequential)]
    struct OBJECT_ATTRIBUTES
    {
        public uint Length; public IntPtr RootDirectory; public UNICODE_STRING* ObjectName;
        public uint Attributes; public IntPtr SecurityDescriptor, SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct IO_STATUS_BLOCK { public IntPtr Status, Information; }

    [DllImport("ntdll.dll", ExactSpelling = true)]
    static extern int NtOpenFile(IntPtr* handle, uint access, OBJECT_ATTRIBUTES* oa, IO_STATUS_BLOCK* io, uint share, uint options);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    static extern int NtSetInformationFile(IntPtr handle, IO_STATUS_BLOCK* io, void* info, uint length, int infoClass);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    public static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    public static extern int CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    public static extern int GetFileInformationByHandleEx(IntPtr handle, int infoClass, void* buffer, int size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    static extern int GetFinalPathNameByHandleW(IntPtr handle, StringBuilder path, int size, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    static extern int GetDiskFreeSpaceExW(string folder, out ulong available, out ulong total, out ulong free);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    public static extern uint GetFileAttributesW(string path);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    static extern int SetProcessMitigationPolicy(int policy, uint* buffer, IntPtr size);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    static extern int DeviceIoControl(IntPtr h, uint code, void* input, int inSize, void* output, int outSize, int* returned, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    static extern int SetDefaultDllDirectories(uint flags);

    /// <summary>
    /// Load libraries from System32 only. A portable program often sits in Downloads, where someone else's DLL with a
    /// well-known name could be lying around.
    /// </summary>
    public static void SystemDllsOnly() => SetDefaultDllDirectories(0x800);

    public static bool Valid(IntPtr h) => h != IntPtr.Zero && h != new IntPtr(-1);

    public static string Extended(string path) =>
        path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path
        : path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path.Substring(2)
        : @"\\?\" + path;

    public static bool FolderExists(string path)
    {
        uint a = GetFileAttributesW(Extended(path));
        return a != uint.MaxValue && (a & 0x10) != 0;
    }

    public static bool FileExists(string path)
    {
        uint a = GetFileAttributesW(Extended(path));
        return a != uint.MaxValue && (a & 0x10) == 0;
    }

    /// <summary>
    /// Opens <paramref name="name"/> relative to an already open folder. Because the lookup starts at the handle and not at a
    /// path, swapping a parent folder for a junction in the meantime cannot redirect it.
    /// </summary>
    public static int OpenRelative(IntPtr parent, string name, uint access, uint options, uint objectFlags, out IntPtr handle)
    {
        fixed (char* chars = name)
        {
            UNICODE_STRING us; us.Length = us.MaximumLength = (ushort)(name.Length * 2); us.Buffer = chars;
            var oa = new OBJECT_ATTRIBUTES
            {
                Length = (uint)sizeof(OBJECT_ATTRIBUTES), RootDirectory = parent, ObjectName = &us,
                Attributes = OBJ_CASE_INSENSITIVE | objectFlags
            };
            IO_STATUS_BLOCK io; IntPtr h = IntPtr.Zero;
            int status = NtOpenFile(&h, access, &oa, &io, SHARE_ALL, options);
            handle = status >= 0 ? h : IntPtr.Zero;
            return status;
        }
    }

    /// <summary>Deletes whatever the handle refers to. The name disappears at once, even if another program still has it open.</summary>
    public static int MarkDeleted(IntPtr handle)
    {
        IO_STATUS_BLOCK io;
        uint flags = 0x1 | 0x2 | 0x10;                                         // DELETE | POSIX_SEMANTICS | IGNORE_READONLY
        int status = NtSetInformationFile(handle, &io, &flags, 4, 64);         // FileDispositionInformationEx
        if (status is STATUS_INVALID_PARAMETER or STATUS_INVALID_INFO_CLASS or STATUS_NOT_SUPPORTED or STATUS_INVALID_DEVICE_REQUEST)
        {
            byte delete = 1;                                                   // FAT, exFAT, some network drives
            status = NtSetInformationFile(handle, &io, &delete, 1, 13);        // FileDispositionInformation
        }
        return status;
    }

    public static string FinalPath(IntPtr handle)
    {
        var sb = new StringBuilder(1024);
        int n = GetFinalPathNameByHandleW(handle, sb, sb.Capacity, 0);
        if (n > sb.Capacity) { sb.EnsureCapacity(n + 1); n = GetFinalPathNameByHandleW(handle, sb, sb.Capacity, 0); }
        if (n == 0) return null;
        string s = sb.ToString();
        return s.StartsWith(@"\\?\UNC\", StringComparison.Ordinal) ? @"\\" + s.Substring(8)
             : s.StartsWith(@"\\?\", StringComparison.Ordinal) ? s.Substring(4) : s;
    }

    public static bool DiskSpace(string folder, out long free, out long total)
    {
        bool ok = GetDiskFreeSpaceExW(folder, out ulong a, out ulong t, out _) != 0;
        free = (long)a; total = (long)t;
        return ok;
    }

    /// <summary>
    /// Redirection Guard: this process will no longer follow junctions that a non-administrator created. It is the fix
    /// Microsoft applied to its own Disk Cleanup after CVE-2025-21420.
    /// </summary>
    public static bool EnableRedirectionGuard()
    {
        uint enforce = 1;
        return SetProcessMitigationPolicy(16, &enforce, (IntPtr)4) != 0;       // ProcessRedirectionTrustPolicy
    }

    /// <summary>True for spinning disks, where parallel reads make things slower instead of faster.</summary>
    public static bool IsSpinningDisk(string path)
    {
        try
        {
            string root = System.IO.Path.GetPathRoot(path);
            if (root == null || root.Length < 2 || root[1] != ':') return false;
            IntPtr h = CreateFileW(@"\\.\" + root.Substring(0, 2), 0, SHARE_ALL, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (!Valid(h)) return false;
            try
            {
                uint* query = stackalloc uint[3]; query[0] = 7; query[1] = 0; query[2] = 0;   // StorageDeviceSeekPenaltyProperty
                byte* result = stackalloc byte[12]; int got;
                return DeviceIoControl(h, 0x2D1400, query, 12, result, 12, &got, IntPtr.Zero) != 0 && got >= 9 && result[8] != 0;
            }
            finally { CloseHandle(h); }
        }
        catch { return false; }
    }
}
