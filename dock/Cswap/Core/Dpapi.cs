// dpapi.py: at-rest sealing for dormant credential files. On Windows the payload is encrypted with DPAPI
// (current user) and stored as "dpapi1:<base64>"; elsewhere plain base64. Unseal reads both.
using System.Runtime.InteropServices;
using System.Text;

namespace Cswap;

internal static class Dpapi
{
    public const string Prefix = "dpapi1:";
    // Binds blobs to this tool; the same bytes as the Python engine's.
    private static readonly byte[] Entropy = "claude-swap/credential-backup/v1"u8.ToArray();
    private const int UiForbidden = 0x1;

    public static string Seal(string text)
    {
        var raw = new UTF8Encoding(false, true).GetBytes(text);
        return Sys.IsWindows ? Prefix + Convert.ToBase64String(Sys.World.Crypt(raw, true)) : Convert.ToBase64String(raw);
    }

    /// <summary>Inverse of Seal; ValueError or IOException on corrupt or foreign data.</summary>
    public static string Unseal(string encoded)
    {
        encoded = encoded.Trim();
        if (encoded.StartsWith(Prefix, StringComparison.Ordinal))
        {
            if (!Sys.IsWindows) throw new ValueError("DPAPI-sealed credential can only be opened on Windows");
            return Utf8(Sys.World.Crypt(Base64(encoded[Prefix.Length..]), false));
        }
        return Utf8(Base64(encoded));
    }

    private static string Utf8(byte[] bytes)
    {
        try { return new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException) { throw new ValueError("'utf-8' codec can't decode the sealed text"); }
    }

    /// <summary>base64.b64decode(validate=True): no whitespace, no stray characters.</summary>
    public static byte[] Base64(string text)
    {
        if (text.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '+' or '/' or '=')))
            throw new ValueError("Only base64 data is allowed");
        try { return Convert.FromBase64String(text); }
        catch (FormatException) { throw new ValueError("Incorrect padding"); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob
    {
        public int Length;
        public IntPtr Data;
    }

    public static byte[] Crypt(byte[] data, bool protect)
    {
        if (!OperatingSystem.IsWindows()) throw new IOException("DPAPI is only available on Windows");
        var input = GCHandle.Alloc(data, GCHandleType.Pinned);
        var salt = GCHandle.Alloc(Entropy, GCHandleType.Pinned);
        try
        {
            var dataIn = new Blob { Length = data.Length, Data = input.AddrOfPinnedObject() };
            var entropy = new Blob { Length = Entropy.Length, Data = salt.AddrOfPinnedObject() };
            var ok = protect
                ? CryptProtectData(ref dataIn, IntPtr.Zero, ref entropy, IntPtr.Zero, IntPtr.Zero, UiForbidden, out var output)
                : CryptUnprotectData(ref dataIn, IntPtr.Zero, ref entropy, IntPtr.Zero, IntPtr.Zero, UiForbidden, out output);
            if (!ok) throw new IOException($"DPAPI call failed ({Marshal.GetLastPInvokeError()})");
            try
            {
                var result = new byte[output.Length];
                Marshal.Copy(output.Data, result, 0, output.Length);
                return result;
            }
            finally { LocalFree(output.Data); }
        }
        finally
        {
            input.Free();
            salt.Free();
        }
    }

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptProtectData(ref Blob dataIn, IntPtr description, ref Blob entropy, IntPtr reserved,
        IntPtr prompt, int flags, out Blob dataOut);
    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptUnprotectData(ref Blob dataIn, IntPtr description, ref Blob entropy, IntPtr reserved,
        IntPtr prompt, int flags, out Blob dataOut);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);
}
