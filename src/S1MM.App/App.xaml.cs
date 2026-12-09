using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using S1MM.Core;

namespace S1MM.App;

public partial class App : Application
{
    private const string MutexName = "S1MM.SingleInstance.v1";
    private const string PipeName = "S1MM.Pipe.v1";
    private Mutex? _mutex;
    private CancellationTokenSource? _pipeCts;

    // WPF's pen/touch layer runs on every mouse move and makes the window stutter, especially with
    // high polling-rate mice. This must be set before the first window exists. Touch screens still work
    // as a mouse.
    static App() => AppContext.SetSwitch("Switch.System.Windows.Input.Stylus.DisableStylusAndTouchSupport", true);

    protected override void OnStartup(StartupEventArgs e)
    {
        // Catch everything from the very start so a failure is never silent.
        AppDomain.CurrentDomain.UnhandledException += (_, a) =>
        {
            if (a.ExceptionObject is Exception ex) ShowFatal("The app hit an unexpected error and has to close.", ex);
        };
        TaskScheduler.UnobservedTaskException += (_, a) =>
        {
            Log.Error("Unobserved task exception", a.Exception);
            a.SetObserved();
        };

        Log.Info($"Starting S1MM {typeof(App).Assembly.GetName().Version} from {Environment.ProcessPath} on {Environment.OSVersion} " +
                 $"({(Environment.Is64BitOperatingSystem ? "64" : "32")}-bit), args: {string.Join(" ", e.Args)}");

        try
        {
            _mutex = new Mutex(true, MutexName, out bool isFirst);
            if (!isFirst)
            {
                // Another instance is running: forward nxm:// / file arguments to it and exit.
                if (!ForwardToRunningInstance(e.Args))
                {
                    MessageBox.Show(
                        "Schedule I Mod Manager is already running but isn't responding.\n\n" +
                        "Open Task Manager, end \"S1ModManager.exe\", then start the app again.",
                        "Schedule I Mod Manager", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                Shutdown();
                return;
            }

            DispatcherUnhandledException += OnUnhandled;
            base.OnStartup(e);

            // Set before the loading screen is created, so closing that never ends the app.
            var window = new MainWindow();
            MainWindow = window;
            foreach (var arg in e.Args) window.HandleExternalArgument(arg); // queued until startup finishes
            _ = ShowAfterLoadingAsync(window);

            // Listening already, so a second launch during loading is answered.
            _pipeCts = new CancellationTokenSource();
            _ = Task.Run(() => PipeServerLoop(_pipeCts.Token));
        }
        catch (Exception ex)
        {
            // Without this, a startup error left the process alive with no window, and every later launch
            // forwarded itself to that invisible instance and quit — so the app "never opened".
            ShowFatal("Schedule I Mod Manager couldn't start.", ex);
        }
    }

    /// <summary>Shows the loading screen while the main window gets its data, then swaps them.</summary>
    private static async Task ShowAfterLoadingAsync(MainWindow window)
    {
        try
        {
            var loading = new StartupWindow();
            loading.Show();

            var load = window.LoadAsync(loading.SetStatus);
            // At least long enough to read, and never stuck on a slow network: the rest finishes in the background.
            await Task.WhenAll(Task.WhenAny(load, Task.Delay(TimeSpan.FromSeconds(12))), Task.Delay(TimeSpan.FromSeconds(2)));
            if (load.IsFaulted) await load;

            window.Show();
            loading.Close();
            Log.Info("Main window shown");
            window.FinishStartup();
        }
        catch (Exception ex)
        {
            ShowFatal("Schedule I Mod Manager couldn't start.", ex);
        }
    }

    private static int _fatalShown;

    /// <summary>Logs the error, tells the user where the log is, and exits the process.</summary>
    internal static void ShowFatal(string headline, Exception ex)
    {
        Log.Error(headline, ex);
        if (Interlocked.Exchange(ref _fatalShown, 1) == 0)
        {
            try
            {
                MessageBox.Show(
                    $"{headline}\n\n{ex.GetType().Name}: {ex.Message}\n\nDetails were saved to:\n{AppPaths.LogFile}\n\n" +
                    "Please send that file to the developer.",
                    "Schedule I Mod Manager – error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            catch { /* no UI available */ }
        }
        Environment.Exit(1);
    }

    /// <summary>Sends our arguments to the running instance. Returns false if it didn't answer.</summary>
    private static bool ForwardToRunningInstance(string[] args)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(3000);
            using var w = new StreamWriter(client, Encoding.UTF8) { AutoFlush = true };
            if (args.Length == 0) w.WriteLine("--activate");
            foreach (var a in args) w.WriteLine(a);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("Could not forward arguments to running instance", ex);
            return false;
        }
    }

    private async Task PipeServerLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(PipeName, PipeDirection.In, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(ct);
                using var r = new StreamReader(server, Encoding.UTF8);
                string? line;
                while ((line = await r.ReadLineAsync(ct)) != null)
                {
                    var arg = line;
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (MainWindow is MainWindow mw)
                        {
                            mw.BringToFront();
                            if (arg != "--activate") mw.HandleExternalArgument(arg);
                        }
                    });
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                Log.Error("Pipe server error", ex);
                await Task.Delay(500, CancellationToken.None);
            }
        }
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // Before the window is up there's nothing to keep running for: fail loudly instead of lingering invisibly.
        if (MainWindow == null || !MainWindow.IsLoaded)
        {
            ShowFatal("Schedule I Mod Manager couldn't start.", e.Exception);
            return;
        }
        Log.Error("Unhandled UI exception", e.Exception);
        MessageBox.Show(e.Exception.Message, "Schedule I Mod Manager – error", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _pipeCts?.Cancel();
        try { _mutex?.ReleaseMutex(); } catch (ApplicationException) { }
        _mutex?.Dispose();
        base.OnExit(e);
    }
}

internal static class Log
{
    private static readonly object Gate = new();

    public static void Info(string msg) => Write("INFO", msg);
    public static void Warn(string msg) => Write("WARN", msg);
    public static void Error(string msg, Exception? ex = null) => Write("ERROR", ex == null ? msg : $"{msg}: {ex}");

    private static void Write(string level, string msg)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(AppPaths.DataDir);
                var fi = new FileInfo(AppPaths.LogFile);
                if (fi.Exists && fi.Length > 2 * 1024 * 1024) fi.Delete();
                File.AppendAllText(AppPaths.LogFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{level}] {msg}{Environment.NewLine}");
            }
        }
        catch { /* logging must never crash the app */ }
    }
}
