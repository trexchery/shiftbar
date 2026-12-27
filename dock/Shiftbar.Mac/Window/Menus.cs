using static Shiftbar.Mac.ObjC;

namespace Shiftbar.Mac;

/// A line of a menu. Without something to do and without a menu of its own it is greyed, as a heading. Null in a list: a line between.
internal sealed record Entry(string Text, Action? Do = null)
{
    public bool On { get; init; }
    public IReadOnlyList<Entry?>? Inside { get; init; }
}

/// A native menu and what its lines do, for as long as it is kept.
internal sealed class Menu
{
    public nint Id { get; }
    readonly List<nint> _targets = [];

    public Menu(IEnumerable<Entry?> entries) => Id = Made("", entries);

    nint Made(string title, IEnumerable<Entry?> entries)
    {
        var menu = Do(Alloc("NSMenu"), "initWithTitle:", NS.Str(title));
        foreach (var e in entries)
        {
            if (e == null)
            {
                Do(menu, "addItem:", Do(Class("NSMenuItem"), "separatorItem"));
                continue;
            }
            var item = Do(Alloc("NSMenuItem"), "initWithTitle:action:keyEquivalent:", NS.Str(e.Text), e.Do != null ? Sel("go:") : 0, NS.Str(""));
            if (e.Do is { } act)
            {
                var target = NS.Target(_ => act());
                _targets.Add(target);
                Do(item, "setTarget:", target);
            }
            if (e.On) Do(item, "setState:", 1);
            if (e.Inside is { } inside)
            {
                var sub = Made(e.Text, inside);
                Do(item, "setSubmenu:", sub);
                Drop(sub);
            }
            Do(menu, "addItem:", item);
            Drop(item);
        }
        return menu;
    }

    /// Opens at the pointer, and comes back once it is closed.
    public void AtMouse() => Do(Id, "popUpMenuPositioningItem:atLocation:inView:", 0, At(Class("NSEvent"), "mouseLocation"), 0);

    /// Its lines may be on their way to be told, so they go when the run loop comes round.
    public void End()
    {
        foreach (var t in _targets)
        {
            Untie(t);
            Do(t, "autorelease");
        }
        _targets.Clear();
        Do(Id, "autorelease");
    }
}

/// The item in the menu bar: its sign, its title and its menu, which the right button opens.
internal sealed class StatusItem
{
    public nint Id { get; }
    Menu? _menu;
    string? _title;

    public StatusItem(string? picture)
    {
        Id = Keep(Do(Do(Class("NSStatusBar"), "systemStatusBar"), "statusItemWithLength:", -1.0));
        if (picture == null || !File.Exists(picture)) return;
        var image = Do(Alloc("NSImage"), "initWithContentsOfFile:", NS.Str(picture));
        if (image == 0) return;
        Do(image, "setSize:", new Size(20, 20));
        Do(Button, "setImage:", image);
        Do(Button, "setImagePosition:", 2); // left of the title
        Drop(image);
    }

    nint Button => Do(Id, "button");

    public string Title
    {
        get => _title ?? "";
        set { if (_title != value) Do(Button, "setTitle:", NS.Str(_title = value)); }
    }

    public void Show(IEnumerable<Entry?> entries)
    {
        var old = _menu;
        _menu = new(entries);
        old?.End();
    }

    public void Hide() => Do(Id, "setVisible:", false);

    /// Under the item, as the system would place it.
    public void OpenMenu()
    {
        if (_menu == null) return;
        Do(Id, "setMenu:", _menu.Id);
        Do(Button, "performClick:", 0);
        Do(Id, "setMenu:", 0); // the next click is the panel's again
    }
}
