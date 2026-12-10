using System.Collections.Specialized;
using System.Drawing.Imaging;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using BClick.App.Native;

namespace BClick.App.Services;

/// <summary>
/// Reliable, zero-polling Windows clipboard synchronization (WM_CLIPBOARDUPDATE)
/// with automatic clipboard-lock retries, Snipping Tool / browser image support,
/// and seamless Ctrl+C -> Ctrl+V file transfer across PCs.
/// </summary>
public sealed class ClipboardSyncService : IDisposable
{
    private const long MaxAutoCopyFileBytes = 100L * 1024 * 1024; // 100 MB cap for automatic Ctrl+C file sync

    private HwndSource? _hwndSource;
    private IntPtr _hwnd;
    private string _lastHash = string.Empty;
    private DateTime _suppressUntilUtc = DateTime.MinValue;
    private int _readingInProgress;
    private bool _disposed;

    public bool IsEnabled { get; set; } = true;

    public event Action<string>? LocalTextCopied;
    public event Action<byte[]>? LocalImageCopied;
    public event Action<string[]>? LocalFilesCopied;
    public event Action<string>? LogMessage;
    public event Action<string>? ClipboardStatusUpdated;

    public void AttachToWindow(Window window)
    {
        var helper = new WindowInteropHelper(window);
        _hwnd = helper.EnsureHandle();
        _hwndSource = HwndSource.FromHwnd(_hwnd);
        _hwndSource?.AddHook(WndProc);
        Win32Native.AddClipboardFormatListener(_hwnd);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32Native.WM_CLIPBOARDUPDATE && IsEnabled)
        {
            if (DateTime.UtcNow >= _suppressUntilUtc)
            {
                _ = ReadLocalClipboardWithRetryAsync(force: false);
            }
        }
        return IntPtr.Zero;
    }

    /// <summary>
    /// Manually pushes whatever is currently on the local clipboard to connected PCs.
    /// </summary>
    public void ForceSyncNow()
    {
        if (!IsEnabled) return;
        _ = ReadLocalClipboardWithRetryAsync(force: true);
    }

    private async Task ReadLocalClipboardWithRetryAsync(bool force)
    {
        if (Interlocked.CompareExchange(ref _readingInProgress, 1, 0) != 0)
            return;

        try
        {
            // Small initial delay lets Explorer/Chrome/Snipping Tool release the Win32 clipboard lock
            if (!force)
                await Task.Delay(35).ConfigureAwait(false);

            for (int attempt = 0; attempt < 6; attempt++)
            {
                bool succeeded = false;
                var dispatcher = System.Windows.Application.Current?.Dispatcher;
                if (dispatcher is null) return;

                await dispatcher.InvokeAsync(() =>
                {
                    succeeded = TryReadLocalClipboard(force);
                });

                if (succeeded)
                    return;

                await Task.Delay(40).ConfigureAwait(false);
            }
        }
        catch { }
        finally
        {
            Interlocked.Exchange(ref _readingInProgress, 0);
        }
    }

    private bool TryReadLocalClipboard(bool force)
    {
        try
        {
            // 1. Files copied with Ctrl+C in Windows Explorer
            if (System.Windows.Clipboard.ContainsFileDropList())
            {
                var dropList = System.Windows.Clipboard.GetFileDropList();
                var files = new List<string>();
                long totalSize = 0;

                foreach (string? item in dropList)
                {
                    if (string.IsNullOrWhiteSpace(item) || !File.Exists(item))
                        continue;

                    var fi = new FileInfo(item);
                    totalSize += fi.Length;
                    files.Add(item);
                }

                if (files.Count > 0)
                {
                    if (totalSize > MaxAutoCopyFileBytes)
                    {
                        LogMessage?.Invoke($"Skipped auto-copy of {files.Count} file(s) ({totalSize / (1024 * 1024)} MB > 100 MB limit). Use Drag & Drop or Send File for large files.");
                        return true;
                    }

                    string key = "F:" + string.Join("|", files.Select(f => $"{f}:{new FileInfo(f).LastWriteTimeUtc.Ticks}"));
                    string hash = ComputeHash(Encoding.UTF8.GetBytes(key));
                    if (!force && hash == _lastHash) return true;

                    _lastHash = hash;
                    LocalFilesCopied?.Invoke(files.ToArray());
                    string label = files.Count == 1 ? Path.GetFileName(files[0]) : $"{files.Count} files";
                    ClipboardStatusUpdated?.Invoke($"Sending copied file(s): {label}");
                    LogMessage?.Invoke($"Clipboard file(s) queued for LAN paste: {label}.");
                    return true;
                }
            }

            // 2. Text copied with Ctrl+C
            if (System.Windows.Clipboard.ContainsText())
            {
                string text = System.Windows.Clipboard.GetText();
                if (string.IsNullOrEmpty(text)) return true;

                string hash = ComputeHash(Encoding.UTF8.GetBytes("T:" + text));
                if (!force && hash == _lastHash) return true;

                _lastHash = hash;
                LocalTextCopied?.Invoke(text);
                string preview = text.Replace("\r", " ").Replace("\n", " ").Trim();
                if (preview.Length > 32) preview = preview[..32] + "...";
                ClipboardStatusUpdated?.Invoke($"Clipboard synced: \"{preview}\"");
                LogMessage?.Invoke($"Clipboard text synced ({text.Length} chars).");
                return true;
            }

            // 3. Images copied with Ctrl+C / Win+Shift+S (Snipping Tool / Browser)
            if (System.Windows.Clipboard.ContainsImage() || System.Windows.Forms.Clipboard.ContainsImage())
            {
                byte[]? pngBytes = TryCaptureClipboardImageAsPng();
                if (pngBytes is null || pngBytes.Length == 0) return true;

                string hash = ComputeHash(pngBytes);
                if (!force && hash == _lastHash) return true;

                _lastHash = hash;
                LocalImageCopied?.Invoke(pngBytes);
                ClipboardStatusUpdated?.Invoke($"Clipboard image synced ({pngBytes.Length / 1024} KB)");
                LogMessage?.Invoke($"Clipboard image synced ({pngBytes.Length / 1024} KB PNG).");
                return true;
            }

            return true;
        }
        catch
        {
            // Clipboard temporarily locked by another app -> trigger retry
            return false;
        }
    }

    private static byte[]? TryCaptureClipboardImageAsPng()
    {
        // WinForms Clipboard.GetImage handles DIB / Snipping Tool / Chrome transparency more reliably than WPF's GetImage
        try
        {
            using var wfImg = System.Windows.Forms.Clipboard.GetImage();
            if (wfImg is not null)
            {
                using var ms = new MemoryStream();
                wfImg.Save(ms, ImageFormat.Png);
                return ms.ToArray();
            }
        }
        catch { }

        try
        {
            BitmapSource? wpfImg = System.Windows.Clipboard.GetImage();
            if (wpfImg is not null)
            {
                using var ms = new MemoryStream();
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(wpfImg));
                encoder.Save(ms);
                return ms.ToArray();
            }
        }
        catch { }

        return null;
    }

    public void ApplyRemoteText(string text)
    {
        if (!IsEnabled) return;

        string hash = ComputeHash(Encoding.UTF8.GetBytes("T:" + text));
        if (hash == _lastHash) return;

        _ = SetClipboardWithRetryAsync(() =>
        {
            _lastHash = hash;
            _suppressUntilUtc = DateTime.UtcNow.AddMilliseconds(600);
            System.Windows.Clipboard.SetDataObject(text, true);

            string preview = text.Replace("\r", " ").Replace("\n", " ").Trim();
            if (preview.Length > 32) preview = preview[..32] + "...";
            ClipboardStatusUpdated?.Invoke($"Ready to paste (Ctrl+V): \"{preview}\"");
            LogMessage?.Invoke($"Received clipboard text ({text.Length} chars) — press Ctrl+V to paste.");
        });
    }

    public void ApplyRemoteImage(byte[] pngBytes)
    {
        if (!IsEnabled || pngBytes.Length == 0) return;

        string hash = ComputeHash(pngBytes);
        if (hash == _lastHash) return;

        _ = SetClipboardWithRetryAsync(() =>
        {
            using var ms = new MemoryStream(pngBytes);
            var decoder = new PngBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];
            frame.Freeze();

            _lastHash = hash;
            _suppressUntilUtc = DateTime.UtcNow.AddMilliseconds(600);
            System.Windows.Clipboard.SetImage(frame);

            ClipboardStatusUpdated?.Invoke($"Ready to paste image (Ctrl+V) ({pngBytes.Length / 1024} KB)");
            LogMessage?.Invoke($"Received clipboard image ({pngBytes.Length / 1024} KB) — press Ctrl+V to paste.");
        });
    }

    public void PlaceReceivedFilesOnClipboard(IEnumerable<string> filePaths)
    {
        var validPaths = filePaths.Where(File.Exists).ToArray();
        if (validPaths.Length == 0) return;

        _ = SetClipboardWithRetryAsync(() =>
        {
            var list = new StringCollection();
            foreach (var p in validPaths)
                list.Add(p);

            string key = "F:" + string.Join("|", validPaths.Select(f => $"{f}:{new FileInfo(f).LastWriteTimeUtc.Ticks}"));
            _lastHash = ComputeHash(Encoding.UTF8.GetBytes(key));
            _suppressUntilUtc = DateTime.UtcNow.AddMilliseconds(600);
            System.Windows.Clipboard.SetFileDropList(list);

            string label = validPaths.Length == 1 ? Path.GetFileName(validPaths[0]) : $"{validPaths.Length} files";
            ClipboardStatusUpdated?.Invoke($"Ready to paste file (Ctrl+V): {label}");
        });
    }

    private static async Task SetClipboardWithRetryAsync(Action setAction)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null) return;

        for (int attempt = 0; attempt < 6; attempt++)
        {
            bool ok = false;
            await dispatcher.InvokeAsync(() =>
            {
                try
                {
                    setAction();
                    ok = true;
                }
                catch { }
            });

            if (ok) return;
            await Task.Delay(40).ConfigureAwait(false);
        }
    }

    private static string ComputeHash(byte[] data)
    {
        return Convert.ToHexString(SHA256.HashData(data));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_hwnd != IntPtr.Zero)
        {
            try { Win32Native.RemoveClipboardFormatListener(_hwnd); } catch { }
        }
        _hwndSource?.RemoveHook(WndProc);
    }
}
