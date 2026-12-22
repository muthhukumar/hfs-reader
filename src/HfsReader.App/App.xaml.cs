using System.IO;
using System.Windows;
using Hfs.Core;
using HfsReader.Helper;
using HfsReader.Views;

namespace HfsReader;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length == 3 && args[0] == HelperServer.Switch) return int.TryParse(args[2], out int pid) ? HelperServer.Run(args[1], pid) : 1;
        var app = new App(); app.InitializeComponent();
        return app.Run(new MainWindow(args.FirstOrDefault(File.Exists)));
    }
}

public partial class App : Application
{
    private static readonly string Settings = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HFS Reader", "theme.txt");
    public static bool IsNight { get; private set; } = true;

    private static bool _telling; private static DateTime _told;
    /// <summary>Records only the error type and code location. Messages are left out because they can contain file names.</summary>
    private static void LogError(Exception e)
    {
        try
        {
            string path = Path.Combine(Path.GetDirectoryName(Settings)!, "errors.log"); if (File.Exists(path) && new FileInfo(path).Length > 200_000) return;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!); var text = new System.Text.StringBuilder($"{DateTime.Now:s}\n");
            for (Exception? x = e; x != null; x = x.InnerException) text.Append(x.GetType().FullName).Append('\n').Append(x.StackTrace).Append('\n');
            File.AppendAllText(path, text.Append('\n').ToString());
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        try { if (File.Exists(Settings) && File.ReadAllText(Settings) == "daylight") SetTheme(false); } catch (IOException) { }
        DispatcherUnhandledException += (_, x) =>
        {
            x.Handled = true; LogError(x.Exception);
            if (_telling || (DateTime.UtcNow - _told).TotalSeconds < 5) return; // one popup, however often the same fault repeats
            _telling = true;
            try { Dialog.Tell(MainWindow, "Something went wrong", x.Exception is HfsException or IOException ? x.Exception.Message : "The app hit an unexpected problem (" + x.Exception.GetType().Name + "). Your drive's journal keeps its files consistent. If this keeps happening, eject the drive and restart the app."); }
            finally { _telling = false; _told = DateTime.UtcNow; }
        };
        base.OnStartup(e);
    }
    public static void SetTheme(bool night)
    {
        IsNight = night;
        Current.Resources.MergedDictionaries[0] = new ResourceDictionary { Source = new Uri($"Theme/{(night ? "Night" : "Daylight")}.xaml", UriKind.Relative) };
        try { Directory.CreateDirectory(Path.GetDirectoryName(Settings)!); File.WriteAllText(Settings, night ? "night" : "daylight"); } catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
    }
}
