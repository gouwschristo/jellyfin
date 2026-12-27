using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Provider;
using Android.Text;
using Android.Util;
using Android.Views;
using Android.Widget;
using ClipboardManager = Android.Content.ClipboardManager;
using Environment = System.Environment;

#pragma warning disable CA2213 // Android views are owned by the activity window.

namespace Jellyfin.Server.Android;

[Activity(
    Label = "@string/app_name",
    MainLauncher = true,
    ScreenOrientation = ScreenOrientation.Unspecified)]
public sealed class MainActivity : Activity
{
    private const int NotificationPermissionRequestCode = 100;
    private const int LocalNetworkPermissionRequestCode = 101;
    private const string LocalNetworkPermission = "android.permission.ACCESS_LOCAL_NETWORK";

    private static readonly Color BackgroundColor = Color.ParseColor("#0F1418");
    private static readonly Color SurfaceColor = Color.ParseColor("#171E24");
    private static readonly Color TextPrimaryColor = Color.ParseColor("#E6EDF3");
    private static readonly Color TextSecondaryColor = Color.ParseColor("#8B98A5");
    private static readonly Color SuccessColor = Color.ParseColor("#4ADE80");
    private static readonly Color WarningColor = Color.ParseColor("#FBBF24");
    private static readonly Color ErrorColor = Color.ParseColor("#F87171");

    private readonly Handler _handler = new(Looper.MainLooper!);
    private TextView _statusText = null!;
    private TextView _detailText = null!;
    private TextView _urlText = null!;
    private TextView _storageText = null!;
    private TextView _batteryText = null!;
    private TextView _networkText = null!;
    private TextView _logText = null!;
    private EditText _portEdit = null!;
    private Button _startButton = null!;
    private Button _stopButton = null!;
    private Button _openButton = null!;
    private Button _copyUrlButton = null!;
    private int _tickCount;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        BuildUi();
        if (OperatingSystem.IsAndroidVersionAtLeast(33)
            && CheckSelfPermission(global::Android.Manifest.Permission.PostNotifications) != Permission.Granted)
        {
            RequestPermissions([global::Android.Manifest.Permission.PostNotifications], NotificationPermissionRequestCode);
        }

        if (OperatingSystem.IsAndroidVersionAtLeast(37)
            && CheckSelfPermission(LocalNetworkPermission) != Permission.Granted)
        {
            RequestPermissions([LocalNetworkPermission], LocalNetworkPermissionRequestCode);
        }
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode != LocalNetworkPermissionRequestCode)
        {
            return;
        }

        var granted = OperatingSystem.IsAndroidVersionAtLeast(37)
            && CheckSelfPermission(LocalNetworkPermission) == Permission.Granted;
        Toast.MakeText(this, granted ? "Local network access granted." : "Local network access denied.", ToastLength.Short)?.Show();
        UpdateUi();
        if (granted)
        {
            NotifySmbChanged();
        }
    }

    protected override void OnResume()
    {
        base.OnResume();
        UpdateUi();
        _handler.PostDelayed(Tick, 1000);
    }

    protected override void OnPause()
    {
        _handler.RemoveCallbacks(Tick);
        base.OnPause();
    }

    protected override void OnDestroy()
    {
        _handler.RemoveCallbacks(Tick);
        _handler.Dispose();
        base.OnDestroy();
    }

    private void Tick()
    {
        _tickCount++;
        UpdateUi();
        if (_tickCount % 2 == 0)
        {
            UpdateLogs();
        }

        _handler.PostDelayed(Tick, 1000);
    }

    private void BuildUi()
    {
        var scrollView = new ScrollView(this);
        var root = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical
        };
        root.SetPadding(Dp(20), Dp(20), Dp(20), Dp(24));
        root.SetBackgroundColor(BackgroundColor);
        scrollView.AddView(root);
        SetContentView(scrollView);

        var title = new TextView(this)
        {
            Text = GetString(Resource.String.app_name),
            TextSize = 26
        };
        title.SetTextColor(TextPrimaryColor);
        title.SetTypeface(null, TypefaceStyle.Bold);
        root.AddView(title);

        var subtitle = new TextView(this)
        {
            Text = "Embedded Jellyfin media server",
            TextSize = 14
        };
        subtitle.SetTextColor(TextSecondaryColor);
        root.AddView(subtitle);

        AddSpacer(root, 18);

        _statusText = new TextView(this)
        {
            TextSize = 20
        };
        _statusText.SetTypeface(null, TypefaceStyle.Bold);
        root.AddView(_statusText);

        _detailText = new TextView(this)
        {
            TextSize = 14
        };
        _detailText.SetTextColor(TextSecondaryColor);
        root.AddView(_detailText);

        AddSpacer(root, 12);

        var portRow = new LinearLayout(this)
        {
            Orientation = Orientation.Horizontal
        };
        var portLabel = new TextView(this)
        {
            Text = "HTTP port"
        };
        portLabel.SetTextColor(TextPrimaryColor);
        portLabel.Gravity = GravityFlags.CenterVertical;
        portRow.AddView(portLabel);

        _portEdit = new EditText(this)
        {
            InputType = InputTypes.ClassNumber
        };
        _portEdit.SetSingleLine(true);
        _portEdit.SetText(ServerConfig.ReadPort(this).ToString(System.Globalization.CultureInfo.InvariantCulture), TextView.BufferType.Editable);
        var portLayout = new LinearLayout.LayoutParams(Dp(96), ViewGroup.LayoutParams.WrapContent)
        {
            LeftMargin = Dp(16)
        };
        portRow.AddView(_portEdit, portLayout);
        root.AddView(portRow);

        AddSpacer(root, 14);

        _startButton = AddButton(root, "Start server", StartServer);
        _stopButton = AddButton(root, "Stop server", StopServer);
        _openButton = AddButton(root, "Open web UI", OpenWebUi);
        _copyUrlButton = AddButton(root, "Copy server URL", CopyServerUrl);
        AddButton(root, "Grant storage access", OpenStorageSettings);
        AddButton(root, "Battery optimization settings", OpenBatterySettings);
        if (OperatingSystem.IsAndroidVersionAtLeast(37))
        {
            AddButton(root, "Grant local network access", RequestLocalNetworkAccess);
        }

        AddButton(root, "SMB / network shares", ShowSmbDialog);

        AddSpacer(root, 12);

        _urlText = new TextView(this)
        {
            TextSize = 14
        };
        _urlText.SetTextColor(TextPrimaryColor);
        _urlText.SetTextIsSelectable(true);
        root.AddView(_urlText);

        AddSpacer(root, 10);

        _storageText = new TextView(this)
        {
            TextSize = 13
        };
        root.AddView(_storageText);

        _batteryText = new TextView(this)
        {
            TextSize = 13
        };
        root.AddView(_batteryText);

        _networkText = new TextView(this)
        {
            TextSize = 13
        };
        root.AddView(_networkText);

        AddSpacer(root, 18);

        var logTitle = new TextView(this)
        {
            Text = "Server log",
            TextSize = 16
        };
        logTitle.SetTypeface(null, TypefaceStyle.Bold);
        logTitle.SetTextColor(TextPrimaryColor);
        root.AddView(logTitle);

        _logText = new TextView(this)
        {
            TextSize = 10,
            Typeface = Typeface.Monospace
        };
        _logText.SetTextColor(TextPrimaryColor);
        _logText.SetTextIsSelectable(true);
        _logText.SetBackgroundColor(SurfaceColor);
        _logText.SetPadding(Dp(10), Dp(10), Dp(10), Dp(10));
        root.AddView(_logText);

        UpdateUi();
        UpdateLogs();
    }

    private void StartServer()
    {
        if (!int.TryParse(_portEdit.Text, out var port) || port is < 1024 or > 65535)
        {
            Toast.MakeText(this, "Enter a port between 1024 and 65535.", ToastLength.Short)?.Show();
            return;
        }

        try
        {
            ServerConfig.WritePort(this, port);
            ServerRuntime.Update(ServerState.Starting, "Starting server...", port);
            var intent = new Intent(this, typeof(JellyfinServerService));
            intent.SetAction(JellyfinServerService.ActionStart);
            StartForegroundService(intent);
            UpdateUi();
        }
        catch (Exception ex)
        {
            ServerRuntime.Update(ServerState.Faulted, ex.Message, port);
            UpdateUi();
        }
    }

    private void StopServer()
    {
        var intent = new Intent(this, typeof(JellyfinServerService));
        intent.SetAction(JellyfinServerService.ActionStop);
        StartService(intent);
        UpdateUi();
    }

    private void OpenWebUi()
    {
        if (ServerRuntime.State != ServerState.Running)
        {
            Toast.MakeText(this, "Start the server first.", ToastLength.Short)?.Show();
            return;
        }

        var url = $"http://127.0.0.1:{ServerRuntime.Port}/web/";
        try
        {
            StartActivity(new Intent(Intent.ActionView, global::Android.Net.Uri.Parse(url)));
        }
        catch (Exception)
        {
            Toast.MakeText(this, "No browser is available.", ToastLength.Short)?.Show();
        }
    }

    private void CopyServerUrl()
    {
        var url = GetCurrentUrl();
        CopyToClipboard("Jellyfin Server URL", url);
        Toast.MakeText(this, "Copied " + url, ToastLength.Short)?.Show();
    }

    private void CopyToClipboard(string label, string value)
    {
        var clipboard = (ClipboardManager?)GetSystemService(ClipboardService);
        if (clipboard is not null)
        {
            clipboard.PrimaryClip = ClipData.NewPlainText(label, value);
        }
    }

    private void ShowSmbDialog()
    {
        var configuration = SmbConfigStore.Load(this);
        var layout = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical
        };
        layout.SetPadding(Dp(20), Dp(12), Dp(20), Dp(4));

        var libraryPath = ServerPaths.SmbLibrary(this);
        var note = new TextView(this)
        {
            Text = "Add SMB shares below. Jellyfin reads them through a local gateway that writes .strm entries.\n\n"
                   + "Add this folder as a library in the Jellyfin web UI:\n" + libraryPath
                   + "\n\nEnable real-time monitoring on the library to pick up changes automatically.",
            TextSize = 12
        };
        note.SetTextIsSelectable(true);
        layout.AddView(note);

        var copyPathButton = new Button(this)
        {
            Text = "Copy library folder path"
        };
        copyPathButton.Click += (_, _) =>
        {
            CopyToClipboard("Jellyfin SMB library folder", libraryPath);
            Toast.MakeText(this, "Copied SMB library folder path.", ToastLength.Short)?.Show();
        };
        layout.AddView(copyPathButton);

        if (configuration.Shares.Count == 0)
        {
            var empty = new TextView(this)
            {
                Text = "No SMB shares configured."
            };
            layout.AddView(empty);
        }
        else
        {
            foreach (var share in configuration.Shares.ToList())
            {
                var row = new LinearLayout(this)
                {
                    Orientation = Orientation.Horizontal
                };
                var label = new TextView(this)
                {
                    Text = share.DisplayName
                };
                label.Gravity = GravityFlags.CenterVertical;
                row.AddView(label, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

                var removeButton = new Button(this)
                {
                    Text = "Remove"
                };
                removeButton.Click += (_, _) =>
                {
                    var current = SmbConfigStore.Load(this);
                    current.Shares.RemoveAll(item => string.Equals(item.Id, share.Id, StringComparison.Ordinal));
                    SmbConfigStore.Save(this, current);
                    NotifySmbChanged();
                    ShowSmbDialog();
                };
                row.AddView(removeButton);
                layout.AddView(row);
            }
        }

        var scrollView = new ScrollView(this);
        scrollView.AddView(layout);
        var builder = new AlertDialog.Builder(this);
        builder.SetTitle("SMB shares");
        builder.SetView(scrollView);
        builder.SetPositiveButton("Add share", (_, _) => ShowAddSmbShareDialog());
        builder.SetNegativeButton("Close", (_, _) => { });
        builder.Show();
    }

    private void ShowAddSmbShareDialog()
    {
        var layout = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical
        };
        layout.SetPadding(Dp(20), Dp(12), Dp(20), Dp(4));

        var nameField = CreateDialogField(layout, "Display name", string.Empty, InputTypes.ClassText);
        var hostField = CreateDialogField(layout, "Server address (host or IP)", string.Empty, InputTypes.ClassText | InputTypes.TextVariationUri);
        var shareField = CreateDialogField(layout, "Share name", string.Empty, InputTypes.ClassText);
        var domainField = CreateDialogField(layout, "Domain (optional)", "WORKGROUP", InputTypes.ClassText);
        var userField = CreateDialogField(layout, "Username (optional)", string.Empty, InputTypes.ClassText);
        var passwordField = CreateDialogField(layout, "Password (optional)", string.Empty, InputTypes.ClassText | InputTypes.TextVariationPassword);

        var builder = new AlertDialog.Builder(this);
        builder.SetTitle("Add SMB share");
        builder.SetView(layout);
        builder.SetPositiveButton("Add", (_, _) =>
            {
                var host = hostField.Text?.Trim() ?? string.Empty;
                var shareName = shareField.Text?.Trim() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(shareName))
                {
                    Toast.MakeText(this, "Server address and share name are required.", ToastLength.Long)?.Show();
                    return;
                }

                var configuration = SmbConfigStore.Load(this);
                var share = new SmbShare
                {
                    Id = Guid.NewGuid().ToString("N")[..8],
                    Name = nameField.Text?.Trim() ?? string.Empty,
                    Host = host,
                    Share = shareName,
                    Domain = domainField.Text?.Trim() ?? string.Empty,
                    Username = userField.Text?.Trim() ?? string.Empty,
                    Password = passwordField.Text ?? string.Empty
                };
                configuration.Shares.Add(share);
                SmbConfigStore.Save(this, configuration);
                NotifySmbChanged();
                Toast.MakeText(this, "SMB share saved.", ToastLength.Short)?.Show();
            });
        builder.SetNegativeButton("Cancel", (_, _) => { });
        builder.Show();
    }

    private EditText CreateDialogField(LinearLayout parent, string hint, string value, InputTypes inputType)
    {
        var field = new EditText(this)
        {
            Hint = hint,
            InputType = inputType
        };
        field.SetSingleLine(true);
        field.SetText(value, TextView.BufferType.Editable);
        parent.AddView(field);
        return field;
    }

    private void NotifySmbChanged()
    {
        if (ServerRuntime.State != ServerState.Running)
        {
            return;
        }

        var intent = new Intent(this, typeof(JellyfinServerService));
        intent.SetAction(JellyfinServerService.ActionSyncSmb);
        StartService(intent);
        ServerRuntime.Update(ServerState.Running, "Syncing network shares...", ServerRuntime.Port);
    }

    private void OpenStorageSettings()
    {
        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(30) && !global::Android.OS.Environment.IsExternalStorageManager)
            {
                var intent = new Intent(Settings.ActionManageAppAllFilesAccessPermission);
                intent.SetData(global::Android.Net.Uri.Parse("package:" + PackageName));
                StartActivity(intent);
            }
            else
            {
                StartActivity(new Intent(Settings.ActionManageAllFilesAccessPermission));
            }
        }
        catch (Exception)
        {
            try
            {
                StartActivity(new Intent(Settings.ActionManageAllFilesAccessPermission));
            }
            catch (Exception ex)
            {
                Toast.MakeText(this, "Unable to open storage settings: " + ex.Message, ToastLength.Long)?.Show();
            }
        }
    }

    private void OpenBatterySettings()
    {
        try
        {
            var powerManager = (PowerManager?)GetSystemService(PowerService);
            if (powerManager is not null && !powerManager.IsIgnoringBatteryOptimizations(PackageName!))
            {
                var intent = new Intent(Settings.ActionRequestIgnoreBatteryOptimizations);
                intent.SetData(global::Android.Net.Uri.Parse("package:" + PackageName));
                StartActivity(intent);
            }
            else
            {
                StartActivity(new Intent(Settings.ActionIgnoreBatteryOptimizationSettings));
            }
        }
        catch (Exception)
        {
            try
            {
                StartActivity(new Intent(Settings.ActionIgnoreBatteryOptimizationSettings));
            }
            catch (Exception ex)
            {
                Toast.MakeText(this, "Unable to open battery settings: " + ex.Message, ToastLength.Long)?.Show();
            }
        }
    }

    private void UpdateUi()
    {
        var state = ServerRuntime.State;
        var port = ServerRuntime.Port;
        var detail = ServerRuntime.Detail;

        _statusText.Text = state switch
        {
            ServerState.Running => "Running",
            ServerState.Starting => "Starting",
            ServerState.Stopping => "Stopping",
            ServerState.Faulted => "Error",
            _ => "Stopped"
        };
        _statusText.SetTextColor(state switch
        {
            ServerState.Running => SuccessColor,
            ServerState.Faulted => ErrorColor,
            ServerState.Starting or ServerState.Stopping => WarningColor,
            _ => TextSecondaryColor
        });
        _detailText.Text = string.Equals(detail, _statusText.Text, StringComparison.OrdinalIgnoreCase) ? string.Empty : detail;

        var busy = state is ServerState.Starting or ServerState.Running or ServerState.Stopping;
        _startButton.Enabled = !busy;
        _stopButton.Enabled = state is ServerState.Starting or ServerState.Running or ServerState.Stopping;
        _openButton.Enabled = state == ServerState.Running;
        _portEdit.Enabled = state is ServerState.Stopped or ServerState.Faulted;

        if (_portEdit.Enabled && !_portEdit.IsFocused && !int.TryParse(_portEdit.Text, out _))
        {
            _portEdit.SetText(port.ToString(System.Globalization.CultureInfo.InvariantCulture), TextView.BufferType.Editable);
        }

        _urlText.Text = BuildUrlText(port);

        var storageGranted = OperatingSystem.IsAndroidVersionAtLeast(30) && global::Android.OS.Environment.IsExternalStorageManager;
        _storageText.Text = storageGranted
            ? "Storage access: all files access granted"
            : "Storage access: not granted. Library files outside app storage will not be readable.";
        _storageText.SetTextColor(storageGranted ? SuccessColor : WarningColor);

        var powerManager = (PowerManager?)GetSystemService(PowerService);
        var batteryUnrestricted = powerManager is not null && powerManager.IsIgnoringBatteryOptimizations(PackageName!);
        _batteryText.Text = batteryUnrestricted
            ? "Battery optimization: unrestricted"
            : "Battery optimization: active (server may be paused while idle)";
        _batteryText.SetTextColor(batteryUnrestricted ? SuccessColor : WarningColor);

        if (OperatingSystem.IsAndroidVersionAtLeast(37))
        {
            var networkGranted = CheckSelfPermission(LocalNetworkPermission) == Permission.Granted;
            _networkText.Text = networkGranted
                ? "Local network access: granted"
                : "Local network access: not granted. SMB shares and LAN access will not work.";
            _networkText.SetTextColor(networkGranted ? SuccessColor : WarningColor);
            _networkText.Visibility = ViewStates.Visible;
        }
        else
        {
            _networkText.Visibility = ViewStates.Gone;
        }
    }

    private void RequestLocalNetworkAccess()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(37))
        {
            return;
        }

        if (CheckSelfPermission(LocalNetworkPermission) == Permission.Granted)
        {
            Toast.MakeText(this, "Local network access is already granted.", ToastLength.Short)?.Show();
            return;
        }

        RequestPermissions([LocalNetworkPermission], LocalNetworkPermissionRequestCode);
    }

    private void UpdateLogs()
    {
        var text = ReadLogTail(ServerPaths.Log(this));
        if (!string.Equals(_logText.Text, text, StringComparison.Ordinal))
        {
            _logText.Text = text;
        }
    }

    private string BuildUrlText(int port)
    {
        var localUrl = $"http://127.0.0.1:{port}/web/";
        var lanUrls = NetworkHelper.GetLanAddresses()
            .Select(address => $"http://{address}:{port}/web/")
            .ToList();
        if (lanUrls.Count == 0)
        {
            return "Device: " + localUrl;
        }

        return "Device: " + localUrl + "\nLAN: " + string.Join("\nLAN: ", lanUrls);
    }

    private string GetCurrentUrl()
    {
        var port = ServerRuntime.Port;
        var lanAddresses = NetworkHelper.GetLanAddresses();
        var host = lanAddresses.Count > 0 ? lanAddresses[0] : "127.0.0.1";
        return $"http://{host}:{port}/web/";
    }

    private static string ReadLogTail(string logDirectory, int maxLines = 100)
    {
        try
        {
            if (!Directory.Exists(logDirectory))
            {
                return "No log yet.";
            }

            var logFile = Directory.EnumerateFiles(logDirectory)
                .Select(path => new FileInfo(path))
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .FirstOrDefault();
            if (logFile is null)
            {
                return "No log yet.";
            }

            using var stream = new FileStream(logFile.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            const int MaxBytes = 128 * 1024;
            var start = Math.Max(0, stream.Length - MaxBytes);
            stream.Seek(start, SeekOrigin.Begin);
            using var reader = new StreamReader(stream, System.Text.Encoding.UTF8);
            var text = reader.ReadToEnd();
            var lines = text.Split('\n');
            if (start > 0 && lines.Length > 1)
            {
                lines = lines[1..];
            }

            return string.Join('\n', lines.TakeLast(maxLines)).TrimEnd();
        }
        catch (Exception ex)
        {
            return "Unable to read log: " + ex.Message;
        }
    }

    private Button AddButton(LinearLayout parent, string text, Action onClick)
    {
        var button = new Button(this)
        {
            Text = text
        };
        button.Click += (_, _) => onClick();
        var layout = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(48))
        {
            TopMargin = Dp(6),
            BottomMargin = Dp(6)
        };
        parent.AddView(button, layout);
        return button;
    }

    private void AddSpacer(LinearLayout parent, int dp)
    {
        parent.AddView(new View(this), new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(dp)));
    }

    private int Dp(int value) => (int)Math.Round(value * Resources!.DisplayMetrics!.Density);
}
