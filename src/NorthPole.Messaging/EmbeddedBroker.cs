using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MQTTnet.Protocol;
using MQTTnet.Server;

namespace NorthPole.Messaging;

public sealed class EmbeddedBrokerOptions
{
    public bool Enabled { get; set; } = true;
    public int Port { get; set; } = 1883;

    /// <summary>
    /// LAN mode: listen on every address, for a signal box on a second Pi or a digital twin. Off, the broker listens on
    /// this machine only (127.0.0.1 and ::1). LAN mode won't start without <see cref="Username"/> and
    /// <see cref="Password"/>.
    /// </summary>
    public bool Lan { get; set; }

    /// <summary>When both are set, every client must give them, in either mode.</summary>
    public string? Username { get; set; }
    public string? Password { get; set; }

    internal bool HasCredentials => !string.IsNullOrEmpty(Username) && !string.IsNullOrEmpty(Password);
}

/// <summary>
/// A tiny MQTT broker inside the HQ process, so the Pi doesn't need Mosquitto. It listens on the Pi itself, where HQ, the
/// signal box and Santa's ears all run, so nothing else on the Wi-Fi can reach it. LAN mode opens it to the network for
/// a signal box on a second Pi or a digital twin, and only with a username and password, which every client must give.
/// </summary>
public sealed class EmbeddedBroker(IOptions<EmbeddedBrokerOptions> options, ILogger<EmbeddedBroker> log) : IHostedService
{
    MqttServer? _server;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var o = options.Value;
        if (!o.Enabled) return;
        if (o.Lan && !o.HasCredentials)
        {
            // Better no broker than one open to the whole Wi-Fi: the pages still work, the train waits.
            log.LogError("The MQTT broker didn't start: LAN mode needs a username and password (NorthPole__Mqtt__Username " +
                         "and NorthPole__Mqtt__Password in /etc/northpole/hq.env). Set them, or switch Mqtt:Lan off");
            return;
        }

        var builder = new MqttServerOptionsBuilder()
            .WithDefaultEndpoint()
            .WithDefaultEndpointPort(o.Port);
        if (!o.Lan)
            builder = builder.WithDefaultEndpointBoundIPAddress(IPAddress.Loopback)
                .WithDefaultEndpointBoundIPV6Address(IPAddress.IPv6Loopback);
        _server = new MqttServerFactory().CreateMqttServer(builder.Build());
        if (o.HasCredentials)
        {
            var username = Encoding.UTF8.GetBytes(o.Username!);
            var password = Encoding.UTF8.GetBytes(o.Password!);
            _server.ValidatingConnectionAsync += e =>
            {
                if (!Same(e.UserName, username) || !Same(e.Password, password))
                {
                    e.ReasonCode = MqttConnectReasonCode.BadUserNameOrPassword;
                    log.LogWarning("MQTT client {ClientId} refused: wrong or missing username and password", e.ClientId);
                }
                return Task.CompletedTask;
            };
        }
        _server.ClientConnectedAsync += e =>
        {
            log.LogInformation("MQTT client connected: {ClientId}", e.ClientId);
            return Task.CompletedTask;
        };
        await _server.StartAsync();
        log.LogInformation(o.Lan
                ? "Embedded MQTT broker listening on port {Port} on every address (LAN mode), with a username and password"
                : o.HasCredentials
                    ? "Embedded MQTT broker listening on port {Port} on this machine only, with a username and password"
                    : "Embedded MQTT broker listening on port {Port} on this machine only",
            o.Port);
    }

    /// <summary>Compares in constant time, so the broker's answer time gives nothing away.</summary>
    static bool Same(string? given, byte[] expected) =>
        given is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), expected);

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_server is not null) await _server.StopAsync();
    }
}

public static class MessagingServiceCollectionExtensions
{
    /// <summary>Registers the MQTT link (and the broker, which must start first so the link can connect to it).</summary>
    public static IServiceCollection AddNorthPoleMessaging(this IServiceCollection services,
        Action<MqttLinkOptions> configureLink,
        Action<EmbeddedBrokerOptions>? configureBroker = null)
    {
        services.Configure(configureLink);
        if (configureBroker is not null)
        {
            services.Configure(configureBroker);
            services.AddHostedService<EmbeddedBroker>();
        }
        services.AddSingleton<MqttLink>();
        services.AddHostedService(sp => sp.GetRequiredService<MqttLink>());
        return services;
    }
}
