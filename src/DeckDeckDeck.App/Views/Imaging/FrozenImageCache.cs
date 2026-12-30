// 역할: 화면에 자주 표시되는 이미지들을 메모리에 고정(Freeze)하고 최근 사용 기준(LRU)으로 관리하여 끊김 없이 빠르게 공유하도록 돕는 캐시입니다.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DeckDeckDeck.App.Infrastructure.Storage;

namespace DeckDeckDeck.App.Views.Imaging;

/// <summary>
/// Shared decode cache for frozen <see cref="ImageSource"/> values.
/// After freeze, sources may be used from any thread.
/// </summary>
public static class FrozenImageCache
{
    private const int MaxCachedImages = 128;
    private static readonly ConcurrentDictionary<CacheKey, CacheEntry> Cache = new();
    private static readonly ConcurrentDictionary<string, PathProbe> PathProbeCache =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan PathProbeCacheDuration = TimeSpan.FromSeconds(2);
    private static long _accessSequence;
    private static int _trimInProgress;

    public static ImageSource? GetOrLoad(string? path, int decodePixelWidth)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        if (MediaIconResources.TryGetImage(path, out var resourceImage))
        {
            return resourceImage;
        }

        if (AudioPresetIconResolver.TryGetImage(path, out var audioImage))
        {
            return audioImage;
        }

        if (!TryCreateCacheKey(path, decodePixelWidth, out var key))
        {
            return null;
        }

        return GetOrLoadImage(key);
    }

    public static void PrewarmFiles(IEnumerable<string?> paths, int decodePixelWidth)
    {
        if (paths is null) return;

        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path)
                || !TryCreateCacheKey(path, decodePixelWidth, out var key)
                || Cache.ContainsKey(key))
            {
                continue;
            }

            _ = GetOrLoadImage(key);
        }
    }

    public static int ParseDecodePixelWidth(object? parameter)
    {
        return parameter switch
        {
            int value => Math.Max(0, value),
            string value when int.TryParse(value, CultureInfo.InvariantCulture, out var parsed)
                => Math.Max(0, parsed),
            _ => 0
        };
    }

    private static bool TryCreateCacheKey(string path, int decodePixelWidth, out CacheKey key)
    {
        key = default;

        try
        {
            var fullPath = Path.GetFullPath(path);
            var probe = GetPathProbe(fullPath);
            if (!probe.Exists)
            {
                return false;
            }

            key = new CacheKey(
                fullPath,
                decodePixelWidth,
                probe.LastWriteTicks);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static PathProbe GetPathProbe(string fullPath)
    {
        var now = Stopwatch.GetTimestamp();
        if (PathProbeCache.TryGetValue(fullPath, out var cachedProbe)
            && IsFresh(cachedProbe.ObservedAtTimestamp, now))
        {
            return cachedProbe;
        }

        var refreshedProbe = ProbePath(fullPath, now);
        PathProbeCache[fullPath] = refreshedProbe;
        return refreshedProbe;
    }

    private static PathProbe ProbePath(string fullPath, long observedAtTimestamp)
    {
        try
        {
            if (!File.Exists(fullPath))
            {
                return new PathProbe(false, 0, observedAtTimestamp);
            }

            return new PathProbe(
                true,
                File.GetLastWriteTimeUtc(fullPath).Ticks,
                observedAtTimestamp);
        }
        catch
        {
            // Network paths / locked files / permission errors: treat as missing.
            return new PathProbe(false, 0, observedAtTimestamp);
        }
    }

    private static bool IsFresh(long observedAtTimestamp, long now)
    {
        return Stopwatch.GetElapsedTime(observedAtTimestamp, now) <= PathProbeCacheDuration;
    }

    private static ImageSource? LoadImage(CacheKey key)
    {
        try
        {
            if (!File.Exists(key.Path))
            {
                return null;
            }

            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            image.UriSource = new Uri(key.Path, UriKind.Absolute);
            if (key.DecodePixelWidth > 0)
            {
                image.DecodePixelWidth = key.DecodePixelWidth;
            }

            image.EndInit();
            if (image.CanFreeze)
            {
                image.Freeze();
            }

            return image;
        }
        catch
        {
            return null;
        }
    }

    private static ImageSource? GetOrLoadImage(CacheKey key)
    {
        var entry = Cache.GetOrAdd(
            key,
            static cacheKey => new CacheEntry(
                new Lazy<ImageSource?>(
                    () => LoadImage(cacheKey),
                    LazyThreadSafetyMode.ExecutionAndPublication),
                Interlocked.Increment(ref _accessSequence)));

        entry.Touch(Interlocked.Increment(ref _accessSequence));
        TrimIfNeeded();

        ImageSource? image;
        try
        {
            image = entry.ImageLoader.Value;
        }
        catch
        {
            Cache.TryRemove(key, out _);
            return null;
        }

        // Failed decode: drop so a later attempt can retry after file appears/repairs.
        if (image is null)
        {
            Cache.TryRemove(key, out _);
        }

        return image;
    }

    private static void TrimIfNeeded()
    {
        if (Cache.Count <= MaxCachedImages && PathProbeCache.Count <= MaxCachedImages * 4)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _trimInProgress, 1, 0) != 0)
        {
            return;
        }

        try
        {
            // LRU 퇴거: 가장 오래 접근되지 않은 항목부터 제거해 자주 쓰는 홈/메인 슬롯 아이콘을 유지한다.
            var excess = Cache.Count - MaxCachedImages;
            if (excess > 0)
            {
                var victims = Cache
                    .OrderBy(static pair => pair.Value.LastAccessOrder)
                    .Take(excess)
                    .Select(static pair => pair.Key)
                    .ToList();

                foreach (var victim in victims)
                {
                    Cache.TryRemove(victim, out _);
                }
            }

            // PathProbeCache는 전체 삭제 대신 만료된 항목만 우선 정리해 일시적 I/O 스파이크를 방지한다.
            if (PathProbeCache.Count > MaxCachedImages * 4)
            {
                var now = Stopwatch.GetTimestamp();
                foreach (var pair in PathProbeCache)
                {
                    if (!IsFresh(pair.Value.ObservedAtTimestamp, now))
                    {
                        PathProbeCache.TryRemove(pair.Key, out _);
                    }
                }

                if (PathProbeCache.Count > MaxCachedImages * 4)
                {
                    var oldestProbes = PathProbeCache
                        .OrderBy(static pair => pair.Value.ObservedAtTimestamp)
                        .Take(PathProbeCache.Count - MaxCachedImages * 2)
                        .Select(static pair => pair.Key)
                        .ToList();

                    foreach (var probeKey in oldestProbes)
                    {
                        PathProbeCache.TryRemove(probeKey, out _);
                    }
                }
            }
        }
        finally
        {
            Volatile.Write(ref _trimInProgress, 0);
        }
    }

    private sealed class CacheEntry(Lazy<ImageSource?> imageLoader, long initialAccessOrder)
    {
        private long _lastAccessOrder = initialAccessOrder;

        public Lazy<ImageSource?> ImageLoader { get; } = imageLoader;

        public long LastAccessOrder => Volatile.Read(ref _lastAccessOrder);

        public void Touch(long accessOrder) => Volatile.Write(ref _lastAccessOrder, accessOrder);
    }

    private readonly record struct CacheKey(string Path, int DecodePixelWidth, long LastWriteTicks);

    private readonly record struct PathProbe(bool Exists, long LastWriteTicks, long ObservedAtTimestamp);
}
