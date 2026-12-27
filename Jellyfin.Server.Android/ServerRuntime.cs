namespace Jellyfin.Server.Android;

internal enum ServerState
{
    Stopped,
    Starting,
    Running,
    Stopping,
    Faulted
}

internal static class ServerRuntime
{
    private static readonly object Sync = new();
    private static ServerState _state = ServerState.Stopped;
    private static string _detail = "Stopped";
    private static string _lastError = string.Empty;
    private static int _port = ServerPaths.DefaultPort;

    public static event Action? Changed;

    public static ServerState State
    {
        get
        {
            lock (Sync)
            {
                return _state;
            }
        }
    }

    public static string Detail
    {
        get
        {
            lock (Sync)
            {
                return _detail;
            }
        }
    }

    public static string LastError
    {
        get
        {
            lock (Sync)
            {
                return _lastError;
            }
        }
    }

    public static int Port
    {
        get
        {
            lock (Sync)
            {
                return _port;
            }
        }
    }

    public static void Update(ServerState state, string detail, int? port = null)
    {
        lock (Sync)
        {
            _state = state;
            _detail = detail;
            if (port.HasValue && port.Value is > 0 and <= 65535)
            {
                _port = port.Value;
            }

            if (state == ServerState.Faulted)
            {
                _lastError = detail;
            }
            else if (state is ServerState.Starting or ServerState.Running or ServerState.Stopped)
            {
                _lastError = string.Empty;
            }
        }

        Changed?.Invoke();
    }
}
