using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace BlueHop;

public sealed record PathChip(string Glyph, string Text, System.Windows.Media.Brush Brush, string Tip);

public sealed record DeviceRow(string Glyph, string Name, string Detail, Visibility PillVisibility, IReadOnlyList<PathChip>? Paths = null)
{
    public Visibility PathsVisibility => Paths is { Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;

    static readonly System.Windows.Media.Brush Ok = Frozen(0x6C, 0xCB, 0x5F), Off = Frozen(0x8A, 0x8A, 0x8A);
    static System.Windows.Media.Brush Frozen(byte r, byte g, byte b)
    {
        var br = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b)); br.Freeze(); return br;
    }

    public const string PhoneGlyph = "\uE8EA", PcGlyph = "\uE7F8";

    /// <summary>
    /// A check or a cross for each way this PC can reach the device right now. A way that is switched off (here or
    /// on that device) says "off" with a dash instead, so it doesn't look like something is broken.
    /// </summary>
    public static IReadOnlyList<PathChip> ChipsFor(Peer p, Settings s) => p.Paths.Select(x =>
    {
        bool offHere = !(x.name switch { "Bluetooth" => s.UseBluetooth, "Wi-Fi" => s.UseWifi, _ => s.UseInternet });
        bool offThere = x.name switch { "Bluetooth" => p.BluetoothOff, "Wi-Fi" => p.WifiOff, _ => p.InternetOff };
        if (offHere || offThere)
            return new PathChip("\uE738", x.name + " off", Off,
                offHere ? $"{x.name} is switched off in Settings on this PC" : $"{x.name} is switched off in BlueHop on {p.Name}");
        return new PathChip(x.ok ? "\uE73E" : "\uE711", x.name, x.ok ? Ok : Off,
            x.ok ? $"Reaching it over {x.name}" : $"Not reaching it over {x.name} right now");
    }).ToList();

    public static DeviceRow For(Peer p, Headset? h)
    {
        var detail = !p.Online ? "Can't reach it right now" : p.Call ? "On a call" : p.Playing ? "Playing" : "Ready";
        if (p.Online && h != null && p.Headsets.Count > 0 && !p.Headsets.ContainsKey(h.Mac)) detail = $"{h.Name} not paired with it";
        return new(p.Plat == "android" ? PhoneGlyph : PcGlyph, p.Name, detail,
            h != null && p.Has(h.Mac) ? Visibility.Visible : Visibility.Collapsed, null);
    }
}

/// <summary>The panel that opens from the taskbar icon, styled like Windows 11's quick settings flyouts.</summary>
public partial class FlyoutWindow : Window
{
    readonly Settings s;
    readonly Hub hub;
    readonly Action openSettings;
    bool updating;
    DateTime hiddenAt;

    public FlyoutWindow(Settings settings, Hub hub, Action openSettings)
    {
        s = settings; this.hub = hub; this.openSettings = openSettings;
        InitializeComponent();
        SourceInitialized += (_, _) => Win11.Style(new WindowInteropHelper(this).Handle, backdrop: Win11.Acrylic);
        Deactivated += (_, _) => { Hide(); hiddenAt = DateTime.UtcNow; };
        PreviewKeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) Hide(); };
    }

    /// <summary>Show above the notification area, or hide if it's open (a second click on the icon closes it).</summary>
    public void Toggle()
    {
        if (IsVisible || DateTime.UtcNow - hiddenAt < TimeSpan.FromMilliseconds(300)) { Hide(); return; }
        Refresh();
        Show();
        UpdateLayout();
        var wa = SystemParameters.WorkArea;
        Left = wa.Right - ActualWidth - 12;
        Top = wa.Bottom - ActualHeight - 12;
        Activate();
    }

    public void Refresh()
    {
        updating = true;
        try
        {
            var h = hub.Selected;
            var list = hub.LocalHeadsets;
            HeadsetName.Text = h?.Name ?? "No headphones";
            StatusText.Text = Describe(h);
            bool here = h?.Connected == true;
            HeroCircle.Background = (Brush)FindResource(here ? "AccentFillColorDefaultBrush" : "ControlFillColorSecondaryBrush");
            HeroGlyph.Foreground = (Brush)FindResource(here ? "TextOnAccentFillColorPrimaryBrush" : "TextFillColorPrimaryBrush");
            StatusDot.Fill = here ? new SolidColorBrush(Color.FromRgb(0x6C, 0xCB, 0x5F))
                : (Brush)FindResource("TextFillColorTertiaryBrush");
            MoveBtn.Visibility = here ? Visibility.Collapsed : Visibility.Visible;
            MoveBtn.IsEnabled = h != null && !hub.Busy;
            MoveText.Text = hub.Busy ? "Switching…" : "Use on this PC";
            DisconnectBtn.Visibility = here ? Visibility.Visible : Visibility.Collapsed;

            HeadsetPick.Visibility = list.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            HeadsetPick.ItemsSource = list;
            HeadsetPick.SelectedItem = list.FirstOrDefault(x => x.Mac == h?.Mac);

            var rows = new List<DeviceRow>
            {
                new("", s.Name + " (this PC)", here ? "Playing here" : hub.PlayingHere ? "Playing" : "Ready", here ? Visibility.Visible : Visibility.Collapsed)
            };
            foreach (var p in hub.AllPeers) rows.Add(DeviceRow.For(p, h) with { Paths = DeviceRow.ChipsFor(p, s) });
            DeviceList.ItemsSource = rows;
            NoDevices.Text = hub.AllPeers.Count == 0 ? $"Install BlueHop on your phone or another PC and type this PC's code {s.Code} there, or join their code in Settings." : "";
            NoDevices.Visibility = hub.AllPeers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            AutoToggle.IsChecked = s.Auto;
        }
        finally { updating = false; }
    }

    string Describe(Headset? h)
    {
        if (h == null) return "Pair headphones in Bluetooth settings";
        if (hub.Busy) return hub.Status;
        if (h.Connected) return "Connected to this PC";
        var o = hub.OwnerOf(h.Mac);
        return o != null ? $"Connected to {o.Name}" : "Not connected";
    }

    void Move_Click(object sender, RoutedEventArgs e) { _ = hub.Request(force: true); Refresh(); }
    void Disconnect_Click(object sender, RoutedEventArgs e) => _ = hub.Release();
    void Settings_Click(object sender, RoutedEventArgs e) { Hide(); openSettings(); }
    void Auto_Click(object sender, RoutedEventArgs e) { s.Auto = AutoToggle.IsChecked == true; s.Save(); }

    void HeadsetPick_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (updating || HeadsetPick.SelectedItem is not Headset h) return;
        s.HeadsetMac = h.Mac; s.Save(); Refresh();
    }
}
