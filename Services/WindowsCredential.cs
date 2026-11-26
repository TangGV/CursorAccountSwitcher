using System.ComponentModel;
using System.Runtime.InteropServices;

namespace CursorAccountSwitcher.Services;

/// <summary>
/// Windows 凭据管理器里的 Generic 凭据。Antigravity 的登录就存在 gemini:antigravity 这一条里，
/// 值是 JSON 明文（不是 DPAPI 加密的），所以导出/导入可以直接搬运字节。
/// 只读写调用方指定的目标名，不碰其它凭据。
/// </summary>
public static class WindowsCredential
{
    private const uint Generic = 1;

    /// <summary>和 Antigravity 自己写的一致：本机持久化，不随漫游走。</summary>
    private const uint PersistLocalMachine = 2;

    public readonly record struct Entry(string Target, string User, byte[] Blob);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public uint Flags;
        public uint Type;
        public string TargetName;
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string? UserName;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CredReadW")]
    private static extern bool CredRead(string target, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CredWriteW")]
    private static extern bool CredWrite(ref Credential credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredFree")]
    private static extern void CredFree(IntPtr credential);

    /// <summary>读一条 Generic 凭据；不存在或结构异常时返回 null。</summary>
    public static Entry? Read(string target)
    {
        if (string.IsNullOrWhiteSpace(target) || !CredRead(target, Generic, 0, out var pointer) || pointer == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var credential = Marshal.PtrToStructure<Credential>(pointer);
            var blob = new byte[credential.CredentialBlobSize];
            if (blob.Length > 0)
            {
                Marshal.Copy(credential.CredentialBlob, blob, 0, blob.Length);
            }

            return new Entry(credential.TargetName ?? target, credential.UserName ?? "", blob);
        }
        catch
        {
            return null;
        }
        finally
        {
            CredFree(pointer);
        }
    }

    /// <summary>写入（覆盖）一条 Generic 凭据。必须先把占用它的应用关掉，否则会被它自己改写。</summary>
    public static void Write(string target, string user, byte[] blob, string? comment = null)
    {
        var handle = GCHandle.Alloc(blob, GCHandleType.Pinned);
        try
        {
            var credential = new Credential
            {
                Type = Generic,
                TargetName = target,
                Comment = comment,
                CredentialBlobSize = (uint)blob.Length,
                CredentialBlob = handle.AddrOfPinnedObject(),
                Persist = PersistLocalMachine,
                UserName = string.IsNullOrEmpty(user) ? null : user,
            };

            if (!CredWrite(ref credential, 0))
            {
                var error = new Win32Exception(Marshal.GetLastWin32Error());
                throw new InvalidOperationException("写入 Windows 凭据失败：" + error.Message);
            }
        }
        finally
        {
            handle.Free();
        }
    }
}
