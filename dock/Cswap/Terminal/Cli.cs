// cli.py: the `cswap` command line: dispatch, argument parsing, output and exit codes. Each command calls
// its module's entry point through CliRoutes, which a test replaces.
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Cswap;

/// <summary>What the command line calls on the switcher. ClaudeAccountSwitcher implements it.</summary>
internal interface ICliSwitcher
{
    bool ForceUsageRefresh { get; set; }
    string BackupDir { get; }
    string? CurrentAccountNumber();
    JsonObject? ListAccounts(bool showTokenStatus = false, bool jsonOutput = false);
    JsonObject? Status(bool jsonOutput = false);
    JsonObject? Switch(string? strategy = null, bool jsonOutput = false, IReadOnlyList<string>? models = null, string? modelSource = null);
    JsonObject? SwitchTo(string identifier, bool jsonOutput = false, bool force = false, bool exclusive = false);
    void AddAccount(long? slot = null, bool assumeYes = false, string? alias = null);
    void AddAccountFromToken(string token, string? email = null, long? slot = null, bool assumeYes = false);
    void RemoveAccount(string identifier, bool assumeYes = false);
    void SetAccountDisabled(string identifier, bool disabled);
    void ListMappings();
    void MapDirectory(string path, string identifier);
    bool UnmapDirectory(string path);
    List<(string Number, string Alias, string Email)> ListAliases();
    string UnsetAlias(string identifier);
    (string Number, string Alias) SetAlias(string identifier, string alias);
    void RefuseSessionShell();
    (long First, long Second) SwapAccounts(string first, string second);
    (long Source, long Slot, bool Swapped) MoveAccount(string account, string target);
    bool Unclaimed(string? purgeId = null);
    void Purge();
}

/// <summary>The modules behind the commands, one per World (Sys.World.Local&lt;CliRoutes&gt;()).</summary>
internal sealed class CliRoutes
{
    private static ClaudeAccountSwitcher Real(ICliSwitcher sw) => (ClaudeAccountSwitcher)sw;

    public Func<bool, ICliSwitcher> Switcher = debug => new ClaudeAccountSwitcher(debug);
    public Func<ProviderModule, IReadOnlyList<string>, int> ProviderMain = (module, rest) => ProviderAuto.Main(module, rest);
    public Func<IReadOnlyList<string>, int> Handoff = argv => Cswap.Handoff.Main(argv);
    public Func<IReadOnlyList<string>, int> Transplant = argv => Cswap.Transplant.Main(argv);
    public Func<IReadOnlyList<string>, int> StatsSync = argv => StatsMerge.Main(argv);
    public Func<IReadOnlyList<string>, int> Check = argv => Turns.Main(argv);
    public Func<IReadOnlyList<string>, int> Machines = argv => Cswap.Machines.Main(argv);
    public Action<IReadOnlyList<string>, Func<bool, ICliSwitcher>> RunCommand =
        (argv, factory) => Session.RunCommand(argv, debug => Real(factory(debug)));
    public Func<IReadOnlyList<string>, int> RunAuto = argv => AutoSwitch.RunAuto(argv);
    public Func<ICliSwitcher, Func<JsonObject?>, bool, JsonObject?> SwitchRecorded =
        (sw, run, manual) => AutoSwitch.SwitchRecorded(sw, run, manual);
    public Action<ICliSwitcher> SealIdleProfiles = sw => new SessionManager(Real(sw)).SealIdleProfiles();
    public Action<ICliSwitcher, string, string?, bool> ExportAccounts =
        (sw, path, account, full) => Transfer.ExportAccounts(Real(sw), path, account, full);
    public Action<ICliSwitcher, string, bool> ImportAccounts =
        (sw, path, force) => Transfer.ImportAccounts(Real(sw), path, force);
    public Action<ICliSwitcher, string, double?> ImportUsage =
        (sw, path, hold) => Transfer.ImportUsage(Real(sw), path, hold);
    public Func<ICliSwitcher, string, string> Enroll = (sw, directory) => Cswap.Enroll.Run(Real(sw), directory);
    public Func<ICliSwitcher, string, int> Tui = (sw, start) => Cswap.Tui.Run(Real(sw), start);
    public Action MenubarStart = () => LaunchAgent.StartMenubar();
    public Func<LaunchInstall> InstallService = () => LaunchAgent.Install();
    public Func<LaunchRemoval> UninstallService = () => LaunchAgent.Uninstall();
    public Func<LaunchStatus> ServiceStatus = () => LaunchAgent.Status();
    public Action<IReadOnlyList<string>> SetupTheme = argv => Cli.SetupTheme(argv);
    public Func<int> RunUpgrade = () => UpdateCheck.RunUpgrade();
}

/// <summary>Entry point of the program.</summary>
internal static class Cli
{
    private static CliRoutes Routes => Sys.World.Local<CliRoutes>();

    private static readonly string[] JsonCommands = ["list", "ls", "status", "switch", "config"];
    private static readonly string[] NoNotice = ["help", "-h", "--help", "purge", "upgrade", "update", "run", "auto", "tui", "watch", "menubar"];

    private static readonly (string Left, string Right)[] CommandLines =
    [
        ("list", "Show accounts with their usage (--json, --token-status, --refresh)"),
        ("status", "Show the active account (--json)"),
        ("switch [ACCOUNT]", "Rotate to the next account, or go to ACCOUNT (--strategy best|next-available)"),
        ("run [ACCOUNT] [-- ARGS]", "Run Claude Code as an account in this terminal only"),
        ("add", "Back up the current Claude Code login as a managed account"),
        ("add-token [TOKEN]", "Add an account from a setup-token or API key (- reads stdin)"),
        ("remove ACCOUNT", "Remove an account"),
        ("disable ACCOUNT", "Keep an account out of automatic switching"),
        ("enable ACCOUNT", "Let a disabled account be switched to again"),
        ("enroll DIR", "Adopt the login held in a separate Claude config directory"),
        ("map [ACCOUNT] [PATH]", "Map a folder to an account (no arguments: list mappings)"),
        ("unmap [PATH]", "Remove a folder mapping"),
        ("alias [ACCOUNT] [NAME]", "Set, list or remove (--unset) account aliases"),
        ("swap A B", "Exchange two accounts' slot numbers"),
        ("move ACCOUNT SLOT", "Move an account to another slot"),
        ("unclaimed [--purge ID]", "List or delete stashed credential entries"),
        ("auto", "Switch accounts automatically before a limit hits"),
        ("config [list|get|set|unset|path]", "Read and change settings"),
        ("export PATH", "Write accounts to a file (--account, --full)"),
        ("import PATH", "Read accounts from an export file (--force)"),
        ("import-usage PATH", "Adopt usage readings from another machine (- reads stdin, --hold SECONDS)"),
        ("stats-sync [--dry-run]", "Count every account's usage in the default login's /stats"),
        ("check 'COMMAND'", "Run a heavy command in turn with other agents (--status, --setup on|off)"),
        ("machines list|add|remove", "Your other computers, for checks to run on"),
        ("codex | grok | agy ...", "Provider accounts (see '<prog> codex --help')"),
        ("handoff / transplant", "Move a session between tools (see their --help)"),
        ("tui", "Open the account dashboard"),
        ("watch", "Open the dashboard as a read-only live monitor"),
        ("menubar", "Start the macOS menu bar (--install-service, --uninstall-service, --service-status)"),
        ("upgrade", "Check for a newer release"),
        ("purge", "Delete all stored data (your current login is untouched)"),
    ];

    private const string Examples =
        "Examples:\n" +
        "  {prog} list                      accounts and their usage\n" +
        "  {prog} switch 2                  go to account 2\n" +
        "  {prog} switch --strategy best    go to the account with the most room\n" +
        "  {prog} run 2 -- --resume         run Claude Code as account 2 in this terminal\n" +
        "  {prog} map 2 ~/work/acme         always use account 2 in that folder with 'run'\n" +
        "  {prog} auto --threshold 90       switch automatically at 90% usage\n";

    /// <summary>The program name, from how it was started.</summary>
    public static string Prog()
    {
        var argv0 = Sys.World.Argv0;
        var name = argv0.Length == 0 ? "" : Path.GetFileName(argv0.TrimEnd('/', '\\'));
        name = Regex.Replace(name, @"\.(exe|py|pyw|dll)$", "", RegexOptions.IgnoreCase);
        return name.Length > 0 && name is not ("__main__" or "python" or "python3" or "py") ? name : "cswap";
    }

    public static string HelpText(string prog)
    {
        var width = CommandLines.Max(c => c.Left.Length) + 2;
        var rows = string.Join("\n", CommandLines.Select(c => $"  {c.Left.PadRight(width)}{c.Right.Replace("<prog>", prog)}"));
        return $"Usage: {prog} <command> [args] [options]\n\nMulti-Account Switcher for Claude Code\n\nCommands:\n{rows}\n\n" +
               "Aliases: ls=list  rm=remove  update=upgrade\nEvery command takes --help.\n\n" + Examples.Replace("{prog}", prog);
    }

    // ---- parser -----------------------------------------------------------------------------

    private static readonly ArgType HoldSeconds = new("_hold_seconds", text =>
    {
        if (!PyCompat.TryFloat(text, out var value)) throw new ArgTypeError($"invalid number: {PyCompat.Repr(text)}");
        if (!double.IsFinite(value) || value < 0) throw new ArgTypeError("must be a finite number of seconds >= 0");
        return value;
    });

    private static ArgParser BuildParser(string prog)
    {
        var parser = new ArgParser(prog, usage: "%(prog)s <command> [args] [options]", addHelp: false);
        parser.AddVersion($"{prog} {About.Version}");
        var subs = parser.AddSubparsers("word", metavar: "command");

        ArgParser Verb(string name, string summary, string[]? aliases = null, bool json = false)
        {
            var sub = subs.Add(name, help: summary, description: summary, aliases: aliases);
            sub.SetDefault("verb", name);
            sub.AddFlag("--debug", "debug logging");
            if (json) sub.AddFlag("--json", "machine-readable output");
            return sub;
        }

        var p = Verb("list", "Show accounts with their usage.", ["ls"], json: true);
        p.AddFlag("--token-status", "also show the stored token state");
        p.AddFlag("--refresh", "re-read usage that is older than the 3-minute floor");
        Verb("status", "Show the active account.", json: true);
        p = Verb("switch", "Rotate to the next account, or go to NUM|EMAIL|ALIAS.", json: true);
        p.AddPositional("target", nargs: "?", metavar: Account);
        p.AddOption("--strategy", choices: ["best", "next-available"], help: "pick the account instead of rotating");
        p.AddOption("--model", help: "with --strategy: also count these per-model weekly limits (comma list, or 'all')");
        p.AddFlag("--force", "activate stored credentials without backing up the current login");
        p.AddFlag("--exclusive", "refuse while a 'run' session of the target is live");
        p.AddFlag("--auto", "the switch is automatic (a limit was hit): it sets no manual hold");
        p = Verb("add", "Back up the current Claude Code login as a managed account.");
        p.AddOption("--slot", type: ArgType.Int, metavar: "NUM");
        p.AddOption("--alias", metavar: "NAME");
        p = Verb("add-token", "Add an account from a setup-token or API key (- reads stdin).");
        p.AddPositional("token", nargs: "?", metavar: "TOKEN");
        p.AddOption("--email", metavar: "EMAIL");
        p.AddOption("--slot", type: ArgType.Int, metavar: "NUM");
        foreach (var (name, summary, aliases) in new[]
                 {
                     ("remove", "Remove an account.", new[] { "rm" }),
                     ("disable", "Keep an account out of automatic switching.", Array.Empty<string>()),
                     ("enable", "Let a disabled account be switched to again.", Array.Empty<string>()),
                 })
            Verb(name, summary, aliases).AddPositional("target", metavar: Account);
        p = Verb("export", "Write accounts to a file.");
        p.AddPositional("path", metavar: "PATH");
        p.AddOption("--account", metavar: "NUM|EMAIL", help: "export only this account");
        p.AddFlag("--full", "include everything needed to restore, not just logins");
        p = Verb("import", "Read accounts from an export file.");
        p.AddPositional("path", metavar: "PATH");
        p.AddFlag("--force", "replace accounts that already exist");
        p = Verb("import-usage", "Adopt usage readings from another machine (- reads stdin).");
        p.AddPositional("path", metavar: "PATH");
        p.AddOption("--hold", type: HoldSeconds, metavar: "SECONDS", help: "stop fetching usage for this long (0 lifts a hold)");
        p = Verb("map", "Map a folder to an account; with no arguments, list the mappings.");
        p.AddPositional("account", nargs: "?", metavar: Account);
        p.AddPositional("path", nargs: "?", metavar: "PATH", help: "default: the current directory");
        Verb("unmap", "Remove a folder mapping.").AddPositional("path", nargs: "?", metavar: "PATH", help: "default: the current directory");
        p = Verb("alias", "Set, list or remove (--unset) account aliases.");
        p.AddPositional("account", nargs: "?", metavar: "NUM|EMAIL");
        p.AddPositional("name", nargs: "?", metavar: "NAME");
        p.AddFlag("--unset", "remove the account's alias");
        Verb("enroll", "Adopt the login held in a separate Claude config directory.").AddPositional("dir", metavar: "DIR");
        Verb("swap", "Exchange two accounts' slot numbers.").AddPositional("accounts", nargs: "2", metavars: ["A", "B"]);
        p = Verb("move", "Move an account to another slot.");
        p.AddPositional("account", metavar: Account);
        p.AddPositional("slot", metavar: "SLOT");
        Verb("unclaimed", "List stashed credential entries.").AddOption("--purge", metavar: "ID", help: "delete one entry");
        Verb("purge", "Delete all stored data (your current login is untouched).");
        Verb("upgrade", "Check GitHub for a newer release (nothing is downloaded).", ["update"]);
        Verb("tui", "Open the account dashboard.");
        Verb("watch", "Open the dashboard as a read-only live monitor.");
        p = Verb("menubar", "Start the macOS menu bar.");
        p.AddFlag("--install-service", "start it at login");
        p.AddFlag("--uninstall-service");
        p.AddFlag("--service-status");
        return parser;
    }

    private const string Account = "NUM|EMAIL|ALIAS";

    // ---- handlers ----------------------------------------------------------------------------

    private static ICliSwitcher Switcher(Args args) => Routes.Switcher(args.Bool("debug"));

    private static void Emit(JsonObject? payload)
    {
        if (payload is not null) Sys.Print(JsonOutput.Dumps(payload));
    }

    private static void Usage(Args args, string message) => args.Parser.Error(message);

    private static void Handle(string verb, Args args)
    {
        switch (verb)
        {
            case "list":
            {
                if (args.Bool("json") && args.Bool("token_status")) Usage(args, "--json and --token-status cannot be combined");
                var sw = Switcher(args);
                Routes.SealIdleProfiles(sw); // the tray polls this; windows closed without an exit seal need sealing
                sw.ForceUsageRefresh = args.Bool("refresh");
                Emit(sw.ListAccounts(args.Bool("token_status"), args.Bool("json")));
                return;
            }
            case "status":
                Emit(Switcher(args).Status(args.Bool("json")));
                return;
            case "switch":
                Switch(args);
                return;
            case "add":
                Switcher(args).AddAccount(slot: args.Int("slot"), alias: args.Str("alias"));
                return;
            case "add-token":
                Switcher(args).AddAccountFromToken(args.Str("token") ?? "", email: args.Str("email"), slot: args.Int("slot"));
                return;
            case "remove":
                Switcher(args).RemoveAccount(args.Str("target")!);
                return;
            case "disable":
            case "enable":
                Switcher(args).SetAccountDisabled(args.Str("target")!, verb == "disable");
                return;
            case "export":
                Routes.ExportAccounts(Switcher(args), args.Str("path")!, args.Str("account"), args.Bool("full"));
                return;
            case "import":
                Routes.ImportAccounts(Switcher(args), args.Str("path")!, args.Bool("force"));
                return;
            case "import-usage":
                Routes.ImportUsage(Switcher(args), args.Str("path")!, args.Float("hold"));
                return;
            case "map":
            {
                var sw = Switcher(args);
                if (args.Str("account") is not { } account) sw.ListMappings();
                else sw.MapDirectory(MappingStore.NormalizePath(args.Str("path") is { Length: > 0 } path ? path : Sys.Cwd), account);
                return;
            }
            case "unmap":
                Switcher(args).UnmapDirectory(MappingStore.NormalizePath(args.Str("path") is { Length: > 0 } p ? p : Sys.Cwd));
                return;
            case "alias":
                Alias(args);
                return;
            case "enroll":
            {
                var sw = Switcher(args);
                sw.RefuseSessionShell();
                Sys.Print($"Enrolled {Routes.Enroll(sw, args.Str("dir")!)}");
                return;
            }
            case "swap":
            {
                var accounts = args.List("accounts");
                Switcher(args).SwapAccounts(accounts[0], accounts[1]);
                return;
            }
            case "move":
                Switcher(args).MoveAccount(args.Str("account")!, args.Str("slot")!);
                return;
            case "unclaimed":
                if (!Switcher(args).Unclaimed(args.Str("purge"))) throw new SystemExit(1);
                return;
            case "purge":
                Switcher(args).Purge();
                return;
            case "upgrade":
                Routes.RunUpgrade();
                return;
            case "tui":
            case "watch":
            {
                var sw = Switcher(args);
                Appearance.DrainStdin();
                throw new SystemExit(Routes.Tui(sw, verb == "watch" ? "watch" : "dashboard"));
            }
            case "menubar":
                Menubar(args);
                return;
        }
    }

    private static void Switch(Args args)
    {
        var target = args.Str("target");
        var strategy = args.Str("strategy");
        var model = args.Str("model");
        var json = args.Bool("json");
        if (!string.IsNullOrEmpty(target))
        {
            if (!string.IsNullOrEmpty(strategy) || !string.IsNullOrEmpty(model))
                Usage(args, "--strategy and --model only apply to a bare 'switch' (no target)");
            var one = Switcher(args);
            Emit(Routes.SwitchRecorded(one, () => one.SwitchTo(target, json, args.Bool("force"), args.Bool("exclusive")), !args.Bool("auto")));
            return;
        }
        if (!string.IsNullOrEmpty(model) && string.IsNullOrEmpty(strategy)) Usage(args, "--model only works together with --strategy");
        if (args.Bool("force") || args.Bool("exclusive") || args.Bool("auto"))
            Usage(args, "--force, --exclusive and --auto need a target account");
        var sw = Switcher(args);
        var models = Settings.ParseModelNames(model);
        var source = "cli";
        if (!string.IsNullOrEmpty(strategy) && models.Count == 0)
        {
            models = Settings.ParseModelNames(Settings.LoadSettings(Paths.GetBackupRoot()).Model);
            source = "autoswitch.model";
        }
        var payload = Routes.SwitchRecorded(sw,
            () => sw.Switch(strategy, json, models, string.IsNullOrEmpty(model) ? null : "--model"), true);
        if (payload is not null && !string.IsNullOrEmpty(strategy) && models.Count > 0)
        {
            payload["models"] = PyJson.Strings(models);
            payload["modelSource"] = source;
        }
        Emit(payload);
    }

    private static void Alias(Args args)
    {
        var account = args.Str("account");
        var name = args.Str("name");
        var unset = args.Bool("unset");
        if (unset && !string.IsNullOrEmpty(name)) Usage(args, "--unset takes no NAME");
        if (unset && string.IsNullOrEmpty(account)) Usage(args, "--unset needs an account");
        var sw = Switcher(args);
        if (account is null)
        {
            var rows = sw.ListAliases();
            if (rows.Count == 0)
            {
                Sys.Print("No aliases set");
                return;
            }
            Sys.Print(Printer.Bolded("Aliases:"));
            foreach (var (number, alias, email) in rows) Sys.Print($"  {number}: {alias} {Printer.Muted($"({email})")}");
        }
        else if (unset) Sys.Print($"Removed alias for Account {sw.UnsetAlias(account)}");
        else if (name is null) Usage(args, "give a NAME for the alias, or --unset to remove it");
        else
        {
            var (number, alias) = sw.SetAlias(account, name);
            Sys.Print($"Set alias '{alias}' for Account {number}");
        }
    }

    private static void Menubar(Args args)
    {
        var install = args.Bool("install_service");
        var uninstall = args.Bool("uninstall_service");
        var status = args.Bool("service_status");
        if (new[] { install, uninstall, status }.Count(f => f) > 1)
            Usage(args, "choose one of --install-service, --uninstall-service, --service-status");
        if (!Sys.IsMac) throw new ClaudeSwitchError("The menu bar is only available on macOS.");
        if (!(install || uninstall || status))
        {
            Routes.MenubarStart();
            return;
        }
        if (install)
        {
            var info = Routes.InstallService();
            Sys.Print($"Menu bar service installed ({info.Label}).");
            Sys.Print($"  plist: {info.Plist}");
            Sys.Print($"  logs:  {info.StderrLog}");
            Sys.Print(Printer.Dimmed("It starts at login. Run this command again after upgrading."));
            if (LaunchAgent.FrameworkBuildWarning() is { } warning)
                Printer.Warning($"{warning}\nThen run: {Prog()} menubar --install-service", Sys.Err);
        }
        else if (uninstall)
        {
            var info = Routes.UninstallService();
            Sys.Print(info.WasLoaded || info.RemovedPlist ? "Menu bar service removed." : "Menu bar service was not installed.");
        }
        else
        {
            var info = Routes.ServiceStatus();
            if (!info.Installed && !info.Loaded)
            {
                Sys.Print("Menu bar service is not installed.");
                Sys.Print(Printer.Dimmed($"Install it with: {Prog()} menubar --install-service"));
                return;
            }
            var state = !string.IsNullOrEmpty(info.State) ? info.State : info.Loaded ? "loaded" : "stopped";
            Sys.Print($"Menu bar service: {state}" + (info.Pid is > 0 or < 0 ? $" (pid {info.Pid})" : ""));
            Sys.Print($"  plist: {info.Plist}");
            if (!info.Installed) Sys.Print(Printer.Dimmed("The plist is gone but launchd still holds the job."));
        }
    }

    // ---- config ------------------------------------------------------------------------------

    private static readonly (string Name, int Arity)[] ConfigActions =
        [("list", 0), ("get", 1), ("set", 2), ("unset", 1), ("path", 0)];

    private static void Config(List<string> argv, string prog)
    {
        var epilog = "Settings:\n" + string.Join("\n",
            Settings.Specs.Select(s => $"  {s.Key,-32}{s.Help} (default: {Settings.FormatSettingValue(s.Default)})"));
        var parser = new ArgParser($"{prog} config", description: "Read and change settings.", epilog: epilog,
            usage: "%(prog)s [--json] [list | get KEY | set KEY VALUE | unset KEY | path]", rawDescription: true);
        parser.AddFlag("--json", "machine-readable output (list and get)");
        parser.AddFlag("--debug");
        parser.AddPositional("words", nargs: "*", help: ArgParser.Suppress);
        var args = parser.Parse(argv);
        var words = args.List("words");
        var action = words.Count > 0 ? words[0] : "list";
        var rest = words.Skip(1).ToList();
        var arity = ConfigActions.Where(a => a.Name == action).Select(a => (int?)a.Arity).FirstOrDefault();
        if (arity is null)
            parser.Error($"unknown action '{action}' (choose from {string.Join(", ", ConfigActions.Select(a => a.Name))})");
        if (rest.Count != arity) parser.Error($"'{action}' takes {arity} argument(s)");
        var json = args.Bool("json");
        if (json && action is not ("list" or "get")) parser.Error("--json only works with 'list' and 'get'");
        var root = Paths.GetBackupRoot();
        if (action == "path") Sys.Print(Settings.SettingsPath(root));
        else if (action == "set") Sys.Print($"{rest[0]} = {Settings.FormatSettingValue(Settings.SetSetting(root, rest[0], rest[1]))}");
        else if (action == "unset")
        {
            if (Settings.UnsetSetting(root, rest[0]))
                Sys.Print($"{rest[0]} unset (default: {Settings.FormatSettingValue(Settings.SettingSpec(rest[0]).Default)})");
            else Sys.PrintErr(Printer.Muted($"{rest[0]} is not set; nothing to do"));
        }
        else
        {
            var rows = Settings.EffectiveSettings(root);
            if (action == "get")
            {
                Settings.SettingSpec(rest[0]);
                rows = [.. rows.Where(r => r.Spec.Key == rest[0])];
            }
            if (json && action == "get")
            {
                var (spec, value, isSet) = rows[0];
                Sys.Print(JsonOutput.Dumps(new JsonObject
                {
                    ["schemaVersion"] = JsonOutput.SchemaVersion, ["key"] = spec.Key,
                    ["value"] = Settings.ValueNode(value), ["isSet"] = isSet,
                }));
            }
            else if (json)
            {
                Sys.Print(JsonOutput.Dumps(new JsonObject
                {
                    ["schemaVersion"] = JsonOutput.SchemaVersion, ["path"] = Settings.SettingsPath(root),
                    ["settings"] = PyJson.Arr(rows.Select(r => new JsonObject
                    {
                        ["key"] = r.Spec.Key, ["value"] = Settings.ValueNode(r.Value), ["isSet"] = r.Explicit,
                    })),
                }));
            }
            else if (action == "get") Sys.Print(Settings.FormatSettingValue(rows[0].Value));
            else
            {
                var width = rows.Max(r => r.Spec.Key.Length);
                var valueWidth = rows.Max(r => Settings.FormatSettingValue(r.Value).Length);
                foreach (var (spec, value, isSet) in rows)
                {
                    var line = $"{spec.Key.PadRight(width)}  {Settings.FormatSettingValue(value).PadRight(valueWidth)}";
                    Sys.Print(isSet ? line.TrimEnd() : $"{line}  {Printer.Dimmed("(default)")}");
                }
            }
        }
    }

    // ---- process -----------------------------------------------------------------------------

    private static void PrepareProcess()
    {
        // never pick up a `claude` planted in the current directory
        if (Sys.IsWindows && !Sys.HasEnv("NoDefaultCurrentDirectoryInExePath"))
        {
            Sys.SetEnv("NoDefaultCurrentDirectoryInExePath", "1");
            Sys.World.SetProcessEnv("NoDefaultCurrentDirectoryInExePath", "1");
        }
    }

    public static void SetupTheme(IReadOnlyList<string> argv)
    {
        try
        {
            var setting = Settings.LoadUiSettings(Paths.GetBackupRoot()).Theme;
            var colors = Printer.ColorsEnabled();
            if (setting != "auto" || Appearance.CliShouldProbe(argv, colors))
                Printer.SetTheme(Appearance.CliTheme(setting, colors));
        }
        catch (Exception e) when (!Errors.IsFlow(e)) { } // cosmetic
    }

    private static ProviderModule? Provider(string command) => command switch
    {
        "codex" => Codex.Module,
        "grok" => Grok.Module,
        "agy" => Antigravity.Module,
        _ => null,
    };

    /// <summary>Commands owned by other modules: their return value is the exit code.</summary>
    private static void Delegate(string command, List<string> rest)
    {
        if (Provider(command) is { } module) throw new SystemExit(Routes.ProviderMain(module, rest));
        var target = command switch
        {
            "handoff" => Routes.Handoff,
            "transplant" => Routes.Transplant,
            "stats-sync" => Routes.StatsSync,
            "check" => Routes.Check,
            "machines" => Routes.Machines,
            _ => null,
        };
        if (target is not null) throw new SystemExit(target(rest));
    }

    private static void RefuseRoot()
    {
        if (Sys.World.EUid() == 0) throw new ClaudeSwitchError("Do not run this script as root");
    }

    private static void Dispatch(List<string> argv, string prog)
    {
        var command = argv.Count > 0 ? argv[0] : "";
        var rest = argv.Skip(1).ToList();
        Delegate(command, rest);
        Routes.SetupTheme(argv);
        if (command is "help" or "-h" or "--help")
        {
            Sys.Print(HelpText(prog));
            return;
        }
        if (command is not ("upgrade" or "update" or "run" or "auto")) RefuseRoot(); // run and auto refuse root themselves
        if (command == "run")
        {
            Routes.RunCommand(rest, Routes.Switcher); // never returns
            return;
        }
        if (command == "auto") throw new SystemExit(Routes.RunAuto(rest));
        if (command == "config")
        {
            Config(rest, prog);
            return;
        }
        if (argv.Count == 0 && Sys.StdinTty && Sys.StdoutTty) argv = ["tui"];
        var parser = BuildParser(prog);
        var args = parser.Parse(argv);
        if (args.Str("verb") is not { } verb)
        {
            parser.Error($"no command given - try '{prog} help'");
            return;
        }
        Handle(verb, args);
    }

    /// <summary>One run of the command in the current World; returns the exit code.</summary>
    public static int Run(IReadOnlyList<string> arguments)
    {
        var argv = arguments.ToList();
        var command = argv.Count > 0 ? argv[0] : "";
        var jsonMode = argv.Contains("--json") && JsonCommands.Contains(command);
        try
        {
            PrepareProcess();
            Dispatch(argv, Prog());
        }
        catch (SystemExit e) { return e.Code; }
        catch (KeyboardInterrupt)
        {
            var message = command is "upgrade" or "update" ? "Upgrade cancelled" : "Operation cancelled";
            (jsonMode ? Sys.Err : Sys.Out).Write(Printer.Dimmed(message) + "\n");
            return 130;
        }
        catch (ClaudeSwitchError e)
        {
            if (jsonMode) Sys.Print(JsonOutput.Dumps(JsonOutput.ErrorEnvelope(e)));
            else Printer.Error($"Error: {e.Message}");
            return 1;
        }
        catch (Exception e)
        {
            // What Python would end with a traceback; the last line of it.
            Sys.PrintErr($"{Errors.PyName(e)}: {e.Message}");
            return 1;
        }
        if (!argv.Contains("--json") && !NoNotice.Contains(command))
        {
            try { UpdateCheck.MaybeNotify(Paths.GetBackupRoot()); }
            catch (Exception e) when (!Errors.IsFlow(e)) { }
        }
        return 0;
    }

    /// <summary>The program: Ctrl-C asks the command to stop; a second one ends it at once.</summary>
    public static int Main(string[] args)
    {
        var world = Sys.World;
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = Sys.Shielded || !world.Interrupt.IsCancellationRequested; // the second one ends the program
            world.Interrupt.Cancel();
        };
        var code = Run(args);
        Sys.Out.Flush();
        Sys.Err.Flush();
        return code;
    }
}
