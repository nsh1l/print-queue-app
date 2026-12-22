using System.Collections.ObjectModel;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace PrintQueueApp.WinUI;

public sealed partial class MainWindow : Window
{
    private readonly List<QueueItem> _queue = [];
    private readonly ObservableCollection<QueueItem> _view = [];
    private readonly StableFileTracker _stableFiles = new();
    private readonly HashSet<string> _watchBaseline = new(StringComparer.OrdinalIgnoreCase);
    private DispatcherTimer? _watchTimer;
    private readonly QueueUndoStack _undo = new();
    private readonly DispatcherTimer _healthTimer;
    private AppSettings _settings = new();
    private bool _isSubmitting;
    private bool _isUpdatingZoom;
    private double _appliedZoom = UiZoom.Default;
    private bool _isLoadingSettings = true;
    private int _lastMissingCount;
    private DateTimeOffset? _scheduledAt;
    private DispatcherTimer? _scheduleTimer;

    public MainWindow()
    {
        _settings = SettingsPersistence.Load();
        _isUpdatingZoom = true;
        InitializeComponent();
        _isUpdatingZoom = false;
        UpdateZoomControls(_settings.Zoom);
        _appliedZoom = UiZoom.Clamp(_settings.Zoom);
        MainScrollViewer.Loaded += (_, _) => SetZoom(_settings.Zoom);
        Title = "AYP Print-Queue";
        var width = _settings.WindowWidth ?? 1100;
        var height = _settings.WindowHeight ?? 760;
        if (_settings.WindowX is int windowX && _settings.WindowY is int windowY)
            AppWindow.MoveAndResize(new RectInt32(windowX, windowY, width, height));
        else
            AppWindow.Resize(new SizeInt32(width, height));
        PreserveOrderCheckBox.IsChecked = _settings.PreserveOrder;
        PreserveOrderCheckBox.Checked += (_, _) => SaveSettings();
        PreserveOrderCheckBox.Unchecked += (_, _) => SaveSettings();
        ExplorerIntegrationToggle.IsChecked = _settings.ExplorerIntegrationEnabled;
        MoveSubmittedToggle.IsChecked = _settings.MoveSubmittedToPrintedFolder;
        CompletionToastToggle.IsChecked = _settings.CompletionToastEnabled;
        WatchFolderToggle.IsChecked = _settings.WatchFolderEnabled;
        QueueList.ItemsSource = _view;
        Closed += (_, _) =>
        {
            SaveSettings();
            SaveQueue();
        };
        var (restored, loadWarning) = QueuePersistence.Load();
        _queue.AddRange(restored);
        _lastMissingCount = _queue.Count(item => item.IsMissing);
        LoadPrinters();
        _isLoadingSettings = false;
        RefreshQueue(loadWarning ?? "前回のキューを読み込みました。再送は手動で実行してください");
        if (_settings.ExplorerIntegrationEnabled)
        {
            // Re-register so the menu follows the exe if the folder moved.
            try { ShellIntegration.Apply(true); }
            catch (Exception exception) { SetStatus($"右クリック連携を更新できませんでした: {exception.Message}"); }
        }
        if (_settings.WatchFolderEnabled)
            StartWatching();
        if (Program.StartupPaths.Count > 0)
            AddPaths(Program.StartupPaths);

        _healthTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _healthTimer.Tick += (_, _) => RefreshPrinterHealth();
        _healthTimer.Start();
        RefreshPrinterHealth();
    }

    private void OnZoomOutClick(object sender, RoutedEventArgs eventArgs)
        => SetZoom(UiZoom.Decrease(MainScrollViewer.ZoomFactor));

    private void OnZoomInClick(object sender, RoutedEventArgs eventArgs)
        => SetZoom(UiZoom.Increase(MainScrollViewer.ZoomFactor));

    private void OnZoomResetClick(object sender, RoutedEventArgs eventArgs)
        => SetZoom(UiZoom.Default);

    private void OnZoomSliderValueChanged(object sender, RangeBaseValueChangedEventArgs eventArgs)
    {
        if (!_isUpdatingZoom)
            SetZoom(eventArgs.NewValue);
    }

    private void OnMainScrollViewerViewChanged(object sender, ScrollViewerViewChangedEventArgs eventArgs)
    {
        UpdateZoomControls(MainScrollViewer.ZoomFactor);
        ResizeWindowForZoom(MainScrollViewer.ZoomFactor);
    }

    private void SetZoom(double zoomFactor)
    {
        var target = UiZoom.Clamp(zoomFactor);
        UpdateZoomControls(target);
        ResizeWindowForZoom(target);
        if (Math.Abs(MainScrollViewer.ZoomFactor - target) > 0.001)
            MainScrollViewer.ChangeView(0, 0, (float)target);
    }

    // ScrollViewer zoom alone only scales the content inside a fixed window,
    // clipping the UI. Grow/shrink the window by the same ratio so the same
    // amount of UI stays visible. Maximized/full-screen windows are left alone.
    private void ResizeWindowForZoom(double zoomFactor)
    {
        var target = UiZoom.Clamp(zoomFactor);
        if (Math.Abs(target - _appliedZoom) <= 0.001)
            return;
        var fromZoom = _appliedZoom;
        _appliedZoom = target;
        if (AppWindow.Presenter is OverlappedPresenter presenter &&
            presenter.State != OverlappedPresenterState.Restored)
            return;
        var workArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        var (width, height) = UiZoom.ResizedWindowSize(
            AppWindow.Size.Width, AppWindow.Size.Height, fromZoom, target, workArea.Width, workArea.Height);
        var x = Math.Clamp(AppWindow.Position.X, workArea.X, Math.Max(workArea.X, workArea.X + workArea.Width - width));
        var y = Math.Clamp(AppWindow.Position.Y, workArea.Y, Math.Max(workArea.Y, workArea.Y + workArea.Height - height));
        AppWindow.MoveAndResize(new RectInt32(x, y, width, height));
    }

    private void UpdateZoomControls(double zoomFactor)
    {
        var target = UiZoom.Clamp(zoomFactor);
        _isUpdatingZoom = true;
        ZoomSlider.Value = target;
        _isUpdatingZoom = false;
        ZoomLevelText.Text = UiZoom.Label(target);
        _settings = _settings with { Zoom = target };
        ZoomOutButton.IsEnabled = target > UiZoom.Minimum;
        ZoomInButton.IsEnabled = target < UiZoom.Maximum;
    }

    private async void OnChooseFilesClick(object sender, RoutedEventArgs eventArgs)
    {
        try
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".xlsx");
            picker.FileTypeFilter.Add(".xls");
            picker.FileTypeFilter.Add(".xlsm");
            picker.FileTypeFilter.Add(".pdf");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            var files = await picker.PickMultipleFilesAsync();
            AddPaths(files.Select(file => file.Path));
        }
        catch (Exception exception) { SetStatus($"ファイル選択に失敗しました: {exception.Message}"); }
    }

    private void OnDragOver(object sender, DragEventArgs eventArgs)
    {
        if (_isSubmitting) return;
        if (eventArgs.DataView.Contains(StandardDataFormats.StorageItems))
            eventArgs.AcceptedOperation = DataPackageOperation.Copy;
    }

    private async void OnDrop(object sender, DragEventArgs eventArgs)
    {
        if (!eventArgs.DataView.Contains(StandardDataFormats.StorageItems)) return;
        try
        {
            var items = await eventArgs.DataView.GetStorageItemsAsync();
            AddPaths(items.Select(item => item.Path));
        }
        catch (Exception exception) { SetStatus($"ドロップしたファイルを読み取れませんでした: {exception.Message}"); }
    }

    // Entry point for every intake route: picker, drop (files and folders),
    // command-line arguments forwarded from later launches, watch folder.
    internal void AddPaths(IEnumerable<string> paths)
    {
        if (_isSubmitting) return;
        var intake = FileIntake.Collect(paths);
        var added = 0;
        var duplicate = 0;
        var knownPaths = _queue.Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var path in intake.Files)
        {
            if (!knownPaths.Add(path)) { duplicate++; continue; }
            _queue.Add(new QueueItem(path));
            added++;
            RecordHistory($"追加: {path}");
        }

        var details = new List<string>();
        if (added > 0) details.Add($"{added}件追加");
        if (duplicate > 0) details.Add($"重複{duplicate}件を除外");
        if (intake.SkippedUnsupported > 0) details.Add($"未対応形式{intake.SkippedUnsupported}件を除外");
        if (intake.SkippedMissing > 0) details.Add($"見つからない{intake.SkippedMissing}件を除外");
        if (intake.Truncated) details.Add($"上限{FileIntake.MaxFilesPerIntake}件で打ち切り");
        RefreshQueue(details.Count == 0 ? "追加できるファイルがありません" : string.Join("、", details));
    }

    private async void OnChooseFolderClick(object sender, RoutedEventArgs eventArgs)
    {
        var folder = await PickFolderAsync();
        if (folder is not null)
            AddPaths([folder]);
    }

    private async Task<string?> PickFolderAsync()
    {
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            var folder = await picker.PickSingleFolderAsync();
            return folder?.Path;
        }
        catch (Exception exception)
        {
            SetStatus($"フォルダ選択に失敗しました: {exception.Message}");
            return null;
        }
    }

    private void OnExplorerIntegrationClick(object sender, RoutedEventArgs eventArgs)
    {
        var enabled = ExplorerIntegrationToggle.IsChecked == true;
        try
        {
            ShellIntegration.Apply(enabled);
            _settings = _settings with { ExplorerIntegrationEnabled = enabled };
            SaveSettings();
            SetStatus(enabled ? "右クリック・送る連携を登録しました" : "右クリック・送る連携を解除しました");
        }
        catch (Exception exception)
        {
            ExplorerIntegrationToggle.IsChecked = !enabled;
            SetStatus($"右クリック連携を変更できませんでした: {exception.Message}");
        }
    }

    private async void OnWatchFolderToggleClick(object sender, RoutedEventArgs eventArgs)
    {
        if (WatchFolderToggle.IsChecked == true)
        {
            if (_settings.WatchFolderPath is null)
            {
                var folder = await PickFolderAsync();
                if (folder is null)
                {
                    WatchFolderToggle.IsChecked = false;
                    return;
                }
                _settings = _settings with { WatchFolderPath = folder };
            }
            _settings = _settings with { WatchFolderEnabled = true };
            SaveSettings();
            StartWatching();
            SetStatus($"監視フォルダを開始しました: {_settings.WatchFolderPath}");
        }
        else
        {
            _settings = _settings with { WatchFolderEnabled = false };
            SaveSettings();
            StopWatching();
            SetStatus("監視フォルダを停止しました");
        }
    }

    private async void OnChooseWatchFolderClick(object sender, RoutedEventArgs eventArgs)
    {
        var folder = await PickFolderAsync();
        if (folder is null) return;
        _settings = _settings with { WatchFolderPath = folder };
        SaveSettings();
        if (_settings.WatchFolderEnabled)
            StartWatching();
        SetStatus($"監視フォルダ: {folder}");
    }

    private void StartWatching()
    {
        StopWatching();
        if (_settings.WatchFolderPath is not { } folder) return;
        // Files already sitting there are the baseline, not new arrivals;
        // only files dropped after watching starts are queued.
        _watchBaseline.Clear();
        foreach (var path in WatchFolder.Scan(folder))
            _watchBaseline.Add(path);
        _stableFiles.Clear();
        _watchTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _watchTimer.Tick += (_, _) => ScanWatchFolder();
        _watchTimer.Start();
    }

    private void StopWatching()
    {
        _watchTimer?.Stop();
        _watchTimer = null;
    }

    private void ScanWatchFolder()
    {
        if (_isSubmitting || _settings.WatchFolderPath is not { } folder) return;
        var knownPaths = _queue.Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ready = new List<string>();
        foreach (var path in WatchFolder.Scan(folder))
        {
            if (_watchBaseline.Contains(path) || knownPaths.Contains(path)) continue;
            // Wait until the copy settles (same size/mtime on two scans).
            if (_stableFiles.Observe(path))
                ready.Add(path);
        }
        if (ready.Count == 0) return;
        foreach (var path in ready)
        {
            _watchBaseline.Add(path);
            _stableFiles.Forget(path);
        }
        AddPaths(ready);
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs eventArgs) => RefreshQueue();

    private void OnViewOptionChanged(object sender, SelectionChangedEventArgs eventArgs)
    {
        if (!_isLoadingSettings)
            RefreshQueue();
    }

    private bool IsPlainQueueView =>
        string.IsNullOrWhiteSpace(SearchBox.Text) &&
        StatusFilterComboBox.SelectedIndex <= 0 &&
        SortComboBox.SelectedIndex <= 0;

    private void OnDragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs eventArgs)
    {
        if (_isSubmitting || !IsPlainQueueView) return;
        QueueView.SyncOrder(_queue, _view.ToList());
        RecordHistory("ドラッグで順番変更");
        RefreshQueue("キューの順番を変更しました");
    }

    private void OnSelectAllInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs eventArgs)
    {
        QueueList.SelectAll();
        eventArgs.Handled = true;
    }

    private void OnQueueSelectionChanged(object sender, SelectionChangedEventArgs eventArgs)
    {
        var selected = QueueList.SelectedItems.Cast<QueueItem>().ToList();
        RemoveButton.IsEnabled = !_isSubmitting && selected.Count > 0;
        CopiesButton.IsEnabled = !_isSubmitting && selected.Count > 0;
        MoveUpButton.IsEnabled = !_isSubmitting && IsPlainQueueView && selected.Count == 1 && _queue.IndexOf(selected[0]) > 0;
        MoveDownButton.IsEnabled = !_isSubmitting && IsPlainQueueView && selected.Count == 1 && _queue.IndexOf(selected[0]) < _queue.Count - 1;
        if (!_isSubmitting) UpdateSelectionButtons();
    }

    private void OnMoveUpClick(object sender, RoutedEventArgs eventArgs) => MoveSelected(-1);
    private void OnMoveDownClick(object sender, RoutedEventArgs eventArgs) => MoveSelected(1);

    private void MoveSelected(int offset)
    {
        if (_isSubmitting || QueueList.SelectedItems.Count != 1) return;
        var item = QueueList.SelectedItems.Cast<QueueItem>().Single();
        var oldIndex = _queue.IndexOf(item);
        var newIndex = oldIndex + offset;
        if (newIndex < 0 || newIndex >= _queue.Count) return;
        _queue.RemoveAt(oldIndex);
        _queue.Insert(newIndex, item);
        RecordHistory($"順番変更: {item.Name}");
        RefreshQueue("キューの順番を変更しました");
        QueueList.SelectedItem = item;
    }

    private void OnRemoveSelectedClick(object sender, RoutedEventArgs eventArgs)
    {
        if (_isSubmitting) return;
        var selected = QueueList.SelectedItems.Cast<QueueItem>().ToHashSet();
        _undo.Push(_queue.Select((item, index) => (index, item)).Where(pair => selected.Contains(pair.item)));
        _queue.RemoveAll(item => selected.Contains(item));
        if (selected.Count > 0) RecordHistory($"削除: {selected.Count}件");
        RefreshQueue(selected.Count > 0 ? $"{selected.Count}件削除しました（Ctrl+Zで元に戻せます）" : null);
    }

    private void OnUndoClick(object sender, RoutedEventArgs eventArgs)
    {
        if (_isSubmitting) return;
        var restored = _undo.Undo(_queue);
        if (restored > 0) RecordHistory($"元に戻す: {restored}件");
        RefreshQueue(restored > 0 ? $"{restored}件を元に戻しました" : "元に戻せるものがありません");
    }

    private void OnClearClick(object sender, RoutedEventArgs eventArgs)
    {
        if (_isSubmitting || _queue.Count == 0) return;
        _undo.Push(_queue.Select((item, index) => (index, item)));
        _queue.Clear();
        RecordHistory("キューをクリア");
        RefreshQueue("キューをクリアしました（Ctrl+Zで元に戻せます）");
    }

    private async void OnPrintAllClick(object sender, RoutedEventArgs eventArgs)
        => await SubmitBatchAsync(_queue.Where(item => item.Status == QueueStatus.Pending).ToList(), "送信");

    private async void OnResendClick(object sender, RoutedEventArgs eventArgs)
        => await SubmitBatchAsync(_queue.Where(item => item.Status == QueueStatus.Submitted).ToList(), "再送");

    private async void OnRetryErrorsClick(object sender, RoutedEventArgs eventArgs)
        => await SubmitBatchAsync(_queue.Where(item => item.Status == QueueStatus.Error).ToList(), "エラー再送", true);

    private async void OnSendSelectedClick(object sender, RoutedEventArgs eventArgs)
        => await SubmitBatchAsync(SelectedItems(item => item.Status == QueueStatus.Pending), "選択送信");

    private async void OnResendSelectedClick(object sender, RoutedEventArgs eventArgs)
        => await SubmitBatchAsync(SelectedItems(item => item.Status == QueueStatus.Submitted), "選択再送");

    private async void OnRetrySelectedErrorsClick(object sender, RoutedEventArgs eventArgs)
        => await SubmitBatchAsync(SelectedItems(item => item.Status == QueueStatus.Error), "選択エラー再送", true);

    private IReadOnlyList<QueueItem> SelectedItems(Func<QueueItem, bool> predicate)
        => QueueList.SelectedItems.Cast<QueueItem>().Where(predicate).ToList();

    private async Task SubmitBatchAsync(
        IReadOnlyList<QueueItem> items, string action, bool resetErrors = false, bool skipConfirmation = false)
    {
        if (PrinterComboBox.SelectedItem is not string printerName)
        {
            SetStatus("プリンターを選択してください");
            return;
        }
        if (items.Count == 0) return;
        if (skipConfirmation)
        {
            // A scheduled run must not pop a dialog nobody is watching:
            // changed/missing files abort the whole batch instead.
            var warnings = items.Select(item => item.GetFileChangeWarning()).Count(warning => warning is not null);
            if (warnings > 0)
            {
                SetStatus($"予約送信を中止しました（状態に問題のあるファイル{warnings}件）");
                RecordHistory($"予約送信中止: 警告{warnings}件");
                ShowCompletionToast(0, warnings);
                return;
            }
        }
        else if (!await ConfirmChangedFilesAsync(items)) return;

        var jobs = items
            .Select(item => new SubmissionJob(item, PrinterRouting.Resolve(item, _settings.RoutingRules, printerName).PrinterName))
            .ToList();
        if (!skipConfirmation)
        {
            var lines = jobs.Select(job =>
                $"・{job.Item.Name} → {job.PrinterName}" +
                (job.Copies > 1 ? $" ×{job.Copies}部" : string.Empty) +
                (job.Item.PageCount is int pages ? $"（{pages}ページ）" : string.Empty));
            var totalPages = jobs.Sum(job => (job.Item.PageCount ?? 0) * job.Copies);
            var warnings = jobs.Select(job => job.PrinterName).Distinct(StringComparer.CurrentCultureIgnoreCase)
                .Select(name => (Name: name, Health: TryGetHealth(name)))
                .Where(entry => entry.Health is { NeedsAttention: true })
                .Select(entry => $"⚠ {entry.Name}: {entry.Health!.StatusLabel}（そのまま送信もできます）")
                .ToList();
            var dialog = new ContentDialog
            {
                Title = $"{items.Count}件を{action}しますか？",
                Content = string.Join("\n", lines) +
                    (totalPages > 0 ? $"\n\nPDF合計 {totalPages}ページ（部数込み）" : string.Empty) +
                    (warnings.Count > 0 ? "\n\n" + string.Join("\n", warnings) : string.Empty) +
                    (_settings.MoveSubmittedToPrintedFolder ? "\n\n送信できたファイルは「印刷済み」フォルダへ移動します。" : string.Empty) +
                    "\n\n「送信済み」はWindowsへ要求を渡した状態です。",
                PrimaryButtonText = action,
                CloseButtonText = "キャンセル",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = Root.XamlRoot,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            if (!await ConfirmChangedFilesAsync(items)) return;
        }

        if (resetErrors)
            foreach (var item in items)
                item.ResetForRetry();

        _isSubmitting = true;
        SetControlsEnabled(false);
        SetStatus($"{items.Count}件を{action}中");
        try
        {
            await QueueBatch.SubmitPlanAsync(jobs, PreserveOrderCheckBox.IsChecked == true);
            var submitted = jobs.Where(job => job.Item.Status == QueueStatus.Submitted).ToList();
            var failed = jobs.Count - submitted.Count;
            foreach (var job in submitted)
                RecordHistory($"{action}: {job.Item.Name} → {job.PrinterName}" +
                    (job.Copies > 1 ? $" ×{job.Copies}部" : string.Empty));
            if (_settings.MoveSubmittedToPrintedFolder)
            {
                foreach (var job in submitted)
                {
                    try
                    {
                        if (SubmittedFileMover.Move(job.Item) is { } moved)
                            RecordHistory($"印刷済みへ移動: {moved}");
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        RecordHistory($"移動失敗: {job.Item.Path}（{exception.Message}）");
                    }
                }
            }
            SetStatus(failed == 0
                ? $"{submitted.Count}件を送信しました（物理印刷は未確認）"
                : $"{submitted.Count}件送信、{failed}件エラー");
            ShowCompletionToast(submitted.Count, failed);
        }
        catch (Exception exception) { SetStatus($"印刷送信に失敗しました: {exception.Message}"); }
        finally
        {
            _isSubmitting = false;
            SetControlsEnabled(true);
            SaveQueue();
            RefreshQueue();
        }
    }

    private static PrinterHealth? TryGetHealth(string printerName)
    {
        try { return PrinterCatalog.GetHealth(printerName); }
        catch (Exception) { return null; }
    }

    private void ShowCompletionToast(int submitted, int failed)
    {
        if (!_settings.CompletionToastEnabled) return;
        try
        {
            var manager = Microsoft.Windows.AppNotifications.AppNotificationManager.Default;
            manager.Register();
            var notification = new Microsoft.Windows.AppNotifications.Builder.AppNotificationBuilder()
                .AddText("AYP Print-Queue")
                .AddText(failed == 0
                    ? $"{submitted}件をプリンターへ送信しました（物理印刷は未確認）"
                    : $"{submitted}件送信、{failed}件エラーでした")
                .BuildNotification();
            manager.Show(notification);
        }
        catch (Exception)
        {
            // Toast is best-effort (unpackaged registration can be unavailable);
            // the status line already reported the result.
        }
    }

    private void OnMoveSubmittedClick(object sender, RoutedEventArgs eventArgs)
    {
        _settings = _settings with { MoveSubmittedToPrintedFolder = MoveSubmittedToggle.IsChecked == true };
        SaveSettings();
        SetStatus(_settings.MoveSubmittedToPrintedFolder
            ? "送信できたファイルを「印刷済み」フォルダへ移動します"
            : "送信後の移動をOFFにしました");
    }

    private void OnCompletionToastClick(object sender, RoutedEventArgs eventArgs)
    {
        _settings = _settings with { CompletionToastEnabled = CompletionToastToggle.IsChecked == true };
        SaveSettings();
    }

    private async void OnCopiesClick(object sender, RoutedEventArgs eventArgs)
    {
        var selected = QueueList.SelectedItems.Cast<QueueItem>().ToList();
        if (selected.Count == 0) return;
        var numberBox = new NumberBox
        {
            Header = "部数（1〜99）",
            Minimum = 1,
            Maximum = 99,
            Value = selected[0].Copies,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
        };
        var dialog = new ContentDialog
        {
            Title = $"選択{selected.Count}件の部数",
            Content = numberBox,
            PrimaryButtonText = "設定",
            CloseButtonText = "キャンセル",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Root.XamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        var copies = (int)Math.Round(double.IsNaN(numberBox.Value) ? 1 : numberBox.Value);
        foreach (var item in selected)
            item.SetCopies(copies);
        RecordHistory($"部数設定: {selected.Count}件を{copies}部");
        RefreshQueue($"選択{selected.Count}件を{copies}部にしました");
    }

    private async void OnRoutingRulesClick(object sender, RoutedEventArgs eventArgs)
    {
        var rules = (_settings.RoutingRules ?? []).ToList();
        var list = new ListView { Height = 180, SelectionMode = ListViewSelectionMode.Single };
        void RefreshList()
        {
            list.ItemsSource = rules
                .Select(rule => $"{(rule.Enabled ? "" : "（無効）")}{rule.Match} → {rule.PrinterName}")
                .ToList();
        }
        RefreshList();
        var matchBox = new TextBox
        {
            Header = "条件（.pdf / *請求書* / フォルダ名の一部 / ファイル名の一部）",
            PlaceholderText = ".pdf",
        };
        var printerBox = new ComboBox
        {
            Header = "送信先プリンター",
            ItemsSource = PrinterComboBox.ItemsSource,
            SelectedItem = PrinterComboBox.SelectedItem,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var enabledBox = new CheckBox { Content = "有効", IsChecked = true };
        var addButton = new Button { Content = "ルールを追加" };
        addButton.Click += (_, _) =>
        {
            if (printerBox.SelectedItem is not string printer || string.IsNullOrWhiteSpace(matchBox.Text)) return;
            rules.Add(new RoutingRule(matchBox.Text.Trim(), printer, enabledBox.IsChecked == true));
            matchBox.Text = string.Empty;
            RefreshList();
        };
        var deleteButton = new Button { Content = "選択ルールを削除" };
        deleteButton.Click += (_, _) =>
        {
            if (list.SelectedIndex >= 0 && list.SelectedIndex < rules.Count)
            {
                rules.RemoveAt(list.SelectedIndex);
                RefreshList();
            }
        };
        var toggleButton = new Button { Content = "選択ルールの有効/無効" };
        toggleButton.Click += (_, _) =>
        {
            if (list.SelectedIndex >= 0 && list.SelectedIndex < rules.Count)
            {
                rules[list.SelectedIndex] = rules[list.SelectedIndex] with { Enabled = !rules[list.SelectedIndex].Enabled };
                RefreshList();
            }
        };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock
        {
            Text = "上から順に判定し、最初に一致したルールのプリンターへ送ります。一致しなければ選択中プリンターです。",
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(list);
        panel.Children.Add(matchBox);
        panel.Children.Add(printerBox);
        panel.Children.Add(enabledBox);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(addButton);
        buttons.Children.Add(toggleButton);
        buttons.Children.Add(deleteButton);
        panel.Children.Add(buttons);
        var dialog = new ContentDialog
        {
            Title = "振り分けルール",
            Content = panel,
            PrimaryButtonText = "保存",
            CloseButtonText = "キャンセル",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Root.XamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        _settings = _settings with { RoutingRules = rules };
        SaveSettings();
        RecordHistory($"振り分けルール保存: {rules.Count}件");
        SetStatus($"振り分けルールを{rules.Count}件保存しました");
    }

    private async void OnScheduleClick(object sender, RoutedEventArgs eventArgs)
    {
        if (_scheduledAt is { } existing)
        {
            var cancelDialog = new ContentDialog
            {
                Title = "予約送信",
                Content = $"{existing:yyyy/MM/dd HH:mm} に待機中ファイルを送信する予約があります。取り消しますか？",
                PrimaryButtonText = "予約を取り消す",
                CloseButtonText = "そのまま",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = Root.XamlRoot,
            };
            if (await cancelDialog.ShowAsync() == ContentDialogResult.Primary)
                CancelSchedule("予約送信を取り消しました");
            return;
        }
        var timePicker = new TimePicker { Header = "送信時刻", ClockIdentifier = "24HourClock" };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(timePicker);
        panel.Children.Add(new TextBlock
        {
            Text = "予約はアプリ起動中のみ有効です。時刻になると待機中ファイルを、振り分けルールと部数どおりに確認なしで送信します。",
            TextWrapping = TextWrapping.Wrap,
        });
        var dialog = new ContentDialog
        {
            Title = "予約送信",
            Content = panel,
            PrimaryButtonText = "予約する",
            CloseButtonText = "キャンセル",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Root.XamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        var time = TimeOnly.FromTimeSpan(timePicker.Time);
        _scheduledAt = SchedulePlan.NextOccurrence(time, DateTimeOffset.Now);
        _scheduleTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        _scheduleTimer.Tick -= OnScheduleTick;
        _scheduleTimer.Tick += OnScheduleTick;
        _scheduleTimer.Start();
        ScheduleButton.Label = $"予約 {_scheduledAt:HH:mm}";
        RecordHistory($"予約送信: {_scheduledAt:yyyy/MM/dd HH:mm}");
        SetStatus($"{_scheduledAt:yyyy/MM/dd HH:mm} に予約送信します（アプリ起動中のみ有効）");
    }

    private void CancelSchedule(string message)
    {
        _scheduledAt = null;
        _scheduleTimer?.Stop();
        ScheduleButton.Label = "予約送信";
        RecordHistory(message);
        SetStatus(message);
    }

    private async void OnScheduleTick(object? sender, object eventArgs)
    {
        if (_scheduledAt is not { } scheduled || !SchedulePlan.IsDue(scheduled, DateTimeOffset.Now))
            return;
        _scheduledAt = null;
        _scheduleTimer?.Stop();
        ScheduleButton.Label = "予約送信";
        var pending = _queue.Where(item => item.Status == QueueStatus.Pending).ToList();
        if (pending.Count == 0)
        {
            SetStatus("予約時刻になりましたが、待機中ファイルがありません");
            return;
        }
        RecordHistory($"予約送信を実行: {pending.Count}件");
        await SubmitBatchAsync(pending, "予約送信", skipConfirmation: true);
    }

    private async Task<bool> ConfirmChangedFilesAsync(IReadOnlyList<QueueItem> items)
    {
        var warnings = items
            .Select(item => (item.Name, Warning: item.GetFileChangeWarning()))
            .Where(item => item.Warning is not null)
            .Select(item => $"・{item.Name}: {item.Warning}")
            .ToList();
        if (warnings.Count == 0) return true;

        var dialog = new ContentDialog
        {
            Title = "ファイルの状態を確認してください",
            Content = string.Join("\n", warnings),
            PrimaryButtonText = "そのまま続行",
            CloseButtonText = "キャンセル",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Root.XamlRoot,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private void SetControlsEnabled(bool enabled)
    {
        ChooseFilesButton.IsEnabled = enabled;
        ChooseFolderButton.IsEnabled = enabled;
        PrinterComboBox.IsEnabled = enabled;
        RefreshPrintersButton.IsEnabled = enabled;
        PreserveOrderCheckBox.IsEnabled = enabled;
        QueueSurface.AllowDrop = enabled;
        PrintButton.IsEnabled = enabled && _queue.Any(item => item.Status == QueueStatus.Pending) && PrinterComboBox.SelectedItem is string;
        ResendButton.IsEnabled = enabled && _queue.Any(item => item.Status == QueueStatus.Submitted) && PrinterComboBox.SelectedItem is string;
        RetryErrorsButton.IsEnabled = enabled && _queue.Any(item => item.Status == QueueStatus.Error) && PrinterComboBox.SelectedItem is string;
        RemoveButton.IsEnabled = false;
        MoveUpButton.IsEnabled = false;
        MoveDownButton.IsEnabled = false;
        SendSelectedButton.IsEnabled = false;
        ResendSelectedButton.IsEnabled = false;
        RetrySelectedErrorsButton.IsEnabled = false;
        ClearButton.IsEnabled = enabled && _queue.Count > 0;
        UndoButton.IsEnabled = enabled && _undo.CanUndo;
        if (enabled) UpdateSelectionButtons();
    }

    private void UpdateSelectionButtons()
    {
        var selected = QueueList.SelectedItems.Cast<QueueItem>().ToList();
        SendSelectedButton.IsEnabled = selected.Any(item => item.Status == QueueStatus.Pending);
        ResendSelectedButton.IsEnabled = selected.Any(item => item.Status == QueueStatus.Submitted);
        RetrySelectedErrorsButton.IsEnabled = selected.Any(item => item.Status == QueueStatus.Error);
        UndoButton.IsEnabled = !_isSubmitting && _undo.CanUndo;
    }

    private void OnPrinterSelectionChanged(object sender, SelectionChangedEventArgs eventArgs)
    {
        if (!_isLoadingSettings && PrinterComboBox.SelectedItem is string)
            SaveSettings();
        if (!_isSubmitting) RefreshQueue();
        RefreshPrinterHealth();
    }

    private void SaveSettings()
    {
        _settings = new AppSettings(
            PrinterName: PrinterComboBox.SelectedItem as string ?? _settings.PrinterName,
            PreserveOrder: PreserveOrderCheckBox.IsChecked == true,
            Zoom: _settings.Zoom,
            WindowX: AppWindow.Position.X,
            WindowY: AppWindow.Position.Y,
            WindowWidth: AppWindow.Size.Width,
            WindowHeight: AppWindow.Size.Height,
            ExplorerIntegrationEnabled: _settings.ExplorerIntegrationEnabled,
            WatchFolderEnabled: _settings.WatchFolderEnabled,
            WatchFolderPath: _settings.WatchFolderPath,
            RoutingRules: _settings.RoutingRules,
            MoveSubmittedToPrintedFolder: _settings.MoveSubmittedToPrintedFolder,
            CompletionToastEnabled: _settings.CompletionToastEnabled);
        try { SettingsPersistence.Save(_settings); }
        catch (IOException) { /* Settings are a convenience; never block printing. */ }
        catch (UnauthorizedAccessException) { /* Settings are a convenience; never block printing. */ }
    }

    private void OnRefreshPrintersClick(object sender, RoutedEventArgs eventArgs) => LoadPrinters();

    private void LoadPrinters()
    {
        try
        {
            var previous = PrinterComboBox.SelectedItem as string;
            var printers = PrinterCatalog.GetInstalledPrinterNames();
            PrinterComboBox.ItemsSource = printers;
            PrinterComboBox.SelectedItem = printers.FirstOrDefault(name => string.Equals(name, previous, StringComparison.CurrentCultureIgnoreCase))
                ?? printers.FirstOrDefault(name => string.Equals(name, _settings.PrinterName, StringComparison.CurrentCultureIgnoreCase))
                ?? printers.FirstOrDefault(name => string.Equals(name, PrinterCatalog.GetDefaultPrinterName(), StringComparison.CurrentCultureIgnoreCase))
                ?? printers.FirstOrDefault();
            RefreshQueue(printers.Count == 0 ? "利用できるプリンターが見つかりません" : "プリンター一覧を更新しました");
            RecordHistory("プリンター一覧を更新");
        }
        catch (Exception exception)
        {
            PrinterComboBox.IsEnabled = false;
            RefreshQueue($"プリンター一覧を取得できませんでした: {exception.Message}");
        }
    }

    private void RefreshPrinterHealth()
    {
        var missingCount = _queue.Count(item => item.IsMissing);
        if (missingCount != _lastMissingCount)
        {
            _lastMissingCount = missingCount;
            var selected = QueueList.SelectedItems.Cast<QueueItem>().ToList();
            RefreshQueue("ファイルの状態が変わりました");
            foreach (var item in selected.Where(item => _view.Contains(item)))
                QueueList.SelectedItems.Add(item);
        }
        if (PrinterComboBox.SelectedItem is not string printerName)
        {
            PrinterHealthText.Text = "プリンター未選択";
            return;
        }
        try
        {
            var health = PrinterCatalog.GetHealth(printerName);
            PrinterHealthText.Text = $"{health.StatusLabel}・スプーラー {health.JobCount}件";
        }
        catch (Exception exception) { PrinterHealthText.Text = $"状態取得不可: {exception.Message}"; }
    }

    private void RefreshQueue(string? message = null)
    {
        var visible = QueueView.Apply(
            _queue,
            SearchBox.Text,
            (QueueStatusFilter)Math.Max(0, StatusFilterComboBox.SelectedIndex),
            (QueueSortOrder)Math.Max(0, SortComboBox.SelectedIndex));
        _view.Clear();
        foreach (var item in visible)
            _view.Add(item);
        QueueList.CanReorderItems = IsPlainQueueView;
        var pending = _queue.Count(item => item.Status == QueueStatus.Pending);
        var submitted = _queue.Count(item => item.Status == QueueStatus.Submitted);
        var errors = _queue.Count(item => item.Status == QueueStatus.Error);
        QueueCountText.Text = visible.Count == _queue.Count
            ? $"{_queue.Count} ファイル"
            : $"{visible.Count} / {_queue.Count} ファイル";
        SetStatus(message ?? $"待機 {pending}  ・  送信済み {submitted}  ・  エラー {errors}");
        EmptyState.Visibility = _queue.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        QueueList.Visibility = _queue.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        SaveQueue();
        SetControlsEnabled(!_isSubmitting);
    }

    private void SaveQueue()
    {
        try { QueuePersistence.Save(_queue); }
        catch (IOException exception) { SetStatus($"キューを保存できませんでした: {exception.Message}"); }
        catch (UnauthorizedAccessException exception) { SetStatus($"キューを保存できませんでした: {exception.Message}"); }
    }

    private static void RecordHistory(string message)
    {
        try { HistoryLog.Append(message); }
        catch (IOException) { /* History is diagnostic; it must not block printing. */ }
        catch (UnauthorizedAccessException) { /* History is diagnostic; it must not block printing. */ }
    }

    private async void OnOpenHistoryClick(object sender, RoutedEventArgs eventArgs)
    {
        IReadOnlyList<string> lines;
        try { lines = HistoryLog.ReadTail(200); }
        catch (IOException) { lines = []; }
        catch (UnauthorizedAccessException) { lines = []; }
        var dialog = new ContentDialog
        {
            Title = "操作履歴",
            Content = new ScrollViewer
            {
                Height = 420,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new TextBlock
                {
                    FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"),
                    FontSize = 12,
                    IsTextSelectionEnabled = true,
                    Text = lines.Count == 0 ? "履歴はまだありません" : string.Join(Environment.NewLine, lines),
                },
            },
            CloseButtonText = "閉じる",
            XamlRoot = Root.XamlRoot,
        };
        await dialog.ShowAsync();
    }

    private void SetStatus(string message)
    {
        StatusText.Text = message;
        if (StatusText.XamlRoot is null) return;
        var peer = FrameworkElementAutomationPeer.FromElement(StatusText) ?? FrameworkElementAutomationPeer.CreatePeerForElement(StatusText);
        peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}
