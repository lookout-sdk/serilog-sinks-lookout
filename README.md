# Serilog.Sinks.Lookout

A [Serilog](https://serilog.net) sink that sends log events to a Lookout server over HTTP/HTTPS.

Lookout is a self-hosted log server for structured events. You need the base URL of your server's API and an
API key, which an administrator creates on the server's API keys page.

## Getting started

```shell
dotnet add package Serilog.Sinks.Lookout
```

```csharp
Log.Logger = new LoggerConfiguration()
    .WriteTo.Lookout("https://lookout.example.com/api", apiKey: "your-api-key")
    .CreateLogger();

Log.Information("Processed {@Position} in {Elapsed} ms", position, elapsed);

// Sends whatever is still queued. Without this, the last events are lost on exit.
await Log.CloseAndFlushAsync();
```

`serverUrl` is the base URL of the Lookout API. Events are posted to `ingest/events` beneath it, so the example
above posts to `https://lookout.example.com/api/ingest/events`.

The API key is sent as a request header. Use an `https://` URL outside of local testing, otherwise the key and
your log events cross the network unencrypted. Keep the key out of source control.

## `appsettings.json` configuration

With [Serilog.Settings.Configuration](https://github.com/serilog/serilog-settings-configuration):

```json
{
  "Serilog": {
    "Using": [ "Serilog.Sinks.Lookout" ],
    "WriteTo": [
      { "Name": "Lookout", "Args": { "serverUrl": "https://lookout.example.com/api", "apiKey": "your-api-key" } }
    ]
  }
}
```

## Options

| Parameter | Default | |
|---|---|---|
| `restrictedToMinimumLevel` | `Verbose` | Minimum level sent by this sink. The API key may have its own minimum level on the server. |
| `batchPostingLimit` | 1000 | Events per request. The server accepts at most 1000. |
| `period` | 2 seconds | Time to wait between batches. |
| `queueSizeLimit` | 100000 | Events held in memory while waiting to be sent; beyond this, events are dropped. |
| `messageHandler` | | Custom `HttpMessageHandler` (proxy, certificates, tests). |
| `formatProvider` | | Culture used to render messages. |

## Behavior

- Events are batched and sent in the background. Network errors and `5xx`, `408`, `429` responses are retried by
  Serilog with increasing delays for up to ten minutes, then dropped.
- Other `4xx` responses (bad API key, rejected payload) are not retried: the batch is dropped and the reason is
  written to `SelfLog`. Enable it while setting up: `SelfLog.Enable(Console.Error)`.
- Waiting events are held in memory only; there is no disk buffer. Events still queued or being retried when the
  process exits or crashes, for example while the server is unreachable, are lost.
- If a response is lost and the batch is retried, the same events can be stored twice.
- To stay within the server's limits the sink keeps the first 100 properties of an event and splits batches
  larger than 5 MB. A single event larger than 5 MB is dropped.
- The server rejects events whose timestamp is older than its retention period (90 days by default) or more than
  one day ahead, so a machine with a badly wrong clock loses its events.
- `TraceId` and `SpanId` of the current activity are sent as properties with those names.
- Properties are sent as structured JSON; numbers stay numbers. Avoid property names that contain values (such as
  one name per user ID): a very large number of distinct names slows the server down.

## License

[Apache-2.0](LICENSE)
