using MassTransit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using RabbitMQ.Client;

namespace Dataisland.MQ;

/// <summary>
/// Reports whether this process can talk to RabbitMQ.
///
/// When the process runs a MassTransit bus, the answer is the bus's own state: it already holds the
/// connection, reconnects on its own, and knows whether its receive endpoints are consuming. Asking
/// it costs nothing on the network.
///
/// Until 07.12.2026 every probe opened a fresh connection instead — DNS lookup, TCP, AMQP handshake,
/// authentication — from every pod every 5–10 s (~7 new connections a second across production).
/// When workers-1 lost 11–20% of its packets, one lost DNS packet made that check take 2.5–5 s, the
/// 1 s probe failed, and the kubelet restarted workers whose bus connection was fine. RabbitMQ's log
/// filled with handshake_timeout from the abandoned probe connections.
///
/// A process without a bus keeps the old connection check: there is nothing else to ask.
/// </summary>
public class RabbitMqHealthCheck(RabbitMqOptions options, IBusControl? bus = null) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (bus is not null)
            return FromBus(bus.CheckHealth());

        try
        {
            var factory = new ConnectionFactory
            {
                HostName = options.Host,
                VirtualHost = options.VirtualHost,
                UserName = options.Username,
                Password = options.Password,
            };

            await using var connection = await factory.CreateConnectionAsync(cancellationToken);
            return connection.IsOpen
                ? HealthCheckResult.Healthy("RabbitMQ connection is open")
                : HealthCheckResult.Unhealthy("RabbitMQ connection is not open");
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy("RabbitMQ health check failed", ex);
        }
    }

    internal static HealthCheckResult FromBus(BusHealthResult result) => result.Status switch
    {
        BusHealthStatus.Healthy => HealthCheckResult.Healthy("RabbitMQ bus is connected"),
        BusHealthStatus.Degraded => HealthCheckResult.Degraded($"RabbitMQ bus is degraded: {result.Description}"),
        _ => HealthCheckResult.Unhealthy($"RabbitMQ bus is unhealthy: {result.Description}", result.Exception)
    };
}

public static class RabbitMqHealthCheckExtensions
{
    public static IHealthChecksBuilder AddRabbitMq(
        this IHealthChecksBuilder builder, RabbitMqOptions options)
    {
        return builder.Add(new HealthCheckRegistration(
            "rabbitmq",
            sp => new RabbitMqHealthCheck(options, sp.GetService<IBusControl>()),
            failureStatus: HealthStatus.Unhealthy,
            tags: ["readiness"]));
    }
}
