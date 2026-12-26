using System.Collections.Concurrent;
using System.Net.Http;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using UnityEngine.UI;

namespace FanChenModManager.InGame.Services;

/// <summary>
/// Thread-safe asynchronous Steam Workshop thumbnail cache for IL2CPP UGUI.
/// Appends ?imw=180&amp;imh=180&amp;ima=fit on images.steamusercontent.com URLs,
/// downloads raw image bytes on background Task.Run threads, decodes Texture2D + Sprite
/// strictly on the Unity main thread inside TickMainThreadQueue(), prevents #FFFFFF white
/// placeholder flashes via dark warm-obsidian PlaceholderTint (#1C1915), and enforces a 64-sprite
/// LRU cache that explicitly calls UnityEngine.Object.Destroy on evicted textures.
/// </summary>
public sealed class WorkshopThumbnailCache
{
    public const int MaxCachedSprites = 64;
    public const int DefaultThumbSize = 180;
    private const int MaxDownloadBytes = 8 * 1024 * 1024;

    public const float PlaceholderTintR = 0.11f;
    public const float PlaceholderTintG = 0.098f;
    public const float PlaceholderTintB = 0.082f;

    /// <summary>
    /// Dark warm-obsidian tint (#1C1915) applied immediately to placeholder sprites while thumbnails download
    /// so UGUI Images never flash a blinding #FFFFFF white square.
    /// Defined as a property (not a static field) so static URL/SSRF helpers work in headless .NET tests outside IL2CPP.
    /// </summary>
    public static Color PlaceholderTint => new(PlaceholderTintR, PlaceholderTintG, PlaceholderTintB, 1f);

    private static Texture2D? _fallbackPlaceholderTexture;
    private static Sprite? _fallbackPlaceholderSprite;

    private static readonly HashSet<string> AllowedSteamCdnHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "images.steamusercontent.com",
        "steamuserimages-a.akamaihd.net",
        "cdn.akamai.steamstatic.com",
        "steamcdn-a.akamaihd.net",
        "shared.akamai.steamstatic.com",
        "avatars.steamstatic.com",
    };

    public static WorkshopThumbnailCache Instance { get; } = new();

    private readonly struct LruEntry
    {
        public string CacheKey { get; init; }
        public Texture2D Texture { get; init; }
        public Sprite Sprite { get; init; }
    }

    private readonly struct MainThreadDecodeJob
    {
        public string CacheKey { get; init; }
        public byte[]? ImageBytes { get; init; }
    }

    private readonly Lazy<HttpClient> _lazyHttpClient;
    private HttpClient Http => _lazyHttpClient.Value;
    private readonly SemaphoreSlim _downloadConcurrency = new(4, 4);

    // Main-thread-only LRU structures
    private readonly Dictionary<string, LinkedListNode<LruEntry>> _lruMap = new(StringComparer.Ordinal);
    private readonly LinkedList<LruEntry> _lruList = new();
    private readonly HashSet<string> _failedKeys = new(StringComparer.Ordinal);

    // Cross-thread coordination
    private readonly object _inflightLock = new();
    private readonly Dictionary<string, List<Action<Sprite?>>> _inflightCallbacks = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<MainThreadDecodeJob> _decodeQueue = new();

    // Tracks latest URL bound to a UGUI Image instance ID so recycled/scrolled cards ignore stale callbacks
    private readonly Dictionary<int, string> _boundKeyByImageId = new();

    private WorkshopThumbnailCache()
    {
        _lazyHttpClient = new Lazy<HttpClient>(() =>
        {
            var handler = new HttpClientHandler
            {
                UseProxy = true,
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 3,
            };
            var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(8),
            };
            client.DefaultRequestHeaders.TryAddWithoutValidation(
                "User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) FanChenModManager/1.0");
            return client;
        }, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public int CachedCount => _lruList.Count;

    /// <summary>
    /// Lazy 4x4 white procedural Sprite tinted with <see cref="PlaceholderTint"/> (#1C1915)
    /// whenever a caller passes placeholder: null to <see cref="BindToImage"/>.
    /// </summary>
    public static Sprite GetFallbackPlaceholderSprite()
    {
        if (_fallbackPlaceholderSprite != null && !_fallbackPlaceholderSprite.WasCollected &&
            _fallbackPlaceholderTexture != null && !_fallbackPlaceholderTexture.WasCollected)
        {
            return _fallbackPlaceholderSprite;
        }

        var tex = new Texture2D(4, 4, TextureFormat.RGBA32, mipChain: false);
        tex.hideFlags = HideFlags.HideAndDontSave;
        var pixels = new Il2CppStructArray<Color>(16);
        for (int i = 0; i < 16; i++)
        {
            pixels[i] = Color.white;
        }
        tex.SetPixels(pixels);
        tex.Apply();

        Sprite spr = Sprite.Create(tex, new Rect(0f, 0f, 4f, 4f), new Vector2(0.5f, 0.5f), 100f);
        spr.hideFlags = HideFlags.HideAndDontSave;

        _fallbackPlaceholderTexture = tex;
        _fallbackPlaceholderSprite = spr;
        return _fallbackPlaceholderSprite;
    }

    public static bool IsAllowedThumbnailUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return false;
        }
        if (!Uri.TryCreate(rawUrl!.Trim(), UriKind.Absolute, out Uri? uri))
        {
            return false;
        }
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }
        if (!uri.IsDefaultPort && uri.Port != 443)
        {
            return false;
        }
        return AllowedSteamCdnHosts.Contains(uri.Host);
    }

    /// <summary>
    /// Validates against the Steam CDN domain whitelist and appends ?imw=180&amp;imh=180&amp;ima=fit
    /// on images.steamusercontent.com URLs to shrink 2MB raw previews down to ~12KB thumbnails.
    /// Returns empty string if the URL is empty or fails whitelist validation.
    /// </summary>
    public static string NormalizeThumbnailUrl(
        string? rawUrl,
        int targetWidth = DefaultThumbSize,
        int targetHeight = DefaultThumbSize)
    {
        if (!IsAllowedThumbnailUrl(rawUrl))
        {
            return "";
        }

        string trimmed = rawUrl!.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri))
        {
            return "";
        }

        int w = Math.Clamp(targetWidth <= 0 ? DefaultThumbSize : targetWidth, 32, 1024);
        int h = Math.Clamp(targetHeight <= 0 ? DefaultThumbSize : targetHeight, 32, 1024);

        if (uri.Host.Equals("images.steamusercontent.com", StringComparison.OrdinalIgnoreCase) ||
            uri.Host.Equals("steamuserimages-a.akamaihd.net", StringComparison.OrdinalIgnoreCase))
        {
            string query = uri.Query ?? "";
            if (!query.Contains("imw=", StringComparison.OrdinalIgnoreCase))
            {
                string sep = string.IsNullOrEmpty(query) ? "?" : "&";
                return $"{trimmed}{sep}imw={w}&imh={h}&ima=fit";
            }
        }

        return trimmed;
    }

    public bool TryGetCachedSprite(
        string? previewUrl,
        out Sprite? sprite,
        int targetWidth = DefaultThumbSize,
        int targetHeight = DefaultThumbSize)
    {
        sprite = null;
        string normalized = NormalizeThumbnailUrl(previewUrl, targetWidth, targetHeight);
        if (string.IsNullOrEmpty(normalized))
        {
            return false;
        }

        return TryTouchLruOnMainThread(normalized, out sprite);
    }

    /// <summary>
    /// Requests an asynchronous Workshop thumbnail and invokes <paramref name="onLoaded"/> strictly on the Unity main thread.
    /// </summary>
    public void RequestThumbnail(
        string? previewUrl,
        Action<Sprite?>? onLoaded,
        int targetWidth = DefaultThumbSize,
        int targetHeight = DefaultThumbSize)
    {
        string normalized = NormalizeThumbnailUrl(previewUrl, targetWidth, targetHeight);
        if (string.IsNullOrEmpty(normalized))
        {
            onLoaded?.Invoke(null);
            return;
        }

        if (TryTouchLruOnMainThread(normalized, out Sprite? cached))
        {
            onLoaded?.Invoke(cached);
            return;
        }

        if (_failedKeys.Contains(normalized))
        {
            onLoaded?.Invoke(null);
            return;
        }

        bool shouldStartDownload = false;
        lock (_inflightLock)
        {
            if (_inflightCallbacks.TryGetValue(normalized, out List<Action<Sprite?>>? list))
            {
                if (onLoaded != null)
                {
                    list.Add(onLoaded);
                }
            }
            else
            {
                var callbacks = new List<Action<Sprite?>>(2);
                if (onLoaded != null)
                {
                    callbacks.Add(onLoaded);
                }
                _inflightCallbacks[normalized] = callbacks;
                shouldStartDownload = true;
            }
        }

        if (shouldStartDownload)
        {
            string rawForDesktopProxy = previewUrl!.Trim();
            Task.Run(() => DownloadBytesWorkerAsync(normalized, rawForDesktopProxy));
        }
    }

    /// <summary>
    /// Safe helper for binding an async Workshop thumbnail (or local cover file fallback) directly to a UGUI Image.
    /// Immediately applies dark warm-obsidian PlaceholderTint (#1C1915) whenever not hitting a decoded cached Sprite,
    /// eliminating #FFFFFF white placeholder squares, and switches to Color.white only when the real Sprite is assigned.
    /// </summary>
    public void BindToImage(
        Image? targetImage,
        string? previewUrl,
        Sprite? placeholder = null,
        string? localFallbackPath = null,
        int targetWidth = DefaultThumbSize,
        int targetHeight = DefaultThumbSize)
    {
        if (targetImage == null || targetImage.WasCollected)
        {
            return;
        }

        int imageId = targetImage.GetInstanceID();

        // 1. Check local disk cover hit first
        if (!string.IsNullOrWhiteSpace(localFallbackPath) && File.Exists(localFallbackPath))
        {
            string localKey = $"local:{Path.GetFullPath(localFallbackPath)}";
            _boundKeyByImageId[imageId] = localKey;
            if (TryTouchLruOnMainThread(localKey, out Sprite? localCached) && localCached != null)
            {
                AssignRealThumbnailSprite(targetImage, localCached);
                return;
            }

            try
            {
                byte[] diskBytes = File.ReadAllBytes(localFallbackPath);
                Sprite? created = DecodeAndInsertLruOnMainThread(localKey, diskBytes);
                if (created != null)
                {
                    AssignRealThumbnailSprite(targetImage, created);
                    return;
                }
            }
            catch
            {
                // Fall through to remote preview URL
            }
        }

        string normalized = NormalizeThumbnailUrl(previewUrl, targetWidth, targetHeight);
        _boundKeyByImageId[imageId] = normalized;

        // 2. Check immediate in-memory LRU decoded Sprite hit
        if (!string.IsNullOrEmpty(normalized) &&
            TryTouchLruOnMainThread(normalized, out Sprite? hit) &&
            hit != null)
        {
            AssignRealThumbnailSprite(targetImage, hit);
            return;
        }

        // 3. Not an immediate decoded thumbnail hit: ALWAYS assign dark warm-obsidian placeholder IMMEDIATELY!
        ApplyDarkPlaceholderImmediate(targetImage, placeholder);

        if (string.IsNullOrEmpty(normalized) || _failedKeys.Contains(normalized))
        {
            return;
        }

        RequestThumbnail(
            previewUrl,
            loadedSprite =>
            {
                if (targetImage == null || targetImage.WasCollected || targetImage.gameObject == null)
                {
                    _boundKeyByImageId.Remove(imageId);
                    return;
                }
                if (!_boundKeyByImageId.TryGetValue(imageId, out string? expectedKey) ||
                    !string.Equals(expectedKey, normalized, StringComparison.Ordinal))
                {
                    return;
                }
                if (loadedSprite != null && !loadedSprite.WasCollected)
                {
                    AssignRealThumbnailSprite(targetImage, loadedSprite);
                }
            },
            targetWidth,
            targetHeight);
    }

    private static void ApplyDarkPlaceholderImmediate(Image targetImage, Sprite? placeholder)
    {
        Sprite effectivePlaceholder = (placeholder != null && !placeholder.WasCollected)
            ? placeholder
            : GetFallbackPlaceholderSprite();
        targetImage.sprite = effectivePlaceholder;
        targetImage.type = effectivePlaceholder.border != Vector4.zero ? Image.Type.Sliced : Image.Type.Simple;
        targetImage.color = PlaceholderTint;
    }

    private static void AssignRealThumbnailSprite(Image targetImage, Sprite realSprite)
    {
        targetImage.type = Image.Type.Simple;
        targetImage.sprite = realSprite;
        targetImage.color = Color.white;
    }

    /// <summary>
    /// Must be called every frame from ModManagerModalHost.Update() on the Unity main thread.
    /// Decodes downloaded PNG/JPEG byte buffers into Texture2D + Sprite and runs 64-entry LRU eviction.
    /// </summary>
    public void TickMainThreadQueue(int maxUploadsPerFrame = 3)
    {
        int limit = Math.Max(1, maxUploadsPerFrame);
        int processed = 0;

        while (processed < limit && _decodeQueue.TryDequeue(out MainThreadDecodeJob job))
        {
            processed++;
            Sprite? sprite = null;

            if (job.ImageBytes != null && job.ImageBytes.Length > 0)
            {
                sprite = DecodeAndInsertLruOnMainThread(job.CacheKey, job.ImageBytes);
            }

            if (sprite == null)
            {
                _failedKeys.Add(job.CacheKey);
            }

            List<Action<Sprite?>>? callbacks = null;
            lock (_inflightLock)
            {
                if (_inflightCallbacks.TryGetValue(job.CacheKey, out callbacks))
                {
                    _inflightCallbacks.Remove(job.CacheKey);
                }
            }

            if (callbacks != null)
            {
                foreach (Action<Sprite?> cb in callbacks)
                {
                    try
                    {
                        cb(sprite);
                    }
                    catch
                    {
                        // Guard against destroyed UGUI target inside user callback
                    }
                }
            }
        }
    }

    public void ClearFailedCache()
    {
        _failedKeys.Clear();
    }

    public void ClearAll()
    {
        _failedKeys.Clear();
        _boundKeyByImageId.Clear();

        foreach (LruEntry entry in _lruList)
        {
            DestroyEntryOnMainThread(entry);
        }
        _lruList.Clear();
        _lruMap.Clear();
    }

    private async Task DownloadBytesWorkerAsync(string normalizedCdnUrl, string originalRawUrl)
    {
        byte[]? downloaded = null;
        await _downloadConcurrency.WaitAsync().ConfigureAwait(false);
        try
        {
            // Fast path 1: If Desktop Manager (:18760) is online, try its in-memory thumbnail cache proxy (1.5s cap)
            if (InGameStateStore.Instance.IsDesktopPanelOnline)
            {
                string panelBase = (InGameStateStore.Instance.Bridge.WebPanelUrl ?? "http://127.0.0.1:18760").TrimEnd('/');
                if (Uri.TryCreate(panelBase, UriKind.Absolute, out Uri? panelUri) &&
                    (panelUri.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                     panelUri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)))
                {
                    string proxyUrl = $"{panelBase}/api/workshop/thumb?url={Uri.EscapeDataString(originalRawUrl)}";
                    downloaded = await TryFetchBytesWithTimeoutAsync(proxyUrl, 1500).ConfigureAwait(false);
                }
            }

            // Fast path 2: Direct Steam CDN download (?imw=180&imh=180&ima=fit) via system proxy / direct
            if (downloaded == null || downloaded.Length == 0)
            {
                downloaded = await TryFetchBytesWithTimeoutAsync(normalizedCdnUrl, 7000).ConfigureAwait(false);
            }
        }
        catch
        {
            downloaded = null;
        }
        finally
        {
            _downloadConcurrency.Release();
            _decodeQueue.Enqueue(new MainThreadDecodeJob
            {
                CacheKey = normalizedCdnUrl,
                ImageBytes = downloaded,
            });
        }
    }

    private async Task<byte[]?> TryFetchBytesWithTimeoutAsync(string url, int timeoutMs)
    {
        try
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            using HttpResponseMessage resp = await Http
                .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                .ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            long? contentLen = resp.Content.Headers.ContentLength;
            if (contentLen.HasValue && (contentLen.Value <= 0 || contentLen.Value > MaxDownloadBytes))
            {
                return null;
            }

            byte[] bytes = await resp.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
            if (bytes.Length == 0 || bytes.Length > MaxDownloadBytes)
            {
                return null;
            }
            return bytes;
        }
        catch
        {
            return null;
        }
    }

    private bool TryTouchLruOnMainThread(string cacheKey, out Sprite? sprite)
    {
        sprite = null;
        if (!_lruMap.TryGetValue(cacheKey, out LinkedListNode<LruEntry>? node))
        {
            return false;
        }

        LruEntry entry = node.Value;
        if (entry.Sprite == null || entry.Sprite.WasCollected || entry.Texture == null || entry.Texture.WasCollected)
        {
            _lruList.Remove(node);
            _lruMap.Remove(cacheKey);
            DestroyEntryOnMainThread(entry);
            return false;
        }

        if (_lruList.First != node)
        {
            _lruList.Remove(node);
            _lruList.AddFirst(node);
        }

        sprite = entry.Sprite;
        return true;
    }

    private Sprite? DecodeAndInsertLruOnMainThread(string cacheKey, byte[] rawBytes)
    {
        if (TryTouchLruOnMainThread(cacheKey, out Sprite? existing) && existing != null)
        {
            return existing;
        }

        Texture2D? tex = null;
        try
        {
            var il2cppBytes = new Il2CppStructArray<byte>(rawBytes);
            tex = new Texture2D(2, 2, TextureFormat.RGBA32, mipChain: false);
            tex.hideFlags = HideFlags.HideAndDontSave;
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;

            if (!ImageConversion.LoadImage(tex, il2cppBytes, markNonReadable: true) ||
                tex.width <= 0 ||
                tex.height <= 0)
            {
                UnityEngine.Object.Destroy(tex);
                return null;
            }

            Sprite spr = Sprite.Create(
                tex,
                new Rect(0f, 0f, tex.width, tex.height),
                new Vector2(0.5f, 0.5f),
                100f);
            spr.hideFlags = HideFlags.HideAndDontSave;

            var entry = new LruEntry
            {
                CacheKey = cacheKey,
                Texture = tex,
                Sprite = spr,
            };

            LinkedListNode<LruEntry> node = _lruList.AddFirst(entry);
            _lruMap[cacheKey] = node;

            while (_lruList.Count > MaxCachedSprites && _lruList.Last != null)
            {
                LinkedListNode<LruEntry> victimNode = _lruList.Last;
                LruEntry victim = victimNode.Value;
                _lruList.RemoveLast();
                _lruMap.Remove(victim.CacheKey);
                DestroyEntryOnMainThread(victim);
            }

            return spr;
        }
        catch
        {
            if (tex != null && !tex.WasCollected)
            {
                UnityEngine.Object.Destroy(tex);
            }
            return null;
        }
    }

    private static void DestroyEntryOnMainThread(LruEntry entry)
    {
        try
        {
            if (entry.Sprite != null && !entry.Sprite.WasCollected)
            {
                UnityEngine.Object.Destroy(entry.Sprite);
            }
        }
        catch
        {
            // Ignore already destroyed Sprite
        }

        try
        {
            if (entry.Texture != null && !entry.Texture.WasCollected)
            {
                UnityEngine.Object.Destroy(entry.Texture);
            }
        }
        catch
        {
            // Ignore already destroyed Texture2D
        }
    }
}
