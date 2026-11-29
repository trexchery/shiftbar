namespace Shiftbar;

/// The fallback order as a list of the four CLIs: a switch to include each one, arrows to move it. Reads and writes the
/// saved text form (`DockSettings.ProviderOrder`, parsed by `ProviderSwitch.Order`): the included CLIs, in list order.
/// At least one CLI stays included, since an empty order would read back as the default (all four).
public sealed class ProviderOrderList : UserControl
{
    /// Every CLI the order can name, in the default order.
    public static readonly string[] Clis = [ProviderSwitch.Claude, .. ProviderCli.All];

    sealed record Item(string Id, Panel Row, Toggle Include, Label Name, Pill Up, Pill Down);

    readonly List<Item> _items = [];
    readonly Palette _pal = Palette.Current;
    readonly int _rowHeight = Ui.S(30);
    bool _loading;

    public event EventHandler? Changed;

    public ProviderOrderList()
    {
        foreach (var id in Clis) _items.Add(NewItem(id));
        Height = _rowHeight * _items.Count;
        Arrange();
    }

    /// The CLIs in list order, each with whether it is included.
    public IReadOnlyList<(string Id, bool Included)> Items => [.. _items.Select(i => (i.Id, i.Include.Checked))];

    /// The saved form: included CLIs in list order, comma-separated. Setting it puts the included CLIs first, in the
    /// saved order, then the left-out ones in the default order; unreadable text reads as the default order.
    public string Value
    {
        get => ProviderSwitch.Text(_items.Where(i => i.Include.Checked).Select(i => i.Id));
        set
        {
            var order = ProviderSwitch.Order(value);
            _loading = true;
            try
            {
                var sorted = _items.OrderBy(i => order.IndexOf(i.Id) is var at and >= 0 ? at : order.Count + Array.IndexOf(Clis, i.Id)).ToList();
                _items.Clear();
                _items.AddRange(sorted);
                foreach (var i in _items) i.Include.Checked = order.Contains(i.Id);
            }
            finally { _loading = false; }
            Arrange();
        }
    }

    /// Moves a CLI one place up (-1) or down (+1). False: it is already at that end.
    public bool Move(string id, int delta)
    {
        var at = _items.FindIndex(i => i.Id == id);
        var to = at + Math.Sign(delta);
        if (at < 0 || delta == 0 || to < 0 || to >= _items.Count) return false;
        (_items[at], _items[to]) = (_items[to], _items[at]);
        Arrange();
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// Includes or leaves out a CLI. False: it is the last one included, which stays.
    public bool SetIncluded(string id, bool included)
    {
        var item = _items.Single(i => i.Id == id);
        if (!included && item.Include.Checked && _items.Count(i => i.Include.Checked) == 1) return false;
        item.Include.Checked = included;
        return true;
    }

    Item NewItem(string id)
    {
        var row = new Panel { Height = _rowHeight, Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top };
        var include = new Toggle("") { Checked = true, Location = new Point(0, (_rowHeight - Ui.S(22)) / 2), AccessibleName = $"Include {ProviderCli.Title(id)}" };
        include.Width = Ui.S(42);
        var name = new Label { Text = ProviderCli.Title(id), AutoSize = true, Location = new Point(Ui.S(50), (_rowHeight - Ui.S(18)) / 2) };
        var up = new Pill("", PillStyle.Icon, Ui.Up) { AccessibleName = $"Move {ProviderCli.Title(id)} up", TabStop = false };
        var down = new Pill("", PillStyle.Icon, Ui.Down) { AccessibleName = $"Move {ProviderCli.Title(id)} down", TabStop = false };
        up.Click += (_, _) => Move(id, -1);
        down.Click += (_, _) => Move(id, +1);
        include.CheckedChanged += (_, _) =>
        {
            // The last included CLI cannot be switched off: an empty order would mean all four again.
            if (!_loading && !include.Checked && _items.All(i => !i.Include.Checked)) { include.Checked = true; return; }
            Arrange();
            if (!_loading) Changed?.Invoke(this, EventArgs.Empty);
        };
        row.Layout += (_, _) =>
        {
            down.Location = new Point(row.Width - down.Width, (_rowHeight - down.Height) / 2);
            up.Location = new Point(down.Left - up.Width - Ui.S(2), down.Top);
        };
        row.Controls.AddRange([include, name, up, down]);
        Controls.Add(row);
        return new(id, row, include, name, up, down);
    }

    /// Rows in list order, numbered among the included ones; a left-out CLI is greyed and has no number.
    void Arrange()
    {
        var n = 0;
        for (var k = 0; k < _items.Count; k++)
        {
            var i = _items[k];
            i.Row.SetBounds(0, k * _rowHeight, Width, _rowHeight);
            i.Name.Text = i.Include.Checked ? $"{++n}. {ProviderCli.Title(i.Id)}" : $"{ProviderCli.Title(i.Id)} (left out)";
            if (i.Include.Checked) i.Name.ResetForeColor(); else i.Name.ForeColor = _pal.Muted;
            i.Up.Visible = k > 0;
            i.Down.Visible = k < _items.Count - 1;
        }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        foreach (var i in _items) i.Row.Width = Width;
    }
}
