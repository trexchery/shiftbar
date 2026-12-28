using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Media;
using Shiftbar.Fly;
using Shiftbar.Runs;
using Xunit;
using Xunit.Abstractions;

namespace Shiftbar.Tests;

// All accounts, folders and computers in this file are synthetic.

/// What a screen reader is told of the panel, walked as one walks it.
[Collection("flyout")]
public class SpokenTests(ITestOutputHelper output)
{
    static IEnumerable<(int Depth, AutomationPeer Peer)> Walk(AutomationPeer peer, int depth = 0)
    {
        yield return (depth, peer);
        peer.ResetChildrenCache();
        foreach (var child in peer.GetChildren() ?? [])
            foreach (var under in Walk(child, depth + 1)) yield return under;
    }

    /// A panel without a peer of its own gives way to what is in it, as in the tree.
    static IEnumerable<(int Depth, AutomationPeer Peer)> Tree(System.Windows.DependencyObject e) =>
        e is System.Windows.UIElement u && UIElementAutomationPeer.CreatePeerForElement(u) is { } peer ? Walk(peer)
            : Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(e)).SelectMany(i => Tree(VisualTreeHelper.GetChild(e, i)));

    static List<AutomationPeer> In(System.Windows.UIElement e) => [.. Tree(e).Select(x => x.Peer)];
    /// What it steps through in a window.
    static List<string> Heard(System.Windows.UIElement e) => [.. In(e).Where(p => p.IsControlElement()).Select(p => p.GetName()).Where(n => n.Length > 0)];
    static AutomationPeer Named(System.Windows.UIElement e, string name) => In(e).FirstOrDefault(p => p.GetName() == name)
        ?? throw new Xunit.Sdk.XunitException($"no \"{name}\" in: {string.Join(" | ", In(e).Select(p => p.GetName()))}");

    static T? Can<T>(AutomationPeer p, PatternInterface i) where T : class => p.GetPattern(i) as T;
    static void Invoke(AutomationPeer p) { Can<IInvokeProvider>(p, PatternInterface.Invoke)!.Invoke(); Fly.Pump(); }
    static ToggleState? Switched(AutomationPeer p) => Can<IToggleProvider>(p, PatternInterface.Toggle)?.ToggleState;
    static ExpandCollapseState? Unfolded(AutomationPeer p) => Can<IExpandCollapseProvider>(p, PatternInterface.ExpandCollapse)?.ExpandCollapseState;

    void Say(string title, System.Windows.UIElement root)
    {
        output.WriteLine("== " + title);
        foreach (var (depth, p) in Tree(root))
        {
            if (p.GetName().Length == 0 || root is Flyout && !p.IsControlElement()) continue;
            string[] how = [.. new[]
            {
                Can<IInvokeProvider>(p, PatternInterface.Invoke) != null ? "invoke" : "",
                Switched(p) is { } s ? $"toggle {s}" : "",
                Can<ISelectionItemProvider>(p, PatternInterface.SelectionItem) is { } i ? i.IsSelected ? "selected" : "not selected" : "",
                Unfolded(p)?.ToString() ?? "",
                p.IsEnabled() ? "" : "disabled",
            }.Where(t => t.Length > 0)];
            output.WriteLine($"{new string(' ', depth * 2)}{p.GetAutomationControlType()} \"{p.GetName()}\"{(how.Length > 0 ? $" [{string.Join(", ", how)}]" : "")}");
        }
    }

    [Fact]
    public void A_button_is_named_by_its_words_and_an_icon_by_its_tip() => Fly.Sta(() =>
    {
        var clicks = 0;
        var (word, icon) = (new Shiftbar.Fly.Pill("Continue"), new Shiftbar.Fly.Pill("", PillStyle.Icon, Ui.Pin) { ToolTip = "Keep" });
        word.Click += () => clicks++;
        var peer = UIElementAutomationPeer.CreatePeerForElement(word);
        Assert.Equal(("Continue", AutomationControlType.Button, true), (peer.GetName(), peer.GetAutomationControlType(), peer.IsEnabled()));
        Assert.Equal("Keep", UIElementAutomationPeer.CreatePeerForElement(icon).GetName());
        AutomationProperties.SetName(icon, "Keep: site");
        Assert.Equal("Keep: site", UIElementAutomationPeer.CreatePeerForElement(icon).GetName());
        Invoke(peer);
        Assert.Equal(1, clicks);
        word.IsEnabled = false;
        Assert.False(peer.IsEnabled());
        Assert.Throws<ElementNotEnabledException>(() => Invoke(peer));
        Assert.Equal(1, clicks);
    });

    [Fact]
    public void A_question_is_not_answered_by_invoking_twice() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var done = new List<string>();
        var t = new AccountTools();
        t.Act += (_, what) => done.Add(what);
        t.Show(Fly.Three().Accounts[1], [new(@"D:\work\api", "work@example.com", "")]);
        Say("an account's tools", t.Sheet);
        var include = Named(t.Sheet["include"]!, "Include in auto-switch");
        Assert.Equal(ToggleState.On, Switched(include));
        Assert.Null(Can<IInvokeProvider>(include, PatternInterface.Invoke));
        Can<IToggleProvider>(include, PatternInterface.Toggle)!.Toggle();
        Fly.Pump();
        Assert.Equal((ToggleState.Off, "disable"), (Switched(include), done.Single()));
        done.Clear();

        Assert.Equal(["Terminal", "Folders", "Rename", "Sign in", "Remove"], In(t.Sheet["tiles"]!).Skip(1).Select(p => p.GetName()));
        var folders = Named(t.Sheet["tiles"]!, "Folders");
        Assert.Equal(ExpandCollapseState.Collapsed, Unfolded(folders));
        Invoke(folders);
        Assert.Equal(ExpandCollapseState.Expanded, Unfolded(folders));
        Assert.Equal([@"api, D:\work\api", @"Remove api"], In(t.Sheet[@"fD:\work\api"]!).Select(p => p.GetName()));

        Invoke(folders); // folded: the second row is back
        Invoke(Named(t.Sheet["tiles"]!, "Remove"));
        var ask = t.Sheet["remove"]!;
        Say("a question", ask);
        var yes = Named(ask, "Remove: Remove work@example.com?");
        Can<IInvokeProvider>(yes, PatternInterface.Invoke)!.Invoke();
        Invoke(yes); // the second of a double invoke
        Assert.Empty(done);
        ask.Since = 0; // it has been read
        Can<IInvokeProvider>(yes, PatternInterface.Invoke)!.Invoke();
        Invoke(yes);
        Assert.Equal(["remove"], done); // once: the line on its way out does nothing
    });

    [Fact]
    public void Settings_say_what_is_on_and_what_unfolds() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var list = new SettingsList();
        list.Show(new SettingsNow { Auto = true, AutoAccepted = true, Order = ["claude", "codex"], Delay = 30, Computers = [new("mini", "Mini", 12)] }, animate: false);
        AutomationPeer Bar(string key) => In(list.Sheet[key]!)[0];
        var auto = Bar("auto");
        Assert.Equal(("Auto-switch near a limit, Claude, then Codex", ToggleState.On, ExpandCollapseState.Collapsed), (auto.GetName(), Switched(auto), Unfolded(auto)));
        Can<IExpandCollapseProvider>(auto, PatternInterface.ExpandCollapse)!.Expand();
        Fly.Pump();
        Assert.Equal(ExpandCollapseState.Expanded, Unfolded(Bar("auto")));
        var wait = In(list.Sheet["delay"]!).Skip(1).ToList();
        Assert.Equal(["30 s, Longest wait"], wait.Where(p => Can<ISelectionItemProvider>(p, PatternInterface.SelectionItem)!.IsSelected).Select(p => p.GetName()));
        Invoke(wait[0]);
        Assert.Equal(0, list.Now.Delay);
        var grok = Named(list.Sheet["order"]!, "Grok, Order");
        Assert.Equal(ToggleState.Off, Switched(grok));
        var turns = Named(list.Sheet["turns"]!, $"{SettingsList.Names.Turns}, so they share this computer and Mini");
        Can<IExpandCollapseProvider>(turns, PatternInterface.ExpandCollapse)!.Expand();
        Fly.Pump();
        Assert.Equal(["Mini, 12 cores", "Remove Mini"], In(list.Sheet["pcmini"]!).Select(p => p.GetName()));
        Say("settings", list.Sheet["auto"]!);
        Say("settings", list.Sheet["order"]!);
        Say("settings", list.Sheet["delay"]!);
        Say("settings", list.Sheet["turns"]!);
        Say("settings", list.Sheet["pcmini"]!);
    });

    [Fact]
    public void The_panel_says_its_computers_windows_and_accounts() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var f = AgentsPaneTests.Shown(AgentsPaneTests.Busy());
        Say("the panel with its agents", f);
        var names = Heard(f);
        Assert.DoesNotContain(names, n => n.StartsWith($"{ProviderCli.Title("claude")}, ")); // the list of accounts alone is not shown beside the agents
        Assert.Contains(names, n => n.StartsWith("This PC, processor 31%, ") && n.Contains("RAM 58.0 of 64 GB") && n.Contains("disk 203.0 GB free"));
        Assert.Contains(names, n => n.StartsWith("notes, ") && n.Contains("waiting for your answer, 4m"));
        Assert.Contains(names, n => n.Contains("Full runtime verification and build audit") && n.Contains(", late, 2 workers"));

        // "+1" unfolds the window's other command.
        f.ShowAgents(new([AgentsPaneTests.Pc], [new(AgentsPaneTests.Win("claude", 3, "Checkout", "shop"), [AgentsPaneTests.R("Lint", 9), AgentsPaneTests.R("Suite", 90, workers: 4)])], null));
        var card = Assert.Single(f.Agents.Cards);
        var clicked = 0;
        card.Clicked += _ => clicked++;
        var peer = In(card)[0];
        Invoke(peer);
        Assert.Equal((1, ExpandCollapseState.Collapsed), (clicked, Unfolded(peer)));
        Can<IExpandCollapseProvider>(peer, PatternInterface.ExpandCollapse)!.Expand();
        Fly.Pump();
        Assert.Equal((2, ExpandCollapseState.Expanded), (f.Agents.Cards.Count(), Unfolded(peer)));
        Say("one window, unfolded", f);

        var row = f.Agents.Strip.Apps.First();
        var claude = In(row);
        Assert.Contains("work@example.com, in use", claude[0].GetName());
        var other = claude.Skip(1).First(p => p.GetName().Contains("personal@example.com"));
        Assert.Contains("5h 100%, used up, back in ", other.GetName());
        Invoke(other);
        Assert.Contains("personal@example.com", row.Opened.Email);
        var switched = new List<Account>();
        row.SwitchClicked += switched.Add;
        Invoke(Named(row, "Switch: personal@example.com"));
        Assert.Equal("personal@example.com", switched.Single().Email);
        Assert.False(Named(row, "Switching: personal@example.com").IsEnabled());
        f.Close();
    });

    [Fact]
    public void The_list_of_accounts_says_each_and_unfolds_it() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var f = Fly.New();
        f.Render(Fly.Three(), null);
        f.ShowForTest();
        var side = f.Rows().Single(r => r.Account.Number == 3);
        var peer = In(side)[0];
        Assert.StartsWith($"{ProviderCli.Title("claude")}, side@example.com, excluded, token expired", peer.GetName());
        Assert.Equal(ExpandCollapseState.Collapsed, Unfolded(peer));
        Invoke(peer);
        var open = f.Rows().Single(r => r.Account.Number == 3);
        Assert.Equal(ExpandCollapseState.Expanded, Unfolded(In(open)[0]));
        Say("the accounts alone", f);
        f.Close();
        var sessions = AgentsPaneTests.Shown(null);
        Assert.Contains("shop", In(sessions.SessionRows().Single())[0].GetName());
        Say("a session's row", sessions.SessionRows().Single());
        sessions.Close();
    });

    [Fact]
    public void A_question_of_the_setup_is_said() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var asks = new Asks(AgentsPane.BaseWidth);
        asks.Show(new SetupView("Which computer?", "looking", [new SetupRow("a", "pc", "Mini", new SetupButton("Connect", true, "go")) { Lead = "!" }]));
        Say("the setup", asks);
        var names = In(asks).Select(p => p.GetName()).ToList();
        Assert.Equal(["Which computer?, looking", "problem, Mini", "Connect: Mini"], names.Where(n => n.Length > 0));
    });
}
