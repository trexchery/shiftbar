using System.Runtime.InteropServices;
using Shiftbar;
using Xunit;

namespace Shiftbar.Tests;

/// Two quick clicks are two clicks. Windows sends the second as WM_LBUTTONDBLCLK; a control that keeps WinForms'
/// standard double-click raises DoubleClick for it and no Click, so a fast second press on a button did nothing.
[Collection("flyout")]
public class ClickTests
{
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
    const int Down = 0x0201, Up = 0x0202, DblClk = 0x0203;

    static void TwoQuickClicks(Control c)
    {
        var at = (IntPtr)((c.Height / 2 << 16) | (c.Width / 2));
        SendMessage(c.Handle, Down, (IntPtr)1, at);
        SendMessage(c.Handle, Up, IntPtr.Zero, at);
        SendMessage(c.Handle, DblClk, (IntPtr)1, at);
        SendMessage(c.Handle, Up, IntPtr.Zero, at);
    }

    static void Sta(Action body)
    {
        Exception? err = null;
        var t = new Thread(() => { try { body(); } catch (Exception e) { err = e; } });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (err != null) throw err;
    }

    [Fact]
    public void AQuickSecondClickOnAButtonIsAClick() => Sta(() =>
    {
        using var host = new Form { Location = new Point(-10000, -10000), StartPosition = FormStartPosition.Manual, ShowInTaskbar = false };
        var pill = new Pill("Go", PillStyle.Primary) { Size = new Size(80, 28) };
        host.Controls.Add(pill);
        host.Show();
        var clicks = 0;
        pill.Click += (_, _) => clicks++;
        TwoQuickClicks(pill);
        Assert.Equal(2, clicks);
    });

    [Fact]
    public void AQuickSecondClickOnAToggleFlipsItBack() => Sta(() =>
    {
        using var host = new Form { Location = new Point(-10000, -10000), StartPosition = FormStartPosition.Manual, ShowInTaskbar = false };
        var toggle = new Toggle("On") { Size = new Size(120, 24) };
        host.Controls.Add(toggle);
        host.Show();
        var before = toggle.Checked;
        var changes = 0;
        toggle.Click += (_, _) => changes++;
        TwoQuickClicks(toggle);
        Assert.Equal(2, changes);
        Assert.Equal(before, toggle.Checked);
    });
}
