using Shiftbar;
using Shiftbar.Fly;
using Xunit;

namespace Shiftbar.Tests;

/// The fallback-order control in Settings: four CLIs to include and reorder, read and written as
/// `DockSettings.ProviderOrder` text that `ProviderSwitch.Order` parses.
public class ProviderOrderListTests
{
    static void Sta(Action body)
    {
        Exception? failure = null;
        var t = new Thread(() => { try { body(); } catch (Exception e) { failure = e; } });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Fact]
    public void ItStartsWithEveryCliIncludedInTheDefaultOrder() => Sta(() =>
    {
        var list = new ProviderOrderList();
        Assert.Equal(new[] { ("claude", true), ("codex", true), ("grok", true), ("agy", true) }, list.Items);
        Assert.Equal(ProviderSwitch.DefaultOrder, list.Value);
    });

    [Fact]
    public void ASavedOrderPutsIncludedClisFirstAndLeftOutOnesAfter() => Sta(() =>
    {
        var list = new ProviderOrderList { Value = "grok, claude" };
        Assert.Equal(new[] { ("grok", true), ("claude", true), ("codex", false), ("agy", false) }, list.Items);
        Assert.Equal("grok, claude", list.Value);
        list.Value = "nonsense"; // unreadable text reads as the default order, as ProviderSwitch.Order does
        Assert.Equal(ProviderSwitch.DefaultOrder, list.Value);
        list.Value = "Antigravity → codex";
        Assert.Equal("agy, codex", list.Value);
    });

    [Fact]
    public void MovingAndLeavingOutChangeTheSavedOrder() => Sta(() =>
    {
        var list = new ProviderOrderList();
        var changes = 0;
        list.Changed += (_, _) => changes++;
        Assert.True(list.Move("agy", -1));
        Assert.Equal("claude, codex, agy, grok", list.Value);
        Assert.False(list.Move("claude", -1)); // already first
        Assert.False(list.Move("grok", +1)); // already last
        Assert.True(list.SetIncluded("codex", false));
        Assert.Equal("claude, agy, grok", list.Value);
        Assert.True(list.Move("grok", -1));
        Assert.Equal("claude, grok, agy", list.Value); // a left-out CLI keeps its place but is skipped
        Assert.True(list.SetIncluded("codex", true));
        Assert.Equal("claude, codex, grok, agy", list.Value);
        Assert.Equal(4, changes);
        Assert.Equal(list.Value, ProviderSwitch.Text(ProviderSwitch.Order(list.Value))); // what is saved parses back unchanged
    });

    [Fact]
    public void TheLastIncludedCliCannotBeLeftOut() => Sta(() =>
    {
        var list = new ProviderOrderList { Value = "codex" };
        Assert.False(list.SetIncluded("codex", false));
        Assert.Equal("codex", list.Value);
        // Clicking its switch off is undone too: an empty order would read back as all four.
        var toggle = list.Children.OfType<System.Windows.Controls.Grid>().SelectMany(r => r.Children.OfType<Shiftbar.Fly.Toggle>()).Single(t => t.Checked);
        toggle.Checked = false;
        Assert.True(toggle.Checked);
        Assert.Equal("codex", list.Value);
    });

    [Fact]
    public void TheSettingsPanelHoldsTheList() => Sta(() =>
    {
        var settings = new SettingsPanel();
        settings.ProviderOrder.Value = "claude, grok";
        Assert.Equal("claude, grok", settings.ProviderOrder.Value);
        Assert.True(settings.ProviderOrder.Width > 200, $"the list spans the row: {settings.ProviderOrder.Width}");
        Assert.Equal(4, settings.ProviderOrder.Children.Count);
    });
}
