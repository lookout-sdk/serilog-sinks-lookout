using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Serilog.Debugging;
using Serilog.Events;
using Serilog.Parsing;
using Xunit;

namespace Serilog.Sinks.Lookout.Tests;

public class LookoutSinkTests
{
    sealed class StubHandler(HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public List<(HttpRequestMessage Request, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request, await request.Content!.ReadAsStringAsync(cancellationToken)));
            return new HttpResponseMessage(status) { Content = new StringContent("{}") };
        }
    }

    static LogEvent Event(string messageTemplate, params object[] propertyValues)
    {
        new LoggerConfiguration().CreateLogger().BindMessageTemplate(messageTemplate, propertyValues, out var template, out var properties);
        return new LogEvent(DateTimeOffset.UtcNow, LogEventLevel.Warning, new InvalidOperationException("boom"), template!, properties!,
            ActivityTraceId.CreateFromString("0123456789abcdef0123456789abcdef"), ActivitySpanId.CreateFromString("0123456789abcdef"));
    }

    static LookoutSink Sink(HttpMessageHandler handler, int maxRequestBytes = 5 * 1024 * 1024) =>
        new("http://lookout.test/api", "secret", handler, null, maxRequestBytes);

    [Fact]
    public async Task EventsArePostedAsAJsonArray()
    {
        var handler = new StubHandler();

        await Sink(handler).EmitBatchAsync([Event("Hello {Name}, {@Position} took {Elapsed} ms", "alice", new { Latitude = 25 }, 34)]);

        var (request, body) = Assert.Single(handler.Requests);
        Assert.Equal("http://lookout.test/api/ingest/events", request.RequestUri!.ToString());
        Assert.Equal("secret", Assert.Single(request.Headers.GetValues("X-API-Key")));
        Assert.Equal("application/json", request.Content!.Headers.ContentType!.MediaType);

        var evt = Assert.Single(JsonDocument.Parse(body).RootElement.EnumerateArray().ToArray());
        Assert.True(evt.GetProperty("timestamp").TryGetDateTimeOffset(out _));
        Assert.Equal("Warning", evt.GetProperty("level").GetString());
        Assert.Equal("Hello alice, {\"Latitude\":25} took 34 ms", evt.GetProperty("message").GetString());
        Assert.Equal("Hello {Name}, {@Position} took {Elapsed} ms", evt.GetProperty("messageTemplate").GetString());
        Assert.Contains("boom", evt.GetProperty("exception").GetString());

        var properties = evt.GetProperty("properties");
        Assert.Equal("alice", properties.GetProperty("Name").GetString());
        Assert.Equal(25, properties.GetProperty("Position").GetProperty("Latitude").GetInt32());
        Assert.Equal(34, properties.GetProperty("Elapsed").GetInt32());
        Assert.Equal("0123456789abcdef0123456789abcdef", properties.GetProperty("TraceId").GetString());
        Assert.Equal("0123456789abcdef", properties.GetProperty("SpanId").GetString());
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task TransientFailuresThrowSoThatSerilogRetries(HttpStatusCode status)
    {
        await Assert.ThrowsAsync<LoggingFailedException>(() => Sink(new StubHandler(status)).EmitBatchAsync([Event("Hello")]));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge)]
    public async Task RejectedBatchesAreDroppedWithoutRetry(HttpStatusCode status)
    {
        var selfLog = new StringBuilder();
        SelfLog.Enable(message => selfLog.AppendLine(message));
        try
        {
            await Sink(new StubHandler(status)).EmitBatchAsync([Event("Hello")]);
        }
        finally
        {
            SelfLog.Disable();
        }

        Assert.Contains(((int)status).ToString(), selfLog.ToString());
    }

    [Fact]
    public async Task PropertiesBeyondTheServerLimitAreDropped()
    {
        var handler = new StubHandler();
        var properties = Enumerable.Range(0, 150).Select(i => new LogEventProperty("P" + i, new ScalarValue(i)));
        var evt = new LogEvent(DateTimeOffset.UtcNow, LogEventLevel.Information, null, new MessageTemplateParser().Parse("Many"), properties);

        await Sink(handler).EmitBatchAsync([evt]);

        var sent = JsonDocument.Parse(handler.Requests.Single().Body).RootElement[0].GetProperty("properties");
        Assert.Equal(LookoutSink.MaxPropertiesPerEvent, sent.EnumerateObject().Count());
    }

    [Fact]
    public async Task BatchesAreSplitToStayUnderTheRequestSizeLimit()
    {
        const int limit = 1000;
        var handler = new StubHandler();
        var events = Enumerable.Range(0, 10).Select(i => Event("Event {Number}", i)).ToArray();

        await Sink(handler, limit).EmitBatchAsync(events);

        Assert.True(handler.Requests.Count > 1);
        Assert.All(handler.Requests, r => Assert.True(Encoding.UTF8.GetByteCount(r.Body) <= limit));
        Assert.Equal(10, handler.Requests.Sum(r => JsonDocument.Parse(r.Body).RootElement.GetArrayLength()));
    }

    [Fact]
    public void EmptyMessagesAreReplacedBecauseTheServerRequiresOne()
    {
        var evt = new LogEvent(DateTimeOffset.UtcNow, LogEventLevel.Error, new Exception("boom"), MessageTemplate.Empty, []);

        var json = JsonDocument.Parse(Sink(new StubHandler()).Format(evt)).RootElement;

        Assert.Equal("boom", json.GetProperty("message").GetString());
    }

    [Fact]
    public void QueuedEventsAreFlushedWhenTheLoggerIsDisposed()
    {
        var handler = new StubHandler();
        var logger = new LoggerConfiguration()
            .WriteTo.Lookout("http://lookout.test", "secret", messageHandler: handler, period: TimeSpan.FromMinutes(10))
            .CreateLogger();

        logger.Information("First");
        logger.Information("Second");
        logger.Dispose();

        Assert.Equal(2, handler.Requests.Sum(r => JsonDocument.Parse(r.Body).RootElement.GetArrayLength()));
    }
}
