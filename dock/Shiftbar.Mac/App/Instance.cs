namespace Shiftbar.Mac;

/// One menu bar item for one data folder. The first holds a file while it runs; a second one tells it to show itself and goes.
internal static class Instance
{
    /// Null: another one runs.
    public static FileStream? Take(string data)
    {
        Directory.CreateDirectory(data);
        try { return new FileStream(Path.Combine(data, "app.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException e) when ((e.HResult & 0xFFFF) is 32 or 35 or 11) { return null; } // held, as Windows, macOS and Linux say it; a full or shut disk is told
    }

    /// What one copy says to the other, by its data folder, so that a copy that runs beside the person's own is never reached.
    public static string Name(string what, string data) =>
        $"com.shiftbar.app.{what}.{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(data))))[..8]}";
}
