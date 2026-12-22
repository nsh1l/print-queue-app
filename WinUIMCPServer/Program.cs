using System.IO.Pipes;
using Microsoft.UI.Xaml;

namespace PrintQueueApp.WinUI;

public partial class App : Application
{
    private Window? _window;

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var window = new MainWindow();
        _window = window;
        window.Activate();
        Program.StartArgumentPipe(window);
    }
}

public static class Program
{
    // Held for the process lifetime so a second launch can detect this instance
    // instead of opening a second window that fights over queue.json.
    private static Mutex? _singleInstanceMutex;

    // Paths from this launch's command line, added once the window exists.
    internal static IReadOnlyList<string> StartupPaths { get; private set; } = [];

    private const string ArgumentPipeName = "AYP.PrintQueue.Arguments";

    [System.Runtime.InteropServices.DllImport("Microsoft.ui.xaml.dll")]
    private static extern void XamlCheckProcessRequirements();

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? className, string windowName);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr window, int command);

    [STAThread]
    public static void Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--print-test")
        {
            var item = new QueueItem(System.IO.Path.GetFullPath(args[1]));
            var printerName = PrinterCatalog.GetDefaultPrinterName();
            if (printerName is null)
            {
                Console.Error.WriteLine("既定のプリンターが見つかりません。");
                Environment.ExitCode = 1;
                return;
            }
            item.SubmitToPrinter(printerName);
            Console.WriteLine(item);
            if (item.Status != QueueStatus.Submitted)
                Environment.ExitCode = 1;
            return;
        }

        if (args.Length == 1 && args[0] == "--self-test")
        {
            QueueItemSelfTest.Run();
            return;
        }

        bool isFirstInstance;
        try
        {
            _singleInstanceMutex = new Mutex(initiallyOwned: true, @"Local\AYP.PrintQueue.SingleInstance", out isFirstInstance);
        }
        catch (AbandonedMutexException)
        {
            isFirstInstance = true;
        }
        StartupPaths = CommandLineArgs.ParsePaths(args);
        if (!isFirstInstance)
        {
            // Hand our paths to the running instance instead of opening a
            // second window. Explorer multi-select arrives as one launch
            // per file; each forwards here and dedup happens in the queue.
            if (StartupPaths.Count > 0)
                ForwardPaths(StartupPaths);
            var existing = FindWindow(null, "AYP Print-Queue");
            if (existing != IntPtr.Zero)
            {
                ShowWindow(existing, 9); // SW_RESTORE
                SetForegroundWindow(existing);
            }
            return;
        }

        XamlCheckProcessRequirements();
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(_ =>
        {
            var context = new Microsoft.UI.Dispatching.DispatcherQueueSynchronizationContext(
                Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread());
            System.Threading.SynchronizationContext.SetSynchronizationContext(context);
            new App();
        });
    }

    private static void ForwardPaths(IReadOnlyList<string> paths)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", ArgumentPipeName, PipeDirection.Out);
            client.Connect(2000);
            using var writer = new StreamWriter(client);
            foreach (var path in paths)
                writer.WriteLine(path);
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or UnauthorizedAccessException)
        {
            // The running instance may be starting up or closing; foregrounding
            // it below is still useful, and the user can drop the files again.
        }
    }

    // Receives paths forwarded by later launches and adds them on the UI thread.
    internal static void StartArgumentPipe(MainWindow window)
    {
        var dispatcher = window.DispatcherQueue;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                try
                {
                    using var server = new NamedPipeServerStream(
                        ArgumentPipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    await server.WaitForConnectionAsync();
                    using var reader = new StreamReader(server);
                    var paths = new List<string>();
                    while (await reader.ReadLineAsync() is { } line)
                    {
                        if (!string.IsNullOrWhiteSpace(line))
                            paths.Add(line);
                    }
                    if (paths.Count > 0)
                        dispatcher.TryEnqueue(() => window.AddPaths(paths));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    await Task.Delay(500);
                }
            }
        });
    }
}
