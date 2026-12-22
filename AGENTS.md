# AGENTS.md - AYP Print-Queue

## Project overview

Windows用のスタンドアローン印刷キューアプリ。ローカルでXLSX / XLS / XLSM / PDFを追加し、一覧から選択したWindowsプリンターへ送信する。

公開API、Cloudflare Tunnel、HTTPサーバー、MCP連携はこのプロジェクトの範囲外。

## Stack

- .NET 8 SDK / WinUI 3 (Windows App SDK); target `net8.0-windows10.0.19041.0`, runtime `win-x64`
- `Microsoft.WindowsAppSDK` 2.7.2, Windows Shell `printto` verb
- Windows 10 version 2004 (build 19041)以降を対象にする

## Build and test (Windows PowerShell)

Run from the repository root on Windows. The current runnable verification is the `Program.cs` self-test; there is no separate test project.

```powershell
cd WinUIMCPServer
dotnet restore
dotnet build -c Debug
dotnet run -c Debug -- --self-test
dotnet run -c Debug
dotnet run -c Debug -- --print-test <file-path>
```

`--self-test` must print `QueueItem self-test passed.`. `--print-test` uses the default printer and exits non-zero when submission fails; it still depends on the file association's `printto` verb.

## Distribution build

Use the complete self-contained folder; do not distribute the executable alone because WinUI native DLLs and resources are required.

```powershell
cd WinUIMCPServer
dotnet publish -c Release -r win-x64 --self-contained true `
  -p:WindowsAppSDKSelfContained=true `
  -p:PublishSingleFile=false `
  -o ..\dist\AYP-Print-Queue-win-x64
```

ZIP `dist\AYP-Print-Queue-win-x64` as the release artifact. `bin/`, `obj/`, and `dist/` are generated and ignored.

## Source layout

- `WinUIMCPServer/Program.cs` — application entry point, `--self-test`, and `--print-test`
- `WinUIMCPServer/MainWindow.xaml(.cs)` — local WinUI queue UI, drag/drop, dialogs, accessibility status, and printer refresh
- `WinUIMCPServer/QueueItem.cs` — supported-format validation, file intake (folder recursion), command-line parsing, queue view filter/sort/reorder, watch-folder scanning, queue persistence, bounded submission, Win32 printer catalog/health, and self-test
- `WinUIMCPServer/ShellIntegration.cs` — Explorer context-menu / SendTo registration under HKCU
- `WinUIMCPServer/PrintPlanning.cs` — routing rules, submission jobs, submitted-file mover, PDF page counting, printer status bits, schedule planning (UI-free, self-tested)

## Design constraints

- Keep the app local-only. Do not add a server, token, remote control, or public endpoint.
- `Submitted` means the request was accepted by Windows Shell, not physical print completion; physical status remains a printer/spooler concern.
- PDF/Excel submission depends on an associated Windows application exposing the Shell `printto` verb.
- Use native Windows capabilities before dependencies or abstractions. Keep P/Invoke and Windows printer handling in the existing catalog instead of adding a new library.
- Duplicate identity is the normalized absolute path, compared case-insensitively. Supported extensions are `.xlsx`, `.xls`, `.xlsm`, and `.pdf`.
- Normal submission is bounded to four concurrent Shell launches; the preserve-order option submits sequentially.

## Persistence, privacy, and UI behavior

- Queue state is JSON at `%LOCALAPPDATA%\\AYP\\PrintQueue\\queue.json`; save through the existing temporary-file-then-move path. Each save keeps the previous generation as `queue.json.bak`; an unreadable queue is preserved as `queue.json.corrupt-<timestamp>.bak` and recovered from the backup instead of being overwritten empty. Restored items whose files are missing stay in the queue labeled 見つかりません.
- Settings (last printer, preserve-order, UI zoom, window position/size, Explorer integration, watch folder) are JSON at `%LOCALAPPDATA%\\AYP\\PrintQueue\\settings.json`; broken settings fall back to defaults.
- The app is single-instance (named mutex); a second launch forwards its command-line file/folder paths to the running window over a named pipe (`AYP.PrintQueue.Arguments`) and foregrounds it. `--self-test` and `--print-test` bypass the mutex.
- Folder intake recurses with a 500-file cap per intake and reports added/duplicate/unsupported/missing counts. Explorer integration registers per-user (HKCU `SystemFileAssociations` + `Directory` shell verb and a SendTo shortcut); never require admin rights. The watch folder only queues supported files placed after watching starts, once size/mtime are stable across two scans; it never auto-submits.
- Search/filter/sort are view-only; drag reorder and move buttons act on queue order and are disabled while the view is filtered or sorted.
- Routing rules (extension / name wildcard / folder substring / name substring, first enabled match wins) resolve each item's printer at submit time; unmatched items use the manually selected printer, and the confirmation dialog shows the resolved destinations. Copies (1-99 per item) are repeated `printto` invocations, sequential per item. Settings and queue snapshots stay backward compatible: new fields default when absent.
- Moving submitted files into a sibling 印刷済み folder is opt-in (default off), never moves failed items, renames on collision, and is recorded in history. PDF page counts are best-effort from raw bytes; unreadable PDFs show nothing. Printer status bits are shown in full and attention states warn before submit without blocking. Completion toast and scheduled submission must never claim physical print completion; a schedule is one-shot, app-running-only, cancellable, and aborts instead of prompting when files changed or are missing.
- Removing items or clearing the queue pushes an undo entry (Ctrl+Z, max 10); undo reinserts items at their original positions with their status intact.
- Operation history is `%LOCALAPPDATA%\\AYP\\PrintQueue\\history.log`, rotated to `history.log.1` at 1MB and viewable in-app (last 200 lines); it records metadata and must never store file contents.
- Restored items do not auto-submit. Preserve stored status, printer, timestamp, file size, and last-write metadata when changing snapshots.
- Submission checks for missing or changed files before the confirmation dialog; cancellation must leave the queue state unchanged.
- Preserve the existing `x:Bind`/`INotifyPropertyChanged`-free refresh pattern, multi-select actions, and `AutomationProperties.LiveSetting="Polite"` status notification unless the UI architecture is deliberately changed.
- Main UI zoom uses the native `ScrollViewer` from 80% to 160%; keep its slider, ± controls, 100% reset, and Ctrl+mouse-wheel behavior synchronized. Changing zoom also resizes the window by the same ratio (clamped to the work area) so the UI is not clipped inside a fixed window; maximized/full-screen windows keep their size, and restoring saved zoom/window size at startup must not resize again.

## Pitfalls

- Build, launch, printer enumeration, and real printing are Windows-specific; a Linux compile is not a substitute for the Windows build/self-test.
- A valid `SymbolIcon` name is required by the XAML compiler; use a valid symbol or `FontIcon` glyph rather than guessing a symbol name.
- Do not hand-edit `bin/`, `obj/`, `dist/`, `.vs/`, logs, or credential files; `.gitignore` excludes them.
- Keep `printto` limitations explicit: Shell acceptance does not prove paper output or associate a spooler job with a particular file.
