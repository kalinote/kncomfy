using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;

namespace KNComfy;

// Use independent files even for unchanged packages. NTFS compresses data on write.
internal static class RuntimeDisk
{
    const uint ReadWrite = 0xc0000000, BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000;
    const uint SetCompression = 0x0009c040;
    const int StandardInfo = 1, CompressionInfo = 8;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFile(string name, uint access, FileShare share, IntPtr security,
        FileMode mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(SafeFileHandle file, uint code, ref ushort format, int length,
        IntPtr output, int size, out int returned, IntPtr overlapped);

    [StructLayout(LayoutKind.Sequential)]
    struct Standard
    {
        public long Allocation, Size;
        public uint Links;
        public byte Deleting, Directory;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Compressed
    {
        public long Size;
        public ushort Format;
        public byte Unit, Chunk, Cluster;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out Standard info, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out Compressed info, int size);

    // Only called on a freshly allocated, empty environment. No changes to the parent or source.
    internal static void Create(string root, Action<string> progress)
    {
        if (Path.Exists(root)) throw new IOException("目标环境目录已存在。");
        Directory.CreateDirectory(root);
        LocalFiles.Plain(root);
        using var file = CreateFile(root, ReadWrite, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero,
            FileMode.Open, BackupSemantics | OpenReparsePoint, IntPtr.Zero);
        ushort format = 1; // COMPRESSION_FORMAT_DEFAULT
        bool enabled = !file.IsInvalid && DeviceIoControl(file, SetCompression, ref format, sizeof(ushort),
            IntPtr.Zero, 0, out _, IntPtr.Zero);
        progress(enabled ? "新环境已启用 NTFS 透明压缩。" : "此位置无法启用透明压缩，继续使用普通独立文件。");
    }

    internal static (long Allocated, bool Shared) Measure(FileInfo item)
    {
        using var file = CreateFile(item.FullName, 0, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero,
            FileMode.Open, OpenReparsePoint, IntPtr.Zero);
        if (file.IsInvalid || !GetFileInformationByHandleEx(file, StandardInfo, out Standard info, Marshal.SizeOf<Standard>()))
            throw new IOException("无法读取文件分配信息。", new Win32Exception(Marshal.GetLastWin32Error()));
        if (info.Directory != 0 || info.Deleting != 0 || info.Size != item.Length)
            throw new IOException("文件已变化，请重新扫描。");
        long bytes = info.Allocation;
        if ((item.Attributes & (FileAttributes.Compressed | FileAttributes.SparseFile)) != 0 &&
            GetFileInformationByHandleEx(file, CompressionInfo, out Compressed compact, Marshal.SizeOf<Compressed>()))
            bytes = compact.Size;
        return (bytes, info.Links != 1);
    }

    // Existing history needs an explicit opt-in. Refuse shared files and external writers.
    internal static bool Compact(string path)
    {
        var item = new FileInfo(path);
        if (item.Attributes.HasFlag(FileAttributes.Compressed) || item.Length < 4096) return false;
        using var file = CreateFile(path, ReadWrite, FileShare.None, IntPtr.Zero, FileMode.Open,
            OpenReparsePoint, IntPtr.Zero);
        if (file.IsInvalid || !GetFileInformationByHandleEx(file, StandardInfo, out Standard info, Marshal.SizeOf<Standard>())
            || info.Links != 1 || info.Directory != 0 || info.Deleting != 0)
            throw new IOException("文件已被占用或含链接，停止压缩。");
        ushort format = 1;
        if (!DeviceIoControl(file, SetCompression, ref format, sizeof(ushort), IntPtr.Zero, 0, out _, IntPtr.Zero))
            throw new IOException("无法启用 NTFS 压缩，已停止。此前压缩的文件可继续使用。",
                new Win32Exception(Marshal.GetLastWin32Error()));
        return true;
    }
}
