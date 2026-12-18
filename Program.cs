using Avalonia;

namespace ShowCast;

class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        RedirectStderrToLog();
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    /// <summary>
    /// ShowCast is a windowed app, so stderr (where the DeckLink/AJA/NDI senders report
    /// errors) goes nowhere in an installed build. Unless it was redirected by whoever
    /// launched us, send it to Documents\ShowCast\Logs\showcast.log.
    /// </summary>
    static void RedirectStderrToLog()
    {
        if (Console.IsErrorRedirected) return;
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "ShowCast", "Logs");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "showcast.log");
            if (File.Exists(path) && new FileInfo(path).Length > 5 * 1024 * 1024)
                File.Move(path, Path.Combine(dir, "showcast.old.log"), overwrite: true);

            var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            var writer = TextWriter.Synchronized(new StreamWriter(stream) { AutoFlush = true });
            var version = typeof(Program).Assembly.GetName().Version;
            writer.WriteLine($"==== ShowCast {version} started {DateTime.Now:yyyy-MM-dd HH:mm:ss} ====");
            Console.SetError(writer);
        }
        catch
        {
            // Logging is best-effort; never block startup.
        }
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();
}
