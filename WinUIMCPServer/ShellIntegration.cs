using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace PrintQueueApp.WinUI;

// Explorer right-click menu and "Send to" entry, registered per-user under
// HKCU (no administrator rights). The menu runs this exe with the selected
// path; the single-instance forwarding in Program.cs hands it to the running
// window, so multi-select (one launch per file) still lands in one queue.
internal static class ShellIntegration
{
    private const string VerbName = "AYPPrintQueueAdd";
    private const string SendToShortcutName = "Print Queueに追加.lnk";
    private static readonly string[] Extensions = [".xlsx", ".xls", ".xlsm", ".pdf"];

    private static IEnumerable<string> VerbKeyPaths()
    {
        foreach (var extension in Extensions)
            yield return $@"Software\Classes\SystemFileAssociations\{extension}\shell\{VerbName}";
        yield return $@"Software\Classes\Directory\shell\{VerbName}";
    }

    public static void Apply(bool enabled)
    {
        var executablePath = Environment.ProcessPath
            ?? throw new InvalidOperationException("実行ファイルのパスを取得できませんでした");
        foreach (var keyPath in VerbKeyPaths())
        {
            if (enabled)
            {
                using var verb = Registry.CurrentUser.CreateSubKey(keyPath);
                verb.SetValue("MUIVerb", ShellIntegrationCommand.MenuLabel);
                using var command = verb.CreateSubKey("command");
                command.SetValue(null, ShellIntegrationCommand.Build(executablePath));
            }
            else
            {
                Registry.CurrentUser.DeleteSubKeyTree(keyPath, throwOnMissingSubKey: false);
            }
        }

        var shortcutPath = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.SendTo), SendToShortcutName);
        if (enabled)
            CreateShortcut(shortcutPath, executablePath);
        else if (File.Exists(shortcutPath))
            File.Delete(shortcutPath);
    }

    private static void CreateShortcut(string shortcutPath, string executablePath)
    {
        var shellLinkType = Type.GetTypeFromCLSID(new Guid("00021401-0000-0000-C000-000000000046"))
            ?? throw new InvalidOperationException("ShellLinkを作成できませんでした");
        var shellLink = (IShellLinkW)Activator.CreateInstance(shellLinkType)!;
        shellLink.SetPath(executablePath);
        shellLink.SetDescription(ShellIntegrationCommand.MenuLabel);
        var workingDirectory = System.IO.Path.GetDirectoryName(executablePath);
        if (workingDirectory is not null)
            shellLink.SetWorkingDirectory(workingDirectory);
        ((IPersistFile)shellLink).Save(shortcutPath, true);
    }

    // Method order must match the IShellLinkW vtable exactly.
    [ComImport]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszFile, int cchMaxPath, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszName, int cchMaxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszDir, int cchMaxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszArgs, int cchMaxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszIconPath, int cchIconPath, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport]
    [Guid("0000010B-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }
}
