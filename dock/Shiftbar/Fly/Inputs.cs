using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;

namespace Shiftbar.Fly;

/// Text boxes, drop-downs and number boxes in the palette (WPF's own are always light), flat with a hairline border.
internal static class Inputs
{
    public const double Height = 24; // the WinForms boxes' height at 9 pt

    static string Hex(Brush b) => b is SolidColorBrush s ? $"#{s.Color.A:X2}{s.Color.R:X2}{s.Color.G:X2}{s.Color.B:X2}" : "#00000000";

    static readonly Dictionary<(bool Dark, string Kind), ControlTemplate> Templates = [];

    static ControlTemplate Template(string kind)
    {
        var look = Look.Current;
        if (Templates.TryGetValue((look.IsDark, kind), out var t)) return t;
        var edge = look.IsDark ? Hex(look.Faint) : "#646464"; // the WinForms boxes' edge, light theme
        var focus = Hex(look.Live);
        var xaml = kind switch
        {
            "text" => $$"""
                <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="TextBox">
                  <Border x:Name="Edge" Background="{TemplateBinding Background}" BorderBrush="{{edge}}" BorderThickness="1" CornerRadius="0">
                    <Grid>
                      <TextBlock x:Name="Hint" Text="{TemplateBinding Tag}" Foreground="{{Hex(look.Muted)}}" Margin="3,0,0,0" VerticalAlignment="Center" Visibility="Collapsed" IsHitTestVisible="False"/>
                      <ScrollViewer x:Name="PART_ContentHost" Margin="0,0,2,0" VerticalAlignment="Center" Focusable="False" HorizontalScrollBarVisibility="Hidden" VerticalScrollBarVisibility="Hidden"/>
                    </Grid>
                  </Border>
                  <ControlTemplate.Triggers>
                    <Trigger Property="Text" Value=""><Setter TargetName="Hint" Property="Visibility" Value="Visible"/></Trigger>
                    <Trigger Property="IsKeyboardFocused" Value="True"><Setter TargetName="Edge" Property="BorderBrush" Value="{{focus}}"/></Trigger>
                  </ControlTemplate.Triggers>
                </ControlTemplate>
                """,
            "combo" => $$"""
                <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="ComboBox">
                  <Grid>
                    <ToggleButton x:Name="Toggle" Focusable="False" ClickMode="Press" IsChecked="{Binding IsDropDownOpen, Mode=TwoWay, RelativeSource={RelativeSource TemplatedParent} }">
                      <ToggleButton.Template>
                        <ControlTemplate TargetType="ToggleButton">
                          <Border x:Name="Edge" Background="{{Hex(look.Card)}}" BorderBrush="{{edge}}" BorderThickness="1" CornerRadius="0">
                            <TextBlock Text="&#xE70D;" FontFamily="{{Ink.IconFamily.Source}}" FontSize="9" Foreground="{{Hex(look.Muted)}}" HorizontalAlignment="Right" VerticalAlignment="Center" Margin="0,0,8,0"/>
                          </Border>
                          <ControlTemplate.Triggers>
                            <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="Edge" Property="BorderBrush" Value="{{Hex(look.Muted)}}"/></Trigger>
                          </ControlTemplate.Triggers>
                        </ControlTemplate>
                      </ToggleButton.Template>
                    </ToggleButton>
                    <ContentPresenter Content="{TemplateBinding SelectionBoxItem}" ContentTemplate="{TemplateBinding SelectionBoxItemTemplate}" ContentStringFormat="{TemplateBinding SelectionBoxItemStringFormat}" Margin="8,0,24,0" VerticalAlignment="Center" IsHitTestVisible="False"/>
                    <Popup x:Name="PART_Popup" IsOpen="{TemplateBinding IsDropDownOpen}" Placement="Bottom" AllowsTransparency="True" Focusable="False" PopupAnimation="None">
                      <Border Background="{{Hex(look.Popup)}}" BorderBrush="{{Hex(look.Border)}}" BorderThickness="1" CornerRadius="4" Padding="2" MinWidth="{Binding ActualWidth, RelativeSource={RelativeSource TemplatedParent} }">
                        <ScrollViewer MaxHeight="240" VerticalScrollBarVisibility="Auto"><ItemsPresenter/></ScrollViewer>
                      </Border>
                    </Popup>
                  </Grid>
                  <ControlTemplate.Triggers>
                    <Trigger Property="IsEnabled" Value="False"><Setter Property="Opacity" Value="0.55"/></Trigger>
                  </ControlTemplate.Triggers>
                </ControlTemplate>
                """,
            _ => $$"""
                <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="ComboBoxItem">
                  <Border x:Name="Back" Background="Transparent" CornerRadius="3" Padding="8,4,8,4">
                    <ContentPresenter/>
                  </Border>
                  <ControlTemplate.Triggers>
                    <Trigger Property="IsHighlighted" Value="True"><Setter TargetName="Back" Property="Background" Value="{{(look.IsDark ? "#FF3C3C3C" : "#FFEAEAEA")}}"/></Trigger>
                  </ControlTemplate.Triggers>
                </ControlTemplate>
                """,
        };
        t = (ControlTemplate)XamlReader.Parse(xaml);
        return Templates[(look.IsDark, kind)] = t;
    }

    public static TextBox Text(string placeholder = "")
    {
        var look = Look.Current;
        return new TextBox
        {
            Template = Template("text"),
            Tag = placeholder,
            Height = Height,
            Background = look.Card,
            Foreground = look.Text,
            CaretBrush = look.Text,
            SelectionBrush = look.Live,
            FontFamily = Ink.TextFamily,
            FontSize = Ink.Pt(9),
            VerticalContentAlignment = VerticalAlignment.Center,
        };
    }

    public static ComboBox Combo()
    {
        var look = Look.Current;
        var itemStyle = new Style(typeof(ComboBoxItem));
        itemStyle.Setters.Add(new Setter(Control.TemplateProperty, Template("item")));
        itemStyle.Setters.Add(new Setter(Control.ForegroundProperty, look.Text));
        return new ComboBox
        {
            Template = Template("combo"),
            ItemContainerStyle = itemStyle,
            Height = Height,
            Foreground = look.Text,
            FontFamily = Ink.TextFamily,
            FontSize = Ink.Pt(9),
        };
    }
}

/// A whole number between Minimum and Maximum: typed, or stepped with the arrows, the wheel or Up/Down.
internal sealed class NumberBox : Grid
{
    readonly TextBox _box;
    decimal _value;
    public decimal Minimum { get; init; }
    public decimal Maximum { get; init; } = 100;

    public NumberBox()
    {
        Height = Inputs.Height;
        _box = Inputs.Text();
        _box.Padding = new Thickness(0, 0, 18, 0);
        Children.Add(_box);
        var arrows = new StackPanel { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 3, 0) };
        arrows.Children.Add(Arrow(Ui.Up, +1));
        arrows.Children.Add(Arrow(Ui.Down, -1));
        Children.Add(arrows);
        _box.Text = "0";
        _box.LostKeyboardFocus += (_, _) => Commit();
        _box.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Up) { Value += 1; e.Handled = true; }
            else if (e.Key == Key.Down) { Value -= 1; e.Handled = true; }
            else if (e.Key == Key.Enter) Commit();
        };
        _box.PreviewTextInput += (_, e) => e.Handled = !e.Text.All(char.IsDigit);
        MouseWheel += (_, e) => { Value += Math.Sign(e.Delta); e.Handled = true; };
    }

    FrameworkElement Arrow(string glyph, int step)
    {
        var look = Look.Current;
        var t = new TextBlock
        {
            Text = glyph, FontFamily = Ink.IconFamily, FontSize = 7, Foreground = look.Muted, Width = 14, Height = 9,
            TextAlignment = TextAlignment.Center, Background = Brushes.Transparent, Cursor = Cursors.Hand,
        };
        t.MouseLeftButtonDown += (_, e) => { Value += step; e.Handled = true; };
        return t;
    }

    void Commit()
    {
        if (decimal.TryParse(_box.Text, out var v)) Value = v;
        else _box.Text = _value.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    public decimal Value
    {
        get { Commit(); return _value; }
        set
        {
            _value = Math.Clamp(Math.Round(value), Minimum, Maximum);
            var text = _value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (_box.Text != text) _box.Text = text;
        }
    }
}
