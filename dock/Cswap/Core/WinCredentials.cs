// The Windows Credential Manager seam (antigravity.py's _wincred_read/_wincred_write): agy keeps its live
// login there, so a test must never reach the real one.
using System.Runtime.InteropServices;

namespace Cswap;

internal interface IWinCredentials
{
    /// <summary>The blob of a generic credential; null when there is none; IOException on any other failure.</summary>
    byte[]? Read(string target);
    /// <summary>CRED_PERSIST_LOCAL_MACHINE, generic; IOException on failure.</summary>
    void Write(string target, string userName, byte[] blob);
}

/// <summary>The message carries only the Windows error number.</summary>
internal sealed class WinCredentialError(int error) : IOException($"error {error}")
{
    public int Error { get; } = error;
}

internal sealed class NativeWinCredentials : IWinCredentials
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Credential
    {
        public int Flags, Type;
        public IntPtr TargetName, Comment;
        public long LastWritten;
        public int CredentialBlobSize;
        public IntPtr CredentialBlob;
        public int Persist, AttributeCount;
        public IntPtr Attributes, TargetAlias, UserName;
    }

    public byte[]? Read(string target)
    {
        if (!OperatingSystem.IsWindows()) throw new IOException("The Credential Manager is only available on Windows");
        if (!CredReadW(target, 1, 0, out var pointer))
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == 1168) return null; // ERROR_NOT_FOUND
            throw new WinCredentialError(error);
        }
        try
        {
            var credential = Marshal.PtrToStructure<Credential>(pointer);
            var blob = new byte[credential.CredentialBlobSize];
            if (blob.Length > 0) Marshal.Copy(credential.CredentialBlob, blob, 0, blob.Length);
            return blob;
        }
        finally { CredFree(pointer); }
    }

    public void Write(string target, string userName, byte[] blob)
    {
        if (!OperatingSystem.IsWindows()) throw new IOException("The Credential Manager is only available on Windows");
        var name = Marshal.StringToHGlobalUni(target);
        var user = Marshal.StringToHGlobalUni(userName);
        var data = Marshal.AllocHGlobal(Math.Max(1, blob.Length));
        try
        {
            Marshal.Copy(blob, 0, data, blob.Length);
            var credential = new Credential
            {
                Type = 1, TargetName = name, CredentialBlobSize = blob.Length, CredentialBlob = data, Persist = 2, UserName = user,
            };
            if (!CredWriteW(ref credential, 0)) throw new WinCredentialError(Marshal.GetLastPInvokeError());
        }
        finally
        {
            Marshal.FreeHGlobal(name);
            Marshal.FreeHGlobal(user);
            Marshal.FreeHGlobal(data);
        }
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredReadW(string target, int type, int flags, out IntPtr credential);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool CredWriteW(ref Credential credential, int flags);
    [DllImport("advapi32.dll")] private static extern void CredFree(IntPtr buffer);
}
