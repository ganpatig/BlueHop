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
        CodeText.Text = s.Code;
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
            var peers = hub.AllPeers;
            DeviceList.ItemsSource = peers.Select(p => DeviceRow.For(p, h) with { Paths = DeviceRow.ChipsFor(p, s) }).ToList();
            int online = peers.Count(p => p.Online);
            DevicesCaption.Text = peers.Count == 0
                ? "None found yet. Install BlueHop on your other devices and give them this pair code."
                : $"{online} of {peers.Count} device{(peers.Count == 1 ? "" : "s")} reachable right now";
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
                "Limit" => $"The free relay's daily message limit is used up; it's back at {hub.RelayBlockedUntil.ToLocalTime():HH:mm}. Bluetooth and Wi-Fi keep working.",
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

    void Code_Key(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) Join_Click(sender, e); }

    void Join_Click(object sender, RoutedEventArgs e)
    {
        var c = CodeBox.Text.Trim().ToUpperInvariant();
        if (Net.NormalizeCode(c).Length < 6) { JoinCaption.Text = "That code is too short. Pair codes look like K7Q2-M9XP."; return; }
        if (Net.NormalizeCode(c) == Net.NormalizeCode(s.Code)) { JoinCaption.Text = "That's already this PC's code."; return; }
        SetCode(c);
        CodeBox.Text = "";
        JoinCaption.Text = $"Joined {c}. Your other devices with this code show up under Your devices within a few seconds.";
    }

    void SetCode(string c)
    {
        s.Code = c; s.Save(); hub.CodeChanged();
        CodeText.Text = c;
    }

    void NewCode_Click(object sender, RoutedEventArgs e)
    {
        var r = MessageBox.Show(this, "Your other devices will stop switching with this PC until you enter the new code on them too.",
            "Make a new pair code?", MessageBoxButton.OKCancel, MessageBoxImage.None);
        if (r != MessageBoxResult.OK) return;
        SetCode(Settings.NewCode());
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
