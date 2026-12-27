using System.Net.Http;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Util;
using Environment = System.Environment;
using OperationCanceledException = System.OperationCanceledException;

namespace Jellyfin.Server.Android;

[Service(
    Name = "org.jellyfin.server.android.JellyfinServerService",
    Exported = false,
    ForegroundServiceType = ForegroundService.TypeDataSync | ForegroundService.TypeSpecialUse)]
public sealed class JellyfinServerService : Service
{
    public const string ActionStart = "org.jellyfin.server.android.action.START";
    public const string ActionStop = "org.jellyfin.server.android.action.STOP";
    public const string ActionSyncSmb = "org.jellyfin.server.android.action.SYNC_SMB";

    private const string Tag = "JellyfinServer";
    private const string ChannelId = "jellyfin_server";
    private const int NotificationId = 1001;

    private readonly object _gate = new();
    private Task? _serverTask;
    private PowerManager.WakeLock? _wakeLock;
    private bool _isForeground;
    private bool _stopRequested;

    public override void OnCreate()
    {
        base.OnCreate();
        CreateNotificationChannel();
        ServerRuntime.Changed += OnRuntimeChanged;
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (string.Equals(intent?.Action, ActionStop, StringComparison.Ordinal))
        {
            _ = StopServerAsync();
            return StartCommandResult.NotSticky;
        }

        if (string.Equals(intent?.Action, ActionSyncSmb, StringComparison.Ordinal))
        {
            if (ServerRuntime.State == ServerState.Running)
            {
                _ = Task.Run(SyncSmbAsync);
                return StartCommandResult.Sticky;
            }

            StopSelf();
            return StartCommandResult.NotSticky;
        }

        _stopRequested = false;
        StartForegroundCompat(BuildNotification());
        StartServerIfNeeded();
        StartForegroundCompat(BuildNotification());
        return StartCommandResult.Sticky;
    }

    public override IBinder? OnBind(Intent? intent) => null;

    public override void OnDestroy()
    {
        ServerRuntime.Changed -= OnRuntimeChanged;
        if (_serverTask is { IsCompleted: false } && ServerRuntime.State is ServerState.Starting or ServerState.Running)
        {
            _ = global::Jellyfin.Server.Program.RequestShutdownAsync();
        }

        ReleaseWakeLock();
        base.OnDestroy();
    }

    private void StartServerIfNeeded()
    {
        lock (_gate)
        {
            if (_serverTask is { IsCompleted: false })
            {
                return;
            }

            _serverTask = Task.Run(RunServerAsync);
        }
    }

    private async Task RunServerAsync()
    {
        try
        {
            var port = ServerConfig.ReadPort(this);
            ServerRuntime.Update(ServerState.Starting, "Preparing server...", port);
            AcquireWakeLock();

            await WebAssetInstaller.EnsureInstalledAsync(this, CancellationToken.None).ConfigureAwait(false);
            if (_stopRequested)
            {
                ServerRuntime.Update(ServerState.Stopped, "Stopped", port);
                return;
            }

            ServerRuntime.Update(ServerState.Starting, "Syncing network shares...", port);
            try
            {
                await SmbRuntime.EnsureStartedAndSyncedAsync(this, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Warn(Tag, $"SMB preparation failed: {ex.Message}");
            }

            if (_stopRequested)
            {
                ServerRuntime.Update(ServerState.Stopped, "Stopped", port);
                return;
            }

            ServerRuntime.Update(ServerState.Starting, "Starting Jellyfin...", port);
            PrepareEnvironment();

            var args = new[]
            {
                "--datadir", ServerPaths.ProgramData(this),
                "--configdir", ServerPaths.Config(this),
                "--cachedir", ServerPaths.Cache(this),
                "--logdir", ServerPaths.Log(this),
                "--webdir", ServerPaths.Web(this),
                "--ffmpeg", ServerPaths.FfmpegPath(this)
            };

            Environment.ExitCode = 0;
            Environment.SetEnvironmentVariable("JELLYFIN_PRODUCT_NAME", "Jellyfin Server");
            Log.Info(Tag, "Starting embedded Jellyfin server");
            var serverTask = global::Jellyfin.Server.Program.Main(args);
            using var monitorCancellation = new CancellationTokenSource();
            var monitorTask = MonitorUntilRunningAsync(port, serverTask, monitorCancellation.Token);

            try
            {
                await serverTask.ConfigureAwait(false);
            }
            finally
            {
                await monitorCancellation.CancelAsync().ConfigureAwait(false);
                try
                {
                    await monitorTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Expected when the server exits.
                }
            }

            if (!_stopRequested && ServerRuntime.State != ServerState.Stopping)
            {
                var detail = Environment.ExitCode == 0
                    ? "Server exited unexpectedly"
                    : $"Server failed to start (exit code {Environment.ExitCode})";
                ServerRuntime.Update(ServerState.Faulted, detail);
            }
            else if (ServerRuntime.State != ServerState.Faulted)
            {
                ServerRuntime.Update(ServerState.Stopped, "Stopped", port);
            }
        }
        catch (Exception ex)
        {
            Log.Error(Tag, ex.ToString());
            ServerRuntime.Update(ServerState.Faulted, ex.Message);
        }
        finally
        {
            try
            {
                await SmbRuntime.StopAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Warn(Tag, $"Unable to stop SMB gateway: {ex.Message}");
            }

            ReleaseWakeLock();
            if (_isForeground)
            {
                StopForeground(StopForegroundFlags.Remove);
                _isForeground = false;
            }

            StopSelf();
        }
    }

    private async Task SyncSmbAsync()
    {
        try
        {
            await SmbRuntime.EnsureStartedAndSyncedAsync(this, CancellationToken.None).ConfigureAwait(false);
            ServerRuntime.Update(ServerState.Running, $"Listening on port {ServerRuntime.Port}", ServerRuntime.Port);
        }
        catch (Exception ex)
        {
            Log.Error(Tag, ex.ToString());
            ServerRuntime.Update(
                ServerState.Running,
                $"Listening on port {ServerRuntime.Port} (SMB sync failed: {ex.Message})",
                ServerRuntime.Port);
        }
    }

    private async Task StopServerAsync()
    {
        _stopRequested = true;
        if (ServerRuntime.State is ServerState.Stopped or ServerState.Faulted)
        {
            StopForeground(StopForegroundFlags.Remove);
            _isForeground = false;
            StopSelf();
            return;
        }

        var wasRunning = ServerRuntime.State == ServerState.Running;
        ServerRuntime.Update(ServerState.Stopping, "Stopping server...");
        if (wasRunning)
        {
            await RequestServerShutdownAsync().ConfigureAwait(false);
        }

        Task? serverTask;
        lock (_gate)
        {
            serverTask = _serverTask;
        }

        if (serverTask is not null)
        {
            try
            {
                await serverTask.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                ServerRuntime.Update(ServerState.Faulted, "Server shutdown timed out");
                return;
            }
        }

        if (ServerRuntime.State != ServerState.Faulted)
        {
            ServerRuntime.Update(ServerState.Stopped, "Stopped");
        }
    }

    private async Task RequestServerShutdownAsync()
    {
        try
        {
            await global::Jellyfin.Server.Program.RequestShutdownAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Error(Tag, ex.ToString());
        }
    }

    private async Task MonitorUntilRunningAsync(int port, Task serverTask, CancellationToken cancellationToken)
    {
        using var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(2)
        };

        var webUrl = $"http://127.0.0.1:{port}/web/index.html";
        while (!cancellationToken.IsCancellationRequested && !serverTask.IsCompleted)
        {
            if (_stopRequested)
            {
                await RequestServerShutdownAsync().ConfigureAwait(false);
                return;
            }

            try
            {
                using var response = await client.GetAsync(webUrl, cancellationToken).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    ServerRuntime.Update(ServerState.Running, $"Listening on port {port}", port);
                    if (_stopRequested)
                    {
                        await RequestServerShutdownAsync().ConfigureAwait(false);
                    }

                    return;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception)
            {
                // The server is still starting.
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
        }
    }

    private void PrepareEnvironment()
    {
        ServerPaths.EnsureDirectories(this);
        FontConfigInstaller.EnsureInstalled(this);
        var tempDirectory = ServerPaths.Temp(this);
        Environment.SetEnvironmentVariable("TMPDIR", tempDirectory);
        Environment.SetEnvironmentVariable("TEMP", tempDirectory);
        Environment.SetEnvironmentVariable("TMP", tempDirectory);
        Environment.SetEnvironmentVariable("JELLYFIN_FFMPEG__NOVALIDATION", "false");
        Directory.SetCurrentDirectory(ServerPaths.ContentRoot(this));
    }

    private void AcquireWakeLock()
    {
        if (_wakeLock is { IsHeld: true })
        {
            return;
        }

        var powerManager = (PowerManager?)GetSystemService(PowerService);
        _wakeLock = powerManager?.NewWakeLock(WakeLockFlags.Partial, "JellyfinServer:EmbeddedServer");
        _wakeLock?.SetReferenceCounted(false);
        _wakeLock?.Acquire();
    }

    private void ReleaseWakeLock()
    {
        if (_wakeLock is null)
        {
            return;
        }

        if (_wakeLock.IsHeld)
        {
            _wakeLock.Release();
        }

        _wakeLock.Dispose();
        _wakeLock = null;
    }

    private void StartForegroundCompat(Notification notification)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(34))
        {
            StartForeground(NotificationId, notification, ForegroundService.TypeSpecialUse);
        }
        else if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            StartForeground(NotificationId, notification, ForegroundService.TypeDataSync);
        }
        else
        {
            StartForeground(NotificationId, notification);
        }

        _isForeground = true;
    }

    private void OnRuntimeChanged()
    {
        if (!_isForeground)
        {
            return;
        }

        var manager = (NotificationManager?)GetSystemService(NotificationService);
        manager?.Notify(NotificationId, BuildNotification());
    }

    private void CreateNotificationChannel()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26))
        {
            return;
        }

        var channel = new NotificationChannel(
            ChannelId,
            GetString(Resource.String.notification_channel_name),
            NotificationImportance.Low)
        {
            Description = GetString(Resource.String.notification_channel_description)
        };
        channel.SetShowBadge(false);

        var manager = (NotificationManager?)GetSystemService(NotificationService);
        manager?.CreateNotificationChannel(channel);
    }

    private Notification BuildNotification()
    {
        var state = ServerRuntime.State;
        var detail = ServerRuntime.Detail;
        string text;
        if (state == ServerState.Running)
        {
            var port = ServerRuntime.Port;
            text = $"Running at {NetworkHelper.GetPrimaryUrl(port)}";
        }
        else if (state == ServerState.Faulted)
        {
            text = string.IsNullOrWhiteSpace(detail) ? "Server failed" : detail;
        }
        else
        {
            text = detail;
        }

        var openIntent = new Intent(this, typeof(MainActivity));
        openIntent.SetFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop);
        var openPendingIntent = PendingIntent.GetActivity(
            this,
            0,
            openIntent,
            PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);

        var stopIntent = new Intent(this, typeof(JellyfinServerService));
        stopIntent.SetAction(ActionStop);
        var stopPendingIntent = PendingIntent.GetService(
            this,
            1,
            stopIntent,
            PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);

        var stopAction = new Notification.Action.Builder(
            global::Android.Graphics.Drawables.Icon.CreateWithResource(this, Resource.Drawable.ic_stat_stop),
            new Java.Lang.String(GetString(Resource.String.notification_stop)),
            stopPendingIntent).Build();

        var builder = new Notification.Builder(this, ChannelId)
            .SetContentTitle(GetString(Resource.String.notification_title))
            .SetContentText(text)
            .SetStyle(new Notification.BigTextStyle().BigText(text))
            .SetSmallIcon(Resource.Drawable.ic_stat_jellyfin)
            .SetContentIntent(openPendingIntent)
            .SetOngoing(state is ServerState.Starting or ServerState.Running or ServerState.Stopping)
            .SetOnlyAlertOnce(true)
            .AddAction(stopAction);

        return builder.Build();
    }
}
