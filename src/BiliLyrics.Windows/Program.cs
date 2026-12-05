using System.Windows;

namespace BiliLyrics.Windows;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        var app = new Application();
        app.Run(new ControlWindow());
    }
}
