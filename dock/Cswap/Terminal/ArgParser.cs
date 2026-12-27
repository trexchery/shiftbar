// Python's argparse, as far as the engine uses it: same parsing rules, same help, usage and error texts
// (CPython 3.14 without colour). Help goes to stdout and ends with SystemExit(0); an error prints usage and
// "prog: error: ..." to stderr and throws SystemExit(2).
//
//   var p = new ArgParser("cswap handoff");
//   p.AddOption("--from", dest: "source", choices: Handoff.Sources, required: true);
//   p.AddFlag("--json");
//   var args = p.Parse(argv);            args.Str("source"), args.Bool("json")
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Cswap;

/// <summary>argparse.ArgumentTypeError: thrown by a custom type, its text becomes the error message.</summary>
internal sealed class ArgTypeError(string message) : Exception(message);

internal sealed record ArgType(string Name, Func<string, object> Convert)
{
    public static readonly ArgType Str = new("str", s => s);
    public static readonly ArgType Int = new("int", s => PyCompat.TryInt(s, out var v) ? v : throw new ValueError("int"));
    public static readonly ArgType Float = new("float", s => PyCompat.TryFloat(s, out var v) ? v : throw new ValueError("float"));
}

internal sealed class ArgAction
{
    public enum Kinds { Store, Flag, BoolOptional, Help, Version, Parsers }

    public required Kinds Kind { get; init; }
    public string[] Options { get; init; } = [];
    public string? Dest { get; init; }
    /// <summary>null (one value), "?", "*", "+", "..." (REMAINDER), "A..." (subparsers), or a count.</summary>
    public string? Nargs { get; init; }
    public object? Default { get; init; }
    public ArgType Type { get; init; } = ArgType.Str;
    public string[]? Choices { get; init; }
    public string[]? Metavar { get; init; }
    public string? Help { get; init; }
    public bool Required { get; init; }
    public string? VersionText { get; init; }
    public ArgSubparsers? Subparsers { get; init; }

    public bool TakesNothing => Kind is Kinds.Flag or Kinds.BoolOptional or Kinds.Help or Kinds.Version;
    public bool Positional => Options.Length == 0;
}

/// <summary>A parsed command line (argparse.Namespace).</summary>
internal sealed class Args
{
    public Dictionary<string, object?> Values { get; } = new();
    /// <summary>The parser of the deepest subcommand used (for Error), else the parser itself.</summary>
    public ArgParser Parser { get; set; } = null!;
    public object? this[string name] => Values.GetValueOrDefault(name);
    public bool Bool(string name) => this[name] is true;
    public bool? OptBool(string name) => this[name] as bool?;
    public string? Str(string name) => this[name] as string;
    public long? Int(string name) => this[name] as long?;
    public double? Float(string name) => this[name] as double?;
    public List<string> List(string name) => this[name] is List<object?> l ? [.. l.Select(v => v?.ToString() ?? "")] : [];
}

internal sealed class ArgSubparsers(ArgParser owner, string prog, string dest)
{
    public string Dest { get; } = dest;
    internal List<(string Name, ArgParser Parser)> Map { get; } = [];
    internal List<(string Name, string[] Aliases, string? Help)> Shown { get; } = [];

    public ArgParser Add(string name, string? help = null, string? description = null, string[]? aliases = null,
        bool addHelp = true)
    {
        var parser = new ArgParser($"{prog} {name}", description: description, addHelp: addHelp) { Root = owner.Root };
        Map.Add((name, parser));
        foreach (var alias in aliases ?? []) Map.Add((alias, parser));
        if (help is not null) Shown.Add((name, aliases ?? [], help));
        return parser;
    }
}

internal sealed class ArgParser
{
    /// <summary>help=argparse.SUPPRESS</summary>
    public const string Suppress = "==SUPPRESS==";
    private const string Remainder = "...", Parsers = "A...";

    public string Prog { get; }
    private readonly string? _usage, _description, _epilog;
    private readonly bool _raw;
    private readonly List<ArgAction> _actions = [];
    private readonly Dictionary<string, ArgAction> _options = new(StringComparer.Ordinal);
    private readonly List<string> _optionOrder = [];
    private readonly Dictionary<string, object?> _defaults = new();
    internal ArgParser Root { get; set; }

    public ArgParser(string prog, string? usage = null, string? description = null, string? epilog = null,
        bool addHelp = true, bool rawDescription = false)
    {
        Prog = prog;
        _usage = usage;
        _description = description;
        _epilog = epilog;
        _raw = rawDescription;
        Root = this;
        if (addHelp)
            Add(new ArgAction { Kind = ArgAction.Kinds.Help, Options = ["-h", "--help"], Help = "show this help message and exit" });
    }

    // ---- building ---------------------------------------------------------------------------

    private ArgAction Add(ArgAction action)
    {
        _actions.Add(action);
        foreach (var option in action.Options)
        {
            _options[option] = action;
            _optionOrder.Add(option);
        }
        return action;
    }

    private static string DestOf(string[] options)
    {
        var first = options.FirstOrDefault(o => o.StartsWith("--", StringComparison.Ordinal)) ?? options[0];
        return first.TrimStart('-').Replace('-', '_');
    }

    /// <summary>action="store_true". names: "--json", or "-x|--long".</summary>
    public ArgAction AddFlag(string names, string? help = null, string? dest = null)
    {
        var options = names.Split('|');
        return Add(new ArgAction { Kind = ArgAction.Kinds.Flag, Options = options, Dest = dest ?? DestOf(options), Default = false, Help = help });
    }

    public ArgAction AddOption(string names, string? help = null, string? metavar = null, ArgType? type = null,
        string[]? choices = null, string? dest = null, bool required = false, object? fallback = null, string? nargs = null)
    {
        var options = names.Split('|');
        return Add(new ArgAction
        {
            Kind = ArgAction.Kinds.Store, Options = options, Dest = dest ?? DestOf(options), Help = help,
            Metavar = metavar is null ? null : [metavar], Type = type ?? ArgType.Str, Choices = choices,
            Required = required, Default = fallback, Nargs = nargs,
        });
    }

    /// <summary>action=argparse.BooleanOptionalAction: --x and --no-x.</summary>
    public ArgAction AddBoolOptional(string name, bool? fallback = null, string? help = null, string? dest = null) =>
        Add(new ArgAction
        {
            Kind = ArgAction.Kinds.BoolOptional, Options = [name, "--no-" + name[2..]], Dest = dest ?? DestOf([name]),
            Default = fallback, Help = help,
        });

    /// <summary>
    /// A positional; nargs as in argparse ("?", "*", "+", "...", "2"). metavar is shown as written;
    /// metavars names each value of a counted positional.
    /// </summary>
    public ArgAction AddPositional(string dest, string? help = null, string? metavar = null, string? nargs = null,
        ArgType? type = null, string[]? choices = null, object? fallback = null, string[]? metavars = null) =>
        Add(new ArgAction
        {
            Kind = ArgAction.Kinds.Store, Dest = dest, Help = help, Metavar = metavars ?? (metavar is null ? null : [metavar]), Nargs = nargs,
            Type = type ?? ArgType.Str, Choices = choices, Default = fallback,
            Required = nargs is not ("?" or "*" or Remainder),
        });

    public void AddVersion(string version) =>
        Add(new ArgAction { Kind = ArgAction.Kinds.Version, Options = ["--version"], VersionText = version, Help = "show program's version number and exit" });

    public ArgSubparsers AddSubparsers(string dest, string? metavar = null, bool required = false, string? help = null)
    {
        var prefix = Prog;
        var positionals = _actions.Where(a => a.Positional).ToList();
        if (positionals.Count > 0) prefix += " " + string.Join(" ", positionals.Select(UsagePart));
        var subparsers = new ArgSubparsers(this, prefix, dest);
        Add(new ArgAction
        {
            Kind = ArgAction.Kinds.Parsers, Dest = dest, Nargs = Parsers, Metavar = metavar is null ? null : [metavar],
            Required = required, Help = help, Subparsers = subparsers,
        });
        return subparsers;
    }

    public void SetDefault(string name, object? value) => _defaults[name] = value;

    // ---- parsing ----------------------------------------------------------------------------

    public Args Parse(IReadOnlyList<string> argv)
    {
        var (args, extras) = ParseKnown(argv);
        if (extras.Count > 0) Error("unrecognized arguments: " + string.Join(" ", extras));
        return args;
    }

    public (Args Args, List<string> Extras) ParseKnown(IReadOnlyList<string> argv)
    {
        var args = new Args { Parser = this };
        foreach (var action in _actions)
            if (action.Dest is not null) args.Values.TryAdd(action.Dest, action.Default);
        foreach (var (k, v) in _defaults) args.Values.TryAdd(k, v);
        var extras = new List<string>();
        try { Consume([.. argv], args, extras); }
        catch (ArgError e) { Error(e.Message); }
        return (args, extras);
    }

    public void Error(string message)
    {
        Sys.Err.Write(FormatUsage());
        Sys.Err.Write($"{Prog}: error: {message}\n");
        throw new SystemExit(2);
    }

    private sealed class ArgError(ArgAction? action, string message)
        : Exception(action is null ? message : $"argument {ActionName(action)}: {message}");

    private static string ActionName(ArgAction a) =>
        a.Options.Length > 0 ? string.Join("/", a.Options)
        : a.Metavar is { } m ? string.Join(", ", m)
        : a.Dest ?? "";

    private sealed record Match(ArgAction? Action, string Option, string? Separator, string? Explicit);

    private List<Match>? ParseOptional(string arg)
    {
        if (arg.Length == 0 || arg[0] != '-') return null;
        if (_options.TryGetValue(arg, out var action)) return [new Match(action, arg, null, null)];
        if (arg.Length == 1) return null;
        var eq = arg.IndexOf('=');
        if (eq >= 0 && _options.TryGetValue(arg[..eq], out action)) return [new Match(action, arg[..eq], "=", arg[(eq + 1)..])];
        var found = OptionTuples(arg);
        if (found.Count > 0) return found;
        if (Regex.IsMatch(arg, @"^-\.?[0-9]")) return null;
        if (arg.Contains(' ')) return null;
        return [new Match(null, arg, null, null)];
    }

    private List<Match> OptionTuples(string arg)
    {
        var result = new List<Match>();
        var eq = arg.IndexOf('=');
        var prefix = eq < 0 ? arg : arg[..eq];
        var sep = eq < 0 ? null : "=";
        var given = eq < 0 ? null : arg[(eq + 1)..];
        if (arg[1] == '-')
        {
            foreach (var option in _optionOrder)
                if (option.StartsWith(prefix, StringComparison.Ordinal)) result.Add(new Match(_options[option], option, sep, given));
        }
        else
        {
            var head = arg[..2];
            foreach (var option in _optionOrder)
                if (option == head) result.Add(new Match(_options[option], option, "", arg[2..]));
                else if (option.StartsWith(prefix, StringComparison.Ordinal)) result.Add(new Match(_options[option], option, sep, given));
        }
        return result;
    }

    private static string Pattern(ArgAction a)
    {
        var option = !a.Positional;
        if (a.TakesNothing) return "()";
        return a.Nargs switch
        {
            null => option ? "([A])" : "(-*A-*)",
            "?" => option ? "(A?)" : "(-*A?-*)",
            "*" => option ? "(A*)" : "(-*[A-]*)",
            "+" => option ? "(A+)" : "(-*A[A-]*)",
            Remainder => option ? "([AO]*)" : "(.*)",
            Parsers => option ? "(A[AO]*)" : "(-*A[-AO]*)",
            var n => option ? $"([AO]{{{n}}})" : $"((?:-*A){{{n}}}-*)",
        };
    }

    private void Consume(List<string> argv, Args args, List<string> extras)
    {
        var options = new Dictionary<int, List<Match>>();
        var marks = new StringBuilder();
        for (var i = 0; i < argv.Count; i++)
        {
            if (argv[i] == "--")
            {
                marks.Append('-').Append('A', argv.Count - i - 1);
                break;
            }
            var found = ParseOptional(argv[i]);
            if (found is null) marks.Append('A');
            else
            {
                options[i] = found;
                marks.Append('O');
            }
        }
        var pattern = marks.ToString();
        var seen = new HashSet<ArgAction>();
        var positionals = _actions.Where(a => a.Positional).ToList();

        void Take(ArgAction action, List<string> strings, string? option)
        {
            seen.Add(action);
            Apply(action, strings, option, args, extras);
        }

        int MatchArgument(ArgAction action, string tail)
        {
            var m = Regex.Match(tail, "^" + Pattern(action));
            if (m.Success) return m.Groups[1].Length;
            throw new ArgError(action, action.Nargs switch
            {
                null => "expected one argument",
                "?" => "expected at most one argument",
                "+" => "expected at least one argument",
                var n => $"expected {n} argument" + (n == "1" ? "" : "s"),
            });
        }

        int ConsumeOptional(int start)
        {
            var found = options[start];
            if (found.Count > 1)
                throw new ArgError(null, $"ambiguous option: {argv[start]} could match {string.Join(", ", found.Select(f => f.Option))}");
            var (action, option, sep, given) = found[0];
            var actions = new List<(ArgAction Action, List<string> Args, string Option)>();
            int stop;
            while (true)
            {
                if (action is null)
                {
                    extras.Add(argv[start]);
                    return start + 1;
                }
                if (given is not null)
                {
                    var count = action.TakesNothing ? 0 : MatchArgument(action, "A");
                    if (count == 0 && option[1] != '-' && given != "")
                    {
                        if (!string.IsNullOrEmpty(sep) || given[0] == '-')
                            throw new ArgError(action, $"ignored explicit argument {PyCompat.Repr(given)}");
                        actions.Add((action, [], option));
                        option = option[..1] + given[0];
                        if (_options.TryGetValue(option, out var next))
                        {
                            action = next;
                            given = given[1..];
                            if (given.Length == 0) { sep = null; given = null; }
                            else if (given[0] == '=') { sep = "="; given = given[1..]; }
                            else sep = "";
                        }
                        else
                        {
                            extras.Add("-" + given);
                            stop = start + 1;
                            break;
                        }
                    }
                    else if (count == 1)
                    {
                        stop = start + 1;
                        actions.Add((action, [given], option));
                        break;
                    }
                    else throw new ArgError(action, $"ignored explicit argument {PyCompat.Repr(given)}");
                }
                else
                {
                    var from = start + 1;
                    var count = action.TakesNothing ? 0 : MatchArgument(action, pattern[from..]);
                    stop = from + count;
                    actions.Add((action, argv.GetRange(from, count), option));
                    break;
                }
            }
            foreach (var (a, strings, name) in actions) Take(a, strings, name);
            return stop;
        }

        int ConsumePositionals(int start)
        {
            var tail = pattern[start..];
            var counts = new List<int>();
            for (var i = positionals.Count; i > 0; i--)
            {
                var m = Regex.Match(tail, "^" + string.Concat(positionals.Take(i).Select(Pattern)));
                if (!m.Success) continue;
                for (var g = 1; g < m.Groups.Count; g++) counts.Add(m.Groups[g].Length);
                if (m.Length < tail.Length && tail[m.Length] == 'O')
                    while (counts.Count > 0 && counts[^1] == 0) counts.RemoveAt(counts.Count - 1);
                break;
            }
            for (var i = 0; i < counts.Count; i++)
            {
                var action = positionals[i];
                var count = counts[i];
                var strings = argv.GetRange(start, count);
                if (action.Nargs == Parsers)
                {
                    if (pattern[start] == '-') strings.Remove("--");
                }
                else if (action.Nargs != Remainder)
                {
                    var dash = pattern.IndexOf('-', start, count);
                    if (dash >= 0) strings.Remove("--");
                }
                start += count;
                Take(action, strings, null);
            }
            positionals.RemoveRange(0, counts.Count);
            return start;
        }

        var index = 0;
        var last = options.Count > 0 ? options.Keys.Max() : -1;
        while (index <= last)
        {
            var next = index;
            while (next <= last && !options.ContainsKey(next)) next++;
            if (index != next)
            {
                var end = ConsumePositionals(index);
                if (end > index)
                {
                    index = end;
                    continue;
                }
            }
            if (!options.ContainsKey(index))
            {
                extras.AddRange(argv.GetRange(index, next - index));
                index = next;
            }
            index = ConsumeOptional(index);
        }
        var stopAt = ConsumePositionals(index);
        extras.AddRange(argv.Skip(stopAt));

        var missing = new List<string>();
        foreach (var action in _actions)
        {
            if (seen.Contains(action)) continue;
            if (action.Required) missing.Add(ActionName(action));
            else if (action.Dest is not null && action.Default is string text && ReferenceEquals(args[action.Dest], action.Default))
                args.Values[action.Dest] = Value(action, text);
        }
        if (missing.Count > 0) throw new ArgError(null, "the following arguments are required: " + string.Join(", ", missing));
    }

    private object Value(ArgAction action, string text)
    {
        try { return action.Type.Convert(text); }
        catch (ArgTypeError e) { throw new ArgError(action, e.Message); }
        catch (ValueError) { throw new ArgError(action, $"invalid {action.Type.Name} value: {PyCompat.Repr(text)}"); }
    }

    private static void Check(ArgAction action, object? value, IEnumerable<string> choices)
    {
        var text = value?.ToString() ?? "None";
        if (!choices.Contains(text))
            throw new ArgError(action, $"invalid choice: {PyCompat.Repr(text)} (choose from {string.Join(", ", choices.Select(PyCompat.Repr))})");
    }

    private void Apply(ArgAction action, List<string> strings, string? option, Args args, List<string> extras)
    {
        switch (action.Kind)
        {
            case ArgAction.Kinds.Help:
                Sys.Out.Write(FormatHelp());
                throw new SystemExit(0);
            case ArgAction.Kinds.Version:
                Sys.Out.Write(Fill(action.VersionText!, Math.Max(Width(), 11), "") + "\n");
                throw new SystemExit(0);
            case ArgAction.Kinds.Flag:
                args.Values[action.Dest!] = true;
                return;
            case ArgAction.Kinds.BoolOptional:
                args.Values[action.Dest!] = !option!.StartsWith("--no-", StringComparison.Ordinal);
                return;
            case ArgAction.Kinds.Parsers:
            {
                var subparsers = action.Subparsers!;
                var name = strings[0];
                Check(action, name, subparsers.Map.Select(m => m.Name));
                args.Values[subparsers.Dest] = name;
                var parser = subparsers.Map.First(m => m.Name == name).Parser;
                var (sub, more) = parser.ParseKnown(strings.GetRange(1, strings.Count - 1));
                foreach (var (k, v) in sub.Values) args.Values[k] = v;
                args.Parser = sub.Parser;
                extras.AddRange(more);
                return;
            }
        }
        object? result;
        if (strings.Count == 0 && action.Nargs == "?")
            result = action.Positional && action.Default is string fallback ? Value(action, fallback) : action.Positional ? action.Default : null;
        else if (strings.Count == 0 && action.Nargs == "*" && action.Positional)
            result = action.Default ?? new List<object?>();
        else if (strings.Count == 1 && action.Nargs is null or "?")
        {
            result = Value(action, strings[0]);
            if (action.Choices is not null) Check(action, result, action.Choices);
        }
        else
        {
            var list = strings.Select(s => (object?)Value(action, s)).ToList();
            if (action.Choices is not null && action.Nargs != Remainder)
                foreach (var v in list) Check(action, v, action.Choices);
            result = list;
        }
        args.Values[action.Dest!] = result;
    }

    // ---- help -------------------------------------------------------------------------------

    private static int Width()
    {
        if (Sys.Env("COLUMNS") is { } text && PyCompat.TryInt(text, out var n) && n > 0) return (int)Math.Min(n, 100000) - 2;
        if (Sys.StdoutTty && Sys.World.TerminalColumns() is var columns and > 0) return columns - 2;
        return 78;
    }

    private static string[] MetavarOf(ArgAction a, string fallback, int count)
    {
        var one = a.Metavar is { Length: 1 } m ? m[0]
            : a.Choices is not null ? "{" + string.Join(",", a.Choices) + "}"
            : a.Kind == ArgAction.Kinds.Parsers && a.Metavar is null ? "{" + string.Join(",", a.Subparsers!.Map.Select(x => x.Name)) + "}"
            : fallback;
        return a.Metavar is { Length: > 1 } many ? many : [.. Enumerable.Repeat(one, count)];
    }

    private static string FormatArgs(ArgAction a, string fallback)
    {
        switch (a.Nargs)
        {
            case null: return MetavarOf(a, fallback, 1)[0];
            case "?": return $"[{MetavarOf(a, fallback, 1)[0]}]";
            case "*":
            {
                var m = MetavarOf(a, fallback, 1);
                return m.Length == 2 ? $"[{m[0]} [{m[1]} ...]]" : $"[{m[0]} ...]";
            }
            case "+":
            {
                var m = MetavarOf(a, fallback, 2);
                return $"{m[0]} [{m[1]} ...]";
            }
            case Remainder: return "...";
            case Parsers: return MetavarOf(a, fallback, 1)[0] + " ...";
            default: return string.Join(" ", MetavarOf(a, fallback, int.Parse(a.Nargs, CultureInfo.InvariantCulture)));
        }
    }

    private static string UsagePart(ArgAction a)
    {
        if (a.Positional) return FormatArgs(a, a.Dest!);
        var part = a.Kind == ArgAction.Kinds.BoolOptional ? string.Join(" | ", a.Options)
            : a.TakesNothing ? a.Options[0]
            : $"{a.Options[0]} {FormatArgs(a, a.Dest!.ToUpperInvariant())}";
        return a.Required ? part : $"[{part}]";
    }

    private static string Invocation(ArgAction a)
    {
        if (a.Positional) return string.Join(" ", MetavarOf(a, a.Dest!, 1));
        var names = string.Join(", ", a.Options);
        return a.TakesNothing ? names : $"{names} {FormatArgs(a, a.Dest!.ToUpperInvariant())}";
    }

    public string FormatUsage() => "usage: " + UsageText();

    /// <summary>The usage lines without the "usage: " prefix, ending in one newline.</summary>
    private string UsageText()
    {
        const int prefix = 7; // "usage: "
        if (_usage is not null) return _usage.Replace("%(prog)s", Prog) + "\n";
        var shown = _actions.Where(a => a.Help != Suppress).ToList();
        if (shown.Count == 0) return Prog + "\n";
        var optional = shown.Where(a => !a.Positional).Select(UsagePart).ToList();
        var positional = shown.Where(a => a.Positional).Select(UsagePart).ToList();
        var usage = string.Join(" ", new[] { Prog }.Concat(optional).Concat(positional));
        var width = Width();
        if (prefix + usage.Length <= width) return usage + "\n";

        List<string> Lines(IEnumerable<string> parts, string indent, bool first)
        {
            var lines = new List<string>();
            var line = new List<string>();
            var length = first ? prefix - 1 : indent.Length - 1;
            foreach (var part in parts)
            {
                if (length + 1 + part.Length > width && line.Count > 0)
                {
                    lines.Add(indent + string.Join(" ", line));
                    line.Clear();
                    length = indent.Length - 1;
                }
                line.Add(part);
                length += part.Length + 1;
            }
            if (line.Count > 0) lines.Add(indent + string.Join(" ", line));
            if (first && lines.Count > 0) lines[0] = lines[0][indent.Length..];
            return lines;
        }

        List<string> all;
        if (prefix + Prog.Length <= 0.75 * width)
        {
            var indent = new string(' ', prefix + Prog.Length + 1);
            if (optional.Count > 0)
            {
                all = Lines(new[] { Prog }.Concat(optional), indent, true);
                all.AddRange(Lines(positional, indent, false));
            }
            else all = positional.Count > 0 ? Lines(new[] { Prog }.Concat(positional), indent, true) : [Prog];
        }
        else
        {
            var indent = new string(' ', prefix);
            all = Lines(optional.Concat(positional), indent, false);
            if (all.Count > 1)
            {
                all = Lines(optional, indent, false);
                all.AddRange(Lines(positional, indent, false));
            }
            all.Insert(0, Prog);
        }
        return string.Join("\n", all) + "\n";
    }

    public string FormatHelp()
    {
        var width = Width();
        var maxPosition = Math.Min(24, Math.Max(width - 20, 4));
        var positionals = _actions.Where(a => a.Positional && a.Help != Suppress).ToList();
        var optionals = _actions.Where(a => !a.Positional && a.Help != Suppress).ToList();
        var longest = 0;
        foreach (var a in positionals.Concat(optionals))
        {
            longest = Math.Max(longest, Invocation(a).Length + 2);
            if (a.Kind == ArgAction.Kinds.Parsers)
                foreach (var (name, aliases, _) in a.Subparsers!.Shown)
                    longest = Math.Max(longest, SubName(name, aliases).Length + 4);
        }
        var position = Math.Min(longest + 2, maxPosition);
        var sb = new StringBuilder("usage: ").Append(UsageText()).Append('\n');

        void Text(string? text)
        {
            if (string.IsNullOrEmpty(text)) return;
            var body = text.Replace("%(prog)s", Prog);
            sb.Append(_raw ? body : Fill(body, Math.Max(width, 11), "")).Append("\n\n");
        }

        void Entry(string header, string? help, int indent)
        {
            var room = position - indent - 2;
            var firstIndent = 0;
            var hasHelp = !string.IsNullOrEmpty(help);
            if (!hasHelp) sb.Append(' ', indent).Append(header).Append('\n');
            else if (header.Length <= room) sb.Append(' ', indent).Append(header.PadRight(room)).Append("  ");
            else
            {
                sb.Append(' ', indent).Append(header).Append('\n');
                firstIndent = position;
            }
            if (!hasHelp || help!.Trim().Length == 0) return;
            var lines = Wrap(Collapse(help), Math.Max(width - position, 11), "");
            for (var i = 0; i < lines.Count; i++) sb.Append(' ', i == 0 ? firstIndent : position).Append(lines[i]).Append('\n');
        }

        void Section(string heading, List<ArgAction> actions)
        {
            if (actions.Count == 0) return;
            sb.Append(heading).Append(":\n");
            foreach (var a in actions)
            {
                Entry(Invocation(a), a.Help?.Replace("%(prog)s", Prog), 2);
                if (a.Kind == ArgAction.Kinds.Parsers)
                    foreach (var (name, aliases, help) in a.Subparsers!.Shown)
                        Entry(SubName(name, aliases), help, 4);
            }
            sb.Append('\n');
        }

        Text(_description);
        Section("positional arguments", positionals);
        Section("options", optionals);
        Text(_epilog);
        var result = Regex.Replace(sb.ToString(), "\n\n\n+", "\n\n");
        return result.Trim('\n') + "\n";
    }

    private static string SubName(string name, string[] aliases) =>
        aliases.Length == 0 ? name : $"{name} ({string.Join(", ", aliases)})";

    // ---- textwrap ---------------------------------------------------------------------------

    private static string Collapse(string text) => Regex.Replace(text, @"[ \t\n\r\f\v]+", " ").Trim();

    private static string Fill(string text, int width, string indent) => string.Join("\n", Wrap(Collapse(text), width, indent));

    private static readonly Regex Chunks = new(
        "([\\t\\n\\x0b\\x0c\\r ]+|(?<=[\\w!\"'&.,?])-{2,}(?=\\w)|[^\\t\\n\\x0b\\x0c\\r ]+?(?:-(?:(?<=[^\\d\\W]{2}-)|(?<=[^\\d\\W]-[^\\d\\W]-))(?=[^\\d\\W]-?[^\\d\\W])|(?=[\\t\\n\\x0b\\x0c\\r ]|\\z)|(?<=[\\w!\"'&.,?])(?=-{2,}\\w)))");

    /// <summary>textwrap.wrap for text whose whitespace is already single spaces.</summary>
    internal static List<string> Wrap(string text, int width, string indent)
    {
        var chunks = Chunks.Split(text).Where(c => c.Length > 0).Reverse().ToList(); // a stack
        var lines = new List<string>();
        var room = width - indent.Length;
        while (chunks.Count > 0)
        {
            var line = new List<string>();
            var length = 0;
            if (lines.Count > 0 && chunks[^1].Trim().Length == 0) chunks.RemoveAt(chunks.Count - 1);
            while (chunks.Count > 0 && length + chunks[^1].Length <= room)
            {
                length += chunks[^1].Length;
                line.Add(chunks[^1]);
                chunks.RemoveAt(chunks.Count - 1);
            }
            if (chunks.Count > 0 && chunks[^1].Length > room)
            {
                var left = room < 1 ? 1 : room - length;
                var chunk = chunks[^1];
                var end = left;
                if (chunk.Length > left)
                {
                    var hyphen = left > 0 ? chunk.LastIndexOf('-', left - 1) : -1;
                    if (hyphen > 0 && chunk[..hyphen].Any(c => c != '-')) end = hyphen + 1;
                }
                end = Math.Clamp(end, 0, chunk.Length);
                line.Add(chunk[..end]);
                chunks[^1] = chunk[end..];
            }
            if (line.Count > 0 && line[^1].Trim().Length == 0) line.RemoveAt(line.Count - 1);
            if (line.Count > 0) lines.Add(indent + string.Concat(line));
        }
        return lines;
    }
}
