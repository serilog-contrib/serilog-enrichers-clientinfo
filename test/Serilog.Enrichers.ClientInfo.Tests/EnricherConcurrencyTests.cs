using Microsoft.AspNetCore.Http;
using Serilog.Core;
using Serilog.Events;
using Serilog.Parsing;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Serilog.Enrichers.ClientInfo.Tests;

/// <summary>
///     <see cref="HttpContext.Items" /> is not thread-safe, so concurrent logging within a single request must never
///     access it from two threads at once.
/// </summary>
public class EnricherConcurrencyTests
{
    private const string HeaderName = "x-correlation-id";
    private const string ClaimName = "sub";

    private readonly OverlapDetectingComparer _comparer = new();
    private readonly IHttpContextAccessor _contextAccessor;
    private readonly HttpContext _httpContext;

    public EnricherConcurrencyTests()
    {
        _httpContext = new DefaultHttpContext
        {
            // The seed entry matters: an empty dictionary skips the comparer on lookup.
            Items = new Dictionary<object, object>(_comparer) { ["seed"] = null },
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimName, "user123")], "TestAuth"))
        };
        _httpContext.Connection.RemoteIpAddress = IPAddress.Loopback;
        _httpContext.Request.Headers.UserAgent = "test-agent";
        _contextAccessor = new FixedHttpContextAccessor { HttpContext = _httpContext };
    }

    [Fact]
    public async Task ClientIpEnricher_WhenFirstLogsAreConcurrent_ShouldEnrichAllEvents()
    {
        ClientIpEnricher enricher = new(_contextAccessor);

        LogEvent[] events = await EnrichConcurrently(enricher, enricher);

        Assert.All(events, e => Assert.Equal("127.0.0.1", e.Properties["ClientIp"].LiteralValue()));
        Assert.False(_comparer.OverlapDetected);
    }

    [Fact]
    public async Task ClientHeaderEnricher_WhenFirstLogsAreConcurrent_ShouldEnrichAllEvents()
    {
        ClientHeaderEnricher enricher = new("User-Agent", "Agent", _contextAccessor);

        LogEvent[] events = await EnrichConcurrently(enricher, enricher);

        Assert.All(events, e => Assert.Equal("test-agent", e.Properties["Agent"].LiteralValue()));
        Assert.False(_comparer.OverlapDetected);
    }

    [Fact]
    public async Task UserClaimsEnricher_WhenFirstLogsAreConcurrent_ShouldEnrichAllEvents()
    {
        UserClaimsEnricher enricher = new(_contextAccessor, ClaimName);

        LogEvent[] events = await EnrichConcurrently(enricher, enricher);

        Assert.All(events, e => Assert.Equal("user123", e.Properties[ClaimName].LiteralValue()));
        Assert.False(_comparer.OverlapDetected);
    }

    [Fact]
    public async Task CorrelationIdEnricher_WhenFirstLogsAreConcurrent_ShouldUseSingleGeneratedId()
    {
        CorrelationIdEnricher enricher = new(HeaderName, true, _contextAccessor);

        LogEvent[] events = await EnrichConcurrently(enricher, enricher);

        string correlationId = _httpContext.GetCorrelationId();
        Assert.False(string.IsNullOrEmpty(correlationId));
        Assert.All(events, e => Assert.Equal(correlationId, e.Properties["CorrelationId"].LiteralValue()));
        Assert.False(_comparer.OverlapDetected);
    }

    [Fact]
    public async Task DifferentEnrichers_WhenLoggingConcurrently_ShouldNotAccessItemsAtTheSameTime()
    {
        await EnrichConcurrently(
            new ClientIpEnricher(_contextAccessor),
            new CorrelationIdEnricher(HeaderName, true, _contextAccessor));

        Assert.False(_comparer.OverlapDetected);
    }

    [Fact]
    public async Task GetCorrelationId_WhileLoggingConcurrently_ShouldNotAccessItemsAtTheSameTime()
    {
        CorrelationIdEnricher enricher = new(HeaderName, true, _contextAccessor);

        await RunConcurrently(
            () => enricher.Enrich(CreateLogEvent(), null),
            () => _httpContext.GetCorrelationId());

        Assert.False(_comparer.OverlapDetected);
    }

    // Reading HttpContext.User is not thread-safe either: DefaultHttpContext caches its features without
    // synchronization. That window cannot be held open from a test, so repeat with a fresh context each time.
    [Fact]
    public void UserClaimsEnricher_WhenUserIsFirstReadConcurrently_ShouldEnrichAllEvents()
    {
        const int iterations = 100_000;
        const int threadCount = 2;
        FixedHttpContextAccessor accessor = new();
        UserClaimsEnricher enricher = new(accessor, ClaimName);
        int failures = 0;

        using Barrier nextRequest = new(threadCount, _ => accessor.HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimName, "user123")], "TestAuth"))
        });

        Thread[] threads = Enumerable.Range(0, threadCount).Select(_ => new Thread(() =>
        {
            for (int i = 0; i < iterations; i++)
            {
                nextRequest.SignalAndWait();
                LogEvent logEvent = CreateLogEvent();
                try
                {
                    enricher.Enrich(logEvent, null);
                    if (!logEvent.Properties.ContainsKey(ClaimName)) Interlocked.Increment(ref failures);
                }
                catch (Exception)
                {
                    Interlocked.Increment(ref failures);
                }
            }
        })).ToArray();

        foreach (Thread thread in threads) thread.Start();
        foreach (Thread thread in threads) thread.Join();

        Assert.Equal(0, failures);
    }

    // Enrichers are called directly because Serilog's logger swallows exceptions thrown while enriching.
    private static async Task<LogEvent[]> EnrichConcurrently(params ILogEventEnricher[] enrichers)
    {
        LogEvent[] events = enrichers.Select(_ => CreateLogEvent()).ToArray();
        await RunConcurrently(enrichers.Select((enricher, i) => (Action)(() => enricher.Enrich(events[i], null))).ToArray());
        return events;
    }

    private static Task RunConcurrently(params Action[] actions)
    {
        Barrier start = new(actions.Length);
        return Task.WhenAll(actions.Select(action => Task.Factory.StartNew(() =>
        {
            start.SignalAndWait();
            action();
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)));
    }

    private static LogEvent CreateLogEvent()
        => new(DateTimeOffset.UtcNow, LogEventLevel.Information, null, new MessageTemplateParser().Parse("Test"), []);

    private sealed class FixedHttpContextAccessor : IHttpContextAccessor
    {
        public HttpContext HttpContext { get; set; }
    }

    /// <summary>
    ///     Holds the first dictionary access open for a while to see whether a second thread gets in as well.
    /// </summary>
    private sealed class OverlapDetectingComparer : IEqualityComparer<object>
    {
        private static readonly TimeSpan HoldTime = TimeSpan.FromMilliseconds(500);
        private readonly CountdownEvent _threadsInside = new(2);
        private volatile bool _finished;

        public bool OverlapDetected { get; private set; }

        bool IEqualityComparer<object>.Equals(object x, object y) => object.Equals(x, y);

        int IEqualityComparer<object>.GetHashCode(object key)
        {
            // Ignore the seed entry, which is added by the test itself.
            if (!_finished && !"seed".Equals(key))
            {
                _threadsInside.Signal();
                if (_threadsInside.Wait(HoldTime)) OverlapDetected = true;
                _finished = true;
            }

            return key.GetHashCode();
        }
    }
}
