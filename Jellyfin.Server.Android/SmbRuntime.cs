using Android.Content;

namespace Jellyfin.Server.Android;

internal static class SmbRuntime
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static SmbGateway? _gateway;

    public static int? GatewayPort => _gateway?.Port;

    public static async Task EnsureStartedAndSyncedAsync(Context context, CancellationToken cancellationToken)
    {
        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var configuration = SmbConfigStore.Load(context);
            if (configuration.Shares.Count == 0)
            {
                await StopLockedAsync().ConfigureAwait(false);
                return;
            }

            _gateway ??= await SmbGateway.StartAsync(context, configuration, cancellationToken).ConfigureAwait(false);
            await SmbLibrarySynchronizer.SyncAllAsync(context, _gateway.Port, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Gate.Release();
        }
    }

    public static async Task StopAsync()
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            Gate.Release();
        }
    }

    private static async Task StopLockedAsync()
    {
        if (_gateway is null)
        {
            return;
        }

        var gateway = _gateway;
        _gateway = null;
        await gateway.DisposeAsync().ConfigureAwait(false);
    }
}
