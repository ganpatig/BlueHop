using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace BlueHop;

/// <summary>
/// The short notice after a switch (or a failed one): bottom right above the taskbar, fades out after a few seconds
/// and leaves nothing behind in the notification center. Clicking it runs its action (e.g. "take them back").
/// </summary>
public partial class ToastWindow : Window
{
    readonly DispatcherTimer hide = new() { Interval = TimeSpan.FromSeconds(4) };
    Action? action;

    public ToastWindow()
    {
        InitializeComponent();
        hide.Tick += (_, _) => { if (!IsMouseOver) FadeOut(); };
        MouseLeftButtonUp += (_, _) => { var a = action; action = null; FadeOut(); a?.Invoke(); };
        SourceInitialized += (_, _) => Win11.Style(new System.Windows.Interop.WindowInteropHelper(this).Handle, backdrop: 1);
    }

    /// <param name="ok">true: done (green check), false: didn't work (red cross), null: just so you know.</param>
    public void Show(string title, string body, bool? ok, Action? onClick)
    {
        action = onClick;
        TitleText.Text = title;
        BodyText.Text = body;
        BodyText.Visibility = string.IsNullOrEmpty(body) ? Visibility.Collapsed : Visibility.Visible;
        Glyph.Text = ok switch { true => "", false => "", _ => "" };
        Badge.Background = new SolidColorBrush(ok switch
        {
            true => Color.FromRgb(0x10, 0x89, 0x3E),
            false => Color.FromRgb(0xC4, 0x2B, 0x1C),
            _ => Color.FromRgb(0x00, 0x5F, 0xB8),
        });
        if (!IsVisible) base.Show();
        UpdateLayout();
        var wa = SystemParameters.WorkArea;
        Left = wa.Right - ActualWidth - 12;
        Top = wa.Bottom - ActualHeight - 12;
        BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(150)));
        hide.Stop(); hide.Start();
    }

    void FadeOut()
    {
        hide.Stop();
        var a = new DoubleAnimation(0, TimeSpan.FromMilliseconds(250));
        a.Completed += (_, _) => { if (Opacity == 0) Hide(); };
        BeginAnimation(OpacityProperty, a);
    }

    protected override void OnMouseLeave(MouseEventArgs e) { base.OnMouseLeave(e); if (!hide.IsEnabled) hide.Start(); }
}
