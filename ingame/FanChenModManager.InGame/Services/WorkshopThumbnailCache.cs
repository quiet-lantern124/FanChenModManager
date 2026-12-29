using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using UnityEngine.UI;

namespace FanChenModManager.InGame.Services;

/// <summary>
/// Thread-safe asynchronous Steam Workshop thumbnail cache for IL2CPP UGUI.
/// Features:
/// - Appends ?imw=180&amp;imh=180&amp;ima=fit on images.steamusercontent.com URLs
/// - 8-way concurrent background download (SemaphoreSlim(8, 8))
/// - 50 MB persistent disk LRU cache under EffectiveManagerDataDir/thumbs (SHA256[:24].img &amp; local_&lt;hash&gt;.jpg)
///   with atomic writes (*.tmp.&lt;guid&gt; + File.Move overwrite) and throttled background trim to 40 MB
/// - GPU downsampling to &lt;= 256px for oversized local/remote textures with async compact JPEG disk persistence
/// - Frame-budgeted main-thread upload queue (&lt;= 3.0ms/frame, &lt;= 2 uploads/frame, &lt;= 1 raw local decode/frame)
/// - ZERO main-thread disk I/O or directory scanning; all disk read/write/prune executes inside Task.Run
/// - Dark warm-obsidian PlaceholderTint (#1C1915) preventing #FFFFFF white flashes
/// - 256-sprite reference-aware in-memory LRU cache calling UnityEngine.Object.Destroy only on unreferenced evicted textures
/// - Top-12 background thumbnail prefetch via PrefetchThumbnails(...)
/// </summary>
public sealed class WorkshopThumbnailCache
{
    public const int MaxCachedSprites = 256;
    public const int MaxThumbnailTextureDimension = 256;
    public const int MinDynamicDecodeDimension = 192;
    public const int MaxDynamicDecodeDimension = 360;
    public const int DefaultThumbSize = 180;
    public const int DefaultMaxUploadsPerFrame = 2;
    public const double FrameUploadBudgetMs = 3.0;
    public const int DefaultPrefetchCount = 12;
    public const long MaxDiskCacheBytes = 50L * 1024L * 1024L;
    public const long TrimTargetDiskCacheBytes = 40L * 1024L * 1024L;

    private const int MaxDownloadBytes = 8 * 1024 * 1024;
    private const int PruneEveryNWrites = 12;
    private const int DownsampledJpegQuality = 82;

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

    private sealed class LruEntry
    {
        public string CacheKey { get; init; } = "";
        public Texture2D Texture { get; init; } = null!;
        public Sprite Sprite { get; init; } = null!;
        public List<Image> BoundImages { get; } = new();
    }

    private readonly struct MainThreadDecodeJob
    {
        public string CacheKey { get; init; }
        public byte[]? ImageBytes { get; init; }
        public bool IsLocalRawSource { get; init; }
        public int MaxDecodeDimension { get; init; }
        public string? LocalThumbsDir { get; init; }
        public string? LocalDownsampledDiskPath { get; init; }
    }

    private readonly Lazy<HttpClient> _lazyHttpClient;
    private HttpClient Http => _lazyHttpClient.Value;
    private readonly SemaphoreSlim _downloadConcurrency = new(8, 8);

    // Main-thread-only LRU structures
    private readonly Dictionary<string, LinkedListNode<LruEntry>> _lruMap = new(StringComparer.Ordinal);
    private readonly LinkedList<LruEntry> _lruList = new();
    private readonly List<LruEntry> _orphanedEntries = new();
    private bool _pendingDeferredSweep;
    private int _maxDecodedTextureDimension;

    // Thread-safe fast mirrors so PrefetchThumbnails can run safely from any thread without locking _lruMap
    private readonly ConcurrentDictionary<string, byte> _ramCachedKeys = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _failedKeys = new(StringComparer.Ordinal);

    // Cross-thread coordination
    private readonly object _inflightLock = new();
    private readonly Dictionary<string, List<Action<Sprite?>>> _inflightCallbacks = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<MainThreadDecodeJob> _decodeQueue = new();

    // Tracks latest URL bound to a UGUI Image instance ID so recycled/scrolled cards ignore stale callbacks
    private readonly Dictionary<int, string> _boundKeyByImageId = new();

    // Background disk cache prune throttling
    private int _diskWriteCounter;
    private int _pruneInFlight;
    private long _lastPruneUtcTicks;

    /// <summary>
    /// Optional explicit thumbs/ cache directory override for isolated unit tests.
    /// When null/empty, resolves Path.Combine(EffectiveManagerDataDir, "thumbs").
    /// </summary>
    public string? DiskCacheDirectoryOverride { get; set; }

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
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) FanChenModManager/1.2");
            return client;
        }, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public int CachedCount => _lruList.Count;

    /// <summary>
    /// Diagnostic metric reporting the largest texture dimension (max(width, height)) currently/previously
    /// admitted into the RAM LRU cache after GPU downsampling (expected &lt;= 256).
    /// </summary>
    public int MaxDecodedTextureDimension => _maxDecodedTextureDimension;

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

    /// <summary>
    /// Deterministic path-traversal-proof cache file name for remote thumbnails: SHA256(normalizedUrl)[:24] + ".img".
    /// </summary>
    public static string ComputeDiskCacheFileName(string normalizedUrl)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalizedUrl ?? ""));
        string hex = Convert.ToHexString(hash).ToLowerInvariant();
        return hex[..24] + ".img";
    }

    /// <summary>
    /// Computes dynamic GPU downsample cap from caller's requested display dimensions:
    /// Math.Clamp(Math.Max(targetWidth, targetHeight), 192, 360).
    /// Keeps list/avatar thumbnails compact (&lt;= 256px) while preserving crisp detail banners (e.g. 324x182).
    /// </summary>
    public static int ResolveMaxDecodeDimension(int targetWidth, int targetHeight)
    {
        int req = Math.Max(targetWidth, targetHeight);
        if (req <= 0)
        {
            return MaxThumbnailTextureDimension;
        }
        return Math.Clamp(req, MinDynamicDecodeDimension, MaxDynamicDecodeDimension);
    }

    /// <summary>
    /// Deterministic cache file name for GPU-downsampled local cover/portrait thumbnails:
    /// "local_" + SHA256(path|size|mtimeTicks|maxDim)[:24] + ".jpg".
    /// </summary>
    public static string ComputeLocalDownsampledCacheFileName(
        string localPath,
        long fileSize,
        long lastWriteUtcTicks,
        int maxDimension = MaxThumbnailTextureDimension)
    {
        string key = maxDimension == MaxThumbnailTextureDimension
            ? $"{localPath ?? ""}|{fileSize}|{lastWriteUtcTicks}"
            : $"{localPath ?? ""}|{fileSize}|{lastWriteUtcTicks}|{maxDimension}";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        string hex = Convert.ToHexString(hash).ToLowerInvariant();
        return "local_" + hex[..24] + ".jpg";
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
    /// Thread-safe background prefetch for the first <paramref name="maxCount"/> (default 12) uncached thumbnails.
    /// Skips URLs already cached in RAM, currently in-flight, or previously failed.
    /// </summary>
    public void PrefetchThumbnails(
        IEnumerable<string?>? previewUrls,
        int maxCount = DefaultPrefetchCount,
        int targetWidth = DefaultThumbSize,
        int targetHeight = DefaultThumbSize)
    {
        if (previewUrls == null || maxCount <= 0)
        {
            return;
        }

        int scheduled = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string? rawUrl in previewUrls)
        {
            if (scheduled >= maxCount)
            {
                break;
            }

            string normalized = NormalizeThumbnailUrl(rawUrl, targetWidth, targetHeight);
            if (string.IsNullOrEmpty(normalized) || !seen.Add(normalized))
            {
                continue;
            }

            if (_ramCachedKeys.ContainsKey(normalized) || _failedKeys.ContainsKey(normalized))
            {
                continue;
            }

            bool shouldLaunch = false;
            lock (_inflightLock)
            {
                if (!_inflightCallbacks.ContainsKey(normalized))
                {
                    _inflightCallbacks[normalized] = new List<Action<Sprite?>>(1);
                    shouldLaunch = true;
                }
            }

            if (shouldLaunch)
            {
                scheduled++;
                string rawForProxy = rawUrl!.Trim();
                int maxDecodeDim = ResolveMaxDecodeDimension(targetWidth, targetHeight);
                Task.Run(() => FetchOrLoadFromDiskWorkerAsync(normalized, rawForProxy, maxDecodeDim));
            }
        }
    }

    /// <summary>
    /// Requests an asynchronous Workshop thumbnail (checking RAM LRU -> off-thread disk cache -> 8-way HTTP CDN)
    /// and invokes <paramref name="onLoaded"/> strictly on the Unity main thread inside TickMainThreadQueue().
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

        if (_failedKeys.ContainsKey(normalized))
        {
            onLoaded?.Invoke(null);
            return;
        }

        bool shouldStartWorker = false;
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
                shouldStartWorker = true;
            }
        }

        if (shouldStartWorker)
        {
            string rawForDesktopProxy = previewUrl!.Trim();
            int maxDecodeDim = ResolveMaxDecodeDimension(targetWidth, targetHeight);
            Task.Run(() => FetchOrLoadFromDiskWorkerAsync(normalized, rawForDesktopProxy, maxDecodeDim));
        }
    }

    /// <summary>
    /// Safe helper for binding an async Workshop thumbnail (or local cover file fallback) directly to a UGUI Image.
    /// Performs ZERO synchronous disk I/O on the Unity main thread; immediately applies dark warm-obsidian
    /// PlaceholderTint (#1C1915) whenever not hitting a decoded RAM Sprite, eliminating #FFFFFF white flashes.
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

        // 1. Check in-memory RAM hit for local cover path (ZERO synchronous disk I/O on main thread)
        if (!string.IsNullOrWhiteSpace(localFallbackPath))
        {
            int maxDecodeDim = ResolveMaxDecodeDimension(targetWidth, targetHeight);
            string localKey = maxDecodeDim > MaxThumbnailTextureDimension
                ? $"local:{localFallbackPath!.Trim()}@{maxDecodeDim}"
                : $"local:{localFallbackPath!.Trim()}";
            if (TryTouchLruOnMainThread(localKey, out Sprite? localCached) && localCached != null)
            {
                _boundKeyByImageId[imageId] = localKey;
                ApplySpriteToTarget(targetImage, localCached, localKey);
                return;
            }

            if (!_failedKeys.ContainsKey(localKey))
            {
                _boundKeyByImageId[imageId] = localKey;
                ApplyDarkPlaceholderImmediate(targetImage, placeholder);
                RequestLocalFileAsync(
                    localKey,
                    localFallbackPath!.Trim(),
                    previewUrl,
                    placeholder,
                    targetImage,
                    imageId,
                    targetWidth,
                    targetHeight);
                return;
            }
        }

        BindRemoteThumbnailOnMainThread(targetImage, imageId, previewUrl, placeholder, targetWidth, targetHeight);
    }

    private void BindRemoteThumbnailOnMainThread(
        Image targetImage,
        int imageId,
        string? previewUrl,
        Sprite? placeholder,
        int targetWidth,
        int targetHeight)
    {
        string normalized = NormalizeThumbnailUrl(previewUrl, targetWidth, targetHeight);
        _boundKeyByImageId[imageId] = normalized;

        // Immediate in-memory LRU decoded Sprite hit
        if (!string.IsNullOrEmpty(normalized) &&
            TryTouchLruOnMainThread(normalized, out Sprite? hit) &&
            hit != null)
        {
            ApplySpriteToTarget(targetImage, hit, normalized);
            return;
        }

        // Not an immediate decoded thumbnail hit: ALWAYS assign dark warm-obsidian placeholder IMMEDIATELY!
        ApplyDarkPlaceholderImmediate(targetImage, placeholder);

        if (string.IsNullOrEmpty(normalized) || _failedKeys.ContainsKey(normalized))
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
                    ApplySpriteToTarget(targetImage, loadedSprite, normalized);
                }
            },
            targetWidth,
            targetHeight);
    }

    private void RequestLocalFileAsync(
        string localKey,
        string localPath,
        string? fallbackRemoteUrl,
        Sprite? placeholder,
        Image targetImage,
        int imageId,
        int targetWidth,
        int targetHeight)
    {
        Action<Sprite?> onLocalLoaded = loadedSprite =>
        {
            if (targetImage == null || targetImage.WasCollected || targetImage.gameObject == null)
            {
                _boundKeyByImageId.Remove(imageId);
                return;
            }
            if (!_boundKeyByImageId.TryGetValue(imageId, out string? expectedKey) ||
                !string.Equals(expectedKey, localKey, StringComparison.Ordinal))
            {
                return;
            }
            if (loadedSprite != null && !loadedSprite.WasCollected)
            {
                ApplySpriteToTarget(targetImage, loadedSprite, localKey);
            }
            else if (!string.IsNullOrWhiteSpace(fallbackRemoteUrl))
            {
                BindRemoteThumbnailOnMainThread(targetImage, imageId, fallbackRemoteUrl, placeholder, targetWidth, targetHeight);
            }
        };

        bool shouldStart = false;
        lock (_inflightLock)
        {
            if (_inflightCallbacks.TryGetValue(localKey, out List<Action<Sprite?>>? list))
            {
                list.Add(onLocalLoaded);
            }
            else
            {
                _inflightCallbacks[localKey] = new List<Action<Sprite?>>(2) { onLocalLoaded };
                shouldStart = true;
            }
        }

        if (shouldStart)
        {
            int maxDecodeDim = ResolveMaxDecodeDimension(targetWidth, targetHeight);
            Task.Run(async () =>
            {
                byte[]? bytes = null;
                bool isLocalRawSource = false;
                string? thumbsDir = null;
                string? localDownsampledDiskPath = null;
                try
                {
                    if (File.Exists(localPath))
                    {
                        var fi = new FileInfo(localPath);
                        if (fi.Length > 0 && fi.Length <= MaxDownloadBytes)
                        {
                            thumbsDir = ResolveDiskCacheDirectory();
                            if (!string.IsNullOrWhiteSpace(thumbsDir))
                            {
                                string cacheName = ComputeLocalDownsampledCacheFileName(
                                    localPath,
                                    fi.Length,
                                    fi.LastWriteTimeUtc.Ticks,
                                    maxDecodeDim);
                                string candidateCachePath = Path.Combine(thumbsDir!, cacheName);
                                byte[]? cachedSmall = await TryReadDiskCacheFileAsync(candidateCachePath).ConfigureAwait(false);
                                if (cachedSmall != null && cachedSmall.Length > 0)
                                {
                                    bytes = cachedSmall;
                                    isLocalRawSource = false;
                                }
                                else
                                {
                                    bytes = await File.ReadAllBytesAsync(localPath).ConfigureAwait(false);
                                    isLocalRawSource = true;
                                    localDownsampledDiskPath = candidateCachePath;
                                }
                            }
                            else
                            {
                                bytes = await File.ReadAllBytesAsync(localPath).ConfigureAwait(false);
                                isLocalRawSource = true;
                            }
                        }
                    }
                }
                catch
                {
                    bytes = null;
                    isLocalRawSource = false;
                    localDownsampledDiskPath = null;
                }
                finally
                {
                    _decodeQueue.Enqueue(new MainThreadDecodeJob
                    {
                        CacheKey = localKey,
                        ImageBytes = bytes,
                        IsLocalRawSource = isLocalRawSource,
                        MaxDecodeDimension = maxDecodeDim,
                        LocalThumbsDir = thumbsDir,
                        LocalDownsampledDiskPath = localDownsampledDiskPath,
                    });
                }
            });
        }
    }

    private static void ApplyDarkPlaceholderImmediate(Image targetImage, Sprite? placeholder)
    {
        Sprite effectivePlaceholder = (placeholder != null && !placeholder.WasCollected)
            ? placeholder
            : GetFallbackPlaceholderSprite();
        targetImage.sprite = effectivePlaceholder;
        targetImage.type = effectivePlaceholder.border != Vector4.zero ? Image.Type.Sliced : Image.Type.Simple;
        // Keep AsyncArt transparent while loading/failed so underlying FallbackGlyph/Glyph ("观"/"功"/"立") stays visible over the dark boxFill!
        targetImage.color = new Color(1f, 1f, 1f, 0f);
        TrySetSiblingPlaceholderGlyphActive(targetImage, active: true);
    }

    private static void TrySetSiblingPlaceholderGlyphActive(Image targetImage, bool active)
    {
        try
        {
            Transform? parent = targetImage.transform?.parent;
            if (parent == null || parent.WasCollected)
            {
                return;
            }

            Transform? fallbackGlyph = parent.Find("FallbackGlyph");
            if (fallbackGlyph != null && !fallbackGlyph.WasCollected &&
                fallbackGlyph.gameObject != null &&
                fallbackGlyph.gameObject.activeSelf != active)
            {
                fallbackGlyph.gameObject.SetActive(active);
            }

            Transform? glyph = parent.Find("Glyph");
            if (glyph != null && !glyph.WasCollected &&
                glyph.gameObject != null &&
                glyph.gameObject.activeSelf != active)
            {
                glyph.gameObject.SetActive(active);
            }
        }
        catch
        {
            // Safe degradation in headless/mock Unity test environments
        }
    }

    private void ApplySpriteToTarget(Image targetImage, Sprite realSprite, string cacheKey)
    {
        targetImage.type = Image.Type.Simple;
        targetImage.sprite = realSprite;
        targetImage.color = Color.white;
        TrySetSiblingPlaceholderGlyphActive(targetImage, active: false);

        if (string.IsNullOrEmpty(cacheKey) ||
            !_lruMap.TryGetValue(cacheKey, out LinkedListNode<LruEntry>? node))
        {
            return;
        }

        LruEntry entry = node.Value;
        if (entry.Sprite == null || entry.Sprite.WasCollected ||
            realSprite == null || realSprite.WasCollected)
        {
            return;
        }

        int entrySpriteId;
        int targetId;
        try
        {
            entrySpriteId = entry.Sprite.GetInstanceID();
            if (entrySpriteId != realSprite.GetInstanceID())
            {
                return;
            }
            targetId = targetImage.GetInstanceID();
        }
        catch
        {
            return;
        }

        bool alreadyTracked = false;
        for (int i = entry.BoundImages.Count - 1; i >= 0; i--)
        {
            Image? existing = entry.BoundImages[i];
            bool alive = false;
            int existingId = 0;
            try
            {
                if (existing != null && !existing.WasCollected)
                {
                    existingId = existing.GetInstanceID();
                    Sprite? existingSprite = existing.sprite;
                    if (existingSprite != null &&
                        !existingSprite.WasCollected &&
                        existingSprite.GetInstanceID() == entrySpriteId)
                    {
                        alive = true;
                    }
                }
            }
            catch
            {
                alive = false;
            }

            if (!alive)
            {
                entry.BoundImages.RemoveAt(i);
                continue;
            }

            if (existingId == targetId)
            {
                alreadyTracked = true;
            }
        }

        if (!alreadyTracked)
        {
            entry.BoundImages.Add(targetImage);
        }
    }

    /// <summary>
    /// Must be called every frame from ModManagerModalHost.Update() on the Unity main thread.
    /// Decodes downloaded/disk-loaded PNG/JPEG byte buffers into Texture2D + Sprite within a strict
    /// frame time budget (&lt;= 3.0ms, &lt;= 2 uploads/frame, &lt;= 1 raw local large decode/frame).
    /// </summary>
    public void TickMainThreadQueue(int maxUploadsPerFrame = DefaultMaxUploadsPerFrame)
    {
        if (_pendingDeferredSweep)
        {
            _pendingDeferredSweep = false;
            EvictUnreferencedEntriesOnMainThread();
        }

        if (_decodeQueue.IsEmpty)
        {
            return;
        }

        int limit = Math.Max(1, maxUploadsPerFrame);
        int processed = 0;
        int rawLocalProcessed = 0;
        var frameTimer = Stopwatch.StartNew();

        while (processed < limit && _decodeQueue.TryDequeue(out MainThreadDecodeJob job))
        {
            processed++;
            if (job.IsLocalRawSource)
            {
                rawLocalProcessed++;
            }

            Sprite? sprite = null;

            if (job.ImageBytes != null && job.ImageBytes.Length > 0)
            {
                sprite = DecodeAndInsertLruOnMainThread(
                    job.CacheKey,
                    job.ImageBytes,
                    job.MaxDecodeDimension > 0 ? job.MaxDecodeDimension : MaxThumbnailTextureDimension,
                    job.LocalThumbsDir,
                    job.LocalDownsampledDiskPath);
            }

            if (sprite == null)
            {
                _failedKeys[job.CacheKey] = 1;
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

            // Cap at 1 raw uncached local image per frame and <= 3.0ms total frame upload budget
            if (rawLocalProcessed >= 1 || frameTimer.Elapsed.TotalMilliseconds >= FrameUploadBudgetMs)
            {
                break;
            }
        }
    }

    /// <summary>
    /// Main-thread eviction sweep for callers (e.g. ModManagerModalHost) to invoke after destroying old tab hierarchies.
    /// Reclaims unreferenced LRU entries above <see cref="MaxCachedSprites"/> while never destroying sprites still
    /// displayed by any live UGUI Image (including inactive Keep-Alive tabs). If capacity is still exceeded because
    /// UnityEngine.Object.Destroy defers finalization to end-of-frame, schedules one deferred sweep on the next frame.
    /// </summary>
    public void SweepUnreferencedEvictionsOnMainThread()
    {
        EvictUnreferencedEntriesOnMainThread();
        if (_lruList.Count > MaxCachedSprites || _orphanedEntries.Count > 0)
        {
            _pendingDeferredSweep = true;
        }
    }

    /// <summary>
    /// Invalidates all local-file ("local:*") RAM LRU entries so hot-updated cover/portrait files
    /// on disk are immediately reloaded upon Refresh without causing white squares on live Keep-Alive tabs.
    /// Any currently-bound old sprite is retired safely and destroyed as soon as its Image rebinds or is destroyed.
    /// </summary>
    public void InvalidateLocalThumbnails()
    {
        foreach (string key in _failedKeys.Keys)
        {
            if (key.StartsWith("local:", StringComparison.Ordinal))
            {
                _failedKeys.TryRemove(key, out _);
            }
        }

        LinkedListNode<LruEntry>? node = _lruList.First;
        while (node != null)
        {
            LinkedListNode<LruEntry>? next = node.Next;
            LruEntry entry = node.Value;
            if (entry.CacheKey.StartsWith("local:", StringComparison.Ordinal))
            {
                _lruList.Remove(node);
                _lruMap.Remove(entry.CacheKey);
                _ramCachedKeys.TryRemove(entry.CacheKey, out _);

                if (HasAnyLiveBoundImage(entry))
                {
                    _orphanedEntries.Add(entry);
                    _pendingDeferredSweep = true;
                }
                else
                {
                    DestroyEntryOnMainThread(entry);
                }
            }
            node = next;
        }
    }

    public void ClearFailedCache()
    {
        _failedKeys.Clear();
    }

    public void ClearAll()
    {
        _pendingDeferredSweep = false;
        _maxDecodedTextureDimension = 0;
        _failedKeys.Clear();
        _ramCachedKeys.Clear();
        _boundKeyByImageId.Clear();

        foreach (LruEntry entry in _lruList)
        {
            DestroyEntryOnMainThread(entry);
        }
        _lruList.Clear();
        _lruMap.Clear();

        foreach (LruEntry orphan in _orphanedEntries)
        {
            DestroyEntryOnMainThread(orphan);
        }
        _orphanedEntries.Clear();
    }

    // ------------------------------------------------------------------
    // Background Disk Cache & 8-Way HTTP Worker (NEVER runs on main thread)
    // ------------------------------------------------------------------

    public string? ResolveDiskCacheDirectory()
    {
        if (!string.IsNullOrWhiteSpace(DiskCacheDirectoryOverride))
        {
            return DiskCacheDirectoryOverride!.Trim();
        }

        try
        {
            string? dataDir = InGameStateStore.Instance.StandalonePaths?.EffectiveManagerDataDir;
            if (string.IsNullOrWhiteSpace(dataDir))
            {
                dataDir = InGameStateStore.Instance.Bridge?.ManagerDataDir;
            }
            if (string.IsNullOrWhiteSpace(dataDir) &&
                !string.IsNullOrWhiteSpace(InGameStateStore.Instance.Bridge?.GameDir))
            {
                dataDir = Path.Combine(
                    InGameStateStore.Instance.Bridge!.GameDir,
                    "BepInEx",
                    "cache",
                    "FanChenModManager");
            }
            if (!string.IsNullOrWhiteSpace(dataDir))
            {
                return Path.Combine(dataDir!, "thumbs");
            }
        }
        catch
        {
            // Headless test fallback
        }

        return null;
    }

    private async Task FetchOrLoadFromDiskWorkerAsync(
        string normalizedCdnUrl,
        string originalRawUrl,
        int maxDecodeDimension = MaxThumbnailTextureDimension)
    {
        byte[]? resolvedBytes = null;
        string? thumbsDir = ResolveDiskCacheDirectory();
        string? diskPath = !string.IsNullOrWhiteSpace(thumbsDir)
            ? Path.Combine(thumbsDir!, ComputeDiskCacheFileName(normalizedCdnUrl))
            : null;

        // 1. Off-thread persistent disk cache check (zero network & zero semaphore wait!)
        if (!string.IsNullOrEmpty(diskPath))
        {
            resolvedBytes = await TryReadDiskCacheFileAsync(diskPath!).ConfigureAwait(false);
            if (resolvedBytes != null && resolvedBytes.Length > 0)
            {
                _decodeQueue.Enqueue(new MainThreadDecodeJob
                {
                    CacheKey = normalizedCdnUrl,
                    ImageBytes = resolvedBytes,
                    MaxDecodeDimension = maxDecodeDimension,
                });
                return;
            }
        }

        // 2. Network download (8-way concurrent semaphore; images.steamusercontent.com is NEVER tripped by SSR breaker)
        await _downloadConcurrency.WaitAsync().ConfigureAwait(false);
        try
        {
            // Fast path A: Desktop Manager (:18760) in-memory thumbnail proxy (1.5s cap)
            if (InGameStateStore.Instance.IsDesktopPanelOnline)
            {
                string panelBase = (InGameStateStore.Instance.Bridge.WebPanelUrl ?? "http://127.0.0.1:18760").TrimEnd('/');
                if (Uri.TryCreate(panelBase, UriKind.Absolute, out Uri? panelUri) &&
                    (panelUri.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                     panelUri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)))
                {
                    string proxyUrl = $"{panelBase}/api/workshop/thumb?url={Uri.EscapeDataString(normalizedCdnUrl)}";
                    resolvedBytes = await TryFetchBytesWithTimeoutAsync(proxyUrl, 1500).ConfigureAwait(false);
                }
            }

            // Fast path B: Direct Steam CDN download (?imw=180&imh=180&ima=fit)
            if (resolvedBytes == null || resolvedBytes.Length == 0)
            {
                resolvedBytes = await TryFetchBytesWithTimeoutAsync(normalizedCdnUrl, 7000).ConfigureAwait(false);
            }

            // 3. Atomic disk write + throttled async 50 MB -> 40 MB LRU prune
            if (resolvedBytes != null && resolvedBytes.Length > 0 && !string.IsNullOrEmpty(thumbsDir) && !string.IsNullOrEmpty(diskPath))
            {
                await TryAtomicWriteDiskCacheFileAsync(thumbsDir!, diskPath!, resolvedBytes).ConfigureAwait(false);
                ScheduleThrottledDiskPrune(thumbsDir!);
            }
        }
        catch
        {
            resolvedBytes = null;
        }
        finally
        {
            _downloadConcurrency.Release();
            _decodeQueue.Enqueue(new MainThreadDecodeJob
            {
                CacheKey = normalizedCdnUrl,
                ImageBytes = resolvedBytes,
                MaxDecodeDimension = maxDecodeDimension,
            });
        }
    }

    public static async Task<byte[]?> TryReadDiskCacheFileAsync(string diskPath)
    {
        try
        {
            if (!File.Exists(diskPath))
            {
                return null;
            }

            var fi = new FileInfo(diskPath);
            if (fi.Length <= 0 || fi.Length > MaxDownloadBytes)
            {
                return null;
            }

            byte[] data = await File.ReadAllBytesAsync(diskPath).ConfigureAwait(false);
            if (data.Length == 0 || data.Length > MaxDownloadBytes)
            {
                return null;
            }

            try
            {
                // Touch mtime for LRU recency (best effort; ignore sharing violations)
                File.SetLastWriteTimeUtc(diskPath, DateTime.UtcNow);
            }
            catch
            {
                // Ignore mtime touch race
            }

            return data;
        }
        catch
        {
            return null;
        }
    }

    public static async Task<bool> TryAtomicWriteDiskCacheFileAsync(string thumbsDir, string diskPath, byte[] bytes)
    {
        if (string.IsNullOrWhiteSpace(thumbsDir) || string.IsNullOrWhiteSpace(diskPath) || bytes == null || bytes.Length == 0)
        {
            return false;
        }

        string tmpPath = $"{diskPath}.tmp.{Guid.NewGuid():N}";
        try
        {
            Directory.CreateDirectory(thumbsDir);
            await File.WriteAllBytesAsync(tmpPath, bytes).ConfigureAwait(false);
            File.Move(tmpPath, diskPath, overwrite: true);
            return true;
        }
        catch
        {
            try
            {
                if (File.Exists(tmpPath))
                {
                    File.Delete(tmpPath);
                }
            }
            catch
            {
                // Ignore temp cleanup race
            }
            return false;
        }
    }

    private void ScheduleThrottledDiskPrune(string thumbsDir)
    {
        int writes = Interlocked.Increment(ref _diskWriteCounter);
        long nowTicks = DateTimeOffset.UtcNow.UtcTicks;
        long lastTicks = Interlocked.Read(ref _lastPruneUtcTicks);
        bool timeElapsed = (nowTicks - lastTicks) >= TimeSpan.FromSeconds(30).Ticks;

        if ((writes % PruneEveryNWrites) != 0 && !timeElapsed)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _pruneInFlight, 1, 0) != 0)
        {
            return;
        }

        Task.Run(() =>
        {
            try
            {
                PruneDiskCacheDirectory(thumbsDir, MaxDiskCacheBytes, TrimTargetDiskCacheBytes);
                Interlocked.Exchange(ref _lastPruneUtcTicks, DateTimeOffset.UtcNow.UtcTicks);
            }
            catch
            {
                // Non-fatal prune failure
            }
            finally
            {
                Interlocked.Exchange(ref _pruneInFlight, 0);
            }
        });
    }

    /// <summary>
    /// Background-safe LRU eviction over <paramref name="thumbsDir"/>:
    /// cleans stale temp files, and when total *.img size exceeds <paramref name="maxBytes"/> (50 MB),
    /// deletes oldest files by LastWriteTimeUtc until total size drops to &lt;= <paramref name="targetBytes"/> (40 MB).
    /// Returns remaining total bytes.
    /// </summary>
    public static long PruneDiskCacheDirectory(
        string thumbsDir,
        long maxBytes = MaxDiskCacheBytes,
        long targetBytes = TrimTargetDiskCacheBytes)
    {
        if (string.IsNullOrWhiteSpace(thumbsDir) || !Directory.Exists(thumbsDir))
        {
            return 0L;
        }

        DateTime staleTmpCutoff = DateTime.UtcNow.AddMinutes(-5);
        var entries = new List<(string FullPath, long Length, DateTime LastWriteUtc)>();
        long totalBytes = 0L;

        try
        {
            foreach (string file in Directory.EnumerateFiles(thumbsDir, "*", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    var fi = new FileInfo(file);
                    if (fi.Name.Contains(".tmp.", StringComparison.OrdinalIgnoreCase))
                    {
                        if (fi.LastWriteTimeUtc < staleTmpCutoff)
                        {
                            fi.Delete();
                        }
                        continue;
                    }

                    if (!fi.Name.EndsWith(".img", StringComparison.OrdinalIgnoreCase) &&
                        !(fi.Name.StartsWith("local_", StringComparison.OrdinalIgnoreCase) &&
                          fi.Name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    entries.Add((fi.FullName, fi.Length, fi.LastWriteTimeUtc));
                    totalBytes += fi.Length;
                }
                catch
                {
                    // Skip locked/disappeared file
                }
            }
        }
        catch
        {
            return totalBytes;
        }

        long safeMax = Math.Max(1024L, maxBytes);
        long safeTarget = Math.Clamp(targetBytes, 0L, safeMax);

        if (totalBytes <= safeMax)
        {
            return totalBytes;
        }

        entries.Sort((a, b) => a.LastWriteUtc.CompareTo(b.LastWriteUtc));
        foreach (var item in entries)
        {
            if (totalBytes <= safeTarget)
            {
                break;
            }
            try
            {
                File.Delete(item.FullPath);
                totalBytes -= item.Length;
            }
            catch
            {
                // Skip locked file
            }
        }

        return Math.Max(0L, totalBytes);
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
            _ramCachedKeys.TryRemove(cacheKey, out _);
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

    private Sprite? DecodeAndInsertLruOnMainThread(
        string cacheKey,
        byte[] rawBytes,
        int maxDecodeDimension = MaxThumbnailTextureDimension,
        string? localThumbsDir = null,
        string? localDownsampledDiskPath = null)
    {
        if (TryTouchLruOnMainThread(cacheKey, out Sprite? existing) && existing != null)
        {
            return existing;
        }

        int effectiveMaxDim = Math.Clamp(
            maxDecodeDimension <= 0 ? MaxThumbnailTextureDimension : maxDecodeDimension,
            MinDynamicDecodeDimension,
            MaxDynamicDecodeDimension);

        Texture2D? srcTex = null;
        Texture2D? finalTex = null;
        try
        {
            var il2cppBytes = new Il2CppStructArray<byte>(rawBytes);
            srcTex = new Texture2D(2, 2, TextureFormat.RGBA32, mipChain: false);
            srcTex.hideFlags = HideFlags.HideAndDontSave;
            srcTex.wrapMode = TextureWrapMode.Clamp;
            srcTex.filterMode = FilterMode.Bilinear;

            if (!ImageConversion.LoadImage(srcTex, il2cppBytes, markNonReadable: true) ||
                srcTex.width <= 0 ||
                srcTex.height <= 0)
            {
                UnityEngine.Object.Destroy(srcTex);
                return null;
            }

            int maxDim = Math.Max(srcTex.width, srcTex.height);
            if (maxDim > effectiveMaxDim)
            {
                finalTex = TryDownsampleTextureOnGpu(
                    srcTex,
                    effectiveMaxDim,
                    encodeJpegForDisk: !string.IsNullOrEmpty(localDownsampledDiskPath),
                    out byte[]? encodedJpg);

                if (finalTex != null)
                {
                    UnityEngine.Object.Destroy(srcTex);
                    srcTex = null;

                    if (encodedJpg != null &&
                        encodedJpg.Length > 0 &&
                        !string.IsNullOrEmpty(localThumbsDir) &&
                        !string.IsNullOrEmpty(localDownsampledDiskPath))
                    {
                        string tDir = localThumbsDir!;
                        string dPath = localDownsampledDiskPath!;
                        byte[] jpgBytes = encodedJpg;
                        Task.Run(async () =>
                        {
                            if (await TryAtomicWriteDiskCacheFileAsync(tDir, dPath, jpgBytes).ConfigureAwait(false))
                            {
                                ScheduleThrottledDiskPrune(tDir);
                            }
                        });
                    }
                }
                else
                {
                    finalTex = srcTex;
                    srcTex = null;
                }
            }
            else
            {
                finalTex = srcTex;
                srcTex = null;
            }

            int admittedMaxDim = Math.Max(finalTex.width, finalTex.height);
            if (admittedMaxDim > _maxDecodedTextureDimension)
            {
                _maxDecodedTextureDimension = admittedMaxDim;
            }

            Sprite spr = Sprite.Create(
                finalTex,
                new Rect(0f, 0f, finalTex.width, finalTex.height),
                new Vector2(0.5f, 0.5f),
                100f);
            spr.hideFlags = HideFlags.HideAndDontSave;

            var entry = new LruEntry
            {
                CacheKey = cacheKey,
                Texture = finalTex,
                Sprite = spr,
            };

            LinkedListNode<LruEntry> node = _lruList.AddFirst(entry);
            _lruMap[cacheKey] = node;
            _ramCachedKeys[cacheKey] = 1;

            EvictUnreferencedEntriesOnMainThread(protectedNode: node);

            return spr;
        }
        catch
        {
            if (srcTex != null && !srcTex.WasCollected)
            {
                UnityEngine.Object.Destroy(srcTex);
            }
            if (finalTex != null && !finalTex.WasCollected)
            {
                UnityEngine.Object.Destroy(finalTex);
            }
            return null;
        }
    }

    private static Texture2D? TryDownsampleTextureOnGpu(
        Texture2D srcTex,
        int maxDimension,
        bool encodeJpegForDisk,
        out byte[]? encodedJpgBytes)
    {
        encodedJpgBytes = null;
        int srcW = srcTex.width;
        int srcH = srcTex.height;
        int maxSide = Math.Max(srcW, srcH);
        if (maxSide <= maxDimension || maxSide <= 0)
        {
            return null;
        }

        double scale = (double)maxDimension / maxSide;
        int newW = Math.Clamp((int)Math.Round(srcW * scale), 1, maxDimension);
        int newH = Math.Clamp((int)Math.Round(srcH * scale), 1, maxDimension);

        RenderTexture? rt = null;
        RenderTexture? prevActive = null;
        Texture2D? dstTex = null;
        try
        {
            // CRITICAL: Capture RenderTexture.active BEFORE Graphics.Blit(srcTex, rt), because
            // Graphics.Blit mutates RenderTexture.active to rt internally!
            prevActive = RenderTexture.active;
            rt = RenderTexture.GetTemporary(newW, newH, 0, RenderTextureFormat.ARGB32);
            rt.filterMode = FilterMode.Bilinear;
            Graphics.Blit(srcTex, rt);

            RenderTexture.active = rt;

            dstTex = new Texture2D(newW, newH, TextureFormat.RGBA32, mipChain: false);
            dstTex.hideFlags = HideFlags.HideAndDontSave;
            dstTex.wrapMode = TextureWrapMode.Clamp;
            dstTex.filterMode = FilterMode.Bilinear;
            dstTex.ReadPixels(new Rect(0f, 0f, newW, newH), 0, 0, recalculateMipMaps: false);

            if (encodeJpegForDisk)
            {
                try
                {
                    Il2CppStructArray<byte>? jpgIl2cpp = ImageConversion.EncodeToJPG(dstTex, DownsampledJpegQuality);
                    if (jpgIl2cpp != null && jpgIl2cpp.Length > 0)
                    {
                        byte[] managed = new byte[jpgIl2cpp.Length];
                        for (int i = 0; i < managed.Length; i++)
                        {
                            managed[i] = jpgIl2cpp[i];
                        }
                        encodedJpgBytes = managed;
                    }
                }
                catch
                {
                    encodedJpgBytes = null;
                }
            }

            dstTex.Apply(updateMipmaps: false, makeNoLongerReadable: true);
            return dstTex;
        }
        catch
        {
            if (dstTex != null && !dstTex.WasCollected)
            {
                UnityEngine.Object.Destroy(dstTex);
            }
            encodedJpgBytes = null;
            return null;
        }
        finally
        {
            try
            {
                RenderTexture.active = ReferenceEquals(prevActive, rt) ? null : prevActive;
            }
            catch
            {
                // Ignore RenderTexture restore error
            }

            if (rt != null)
            {
                try
                {
                    RenderTexture.ReleaseTemporary(rt);
                }
                catch
                {
                    // Ignore release error
                }
            }
        }
    }

    private static bool HasAnyLiveBoundImage(LruEntry entry)
    {
        if (entry.BoundImages.Count == 0)
        {
            return false;
        }

        if (entry.Sprite == null || entry.Sprite.WasCollected)
        {
            entry.BoundImages.Clear();
            return false;
        }

        int entrySpriteId;
        try
        {
            entrySpriteId = entry.Sprite.GetInstanceID();
        }
        catch
        {
            entry.BoundImages.Clear();
            return false;
        }

        for (int i = entry.BoundImages.Count - 1; i >= 0; i--)
        {
            Image? img = entry.BoundImages[i];
            bool alive = false;
            try
            {
                if (img != null && !img.WasCollected)
                {
                    Sprite? boundSprite = img.sprite;
                    if (boundSprite != null &&
                        !boundSprite.WasCollected &&
                        boundSprite.GetInstanceID() == entrySpriteId)
                    {
                        alive = true;
                    }
                }
            }
            catch
            {
                alive = false;
            }

            if (!alive)
            {
                entry.BoundImages.RemoveAt(i);
            }
        }

        return entry.BoundImages.Count > 0;
    }

    private void EvictUnreferencedEntriesOnMainThread(LinkedListNode<LruEntry>? protectedNode = null)
    {
        for (int i = _orphanedEntries.Count - 1; i >= 0; i--)
        {
            LruEntry orphan = _orphanedEntries[i];
            if (!HasAnyLiveBoundImage(orphan))
            {
                _orphanedEntries.RemoveAt(i);
                DestroyEntryOnMainThread(orphan);
            }
        }

        LinkedListNode<LruEntry>? node = _lruList.Last;
        while (node != null && _lruList.Count > MaxCachedSprites)
        {
            LinkedListNode<LruEntry>? prev = node.Previous;
            if (node == protectedNode)
            {
                node = prev;
                continue;
            }

            LruEntry victim = node.Value;
            if (HasAnyLiveBoundImage(victim))
            {
                node = prev;
                continue;
            }

            _lruList.Remove(node);
            _lruMap.Remove(victim.CacheKey);
            _ramCachedKeys.TryRemove(victim.CacheKey, out _);
            DestroyEntryOnMainThread(victim);

            node = prev;
        }
    }

    private static void DestroyEntryOnMainThread(LruEntry entry)
    {
        entry.BoundImages.Clear();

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
