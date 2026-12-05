using System.Windows;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace BlueHop;

public partial class App : Application
{
    Settings s = null!;
    Hub hub = null!;
    Forms.NotifyIcon icon = null!;
    FlyoutWindow flyout = null!;
    SettingsWindow? settingsWin;
    Action? toastAction;
    ToastWindow? toast;
    bool lastDark;

    public void Start(bool firstRunUi, EventWaitHandle showSignal, bool openFlyout = false)
    {
        s = Settings.Load();
        hub = new Hub(s);
        flyout = new FlyoutWindow(s, hub, OpenSettings);
        BuildIcons();
        icon = new Forms.NotifyIcon { Icon = icons[TrayState.Idle], Visible = true, Text = "BlueHop" };
        icon.MouseUp += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) flyout.Toggle();
            else if (e.Button == Forms.MouseButtons.Right) ShowMenu();
        };
        icon.BalloonTipClicked += (_, _) => { var a = toastAction; toastAction = null; if (a != null) a(); else flyout.Toggle(); };
        hub.Changed += () => Dispatcher.BeginInvoke(Refresh);
        // Short notices pop up above the taskbar and go away on their own (nothing piles up in the notification center).
        hub.Notify += (t, b, ok, a) => Dispatcher.BeginInvoke(() => (toast ??= new ToastWindow()).Show(t, b, ok, a));

        // A second launch (Start menu, desktop shortcut) opens the settings of the running copy.
        new Thread(() => { while (showSignal.WaitOne()) Dispatcher.BeginInvoke(OpenSettings); }) { IsBackground = true }.Start();

        if (!s.FirewallAsked)
        {
            s.FirewallAsked = true; s.Save();
            if (!AutoStart.Enabled) AutoStart.Enabled = true;
            OpenSettings();
        }
        else if (firstRunUi) OpenSettings();
        // A newer copy started from another folder: start that one with Windows from now on.
        if (AutoStart.Enabled) AutoStart.Enabled = true;
        if (openFlyout) Dispatcher.BeginInvoke(() => flyout.Toggle(), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    void Refresh()
    {
        if (Theme.TaskbarDark != lastDark) { BuildIcons(); }
        var state = CurrentState(out var tip);
        icon.Icon = icons[state];
        var t = "BlueHop: " + tip;
        icon.Text = t.Length > 127 ? t[..127] : t;
        if (flyout.IsVisible) flyout.Refresh();
        settingsWin?.Refresh();
    }

    void OpenSettings()
    {
        if (settingsWin == null)
        {
            settingsWin = new SettingsWindow(s, hub, Quit);
            settingsWin.Closed += (_, _) => settingsWin = null;
            settingsWin.Show();
        }
        if (settingsWin.WindowState == WindowState.Minimized) settingsWin.WindowState = WindowState.Normal;
        settingsWin.Activate();
    }

    void ShowMenu()
    {
        var m = new System.Windows.Controls.ContextMenu();
        var h = hub.Selected;
        if (h != null)
        {
            var move = new System.Windows.Controls.MenuItem { Header = h.Connected ? $"Disconnect {h.Name}" : $"Use {h.Name} on this PC" };
            move.Click += (_, _) => { if (h.Connected) _ = hub.Release(); else _ = hub.Request(force: true); };
            m.Items.Add(move);
        }
        var auto = new System.Windows.Controls.MenuItem { Header = "Switch automatically", IsCheckable = true, IsChecked = s.Auto };
        auto.Click += (_, _) => { s.Auto = auto.IsChecked; s.Save(); hub.Touch(); };
        m.Items.Add(auto);
        m.Items.Add(new System.Windows.Controls.Separator());
        var set = new System.Windows.Controls.MenuItem { Header = "Settings" };
        set.Click += (_, _) => OpenSettings();
        m.Items.Add(set);
        var quit = new System.Windows.Controls.MenuItem { Header = "Quit BlueHop" };
        quit.Click += (_, _) => Quit();
        m.Items.Add(quit);
        m.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        m.IsOpen = true;
        // Context menus need a foreground window to close when clicking elsewhere.
        var src = System.Windows.Interop.HwndSource.FromVisual(m) as System.Windows.Interop.HwndSource;
        if (src != null) SetForegroundWindow(src.Handle);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);

    void Quit()
    {
        icon.Visible = false;
        icon.Dispose();
        hub.Dispose();
        Shutdown();
    }

    /// <summary>Tray icon: the Segoe Fluent headphone glyph in the taskbar's text colour, with an accent dot when connected here.</summary>
    /// <summary>What the tray icon shows, readable without opening anything.</summary>
    internal enum TrayState { Here, Elsewhere, Switching, Alone, Idle }
    internal readonly Dictionary<TrayState, Drawing.Icon> icons = new();

    internal void BuildIcons()
    {
        lastDark = Theme.TaskbarDark;
        foreach (var i in icons.Values) i.Dispose();
        icons.Clear();
        var fg = lastDark ? Drawing.Color.White : Drawing.Color.Black;
        var dim = Drawing.Color.FromArgb(150, fg);
        const string Headphones = "\uE7F6", Sync = "\uE895", Check = "\uE73E", Arrow = "\uE72A", Bang = "!";
        // Here: headphones + green check. On another device: faded headphones + blue arrow (they went over there).
        // Switching: sync arrows in amber. Can't reach your other devices: faded headphones + red "!". Nothing: faded.
        icons[TrayState.Here] = Glyph(Headphones, fg, Drawing.Color.FromArgb(0x10, 0x9E, 0x4A), Check);
        icons[TrayState.Elsewhere] = Glyph(Headphones, dim, Drawing.Color.FromArgb(0x00, 0x78, 0xD4), Arrow);
        icons[TrayState.Switching] = Glyph(Sync, Drawing.Color.FromArgb(0xFF, 0xB9, 0x00), null, null);
        icons[TrayState.Alone] = Glyph(Headphones, dim, Drawing.Color.FromArgb(0xD1, 0x34, 0x38), Bang);
        icons[TrayState.Idle] = Glyph(Headphones, dim, null, null);
    }

    TrayState CurrentState(out string tip)
    {
        var h = hub.Selected;
        var name = h?.Name ?? "Headphones";
        bool someoneKnown = hub.AllPeers.Count > 0, someoneHere = hub.Peers.Count > 0;
        var auto = s.Auto ? "" : "\nAutomatic switching is off";
        if (h == null) { tip = "No headphones paired with this PC"; return TrayState.Idle; }
        if (hub.Busy) { tip = $"Switching {name}…"; return TrayState.Switching; }
        if (h.Connected) { tip = $"{name}: on this PC" + auto; return TrayState.Here; }
        if (hub.OwnerOf(h.Mac) is { } o) { tip = $"{name}: on {o.Name}" + auto; return TrayState.Elsewhere; }
        if (someoneKnown && !someoneHere) { tip = $"{name}: not connected\nCan't reach your other devices"; return TrayState.Alone; }
        tip = $"{name}: not connected" + auto;
        return TrayState.Idle;
    }

    static Drawing.Icon Glyph(string glyph, Drawing.Color fg, Drawing.Color? badge, string? badgeGlyph)
    {
        int size = (int)Math.Round(16 * Forms.Screen.PrimaryScreen!.Bounds.Width / (double)SystemParameters.PrimaryScreenWidth);
        size = Math.Clamp(size, 16, 64);
        using var bmp = new Drawing.Bitmap(size, size);
        using (var g = Drawing.Graphics.FromImage(bmp))
        {
            g.TextRenderingHint = Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            var sf = new Drawing.StringFormat { Alignment = Drawing.StringAlignment.Center, LineAlignment = Drawing.StringAlignment.Center };
            using (var font = new Drawing.Font("Segoe Fluent Icons", size * 0.78f, Drawing.GraphicsUnit.Pixel))
            using (var brush = new Drawing.SolidBrush(fg))
                g.DrawString(glyph, font, brush, new Drawing.RectangleF(0, 0, size, size), sf);
            if (badge is { } c)
            {
                float d = size * 0.56f;
                var r = new Drawing.RectangleF(size - d, size - d, d, d);
                using (var b = new Drawing.SolidBrush(c)) g.FillEllipse(b, r);
                if (badgeGlyph != null)
                {
                    bool text = badgeGlyph == "!";
                    using var bf = text ? new Drawing.Font("Segoe UI", d * 0.78f, Drawing.FontStyle.Bold, Drawing.GraphicsUnit.Pixel)
                                        : new Drawing.Font("Segoe Fluent Icons", d * 0.62f, Drawing.GraphicsUnit.Pixel);
                    g.DrawString(badgeGlyph, bf, Drawing.Brushes.White, r, sf);
                }
            }
        }
        return Drawing.Icon.FromHandle(bmp.GetHicon());
    }
}
