using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ProjectDoorango;

internal static class Program
{
    internal static string ResolveExecutablePath()
    {
        string? processPath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(processPath))
            return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "ProjectDoorango.exe"));

        string fullProcessPath = Path.GetFullPath(processPath);
        if (!string.Equals(
                Path.GetFileNameWithoutExtension(fullProcessPath), "dotnet",
                StringComparison.OrdinalIgnoreCase))
        {
            // Apphost and single-file launches report the actual launcher executable.
            return fullProcessPath;
        }

        // When invoked as "dotnet ProjectDoorango.dll", ProcessPath points to
        // dotnet.exe. The managed entry assembly is next to the application base.
        string managedAssemblyPath = Path.Combine(AppContext.BaseDirectory, "ProjectDoorango.dll");
        return File.Exists(managedAssemblyPath)
            ? Path.GetFullPath(managedAssemblyPath)
            : fullProcessPath;
    }

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length == 4 && args[0] == "--client-lock-probe")
        {
            try
            {
                using var probe = new LauncherService(args[1], _ => { }, args[2], args[3]);
                return 0;
            }
            catch (InvalidOperationException)
            {
                return 5;
            }
        }

        if (args.Length == 2 && args[0] == "--self-test")
            return LauncherChecks.Run(args[1]).GetAwaiter().GetResult();
        string executablePath = ResolveExecutablePath();
        string executableDirectory = Path.GetDirectoryName(executablePath) ?? AppContext.BaseDirectory;

        // Only an actual ProjectDoorango checkout is treated as the project root.
        // An unrelated parent containing a directory named "game" must not redirect
        // a portable launcher copied to an arbitrary folder.
        string root = executableDirectory;
        for (var dir = new DirectoryInfo(executableDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "launcher", "ProjectDoorango.Launcher.csproj")) &&
                File.Exists(Path.Combine(dir.FullName, "server", "DurangoServer.csproj")))
            { root = dir.FullName; break; }

        if (args.Length == 2 && args[0] == "--download-smoke")
            return LauncherChecks.DownloadSmoke(root, args[1]).GetAwaiter().GetResult();

        string? clientDirectory = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--root")
            {
                if (i + 1 >= args.Length) throw new ArgumentException("--root requires a directory path.");
                root = Path.GetFullPath(args[++i]);
            }
            else if (args[i] == "--client")
            {
                if (i + 1 >= args.Length) throw new ArgumentException("--client requires a directory path.");
                clientDirectory = Path.GetFullPath(args[++i]);
            }
        }

        bool preview = args.Length >= 2 && args[0] == "--preview";
        if (preview && args.Length > 3) root = Path.GetFullPath(args[3]);
        string instanceDirectory = LauncherService.GetLauncherInstanceDirectory(executablePath);
        var app = new Application();
        app.DispatcherUnhandledException += (_, e) =>
        {
            MessageBox.Show(e.Exception.Message, "ProjectDoorango", MessageBoxButton.OK, MessageBoxImage.Error);
            e.Handled = true;
        };
        MainWindow window;
        try { window = new MainWindow(root, preview, clientDirectory, instanceDirectory, executablePath); }
        catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            MessageBox.Show(error.Message, "ProjectDoorango client folder", MessageBoxButton.OK, MessageBoxImage.Error);
            return 2;
        }
        if (preview && args.Length > 2) window.ShowPage(args[2]);
        if (preview)
            window.ContentRendered += (_, _) => window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                var content = (FrameworkElement)window.Content;
                var bitmap = new RenderTargetBitmap((int)content.ActualWidth, (int)content.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(content);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using (var output = File.Create(Path.GetFullPath(args[1]))) encoder.Save(output);
                window.Close();
            }));
        app.Run(window);
        return 0;
    }
}
