using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace FloatingTxtReader;

public partial class TrayMenu : ContextMenu
{
    private const int PopupActivationRetryLimit = 3;
    private HwndSource? _popupSource;
    private Rect? _lastBounds;

    public TrayMenu()
    {
        InitializeComponent();
        Opened += (_, _) =>
        {
            UpdateLastBounds();
        };
        Closed += (_, _) =>
        {
            SettingsItem.IsSubmenuOpen = false;
            ReleasePopupHook();
        };
        AddHandler(Keyboard.PreviewKeyDownEvent, new System.Windows.Input.KeyEventHandler((_, e) =>
        {
            if (e.Key != Key.Escape) return;
            Close();
            e.Handled = true;
        }), true);
        SettingsItem.SubmenuOpened += (_, _) =>
        {
            var popup = SettingsItem.Template.FindName("PART_Popup", SettingsItem) as Popup;
            var surface = SettingsItem.Template.FindName("SubmenuSurface", SettingsItem) as Border;
            if (popup is null || surface is null) return;
            popup.PlacementTarget = this;
            popup.VerticalOffset = SettingsItem.TranslatePoint(new System.Windows.Point(), this).Y - surface.Padding.Top;
        };
    }

    internal void OpenFromTray()
    {
        Close();
        IsOpen = true;
        ActivatePopup(0);
    }

    private void UpdateLastBounds()
    {
        if (!IsOpen) return;
        if (ActualWidth <= 0 || ActualHeight <= 0)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(UpdateLastBounds));
            return;
        }

        try
        {
            _lastBounds = new Rect(PointToScreen(new Point()), PointToScreen(new Point(ActualWidth, ActualHeight)));
        }
        catch (InvalidOperationException)
        {
            // The popup can be between native handle creation and visual attachment.
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(UpdateLastBounds));
        }
    }

    private void ActivatePopup(int attempt)
    {
        if (!IsOpen) return;

        var source = PresentationSource.FromVisual(this) as HwndSource;
        if (source is null)
        {
            RetryPopupActivation(attempt);
            return;
        }

        if (!ReferenceEquals(_popupSource, source))
        {
            ReleasePopupHook();
            _popupSource = source;
            _popupSource.AddHook(PopupMessageHook);
        }

        if (GetForegroundWindow() != source.Handle && !SetForegroundWindow(source.Handle))
        {
            RetryPopupActivation(attempt);
            return;
        }

        SetFocus(source.Handle);
        Focus();
        Keyboard.Focus(this);
    }

    private void RetryPopupActivation(int attempt)
    {
        if (attempt >= PopupActivationRetryLimit)
        {
            Close();
            return;
        }

        var retry = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(15) };
        retry.Tick += (_, _) =>
        {
            retry.Stop();
            ActivatePopup(attempt + 1);
        };
        retry.Start();
    }

    internal void ShowSettingsWindow(Window window, bool modal = false)
    {
        var cursor = System.Windows.Forms.Cursor.Position;
        var anchor = _lastBounds ?? new Rect(cursor.X, cursor.Y, 0, 0);
        var screen = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point((int)anchor.Left, (int)anchor.Top)).WorkingArea;
        var workArea = new Rect(screen.X, screen.Y, screen.Width, screen.Height);
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        var handle = new WindowInteropHelper(window).EnsureHandle();
        const uint positionOnly = 0x0001 | 0x0004 | 0x0010; // No resizing, Z-order change or activation.
        // Move to the menu's monitor before WPF measures the dialog at that monitor's DPI.
        SetWindowPos(handle, IntPtr.Zero, (int)anchor.Left, (int)anchor.Top, 0, 0, positionOnly);
        window.MaxHeight = screen.Height / VisualTreeHelper.GetDpi(window).DpiScaleY;
        void PositionAfterLayout(object sender, RoutedEventArgs e)
        {
            window.Loaded -= PositionAfterLayout;
            var dpi = VisualTreeHelper.GetDpi(window);
            var size = new Size(window.ActualWidth * dpi.DpiScaleX, window.ActualHeight * dpi.DpiScaleY);
            var position = SettingsWindowPosition(anchor, size, workArea, 6 * dpi.DpiScaleX);
            SetWindowPos(handle, IntPtr.Zero, (int)Math.Round(position.X), (int)Math.Round(position.Y), 0, 0, positionOnly);
        }
        window.Loaded += PositionAfterLayout;
        if (modal) window.ShowDialog();
        else window.Show();
    }

    internal static Point SettingsWindowPosition(Rect anchor, Size size, Rect workArea, double gap)
    {
        var left = anchor.Right + gap;
        if (left + size.Width > workArea.Right) left = anchor.Left - size.Width - gap;
        return new Point(Math.Clamp(left, workArea.Left, Math.Max(workArea.Left, workArea.Right - size.Width)),
            Math.Clamp(anchor.Top, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - size.Height)));
    }

    private IntPtr PopupMessageHook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int wmActivateApp = 0x001C;
        if (message == wmActivateApp && wParam == IntPtr.Zero) Close();
        return IntPtr.Zero;
    }

    internal void Close()
    {
        ReleasePopupHook();
        SettingsItem.IsSubmenuOpen = false;
        IsOpen = false;
    }

    private void ReleasePopupHook()
    {
        _popupSource?.RemoveHook(PopupMessageHook);
        _popupSource = null;
    }

    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr SetFocus(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
}
