using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ForgePilot.UI.Themes;
using ForgePilot.UI.ViewModels;

namespace ForgePilot.Desktop;

/// <summary>
/// <c>ForgePilot.Desktop --render &lt;out.png&gt; [light|dark] [width] [height]</c>
/// — lays the composer chrome out off-screen and writes it to a PNG.
///
/// §8 covers testing the service layer without Visual Studio; this is the same
/// idea for the chrome. Looking at the window normally means a window on
/// somebody's screen, which is no use on a build machine and no use when the
/// thing you want to compare is light against dark. Rendering the visual tree
/// straight to a bitmap gives a file you can diff, attach to a report, or open
/// side by side.
///
/// It renders the window's <em>content</em> rather than the window: a Window
/// cannot be rendered until it has been shown, and showing it is exactly what
/// this is avoiding. The transcript area comes out empty because WebView2 is a
/// hosted native control with nothing to draw off-screen — the chrome around it
/// is the part this is for.
/// </summary>
internal static class RenderHarness
{
    internal static int Run(string[] args)
    {
        if (args.Length < 2)
        {
            MessageBox.Show("Usage: ForgePilot.Desktop --render <out.png> [light|dark] [width] [height]");
            return 1;
        }

        var outputPath = Path.GetFullPath(args[1]);

        var variant = args.Length > 2 && args[2].Equals("light", StringComparison.OrdinalIgnoreCase)
            ? ClaudeThemeVariant.Light
            : ClaudeThemeVariant.Dark;

        var width = args.Length > 3 && int.TryParse(args[3], out var w) ? w : 900;
        var height = args.Length > 4 && int.TryParse(args[4], out var h) ? h : 620;

        ClaudeThemeManager.Apply(variant);

        // The no-service constructor: this harness draws chrome, and a chrome
        // screenshot must not start a CLI process or touch anyone's account.
        var viewModel = new ChatSessionViewModel(Environment.CurrentDirectory);
        var window = new MainWindow(viewModel);

        var content = window.Content as UIElement;
        window.Content = null;

        if (content is null)
        {
            MessageBox.Show("The window had no content to render.");
            return 1;
        }

        // A host with the window's own background, because the content itself
        // is transparent in places and a bitmap with no backdrop reads as
        // nothing but noise.
        var host = new Border
        {
            Width = width,
            Height = height,
            Background = Application.Current.TryFindResource("FpBackground") as Brush ?? Brushes.Black,
            Child = content,
        };

        host.Measure(new Size(width, height));
        host.Arrange(new Rect(0, 0, width, height));
        host.UpdateLayout();

        // Bindings and DynamicResource lookups resolve on dispatcher
        // callbacks, so a single synchronous layout captures the frame before
        // any of them land.
        Pump();
        host.UpdateLayout();
        Pump();

        // The repo bar reads git in a background task — eight processes, a few
        // hundred milliseconds — and it collapses itself until the first read
        // returns. Capturing immediately produces a picture with no repo bar in
        // it, which is a picture of the wrong thing. Wait for it, but briefly:
        // the point is a screenshot, not a correct one at any cost.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && viewModel.Info is not null)
        {
            Pump();
            host.UpdateLayout();

            if (window.RepoBar.DataContext is RepoBarViewModel bar && bar.IsRepository)
                break;

            System.Threading.Thread.Sleep(100);
        }

        host.UpdateLayout();
        Pump();

        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(host);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));

        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        using (var stream = File.Create(outputPath))
            encoder.Save(stream);

        return 0;
    }

    /// <summary>
    /// Runs the dispatcher queue down to Loaded priority, so anything queued
    /// during layout has run before the frame is captured.
    /// </summary>
    private static void Pump()
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        Application.Current.Dispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.Loaded,
            new Action(() => frame.Continue = false));
        System.Windows.Threading.Dispatcher.PushFrame(frame);
    }
}
