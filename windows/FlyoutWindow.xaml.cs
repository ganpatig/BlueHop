using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace BlueHop;

public sealed record DeviceRow(string Glyph, string Name, string Detail, Visibility PillVisibility);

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
            foreach (var p in hub.Peers)
            {
                bool has = h != null && p.Has(h.Mac);
                var detail = (p.Playing ? "Playing" : "Ready") + " · " + p.PathName;
                if (h != null && !p.Headsets.ContainsKey(h.Mac)) detail = $"{h.Name} not paired with it";
                rows.Add(new(p.Plat == "android" ? "" : "", p.Name, detail, has ? Visibility.Visible : Visibility.Collapsed));
            }
            DeviceList.ItemsSource = rows;
            NoDevices.Text = hub.Peers.Count == 0 ? $"Install BlueHop on your phone or another PC and enter the pair code {s.Code}." : "";
            NoDevices.Visibility = hub.Peers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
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
