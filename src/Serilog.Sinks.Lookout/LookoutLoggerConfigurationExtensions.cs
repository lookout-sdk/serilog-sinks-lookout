using Serilog.Configuration;
using Serilog.Core;
using Serilog.Events;
using Serilog.Sinks.Lookout;

namespace Serilog;

/// <summary>
/// Extends Serilog configuration to write events to Lookout.
/// </summary>
public static class LookoutLoggerConfigurationExtensions
{
    /// <summary>
    /// Write log events to a Lookout server.
    /// </summary>
    /// <param name="loggerSinkConfiguration">The logger configuration.</param>
    /// <param name="serverUrl">The base URL of the Lookout API, for example <c>https://lookout.example.com/api</c>.
    /// Events are posted to <c>ingest/events</c> beneath it.</param>
    /// <param name="apiKey">A Lookout API key that authenticates the client.</param>
    /// <param name="restrictedToMinimumLevel">The minimum log event level required
    /// in order to write an event to the sink.</param>
    /// <param name="batchPostingLimit">The maximum number of events to post in a single batch.
    /// The server accepts at most 1000.</param>
    /// <param name="period">The time to wait between checking for event batches. The default is two seconds.</param>
    /// <param name="queueSizeLimit">The maximum number of events that will be held in-memory while waiting to ship them to
    /// Lookout. Beyond this limit, events will be dropped. The default is 100,000.</param>
    /// <param name="messageHandler">Used to construct the HttpClient that will send the log events to Lookout.</param>
    /// <param name="formatProvider">An <see cref="IFormatProvider"/> that will be used to render log event messages.</param>
    /// <returns>Logger configuration, allowing configuration to continue.</returns>
    /// <exception cref="ArgumentNullException">A required parameter is null.</exception>
    public static LoggerConfiguration Lookout(
        this LoggerSinkConfiguration loggerSinkConfiguration,
        string serverUrl,
        string apiKey,
        LogEventLevel restrictedToMinimumLevel = LevelAlias.Minimum,
        int batchPostingLimit = LookoutSink.MaxEventsPerRequest,
        TimeSpan? period = null,
        int queueSizeLimit = 100000,
        HttpMessageHandler? messageHandler = null,
        IFormatProvider? formatProvider = null)
    {
        if (loggerSinkConfiguration == null) throw new ArgumentNullException(nameof(loggerSinkConfiguration));
        if (serverUrl == null) throw new ArgumentNullException(nameof(serverUrl));
        if (apiKey == null) throw new ArgumentNullException(nameof(apiKey));
        if (batchPostingLimit is < 1 or > LookoutSink.MaxEventsPerRequest)
            throw new ArgumentOutOfRangeException(nameof(batchPostingLimit), $"The batch posting limit must be between 1 and {LookoutSink.MaxEventsPerRequest}.");

        var sink = new LookoutSink(serverUrl, apiKey, messageHandler, formatProvider);
        var options = new BatchingOptions
        {
            BatchSizeLimit = batchPostingLimit,
            BufferingTimeLimit = period ?? TimeSpan.FromSeconds(2),
            QueueLimit = queueSizeLimit
        };

        return loggerSinkConfiguration.Sink(sink, options, restrictedToMinimumLevel);
    }
}
