using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace PrintQueueApp.WinUI;

public enum QueueStatus
{
    Pending,
    Submitted,
    Error,
}

public sealed class QueueItem
{
    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".xlsx", ".xls", ".xlsm", ".pdf",
    };

    public QueueItem(string path)
    {
        Path = System.IO.Path.GetFullPath(path);
        Name = System.IO.Path.GetFileName(Path);
        if (File.Exists(Path))
        {
            var fileInfo = new FileInfo(Path);
            FileSize = fileInfo.Length;
            LastWriteTimeUtc = fileInfo.LastWriteTimeUtc;
        }
    }

    public string Path { get; private set; }
    public string Name { get; private set; }
    public QueueStatus Status { get; private set; } = QueueStatus.Pending;
    public string Detail { get; private set; } = "待機中";
    public DateTimeOffset? SubmittedAt { get; private set; }
    public string? PrinterName { get; private set; }
    public long? FileSize { get; private set; }
    public DateTime? LastWriteTimeUtc { get; private set; }
    public DateTimeOffset AddedAt { get; private set; } = DateTimeOffset.Now;
    public int Copies { get; private set; } = 1;
    private int? _pageCount;
    private bool _pageCountChecked;

    // PDF page count, read lazily once. Null when unreadable or not a PDF;
    // the UI then shows nothing instead of a guessed number.
    public int? PageCount
    {
        get
        {
            if (!_pageCountChecked)
            {
                _pageCountChecked = true;
                if (string.Equals(System.IO.Path.GetExtension(Path), ".pdf", StringComparison.OrdinalIgnoreCase))
                    _pageCount = PdfPageCounter.CountPages(Path);
            }
            return _pageCount;
        }
    }

    public string MetaLabel
    {
        get
        {
            var parts = new List<string> { ExtensionLabel };
            if (PageCount is int pages) parts.Add($"{pages}ページ");
            if (Copies > 1) parts.Add($"{Copies}部");
            return string.Join("・", parts);
        }
    }

    public void SetCopies(int copies) => Copies = Math.Clamp(copies, 1, 99);

    internal void MarkMoved(string newPath)
    {
        Path = System.IO.Path.GetFullPath(newPath);
        Name = System.IO.Path.GetFileName(Path);
        Detail = $"{Detail}／{SubmittedFileMover.FolderName}フォルダへ移動済み";
    }
    public string DirectoryPath => System.IO.Path.GetDirectoryName(Path) ?? string.Empty;
    public string ExtensionLabel => System.IO.Path.GetExtension(Path).TrimStart('.').ToUpperInvariant();
    public string AccessibleName => $"{Name}、{Detail}";
    public string SubmittedAtLabel => SubmittedAt?.ToLocalTime().ToString("yyyy/MM/dd HH:mm:ss") ?? "—";
    public bool IsMissing => !File.Exists(Path);
    public string StatusLabel => IsMissing && Status == QueueStatus.Pending
        ? "見つかりません"
        : Status switch
        {
            QueueStatus.Submitted => "送信済み",
            QueueStatus.Error => "エラー",
            _ => "待機中",
        };
    public string StatusGlyph => IsMissing && Status == QueueStatus.Pending
        ? "\uEA39"
        : Status switch
        {
            QueueStatus.Submitted => "\uE73E",
            QueueStatus.Error => "\uEA39",
            _ => "\uE121",
        };

    public static bool IsSupported(string path) => SupportedExtensions.Contains(System.IO.Path.GetExtension(path));

    public void SubmitToPrinter(string printerName)
    {
        if (string.IsNullOrWhiteSpace(printerName))
        {
            SetError("プリンターが選択されていません");
            return;
        }

        if (!File.Exists(Path))
        {
            SetError("ファイルが見つかりません");
            return;
        }

        try
        {
            var startInfo = new ProcessStartInfo(Path)
            {
                UseShellExecute = true,
                Verb = "printto",
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            startInfo.ArgumentList.Add(printerName);
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                SetError("印刷コマンドを開始できませんでした");
                return;
            }

            Status = QueueStatus.Submitted;
            PrinterName = printerName;
            SubmittedAt = DateTimeOffset.Now;
            Detail = $"{printerName}へ送信済み（物理印刷は未確認）";
        }
        catch (Exception exception)
        {
            SetError(exception.Message);
        }
    }

    public void ResetForRetry()
    {
        Status = QueueStatus.Pending;
        Detail = "待機中";
    }

    public string? GetFileChangeWarning()
    {
        if (!File.Exists(Path)) return "ファイルが見つかりません";
        if (FileSize is null || LastWriteTimeUtc is null) return null;

        var fileInfo = new FileInfo(Path);
        return fileInfo.Length != FileSize || fileInfo.LastWriteTimeUtc != LastWriteTimeUtc
            ? "キュー追加後にファイルが変更されています"
            : null;
    }

    public override string ToString() => $"{Name} — {Detail}";

    public QueueItemSnapshot ToSnapshot() => new(Path, Status, Detail, SubmittedAt, PrinterName, FileSize, LastWriteTimeUtc, AddedAt, Copies);

    public static QueueItem FromSnapshot(QueueItemSnapshot snapshot)
    {
        var item = new QueueItem(snapshot.Path)
        {
            Status = snapshot.Status,
            Detail = snapshot.Detail,
            SubmittedAt = snapshot.SubmittedAt,
            PrinterName = snapshot.PrinterName,
        };
        item.AddedAt = snapshot.AddedAt ?? item.AddedAt;
        item.SetCopies(snapshot.Copies);
        item.FileSize = snapshot.FileSize ?? item.FileSize;
        item.LastWriteTimeUtc = snapshot.LastWriteTimeUtc ?? item.LastWriteTimeUtc;
        return item;
    }

    private void SetError(string message)
    {
        Status = QueueStatus.Error;
        Detail = $"エラー: {message}";
    }
}

public sealed record QueueItemSnapshot(
    string Path,
    QueueStatus Status,
    string Detail,
    DateTimeOffset? SubmittedAt,
    string? PrinterName,
    long? FileSize = null,
    DateTime? LastWriteTimeUtc = null,
    DateTimeOffset? AddedAt = null,
    int Copies = 1);

internal static class QueuePersistence
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.General) { WriteIndented = true };

    public static string GetPath() => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AYP", "PrintQueue", "queue.json");

    public static (List<QueueItem> Items, string? Warning) Load() => Load(GetPath());

    internal static (List<QueueItem> Items, string? Warning) Load(string path)
    {
        try
        {
            return (ReadItems(path), null);
        }
        catch (FileNotFoundException) { return ([], null); }
        catch (DirectoryNotFoundException) { return ([], null); }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            // Never silently overwrite a queue we could not read: keep the
            // unreadable file aside and fall back to the previous generation.
            var preserved = PreserveUnreadable(path);
            try
            {
                var recovered = ReadItems(BackupPath(path));
                return (recovered, $"キューを読み込めなかったため、バックアップから{recovered.Count}件を復元しました" +
                    (preserved is null ? string.Empty : $"（読めなかったファイルは {System.IO.Path.GetFileName(preserved)} に退避）"));
            }
            catch (Exception backupException) when (backupException is JsonException or IOException or UnauthorizedAccessException or FileNotFoundException or DirectoryNotFoundException)
            {
                return ([], "キューを読み込めませんでした" +
                    (preserved is null ? string.Empty : $"（読めなかったファイルは {System.IO.Path.GetFileName(preserved)} に退避）"));
            }
        }
    }

    private static List<QueueItem> ReadItems(string path)
    {
        var json = File.ReadAllText(path);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return (JsonSerializer.Deserialize<List<QueueItemSnapshot>>(json, Options) ?? [])
            .Where(snapshot => !string.IsNullOrWhiteSpace(snapshot.Path) && seen.Add(System.IO.Path.GetFullPath(snapshot.Path)))
            .Select(QueueItem.FromSnapshot)
            .ToList();
    }

    private static string BackupPath(string path) => $"{path}.bak";

    private static string? PreserveUnreadable(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var preserved = $"{path}.corrupt-{DateTime.Now:yyyyMMddHHmmss}.bak";
            File.Copy(path, preserved, overwrite: false);
            return preserved;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static void Save(IEnumerable<QueueItem> items) => Save(items, GetPath());

    internal static void Save(IEnumerable<QueueItem> items, string path)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(items.Select(item => item.ToSnapshot()).ToList(), Options));
            if (File.Exists(path))
            {
                try { File.Copy(path, BackupPath(path), overwrite: true); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { /* Backup is best-effort; saving must proceed. */ }
            }
            File.Move(temporaryPath, path, true);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }
}

internal sealed class QueueUndoStack
{
    private const int MaxEntries = 10;
    private readonly Stack<IReadOnlyList<(int Index, QueueItem Item)>> _entries = new();

    public bool CanUndo => _entries.Count > 0;

    public void Push(IEnumerable<(int Index, QueueItem Item)> removed)
    {
        var entry = removed.OrderBy(pair => pair.Index).ToList();
        if (entry.Count == 0) return;
        _entries.Push(entry);
        while (_entries.Count > MaxEntries)
        {
            var kept = _entries.Take(MaxEntries).Reverse().ToList();
            _entries.Clear();
            foreach (var item in kept) _entries.Push(item);
        }
    }

    // Reinserts the most recently removed items at their original positions,
    // skipping any path that is back in the queue already. Returns how many returned.
    public int Undo(List<QueueItem> queue)
    {
        if (!_entries.TryPop(out var entry)) return 0;
        var knownPaths = queue.Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var restored = 0;
        foreach (var (index, item) in entry)
        {
            if (!knownPaths.Add(item.Path)) continue;
            queue.Insert(Math.Clamp(index, 0, queue.Count), item);
            restored++;
        }
        return restored;
    }
}

public sealed record AppSettings(
    string? PrinterName = null,
    bool PreserveOrder = false,
    double Zoom = UiZoom.Default,
    int? WindowX = null,
    int? WindowY = null,
    int? WindowWidth = null,
    int? WindowHeight = null,
    bool ExplorerIntegrationEnabled = false,
    bool WatchFolderEnabled = false,
    string? WatchFolderPath = null,
    IReadOnlyList<RoutingRule>? RoutingRules = null,
    bool MoveSubmittedToPrintedFolder = false,
    bool CompletionToastEnabled = true)
{
    public AppSettings Sanitized() => this with
    {
        PrinterName = string.IsNullOrWhiteSpace(PrinterName) ? null : PrinterName,
        Zoom = UiZoom.Clamp(Zoom),
        WindowWidth = WindowWidth is null ? null : Math.Clamp(WindowWidth.Value, 800, 10000),
        WindowHeight = WindowHeight is null ? null : Math.Clamp(WindowHeight.Value, 600, 10000),
        WatchFolderPath = string.IsNullOrWhiteSpace(WatchFolderPath) ? null : WatchFolderPath.Trim(),
        RoutingRules = RoutingRules?
            .Select(rule => rule.Sanitized())
            .Where(rule => rule.IsValid)
            .Take(50)
            .ToList(),
    };
}

internal static class SettingsPersistence
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.General) { WriteIndented = true };

    public static string GetPath() => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AYP", "PrintQueue", "settings.json");

    public static AppSettings Load() => Load(GetPath());

    internal static AppSettings Load(string path)
    {
        try
        {
            return (JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), Options) ?? new AppSettings()).Sanitized();
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return new AppSettings();
        }
    }

    public static void Save(AppSettings settings) => Save(settings, GetPath());

    internal static void Save(AppSettings settings, string path)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(settings.Sanitized(), Options));
            File.Move(temporaryPath, path, true);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }
}

internal static class HistoryLog
{
    internal const long MaxBytes = 1024 * 1024;

    public static string GetPath() => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AYP", "PrintQueue", "history.log");

    public static void Append(string message) => Append(GetPath(), message, MaxBytes);

    internal static void Append(string path, string message, long maxBytes)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        var existing = new FileInfo(path);
        if (existing.Exists && existing.Length >= maxBytes)
            File.Move(path, $"{path}.1", overwrite: true);
        File.AppendAllText(path, $"{DateTimeOffset.Now:O}\t{message}{Environment.NewLine}");
    }

    public static IReadOnlyList<string> ReadTail(int maxLines)
    {
        var path = GetPath();
        return File.Exists(path)
            ? File.ReadLines(path).TakeLast(maxLines).ToList()
            : [];
    }
}

internal static class QueueBatch
{
    // ponytail: Four concurrent Shell launches avoid unbounded process spikes; tune this constant if target file handlers need a different limit.
    internal const int MaxParallelSubmissions = 4;

    public static Task SubmitAsync(IEnumerable<QueueItem> items, string printerName, bool preserveOrder)
        => SubmitPlanAsync(items.Select(item => new SubmissionJob(item, printerName)).ToList(), preserveOrder);

    // Copies are repeated printto invocations for the same item, kept
    // sequential per item; different items still run up to the parallel limit.
    public static Task SubmitPlanAsync(IReadOnlyList<SubmissionJob> jobs, bool preserveOrder)
        => preserveOrder
            ? Task.Run(() =>
            {
                foreach (var job in jobs)
                    SubmitCopies(job);
            })
            : RunAsync(jobs, SubmitCopies);

    private static void SubmitCopies(SubmissionJob job)
    {
        for (var copy = 0; copy < job.Copies; copy++)
        {
            job.Item.SubmitToPrinter(job.PrinterName);
            if (job.Item.Status == QueueStatus.Error)
                break;
        }
    }

    internal static Task RunAsync<T>(IEnumerable<T> items, Action<T> submit)
        => Task.Run(() => Parallel.ForEach(
            items,
            new ParallelOptions { MaxDegreeOfParallelism = MaxParallelSubmissions },
            submit));
}

internal static class PrinterCatalog
{
    private const int ErrorFileNotFound = 2;
    private const int ErrorInsufficientBuffer = 122;
    private const uint PrinterEnumLocal = 0x00000002;
    private const uint PrinterEnumConnections = 0x00000004;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PrinterInfo4
    {
        public string? PrinterName;
        public string? ServerName;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PrinterInfo2
    {
        public IntPtr ServerName;
        public IntPtr PrinterName;
        public IntPtr ShareName;
        public IntPtr PortName;
        public IntPtr DriverName;
        public IntPtr Comment;
        public IntPtr Location;
        public IntPtr DevMode;
        public IntPtr SepFile;
        public IntPtr PrintProcessor;
        public IntPtr Datatype;
        public IntPtr Parameters;
        public IntPtr SecurityDescriptor;
        public uint Attributes;
        public uint Priority;
        public uint DefaultPriority;
        public uint StartTime;
        public uint UntilTime;
        public uint Status;
        public uint Jobs;
        public uint AveragePPM;
    }

    [DllImport("winspool.drv", EntryPoint = "EnumPrintersW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool EnumPrinters(uint flags, string? name, uint level, IntPtr printerInfo, uint bufferSize, out uint bytesNeeded, out uint printersReturned);

    [DllImport("winspool.drv", EntryPoint = "GetDefaultPrinterW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool GetDefaultPrinter(StringBuilder? printerName, ref uint bufferSize);

    [DllImport("winspool.drv", EntryPoint = "OpenPrinterW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool OpenPrinter(string printerName, out IntPtr printer, IntPtr defaults);

    [DllImport("winspool.drv", EntryPoint = "ClosePrinter", SetLastError = true)]
    private static extern bool ClosePrinter(IntPtr printer);

    [DllImport("winspool.drv", EntryPoint = "GetPrinterW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetPrinter(IntPtr printer, uint level, IntPtr buffer, uint bufferSize, out uint bytesNeeded);

    public static IReadOnlyList<string> GetInstalledPrinterNames()
    {
        const uint level = 4;
        var success = EnumPrinters(PrinterEnumLocal | PrinterEnumConnections, null, level, IntPtr.Zero, 0, out var bytesNeeded, out _);
        if (!success && Marshal.GetLastWin32Error() != ErrorInsufficientBuffer)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        if (bytesNeeded == 0)
            return [];

        var buffer = Marshal.AllocHGlobal(checked((int)bytesNeeded));
        try
        {
            if (!EnumPrinters(PrinterEnumLocal | PrinterEnumConnections, null, level, buffer, bytesNeeded, out _, out var printersReturned))
                throw new Win32Exception(Marshal.GetLastWin32Error());

            var names = new List<string>(checked((int)printersReturned));
            var itemSize = Marshal.SizeOf<PrinterInfo4>();
            for (var index = 0; index < printersReturned; index++)
            {
                var info = Marshal.PtrToStructure<PrinterInfo4>(IntPtr.Add(buffer, checked((int)index * itemSize)));
                if (!string.IsNullOrWhiteSpace(info.PrinterName))
                    names.Add(info.PrinterName);
            }

            return names
                .Distinct(StringComparer.CurrentCultureIgnoreCase)
                .Order(StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    public static string? GetDefaultPrinterName()
    {
        uint bufferSize = 0;
        var success = GetDefaultPrinter(null, ref bufferSize);
        var error = Marshal.GetLastWin32Error();
        if (!success && error is not ErrorInsufficientBuffer and not ErrorFileNotFound)
            throw new Win32Exception(error);
        if (bufferSize == 0)
            return null;

        var printerName = new StringBuilder(checked((int)bufferSize));
        return GetDefaultPrinter(printerName, ref bufferSize)
            ? printerName.ToString()
            : throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    public static PrinterHealth GetHealth(string printerName)
    {
        if (!OpenPrinter(printerName, out var handle, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            GetPrinter(handle, 2, IntPtr.Zero, 0, out var bytesNeeded);
            if (bytesNeeded == 0)
                throw new Win32Exception(Marshal.GetLastWin32Error());
            var buffer = Marshal.AllocHGlobal(checked((int)bytesNeeded));
            try
            {
                if (!GetPrinter(handle, 2, buffer, bytesNeeded, out _))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                var info = Marshal.PtrToStructure<PrinterInfo2>(buffer);
                return new PrinterHealth(
                    PrinterStatus.Describe(info.Status),
                    checked((int)info.Jobs),
                    info.Status,
                    PrinterStatus.NeedsAttention(info.Status));
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        finally { ClosePrinter(handle); }
    }
}

public sealed record PrinterHealth(string StatusLabel, int JobCount, uint StatusBits = 0, bool NeedsAttention = false);


internal sealed record IntakeResult(IReadOnlyList<string> Files, int SkippedUnsupported, int SkippedMissing, bool Truncated);

internal static class FileIntake
{
    // Folder drops can be huge; cap one intake so a stray drop of a drive root
    // cannot flood the queue. The status line reports when the cap was hit.
    internal const int MaxFilesPerIntake = 500;

    // Expands files and folders (recursively) into supported file paths.
    // Unsupported and missing entries are counted, not silently dropped.
    public static IntakeResult Collect(IEnumerable<string> paths)
    {
        var files = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unsupported = 0;
        var missing = 0;
        var truncated = false;

        void Consider(string path)
        {
            if (!QueueItem.IsSupported(path)) { unsupported++; return; }
            if (!seen.Add(path)) return;
            if (files.Count >= MaxFilesPerIntake) { truncated = true; return; }
            files.Add(path);
        }

        foreach (var rawPath in paths)
        {
            if (string.IsNullOrWhiteSpace(rawPath)) continue;
            string path;
            try { path = System.IO.Path.GetFullPath(rawPath.Trim().Trim('"')); }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) { missing++; continue; }

            if (File.Exists(path)) { Consider(path); continue; }
            if (!Directory.Exists(path)) { missing++; continue; }

            // Recursive walk that tolerates unreadable subfolders.
            var pending = new Stack<string>();
            pending.Push(path);
            while (pending.Count > 0)
            {
                var directory = pending.Pop();
                string[] entries;
                try { entries = Directory.GetFileSystemEntries(directory); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { continue; }
                Array.Sort(entries, StringComparer.OrdinalIgnoreCase);
                foreach (var entry in entries)
                {
                    if (Directory.Exists(entry)) pending.Push(entry);
                    else Consider(entry);
                }
            }
        }

        files.Sort(StringComparer.OrdinalIgnoreCase);
        return new IntakeResult(files, unsupported, missing, truncated);
    }
}

internal static class CommandLineArgs
{
    // File/folder paths from the command line. Options (starting with -) are
    // ignored except "--", after which everything is a path. --self-test and
    // --print-test are handled before this is consulted.
    public static IReadOnlyList<string> ParsePaths(IEnumerable<string> args)
    {
        var paths = new List<string>();
        var afterTerminator = false;
        foreach (var arg in args)
        {
            if (!afterTerminator && arg == "--") { afterTerminator = true; continue; }
            if (!afterTerminator && arg.StartsWith("-", StringComparison.Ordinal)) continue;
            if (!string.IsNullOrWhiteSpace(arg)) paths.Add(arg);
        }
        return paths;
    }
}

internal enum QueueStatusFilter { All, Pending, Submitted, Error, Missing }
internal enum QueueSortOrder { QueueOrder, Name, AddedAt, Size }

internal static class QueueView
{
    public static IReadOnlyList<QueueItem> Apply(
        IReadOnlyList<QueueItem> queue, string? query, QueueStatusFilter filter, QueueSortOrder sort)
    {
        IEnumerable<QueueItem> items = queue;
        if (!string.IsNullOrWhiteSpace(query))
            items = items.Where(item => item.Name.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase));
        items = filter switch
        {
            QueueStatusFilter.Pending => items.Where(item => item.Status == QueueStatus.Pending && !item.IsMissing),
            QueueStatusFilter.Submitted => items.Where(item => item.Status == QueueStatus.Submitted),
            QueueStatusFilter.Error => items.Where(item => item.Status == QueueStatus.Error),
            QueueStatusFilter.Missing => items.Where(item => item.IsMissing && item.Status == QueueStatus.Pending),
            _ => items,
        };
        // LINQ ordering is stable, so ties keep queue order.
        items = sort switch
        {
            QueueSortOrder.Name => items.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase),
            QueueSortOrder.AddedAt => items.OrderBy(item => item.AddedAt),
            QueueSortOrder.Size => items.OrderBy(item => item.FileSize ?? -1),
            _ => items,
        };
        return items.ToList();
    }

    // After a drag reorder in the list, make the queue follow the view order.
    // Items not present in the view (filtered out) keep their relative order
    // after the reordered ones; in practice reorder is only enabled unfiltered.
    public static void SyncOrder(List<QueueItem> queue, IReadOnlyList<QueueItem> viewOrder)
    {
        var inView = viewOrder.ToHashSet();
        var reordered = viewOrder.Where(queue.Contains)
            .Concat(queue.Where(item => !inView.Contains(item)))
            .ToList();
        queue.Clear();
        queue.AddRange(reordered);
    }
}

internal static class WatchFolder
{
    public static bool IsCandidate(string path, string folder)
    {
        if (!QueueItem.IsSupported(path)) return false;
        var fullPath = System.IO.Path.GetFullPath(path);
        var fullFolder = System.IO.Path.GetFullPath(folder);
        if (!fullFolder.EndsWith(System.IO.Path.DirectorySeparatorChar))
            fullFolder += System.IO.Path.DirectorySeparatorChar;
        return fullPath.StartsWith(fullFolder, StringComparison.OrdinalIgnoreCase);
    }

    // Supported files directly in the folder (not recursive: a watch folder is
    // a drop box, and recursion would surprise). Sorted for determinism.
    public static IReadOnlyList<string> Scan(string folder)
    {
        try
        {
            return Directory.EnumerateFiles(folder)
                .Where(QueueItem.IsSupported)
                .Select(System.IO.Path.GetFullPath)
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            return [];
        }
    }
}

// A file still being copied changes size/mtime between scans. Only report it
// stable after the same signature is observed twice, so half-written files
// are not queued (and their change warning does not fire immediately).
internal sealed class StableFileTracker
{
    private readonly Dictionary<string, (long Size, DateTime LastWriteUtc, int Observations)> _seen =
        new(StringComparer.OrdinalIgnoreCase);

    public bool Observe(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) { _seen.Remove(path); return false; }
        if (_seen.TryGetValue(path, out var previous) &&
            previous.Size == info.Length && previous.LastWriteUtc == info.LastWriteTimeUtc)
        {
            _seen[path] = (info.Length, info.LastWriteTimeUtc, previous.Observations + 1);
            return previous.Observations + 1 >= 2;
        }
        _seen[path] = (info.Length, info.LastWriteTimeUtc, 1);
        return false;
    }

    public void Forget(string path) => _seen.Remove(path);
    public void Clear() => _seen.Clear();
}

internal static class ShellIntegrationCommand
{
    public const string MenuLabel = "Print Queueに追加";

    // Explorer passes the selected path as %1. Quoting keeps spaces intact.
    public static string Build(string executablePath) => $"\"{executablePath}\" \"%1\"";
}

internal static class QueueItemSelfTest
{
    public static void Run()
    {
        UiZoomSelfTest.Run();
        if (!QueueItem.IsSupported("report.xlsx") || !QueueItem.IsSupported("invoice.XLS") || !QueueItem.IsSupported("contract.pdf"))
            throw new InvalidOperationException("Supported documents must be accepted.");
        if (QueueItem.IsSupported("notes.txt"))
            throw new InvalidOperationException("Unsupported documents must be rejected.");

        var changedPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"{Guid.NewGuid()}.pdf");
        File.WriteAllText(changedPath, "before");
        var changed = new QueueItem(changedPath);
        File.WriteAllText(changedPath, "after");
        if (changed.GetFileChangeWarning() is null)
            throw new InvalidOperationException("Changed documents must be detected before submission.");
        File.Delete(changedPath);

        var withoutPrinter = new QueueItem(System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"{Guid.NewGuid()}.pdf"));
        withoutPrinter.SubmitToPrinter(string.Empty);
        if (withoutPrinter.Detail != "エラー: プリンターが選択されていません")
            throw new InvalidOperationException("A printer must be selected before submission.");

        var missing = new QueueItem(System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"{Guid.NewGuid()}.pdf"));
        if (missing.ExtensionLabel != "PDF" || missing.StatusLabel != "見つかりません")
            throw new InvalidOperationException("Queue display metadata must match the file and status.");
        missing.SubmitToPrinter("Test Printer");
        if (missing.Status != QueueStatus.Error)
            throw new InvalidOperationException("Missing documents must not be submitted to the printer.");

        TestParallelDispatch();
        TestPersistenceAndUndo();
        TestIntakeAndView();
        TestPrintPlanning();
        Console.WriteLine("QueueItem self-test passed.");
    }


    private static void TestPersistenceAndUndo()
    {
        var directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"print-queue-self-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var queuePath = System.IO.Path.Combine(directory, "queue.json");
            var presentPath = System.IO.Path.Combine(directory, "present.pdf");
            File.WriteAllText(presentPath, "present");
            var missingPath = System.IO.Path.Combine(directory, "missing.pdf");

            // Missing files stay in the restored queue instead of vanishing.
            QueuePersistence.Save([new QueueItem(presentPath), new QueueItem(missingPath)], queuePath);
            var (loaded, warning) = QueuePersistence.Load(queuePath);
            if (warning is not null || loaded.Count != 2 || !loaded[1].IsMissing)
                throw new InvalidOperationException("Restored queues must keep missing files visible.");

            // A second save keeps the previous generation as .bak; corrupting the
            // main file recovers from it and preserves the unreadable file.
            QueuePersistence.Save([new QueueItem(presentPath)], queuePath);
            File.WriteAllText(queuePath, "{ not json");
            var (recovered, recoveryWarning) = QueuePersistence.Load(queuePath);
            if (recoveryWarning is null || recovered.Count != 2)
                throw new InvalidOperationException("A corrupt queue must recover from the backup generation.");
            if (!Directory.EnumerateFiles(directory, "queue.json.corrupt-*.bak").Any())
                throw new InvalidOperationException("The unreadable queue file must be preserved, not overwritten.");

            // Undo restores removed items at their original positions and status.
            var first = new QueueItem(presentPath);
            var second = new QueueItem(missingPath);
            var queue = new List<QueueItem> { first, second };
            var undo = new QueueUndoStack();
            undo.Push([(1, second), (0, first)]);
            queue.Clear();
            if (!undo.CanUndo || undo.Undo(queue) != 2 || queue[0] != first || queue[1] != second || undo.CanUndo)
                throw new InvalidOperationException("Undo must restore removed items in order.");

            // Settings round-trip with clamping.
            var settingsPath = System.IO.Path.Combine(directory, "settings.json");
            SettingsPersistence.Save(new AppSettings("Printer A", true, 9.9, 10, 20, 100, 100, true, true, "  C:\\Watch  ", [new RoutingRule(" .pdf ", " Printer B "), new RoutingRule("", "")], true, false), settingsPath);
            var settings = SettingsPersistence.Load(settingsPath);
            if (settings.PrinterName != "Printer A" || !settings.PreserveOrder ||
                settings.Zoom != UiZoom.Maximum || settings.WindowWidth != 800 || settings.WindowHeight != 600 ||
                !settings.ExplorerIntegrationEnabled || !settings.WatchFolderEnabled || settings.WatchFolderPath != "C:\\Watch" ||
                settings.RoutingRules is not { Count: 1 } || settings.RoutingRules[0] != new RoutingRule(".pdf", "Printer B") ||
                !settings.MoveSubmittedToPrintedFolder || settings.CompletionToastEnabled)
                throw new InvalidOperationException("Settings must round-trip with sane clamping.");
            File.WriteAllText(settingsPath, "{ broken");
            if (SettingsPersistence.Load(settingsPath) != new AppSettings())
                throw new InvalidOperationException("Broken settings must fall back to defaults.");

            // History rotates instead of growing forever.
            var historyPath = System.IO.Path.Combine(directory, "history.log");
            HistoryLog.Append(historyPath, new string('x', 64), maxBytes: 32);
            HistoryLog.Append(historyPath, "after rotation", maxBytes: 32);
            if (!File.Exists($"{historyPath}.1") || !File.ReadAllText(historyPath).Contains("after rotation"))
                throw new InvalidOperationException("History must rotate at the size limit.");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void TestIntakeAndView()
    {
        var directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"print-queue-intake-{Guid.NewGuid():N}");
        var nested = System.IO.Path.Combine(directory, "nested");
        Directory.CreateDirectory(nested);
        try
        {
            var pdf = System.IO.Path.Combine(directory, "b.pdf");
            var xlsx = System.IO.Path.Combine(nested, "a.xlsx");
            var text = System.IO.Path.Combine(nested, "notes.txt");
            File.WriteAllText(pdf, "pdf");
            File.WriteAllText(xlsx, "xlsx");
            File.WriteAllText(text, "text");

            // Folder intake recurses, keeps supported files, counts the rest.
            var intake = FileIntake.Collect([directory, System.IO.Path.Combine(directory, "gone.pdf")]);
            if (intake.Files.Count != 2 || intake.SkippedUnsupported != 1 || intake.SkippedMissing != 1 || intake.Truncated)
                throw new InvalidOperationException("Folder intake must recurse and count skipped entries.");
            // The same file via folder and directly is collected once.
            if (FileIntake.Collect([directory, pdf]).Files.Count != 2)
                throw new InvalidOperationException("Intake must deduplicate paths case-insensitively.");

            // Command-line paths: options ignored, "--" ends option parsing.
            var parsed = CommandLineArgs.ParsePaths(["--unknown", pdf, "--", "-odd-name.pdf"]);
            if (parsed.Count != 2 || parsed[0] != pdf || parsed[1] != "-odd-name.pdf")
                throw new InvalidOperationException("Command-line parsing must keep paths and drop options.");

            // Search, filter, sort.
            var queue = new List<QueueItem> { new(pdf), new(xlsx), new(System.IO.Path.Combine(directory, "missing.pdf")) };
            if (QueueView.Apply(queue, "A.XLSX", QueueStatusFilter.All, QueueSortOrder.QueueOrder).Count != 1)
                throw new InvalidOperationException("Name search must be case-insensitive.");
            if (QueueView.Apply(queue, null, QueueStatusFilter.Missing, QueueSortOrder.QueueOrder).Count != 1)
                throw new InvalidOperationException("Missing filter must show only missing pending items.");
            var byName = QueueView.Apply(queue, null, QueueStatusFilter.All, QueueSortOrder.Name);
            if (byName[0].Name != "a.xlsx" || byName[1].Name != "b.pdf")
                throw new InvalidOperationException("Name sort must order alphabetically.");

            // Drag reorder syncs the queue to the view order.
            QueueView.SyncOrder(queue, [queue[2], queue[0], queue[1]]);
            if (queue[0].Name != "missing.pdf" || queue[1].Name != "b.pdf" || queue[2].Name != "a.xlsx")
                throw new InvalidOperationException("Reorder must sync queue order to the view.");

            // Watch folder: direct children only, supported only, stable twice.
            if (!WatchFolder.IsCandidate(pdf, directory) || WatchFolder.IsCandidate(text, directory) ||
                WatchFolder.IsCandidate(pdf, nested))
                throw new InvalidOperationException("Watch candidates must be supported files under the folder.");
            var scanned = WatchFolder.Scan(directory);
            if (scanned.Count != 1 || scanned[0] != pdf)
                throw new InvalidOperationException("Watch scan must list supported direct children only.");
            var tracker = new StableFileTracker();
            if (tracker.Observe(pdf) || !tracker.Observe(pdf))
                throw new InvalidOperationException("A file is stable only after two identical observations.");
            File.AppendAllText(pdf, "more");
            if (tracker.Observe(pdf))
                throw new InvalidOperationException("A changed file must restart stability observation.");

            if (ShellIntegrationCommand.Build(@"C:\Program Files\AYP\PrintQueueApp.WinUI.exe") !=
                "\"C:\\Program Files\\AYP\\PrintQueueApp.WinUI.exe\" \"%1\"")
                throw new InvalidOperationException("Explorer command must quote the exe path and %1.");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }


    private static void TestPrintPlanning()
    {
        var directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"print-queue-plan-{Guid.NewGuid():N}");
        var sub = System.IO.Path.Combine(directory, "経理");
        Directory.CreateDirectory(sub);
        try
        {
            var pdfPath = System.IO.Path.Combine(sub, "請求書2026.pdf");
            var xlsxPath = System.IO.Path.Combine(directory, "集計.xlsx");
            File.WriteAllBytes(pdfPath, System.Text.Encoding.ASCII.GetBytes(
                "%PDF-1.4\n1 0 obj<</Type/Pages/Count 2>>endobj\n" +
                "2 0 obj<</Type/Page/Parent 1 0 R>>endobj\n3 0 obj<</Type /Page /Parent 1 0 R>>endobj\n%%EOF"));
            File.WriteAllText(xlsxPath, "xlsx");
            var pdf = new QueueItem(pdfPath);
            var xlsx = new QueueItem(xlsxPath);

            // Routing: extension, wildcard, folder, contains; first match wins;
            // disabled and unmatched fall back to the manual selection.
            var rules = new List<RoutingRule>
            {
                new("請求書", "Printer Name", Enabled: false),
                new(".pdf", "Printer PDF"),
                new("*集計*", "Printer Excel"),
            };
            if (PrinterRouting.Resolve(pdf, rules, "Manual").PrinterName != "Printer PDF" ||
                PrinterRouting.Resolve(xlsx, rules, "Manual").PrinterName != "Printer Excel" ||
                PrinterRouting.Resolve(xlsx, [new RoutingRule("経理\\", "Printer Folder")], "Manual").PrinterName != "Manual" ||
                PrinterRouting.Resolve(pdf, [new RoutingRule("経理\\", "Printer Folder")], "Manual").PrinterName != "Printer Folder" ||
                PrinterRouting.Resolve(pdf, null, "Manual").PrinterName != "Manual" ||
                PrinterRouting.Resolve(pdf, [], "Manual").Rule is not null)
                throw new InvalidOperationException("Routing must resolve by rule shape with manual fallback.");
            if (!PrinterRouting.WildcardMatch("請求書2026.pdf", "請求書*.pdf") ||
                PrinterRouting.WildcardMatch("請求書2026.pdf", "領収書*"))
                throw new InvalidOperationException("Wildcard matching must be case-insensitive and anchored.");

            // Copies clamp and persist through the snapshot.
            pdf.SetCopies(0);
            if (pdf.Copies != 1) throw new InvalidOperationException("Copies must clamp to at least 1.");
            pdf.SetCopies(500);
            if (pdf.Copies != 99) throw new InvalidOperationException("Copies must clamp to at most 99.");
            pdf.SetCopies(3);
            if (QueueItem.FromSnapshot(pdf.ToSnapshot()).Copies != 3)
                throw new InvalidOperationException("Copies must survive the queue snapshot.");
            // Old queue.json without Copies reads as 1.
            var oldJson = "[{\"Path\":\"" + pdfPath.Replace("\\", "\\\\") + "\",\"Status\":0,\"Detail\":\"待機中\",\"SubmittedAt\":null,\"PrinterName\":null}]";
            var oldPath = System.IO.Path.Combine(directory, "old-queue.json");
            File.WriteAllText(oldPath, oldJson);
            if (QueuePersistence.Load(oldPath).Items is not [{ Copies: 1 }])
                throw new InvalidOperationException("Old queue files without copies must load as 1 copy.");

            // PDF pages: counted, shown in meta, unreadable stays null.
            if (pdf.PageCount != 2 || !pdf.MetaLabel.Contains("2ページ") || !pdf.MetaLabel.Contains("3部"))
                throw new InvalidOperationException("PDF page count and copies must show in the meta label.");
            if (xlsx.PageCount is not null ||
                PdfPageCounter.CountPages(System.Text.Encoding.ASCII.GetBytes("not a pdf")) is not null ||
                PdfPageCounter.CountPages(System.Text.Encoding.ASCII.GetBytes("%PDF-1.4 no objects")) is not null)
                throw new InvalidOperationException("Unreadable PDFs must report no page count.");
            if (PdfPageCounter.CountPages(System.Text.Encoding.ASCII.GetBytes(
                    "%PDF-1.4 1 0 obj<</Type /Pages /Count 7>>endobj")) != 7)
                throw new InvalidOperationException("Pages /Count fallback must be used when no page objects are visible.");

            // Mover: only submitted files move, collisions rename, no re-move.
            var pending = new QueueItem(xlsxPath);
            if (SubmittedFileMover.Move(pending) is not null || !File.Exists(xlsxPath))
                throw new InvalidOperationException("Pending files must not be moved.");
            var firstCandidate = SubmittedFileMover.PlanDestination(xlsxPath, _ => false);
            var planned = SubmittedFileMover.PlanDestination(xlsxPath, path => path == firstCandidate);
            if (!planned.EndsWith("集計 (2).xlsx"))
                throw new InvalidOperationException("Move destination must avoid collisions by renaming.");
            var submitted = QueueItem.FromSnapshot(new QueueItemSnapshot(
                xlsxPath, QueueStatus.Submitted, "送信済み", DateTimeOffset.Now, "Printer Excel"));
            var moved = SubmittedFileMover.Move(submitted);
            if (moved is null || File.Exists(xlsxPath) || !File.Exists(moved) ||
                submitted.Path != moved || !SubmittedFileMover.IsInPrintedFolder(moved) ||
                SubmittedFileMover.Move(submitted) is not null)
                throw new InvalidOperationException("Submitted files must move once into the printed folder.");

            // Printer status bits.
            if (PrinterStatus.Describe(0) != "利用可能" || PrinterStatus.NeedsAttention(0))
                throw new InvalidOperationException("Idle printer must read as available.");
            var offlinePaperOut = 0x80u | 0x10u;
            if (!PrinterStatus.Describe(offlinePaperOut).Contains("オフライン") ||
                !PrinterStatus.Describe(offlinePaperOut).Contains("用紙切れ") ||
                !PrinterStatus.NeedsAttention(offlinePaperOut) ||
                PrinterStatus.NeedsAttention(0x400u))
                throw new InvalidOperationException("Status bits must describe and flag attention states.");

            // Schedule: next occurrence rolls to tomorrow once passed.
            var now = new DateTimeOffset(2026, 12, 22, 15, 0, 0, TimeSpan.FromHours(9));
            if (SchedulePlan.NextOccurrence(new TimeOnly(16, 30), now) != now.AddHours(1.5) ||
                SchedulePlan.NextOccurrence(new TimeOnly(9, 0), now) != now.AddHours(18) ||
                !SchedulePlan.IsDue(now, now) || SchedulePlan.IsDue(now.AddMinutes(1), now))
                throw new InvalidOperationException("Schedule next-occurrence and due checks must hold.");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void TestParallelDispatch()
    {
        if (QueueBatch.MaxParallelSubmissions <= 1)
            throw new InvalidOperationException("Queue submissions must allow parallel work.");

        using var started = new CountdownEvent(QueueBatch.MaxParallelSubmissions);
        using var release = new ManualResetEventSlim();
        var entered = 0;
        var dispatch = QueueBatch.RunAsync(
            Enumerable.Range(0, QueueBatch.MaxParallelSubmissions * 2),
            _ =>
            {
                var position = Interlocked.Increment(ref entered);
                if (position <= QueueBatch.MaxParallelSubmissions)
                    started.Signal();
                release.Wait();
            });

        var reachedLimit = started.Wait(TimeSpan.FromSeconds(15));
        if (reachedLimit)
            Thread.Sleep(100);
        var enteredBeforeRelease = Volatile.Read(ref entered);
        release.Set();
        dispatch.GetAwaiter().GetResult();

        if (!reachedLimit || enteredBeforeRelease != QueueBatch.MaxParallelSubmissions)
            throw new InvalidOperationException("Queue submissions must start in parallel and respect the limit.");
    }
}

internal static class UiZoom
{
    internal const double Minimum = 0.8;
    internal const double Maximum = 1.6;
    internal const double Default = 1.0;
    internal const double Step = 0.1;

    internal static double Clamp(double value)
        => Math.Clamp(Math.Round(value, 1), Minimum, Maximum);

    internal static double Decrease(double value) => Clamp(value - Step);

    internal static double Increase(double value) => Clamp(value + Step);

    internal static string Label(double value) => $"{Clamp(value) * 100:0}%";

    // Window size that keeps the same amount of UI visible after a zoom change:
    // scale by the zoom ratio, then clamp to the minimum size and the work area.
    internal static (int Width, int Height) ResizedWindowSize(
        int width, int height, double fromZoom, double toZoom, int maxWidth, int maxHeight)
    {
        var ratio = Clamp(toZoom) / Clamp(fromZoom);
        var newWidth = (int)Math.Round(width * ratio);
        var newHeight = (int)Math.Round(height * ratio);
        newWidth = Math.Clamp(newWidth, 800, Math.Max(800, maxWidth));
        newHeight = Math.Clamp(newHeight, 600, Math.Max(600, maxHeight));
        return (newWidth, newHeight);
    }
}

internal static class UiZoomSelfTest
{
    internal static void Run()
    {
        if (UiZoom.Clamp(0.1) != UiZoom.Minimum || UiZoom.Clamp(2.0) != UiZoom.Maximum)
            throw new InvalidOperationException("UI zoom must stay within its supported range.");
        if (UiZoom.Decrease(UiZoom.Minimum) != UiZoom.Minimum || UiZoom.Increase(UiZoom.Maximum) != UiZoom.Maximum)
            throw new InvalidOperationException("UI zoom buttons must respect their limits.");
        if (UiZoom.Label(UiZoom.Default) != "100%")
            throw new InvalidOperationException("UI zoom labels must show the percentage.");
        if (UiZoom.ResizedWindowSize(1100, 760, 1.0, 1.6, 3840, 2160) != (1760, 1216))
            throw new InvalidOperationException("Zooming in must grow the window by the zoom ratio.");
        if (UiZoom.ResizedWindowSize(1760, 1216, 1.6, 0.8, 3840, 2160) != (880, 608))
            throw new InvalidOperationException("Zooming out must shrink the window by the zoom ratio.");
        if (UiZoom.ResizedWindowSize(1100, 760, 1.0, 1.6, 1500, 1000) != (1500, 1000))
            throw new InvalidOperationException("Zoom resizing must stay inside the work area.");
        if (UiZoom.ResizedWindowSize(1100, 760, 1.0, 1.0, 3840, 2160) != (1100, 760))
            throw new InvalidOperationException("Unchanged zoom must not resize the window.");
    }
}
