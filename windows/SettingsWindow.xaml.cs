using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;

namespace BlueHop;

public partial class SettingsWindow : Window
{
    readonly Settings s;
    readonly Hub hub;
    readonly Action quit;
    bool updating;

    public SettingsWindow(Settings settings, Hub hub, Action quit)
    {
        s = settings; this.hub = hub; this.quit = quit;
        InitializeComponent();
        SourceInitialized += (_, _) => Win11.Style(new WindowInteropHelper(this).Handle, backdrop: Win11.Mica);
        VersionText.Text = $"BlueHop {typeof(App).Assembly.GetName().Version?.ToString(3)}";
        CodeBox.Text = s.Code;
        NameBox.Text = s.Name;
        StartupToggle.IsChecked = AutoStart.Enabled;
        RefreshFirewall();
        Refresh();
    }

    public void Refresh()
    {
        updating = true;
        try
        {
            var list = hub.LocalHeadsets;
            var h = hub.Selected;
            HeadsetBox.ItemsSource = list;
            HeadsetBox.SelectedItem = list.FirstOrDefault(x => x.Mac == h?.Mac);
            HeadsetBox.IsEnabled = list.Count > 0;
            AutoToggle.IsChecked = s.Auto;
            var peers = hub.Peers;
            DeviceList.ItemsSource = peers.Select(p => new DeviceRow(
                p.Plat == "android" ? "" : "", p.Name,
                (p.Plat == "android" ? "Android" : "Windows") + " · via " + p.PathName + (p.Playing ? " · Playing" : ""),
                h != null && p.Has(h.Mac) ? Visibility.Visible : Visibility.Collapsed)).ToList();
            DevicesCaption.Text = peers.Count == 0
                ? "None found yet. Make sure they're on the same Wi-Fi and use the same pair code."
                : $"{peers.Count} device{(peers.Count == 1 ? "" : "s")} using your pair code";
            Welcome.Visibility = peers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            WifiToggle.IsChecked = s.UseWifi;
            WifiCaption.Text = "The fastest way, used whenever your devices share a network." +
                (new[] { s.UseWifi, s.UseBluetooth, s.UseInternet }.Count(x => x) == 1 ? " Keep at least one way on." : "");
            BleToggle.IsChecked = s.UseBluetooth;
            NetToggle.IsChecked = s.UseInternet;
            BleCaption.Text = "Talk to nearby devices directly when they're not on the same network. " + hub.BluetoothState switch
            {
                "On" => "Working.",
                "Send only" => "This PC's Bluetooth can send but not receive, so it reaches your phone but your phone can't reach it this way.",
                "Not supported" => "This PC's Bluetooth doesn't support it.",
                "Off" => "",
                var x => x + ".",
            };
            NetCaption.Text = "Reach your devices on any network through an end-to-end encrypted relay (ntfy). " + hub.InternetState switch
            {
                "Online" => "Connected.",
                "Off" => "",
                "Connecting" => "Connecting…",
                _ => "No internet right now.",
            };
        }
        finally { updating = false; }
    }

    void RefreshFirewall()
    {
        bool ok = Firewall.RuleExists();
        FirewallBtn.Visibility = ok ? Visibility.Collapsed : Visibility.Visible;
        FirewallOk.Visibility = ok ? Visibility.Visible : Visibility.Collapsed;
        FirewallCaption.Text = ok
            ? "Your other devices can reach this PC on your local network"
            : "Allow BlueHop through Windows Firewall so your other devices can reach it (local network only)";
    }

    void Headset_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (updating || HeadsetBox.SelectedItem is not Headset h) return;
        s.HeadsetMac = h.Mac; s.Save(); hub.Touch();
    }

    void Auto_Click(object sender, RoutedEventArgs e) { s.Auto = AutoToggle.IsChecked == true; s.Save(); hub.Touch(); }
    // At least one way has to stay on, or the devices can't reach each other at all.
    void SetPath(Action<bool> set, bool on)
    {
        set(on);
        if (!s.UseWifi && !s.UseBluetooth && !s.UseInternet) set(true);
        s.Save(); hub.PathsChanged(); Refresh();
    }
    void Wifi_Click(object sender, RoutedEventArgs e) => SetPath(v => s.UseWifi = v, WifiToggle.IsChecked == true);
    void Ble_Click(object sender, RoutedEventArgs e) => SetPath(v => s.UseBluetooth = v, BleToggle.IsChecked == true);
    void Net_Click(object sender, RoutedEventArgs e) => SetPath(v => s.UseInternet = v, NetToggle.IsChecked == true);
    void Startup_Click(object sender, RoutedEventArgs e) => AutoStart.Enabled = StartupToggle.IsChecked == true;

    void Code_Key(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) Code_Commit(sender, e); }
    void Code_Commit(object sender, RoutedEventArgs e)
    {
        var c = CodeBox.Text.Trim().ToUpperInvariant();
        if (Net.NormalizeCode(c).Length < 6) { CodeBox.Text = s.Code; return; }
        if (Net.NormalizeCode(c) == Net.NormalizeCode(s.Code)) return;
        s.Code = c; s.Save(); hub.CodeChanged();
    }

    void NewCode_Click(object sender, RoutedEventArgs e)
    {
        var r = MessageBox.Show(this, "Your other devices will stop switching with this PC until you enter the new code on them too.",
            "Make a new pair code?", MessageBoxButton.OKCancel, MessageBoxImage.None);
        if (r != MessageBoxResult.OK) return;
        CodeBox.Text = Settings.NewCode();
        Code_Commit(sender, e);
    }

    void Copy_Click(object sender, RoutedEventArgs e) { try { Clipboard.SetText(s.Code); } catch { } }

    void Name_Key(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) Name_Commit(sender, e); }
    void Name_Commit(object sender, RoutedEventArgs e)
    {
        var n = string.IsNullOrWhiteSpace(NameBox.Text) ? Environment.MachineName : NameBox.Text.Trim();
        if (n == s.Name) return;
        s.Name = n; s.Save(); hub.Touch();
    }

    async void Firewall_Click(object sender, RoutedEventArgs e)
    {
        FirewallBtn.IsEnabled = false;
        await Task.Run(Firewall.AddRule);
        FirewallBtn.IsEnabled = true;
        RefreshFirewall();
    }

    void Bluetooth_Click(object sender, RoutedEventArgs e) => Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true });
    void Log_Click(object sender, RoutedEventArgs e) => Process.Start(new ProcessStartInfo(Log.Dir) { UseShellExecute = true });
    void Quit_Click(object sender, RoutedEventArgs e) => quit();
}
