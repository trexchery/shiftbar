using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Xunit;

namespace Shiftbar.Tests;

/// What LeftOut.targets takes out of the shipped runtime: nothing that is shipped may use a type of it. Read from the
/// installed runtime, which is made of the same files.
public class LeftOutTests
{
    static string Here([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

    static Dictionary<string, string[]> LeftOut() => XDocument.Load(Path.Combine(Here(), "..", "Shiftbar", "LeftOut.targets"))
        .Descendants("LeftOut").Where(e => e.Attribute("Include") != null)
        .ToDictionary(e => e.Attribute("Include")!.Value, e => ((string?)e.Attribute("AllowedFrom"))?.Split(';') ?? [], StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void NothingShippedUsesWhatIsLeftOut()
    {
        var left = LeftOut();
        var readers = new List<PEReader>();
        var shipped = new Dictionary<string, MetadataReader>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var files = new[] { typeof(object), typeof(System.Windows.Window) }
                .SelectMany(t => Directory.GetFiles(Path.GetDirectoryName(t.Assembly.Location)!, "*.dll"))
                .Append(typeof(DockSettings).Assembly.Location);
            foreach (var file in files)
            {
                var pe = new PEReader(File.OpenRead(file));
                readers.Add(pe);
                if (pe.HasMetadata) shipped[Path.GetFileNameWithoutExtension(file)] = pe.GetMetadataReader();
            }
            Assert.Contains("shiftbar", shipped.Keys);
            // A name that is gone from the runtime is a mistake in the list (one file holds texts only, no metadata).
            Assert.Empty(left.Keys.Where(n => !files.Any(f => Path.GetFileNameWithoutExtension(f).Equals(n, StringComparison.OrdinalIgnoreCase))));

            var used = new HashSet<(string By, string Of)>();
            var wrong = new List<string>();
            foreach (var (name, md) in shipped)
            {
                if (left.ContainsKey(name)) continue;
                foreach (var handle in md.TypeReferences)
                {
                    var type = md.GetTypeReference(handle);
                    if (type.ResolutionScope.Kind != HandleKind.AssemblyReference) continue; // nested: its outer type is one too
                    var (ns, simple) = (md.GetString(type.Namespace), md.GetString(type.Name));
                    var of = md.GetString(md.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope).Name);
                    // Through the files that only pass a type on (System.Data.dll and the like).
                    for (var hops = 0; hops < 8 && shipped.TryGetValue(of, out var there) && ForwardedTo(there, ns, simple) is { } next; hops++) of = next;
                    if (!left.TryGetValue(of, out var allowed)) continue;
                    if (allowed.Contains(name, StringComparer.OrdinalIgnoreCase)) used.Add((name.ToLowerInvariant(), of.ToLowerInvariant()));
                    else wrong.Add($"{name} uses {ns}.{simple} of {of}");
                }
            }
            Assert.True(wrong.Count == 0, "Used, though left out of what is shipped:\n" + string.Join("\n", wrong));
            // An excuse nothing needs any more goes too.
            var stale = left.SelectMany(l => l.Value.Where(by => !used.Contains((by.ToLowerInvariant(), l.Key.ToLowerInvariant()))).Select(by => $"{l.Key}: {by}")).ToList();
            Assert.True(stale.Count == 0, "AllowedFrom names what uses nothing of it:\n" + string.Join("\n", stale));
        }
        finally { foreach (var pe in readers) pe.Dispose(); }
    }

    static string? ForwardedTo(MetadataReader md, string ns, string name)
    {
        foreach (var handle in md.ExportedTypes)
        {
            var t = md.GetExportedType(handle);
            if (t.Implementation.Kind == HandleKind.AssemblyReference && md.StringComparer.Equals(t.Name, name) && md.StringComparer.Equals(t.Namespace, ns))
                return md.GetString(md.GetAssemblyReference((AssemblyReferenceHandle)t.Implementation).Name);
        }
        return null;
    }
}
