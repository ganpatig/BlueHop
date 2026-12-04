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
    Drawing.Icon? iconOn, iconOff;
    bool lastDark;

    public void Start(bool firstRunUi, EventWaitHandle showSignal, bool openFlyout = false)
    {
        s = Settings.Load();
        hub = new Hub(s);
        flyout = new FlyoutWindow(s, hub, OpenSettings);
        BuildIcons();
        icon = new Forms.NotifyIcon { Icon = iconOff, Visible = true, Text = "BlueHop" };
        icon.MouseUp += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) flyout.Toggle();
            else if (e.Button == Forms.MouseButtons.Right) ShowMenu();
        };
        icon.BalloonTipClicked += (_, _) => { var a = toastAction; toastAction = null; if (a != null) a(); else flyout.Toggle(); };
        hub.Changed += () => Dispatcher.BeginInvoke(Refresh);
        hub.Notify += (t, b, a) => Dispatcher.BeginInvoke(() => { toastAction = a; icon.ShowBalloonTip(5000, t, b, Forms.ToolTipIcon.None); });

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
        var connected = hub.Selected?.Connected == true;
        icon.Icon = connected ? iconOn : iconOff;
        var t = "BlueHop\n" + hub.Status;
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
    void BuildIcons()
    {
        lastDark = Theme.TaskbarDark;
        var fg = lastDark ? Drawing.Color.White : Drawing.Color.Black;
        iconOff = Glyph(fg, null);
        iconOn = Glyph(fg, Drawing.Color.FromArgb(0x4C, 0xC2, 0xFF));
    }

    static Drawing.Icon Glyph(Drawing.Color fg, Drawing.Color? dot)
    {
        int size = (int)Math.Round(16 * Forms.Screen.PrimaryScreen!.Bounds.Width / (double)SystemParameters.PrimaryScreenWidth);
        size = Math.Clamp(size, 16, 64);
        using var bmp = new Drawing.Bitmap(size, size);
        using (var g = Drawing.Graphics.FromImage(bmp))
        {
            g.TextRenderingHint = Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var font = new Drawing.Font("Segoe Fluent Icons", size * 0.78f, Drawing.GraphicsUnit.Pixel);
            using var brush = new Drawing.SolidBrush(fg);
            var sf = new Drawing.StringFormat { Alignment = Drawing.StringAlignment.Center, LineAlignment = Drawing.StringAlignment.Center };
            g.DrawString("", font, brush, new Drawing.RectangleF(0, 0, size, size), sf);
            if (dot is { } c)
            {
                float d = size * 0.42f;
                using var b = new Drawing.SolidBrush(c);
                g.FillEllipse(b, size - d, size - d, d, d);
            }
        }
        return Drawing.Icon.FromHandle(bmp.GetHicon());
    }
}
