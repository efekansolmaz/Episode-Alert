using System.Globalization;
using System.IO.Pipelines;
using System.Text.Json;
using EpisodeAlert.API.Common;
using EpisodeAlert.Domain.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.ModelBinding.Metadata;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace EpisodeAlert.IntegrationTests;

public sealed class ApiHttpSemanticsUnitTests
{
    private readonly SnakeCaseEnumModelBinderProvider _binderProvider = new();

    [Theory]
    [InlineData(typeof(ReleaseStatus), "aired_confirmed", ReleaseStatus.AiredConfirmed)]
    [InlineData(typeof(ReleaseStatus), "scheduled", ReleaseStatus.Scheduled)]
    [InlineData(typeof(ReleaseStatus), "AiredConfirmed", ReleaseStatus.AiredConfirmed)]
    [InlineData(typeof(TrackingStatus?), "plan_to_watch", TrackingStatus.PlanToWatch)]
    [InlineData(typeof(TrackingStatus?), "PlanToWatch", TrackingStatus.PlanToWatch)]
    [InlineData(typeof(ShowType), "tv", ShowType.Tv)]
    [InlineData(typeof(ShowType), "anime", ShowType.Anime)]
    [InlineData(typeof(NotificationType?), "upcoming_reminder", NotificationType.UpcomingReminder)]
    [InlineData(typeof(NotificationType?), "release_changed", NotificationType.ReleaseChanged)]
    public async Task SnakeCaseEnumModelBinder_AcceptsValidSnakeCase_AndExactCompatibilityNames(
        Type modelType,
        string rawValue,
        object expected)
    {
        var (ctx, result) = await BindAsync(modelType, "value", new ValueProviderResult(rawValue, CultureInfo.InvariantCulture));

        result.IsModelSet.Should().BeTrue();
        result.Model.Should().Be(expected);
        ctx.ModelState.ErrorCount.Should().Be(0);
    }

    [Theory]
    [InlineData(typeof(ShowType), "0")]
    [InlineData(typeof(ShowType), "1")]
    [InlineData(typeof(ShowType), "999")]
    [InlineData(typeof(ShowType), "-1")]
    [InlineData(typeof(TrackingStatus?), "0")]
    [InlineData(typeof(NotificationType?), "42")]
    [InlineData(typeof(ReleaseStatus?), "aired___confirmed")]
    [InlineData(typeof(ReleaseStatus?), "aired__confirmed")]
    [InlineData(typeof(ShowType), "_tv")]
    [InlineData(typeof(ShowType), "tv_")]
    [InlineData(typeof(ReleaseStatus), "not_a_real_status")]
    public async Task SnakeCaseEnumModelBinder_RejectsNumericUndefinedAndMalformedUnderscoreValues(
        Type modelType,
        string rawValue)
    {
        var (ctx, result) = await BindAsync(modelType, "value", new ValueProviderResult(rawValue, CultureInfo.InvariantCulture));

        result.IsModelSet.Should().BeFalse();
        ctx.ModelState.IsValid.Should().BeFalse();
        ctx.ModelState.Should().ContainKey("value");
    }

    [Theory]
    [InlineData(typeof(ShowType?))]
    [InlineData(typeof(ShowType))]
    [InlineData(typeof(TrackingStatus?))]
    public async Task SnakeCaseEnumModelBinder_HandlesOmittedAndWhitespaceOptionalValues(Type modelType)
    {
        var (noneCtx, noneResult) = await BindAsync(modelType, "value", ValueProviderResult.None);
        noneResult.IsModelSet.Should().BeFalse();
        noneCtx.ModelState.ErrorCount.Should().Be(0);

        var (emptyCtx, emptyResult) = await BindAsync(modelType, "value", new ValueProviderResult("   ", CultureInfo.InvariantCulture));
        emptyResult.IsModelSet.Should().BeFalse();
        emptyCtx.ModelState.ErrorCount.Should().Be(0);
    }

    [Fact]
    public async Task ApiExceptionHandler_ClientAbortedOperationCanceled_Sets499_LogsDebug_AndWritesNoBody()
    {
        var logger = new CapturingLogger<ApiExceptionHandler>();
        var handler = new ApiExceptionHandler(logger);

        using var abortCts = new CancellationTokenSource();
        await abortCts.CancelAsync();

        var http = new DefaultHttpContext { RequestAborted = abortCts.Token };
        http.Request.Method = HttpMethods.Get;
        http.Request.Path = "/api/users/me/up-next";
        var body = new MemoryStream();
        http.Response.Body = body;

        var handled = await handler.TryHandleAsync(http, new OperationCanceledException(abortCts.Token), abortCts.Token);

        handled.Should().BeTrue();
        http.Response.StatusCode.Should().Be(ApiExceptionHandler.ClientClosedRequestStatusCode);
        body.Length.Should().Be(0, "no JSON response body should be written for client-aborted requests");
        logger.Entries.Should().NotContain(e => e.Level >= LogLevel.Error);
        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Debug);
    }

    [Fact]
    public async Task ApiExceptionHandler_NonClientAbortedOperationCanceled_Retains500_LogsError_AndWritesProblemDetails()
    {
        var logger = new CapturingLogger<ApiExceptionHandler>();
        var handler = new ApiExceptionHandler(logger);

        var http = new DefaultHttpContext { RequestAborted = CancellationToken.None };
        http.Request.Method = HttpMethods.Get;
        http.Request.Path = "/api/shows/search";
        var body = new MemoryStream();
        http.Response.Body = body;

        var handled = await handler.TryHandleAsync(http, new TaskCanceledException("Server timeout"), CancellationToken.None);

        handled.Should().BeTrue();
        http.Response.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
        http.Response.Headers.CacheControl.ToString().Should().Be("no-store");
        http.Response.Headers.Pragma.ToString().Should().Be("no-cache");
        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error);

        body.Position = 0;
        var json = await JsonSerializer.DeserializeAsync<JsonElement>(body);
        json.GetProperty("status").GetInt32().Should().Be(500);
        json.GetProperty("code").GetString().Should().Be("internal_error");
    }

    [Fact]
    public async Task ApiExceptionHandler_WhenResponseHasStarted_DoesNotMutateHeadersStatusOrWriteBody()
    {
        var logger = new CapturingLogger<ApiExceptionHandler>();
        var handler = new ApiExceptionHandler(logger);

        var features = new FeatureCollection();
        features.Set<IHttpRequestFeature>(new HttpRequestFeature { Method = HttpMethods.Get, Path = "/api/users/me" });
        features.Set<IHttpRequestLifetimeFeature>(new HttpRequestLifetimeFeature());
        var startedResponse = new StartedResponseFeature();
        features.Set<IHttpResponseFeature>(startedResponse);
        features.Set<IHttpResponseBodyFeature>(new StreamResponseBodyFeature(new ThrowingWriteStream()));

        var http = new DefaultHttpContext(features);

        // 1. Server exception after response started
        var handledServerErr = await handler.TryHandleAsync(http, new InvalidOperationException("Late failure"), CancellationToken.None);
        handledServerErr.Should().BeTrue();
        startedResponse.StatusCode.Should().Be(StatusCodes.Status200OK);
        startedResponse.Headers.Should().BeEmpty();
        logger.Entries.Should().Contain(e => e.Level == LogLevel.Error);
        logger.Entries.Should().Contain(e => e.Level == LogLevel.Warning);

        // 2. Client abort after response started
        using var abortCts = new CancellationTokenSource();
        await abortCts.CancelAsync();
        features.Set<IHttpRequestLifetimeFeature>(new HttpRequestLifetimeFeature { RequestAborted = abortCts.Token });
        var httpAborted = new DefaultHttpContext(features);
        var handledAbort = await handler.TryHandleAsync(httpAborted, new OperationCanceledException(abortCts.Token), abortCts.Token);
        handledAbort.Should().BeTrue();
        startedResponse.StatusCode.Should().Be(StatusCodes.Status200OK);
    }

    [Fact]
    public async Task ApiExceptionHandler_ClientDisconnectDuringProblemWrite_DoesNotThrow()
    {
        var logger = new CapturingLogger<ApiExceptionHandler>();
        var handler = new ApiExceptionHandler(logger);

        using var abortCts = new CancellationTokenSource();
        var http = new DefaultHttpContext { RequestAborted = abortCts.Token };
        http.Request.Method = HttpMethods.Get;
        http.Request.Path = "/api/shows/bad";
        http.Features.Set<IHttpResponseBodyFeature>(new AbortOnWriteBodyFeature(abortCts));

        var handled = await handler.TryHandleAsync(http, new InvalidOperationException("Boom"), CancellationToken.None);

        handled.Should().BeTrue();
        abortCts.IsCancellationRequested.Should().BeTrue("PipeWriter should have triggered client abort during write");
        http.RequestAborted.IsCancellationRequested.Should().BeTrue();
        logger.Entries.Count(e => e.Level == LogLevel.Error).Should().Be(1);
    }

    private async Task<(DefaultModelBindingContext Context, ModelBindingResult Result)> BindAsync(
        Type modelType,
        string modelName,
        ValueProviderResult value)
    {
        var metadataProvider = new EmptyModelMetadataProvider();
        var metadata = metadataProvider.GetMetadataForType(modelType);
        var providerCtx = new TestModelBinderProviderContext(metadata, metadataProvider);
        var binder = _binderProvider.GetBinder(providerCtx);
        binder.Should().NotBeNull();

        var bindingCtx = new DefaultModelBindingContext
        {
            ModelMetadata = metadata,
            ModelName = modelName,
            FieldName = modelName,
            ModelState = new ModelStateDictionary(),
            ValueProvider = new SingleValueProvider(modelName, value),
        };

        await binder!.BindModelAsync(bindingCtx);
        return (bindingCtx, bindingCtx.Result);
    }

    private sealed class TestModelBinderProviderContext(ModelMetadata metadata, IModelMetadataProvider metadataProvider)
        : ModelBinderProviderContext
    {
        public override BindingInfo BindingInfo => new();
        public override ModelMetadata Metadata => metadata;
        public override IModelMetadataProvider MetadataProvider => metadataProvider;
        public override IModelBinder CreateBinder(ModelMetadata m) => throw new NotSupportedException();
    }

    private sealed class SingleValueProvider(string key, ValueProviderResult result) : IValueProvider
    {
        public bool ContainsPrefix(string prefix) => string.Equals(prefix, key, StringComparison.OrdinalIgnoreCase);
        public ValueProviderResult GetValue(string k) =>
            string.Equals(k, key, StringComparison.OrdinalIgnoreCase) ? result : ValueProviderResult.None;
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    private sealed class StartedResponseFeature : IHttpResponseFeature
    {
        private int _statusCode = StatusCodes.Status200OK;
        public Stream Body { get; set; } = Stream.Null;
        public bool HasStarted => true;
        public IHeaderDictionary Headers { get; set; } = new HeaderDictionary();
        public string? ReasonPhrase { get; set; }
        public int StatusCode
        {
            get => _statusCode;
            set
            {
                if (HasStarted) throw new InvalidOperationException("StatusCode cannot be set after response started.");
                _statusCode = value;
            }
        }
        public void OnCompleted(Func<object, Task> callback, object state) { }
        public void OnStarting(Func<object, Task> callback, object state) =>
            throw new InvalidOperationException("OnStarting cannot be registered after response started.");
    }

    private sealed class ThrowingWriteStream : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() => throw new InvalidOperationException("Write not allowed.");
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new InvalidOperationException("Write not allowed.");
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Write not allowed.");
    }

    private sealed class AbortOnWriteBodyFeature(CancellationTokenSource cts) : IHttpResponseBodyFeature
    {
        public Stream Stream { get; } = new AbortOnWriteStream(cts);
        public PipeWriter Writer { get; } = new AbortOnFlushPipeWriter(cts);
        public void DisableBuffering() { }
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CompleteAsync() => Task.CompletedTask;
    }

    private sealed class AbortOnFlushPipeWriter(CancellationTokenSource cts) : PipeWriter
    {
        private readonly byte[] _scratch = new byte[4096];
        private long _unflushedBytes;
        public override bool CanGetUnflushedBytes => true;
        public override long UnflushedBytes => _unflushedBytes;
        public override void Advance(int bytes) => _unflushedBytes += bytes;
        public override Memory<byte> GetMemory(int sizeHint = 0)
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        }
        public override Span<byte> GetSpan(int sizeHint = 0)
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        }
        public override void CancelPendingFlush() { }
        public override void Complete(Exception? exception = null) { }
        public override async ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
        {
            await cts.CancelAsync();
            throw new OperationCanceledException(cts.Token);
        }
    }

    private sealed class AbortOnWriteStream(CancellationTokenSource cts) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count)
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await cts.CancelAsync();
            throw new OperationCanceledException(cts.Token);
        }
    }
}
