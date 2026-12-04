using System.Buffers;
using MQTTnet;
using MQTTnet.Protocol;

namespace Aquawise.Api.Ingestion;

public sealed class MqttOptions
{
    public string Host { get; set; } = "localhost";
    public int Port { get; set; } = 1883;
    public bool UseTls { get; set; }
    public string Username { get; set; } = "aquawise-backend";
    public string Password { get; set; } = "";
    /// <summary>Turn off to run the API without a broker (e.g. front-end work).</summary>
    public bool Enabled { get; set; } = true;
}

/// <summary>Connection state for /health.</summary>
public sealed class IngestionStatus
{
    public volatile bool Connected;
    public DateTimeOffset? LastMessageAt;
    public long MessagesHandled;
    public string? LastError;
}

/// <summary>
/// Subscribes to aquawise/+/{telemetry,heartbeat,status} and hands every message to
/// <see cref="IngestionProcessor"/> (PRD §6.1 "MQTT ingestion").
///
/// The session is persistent (clean session off) and telemetry is QoS 1, so while
/// the API restarts the broker queues readings and delivers them afterwards. A
/// message is acknowledged only after the handler returns, i.e. after it is stored.
/// </summary>
public sealed class MqttIngestionService(MqttOptions options, IServiceScopeFactory scopes, IngestionStatus status,
    ILogger<MqttIngestionService> logger) : BackgroundService
{
    private static readonly string[] Topics = ["aquawise/+/telemetry", "aquawise/+/heartbeat", "aquawise/+/status"];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled)
        {
            logger.LogWarning("MQTT ingestion is disabled (Mqtt:Enabled=false)");
            return;
        }

        var factory = new MqttClientFactory();
        using var client = factory.CreateMqttClient();
        client.ApplicationMessageReceivedAsync += e => HandleAsync(e, stoppingToken);
        client.DisconnectedAsync += e =>
        {
            if (status.Connected)
                logger.LogWarning("MQTT disconnected: {Reason}", e.ReasonString ?? e.Reason.ToString());
            status.Connected = false;
            return Task.CompletedTask;
        };

        var builder = new MqttClientOptionsBuilder()
            .WithTcpServer(options.Host, options.Port)
            .WithCredentials(options.Username, options.Password)
            .WithClientId(options.Username)        // the broker forces client id = username anyway
            .WithProtocolVersion(MQTTnet.Formatter.MqttProtocolVersion.V311)
            .WithCleanSession(false)               // broker keeps our subscriptions + queued QoS 1 messages
            .WithKeepAlivePeriod(TimeSpan.FromSeconds(30))
            .WithTimeout(TimeSpan.FromSeconds(10));
        if (options.UseTls) builder = builder.WithTlsOptions(o => o.UseTls());
        var clientOptions = builder.Build();

        var delay = TimeSpan.FromSeconds(1);
        while (!stoppingToken.IsCancellationRequested)
        {
            if (!client.IsConnected)
            {
                try
                {
                    var result = await client.ConnectAsync(clientOptions, stoppingToken);
                    if (!result.IsSessionPresent) await SubscribeAsync(factory, client, stoppingToken);
                    status.Connected = true;
                    status.LastError = null;
                    delay = TimeSpan.FromSeconds(1);
                    logger.LogInformation("MQTT connected to {Host}:{Port} (session present: {Session})",
                        options.Host, options.Port, result.IsSessionPresent);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    status.LastError = ex.Message;
                    logger.LogWarning("MQTT connect to {Host}:{Port} failed: {Error}. Retrying in {Delay}s",
                        options.Host, options.Port, ex.Message, delay.TotalSeconds);
                    await Task.Delay(delay, stoppingToken).ContinueWith(_ => { }, CancellationToken.None);
                    delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 60));
                    continue;
                }
            }
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken).ContinueWith(_ => { }, CancellationToken.None);
        }

        if (client.IsConnected)
        {
            // Clean disconnect: the persistent session stays on the broker.
            await client.DisconnectAsync(new MqttClientDisconnectOptionsBuilder().Build(), CancellationToken.None);
        }
    }

    private async Task SubscribeAsync(MqttClientFactory factory, IMqttClient client, CancellationToken ct)
    {
        var sub = factory.CreateSubscribeOptionsBuilder();
        foreach (var t in Topics)
            sub = sub.WithTopicFilter(f => f.WithTopic(t).WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce));
        await client.SubscribeAsync(sub.Build(), ct);
        logger.LogInformation("MQTT subscribed to {Topics}", string.Join(", ", Topics));
    }

    private async Task HandleAsync(MqttApplicationMessageReceivedEventArgs e, CancellationToken stoppingToken)
    {
        var topic = e.ApplicationMessage.Topic;
        var payload = e.ApplicationMessage.Payload.ToArray();
        var receivedAt = DateTimeOffset.UtcNow;

        // Retry only infrastructure failures (database down). Bad input is handled
        // inside the processor and never throws.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var processor = scope.ServiceProvider.GetRequiredService<IngestionProcessor>();
                await processor.ProcessAsync(topic, payload, receivedAt, stoppingToken);
                status.LastMessageAt = receivedAt;
                Interlocked.Increment(ref status.MessagesHandled);
                return;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (attempt < 5)
            {
                logger.LogWarning(ex, "Storing message from {Topic} failed (attempt {Attempt}); retrying", topic, attempt);
                await Task.Delay(TimeSpan.FromSeconds(attempt * 2), stoppingToken);
            }
            catch (Exception ex)
            {
                // Give up on this one message so the rest keep flowing (NFR-7).
                logger.LogError(ex, "Dropping message from {Topic} after {Attempt} attempts", topic, attempt);
                status.LastError = ex.Message;
                return;
            }
        }
    }
}
