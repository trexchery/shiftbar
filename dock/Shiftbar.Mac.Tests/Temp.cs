namespace Shiftbar.Mac.Tests;

/// A folder of the test's own, gone afterwards.
sealed class Temp : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("shiftbar-mac-test-").FullName;
    public string this[params string[] parts] => System.IO.Path.Combine([Path, .. parts]);
    public string Put(string name, string text)
    {
        var file = System.IO.Path.Combine(Path, name);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
        return file;
    }
    public void Dispose()
    {
        try { Directory.Delete(Path, true); }
        catch (IOException) { }
    }
}
