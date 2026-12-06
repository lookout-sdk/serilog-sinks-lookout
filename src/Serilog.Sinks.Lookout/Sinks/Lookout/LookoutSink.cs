using System.Text;
using Serilog.Core;
using Serilog.Debugging;
using Serilog.Events;
using Serilog.Formatting.Display;
using Serilog.Formatting.Json;

namespace Serilog.Sinks.Lookout;

/// <summary>
/// Posts batches of events to the Lookout ingestion API as a JSON array.
/// </summary>
sealed class LookoutSink : IBatchedLogEventSink, IDisposable
{
    // Limits enforced by the Lookout server; exceeding any of them rejects the whole request.
    internal const int MaxEventsPerRequest = 1000;
    internal const int MaxPropertiesPerEvent = 100;
    const int MaxRequestBytes = 5 * 1024 * 1024;

    readonly HttpClient _httpClient;
    readonly MessageTemplateTextFormatter _messageFormatter;
    readonly JsonValueFormatter _valueFormatter = new(typeTagName: null);
    readonly int _maxRequestBytes;

    public LookoutSink(string serverUrl, string apiKey, HttpMessageHandler? messageHandler, IFormatProvider? formatProvider, int maxRequestBytes = MaxRequestBytes)
    {
#if NET
        // Recycle pooled connections so DNS changes are picked up; don't add trace headers to the sink's own requests.
        _httpClient = messageHandler != null ? new HttpClient(messageHandler)
            : OperatingSystem.IsBrowser() ? new HttpClient()
            : new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5), ActivityHeadersPropagator = null });
#else
        _httpClient = messageHandler != null ? new HttpClient(messageHandler) : new HttpClient();
#endif
        _httpClient.BaseAddress = new Uri(serverUrl.EndsWith("/") ? serverUrl : serverUrl + "/");
        _httpClient.DefaultRequestHeaders.Add("X-API-Key", apiKey);

        // `:lj` renders strings without quotes and structures as JSON, like the console sink's default output.
        _messageFormatter = new MessageTemplateTextFormatter("{Message:lj}", formatProvider);
        _maxRequestBytes = maxRequestBytes;
    }

    public void Dispose() => _httpClient.Dispose();

    public Task OnEmptyBatchAsync() => Task.CompletedTask;

    public async Task EmitBatchAsync(IReadOnlyCollection<LogEvent> batch)
    {
        // shortcut: if a later request of a split batch fails, Serilog retries the whole batch and the
        // earlier requests are stored twice; upgrade when the server can de-duplicate events.
        var body = new StringBuilder("[");
        var bodyBytes = 2;
        foreach (var logEvent in batch)
        {
            string json;
            try
            {
                json = Format(logEvent);
            }
            catch (Exception ex)
            {
                SelfLog.WriteLine("Event with message template {0} at {1} could not be formatted as JSON and will be dropped: {2}",
                    logEvent.MessageTemplate.Text, logEvent.Timestamp, ex);
                continue;
            }

            var eventBytes = Encoding.UTF8.GetByteCount(json) + 1; // + separator
            if (eventBytes + 2 > _maxRequestBytes)
            {
                SelfLog.WriteLine("Event with message template {0} at {1} exceeds the request size limit of {2} bytes and will be dropped",
                    logEvent.MessageTemplate.Text, logEvent.Timestamp, _maxRequestBytes);
                continue;
            }

            if (bodyBytes + eventBytes > _maxRequestBytes)
            {
                await PostAsync(body).ConfigureAwait(false);
                body = new StringBuilder("[");
                bodyBytes = 2;
            }

            if (body.Length > 1) body.Append(',');
            body.Append(json);
            bodyBytes += eventBytes;
        }

        if (body.Length > 1)
            await PostAsync(body).ConfigureAwait(false);
    }

    async Task PostAsync(StringBuilder body)
    {
        body.Append(']');
        using var content = new StringContent(body.ToString(), Encoding.UTF8, "application/json");
        using var response = await _httpClient.PostAsync("ingest/events", content).ConfigureAwait(false);
        if (response.IsSuccessStatusCode)
            return;

        var status = (int)response.StatusCode;
        var detail = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

        // Throwing hands the batch back to Serilog, which retries it with backoff. Only worth doing when
        // a later attempt could succeed; a rejected payload would block newer events for the whole retry period.
        if (status is >= 500 or 408 or 429)
            throw new LoggingFailedException($"Received failed result {status} when posting events to Lookout: {detail}");

        SelfLog.WriteLine("Lookout rejected a batch with status {0} and it will be dropped: {1}", status, detail);
    }

    internal string Format(LogEvent logEvent)
    {
        var output = new StringWriter();
        output.Write("{\"timestamp\":\"");
        output.Write(logEvent.Timestamp.UtcDateTime.ToString("O"));
        output.Write("\",\"level\":\"");
        output.Write(logEvent.Level);

        var message = new StringWriter();
        _messageFormatter.Format(logEvent, message);
        var rendered = message.ToString();
        // The server rejects the whole request if an event has neither a message nor a template.
        if (rendered.Length == 0)
            rendered = logEvent.Exception?.Message is { Length: > 0 } exceptionMessage ? exceptionMessage : "(empty)";

        output.Write("\",\"message\":");
        JsonValueFormatter.WriteQuotedJsonString(rendered, output);
        output.Write(",\"messageTemplate\":");
        JsonValueFormatter.WriteQuotedJsonString(logEvent.MessageTemplate.Text, output);

        if (logEvent.Exception != null)
        {
            output.Write(",\"exception\":");
            JsonValueFormatter.WriteQuotedJsonString(logEvent.Exception.ToString(), output);
        }

        output.Write(",\"properties\":{");
        var count = 0;

        void WriteName(string name)
        {
            if (count++ > 0) output.Write(',');
            JsonValueFormatter.WriteQuotedJsonString(name, output);
            output.Write(':');
        }

        if (logEvent.TraceId is { } traceId && !logEvent.Properties.ContainsKey("TraceId"))
        {
            WriteName("TraceId");
            JsonValueFormatter.WriteQuotedJsonString(traceId.ToHexString(), output);
        }

        if (logEvent.SpanId is { } spanId && !logEvent.Properties.ContainsKey("SpanId"))
        {
            WriteName("SpanId");
            JsonValueFormatter.WriteQuotedJsonString(spanId.ToHexString(), output);
        }

        foreach (var property in logEvent.Properties)
        {
            if (count == MaxPropertiesPerEvent)
            {
                SelfLog.WriteLine("Event with message template {0} at {1} has more than {2} properties; the rest are dropped",
                    logEvent.MessageTemplate.Text, logEvent.Timestamp, MaxPropertiesPerEvent);
                break;
            }

            WriteName(property.Key);
            _valueFormatter.Format(property.Value, output);
        }

        output.Write("}}");
        return output.ToString();
    }
}
