using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace BiliLyrics.Presentation;

public partial class TrayMenu : ContextMenu
{
    public TrayMenu()
    {
        InitializeComponent();
    }

    public event Action? ShowRequested;

    public event Action? ActionRequested;

    public event Action? ExitRequested;

    public void Apply(StatusView view, bool showAction)
    {
        StatusText.Text = view.Title;
        StatusDot.Fill = new SolidColorBrush(ParseColor(view.Accent));
        ActionItem.Header = view.Action;
        ActionItem.Visibility = showAction ? Visibility.Visible : Visibility.Collapsed;
        ActionItem.IsEnabled = view.ActionEnabled;
    }

    public void ShowAtCursor()
    {
        IsOpen = false;
        Placement = PlacementMode.MousePoint;
        IsOpen = true;
    }

    private static Color ParseColor(string hex)
    {
        try
        {
            return (Color)ColorConverter.ConvertFromString(hex);
        }
        catch
        {
            return Color.FromRgb(0x00, 0xAE, 0xEC);
        }
    }

    private void OnActionClick(object sender, RoutedEventArgs e)
    {
        ActionRequested?.Invoke();
    }

    private void OnShowClick(object sender, RoutedEventArgs e)
    {
        ShowRequested?.Invoke();
    }

    private void OnExitClick(object sender, RoutedEventArgs e)
    {
        ExitRequested?.Invoke();
    }
}
