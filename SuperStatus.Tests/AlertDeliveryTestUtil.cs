using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SuperStatus.Services.Alerts;
using SuperStatus.Services.Notifications;

namespace SuperStatus.Tests;

/// <summary>#456: wires a fixed provider registry into the delivery dispatcher.</summary>
internal static class AlertDeliveryTestUtil
{
    /// <summary>Short bounds so a timing test takes milliseconds, not the 15 s default.</summary>
    public static readonly AlertDeliveryOptions Fast = AlertDeliveryOptions.Default with
    {
        AttemptTimeout = TimeSpan.FromMilliseconds(200),
        CancelGrace = TimeSpan.FromMilliseconds(400),
    };

    public static AlertDeliveryDispatcher Dispatcher(INotificationProviderRegistry registry, AlertDeliveryOptions? options = null)
        => new(
            new ServiceCollection().AddSingleton(registry).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            options ?? AlertDeliveryOptions.Default,
            NullLogger<AlertDeliveryDispatcher>.Instance);
}
