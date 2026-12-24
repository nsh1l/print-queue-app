using System.Text;
using System.Text.RegularExpressions;

namespace PrintQueueApp.WinUI;

// A routing rule: Match is interpreted by shape so one text field covers the
// three cases without a mode picker.
//   ".pdf"        -> extension
//   "*請求書*"    -> file-name wildcard (* and ?)
//   "経理\" / "/" -> folder path contains
//   "請求書"      -> file name contains
// First enabled matching rule wins; no match keeps the manually selected printer.
public sealed record RoutingRule(string Match, string PrinterName, bool Enabled = true)
{
    public RoutingRule Sanitized() => this with
    {
        Match = Match?.Trim() ?? string.Empty,
        PrinterName = PrinterName?.Trim() ?? string.Empty,
    };

    public bool IsValid => !string.IsNullOrWhiteSpace(Match) && !string.IsNullOrWhiteSpace(PrinterName);
}

internal static class PrinterRouting
{
    public static (string PrinterName, RoutingRule? Rule) Resolve(
        QueueItem item, IReadOnlyList<RoutingRule>? rules, string fallbackPrinter)
    {
        if (rules is not null)
        {
            foreach (var rule in rules)
            {
                if (rule.Enabled && rule.IsValid && Matches(item, rule.Match.Trim()))
                    return (rule.PrinterName.Trim(), rule);
            }
        }
        return (fallbackPrinter, null);
    }

    internal static bool Matches(QueueItem item, string match)
    {
        if (match.Length == 0) return false;
        if (match.StartsWith('.') && !match.Contains('*') && !match.Contains('?'))
            return string.Equals(System.IO.Path.GetExtension(item.Path), match, StringComparison.OrdinalIgnoreCase);
        if (match.Contains('*') || match.Contains('?'))
            return WildcardMatch(item.Name, match);
        if (match.Contains('\\') || match.Contains('/'))
            return item.DirectoryPath.Contains(match.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
        return item.Name.Contains(match, StringComparison.OrdinalIgnoreCase);
    }

    // Classic two-pointer wildcard match, case-insensitive.
    internal static bool WildcardMatch(string text, string pattern)
    {
        int t = 0, p = 0, star = -1, retry = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length &&
                (pattern[p] == '?' || char.ToUpperInvariant(pattern[p]) == char.ToUpperInvariant(text[t])))
            { t++; p++; }
            else if (p < pattern.Length && pattern[p] == '*')
            { star = p++; retry = t; }
            else if (star >= 0)
            { p = star + 1; t = ++retry; }
            else return false;
        }
        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }
}

// One planned submission: an item, its resolved printer, and how many times
// the printto verb is invoked (the verb has no copies parameter).
internal sealed record SubmissionJob(QueueItem Item, string PrinterName)
{
    public int Copies => Item.Copies;
}

internal static class SubmittedFileMover
{
    public const string FolderName = "印刷済み";

    // Destination for a submitted file: a 印刷済み folder beside the original.
    // Name collisions get " (2)", " (3)", ... instead of overwriting.
    public static string PlanDestination(string path, Func<string, bool>? exists = null)
    {
        exists ??= File.Exists;
        var directory = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path)) ?? string.Empty;
        var folder = System.IO.Path.Combine(directory, FolderName);
        var name = System.IO.Path.GetFileNameWithoutExtension(path);
        var extension = System.IO.Path.GetExtension(path);
        var candidate = System.IO.Path.Combine(folder, name + extension);
        for (var suffix = 2; exists(candidate); suffix++)
            candidate = System.IO.Path.Combine(folder, $"{name} ({suffix}){extension}");
        return candidate;
    }

    public static bool IsInPrintedFolder(string path)
        => string.Equals(
            System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path)) ?? string.Empty),
            FolderName, StringComparison.OrdinalIgnoreCase);

    // Moves a successfully submitted file. Returns the new path, or null when
    // there is nothing to move (not submitted, missing, already moved).
    public static string? Move(QueueItem item)
    {
        if (item.Status != QueueStatus.Submitted || !File.Exists(item.Path) || IsInPrintedFolder(item.Path))
            return null;
        var destination = PlanDestination(item.Path);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(destination)!);
        File.Move(item.Path, destination);
        item.MarkMoved(destination);
        return destination;
    }
}

internal static class PdfPageCounter
{
    // Best-effort page count without a PDF library: count "/Type /Page"
    // objects in the raw bytes; fall back to the largest "/Count" near a
    // "/Type /Pages" node. Compressed object streams can hide both, in which
    // case null is returned and the UI shows nothing rather than a wrong number.
    private const long MaxBytesToScan = 64 * 1024 * 1024;

    public static int? CountPages(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length == 0 || info.Length > MaxBytesToScan) return null;
            return CountPages(File.ReadAllBytes(path));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static int? CountPages(byte[] bytes)
    {
        if (bytes.Length < 5 || Encoding.ASCII.GetString(bytes, 0, 5) != "%PDF-")
            return null;
        var text = Encoding.Latin1.GetString(bytes);
        var pages = Regex.Matches(text, @"/Type\s*/Page(?![\w])").Count;
        if (pages > 0) return pages;
        var counts = Regex.Matches(text, @"/Type\s*/Pages\b[^>]*?/Count\s+(\d+)", RegexOptions.Singleline)
            .Select(match => int.TryParse(match.Groups[1].Value, out var count) ? count : 0)
            .Where(count => count > 0)
            .ToList();
        return counts.Count > 0 ? counts.Max() : null;
    }
}

internal static class PrinterStatus
{
    // PRINTER_STATUS_* bits from winspool.h.
    private static readonly (uint Bit, string Label, bool Attention)[] Bits =
    [
        (0x00000001, "一時停止", true),
        (0x00000002, "エラー", true),
        (0x00000004, "削除待ち", false),
        (0x00000008, "紙詰まり", true),
        (0x00000010, "用紙切れ", true),
        (0x00000020, "手差し待ち", true),
        (0x00000040, "用紙の問題", true),
        (0x00000080, "オフライン", true),
        (0x00000100, "入出力中", false),
        (0x00000200, "ビジー", false),
        (0x00000400, "印刷中", false),
        (0x00000800, "排紙トレイ満杯", true),
        (0x00001000, "利用不可", true),
        (0x00002000, "待機中", false),
        (0x00004000, "処理中", false),
        (0x00008000, "初期化中", false),
        (0x00010000, "ウォームアップ中", false),
        (0x00020000, "トナー残量少", false),
        (0x00040000, "トナー切れ", true),
        (0x00080000, "ページ排出中", false),
        (0x00100000, "ユーザー対応待ち", true),
        (0x00200000, "メモリ不足", true),
        (0x00400000, "ドア開", true),
        (0x00800000, "サーバー状態不明", true),
        (0x01000000, "省電力", false),
    ];

    public static string Describe(uint status)
    {
        if (status == 0) return "利用可能";
        var labels = Bits.Where(bit => (status & bit.Bit) != 0).Select(bit => bit.Label).ToList();
        return labels.Count > 0 ? string.Join("・", labels) : $"状態不明 (0x{status:X})";
    }

    // States where submitting now is likely to stall. The user may still
    // proceed; this only drives the pre-submit warning.
    public static bool NeedsAttention(uint status)
        => Bits.Any(bit => bit.Attention && (status & bit.Bit) != 0);
}

internal static class SchedulePlan
{
    // Next occurrence of a wall-clock time: today if still ahead, else tomorrow.
    public static DateTimeOffset NextOccurrence(TimeOnly time, DateTimeOffset now)
    {
        var today = new DateTimeOffset(now.Date.Add(time.ToTimeSpan()), now.Offset);
        return today > now ? today : today.AddDays(1);
    }

    public static bool IsDue(DateTimeOffset scheduled, DateTimeOffset now) => now >= scheduled;
}
