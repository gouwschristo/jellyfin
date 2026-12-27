using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Jellyfin.Server.Extensions;

internal static class HostBuilderExtensions
{
    /// <summary>
    /// Configures the host lifetime supported by the current platform.
    /// </summary>
    /// <param name="builder">The host builder.</param>
    /// <returns>The host builder.</returns>
    public static IHostBuilder UsePlatformLifetime(this IHostBuilder builder)
    {
        if (OperatingSystem.IsAndroid())
        {
            // ConsoleLifetime registers POSIX signal handlers, which are not supported on Android.
            return builder.ConfigureServices(static services =>
            {
                services.RemoveAll<IHostLifetime>();
                services.AddSingleton<IHostLifetime, HeadlessHostLifetime>();
            });
        }

        return builder.UseConsoleLifetime();
    }
}

internal sealed class HeadlessHostLifetime : IHostLifetime
{
    public Task WaitForStartAsync(CancellationToken cancellationToken)
        => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken)
        => Task.CompletedTask;
}
