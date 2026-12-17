// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WindowsCM.Core.Diagnostics;
using WindowsCM.Core.Popup;
using WindowsCM.Core.Settings;

namespace WindowsCM.App;

// Two-level cache (RAM + Disk) for website favicons with asynchronous non-blocking downloads.
// Provides frozen BitmapSource instances for 0ms rendering overhead and high UI framerate.
public static class FaviconService
{
    // Bounded: it grew by every domain ever copied.
    private static readonly LruCache<string, ImageSource> MemoryCache = new(256, StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, byte> ActiveDownloads = new(StringComparer.OrdinalIgnoreCase);
    // Offline, or a domain the service does not know: every card realization
    // started a new download for it. Retried after a while instead.
    private static readonly ConcurrentDictionary<string, DateTime> FailedUntil = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(15);
    private static readonly HttpClient HttpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(3),
        MaxResponseContentBufferSize = 1024 * 1024,
    };
    private static readonly string FaviconDir = Path.Combine(AppFolders.CacheDir(), "favicons");

    public static event Action<string>? FaviconUpdated;

    public static ImageSource? GetFavicon(string? rawUrl)
    {
        var domain = LinkDisplayHelper.GetDomain(rawUrl);
        if (string.IsNullOrWhiteSpace(domain) || domain == "Link" || !domain.Contains('.'))
        {
            return null;
        }

        // 1. Check in-memory cache (zero I/O on the UI thread).
        if (MemoryCache.TryGet(domain, out var cached))
        {
            return cached;
        }

        if (FailedUntil.TryGetValue(domain, out var retryAt) && retryAt > DateTime.UtcNow)
        {
            return null;
        }

        // 2. Load from local disk cache or download asynchronously off the UI
        // thread: cold disk reads after boot or long idle used to block card
        // realization synchronously on the UI thread.
        if (ActiveDownloads.TryAdd(domain, 0))
        {
            var localPath = Path.Combine(FaviconDir, $"{SanitizeFileName(domain)}.png");
            _ = Task.Run(() => LoadFromDiskOrDownloadAsync(domain, localPath));
        }

        return null;
    }

    // Loads already-cached disk favicons into memory on a background thread
    // without triggering network downloads.
    public static void PrewarmFromDisk(IEnumerable<string> urls)
    {
        var domains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var url in urls)
        {
            var domain = LinkDisplayHelper.GetDomain(url);
            if (!string.IsNullOrWhiteSpace(domain) && domain != "Link" && domain.Contains('.'))
            {
                domains.Add(domain);
            }
        }
        foreach (var domain in domains)
        {
            if (MemoryCache.TryGet(domain, out _))
            {
                continue;
            }
            var localPath = Path.Combine(FaviconDir, $"{SanitizeFileName(domain)}.png");
            if (File.Exists(localPath))
            {
                var loaded = LoadFrozenBitmap(localPath);
                if (loaded != null)
                {
                    MemoryCache.Set(domain, loaded);
                }
            }
        }
    }

    private static async Task LoadFromDiskOrDownloadAsync(string domain, string localPath)
    {
        var loadedOk = false;
        try
        {
            // Try local disk cache first (off the UI thread).
            if (File.Exists(localPath))
            {
                var diskBitmap = LoadFrozenBitmap(localPath);
                if (diskBitmap != null)
                {
                    loadedOk = true;
                    FailedUntil.TryRemove(domain, out _);
                    MemoryCache.Set(domain, diskBitmap);
                    NotifyFaviconUpdated(domain);
                    return;
                }
            }

            var cdnUrl = $"https://www.google.com/s2/favicons?domain={Uri.EscapeDataString(domain)}&sz=64";
            using var response = await HttpClient.GetAsync(cdnUrl).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                var bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                if (bytes.Length > 100) // Valid image payload
                {
                    // "Clear cache" deletes the folder while the app runs.
                    Directory.CreateDirectory(FaviconDir);
                    var tempPath = localPath + ".tmp" + Guid.NewGuid().ToString("N")[..6];
                    await File.WriteAllBytesAsync(tempPath, bytes).ConfigureAwait(false);
                    File.Move(tempPath, localPath, overwrite: true);

                    // Load frozen image off the UI thread.
                    var bitmap = LoadFrozenBitmap(localPath);
                    if (bitmap != null)
                    {
                        loadedOk = true;
                        FailedUntil.TryRemove(domain, out _);
                        MemoryCache.Set(domain, bitmap);
                        NotifyFaviconUpdated(domain);
                    }
                }
            }
        }
        catch
        {
            // Best effort: network failures or DNS timeouts silently degrade to fallback UI
        }
        finally
        {
            if (!loadedOk)
            {
                FailedUntil[domain] = DateTime.UtcNow + RetryAfter;
            }
            ActiveDownloads.TryRemove(domain, out _);
        }
    }

    private static void NotifyFaviconUpdated(string domain)
    {
        if (System.Windows.Application.Current?.Dispatcher is { } dispatcher)
        {
            _ = dispatcher.BeginInvoke(new Action(() => FaviconUpdated?.Invoke(domain)));
        }
        else
        {
            FaviconUpdated?.Invoke(domain);
        }
    }

    private static ImageSource? LoadFrozenBitmap(string filePath)
    {
        try
        {
            var bytes = File.ReadAllBytes(filePath);
            using var stream = new MemoryStream(bytes);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.DecodePixelWidth = 64;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch
        {
            return null;
        }
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return string.Concat(name.Select(c => invalid.Contains(c) ? '_' : c));
    }
}
