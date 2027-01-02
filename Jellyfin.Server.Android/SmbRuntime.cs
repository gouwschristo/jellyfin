using Android.Content;

namespace Jellyfin.Server.Android;

internal static class SmbRuntime
{
    private static readonly SemaphoreSlim GatewayGate = new(1, 1);

    // Separate from the gateway, so that stopping the server never waits for an unreachable file server.
    private static readonly SemaphoreSlim SyncGate = new(1, 1);
    private static SmbGateway? _gateway;

    /// <summary>
    /// Starts the gateway if any shares are configured, or stops it if there are none.
    /// </summary>
    /// <returns>The gateway port, or null if no shares are configured.</returns>
    public static async Task<int?> EnsureGatewayAsync(Context context, int serverPort, CancellationToken cancellationToken)
    {
        await GatewayGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var configuration = SmbConfigStore.Load(context);
            if (configuration.Shares.Count == 0)
            {
                await StopLockedAsync().ConfigureAwait(false);
                return null;
            }

            _gateway ??= await SmbGateway.StartAsync(configuration, serverPort, cancellationToken).ConfigureAwait(false);
            return _gateway.Port;
        }
        finally
        {
            GatewayGate.Release();
        }
    }

    /// <summary>
    /// Brings the .strm library up to date with the configured shares.
    /// </summary>
    public static async Task SyncAsync(Context context, int serverPort, CancellationToken cancellationToken)
    {
        await SyncGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var gatewayPort = await EnsureGatewayAsync(context, serverPort, cancellationToken).ConfigureAwait(false);

            // Without shares this only removes what earlier shares left behind.
            await SmbLibrarySynchronizer.SyncAllAsync(context, gatewayPort ?? 0, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            SyncGate.Release();
        }
    }

    public static async Task StopAsync()
    {
        await GatewayGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            GatewayGate.Release();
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
