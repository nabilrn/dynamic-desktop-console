using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using MahApps.Metro.IconPacks;

namespace Ddc;

internal static class DarkWindowChrome
{
    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int value, int size);

    public static void Apply(Window window)
    {
        window.UseLayoutRounding = true;
        window.SnapsToDevicePixels = true;
        window.SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == 0)
                return;
            int dark = 1, round = 2, borderBgr = 0x00251E1E;
            DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
            DwmSetWindowAttribute(hwnd, 33, ref round, sizeof(int));
            DwmSetWindowAttribute(hwnd, 34, ref borderBgr, sizeof(int));
        };
    }
}

internal static class StudioDialog
{
    static Brush Res(string key, Color fallback) =>
        Application.Current?.TryFindResource(key) as Brush ?? new SolidColorBrush(fallback);

    static Style? StyleRes(string key) =>
        Application.Current?.TryFindResource(key) as Style;

    static FontFamily FontUI =>
        Application.Current?.TryFindResource("FontUI") as FontFamily ?? new FontFamily("Segoe UI");

    public static bool Confirm(
        Window? owner,
        string title,
        string message,
        string confirmLabel = "Confirm",
        string cancelLabel = "Cancel",
        bool destructive = false,
        PackIconLucideKind? icon = null
    )
    {
        bool confirmed = false;
        var dialog = new Window
        {
            Title = title,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStyle = WindowStyle.None,
            ShowInTaskbar = false,
            WindowStartupLocation = owner is { IsVisible: true }
                ? WindowStartupLocation.CenterOwner
                : WindowStartupLocation.CenterScreen,
            Background = Res("SurfaceBg", Color.FromRgb(0x15, 0x15, 0x1A)),
            Foreground = Res("TextPrimary", Color.FromRgb(0xF4, 0xF4, 0xF5)),
            FontFamily = FontUI,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true,
        };
        if (owner is { IsVisible: true })
            dialog.Owner = owner;

        WindowChrome.SetWindowChrome(
            dialog,
            new WindowChrome
            {
                CaptionHeight = 40,
                ResizeBorderThickness = new Thickness(0),
                GlassFrameThickness = new Thickness(0),
                CornerRadius = new CornerRadius(12),
            }
        );
        DarkWindowChrome.Apply(dialog);

        var outer = new Border
        {
            Background = Res("SurfaceBg", Color.FromRgb(0x15, 0x15, 0x1A)),
            BorderBrush = Res("BorderSubtle", Color.FromRgb(0x1E, 0x1E, 0x25)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(20, 16, 20, 18),
        };

        var stack = new StackPanel();

        var header = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 10) };
        var closeBtn = new Button
        {
            Style = StyleRes("IconButton"),
            Width = 26,
            Height = 26,
            MinHeight = 26,
            ToolTip = "Close",
            Content = new PackIconLucide { Kind = PackIconLucideKind.X, Width = 13, Height = 13 },
        };
        WindowChrome.SetIsHitTestVisibleInChrome(closeBtn, true);
        closeBtn.Click += (_, _) => dialog.DialogResult = false;
        DockPanel.SetDock(closeBtn, Dock.Right);
        header.Children.Add(closeBtn);

        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (icon is { } iconKind)
        {
            titleRow.Children.Add(new PackIconLucide
            {
                Kind = iconKind,
                Width = 15,
                Height = 15,
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = destructive
                    ? Res("AccentRed", Color.FromRgb(0xEF, 0x44, 0x44))
                    : Res("TextSecondary", Color.FromRgb(0x98, 0x98, 0xA3)),
            });
        }
        titleRow.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 14,
            FontWeight = FontWeights.Medium,
            Foreground = Res("TextPrimary", Color.FromRgb(0xF4, 0xF4, 0xF5)),
            VerticalAlignment = VerticalAlignment.Center,
        });
        header.Children.Add(titleRow);
        stack.Children.Add(header);

        stack.Children.Add(new TextBlock
        {
            Text = message,
            FontSize = 12.5,
            FontWeight = FontWeights.Normal,
            Foreground = Res("TextSecondary", Color.FromRgb(0x98, 0x98, 0xA3)),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 19,
            Margin = new Thickness(0, 0, 0, 18),
        });

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };

        var cancelBtn = new Button
        {
            Content = cancelLabel,
            IsCancel = true,
            MinWidth = 76,
            MinHeight = 30,
            Padding = new Thickness(14, 5, 14, 5),
            Margin = new Thickness(0, 0, 8, 0),
            Style = StyleRes("GhostButton"),
        };
        cancelBtn.Click += (_, _) => dialog.DialogResult = false;

        var okBtn = new Button
        {
            Content = confirmLabel,
            IsDefault = !destructive,
            MinWidth = 84,
            MinHeight = 30,
            Padding = new Thickness(16, 5, 16, 5),
            Style = StyleRes(destructive ? "StopPill" : "PrimaryPill"),
        };
        okBtn.Click += (_, _) =>
        {
            confirmed = true;
            dialog.DialogResult = true;
        };

        actions.Children.Add(cancelBtn);
        actions.Children.Add(okBtn);
        stack.Children.Add(actions);

        outer.Child = stack;
        dialog.Content = outer;
        dialog.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                dialog.DialogResult = false;
            }
        };
        dialog.Loaded += (_, _) =>
        {
            if (destructive)
                cancelBtn.Focus();
            else
                okBtn.Focus();
        };

        return dialog.ShowDialog() == true && confirmed;
    }
}
