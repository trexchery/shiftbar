using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Xunit;

namespace Shiftbar.Tests;

/// The word a new version gives the old one that put it in place. Without it, or by another name, every Shiftbar already out there
/// takes the update back again: no one could ever be updated to it.
public sealed class UpdateWordTests
{
    [Fact]
    public void The_word_goes_by_the_name_that_older_versions_listen_to()
    {
        var name = @"Local\Shiftbar-test-" + Guid.NewGuid().ToString("N");
        using var up = new EventWaitHandle(false, EventResetMode.ManualReset, name + "-up");
        Handover.Up(name, Path.Combine(Path.GetTempPath(), name.Split('\\')[1]));
        Assert.True(up.WaitOne(0));
    }

    /// Read from the compiled program: Main makes a function that gives the word, and hands it to the tray to be run once that is up.
    /// That the word really comes is tried with the built app (install-check.ps1).
    [Fact]
    public void The_trays_start_gives_the_word()
    {
        using var pe = new PEReader(File.OpenRead(typeof(Handover).Assembly.Location));
        var md = pe.GetMetadataReader();
        var program = md.TypeDefinitions.Select(md.GetTypeDefinition).Single(t => md.GetString(t.Name) == "Program" && md.GetString(t.Namespace) == "Shiftbar");
        HashSet<string> Calls(TypeDefinition type, Func<string, bool> of) => [.. type.GetMethods().Select(md.GetMethodDefinition)
            .Where(m => of(md.GetString(m.Name)) && m.RelativeVirtualAddress != 0).SelectMany(m => Called(md, pe.GetMethodBody(m.RelativeVirtualAddress).GetILReader()))];
        var main = Calls(program, n => n == "Main");
        Assert.Contains("TrayApp.OnceUp", main);
        Assert.Contains("Handover.Undone", main);
        var inside = program.GetNestedTypes().SelectMany(t => Calls(md.GetTypeDefinition(t), n => n.Contains("<Main>"))).Concat(Calls(program, n => n.Contains("<Main>"))).ToHashSet();
        Assert.Contains("Handover.Up", inside);
    }

    static readonly Dictionary<int, OpCode> Codes = typeof(OpCodes).GetFields().Select(f => (OpCode)f.GetValue(null)!).ToDictionary(o => (int)(ushort)o.Value);

    /// The methods of this program that a method calls.
    static IEnumerable<string> Called(MetadataReader md, BlobReader il)
    {
        var found = new List<string>();
        while (il.RemainingBytes > 0)
        {
            int code = il.ReadByte();
            if (code == 0xFE) code = 0xFE00 | il.ReadByte();
            switch (Codes[code].OperandType)
            {
                case OperandType.InlineNone: break;
                case OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar: il.ReadByte(); break;
                case OperandType.InlineVar: il.ReadInt16(); break;
                case OperandType.InlineI8 or OperandType.InlineR: il.ReadInt64(); break;
                case OperandType.InlineSwitch: for (var n = il.ReadInt32(); n > 0; n--) il.ReadInt32(); break;
                case OperandType.InlineMethod:
                    var token = MetadataTokens.EntityHandle(il.ReadInt32());
                    if (token.Kind != HandleKind.MethodDefinition) break;
                    var m = md.GetMethodDefinition((MethodDefinitionHandle)token);
                    found.Add($"{md.GetString(md.GetTypeDefinition(m.GetDeclaringType()).Name)}.{md.GetString(m.Name)}");
                    break;
                default: il.ReadInt32(); break;
            }
        }
        return found;
    }
}
