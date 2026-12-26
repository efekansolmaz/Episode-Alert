using System.Buffers;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Caching.Memory;

namespace EpisodeAlert.Infrastructure.Providers;

/// <summary>Client-side token bucket throttling so we stay below each provider's published rate limit.</summary>
public sealed class RateLimitingHandler(RateLimiter limiter) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var lease = await limiter.AcquireAsync(1, cancellationToken);
        if (!lease.IsAcquired)
        {
            return new HttpResponseMessage(HttpStatusCode.TooManyRequests) { RequestMessage = request };
        }
        return await base.SendAsync(request, cancellationToken);
    }
}

/// <summary>
/// Owns and disposes shared <see cref="RateLimiter"/> instances for external provider HttpClients
/// so that handler rotation by <see cref="IHttpClientFactory"/> does not leak timer-backed limiters.
/// </summary>
public sealed class ProviderRateLimiterRegistry : IDisposable, IAsyncDisposable
{
    private readonly Dictionary<string, RateLimiter> _limiters = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public bool IsDisposed => _disposed;

    public RateLimiter GetOrCreate(string name, int permitLimit, TimeSpan replenishmentPeriod, int tokensPerPeriod, int queueLimit = 64)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var boundedQueueLimit = Math.Max(1, queueLimit);
        lock (_limiters)
        {
            if (_limiters.TryGetValue(name, out var existing))
            {
                return existing;
            }
            var created = new TokenBucketRateLimiter(new TokenBucketRateLimiterOptions
            {
                TokenLimit = permitLimit,
                TokensPerPeriod = tokensPerPeriod,
                ReplenishmentPeriod = replenishmentPeriod,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = boundedQueueLimit,
                AutoReplenishment = true,
            });
            _limiters[name] = created;
            return created;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        lock (_limiters)
        {
            foreach (var limiter in _limiters.Values)
            {
                limiter.Dispose();
            }
            _limiters.Clear();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        List<RateLimiter> values;
        lock (_limiters)
        {
            values = [.. _limiters.Values];
            _limiters.Clear();
        }
        foreach (var limiter in values)
        {
            await limiter.DisposeAsync();
        }
    }
}

public sealed class ProviderOptions
{
    public const string Section = "Providers";
    /// <summary>"Live" (default) or "Fixtures" (deterministic test data; refused in Production).</summary>
    public string Mode { get; set; } = "Live";
    public bool UseFixtures => string.Equals(Mode, "Fixtures", StringComparison.OrdinalIgnoreCase);
}

public sealed class TmdbOptions
{
    public const string Section = "TMDB";
    public string? ApiReadAccessToken { get; set; }
    public string? ApiKey { get; set; }
    public string Language { get; set; } = "en-US";
    public bool IsConfigured => !string.IsNullOrWhiteSpace(ApiReadAccessToken) || !string.IsNullOrWhiteSpace(ApiKey);
}

internal static partial class Text
{
    [GeneratedRegex("<[^>]+>")]
    private static partial Regex Tags();

    public static string? StripHtml(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;
        var text = WebUtility.HtmlDecode(Tags().Replace(html.Replace("<br>", "\n").Replace("<br />", "\n"), "")).Trim();
        return text.Length == 0 ? null : text;
    }

    public static DateOnly? ParseDate(string? value) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", out var d) ? d : null;
}

internal static class ProviderHttpHelper
{
    public const long DefaultMaxResponseBytes = 8L * 1024 * 1024;
    public const long HardMaxResponseBytes = 32L * 1024 * 1024;
    private static readonly TimeSpan BodyReadTimeout = TimeSpan.FromSeconds(25);
    private static readonly JsonSerializerOptions WebJsonOptions = new(JsonSerializerDefaults.Web);

    public static long ResolveMaxResponseBytes(HttpClient http) =>
        http.MaxResponseContentBufferSize is > 0 and <= HardMaxResponseBytes
            ? http.MaxResponseContentBufferSize
            : DefaultMaxResponseBytes;

    public static async Task<(T? Value, long BytesRead)> ReadJsonBoundedAsync<T>(
        HttpResponseMessage response,
        long maxBytes,
        CancellationToken ct)
    {
        var limit = maxBytes > 0 ? maxBytes : DefaultMaxResponseBytes;
        if (response.Content.Headers.ContentLength is { } contentLength && contentLength > limit)
        {
            throw new HttpRequestException(
                $"Provider response Content-Length ({contentLength}) exceeded maximum allowed size of {limit} bytes.");
        }

        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        readCts.CancelAfter(BodyReadTimeout);

        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(readCts.Token);
            using var buffer = new MemoryStream();
            var chunk = ArrayPool<byte>.Shared.Rent(16 * 1024);
            long totalBytes = 0;
            try
            {
                while (true)
                {
                    var read = await stream.ReadAsync(chunk.AsMemory(0, chunk.Length), readCts.Token);
                    if (read == 0) break;

                    totalBytes += read;
                    if (totalBytes > limit)
                    {
                        throw new HttpRequestException(
                            $"Provider response exceeded maximum allowed size of {limit} bytes.");
                    }

                    buffer.Write(chunk, 0, read);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(chunk);
            }

            if (totalBytes == 0)
            {
                throw new JsonException("Provider returned an empty response body.");
            }

            buffer.Position = 0;
            var value = await JsonSerializer.DeserializeAsync<T>(buffer, WebJsonOptions, readCts.Token);
            return (value, totalBytes);
        }
        catch (IOException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
    }

    public static MemoryCacheEntryOptions CreateCacheEntryOptions(TimeSpan ttl, long bytesRead)
    {
        var weight = Math.Clamp((bytesRead + 4095) / 4096, 1L, 512L);
        return new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = ttl,
            Size = weight,
        };
    }

    public static MemoryCacheEntryOptions CreateMinimalCacheEntryOptions(TimeSpan ttl) =>
        new()
        {
            AbsoluteExpirationRelativeToNow = ttl,
            Size = 1L,
        };
}
