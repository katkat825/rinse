using System.Runtime.InteropServices;

namespace Rinse;

static class Clip
{
    public static string GetText()
    {
        for (int i = 0; i < 6; i++)
        {
            try { return Clipboard.ContainsText() ? Clipboard.GetText() : null; }
            catch (ExternalException) { Thread.Sleep(40); }
        }
        return null;
    }

    public static bool SetText(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        try
        {
            // Plain Unicode text only: this is also what strips formatting.
            Clipboard.SetDataObject(new DataObject(DataFormats.UnicodeText, text), true, 8, 50);
            return true;
        }
        catch (ExternalException) { return false; }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern uint RegisterClipboardFormat(string name);
    [DllImport("user32.dll")] static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll", SetLastError = true)] static extern bool OpenClipboard(IntPtr owner);
    [DllImport("user32.dll")] static extern bool CloseClipboard();
    [DllImport("user32.dll")] static extern IntPtr GetClipboardData(uint format);
    [DllImport("kernel32.dll")] static extern IntPtr GlobalLock(IntPtr h);
    [DllImport("kernel32.dll")] static extern bool GlobalUnlock(IntPtr h);
    [DllImport("kernel32.dll")] static extern UIntPtr GlobalSize(IntPtr h);

    // Present at all = keep out (KeePass, 1Password, older tools).
    static readonly uint[] presenceMarkers =
    {
        RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing"),
        RegisterClipboardFormat("Clipboard Viewer Ignore"),
    };
    // Windows' own clipboard-history markers: a DWORD of 0 means "don't keep this".
    // This is what Bitwarden, Dashlane and others set so Win+V skips passwords.
    static readonly uint[] zeroMeansPrivate =
    {
        RegisterClipboardFormat("CanIncludeInClipboardHistory"),
        RegisterClipboardFormat("CanUploadToCloudClipboard"),
    };

    /// <summary>
    /// True when the app that copied this marked it as private (passwords and other secrets).
    /// If a marker is there but can't be read, we treat it as private: skipping one item is harmless,
    /// keeping a password is not.
    /// </summary>
    public static bool IsMarkedPrivate()
    {
        foreach (var f in presenceMarkers)
            if (f != 0 && IsClipboardFormatAvailable(f)) return true;

        var present = zeroMeansPrivate.Where(f => f != 0 && IsClipboardFormatAvailable(f)).ToArray();
        if (present.Length == 0) return false;

        for (int attempt = 0; attempt < 6; attempt++)
        {
            if (!OpenClipboard(IntPtr.Zero)) { Thread.Sleep(40); continue; }
            try
            {
                foreach (var f in present)
                    if (ReadDword(f) is not uint v || v == 0) return true;
                return false;
            }
            finally { CloseClipboard(); }
        }
        return true; // couldn't open the clipboard to check: play it safe
    }

    /// <summary>Set from settings. When on, anything copied from a browser extension is skipped.</summary>
    public static bool IgnoreExtensionCopies { get; set; } = true;

    /// <summary>The one check every caller uses: should Rinse leave the current clipboard alone?</summary>
    public static bool ShouldIgnore() => IsMarkedPrivate() || (IgnoreExtensionCopies && IsFromBrowserExtension());

    // Chromium browsers (Chrome, Edge, Brave, Vivaldi, Opera) record which page or extension
    // made the copy. Firefox does the same with its own format.
    static readonly uint[] sourceUrlFormats =
    {
        RegisterClipboardFormat("Chromium internal source URL"),
        RegisterClipboardFormat("text/x-moz-url-priv"),
    };
    static readonly string[] extensionSchemes = { "chrome-extension://", "extension://", "moz-extension://" };

    /// <summary>
    /// True when a browser extension made the copy, like the Bitwarden or Dashlane extension's copy button.
    /// Extensions don't mark passwords as private, so this is the only way to tell.
    /// </summary>
    public static bool IsFromBrowserExtension()
    {
        var present = sourceUrlFormats.Where(f => f != 0 && IsClipboardFormatAvailable(f)).ToArray();
        if (present.Length == 0) return false;

        for (int attempt = 0; attempt < 6; attempt++)
        {
            if (!OpenClipboard(IntPtr.Zero)) { Thread.Sleep(40); continue; }
            try { return present.Any(f => IsExtensionUrl(ReadBytes(f))); }
            finally { CloseClipboard(); }
        }
        return false; // couldn't check; the password-manager markers still apply
    }

    /// <summary>Accepts the URL as UTF-8 (Chromium) or UTF-16 (Firefox).</summary>
    internal static bool IsExtensionUrl(byte[] bytes)
    {
        if (bytes == null || bytes.Length == 0) return false;
        foreach (var enc in new[] { System.Text.Encoding.UTF8, System.Text.Encoding.Unicode })
        {
            var url = enc.GetString(bytes).TrimStart('﻿', ' ', '\t', '\r', '\n');
            if (extensionSchemes.Any(s => url.StartsWith(s, StringComparison.OrdinalIgnoreCase))) return true;
        }
        return false;
    }

    static byte[] ReadBytes(uint format)
    {
        var h = GetClipboardData(format);
        if (h == IntPtr.Zero) return null;
        var size = (int)Math.Min(GlobalSize(h).ToUInt64(), 64 * 1024);
        var p = GlobalLock(h);
        if (p == IntPtr.Zero) return null;
        try { var b = new byte[size]; Marshal.Copy(p, b, 0, size); return b; }
        finally { GlobalUnlock(h); }
    }

    static uint? ReadDword(uint format)
    {
        var h = GetClipboardData(format);
        if (h == IntPtr.Zero || GlobalSize(h).ToUInt64() < 4) return null;
        var p = GlobalLock(h);
        if (p == IntPtr.Zero) return null;
        try { return (uint)Marshal.ReadInt32(p); }
        finally { GlobalUnlock(h); }
    }
}

/// <summary>Invisible window that receives clipboard-change and global hotkey messages.</summary>
sealed class MessageWindow : NativeWindow, IDisposable
{
    const int WM_CLIPBOARDUPDATE = 0x031D;
    const int WM_HOTKEY = 0x0312;
    const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_SHIFT = 0x4, MOD_WIN = 0x8, MOD_NOREPEAT = 0x4000;
    const uint VK_V = 0x56;
    const int HotkeyId = 1;

    [DllImport("user32.dll", SetLastError = true)] static extern bool AddClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll", SetLastError = true)] static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll", SetLastError = true)] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll", SetLastError = true)] static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    public event Action ClipboardChanged;
    public event Action HotkeyPressed;
    public string HotkeyText { get; private set; }

    public MessageWindow()
    {
        CreateHandle(new CreateParams());
        AddClipboardFormatListener(Handle);
        if (RegisterHotKey(Handle, HotkeyId, MOD_WIN | MOD_ALT | MOD_NOREPEAT, VK_V)) HotkeyText = "Win+Alt+V";
        else if (RegisterHotKey(Handle, HotkeyId, MOD_CONTROL | MOD_ALT | MOD_SHIFT | MOD_NOREPEAT, VK_V)) HotkeyText = "Ctrl+Alt+Shift+V";
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_CLIPBOARDUPDATE) ClipboardChanged?.Invoke();
        else if (m.Msg == WM_HOTKEY) HotkeyPressed?.Invoke();
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        if (Handle == IntPtr.Zero) return;
        UnregisterHotKey(Handle, HotkeyId);
        RemoveClipboardFormatListener(Handle);
        DestroyHandle();
    }
}

class ClipItem
{
    public string Text { get; init; }
    public DateTime Time { get; init; } = DateTime.Now;
}

/// <summary>Recent copies, kept in memory only. Nothing is written to disk.</summary>
class ClipHistory
{
    const int Max = 25;
    readonly List<ClipItem> items = new();
    public IReadOnlyList<ClipItem> Items => items;
    public event Action Changed;

    public void Add(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        items.RemoveAll(i => i.Text == text);
        items.Insert(0, new ClipItem { Text = text });
        if (items.Count > Max) items.RemoveRange(Max, items.Count - Max);
        Changed?.Invoke();
    }

    public void ReplaceLatest(string text)
    {
        if (items.Count == 0) { Add(text); return; }
        items[0] = new ClipItem { Text = text, Time = items[0].Time };
        Changed?.Invoke();
    }

    public void Clear() { items.Clear(); Changed?.Invoke(); }
}
