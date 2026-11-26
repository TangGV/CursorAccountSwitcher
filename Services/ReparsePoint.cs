using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace CursorAccountSwitcher.Services;

/// <summary>
/// Windows 目录联接（junction）的最小封装。
///
/// 为什么不用 Directory.CreateSymbolicLink：符号链接要管理员权限或开发者模式，
/// junction 不需要；而且 junction 只能指向本机目录，刚好是这里要的语义。
///
/// 删除一律走 RemoveDirectoryW：它对 junction 只摘链接、不碰目标目录。
/// 绝不能用 Directory.Delete(path, recursive: true) —— 那会顺着链接把目标目录里的
/// 用户数据一起删掉，是这类工具最典型的「把主账号数据删没了」事故。
/// </summary>
public static class ReparsePoint
{
    private const uint FsctlSetReparsePoint = 0x000900A4;
    private const uint GenericWrite = 0x40000000;
    private const uint ShareAll = 0x00000007;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint IoReparseTagMountPoint = 0xA0000003;

    /// <summary>NT 命名空间前缀。junction 的替换名必须带它，否则资源管理器打不开。</summary>
    private const string NtPrefix = @"\??\";

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle device,
        uint controlCode,
        byte[] inBuffer,
        int inBufferSize,
        IntPtr outBuffer,
        int outBufferSize,
        out int bytesReturned,
        IntPtr overlapped);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveDirectoryW(string path);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFileAttributesW(string fileName);

    private const uint InvalidFileAttributes = 0xFFFFFFFF;
    private const uint FileAttributeDirectory = 0x10;
    private const uint FileAttributeReparsePoint = 0x400;

    /// <summary>
    /// 路径本身是否存在（不解析链接目标）。坏链接也算存在。
    ///
    /// 为什么单独做这个：要判断「这个账号的 conversations 是不是已经挂好了」，
    /// 链接目标临时不在（主账号目录被移走）时链接本身还在，不能当成「没建过」
    /// 然后在已有链接上再建一次。
    ///
    /// 走 GetFileAttributesW 而不是 DirectoryInfo.Attributes：后者靠抛异常表达「没有」，
    /// 而状态查询每 5 秒会对每个账号跑一遍，不该拿异常当控制流。
    /// </summary>
    public static bool Exists(string path)
    {
        var attributes = GetFileAttributesW(path);
        return attributes != InvalidFileAttributes;
    }

    /// <summary>是不是 junction / 符号链接（不解析目标，坏链接也算）。</summary>
    public static bool IsLink(string path)
    {
        var attributes = GetFileAttributesW(path);
        return attributes != InvalidFileAttributes
               && (attributes & FileAttributeReparsePoint) != 0;
    }

    /// <summary>存在、是目录、且不是链接。用来区分「应用自己建的真实目录」和「我们挂的链接」。</summary>
    public static bool IsRealDirectory(string path)
    {
        var attributes = GetFileAttributesW(path);
        return attributes != InvalidFileAttributes
               && (attributes & FileAttributeDirectory) != 0
               && (attributes & FileAttributeReparsePoint) == 0;
    }

    /// <summary>链接指向的目标；不是链接、或读不出来时返回 null。</summary>
    public static string? GetTarget(string path)
    {
        try
        {
            var info = new DirectoryInfo(path);
            if ((info.Attributes & FileAttributes.ReparsePoint) == 0)
            {
                return null;
            }

            return info.LinkTarget;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>建一个目录联接。linkPath 会先被创建成空目录，再被打上重解析点。</summary>
    public static void CreateJunction(string linkPath, string targetPath)
    {
        var link = Path.GetFullPath(linkPath).TrimEnd('\\', '/');
        var target = Path.GetFullPath(targetPath).TrimEnd('\\', '/');

        if (!Directory.Exists(target))
        {
            throw new InvalidOperationException("目标目录不存在：" + target);
        }

        Directory.CreateDirectory(link);

        var substitute = Encoding.Unicode.GetBytes(NtPrefix + target);
        var printName = Encoding.Unicode.GetBytes(target);

        // MOUNT_POINT_REPARSE_BUFFER（注意：这里没有 Flags 字段，
        // Flags 是 SYMBOLIC_LINK_REPARSE_BUFFER 才有的，写进来会让路径偏移 4 字节，
        // 内核直接返回 ERROR_REPARSE_DATA_INVALID 4392）：
        //   0..4    ReparseTag
        //   4..6    ReparseDataLength（不含这 8 字节公共头）
        //   6..8    Reserved
        //   8..10   SubstituteNameOffset（相对 PathBuffer 起点，即 16）
        //  10..12   SubstituteNameLength
        //  12..14   PrintNameOffset
        //  14..16   PrintNameLength
        //  16..     PathBuffer（两段宽字符串，各以 \0 结尾）
        var pathBytes = substitute.Length + 2 + printName.Length + 2;
        var dataLength = 8 + pathBytes;
        var buffer = new byte[8 + dataLength];

        BitConverter.TryWriteBytes(buffer.AsSpan(0, 4), IoReparseTagMountPoint);
        BitConverter.TryWriteBytes(buffer.AsSpan(4, 2), (ushort)dataLength);
        BitConverter.TryWriteBytes(buffer.AsSpan(6, 2), (ushort)0);
        BitConverter.TryWriteBytes(buffer.AsSpan(8, 2), (ushort)0);
        BitConverter.TryWriteBytes(buffer.AsSpan(10, 2), (ushort)substitute.Length);
        BitConverter.TryWriteBytes(buffer.AsSpan(12, 2), (ushort)(substitute.Length + 2));
        BitConverter.TryWriteBytes(buffer.AsSpan(14, 2), (ushort)printName.Length);

        substitute.CopyTo(buffer, 16);
        printName.CopyTo(buffer, 18 + substitute.Length);

        using var handle = CreateFileW(link, GenericWrite, ShareAll, IntPtr.Zero,
            OpenExisting, FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero);

        if (handle.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "打开目录失败：" + link);
        }

        if (!DeviceIoControl(handle, FsctlSetReparsePoint, buffer, buffer.Length,
                IntPtr.Zero, 0, out _, IntPtr.Zero))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "设置 junction 失败：" + link);
        }
    }

    /// <summary>摘掉目录联接，目标目录里的内容保持不动。返回是否真的摘掉了。</summary>
    public static bool RemoveJunction(string path)
    {
        if (!IsLink(path))
        {
            return false;
        }

        return RemoveDirectoryW(Path.GetFullPath(path).TrimEnd('\\', '/'));
    }
}
