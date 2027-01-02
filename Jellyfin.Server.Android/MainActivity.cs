using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Provider;
using Android.Text;
using Android.Views;
using Android.Views.InputMethods;
using Android.Widget;
using ClipboardManager = Android.Content.ClipboardManager;

#pragma warning disable CA2213 // Android views are owned by the activity window.

namespace Jellyfin.Server.Android;

[Activity(
    Label = "@string/app_name",
    MainLauncher = true,
    LaunchMode = LaunchMode.SingleTop,
    ScreenOrientation = ScreenOrientation.Unspecified)]
public sealed class MainActivity : Activity
{
    private const int StartupPermissionsRequestCode = 100;
    private const int LocalNetworkPermissionRequestCode = 101;
    private const int NotificationPermissionRequestCode = 102;
    private const int TwoColumnWidthDp = 840;
    private const int MaxContentWidthDp = 1200;
    private const string LocalNetworkPermission = "android.permission.ACCESS_LOCAL_NETWORK";
    private const string LogExpandedKey = "logExpanded";

    private readonly Handler _handler = new(Looper.MainLooper!);
    private readonly List<PermissionRow> _permissionRows = [];
    private Ui _ui = null!;
    private View _statusDot = null!;
    private TextView _statusText = null!;
    private TextView _detailText = null!;
    private ProgressBar _progress = null!;
    private View _addressRow = null!;
    private TextView _addressText = null!;
    private TextView _otherAddressText = null!;
    private Button _serverButton = null!;
    private Button _openButton = null!;
    private TextView _portText = null!;
    private View _portRow = null!;
    private LinearLayout _shareList = null!;
    private View _syncButton = null!;
    private TextView _logText = null!;
    private View _logPanel = null!;
    private ImageView _logChevron = null!;
    private ServerState? _shownState;
    private string? _shownShares;
    private bool _logExpanded;
    private bool _isResumed;
    private int _tickCount;
    private int _configuredPort;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        _ui = new Ui(this);
        _logExpanded = savedInstanceState?.GetBoolean(LogExpandedKey) ?? false;
        BuildUi();

        // Android rejects a permission request while another one is pending, so ask for everything at once.
        var missingPermissions = new List<string>();
        if (OperatingSystem.IsAndroidVersionAtLeast(33) && !HasNotificationPermission())
        {
            missingPermissions.Add(global::Android.Manifest.Permission.PostNotifications);
        }

        if (!HasLocalNetworkPermission())
        {
            missingPermissions.Add(LocalNetworkPermission);
        }

        if (missingPermissions.Count > 0 && savedInstanceState is null)
        {
            RequestPermissions([.. missingPermissions], StartupPermissionsRequestCode);
        }
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        UpdateUi();
        if (permissions.Contains(LocalNetworkPermission, StringComparer.Ordinal) && HasLocalNetworkPermission())
        {
            SyncShares();
        }
        else if (requestCode != StartupPermissionsRequestCode && grantResults.Contains(Permission.Denied))
        {
            // Android stops showing the prompt after repeated denials, so offer the settings page instead.
            OpenAppSettings();
        }
    }

    protected override void OnSaveInstanceState(Bundle outState)
    {
        base.OnSaveInstanceState(outState);
        outState.PutBoolean(LogExpandedKey, _logExpanded);
    }

    protected override void OnResume()
    {
        base.OnResume();
        _isResumed = true;
        _configuredPort = ServerConfig.ReadPort(this);
        ServerRuntime.Changed += OnRuntimeChanged;
        Tick();
    }

    protected override void OnPause()
    {
        _isResumed = false;
        ServerRuntime.Changed -= OnRuntimeChanged;
        _handler.RemoveCallbacks(Tick);
        base.OnPause();
    }

    private void OnRuntimeChanged()
        => RunOnUiThread(() =>
        {
            if (_isResumed)
            {
                UpdateUi();
            }
        });

    private void Tick()
    {
        UpdateUi();
        if (_logExpanded && _tickCount++ % 2 == 0)
        {
            UpdateLogs();
        }

        _handler.PostDelayed(Tick, 1000);
    }

    private void BuildUi()
    {
        var widthDp = Resources!.Configuration!.ScreenWidthDp;
        var gap = _ui.Dp(16);

        var content = _ui.Column();
        content.AddView(BuildHeader(), Ui.Fill());

        if (widthDp >= TwoColumnWidthDp)
        {
            var columns = new LinearLayout(this) { Orientation = Orientation.Horizontal, BaselineAligned = false };
            var left = _ui.Column();
            left.AddView(BuildStatusCard(), Ui.Fill());
            left.AddView(BuildPermissionsCard(), Ui.Fill(gap));
            var right = _ui.Column();
            right.AddView(BuildSharesCard(), Ui.Fill());
            right.AddView(BuildSettingsCard(), Ui.Fill(gap));
            columns.AddView(left, Ui.Weighted());
            columns.AddView(right, Ui.Weighted(gap));
            content.AddView(columns, Ui.Fill(gap));
        }
        else
        {
            content.AddView(BuildStatusCard(), Ui.Fill(gap));
            content.AddView(BuildSharesCard(), Ui.Fill(gap));
            content.AddView(BuildPermissionsCard(), Ui.Fill(gap));
            content.AddView(BuildSettingsCard(), Ui.Fill(gap));
        }

        content.AddView(BuildLogCard(), Ui.Fill(gap));

        // Keep lines readable on very wide screens.
        var maxWidth = _ui.Dp(MaxContentWidthDp);
        var width = _ui.Dp(widthDp) > maxWidth ? maxWidth : ViewGroup.LayoutParams.MatchParent;
        var holder = new FrameLayout(this);
        holder.AddView(content, new FrameLayout.LayoutParams(width, ViewGroup.LayoutParams.WrapContent, GravityFlags.CenterHorizontal));

        var scrollView = new ScrollView(this) { FillViewport = true };
        scrollView.SetBackgroundColor(Ui.Background);
        scrollView.VerticalScrollBarEnabled = false;
        scrollView.AddView(holder);

        // The app draws behind the system bars, so keep the content clear of them.
        var root = new FrameLayout(this);
        root.SetBackgroundColor(Ui.Background);
        root.AddView(scrollView);
        root.SetOnApplyWindowInsetsListener(new InsetsPadding(_ui.Dp(widthDp >= 600 ? 24 : 16)));
        if (!OperatingSystem.IsAndroidVersionAtLeast(35))
        {
            // Later versions always draw behind the system bars.
            Window!.SetDecorFitsSystemWindows(false);
        }

        SetContentView(root);
    }

    private LinearLayout BuildHeader()
    {
        var header = _ui.Row();
        header.SetPadding(_ui.Dp(4), _ui.Dp(4), 0, _ui.Dp(4));
        var logo = new ImageView(this)
        {
            LayoutParameters = new LinearLayout.LayoutParams(_ui.Dp(40), _ui.Dp(40)),
            ImportantForAccessibility = ImportantForAccessibility.No
        };
        logo.SetImageResource(Resource.Mipmap.ic_launcher);
        header.AddView(logo);
        var title = _ui.Text(GetString(Resource.String.app_name), 22, Ui.TextPrimary, medium: true);
        title.AccessibilityHeading = true;
        header.AddView(title, Ui.Weighted(_ui.Dp(12)));
        return header;
    }

    private LinearLayout BuildStatusCard()
    {
        var card = _ui.CardColumn();

        var statusRow = _ui.Row();
        _statusDot = new View(this) { LayoutParameters = new LinearLayout.LayoutParams(_ui.Dp(12), _ui.Dp(12)) };
        statusRow.AddView(_statusDot);
        _statusText = _ui.Text(string.Empty, 28, Ui.TextPrimary, medium: true);
        _statusText.AccessibilityLiveRegion = AccessibilityLiveRegion.Polite;
        statusRow.AddView(_statusText, Ui.Weighted(_ui.Dp(12)));
        card.AddView(statusRow, Ui.Fill());

        _detailText = _ui.Text(string.Empty, 15, Ui.TextSecondary);
        card.AddView(_detailText, Ui.Fill(_ui.Dp(6)));

        _progress = new ProgressBar(this, null, global::Android.Resource.Attribute.ProgressBarStyleHorizontal) { Indeterminate = true };
        card.AddView(_progress, Ui.Fill(_ui.Dp(8)));

        var address = _ui.Row();
        address.SetPadding(_ui.Dp(16), _ui.Dp(6), _ui.Dp(4), _ui.Dp(6));
        address.Background = _ui.Rounded(Ui.Background, 16);
        var addressTexts = _ui.Column();
        addressTexts.AddView(_ui.Text("Connect your devices to", 12, Ui.TextSecondary));
        _addressText = _ui.Text(string.Empty, 17, Ui.TextPrimary, medium: true);
        _addressText.SetTextIsSelectable(true);
        addressTexts.AddView(_addressText);
        _otherAddressText = _ui.Text(string.Empty, 12, Ui.TextSecondary);
        addressTexts.AddView(_otherAddressText);
        address.AddView(addressTexts, Ui.Weighted());
        address.AddView(_ui.IconButton(Resource.Drawable.ic_copy, "Copy server address", CopyServerUrl));
        _addressRow = address;
        card.AddView(address, Ui.Fill(_ui.Dp(16)));

        var actions = _ui.Row();
        _serverButton = _ui.Button("Start server", Resource.Drawable.ic_stat_jellyfin, Ui.ButtonKind.Primary, ToggleServer);
        actions.AddView(_serverButton, Ui.Weighted());
        _openButton = _ui.Button("Open Jellyfin", Resource.Drawable.ic_open, Ui.ButtonKind.Primary, OpenWebUi);
        actions.AddView(_openButton, Ui.Weighted(_ui.Dp(12)));
        card.AddView(actions, Ui.Fill(_ui.Dp(20)));
        return card;
    }

    private LinearLayout BuildPermissionsCard()
    {
        var card = _ui.CardColumn();
        card.AddView(CardTitle("Permissions"), Ui.Fill());
        AddPermission(
            card,
            Resource.Drawable.ic_folder,
            "Storage",
            "Can read media on this device",
            "Needed to read media on this device",
            static () => global::Android.OS.Environment.IsExternalStorageManager,
            OpenStorageSettings);
        AddPermission(
            card,
            Resource.Drawable.ic_battery,
            "Background use",
            "Keeps running with the screen off",
            "Android may pause the server with the screen off",
            IsBatteryUnrestricted,
            OpenBatterySettings);
        if (OperatingSystem.IsAndroidVersionAtLeast(37))
        {
            AddPermission(
                card,
                Resource.Drawable.ic_wifi,
                "Local network",
                "Other devices and network shares can connect",
                "Needed for other devices and network shares",
                HasLocalNetworkPermission,
                RequestLocalNetworkAccess);
        }

        if (OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            AddPermission(
                card,
                Resource.Drawable.ic_bell,
                "Notifications",
                "Shows the server status",
                "Shows the server status and a Stop button",
                HasNotificationPermission,
                RequestNotifications);
        }

        return card;
    }

    private void AddPermission(LinearLayout card, int icon, string title, string grantedText, string missingText, Func<bool> isGranted, Action request)
    {
        var (row, subtitle) = ListRow(icon, title, missingText);
        var check = _ui.Icon(Resource.Drawable.ic_check, Ui.Success);
        check.ImportantForAccessibility = ImportantForAccessibility.Yes;
        check.ContentDescription = "Allowed";
        row.AddView(check);
        var allow = _ui.Button("Allow", Resource.Drawable.ic_add, Ui.ButtonKind.Tonal, request);
        allow.Text = "Allow";
        row.AddView(allow);
        card.AddView(row, Ui.Fill(_ui.Dp(8)));
        _permissionRows.Add(new PermissionRow(subtitle, check, allow, grantedText, missingText, isGranted));
    }

    private LinearLayout BuildSharesCard()
    {
        var card = _ui.CardColumn();
        var title = _ui.Row();
        title.AddView(CardTitle("Network shares"), Ui.Weighted());
        _syncButton = _ui.IconButton(Resource.Drawable.ic_sync, "Sync shares now", () =>
        {
            SyncShares();
            Toast.MakeText(this, "Syncing network shares.", ToastLength.Short)?.Show();
        });
        title.AddView(_syncButton);
        card.AddView(title, Ui.Fill());

        _shareList = _ui.Column();
        card.AddView(_shareList, Ui.Fill());
        card.AddView(
            _ui.Button("Add network share", Resource.Drawable.ic_add, Ui.ButtonKind.Tonal, () => ShowShareDialog(null)),
            Ui.Fill(_ui.Dp(12)));
        return card;
    }

    private LinearLayout BuildSettingsCard()
    {
        var card = _ui.CardColumn();
        card.AddView(CardTitle("Settings"), Ui.Fill());
        var (row, value) = ListRow(Resource.Drawable.ic_port, "HTTP port", string.Empty);
        _portText = value;
        row.Background = Ui.Rippled(null, _ui.Rounded(Color.White, 12));
        row.Click += (_, _) => ShowPortDialog();
        _portRow = row;
        card.AddView(row, Ui.Fill(_ui.Dp(8)));
        return card;
    }

    private LinearLayout BuildLogCard()
    {
        var card = _ui.CardColumn();
        var header = _ui.Row();
        header.SetMinimumHeight(_ui.Dp(48));
        header.Background = Ui.Rippled(null, _ui.Rounded(Color.White, 12));
        header.AddView(_ui.Icon(Resource.Drawable.ic_log, Ui.TextSecondary));
        header.AddView(CardTitle("Server log"), Ui.Weighted(_ui.Dp(16)));
        _logChevron = _ui.Icon(Resource.Drawable.ic_expand, Ui.TextSecondary);
        header.AddView(_logChevron);
        header.Click += (_, _) =>
        {
            _logExpanded = !_logExpanded;
            ShowLog();
        };
        card.AddView(header, Ui.Fill());

        var panel = _ui.Column();
        _logText = _ui.Text(string.Empty, 11, Ui.TextSecondary);
        _logText.Typeface = Typeface.Monospace;
        _logText.SetTextIsSelectable(true);
        _logText.SetPadding(_ui.Dp(14), _ui.Dp(14), _ui.Dp(14), _ui.Dp(14));
        _logText.Background = _ui.Rounded(Ui.Background, 16);
        panel.AddView(_logText, Ui.Fill(_ui.Dp(8)));
        panel.AddView(
            _ui.Button("Copy log", Resource.Drawable.ic_copy, Ui.ButtonKind.Text, () => Copy("Jellyfin Server log", _logText.Text ?? string.Empty, "Log copied.")),
            new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { TopMargin = _ui.Dp(8) });
        _logPanel = panel;
        card.AddView(panel, Ui.Fill());
        ShowLog();
        return card;
    }

    private TextView CardTitle(string text)
    {
        var title = _ui.Text(text, 17, Ui.TextPrimary, medium: true);
        title.AccessibilityHeading = true;
        return title;
    }

    private (LinearLayout Row, TextView Subtitle) ListRow(int icon, string title, string subtitle)
    {
        var row = _ui.Row();
        row.SetMinimumHeight(_ui.Dp(56));
        row.AddView(_ui.Icon(icon, Ui.TextSecondary));
        var texts = _ui.Column();
        texts.AddView(_ui.Text(title, 15, Ui.TextPrimary));
        var subtitleView = _ui.Text(subtitle, 13, Ui.TextSecondary);
        texts.AddView(subtitleView);
        row.AddView(texts, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f)
        {
            MarginStart = _ui.Dp(16),
            MarginEnd = _ui.Dp(8)
        });
        return (row, subtitleView);
    }

    private void UpdateUi()
    {
        var state = ServerRuntime.State;
        var isOff = state is ServerState.Stopped or ServerState.Faulted;
        var isBusy = state is ServerState.Starting or ServerState.Stopping;
        var port = isOff ? _configuredPort : ServerRuntime.Port;
        if (_shownState != state)
        {
            _shownState = state;
            _statusText.Text = state switch
            {
                ServerState.Running => "Running",
                ServerState.Starting => "Starting",
                ServerState.Stopping => "Stopping",
                ServerState.Faulted => "Something went wrong",
                _ => "Stopped"
            };
            _statusDot.Background = _ui.Rounded(
                state switch
                {
                    ServerState.Running => Ui.Success,
                    ServerState.Faulted => Ui.Error,
                    ServerState.Stopped => Ui.TextSecondary,
                    _ => Ui.Warning
                },
                6);

            // Opening Jellyfin is the main action once the server runs, starting it is before that.
            if (isOff)
            {
                _ui.StyleButton(_serverButton, "Start server", Resource.Drawable.ic_stat_jellyfin, Ui.ButtonKind.Primary);
            }
            else
            {
                _ui.StyleButton(_serverButton, "Stop server", Resource.Drawable.ic_stat_stop, Ui.ButtonKind.Tonal);
            }

            Ui.SetEnabled(_serverButton, state != ServerState.Stopping);
            _openButton.Visibility = state == ServerState.Running ? ViewStates.Visible : ViewStates.Gone;
            _progress.Visibility = isBusy ? ViewStates.Visible : ViewStates.Gone;
            _addressRow.Visibility = state == ServerState.Running ? ViewStates.Visible : ViewStates.Gone;
            Ui.SetEnabled(_syncButton, state == ServerState.Running);
            _portRow.Enabled = isOff;
        }

        SetText(_detailText, state switch
        {
            ServerState.Running => "Ready for your devices",
            ServerState.Stopped => "Start the server to stream your media",
            _ => ServerRuntime.Detail
        });
        SetText(_portText, isOff ? port.ToString(System.Globalization.CultureInfo.InvariantCulture) : $"{port} \u2022 stop the server to change it");

        if (state == ServerState.Running)
        {
            var addresses = NetworkHelper.GetLanAddresses();
            SetText(_addressText, GetServerUrl(addresses, port));
            SetText(_otherAddressText, addresses.Count == 0
                ? "No network connection. Only this device can connect."
                : string.Join("\n", addresses.Skip(1).Select(address => $"or http://{address}:{port}")));
            _otherAddressText.Visibility = addresses.Count == 1 ? ViewStates.Gone : ViewStates.Visible;
        }

        foreach (var row in _permissionRows)
        {
            var granted = row.IsGranted();
            SetText(row.Subtitle, granted ? row.GrantedText : row.MissingText);
            row.Subtitle.SetTextColor(granted ? Ui.TextSecondary : Ui.Warning);
            row.Check.Visibility = granted ? ViewStates.Visible : ViewStates.Gone;
            row.Allow.Visibility = granted ? ViewStates.Gone : ViewStates.Visible;
        }

        UpdateShares();
    }

    private void UpdateShares()
    {
        var shares = SmbConfigStore.Load(this).Shares;
        var isRunning = ServerRuntime.State == ServerState.Running;
        var rows = shares.Select(share => (Share: share, Status: DescribeShare(share, isRunning))).ToList();

        // Rebuilding only on changes keeps an open menu and touch feedback alive.
        var shown = string.Join('\n', rows.Select(row => $"{row.Share.Id}|{row.Share.DisplayName}|{string.Join(',', row.Share.ExcludedFolders)}|{row.Status}"));
        if (string.Equals(shown, _shownShares, StringComparison.Ordinal))
        {
            return;
        }

        _shownShares = shown;
        _syncButton.Visibility = shares.Count > 0 ? ViewStates.Visible : ViewStates.Gone;
        _shareList.RemoveAllViews();
        if (rows.Count == 0)
        {
            _shareList.AddView(
                _ui.Text("Stream media from a NAS or PC on your network. Add a share, then add its folders as libraries in Jellyfin.", 14, Ui.TextSecondary),
                Ui.Fill(_ui.Dp(8)));
            return;
        }

        foreach (var (share, (text, color)) in rows)
        {
            var name = string.IsNullOrWhiteSpace(share.Name) ? share.Share : share.Name;
            var (row, subtitle) = ListRow(Resource.Drawable.ic_server, name, share.ExcludedFolders.Count == 0
                ? $"{share.Host}/{share.Share}"
                : $"{share.Host}/{share.Share} \u2022 skipping {string.Join(", ", share.ExcludedFolders)}");
            var status = _ui.Text(text, 13, color);
            ((LinearLayout)subtitle.Parent!).AddView(status);
            ImageButton menuButton = null!;
            menuButton = _ui.IconButton(Resource.Drawable.ic_more, $"Options for {name}", () => ShowShareMenu(menuButton, share, name));
            row.AddView(menuButton);
            _shareList.AddView(row, Ui.Fill(_ui.Dp(8)));
        }
    }

    private static (string Text, Color Color) DescribeShare(SmbShare share, bool isRunning)
    {
        var status = isRunning ? SmbStatus.Get(share.Id) : null;
        return status switch
        {
            null => (isRunning ? "Waiting to sync" : "Syncs when the server starts", Ui.TextSecondary),
            { State: SmbSyncState.Waiting } => ("Waiting to sync", Ui.TextSecondary),
            { State: SmbSyncState.Syncing, FileCount: 0 } => ("Connecting", Ui.Accent),
            { State: SmbSyncState.Syncing } => ($"Syncing \u2022 {status.FileCount:N0} files found", Ui.Accent),
            { State: SmbSyncState.Failed } => ("Sync failed: " + status.Error, Ui.Error),
            { SkippedFolders: > 0 } => ($"{status.FileCount:N0} files \u2022 {status.SkippedFolders:N0} folders could not be read", Ui.Warning),
            _ => ($"{status.FileCount:N0} files \u2022 synced at {status.FinishedAt:t}", Ui.Success)
        };
    }

    private void ShowShareMenu(View anchor, SmbShare share, string name)
    {
        var menu = new PopupMenu(this, anchor, GravityFlags.End);
        AddMenuItem(menu, "Edit", () => ShowShareDialog(share));
        AddMenuItem(menu, "Copy library folder", () => Copy(
            "Jellyfin library folder",
            System.IO.Path.Combine(ServerPaths.SmbLibrary(this), share.Id),
            "Folder copied. Use it when you add a library in Jellyfin."));
        AddMenuItem(menu, "Remove", () => ConfirmRemoveShare(share, name));
        menu.Show();
    }

    private static void AddMenuItem(PopupMenu menu, string title, Action onClick)
        => menu.Menu!.Add(title)!.SetOnMenuItemClickListener(new MenuItemClick(onClick));

    private void ConfirmRemoveShare(SmbShare share, string name)
        => new AlertDialog.Builder(this)
            .SetTitle($"Remove {name}?")!
            .SetMessage("Its media disappears from your Jellyfin libraries. The files on the share are not touched.")!
            .SetPositiveButton("Remove", (_, _) =>
            {
                var configuration = SmbConfigStore.Load(this);
                configuration.Shares.RemoveAll(item => string.Equals(item.Id, share.Id, StringComparison.Ordinal));
                SmbConfigStore.Save(this, configuration);
                SyncShares();
                UpdateUi();
            })!
            .SetNegativeButton("Cancel", (_, _) => { })!
            .Show();

    private void ShowShareDialog(SmbShare? existing)
    {
        var form = _ui.Column();
        form.SetPadding(_ui.Dp(24), _ui.Dp(8), _ui.Dp(24), _ui.Dp(8));
        var host = AddField(form, "Server", "192.168.0.10 or nas.local", existing?.Host, InputTypes.ClassText | InputTypes.TextVariationUri);
        var shareName = AddField(form, "Share name", "Media", existing?.Share, InputTypes.ClassText | InputTypes.TextFlagNoSuggestions);
        var user = AddField(form, "Username", "Leave empty for guest access", existing?.Username, InputTypes.ClassText | InputTypes.TextFlagNoSuggestions);
        var hasPassword = !string.IsNullOrEmpty(existing?.Password);
        var password = AddField(form, "Password", hasPassword ? "Leave empty to keep the current one" : string.Empty, null, InputTypes.ClassText | InputTypes.TextVariationPassword);
        var domain = AddField(form, "Domain", "WORKGROUP", existing is null ? "WORKGROUP" : existing.Domain, InputTypes.ClassText | InputTypes.TextFlagNoSuggestions);
        var excluded = AddField(form, "Skip folders (optional)", "Music, Photos/Old", existing is null ? null : string.Join(", ", existing.ExcludedFolders), InputTypes.ClassText | InputTypes.TextFlagNoSuggestions);
        var name = AddField(form, "Display name (optional)", "Living room NAS", existing?.Name, InputTypes.ClassText | InputTypes.TextFlagCapSentences);

        var scrollView = new ScrollView(this);
        scrollView.AddView(form);
        var dialog = new AlertDialog.Builder(this)
            .SetTitle(existing is null ? "Add network share" : "Edit network share")!
            .SetView(scrollView)!
            .SetPositiveButton("Save", (_, _) => { })!
            .SetNegativeButton("Cancel", (_, _) => { })!
            .Create()!;
        dialog.Show();

        // Attached after showing the dialog, so that it stays open while something is missing.
        dialog.GetButton((int)DialogButtonType.Positive)!.Click += (_, _) =>
        {
            var (hostValue, shareValue) = (Value(host).Trim('\\', '/'), Value(shareName).Trim('\\', '/'));
            host.Error = hostValue.Length == 0 ? "Enter the server address" : null;
            shareName.Error = shareValue.Length == 0 ? "Enter the share name" : null;
            if (hostValue.Length == 0 || shareValue.Length == 0)
            {
                return;
            }

            var configuration = SmbConfigStore.Load(this);
            var share = configuration.Shares.Find(item => string.Equals(item.Id, existing?.Id, StringComparison.Ordinal));
            if (share is null)
            {
                share = new SmbShare { Id = Guid.NewGuid().ToString("N")[..8] };
                configuration.Shares.Add(share);
            }

            share.Name = Value(name);
            share.Host = hostValue;
            share.Share = shareValue;
            share.Domain = Value(domain);
            share.ExcludedFolders = SmbLinks.ParseFolders(Value(excluded));
            share.Username = Value(user);
            if (share.Username.Length == 0)
            {
                share.Password = string.Empty;
            }
            else if (!string.IsNullOrEmpty(password.Text))
            {
                share.Password = password.Text;
            }

            SmbConfigStore.Save(this, configuration);
            SyncShares();
            UpdateUi();
            dialog.Dismiss();
        };
    }

    private void ShowPortDialog()
    {
        var form = _ui.Column();
        form.SetPadding(_ui.Dp(24), _ui.Dp(8), _ui.Dp(24), _ui.Dp(8));
        var port = AddField(form, "Between 1024 and 65535", "8096", _configuredPort.ToString(System.Globalization.CultureInfo.InvariantCulture), InputTypes.ClassNumber);
        var dialog = new AlertDialog.Builder(this)
            .SetTitle("HTTP port")!
            .SetView(form)!
            .SetPositiveButton("Save", (_, _) => { })!
            .SetNegativeButton("Cancel", (_, _) => { })!
            .Create()!;
        dialog.Show();
        dialog.GetButton((int)DialogButtonType.Positive)!.Click += (_, _) =>
        {
            if (!int.TryParse(Value(port), out var value) || value is < 1024 or > 65535)
            {
                port.Error = "Enter a port between 1024 and 65535";
                return;
            }

            try
            {
                if (value != _configuredPort)
                {
                    ServerConfig.WritePort(this, value);
                    _configuredPort = value;
                }

                UpdateUi();
                dialog.Dismiss();
            }
            catch (Exception ex)
            {
                port.Error = ex.Message;
            }
        };
    }

    private EditText AddField(LinearLayout form, string label, string hint, string? value, InputTypes inputType)
    {
        var labelView = _ui.Text(label, 13, Ui.TextSecondary, medium: true);
        form.AddView(labelView, Ui.Fill(_ui.Dp(12)));
        var field = new EditText(this)
        {
            Id = View.GenerateViewId(),
            Hint = hint,
            InputType = inputType,
            TextSize = 16,
            Background = _ui.Rounded(Ui.Background, 12),
            ImeOptions = ImeAction.Next
        };
        field.SetSingleLine(true);
        field.SetHintTextColor(Color.ParseColor("#7C8594"));
        field.SetPadding(_ui.Dp(14), _ui.Dp(12), _ui.Dp(14), _ui.Dp(12));
        field.SetText(value ?? string.Empty, TextView.BufferType.Editable);
        labelView.LabelFor = field.Id;
        form.AddView(field, Ui.Fill(_ui.Dp(6)));
        return field;
    }

    private static string Value(EditText field) => field.Text?.Trim() ?? string.Empty;

    private void ToggleServer()
    {
        if (ServerRuntime.State is ServerState.Stopped or ServerState.Faulted)
        {
            StartServer();
        }
        else
        {
            SendServiceAction(JellyfinServerService.ActionStop);
        }
    }

    private void StartServer()
    {
        try
        {
            ServerRuntime.Update(ServerState.Starting, "Preparing server...", _configuredPort);
            var intent = new Intent(this, typeof(JellyfinServerService));
            intent.SetAction(JellyfinServerService.ActionStart);
            StartForegroundService(intent);
        }
        catch (Exception ex)
        {
            ServerRuntime.Update(ServerState.Faulted, ex.Message, _configuredPort);
        }
    }

    private void SyncShares()
    {
        if (ServerRuntime.State == ServerState.Running)
        {
            SendServiceAction(JellyfinServerService.ActionSyncSmb);
        }
    }

    private void SendServiceAction(string action)
    {
        var intent = new Intent(this, typeof(JellyfinServerService));
        intent.SetAction(action);
        StartService(intent);
    }

    private void OpenWebUi()
    {
        try
        {
            StartActivity(new Intent(Intent.ActionView, global::Android.Net.Uri.Parse($"http://127.0.0.1:{ServerRuntime.Port}/web/")));
        }
        catch (ActivityNotFoundException)
        {
            Toast.MakeText(this, "No browser is available.", ToastLength.Short)?.Show();
        }
    }

    private void CopyServerUrl()
        => Copy("Jellyfin Server address", GetServerUrl(NetworkHelper.GetLanAddresses(), ServerRuntime.Port), "Address copied.");

    private static string GetServerUrl(IReadOnlyList<string> addresses, int port)
        => $"http://{(addresses.Count > 0 ? addresses[0] : "127.0.0.1")}:{port}";

    private void Copy(string label, string value, string message)
    {
        CopyToClipboard(label, value);
        Toast.MakeText(this, message, ToastLength.Short)?.Show();
    }

    private void CopyToClipboard(string label, string value)
    {
        var clipboard = (ClipboardManager?)GetSystemService(ClipboardService);
        if (clipboard is not null)
        {
            clipboard.PrimaryClip = ClipData.NewPlainText(label, value);
        }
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

    private bool IsBatteryUnrestricted()
        => GetSystemService(PowerService) is PowerManager powerManager && powerManager.IsIgnoringBatteryOptimizations(PackageName!);

    private bool HasNotificationPermission()
        => !OperatingSystem.IsAndroidVersionAtLeast(33)
            || CheckSelfPermission(global::Android.Manifest.Permission.PostNotifications) == Permission.Granted;

    private bool HasLocalNetworkPermission()
        => !OperatingSystem.IsAndroidVersionAtLeast(37)
            || CheckSelfPermission(LocalNetworkPermission) == Permission.Granted;

    private void RequestNotifications()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            RequestPermissions([global::Android.Manifest.Permission.PostNotifications], NotificationPermissionRequestCode);
        }
    }

    private void RequestLocalNetworkAccess()
        => RequestPermissions([LocalNetworkPermission], LocalNetworkPermissionRequestCode);

    private void OpenAppSettings()
    {
        var intent = new Intent(Settings.ActionApplicationDetailsSettings);
        intent.SetData(global::Android.Net.Uri.Parse("package:" + PackageName));
        StartActivity(intent);
    }

    private void ShowLog()
    {
        _logPanel.Visibility = _logExpanded ? ViewStates.Visible : ViewStates.Gone;
        _logChevron.Rotation = _logExpanded ? 180 : 0;
        ((View)_logChevron.Parent!).ContentDescription = _logExpanded ? "Hide server log" : "Show server log";
        if (_logExpanded)
        {
            UpdateLogs();
        }
    }

    private void UpdateLogs()
        => SetText(_logText, ReadLogTail(ServerPaths.Log(this)));

    private static void SetText(TextView view, string text)
    {
        if (!string.Equals(view.Text, text, StringComparison.Ordinal))
        {
            view.Text = text;
        }
    }

    private static string ReadLogTail(string logDirectory, int maxLines = 100)
    {
        try
        {
            if (!Directory.Exists(logDirectory))
            {
                return "No log yet.";
            }

            var logFile = Directory.EnumerateFiles(logDirectory, "log_*")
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

    private sealed record PermissionRow(TextView Subtitle, View Check, View Allow, string GrantedText, string MissingText, Func<bool> IsGranted);

    private sealed class MenuItemClick(Action onClick) : Java.Lang.Object, IMenuItemOnMenuItemClickListener
    {
        public bool OnMenuItemClick(IMenuItem item)
        {
            onClick();
            return true;
        }
    }

    private sealed class InsetsPadding(int margin) : Java.Lang.Object, View.IOnApplyWindowInsetsListener
    {
        public WindowInsets OnApplyWindowInsets(View view, WindowInsets insets)
        {
            var bars = insets.GetInsets(WindowInsets.Type.SystemBars() | WindowInsets.Type.DisplayCutout() | WindowInsets.Type.Ime());
            view.SetPadding(bars.Left, bars.Top, bars.Right, bars.Bottom);
            ((ViewGroup)((ViewGroup)view).GetChildAt(0)!).GetChildAt(0)!.SetPadding(margin, margin / 2, margin, margin);
            return WindowInsets.Consumed!;
        }
    }
}
