using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

// =========================================================
// WinNative - minimal Win32 interop for the app UI:
//   * ClipboardText.SetText  - put text on the Windows clipboard (copy-paste
//     support for the log panes; CF_UNICODETEXT with a retry loop because the
//     clipboard is frequently held briefly by other processes).
//   * OpenIsoFileDialog      - the classic comdlg32 GetOpenFileName dialog.
//     Used instead of Microsoft.Win32.OpenFileDialog because this project
//     targets plain net9.0 (no Windows Forms/WPF reference).
// =========================================================
public static class WinNative
{
    // ---------------------------------------------------------
    // CLIPBOARD
    // ---------------------------------------------------------
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(IntPtr hMem);

    private const uint CF_UNICODETEXT = 13;
    private const uint GMEM_MOVEABLE = 0x0002;

    /// <summary>
    /// Copies text to the clipboard. Returns null on success, or an error
    /// message on failure (the caller logs it rather than crashing).
    /// </summary>
    public static string? SetClipboardText(string text)
    {
        if (text == null) text = "";

        // UTF-16, null-terminated.
        int charCount = text.Length + 1;
        int bytes = charCount * 2;

        const int maxRetries = 12;
        for (int attempt = 0; attempt < maxRetries; attempt++)
        {
            if (!OpenClipboard(IntPtr.Zero))
            {
                Thread.Sleep(30);
                continue;
            }

            try
            {
                // EmptyClipboard requires exclusive access; if it fails the
                // clipboard is still owned by someone else - retry.
                if (!EmptyClipboard())
                {
                    Thread.Sleep(30);
                    continue;
                }

                IntPtr hMem = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)bytes);
                if (hMem == IntPtr.Zero)
                    return "GlobalAlloc failed for clipboard data";

                IntPtr p = GlobalLock(hMem);
                if (p == IntPtr.Zero)
                    return "GlobalLock failed for clipboard data";

                try
                {
                    // Copy the UTF-16 chars, then write the null terminator
                    // (Marshal.Copy won't add it for us).
                    if (text.Length > 0)
                        Marshal.Copy(text.ToCharArray(), 0, p, text.Length);
                    Marshal.WriteInt16(p + (nint)(text.Length * 2), 0);
                }
                finally
                {
                    GlobalUnlock(hMem);
                }

                if (SetClipboardData(CF_UNICODETEXT, hMem) == IntPtr.Zero)
                    return "SetClipboardData failed";

                return null; // success
            }
            finally
            {
                CloseClipboard();
            }
        }

        return "Clipboard busy after " + maxRetries + " retries";
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyClipboard();

    // ---------------------------------------------------------
    // OPEN FILE DIALOG (comdlg32)
    // ---------------------------------------------------------
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OPENFILENAMEW
    {
        public uint lStructSize;
        public IntPtr hwndOwner;
        public IntPtr hInstance;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpstrFilter;
        public IntPtr lpstrCustomFilter;
        public uint nMaxCustFilter;
        public uint nFilterIndex;
        [MarshalAs(UnmanagedType.LPWStr)] public StringBuilder? lpstrFile;
        public uint nMaxFile;
        [MarshalAs(UnmanagedType.LPWStr)] public StringBuilder? lpstrFileTitle;
        public uint nMaxFileTitle;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpstrInitialDir;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpstrTitle;
        public uint Flags;
        public ushort nFileOffset;
        public ushort nFileExtension;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpstrDefExt;
        public IntPtr lCustData;
        public IntPtr lpfnHook;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpstrTemplate;
        public uint pvReserved;
        public uint dwReserved;
        public uint FlagsEx;
    }

    [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetOpenFileNameW(ref OPENFILENAMEW lpofn);

    [DllImport("comdlg32.dll")]
    private static extern uint CommDlgExtendedError();

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    private const uint OFN_FILEMUSTEXIST = 0x00001000;
    private const uint OFN_PATHMUSTEXIST = 0x00000800;
    private const uint OFN_HIDEREADONLY = 0x00000004;
    private const uint OFN_EXPLORER = 0x00080000;

    /// <summary>
    /// Shows a standard "Open" file dialog. Returns the chosen path, or null
    /// if the user cancelled or the dialog could not be shown.
    /// </summary>
    public static string? OpenFileDialog(string title, string filter, string? initialDir)
    {
        if (TryOpenFileDialog(title, filter, initialDir, out var path, out _, out _))
            return path;
        return null;
    }

    /// <summary>
    /// Shows a standard "Open" file dialog and REPORTS the outcome precisely:
    ///   true  -> path set to the chosen file (user confirmed)
    ///   false + cancelled=true  -> the user pressed Cancel/Escape
    ///   false + cancelled=false + error set -> the dialog failed to show;
    ///         error carries GetLastError + CommDlgExtendedError code so the
    ///         failure is diagnosable instead of silently swallowed.
    /// </summary>
    public static bool TryOpenFileDialog(string title, string filter, string? initialDir,
        out string? path, out bool cancelled, out string? error)
    {
        path = null; cancelled = false; error = null;

        try
        {
            // Filter format: "Description\0pattern\0Description\0pattern\0\0"
            string winFilter = (filter ?? "").Replace("|", "\0") + "\0\0";

            var fileBuf = new StringBuilder(1024);
            fileBuf.Append('\0'); // buffer starts empty - must seed the null terminator

            var ofn = new OPENFILENAMEW
            {
                lStructSize = (uint)Marshal.SizeOf<OPENFILENAMEW>(),
                // Own the dialog to the foreground window so it cannot open
                // BEHIND the Silk.NET window (a classic "button does nothing"
                // symptom: the dialog is up but invisible).
                hwndOwner = GetForegroundWindow(),
                lpstrFilter = winFilter,
                nFilterIndex = 1,
                lpstrFile = fileBuf,
                nMaxFile = (uint)fileBuf.Capacity,
                lpstrTitle = title,
                Flags = OFN_FILEMUSTEXIST | OFN_PATHMUSTEXIST | OFN_HIDEREADONLY | OFN_EXPLORER
            };

            if (!string.IsNullOrEmpty(initialDir) && System.IO.Directory.Exists(initialDir))
                ofn.lpstrInitialDir = initialDir;

            if (!GetOpenFileNameW(ref ofn))
            {
                int lastErr = Marshal.GetLastWin32Error();
                uint dlgErr = CommDlgExtendedError();

                if (lastErr == 0 && dlgErr == 0)
                {
                    cancelled = true; // user cancelled - not an error
                    return false;
                }

                error = $"file dialog failed: GetLastError={lastErr} (0x{lastErr:X8}), " +
                        $"CommDlgExtendedError=0x{dlgErr:X8}";
                return false;
            }

            string chosen = fileBuf.ToString();
            if (string.IsNullOrWhiteSpace(chosen))
            {
                cancelled = true;
                return false;
            }

            path = chosen;
            return true;
        }
        catch (Exception ex)
        {
            // Never crash the app over a dialog - but SAY so in the log.
            error = "file dialog threw: " + ex.GetType().Name + ": " + ex.Message;
            return false;
        }
    }
}