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
        _window = new MainWindow();
        _window.Activate();
    }
}

public static class Program
{
    // Held for the process lifetime so a second launch can detect this instance
    // instead of opening a second window that fights over queue.json.
    private static Mutex? _singleInstanceMutex;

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
        if (!isFirstInstance)
        {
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
}
