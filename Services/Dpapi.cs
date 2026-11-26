using System.ComponentModel;
using System.Runtime.InteropServices;

namespace CursorAccountSwitcher.Services;

/// <summary>
/// DPAPI（CurrentUser）。Chromium 系的 Local State 用它包住真正的加密密钥，
/// 这里只提供 Protect / Unprotect 两个方向，不碰任何其它数据。
/// </summary>
public static class Dpapi
{
    private const int UiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CryptProtectData(ref DataBlob input, string? description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    public static byte[] Protect(byte[] data) => Run(data, protect: true);

    public static byte[] Unprotect(byte[] data) => Run(data, protect: false);

    private static byte[] Run(byte[] data, bool protect)
    {
        var input = new DataBlob
        {
            Size = data.Length,
            Data = Marshal.AllocHGlobal(Math.Max(1, data.Length)),
        };

        try
        {
            if (data.Length > 0)
            {
                Marshal.Copy(data, 0, input.Data, data.Length);
            }

            DataBlob output;
            var ok = protect
                ? CryptProtectData(ref input, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UiForbidden, out output)
                : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UiForbidden, out output);

            if (!ok)
            {
                var error = new Win32Exception(Marshal.GetLastWin32Error());
                throw new InvalidOperationException("DPAPI 调用失败：" + error.Message);
            }

            try
            {
                var result = new byte[output.Size];
                if (result.Length > 0)
                {
                    Marshal.Copy(output.Data, result, 0, result.Length);
                }

                return result;
            }
            finally
            {
                LocalFree(output.Data);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(input.Data);
        }
    }
}
