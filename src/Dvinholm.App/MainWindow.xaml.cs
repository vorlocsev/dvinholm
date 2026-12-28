using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Dispatching;
using Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;
using WinRT.Interop;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;

namespace Dvinholm.App;

public sealed partial class MainWindow : Window
{
    private readonly ObservableCollection<CanMonitorRow> _frames = new();
    private readonly CanMonitorHistory _monitorHistory = new();
    private readonly CanMonitorRxDropTracker _rxDropTracker = new();
    private bool _canRxSummaryBusy;
    private readonly ObservableCollection<J2534Device> _j2534Devices = new();
    private readonly J2534Session _session = new();
    private CancellationTokenSource? _cts;
    private Task? _monitorTask;
    private CanRxDispatcher.Subscription? _monitorSubscription;
    private bool _connected;
    // Prevent a locale toggle during disconnect from restoring stale driver metadata.
    private bool _adapterMetadataConnected;
    private readonly J2534ConnectionPresentation.FailureState _adapterConnectionFailure = new();
#if DVINHOLM_DEVELOPMENT_FEATURES
    private DispatcherQueueTimer? _demoTimer;
    private uint _demoTick;
    private bool _demoDataPresent;
    private Button _demoMonitorButton = null!;
    private TextBlock _demoStatusText = null!;
    private Button _developmentAddTestProfilesButton = null!;
    private Button _developmentPreviewUdsButton = null!;
    private Button _developmentExportSyntheticButton = null!;
    private object _cemIdentityContext = new();
    private CemPartNumberObservation? _cemIdentity;
    private CemPinSessionGuard? _cemIdentityGuard;
    private CemPinAttemptResult? _cemPinResult;
    private CemPinSessionGuard? _cemPinResultGuard;
    private DispatcherQueueTimer? _cemPinViewTimer;
    private long _cemPinShownAt;
#endif
    private Task? _disconnectTask;
    private Task? _connectTask;
    private bool _closing;
    private int _total;
    private readonly Stopwatch _rate = new();
    private readonly SemaphoreSlim _udsGate = new(1, 1);
    private CancellationTokenSource? _discoveryCts;
    private Task<IReadOnlyList<UdsEcuCandidate>>? _discoveryTask;
    private CancellationTokenSource? _udsCts;
    private readonly ObservableCollection<EcuRow> _ecus = new();
    private readonly UdsReadResultLifetime _udsResultLifetime = new();
    private bool _ecuScanComplete;
    private bool _hasEcuScanOutcome;
    private string _ecuDiscoveryStatusRu = "Сканирование не выполнялось";
    private string _ecuDiscoveryStatusEn = "Not scanned";
    private EcuProfileCatalog _profileCatalog = new();
    private bool _snapshotInspectionBusy;
    private bool _loadingProfiles;
    private int _profileFilterGeneration;
    private int _rateFrames;
    private int _lastMonitorRate;
    // Last evaluated readiness belongs to UI presentation only. Translation
    // cannot re-run the UDS gate or change armed diagnostic buttons.
    private bool _udsReadinessConnected;
    private bool _udsReadinessReady;
    private uint? _activeHardwareFilterId;

    // One approved Aurora desktop viewport. The window may be clamped once at
    // startup on unusually small displays, but the user cannot resize it later.
    private const int FixedAuroraClientWidthDip = 1280;
    private const int FixedAuroraClientHeightDip = 800;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect rect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetClientRect(IntPtr hWnd, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    private void ConfigureFixedAuroraWindow()
    {
        if (AppWindow.Presenter is not OverlappedPresenter presenter)
            throw new InvalidOperationException("Dvinholm requires the standard Windows window presenter.");

        presenter.IsResizable = false;
        presenter.IsMaximizable = false;
        presenter.IsMinimizable = true;

        var handle = WindowNative.GetWindowHandle(this);
        var dpi = GetDpiForWindow(handle);
        if (dpi == 0)
            dpi = 96;

        if (!GetWindowRect(handle, out var outer) ||
            !GetClientRect(handle, out var client))
            throw new InvalidOperationException("Unable to determine the Dvinholm window frame.");

        var frameWidth = (outer.Right - outer.Left) - (client.Right - client.Left);
        var frameHeight = (outer.Bottom - outer.Top) - (client.Bottom - client.Top);
        if (frameWidth < 0 || frameHeight < 0 || frameWidth > 200 || frameHeight > 300)
            throw new InvalidOperationException("Unexpected Windows non-client frame dimensions.");

        var scale = dpi / 96.0;
        var clientWidthPx = (int)Math.Round(FixedAuroraClientWidthDip * scale);
        var clientHeightPx = (int)Math.Round(FixedAuroraClientHeightDip * scale);
        var requestedOuterWidth = clientWidthPx + frameWidth;
        var requestedOuterHeight = clientHeightPx + frameHeight;

        var display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest);
        var workArea = display.WorkArea;
        const int workAreaMarginPx = 12;
        var outerWidth = Math.Min(requestedOuterWidth, Math.Max(1, workArea.Width - workAreaMarginPx * 2));
        var outerHeight = Math.Min(requestedOuterHeight, Math.Max(1, workArea.Height - workAreaMarginPx * 2));

        // Preserve the wide Aurora composition on normal desktop displays.
        // A smaller display is clamped only once, at launch; resizing/maximizing
        // remains disabled for the lifetime of the window.
        AppWindow.Resize(new Windows.Graphics.SizeInt32(outerWidth, outerHeight));
        AppWindow.Move(new Windows.Graphics.PointInt32(
            workArea.X + (workArea.Width - outerWidth) / 2,
            workArea.Y + (workArea.Height - outerHeight) / 2));
    }

    public MainWindow()
    {
        InitializeComponent();
        // Color the native Windows caption without changing frame dimensions.
        // Keep this before fixed-client sizing and before the first show.
        ConfigureAuroraNativeTitleBar();
        ConfigureFixedAuroraWindow();
        // Restore display-only manual vehicle selection after XAML is fully
        // initialized. The XAML default must never overwrite the saved choice.
        InitializeAuroraVehicleArtworkPreference();
        AuroraLanding.UseSharedNavigation();
        InitializeAuroraLabels();
        InitializeAuroraDtcTable();
        InitializeAuroraConfigReference();
        CancelUdsButton.RegisterPropertyChangedCallback(Control.IsEnabledProperty, (_, _) =>
            CancelUdsButton.Visibility = CancelUdsButton.IsEnabled ? Visibility.Visible : Visibility.Collapsed);
        // Attach after XAML initialization so the default selection cannot
        // invalidate a diagnostic result during partial control creation.
        DtcStatusMaskSelector.SelectionChanged += DtcStatusMask_SelectionChanged;
        AuroraLanding.NavigationRequested += DashboardNavigate;
        ProfileSelector.SelectionChanged += (_, _) =>
            DispatcherQueue.TryEnqueue(RefreshDashboardSummary);
        J2534Devices.SelectionChanged += (_, _) =>
            DispatcherQueue.TryEnqueue(RefreshDashboardSummary);
#if DVINHOLM_DEVELOPMENT_FEATURES
        InitializeDevelopmentControls();
#endif
        LoadSavedBaudRate();
        BaudRate.SelectionChanged += BaudRate_SelectionChanged;
        BaudRate.SelectionChanged += (_, _) => RefreshDashboardSummary();
        CanConnectionMode.SelectionChanged += (_, _) => InvalidateAdapterConnectionFailure();
        DllPath.Text = LoadSavedDllPath();
        DllPath.TextChanged += DllPath_TextChanged;
        Title = LatestBuildUpdater.CurrentWindowTitle;
        // Show the user's six-screen Aurora shell, with a safe local Updates channel.
        // Install/download actions remain unavailable until verified x64 updater migration.
        InitializeUnifiedUpdates();
        // The EXE also embeds this icon; SetIcon applies it to the WinUI title bar and taskbar.
        var iconPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "Dvinholm.ico");
        if (System.IO.File.Exists(iconPath))
            AppWindow.SetIcon(iconPath);
        LoadSavedProfileCatalog();
        FramesView.ItemsSource = _frames;
        EcusView.ItemsSource = _ecus;
        ClearAuroraEcuObservationRail();
        J2534Devices.ItemsSource = _j2534Devices;
        RefreshJ2534Devices(updateStatus: false);
        RefreshDashboardSummary();
        DashboardNavigate(null, AuroraDestination.CemPinReadiness);
        // The standalone launcher owns updates and all Lite runtime management.
        if (DvinholmUserDataDirectory.IsAcceptanceLaunch)
            ConnectButton.IsEnabled = false;
        // The event carries the originating bus's epoch, not the generation
        // observed later when the receive callback happens to execute.
        _session.ReadErrorEpoch += errorEpoch =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_closing || _session.ConnectionEpoch != errorEpoch)
                    return;
                // A receive failure invalidates displayed diagnostic evidence
                // and any pending result generation for THIS connection only.
                ClearDiagnosticReadResult();
#if DVINHOLM_DEVELOPMENT_FEATURES
                ClearCemIdentity();
                ClearCemPinMaterial();
#endif
                SetUdsEnabled(_connected && _session.IsConnected && !_closing);
                // Never forward private vendor exception data into Aurora.
                if (_connected)
                    SetStatus(J2534ConnectionPresentation.ReadErrorActivity);
            });
        };
#if DVINHOLM_DEVELOPMENT_FEATURES
        // A temporary PIN reveal must not remain in a backgrounded window,
        // including Alt+Tab, workstation locking and window deactivation.
        // Hidden records remain hidden and no CAN/driver operation is started.
        Activated += (_, args) => OnCemPinWindowActivationChanged(
            args.WindowActivationState == WindowActivationState.Deactivated);
#endif
        Closed += (_, _) =>
        {
            _closing = true;
            _unifiedCheckCts?.Cancel();
            _unifiedStageCts?.Cancel();
            DeleteStagedArchive();
#if DVINHOLM_DEVELOPMENT_FEATURES
            ClearCemIdentity();
            ClearCemPinMaterial();
            StopDemoMonitor();
#endif

            // Request cancellation synchronously, then perform all waits away
            // from the UI thread. RunUdsOperationAsync releases _udsGate from
            // its UI-context continuation, so synchronously waiting for the gate
            // here would prevent that continuation from running until timeout.
            _discoveryCts?.Cancel();
            _udsCts?.Cancel();

            var trackedTasks = new Task?[]
            {
                _discoveryTask,
                _monitorTask,
                _disconnectTask,
                _connectTask
            };
            StopMonitor();

            _ = Task.Run(async () =>
            {
                // Observe every task without letting one fault skip the others.
                // Keep shutdown bounded if a vendor driver never returns.
                var completionTasks = trackedTasks
                    .Where(task => task is not null)
                    .Select(task => ObserveCompletionAsync(task!))
                    .ToArray();

                try
                {
                    await Task.WhenAll(completionTasks)
                        .WaitAsync(TimeSpan.FromSeconds(2))
                        .ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // An active worker may still own native resources. Process
                    // shutdown will reclaim them rather than racing Dispose.
                    return;
                }

                bool udsStopped;
                try
                {
                    udsStopped = await _udsGate.WaitAsync(TimeSpan.FromSeconds(2))
                        .ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                    return;
                }

                if (!udsStopped)
                    return;

                _udsGate.Release();

                // Never unload the native DLL until tracked operations and the
                // UDS gate have both drained. Dispose may itself wait on a
                // vendor read that ignores its timeout, so it stays off the UI.
                _session.Dispose();
            });
        };
    }

    private static async Task ObserveCompletionAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch
        {
            // Shutdown only needs to know that the operation has stopped.
            // Its operational error is already handled by the owning workflow.
        }
    }

    private static string FormatSafeException(Exception exception, string fallback)
    {
        var detail = J2534Native.SanitizeDriverDiagnostic(exception.Message);
        return string.IsNullOrWhiteSpace(detail) ? fallback : detail;
    }

    private void SetStatus(string text)
    {
        // Localize the exact disconnected idle state only. All other
        // diagnostic/driver messages remain unchanged evidence.
        StatusText.Text = LocalizeAuroraIdleStatus(text);
        AuroraLanding.UpdateActivity(text);
        RefreshDashboardSummary();
    }

    private AuroraDestination? _workspaceDestination;
    private int _workspaceFirstFoldGeneration;

    // Reset immediately after the navigation focus change, then once more
    // after pending WinUI layout. The generation guard prevents an old queued
    // callback from scrolling a newer destination.
    private void ResetWorkspaceFirstFoldAfterNavigation()
    {
        var generation = ++_workspaceFirstFoldGeneration;
        WorkspaceScroll.ChangeView(null, 0, null);
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (_closing || generation != _workspaceFirstFoldGeneration ||
                AuroraWorkspaceHost.Visibility != Visibility.Visible)
                return;

            // Only correct a layout/focus-driven offset. There is no user
            // input, vehicle request, refresh or secondary navigation here.
            if (WorkspaceScroll.VerticalOffset > 0.5)
                WorkspaceScroll.ChangeView(null, 0, null);
        });
    }

    // Navigation changes presentation only. It never connects or sends a request.
    private void DashboardNavigate(object? sender, AuroraDestination destination)
    {
        if (_closing) return;
        // Leaving Updates cancels any pending download; no hidden
        // background transfer continues while the user diagnoses a car.
        if (_unifiedUpdatesActive)
            _unifiedStageCts?.Cancel();
        var section = AuroraWorkspaceNavigation.Describe(destination);
        if (_workspaceDestination != destination)
        {
            _udsCts?.Cancel();
            ClearDiagnosticReadResult();
        }
        _workspaceDestination = destination;
        ShowDashboardWorkspace();
        foreach (var panel in new FrameworkElement[] { CemPinPage, CemConfigPage, DtcPage, EcuPage,
            DiagnosticsPage, CanMonitorPage, ProfilesPage, ConnectionPage, UnifiedUpdatesPage })
            panel.Visibility = panel.Name == section.Panel ? Visibility.Visible : Visibility.Collapsed;
        _unifiedUpdatesActive = false;
        WorkspaceTitle.Text = section.Title;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(
            WorkspaceHeaderCopy, section.Title);
        WorkspaceDescription.Text = section.Description;
        ApplyUnifiedWorkspaceSection(destination);
        // Re-evaluate live identity guard and read-only prerequisites after
        // navigation so a disconnected/stale session is never left looking
        // like current CEM evidence on a different screen.
        RefreshCemIdentityEvidencePresentation();
        RefreshCemPrerequisitePresentation();
        DiagnosticResultsCard.Visibility = destination is AuroraDestination.CemPinReadiness or
            AuroraDestination.DiagnosticsWorkspace or AuroraDestination.DtcFaults ? Visibility.Visible : Visibility.Collapsed;
        SelectWorkspaceNavigation(destination);
        switch (destination)
        {
            case AuroraDestination.EcuWorkspace: EcuSelector.Focus(FocusState.Programmatic); break;
            case AuroraDestination.DiagnosticsWorkspace: UdsRequestId.Focus(FocusState.Programmatic); break;
            case AuroraDestination.CanMonitor: IdFilter.Focus(FocusState.Programmatic); break;
            case AuroraDestination.EcuProfiles: ProfileSearch.Focus(FocusState.Programmatic); break;
            case AuroraDestination.J2534Connection: J2534Devices.Focus(FocusState.Programmatic); break;
        }
        // Reset after focus and after WinUI's pending layout so the page
        // begins at its introductory card, not a previously scrolled fold.
        ResetWorkspaceFirstFoldAfterNavigation();
    }

    private void WorkspaceNavigate_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && AuroraWorkspaceNavigation.TryParse(button.Tag as string, out var destination))
            DashboardNavigate(sender, destination);
    }

    private void SelectWorkspaceNavigation(AuroraDestination? destination)
    {
        foreach (var button in SidebarNavPanel.Children.OfType<Button>())
        {
            // Faults is a child of the approved Diagnostics primary workspace.
            // Keep the parent selected while showing the dedicated DTC page.
            var selected = AuroraWorkspaceNavigation.TryParse(button.Tag as string, out var target)
                && !_unifiedUpdatesActive &&
                (target == destination ||
                 (destination == AuroraDestination.DtcFaults &&
                  target == AuroraDestination.DiagnosticsWorkspace));
            ApplyAuroraNavigationSurface(button, selected);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(button, selected
                ? L("Выбран", "Selected") : "");
        }
        ApplyAuroraNavigationSurface(SidebarUpdatesButton, _unifiedUpdatesActive);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(
            SidebarUpdatesButton, _unifiedUpdatesActive ? L("Выбран", "Selected") : "");
    }

    private void ShowDashboardWorkspace()
    {
        AuroraLanding.Visibility = Visibility.Collapsed;
        AuroraWorkspaceHost.Visibility = Visibility.Visible;
    }

    private void DashboardReturn_Click(object sender, RoutedEventArgs e)
    {
        // Legacy home callbacks now go to the first approved destination.
        DashboardNavigate(sender, AuroraDestination.CemPinReadiness);
    }

    private void RefreshDashboardSummary()
    {
        if (_closing)
            return;

        var adapter = (J2534Devices.SelectedItem as J2534Device)?.Label;
        var baud = (BaudRate.SelectedItem as ComboBoxItem)?.Content?.ToString();
        AuroraLanding.UpdateConnection(_connected, adapter, baud);
        // All three connection cues use one truthful session predicate:
        // a registered driver or selected adapter is never a connection.
        var j2534SessionConnected = _connected && _session.IsConnected;
        var connectionBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(
            j2534SessionConnected
                ? Windows.UI.Color.FromArgb(255, 42, 222, 147)
                : Windows.UI.Color.FromArgb(255, 114, 143, 168));
        if (StatusFooterDot is not null)
            StatusFooterDot.Foreground = connectionBrush;
        if (ShellConnectionDot is not null)
            ShellConnectionDot.Foreground = connectionBrush;
        if (ConnectionSessionState is not null)
            ConnectionSessionState.Foreground = connectionBrush;
        if (ShellConnectionText is not null)
            ShellConnectionText.Text = j2534SessionConnected
                ? L("J2534 подключён", "J2534 connected")
                : L("Не подключено", "Disconnected");
        RefreshCemIdentityEvidencePresentation();
        RefreshCemPrerequisitePresentation();
        AuroraLanding.UpdateProfile((ProfileSelector.SelectedItem as EcuProfile)?.Name);
#if DVINHOLM_DEVELOPMENT_FEATURES
        RefreshCemPartReadAvailability();
#endif
    }

    private static string ProfileCatalogPath => Path.Combine(
        DvinholmUserDataDirectory.Current,
        "ecu-profiles.json");

    private void SetProfileCatalog(EcuProfileCatalog catalog)
    {
        // Replacing the catalog invalidates an in-flight read even if old
        // text fields were already empty and TextChanged does not fire.
        InvalidateProfileContext();
        _profileCatalog = catalog;
        _profileFilterGeneration++;
        _loadingProfiles = true;
        try
        {
            ProfileSelector.ItemsSource = null;
            ProfileSelector.SelectedIndex = -1;
            ClearProfileInputs();
        }
        finally
        {
            _loadingProfiles = false;
        }

        RefreshProfileFilter();
    }

    private void ProfileSearch_TextChanged(object sender, TextChangedEventArgs e) =>
        RefreshProfileFilter();

    private void MarkedVerifiedOnly_Changed(object sender, RoutedEventArgs e) =>
        RefreshProfileFilter();

    private void RefreshProfileFilter()
    {
        // WinUI may fire TextChanged/Checked during InitializeComponent.
        if (ProfileSelector is null || EcuInfoText is null ||
            ProfileSearch is null || MarkedVerifiedOnly is null || _loadingProfiles)
            return;

        var previousId = (ProfileSelector.SelectedItem as EcuProfile)?.Id;
        var filtered = EcuProfileCatalogSearch.Filter(
            _profileCatalog, ProfileSearch.Text, MarkedVerifiedOnly.IsChecked == true);
        var retained = previousId is null
            ? null
            : filtered.FirstOrDefault(profile =>
                string.Equals(profile.Id, previousId, StringComparison.OrdinalIgnoreCase));

        // Suppress ComboBox selection changes caused by replacing its ItemsSource;
        // this should not overwrite manually edited UDS fields for a retained
        // profile or trigger a vehicle diagnostic request.
        _profileFilterGeneration++;
        _loadingProfiles = true;
        try
        {
            ProfileSelector.ItemsSource = filtered;
            ProfileSelector.SelectedItem = retained;
        }
        finally
        {
            _loadingProfiles = false;
        }

        if (previousId is not null && retained is null)
        {
            // Filtering out the selection is a context change even when the
            // editor fields happen to be empty and emit no TextChanged.
            InvalidateProfileContext();
            ClearProfileInputs();
            SetStatus("Previously selected ECU profile is hidden by the filter. No diagnostic request was sent.");
        }

        EditProfileButton.IsEnabled = retained is not null;
        RefreshSnapshotCaptureAvailability();

        EcuInfoText.Text = retained is null
            ? $"ECU profiles: {filtered.Count} shown of {_profileCatalog.All.Count}. " +
              "Choose a profile to view its source and candidate DIDs. " +
              "The 'marked verified' flag is supplied by the catalog author, not checked against a vehicle."
            : EcuProfileCatalogSearch.Describe(retained);
    }

    private void LoadSavedProfileCatalog()
    {
        var path = ProfileCatalogPath;
        if (!File.Exists(path))
            return;

        try
        {
            var (catalog, recoveredFromBackup) =
                new EcuProfileCatalogStore(path).LoadWithRecovery();
            SetProfileCatalog(catalog);
            SetStatus(recoveredFromBackup
                ? $"Recovered {catalog.All.Count} ECU profile(s) from the local backup. " +
                  "The damaged original has not been overwritten; the next successful save archives it separately."
                : $"Loaded {catalog.All.Count} saved ECU profile(s).");
        }
        catch (Exception)
        {
            SetStatus("Saved ECU profiles could not be loaded. Check the local file and its permissions.");
        }
    }

    private static void SaveProfileCatalog(EcuProfileCatalog catalog) =>
        new EcuProfileCatalogStore(ProfileCatalogPath).Save(catalog);

    private async void CreateProfile_Click(object sender, RoutedEventArgs e) =>
        await ShowProfileEditorAsync(null);

    private async void EditProfile_Click(object sender, RoutedEventArgs e)
    {
        if (ProfileSelector.SelectedItem is not EcuProfile profile)
        {
            SetStatus("Select an ECU profile before editing.");
            return;
        }

        await ShowProfileEditorAsync(profile);
    }

    private async Task ShowProfileEditorAsync(EcuProfile? editing)
    {
        // Editing and creating are LOCAL operations; nothing is sent to CAN.
        // Stable profile IDs cannot be renamed. Author-provided verification
        // is reset for EVERY edit to avoid carrying an obsolete assertion.
        var idBox = new TextBox
        {
            Header = "Profile ID (unique; immutable on edit)",
            Text = editing?.Id ?? string.Empty,
            IsReadOnly = editing is not null,
            PlaceholderText = "e.g. my.ecu.draft"
        };
        var nameBox = new TextBox
        {
            Header = "ECU name",
            Text = editing?.Name ?? string.Empty,
            PlaceholderText = "e.g. My test ECU"
        };
        var requestBox = new TextBox
        {
            Header = "Request CAN ID (hex)",
            Text = editing?.RequestId.ToString(editing.IsExtended ? "X8" : "X3") ?? string.Empty,
            PlaceholderText = "e.g. 7E0"
        };
        var responseBox = new TextBox
        {
            Header = "Response CAN ID (hex)",
            Text = editing?.ResponseId.ToString(editing.IsExtended ? "X8" : "X3") ?? string.Empty,
            PlaceholderText = "e.g. 7E8"
        };
        var formatBox = new ComboBox { Header = "CAN ID format" };
        formatBox.Items.Add(new ComboBoxItem { Content = "11-bit" });
        formatBox.Items.Add(new ComboBoxItem { Content = "29-bit" });
        formatBox.SelectedIndex = editing?.IsExtended == true ? 1 : 0;
        var didBox = new TextBox
        {
            Header = "Candidate readable DIDs (hex; comma or space separated)",
            Text = editing is null
                ? string.Empty
                : string.Join(", ", editing.ReadableDataIdentifiers.Order().Select(did => did.ToString("X4"))),
            PlaceholderText = "e.g. F190, F187 (optional)"
        };
        var sourceBox = new TextBox
        {
            Header = "Source / verification note (required)",
            Text = editing?.Source ?? string.Empty,
            PlaceholderText = "Describe where the addresses and DIDs came from",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 76
        };
        var warning = new TextBlock
        {
            Text = "Saved profiles are marked UNVERIFIED. Any edit clears a previous author verification flag. " +
                   "Do not use unconfirmed CAN IDs or DIDs on a real vehicle.",
            TextWrapping = TextWrapping.Wrap
        };
        var errorBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.IndianRed);
        var errorText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
            Foreground = errorBrush
        };
        // Restore each field's normal border as soon as the user edits it.
        foreach (var box in new[] { idBox, nameBox, requestBox, responseBox, didBox, sourceBox })
        {
            var normalBorder = box.BorderBrush;
            box.TextChanged += (_, _) => box.BorderBrush = normalBorder;
        }
        var fields = new StackPanel { Spacing = 9 };
        foreach (var control in new UIElement[]
                 { idBox, nameBox, formatBox, requestBox, responseBox, didBox, sourceBox, warning })
            fields.Children.Add(control);

        var viewer = new ScrollViewer
        {
            Content = fields,
            MaxHeight = 480,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        var dialog = new ContentDialog
        {
            Title = editing is null ? "New ECU profile" : "Edit ECU profile",
            XamlRoot = RootLayout.XamlRoot,
            Content = new StackPanel
            {
                Spacing = 10,
                Children = { errorText, viewer }
            },
            PrimaryButtonText = editing is null ? "Create and save" : "Save changes",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary
        };

        EcuProfileCatalog? savedCatalog = null;
        EcuProfile? savedProfile = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            try
            {
                var draft = new EcuProfileDraft(
                    idBox.Text, nameBox.Text, requestBox.Text, responseBox.Text,
                    formatBox.SelectedIndex == 1, didBox.Text, sourceBox.Text);
                // The coordinator only returns a new catalog after the
                // complete on-disk save succeeds; never publish an unsaved edit.
                var result = EcuProfileEditor.SaveAndPersist(
                    _profileCatalog, draft, SaveProfileCatalog, editing?.Id);
                savedCatalog = result.Catalog;
                savedProfile = result.Profile;
                errorText.Text = string.Empty;
                errorText.Visibility = Visibility.Collapsed;
            }
            catch (ArgumentException ex)
            {
                args.Cancel = true;
                var invalidField = ex.ParamName switch
                {
                    nameof(EcuProfileDraft.Id) => idBox,
                    nameof(EcuProfileDraft.Name) => nameBox,
                    nameof(EcuProfileDraft.RequestId) => requestBox,
                    nameof(EcuProfileDraft.ResponseId) => responseBox,
                    nameof(EcuProfileDraft.CandidateDids) => didBox,
                    nameof(EcuProfileDraft.Source) => sourceBox,
                    _ => null
                };
                if (invalidField is not null)
                {
                    invalidField.BorderBrush = errorBrush;
                    invalidField.Focus(FocusState.Programmatic);
                }
                // ArgumentException appends the parameter name to Message;
                // keep the user-facing validation wording free of that suffix.
                var message = ex.Message;
                if (ex.ParamName is not null)
                {
                    var suffix = $" (Parameter '{ex.ParamName}')";
                    if (message.EndsWith(suffix, StringComparison.Ordinal))
                        message = message[..^suffix.Length];
                }
                errorText.Text = "Profile not saved: " + message;
                errorText.Visibility = Visibility.Visible;
            }
            catch (IOException)
            {
                args.Cancel = true;
                errorText.Text = "Profile not saved: check local storage and free disk space.";
                errorText.Visibility = Visibility.Visible;
            }
            catch (UnauthorizedAccessException)
            {
                args.Cancel = true;
                errorText.Text = "Profile not saved: access to local storage was denied.";
                errorText.Visibility = Visibility.Visible;
            }
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary ||
            savedCatalog is null || savedProfile is null)
            return;

        // A newly created or edited profile should be immediately visible,
        // even if the old search/verification filter was hiding it.
        _loadingProfiles = true;
        try
        {
            ProfileSearch.Text = string.Empty;
            MarkedVerifiedOnly.IsChecked = false;
        }
        finally
        {
            _loadingProfiles = false;
        }
        SetProfileCatalog(savedCatalog);
        var selected = ((IEnumerable<EcuProfile>)ProfileSelector.ItemsSource)
            .First(p => string.Equals(p.Id, savedProfile.Id, StringComparison.OrdinalIgnoreCase));
        ProfileSelector.SelectedItem = selected;
        ApplySelectedProfile(selected);
        SetStatus(EcuProfileActivity.Message(EcuProfileActivityKind.SavedUnverified));
    }

#if DVINHOLM_DEVELOPMENT_FEATURES
    private void InitializeDevelopmentControls()
    {
        CanConnectionMode.Visibility = Visibility.Visible;
        CemPartNumberReadButton.Visibility = Visibility.Visible;
        CemPinLivePanel.Visibility = Visibility.Visible;
        CemPinIdentityCard.Visibility = Visibility.Visible;
        CemPinSearchCard.Visibility = Visibility.Visible;
        CemPinSavedButton.Visibility = Visibility.Visible;
        RefreshCemDevelopmentLabels();
        // Initialize once. Locale changes must never overwrite an obtained PIN.
        CemPinResultText.Text = CemText("Нет результата PIN.", "No PIN result.");
        _developmentAddTestProfilesButton = new Button { Content = "Add test profiles" };
        _developmentAddTestProfilesButton.Click += AddTestProfiles_Click;
        DevelopmentProfileTools.Children.Add(_developmentAddTestProfilesButton);
        DevelopmentProfileTools.Visibility = Visibility.Visible;

        _demoMonitorButton = new Button { Content = "Start demo" };
        _demoMonitorButton.Click += DemoMonitor_Click;
        Grid.SetColumn(_demoMonitorButton, 0);
        DeveloperMonitorHost.Children.Add(_demoMonitorButton);

        _demoStatusText = new TextBlock
        {
            Text = "DEMO — synthetic data, no J2534 connection",
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        Grid.SetColumn(_demoStatusText, 1);
        DeveloperMonitorHost.Children.Add(_demoStatusText);
        DeveloperMonitorHost.Visibility = Visibility.Visible;

        var offlinePanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8
        };
        _developmentPreviewUdsButton = new Button { Content = "Preview UDS example (offline)" };
        _developmentPreviewUdsButton.Click += PreviewUdsSample_Click;
        offlinePanel.Children.Add(_developmentPreviewUdsButton);
        _developmentExportSyntheticButton = new Button { Content = "Export synthetic UDS TXT" };
        _developmentExportSyntheticButton.Click += ExportOfflineUdsTxt_Click;
        offlinePanel.Children.Add(_developmentExportSyntheticButton);
        DevelopmentDiagnosticTools.Children.Add(offlinePanel);
        DevelopmentDiagnosticTools.Visibility = Visibility.Visible;
        RefreshDevelopmentToolsLanguage();
    }

    /// <summary>
    /// Only relabel private Development fixtures. Never start/stop a monitor,
    /// mutate synthetic CAN data, rewrite status history, or access an adapter
    /// while the user switches RU/EN.
    /// </summary>
    private void RefreshDevelopmentToolsLanguage()
    {
        if (_developmentAddTestProfilesButton is null ||
            _developmentPreviewUdsButton is null ||
            _developmentExportSyntheticButton is null ||
            _demoMonitorButton is null || _demoStatusText is null)
            return;

        _developmentAddTestProfilesButton.Content =
            L("Добавить тестовые профили", "Add test profiles");
        _developmentPreviewUdsButton.Content =
            L("Пример UDS (офлайн)", "Preview UDS example (offline)");
        _developmentExportSyntheticButton.Content =
            L("Экспорт синтетического UDS TXT", "Export synthetic UDS TXT");

        _demoMonitorButton.Content = _demoTimer is not null
            ? L("Остановить демо", "Stop demo")
            : L("Запустить демо", "Start demo");
        _demoStatusText.Text = _demoTimer is not null
            ? L("ДЕМО АКТИВНО — только синтетические CAN-кадры; без адаптера или автомобиля.",
                "DEMO ACTIVE — synthetic CAN frames only; no adapter or vehicle.")
            : _demoDataPresent
                ? L("ДЕМО-ДАННЫЕ — синтетические кадры сохранены для фильтра и CSV.",
                    "DEMO DATA — synthetic frames retained for filtering/CSV.")
                : L("ДЕМО — синтетические данные; нет подключения J2534.",
                    "DEMO — synthetic data, no J2534 connection");
    }

    private void AddTestProfiles_Click(object sender, RoutedEventArgs e)
    {
        const string standardId = "dvinholm-test-standard-11bit";
        const string extendedId = "dvinholm-test-extended-29bit";

        var profiles = _profileCatalog.All.ToList();
        var added = 0;

        if (!_profileCatalog.TryGet(standardId, out _))
        {
            profiles.Add(new EcuProfile(
                standardId,
                "TEST — Standard CAN (11-bit)",
                0x7E0,
                0x7E8,
                isExtended: false,
                readableDataIdentifiers: new ushort[] { 0xF190 },
                source: "Synthetic Dvinholm UI test profile only; not verified for any vehicle."));
            added++;
        }

        if (!_profileCatalog.TryGet(extendedId, out _))
        {
            profiles.Add(new EcuProfile(
                extendedId,
                "TEST — Extended CAN (29-bit)",
                0x18DA10F1,
                0x18DAF110,
                isExtended: true,
                readableDataIdentifiers: new ushort[] { 0x1234 },
                source: "Synthetic Dvinholm UI test profile only; not verified for any vehicle."));
            added++;
        }

        if (added == 0)
        {
            SetStatus("Both test ECU profiles are already present.");
            return;
        }

        var updated = new EcuProfileCatalog(profiles);
        try
        {
            SaveProfileCatalog(updated);
            SetProfileCatalog(updated);
            SetStatus($"Added and saved {added} synthetic test ECU profile(s). These profiles are for UI testing only, not vehicle use.");
        }
        catch (Exception)
        {
            SetStatus("Test profiles were not saved. Check the local Dvinholm folder permissions and available disk space.");
        }
    }

#endif
    private async void ImportProfiles_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker();
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            picker.FileTypeFilter.Add(".json");
            var file = await picker.PickSingleFileAsync();
            if (file is null) return;

            var json = await EcuProfileCatalogInput.ReadFileAsync(file.Path);
            // Validate the entire JSON and persist it before touching the
            // profile selector or any of the currently applied UDS CAN IDs.
            var imported = EcuProfileCatalogImporter.ImportAndPersist(
                json, SaveProfileCatalog);
            SetProfileCatalog(imported);
            SetStatus(EcuProfileActivity.Message(EcuProfileActivityKind.Imported, imported.All.Count));
        }
        catch (InvalidDataException)
        {
            SetStatus("Profile import not applied: invalid ECU profile JSON. Existing profiles remain unchanged.");
        }
        catch (ArgumentException)
        {
            SetStatus("Profile import not applied: invalid ECU profile data. Existing profiles remain unchanged.");
        }
        catch (IOException)
        {
            SetStatus("Profile import not applied: could not read or save the local catalog. Existing profiles remain unchanged.");
        }
        catch (UnauthorizedAccessException)
        {
            SetStatus("Profile import not applied: access to the selected or local catalog file was denied. Existing profiles remain unchanged.");
        }
        catch (Exception)
        {
            SetStatus("Profile import failed without applying the imported catalog. Existing profiles remain unchanged.");
        }
    }

    private async void ExportProfiles_Click(object sender, RoutedEventArgs e)
    {
        if (_profileCatalog.All.Count == 0)
        {
            SetStatus("There are no ECU profiles to export. Import a JSON catalog first.");
            return;
        }

        try
        {
            // WinRT FileSavePicker creates an empty StorageFile before the
            // destination can be checked, so use the path-only Win32 dialog.
            var destinationPath = ReportSavePathPicker.PickPath(
                WindowNative.GetWindowHandle(this), "ecu-profiles", ".json", "JSON");
            if (destinationPath is null)
                return; // Cancel must not create or replace anything.

            await EcuProfileJsonExport.SaveAsync(
                _profileCatalog, destinationPath, AppContext.BaseDirectory);
            SetStatus(EcuProfileActivity.Message(EcuProfileActivityKind.Exported, _profileCatalog.All.Count));
        }
        catch (InvalidOperationException)
        {
            // The exception may contain user-selected paths. The global
            // activity is mirrored onto Aurora, so use trusted fixed text.
            SetStatus(EcuProfileActivity.Message(EcuProfileActivityKind.ExportBlocked));
        }
        catch (Exception)
        {
            SetStatus("Profile export failed. Check destination permissions and available disk space.");
        }
    }

    private async void P2PinReview_Click(object sender, RoutedEventArgs e)
    {
        // A cancellable *explanatory* checklist, not a live PIN workflow.
        // No J2534, CAN/UDS, credentials, configuration or vehicle input.
        if (_snapshotInspectionBusy || _closing)
            return;

        var review = new VolvoP2PinAuthorizationReview();
        _snapshotInspectionBusy = true;
        P2PinReviewButton.IsEnabled = false;
        P2ConfigCatalogButton.IsEnabled = false;
        InspectSnapshotButton.IsEnabled = false;
        CompareSnapshotsButton.IsEnabled = false;
        try
        {
            var description = new TextBlock
            {
                Text = review.DescribeCurrent() + Environment.NewLine +
                    VolvoP2CemVendorPinRouteResearch.BuildOfflineOverview(),
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            };
            // Compare only user-claimed year/engine/tool against the
            // source-limited vendor statements. No secrets or vehicle input,
            // saved state, adapter access, VIN, PIN or service operations.
            var routeYear = new TextBox
            {
                Header = "Claimed XC90 model year (2005-2014)",
                MaxLength = 4,
                PlaceholderText = "e.g. 2007"
            };
            var routeYearChecked = new CheckBox
            {
                Content = "I checked the model year separately (self-report, NOT authenticated)"
            };
            var routeEngine = new ComboBox
            {
                Header = "Claimed engine variant"
            };
            foreach (var name in new[]
            {
                "Unknown / not checked",
                "Other five-cylinder",
                "D5 147 kW",
                "D5 120 kW",
                "3.2 inline six",
                "4.4 V8",
                "Other / unclassified"
            })
                routeEngine.Items.Add(new ComboBoxItem { Content = name });
            routeEngine.SelectedIndex = 0;

            var routeTool = new ComboBox
            {
                Header = "Vendor product claim (not a Dvinholm action)"
            };
            routeTool.Items.Add(new ComboBoxItem { Content = "VDASH" });
            routeTool.Items.Add(new ComboBoxItem { Content = "VDD" });
            routeTool.SelectedIndex = 0;

            var routeResult = new TextBlock
            {
                Text = "No variant comparison yet. This is offline vendor research only.",
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            };
            var routePreview = new Button
            {
                Content = "Compare vendor claims (offline only)"
            };
            routePreview.Click += (_, _) =>
            {
                if (_closing)
                    return;
                var engine = routeEngine.SelectedIndex is >= 0 and <= 6
                    ? (VolvoP2CemClaimedEngine)routeEngine.SelectedIndex
                    : VolvoP2CemClaimedEngine.Unknown;
                var tool = routeTool.SelectedIndex == 1
                    ? VolvoP2CemVendorPinTool.Vdd
                    : VolvoP2CemVendorPinTool.Vdash;
                routeResult.Text = VolvoP2CemVendorPinRouteDisplay.Build(
                    routeYear.Text, routeYearChecked.IsChecked == true,
                    engine, tool);
            };

            void InvalidateRoutePreview() => routeResult.Text =
                "Selection changed. Compare again; no vehicle check was performed.";
            routeYear.TextChanged += (_, _) => InvalidateRoutePreview();
            routeYearChecked.Checked += (_, _) => InvalidateRoutePreview();
            routeYearChecked.Unchecked += (_, _) => InvalidateRoutePreview();
            routeEngine.SelectionChanged += (_, _) => InvalidateRoutePreview();
            routeTool.SelectionChanged += (_, _) => InvalidateRoutePreview();

            var content = new StackPanel { Spacing = 9 };
            content.Children.Add(description);
            content.Children.Add(routeYear);
            content.Children.Add(routeYearChecked);
            content.Children.Add(routeEngine);
            content.Children.Add(routeTool);
            content.Children.Add(routePreview);
            content.Children.Add(routeResult);

            var dialog = new ContentDialog
            {
                XamlRoot = RootLayout.XamlRoot,
                Title = "XC90 P2 CEM PIN readiness (offline only)",
                Content = new ScrollViewer { MaxHeight = 430, Content = content },
                PrimaryButtonText = "Next review step",
                CloseButtonText = "Cancel review",
                DefaultButton = ContentDialogButton.Close
            };
            dialog.PrimaryButtonClick += (_, args) =>
            {
                if (review.Advance())
                {
                    // Keep the dialog open until all four evidence requirements
                    // have been displayed. This is NOT PIN-search progress.
                    args.Cancel = true;
                    description.Text = review.DescribeCurrent() + Environment.NewLine +
                        VolvoP2CemVendorPinRouteResearch.BuildOfflineOverview();
                    if (review.StepNumber == review.TotalSteps)
                        dialog.PrimaryButtonText = "Finish offline review";
                }
            };

            var result = await dialog.ShowAsync();
            if (result != ContentDialogResult.Primary)
                review.Cancel();
            if (!_closing)
                SetStatus(review.State == VolvoP2PinPreviewState.Cancelled
                    ? "Offline P2 PIN readiness review cancelled. No operation started."
                    : "Offline P2 PIN readiness review finished: unsupported. " +
                      "No PIN, credentials, vehicle requests or configuration changes.");
        }
        catch (Exception)
        {
            review.Cancel();
            if (!_closing)
                SetStatus("Could not display offline P2 PIN readiness review. " +
                          "No vehicle or security operation was attempted.");
        }
        finally
        {
            _snapshotInspectionBusy = false;
            if (!_closing)
            {
                P2PinReviewButton.IsEnabled = true;
                P2ConfigCatalogButton.IsEnabled = true;
                InspectSnapshotButton.IsEnabled = true;
                CompareSnapshotsButton.IsEnabled = true;
            }
        }
    }

    private async void P2ConfigCatalog_Click(object sender, RoutedEventArgs e)
    {
        // This is static research text only. Do not touch ECU selection,
        // diagnostic state, CAN/J2534, saved snapshots, or service access.
        if (_snapshotInspectionBusy || _closing)
            return;

        _snapshotInspectionBusy = true;
        P2PinReviewButton.IsEnabled = false;
        P2ConfigCatalogButton.IsEnabled = false;
        InspectSnapshotButton.IsEnabled = false;
        CompareSnapshotsButton.IsEnabled = false;
        try
        {
            // Ephemeral user-proposed value review sits WITHIN the existing
            // offline catalog dialog. It cannot open a vehicle session,
            // change an ECU profile or persist a draft.
            var draftYear = new TextBox
            {
                Header = "Claimed XC90 year (2003-2014; customer values 2003-2006)",
                MaxLength = 4,
                PlaceholderText = "e.g. 2005"
            };
            var draftYearCheck = new CheckBox
            {
                Content = "I separately checked the vehicle's model year (self-report only)"
            };
            var draftKind = new ComboBox
            {
                Header = "Historical customer setting"
            };
            foreach (var name in new[]
            {
                "Heated seat LOW/HIGH (Celsius)",
                "Approach lighting (seconds)",
                "Post-drying (ON/OFF)",
                "Daytime lamps (Flex mode)"
            })
                draftKind.Items.Add(new ComboBoxItem { Content = name });
            draftKind.SelectedIndex = 0;

            var draftValue = new TextBox
            {
                Header = "Proposed historical value (LOW for heated seats)",
                MaxLength = 32,
                PlaceholderText = "e.g. 37 or 30 or ON or FLEX_STANDARD"
            };
            var draftHigh = new TextBox
            {
                Header = "Proposed HIGH seat temperature (Celsius)",
                MaxLength = 3,
                PlaceholderText = "e.g. 41"
            };
            var manualNoteValue = new TextBox
            {
                Header = "Optional MANUAL reference notation (NOT an ECU read)",
                MaxLength = 32,
                PlaceholderText = "Leave empty to preview just the proposal"
            };
            var manualNoteHigh = new TextBox
            {
                Header = "Optional MANUAL reference HIGH (heated seats only)",
                MaxLength = 3,
                PlaceholderText = "e.g. 41"
            };
            draftKind.SelectionChanged += (_, _) =>
            {
                // Never carry a manual note into another parameter category.
                draftValue.Text = string.Empty;
                draftHigh.Text = string.Empty;
                manualNoteValue.Text = string.Empty;
                manualNoteHigh.Text = string.Empty;
                draftHigh.Visibility = draftKind.SelectedIndex == 0
                    ? Visibility.Visible : Visibility.Collapsed;
                manualNoteHigh.Visibility = draftHigh.Visibility;
            };

            var draftResult = new TextBlock
            {
                Text = "No draft preview yet. Values are not current vehicle readings.",
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            };
            var draftPreview = new Button
            {
                Content = "Preview / compare manual notes (offline, no save)"
            };
            // A prior review is no longer valid once any field is edited.
            foreach (var entry in new[]
                { draftYear, draftValue, draftHigh, manualNoteValue, manualNoteHigh })
                entry.TextChanged += (_, _) => draftResult.Text =
                    "Draft changed; review again. Nothing saved or read from the car.";
            draftYearCheck.Checked += (_, _) => draftResult.Text =
                "Year claim changed; review again. No vehicle verification.";
            draftYearCheck.Unchecked += (_, _) => draftResult.Text =
                "Year claim changed; review again. No vehicle verification.";
            draftKind.SelectionChanged += (_, _) => draftResult.Text =
                "Parameter changed; review again. No ECU values are available.";

            draftPreview.Click += (_, _) =>
            {
                if (_closing)
                    return;
                var kind = (VolvoP2CemCustomerParameterKind)draftKind.SelectedIndex;
                var seat = kind == VolvoP2CemCustomerParameterKind.SeatHeaterLowHighCelsius;
                if (!string.IsNullOrEmpty(manualNoteValue.Text) ||
                    !string.IsNullOrEmpty(manualNoteHigh.Text))
                {
                    draftResult.Text = VolvoP2CemManualValueComparison.BuildReadOnlyReport(
                        draftYear.Text, draftYearCheck.IsChecked == true,
                        kind, manualNoteValue.Text,
                        seat ? manualNoteHigh.Text : null,
                        draftValue.Text, seat ? draftHigh.Text : null);
                }
                else
                {
                    draftResult.Text = VolvoP2CemCustomerValueDraftPreview.Build(
                        draftYear.Text, draftYearCheck.IsChecked == true,
                        kind, draftValue.Text, seat ? draftHigh.Text : null);
                }
            };

            // This secondary, offline-only check joins the EXISTING
            // XC90 HS-CAN advisory and Volvo VIDA tool limitation.
            // It never uses selected adapter state or changes CAN speed.
            var transportNetwork = new ComboBox
            {
                Header = "Claimed network (research only)"
            };
            foreach (var name in new[]
            {
                "Not identified", "HS-CAN", "LS-CAN", "Other / K-line"
            })
                transportNetwork.Items.Add(new ComboBoxItem { Content = name });
            transportNetwork.SelectedIndex = 0;

            var transportAdapter = new ComboBox
            {
                Header = "Claimed interface type (NOT detected)"
            };
            foreach (var name in new[]
            {
                "Unspecified", "DiCE", "J2534-1", "J2534-2", "Other"
            })
                transportAdapter.Items.Add(new ComboBoxItem { Content = name });
            transportAdapter.SelectedIndex = 0;

            var transportRate = new ComboBox
            {
                Header = "Proposed rate (NOT applied to adapter)"
            };
            foreach (var name in new[]
            {
                "Unspecified", "125 kbit/s", "250 kbit/s", "500 kbit/s"
            })
                transportRate.Items.Add(new ComboBoxItem { Content = name });
            transportRate.SelectedIndex = 0;

            var transportReport = new TextBlock
            {
                Text = "Transport not checked; no physical interface was detected.",
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            };
            var transportReview = new Button
            {
                Content = "Review legacy transport risks (offline)"
            };
            // Recheck after every change; old results must never be mistaken
            // for a live adapter setting or a validated vehicle identity.
            void InvalidateTransport() => transportReport.Text =
                "Research inputs changed; transport has NOT been verified.";
            draftYear.TextChanged += (_, _) => InvalidateTransport();
            draftYearCheck.Checked += (_, _) => InvalidateTransport();
            draftYearCheck.Unchecked += (_, _) => InvalidateTransport();
            transportNetwork.SelectionChanged += (_, _) => InvalidateTransport();
            transportAdapter.SelectionChanged += (_, _) => InvalidateTransport();
            transportRate.SelectionChanged += (_, _) => InvalidateTransport();
            transportReview.Click += (_, _) =>
            {
                if (_closing)
                    return;
                var yearClaim = draftYear.Text;
                int? year = yearClaim.Length == 4 &&
                    int.TryParse(yearClaim, System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out var parsed) &&
                    yearClaim == parsed.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    ? parsed : null;
                uint? nominalRate = transportRate.SelectedIndex switch
                {
                    1 => 125_000u,
                    2 => 250_000u,
                    3 => 500_000u,
                    _ => null
                };
                var claimedNetwork = (VolvoP2NetworkKind)transportNetwork.SelectedIndex;
                var claimedInterface = (VolvoP2CemDiagnosticInterface)transportAdapter.SelectedIndex;
                // Only user-selected offline context. Never read connected adapter
                // state or convert workshop logical node labels into CAN IDs.
                transportReport.Text = VolvoP2CemTransportResearchPreflight.BuildReadOnlyReport(
                    year, draftYearCheck.IsChecked == true,
                    claimedNetwork, nominalRate, claimedInterface)
                    + Environment.NewLine + Environment.NewLine
                    + VolvoP2CemReadinessMatrix.BuildOfflineReport(
                        year, draftYearCheck.IsChecked == true,
                        claimedNetwork, nominalRate, claimedInterface);
            };

            // A compact, live-filtered OFFLINE label index, deliberately
            // separating vendor advertisements from Volvo service-menu text.
            // Search input is ephemeral and never sent to a vehicle or saved.
            var candidateSearch = new TextBox
            {
                Header = "Find CEM research labels (not VIN / PIN / secrets)",
                MaxLength = VolvoP2CemCatalogSearch.MaximumQueryCharacters,
                PlaceholderText = "e.g. lighting, locking, heater"
            };
            var candidateEvidenceTier = new ComboBox
            {
                Header = "Research evidence source (not ECU support)"
            };
            foreach (var name in new[]
            {
                "All research labels", "Vendor-advertised labels",
                "Volvo-documented service-menu labels"
            })
                candidateEvidenceTier.Items.Add(new ComboBoxItem { Content = name });
            candidateEvidenceTier.SelectedIndex = 0;
            var candidateResults = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            };
            var candidateSummary = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap
            };
            var candidateDetailPicker = new ComboBox
            {
                Header = "Choose a research label for evidence and capability details",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                PlaceholderText = "Select a matching research label"
            };
            var candidateDetailReport = new TextBlock
            {
                Text = "Select a research label. No live CEM values are available.",
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            };
            var matchingCatalogNotes = new Expander
            {
                Header = "Show all matching research labels (offline)",
                IsExpanded = false,
                Content = candidateResults
            };

            VolvoP2CemCatalogEvidenceTier SelectedCandidateTier() =>
                candidateEvidenceTier.SelectedIndex switch
                {
                    1 => VolvoP2CemCatalogEvidenceTier.VendorAdvertisement,
                    2 => VolvoP2CemCatalogEvidenceTier.VolvoPublishedServiceMenu,
                    _ => VolvoP2CemCatalogEvidenceTier.All
                };

            void RefreshCandidates()
            {
                if (_closing) return;
                var tier = SelectedCandidateTier();
                var matches = VolvoP2CemCatalogSearch.Find(candidateSearch.Text, tier);
                candidateResults.Text = VolvoP2CemCatalogSearch.BuildReadOnlyReport(
                    candidateSearch.Text, tier);
                // Never retain a detail card after the query/source changes;
                // the previously selected label may no longer be in scope.
                candidateDetailPicker.Items.Clear();
                candidateDetailPicker.SelectedIndex = -1;
                candidateDetailReport.Text = "Select a research label. No live CEM values are available.";
                foreach (var row in matches)
                    candidateDetailPicker.Items.Add(new ComboBoxItem
                    {
                        Content = row.DisplayName + " [" + row.Tier + "]",
                        Tag = row.ResearchId
                    });
                candidateSummary.Text = matches.Count + " offline research labels match. " +
                    "Select one to see source evidence, unknowns, and disabled operations.";
            }
            candidateDetailPicker.SelectionChanged += (_, _) =>
            {
                if (_closing) return;
                if (candidateDetailPicker.SelectedItem is ComboBoxItem { Tag: string researchId })
                    candidateDetailReport.Text = VolvoP2CemCandidateDetail.BuildReadOnlyReport(
                        researchId, SelectedCandidateTier());
                else
                    candidateDetailReport.Text =
                        "Select a research label. No live CEM values are available.";
            };
            candidateSearch.TextChanged += (_, _) => RefreshCandidates();
            candidateEvidenceTier.SelectionChanged += (_, _) => RefreshCandidates();
            RefreshCandidates();

            // Preserve the complete legacy notes without overwhelming the
            // filter results or pushing other dialog actions off screen.
            var fullCatalogNotes = new Expander
            {
                Header = "Show complete historical CEM research notes (offline)",
                IsExpanded = false,
                Content = new TextBlock
                {
                    Text = VolvoP2ConfigCandidateDisplay.BuildOverview(),
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true
                }
            };

            var catalogContent = new StackPanel { Spacing = 8 };
            foreach (var control in new UIElement[]
            {
                new TextBlock
                {
                    Text = "UNVERIFIED LOCAL RESEARCH ONLY: proposed historical values, " +
                           "never live ECU values or write instructions. No VIN/PIN/secret input.",
                    TextWrapping = TextWrapping.Wrap
                },
                candidateSearch, candidateEvidenceTier, candidateSummary,
                candidateDetailPicker, candidateDetailReport, matchingCatalogNotes,
                draftYear, draftYearCheck, draftKind, draftValue,
                draftHigh, manualNoteValue, manualNoteHigh, draftPreview, draftResult,
                new TextBlock
                {
                    Text = "XC90 P2 CEM LEGACY TRANSPORT RESEARCH (NO CONNECTION)",
                    TextWrapping = TextWrapping.Wrap
                },
                transportNetwork, transportAdapter, transportRate,
                transportReview, transportReport, fullCatalogNotes
            })
                catalogContent.Children.Add(control);

            // User-triggered additional research comparison. The parent
            // dialog is hidden before opening either Windows file picker.
            var revisionCrossCheckButton = new Button
            {
                Content = "Cross-check CEM revision source JSON (offline)",
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            catalogContent.Children.Add(revisionCrossCheckButton);
            var revisionCrossCheckRequested = false;

            var dialog = new ContentDialog
            {
                XamlRoot = RootLayout.XamlRoot,
                Title = "XC90 P2 configuration candidates (offline only)",
                Content = new ScrollViewer
                {
                    MaxHeight = 380,
                    Content = catalogContent
                },
                PrimaryButtonText = "Enter CEM identity (offline)",
                SecondaryButtonText = "Open CEM research JSON...",
                CloseButtonText = "Close",
                DefaultButton = ContentDialogButton.Close
            };
            revisionCrossCheckButton.Click += (_, _) =>
            {
                revisionCrossCheckRequested = true;
                dialog.Hide();
            };
            var choice = await dialog.ShowAsync();
            if (_closing)
                return;
            if (revisionCrossCheckRequested)
                await ShowP2CemRevisionSourceComparisonAsync();
            else if (choice == ContentDialogResult.Primary)
                await ShowP2CemVidaIdentityWorksheetAsync();
            else if (choice == ContentDialogResult.Secondary)
                await ShowP2CemIdentityResearchFileAsync();
            else
                SetStatus("Viewed offline P2 research categories: vendor claims and " +
                    "Volvo-documented service menu names, neither a vehicle configuration. " +
                    "No vehicle data read, PIN requested or ECU data changed.");
        }
        catch (Exception)
        {
            if (!_closing)
                SetStatus("Could not display the offline P2 research catalog. " +
                    "No vehicle or configuration operation was attempted.");
        }
        finally
        {
            _snapshotInspectionBusy = false;
            if (!_closing)
            {
                P2PinReviewButton.IsEnabled = true;
                P2ConfigCatalogButton.IsEnabled = true;
                InspectSnapshotButton.IsEnabled = true;
                CompareSnapshotsButton.IsEnabled = true;
            }
        }
    }


    /// <summary>
    /// Compare two explicitly selected, locally inspected unverified
    /// research files. No profile, CAN/J2534, CEM, PIN or write action.
    /// </summary>
    private async Task ShowP2CemRevisionSourceComparisonAsync()
    {
        try
        {
            var manualPicker = new FileOpenPicker();
            InitializeWithWindow.Initialize(manualPicker,
                WindowNative.GetWindowHandle(this));
            manualPicker.FileTypeFilter.Add(".json");
            var manualFile = await manualPicker.PickSingleFileAsync();
            if (manualFile is null || _closing)
                return;

            var manual = await VolvoP2CemIdentityResearchFileInspection
                .InspectFileAsync(manualFile.Path);
            if (_closing)
                return;

            var sourcePicker = new FileOpenPicker();
            InitializeWithWindow.Initialize(sourcePicker,
                WindowNative.GetWindowHandle(this));
            sourcePicker.FileTypeFilter.Add(".json");
            // One or more independent, user-selected research files. A
            // duplicate source reference is NOT independent confirmation.
            var sourceFiles = await sourcePicker.PickMultipleFilesAsync();
            if (sourceFiles is null || sourceFiles.Count == 0 || _closing)
                return;
            if (sourceFiles.Count > VolvoP2CemRevisionSourceSetReview.MaximumSources)
                throw new InvalidDataException("Too many CEM revision source files.");
            var claims = new List<VolvoP2CemRevisionSourceClaim>(sourceFiles.Count);
            foreach (var sourceFile in sourceFiles)
            {
                if (_closing)
                    return;
                claims.Add(await VolvoP2CemRevisionSourceComparison
                    .InspectFileAsync(sourceFile.Path));
            }
            if (_closing)
                return;

            var result = new ContentDialog
            {
                XamlRoot = RootLayout.XamlRoot,
                Title = "XC90 P2 CEM source-set review (UNVERIFIED)",
                Content = new ScrollViewer
                {
                    MaxHeight = 350,
                    Content = new TextBlock
                    {
                        Text = VolvoP2CemVariantPreReadGate
                            .BuildReadOnlyReport(manual, claims)
                            + Environment.NewLine
                            + VolvoP2CemRevisionSourceSetReview
                            .BuildReadOnlyReport(manual, claims)
                            + Environment.NewLine
                            + VolvoP2CemConfigurationReadPreflight
                            .BuildReadOnlyReport(manual, claims)
                            + Environment.NewLine
                            + VolvoP2CemReadSurfaceEvidence
                            .BuildOfflineReport(manual.ClaimedModelYear),
                        TextWrapping = TextWrapping.Wrap,
                        IsTextSelectionEnabled = true
                    }
                },
                CloseButtonText = "Close",
                DefaultButton = ContentDialogButton.Close
            };
            await result.ShowAsync();
            if (!_closing)
                SetStatus("Reviewed unverified local CEM revision source set. " +
                    "No ECU, PIN, adapter or configuration operation.");
        }
        catch (InvalidDataException)
        {
            if (!_closing)
                SetStatus("Rejected invalid CEM revision source research JSON. " +
                    "No file, profile or vehicle changed.");
        }
        catch (Exception)
        {
            if (!_closing)
                SetStatus("Could not inspect local CEM revision source research JSON. " +
                    "No vehicle connection or configuration operation.");
        }
    }

    /// <summary>
    /// Read-only review of a user-selected, untrusted local JSON research
    /// card. Never applies identifiers to profiles, CAN, J2534 or CEM.
    /// </summary>
    private async Task ShowP2CemIdentityResearchFileAsync()
    {
        try
        {
            var picker = new FileOpenPicker();
            InitializeWithWindow.Initialize(picker,
                WindowNative.GetWindowHandle(this));
            picker.FileTypeFilter.Add(".json");
            var file = await picker.PickSingleFileAsync();
            if (file is null || _closing)
                return;

            var record = await VolvoP2CemIdentityResearchFileInspection
                .InspectFileAsync(file.Path);
            if (_closing)
                return;

            var preview = new ContentDialog
            {
                XamlRoot = RootLayout.XamlRoot,
                Title = "Saved CEM identity research (UNVERIFIED, offline)",
                Content = new ScrollViewer
                {
                    MaxHeight = 350,
                    Content = new TextBlock
                    {
                        Text = VolvoP2CemIdentityResearchFileInspection
                            .BuildReadOnlyReview(record),
                        TextWrapping = TextWrapping.Wrap,
                        IsTextSelectionEnabled = true
                    }
                },
                PrimaryButtonText = "Compare another JSON...",
                SecondaryButtonText = "Pair with DID snapshot...",
                CloseButtonText = "Close",
                DefaultButton = ContentDialogButton.Close
            };
            var choice = await preview.ShowAsync();
            if (_closing)
                return;
            if (choice == ContentDialogResult.Primary)
            {
                await ShowP2CemIdentityResearchComparisonAsync(record);
                return;
            }
            if (choice == ContentDialogResult.Secondary)
            {
                await ShowP2CemPairedResearchIntakeAsync(record);
                return;
            }

            SetStatus("Reviewed saved unverified CEM research JSON offline. " +
                "No profile changed and no ECU/PIN/configuration command sent.");
        }
        catch (InvalidDataException)
        {
            if (!_closing)
                SetStatus("Rejected CEM research JSON: invalid, unsafe or " +
                    "unsupported file. No ECU operation or profile change.");
        }
        catch (Exception)
        {
            if (!_closing)
                SetStatus("Could not open CEM research JSON. Check local " +
                    "file permissions and format. No ECU operation occurred.");
        }
    }

    /// <summary>
    /// Pair a user-selected CEM research card with a separately chosen
    /// historical diagnostic snapshot, without asserting that they belong
    /// to the same module or using any ECU communication.
    /// </summary>
    private async Task ShowP2CemPairedResearchIntakeAsync(
        VolvoP2CemIdentityResearchDocument manualClaim)
    {
        var picker = new FileOpenPicker();
        InitializeWithWindow.Initialize(picker,
            WindowNative.GetWindowHandle(this));
        picker.FileTypeFilter.Add(".json");
        var selected = await picker.PickSingleFileAsync();
        if (selected is null || _closing)
            return;

        var snapshot = await EcuConfigurationSnapshotInspection
            .InspectFileAsync(selected.Path);
        if (_closing)
            return;

        var report = VolvoP2CemPairedResearchIntakeDisplay
            .Build(manualClaim, snapshot);
        // Third-party scanner labels for a claimed year never establish
        // authenticated CEM revision or permissions. Show exact open gaps.
        report += Environment.NewLine +
            VolvoP2CemRevisionEvidencePreflight
                .BuildReadOnlyReport(manualClaim, snapshot);
        // A year/part-number research card and checksum-protected historic
        // DID export do NOT establish a physical CEM. The production
        // revision/DID evidence catalog is intentionally empty; show the
        // explicit revision-scoped read-only gap, without any live request.
        report += Environment.NewLine +
            VolvoP2CemHistoricalDidEvidence.BuildReadOnlyReport(
                manualClaim, snapshot, VolvoP2CemSupportMatrix.ProductionEntries);
        var dialog = new ContentDialog
        {
            XamlRoot = RootLayout.XamlRoot,
            Title = "Paired P2/CEM research (UNVERIFIED, offline)",
            Content = new ScrollViewer
            {
                MaxHeight = 350,
                Content = new TextBlock
                {
                    Text = report,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true
                }
            },
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Close
        };
        await dialog.ShowAsync();
        if (!_closing)
            SetStatus("Reviewed separate CEM identity claim and historical DID metadata " +
                "offline. Neither ECU identity nor configuration compatibility was verified.");
    }

    /// <summary>
    /// A second explicit file choice compares manual research claims only.
    /// The first record remains in memory; neither file is imported, saved,
    /// converted to an ECU identity signature or sent to J2534.
    /// </summary>
    private async Task ShowP2CemIdentityResearchComparisonAsync(
        VolvoP2CemIdentityResearchDocument first)
    {
        var picker = new FileOpenPicker();
        InitializeWithWindow.Initialize(picker,
            WindowNative.GetWindowHandle(this));
        picker.FileTypeFilter.Add(".json");
        var file = await picker.PickSingleFileAsync();
        if (file is null || _closing)
            return;

        var second = await VolvoP2CemIdentityResearchFileInspection
            .InspectFileAsync(file.Path);
        if (_closing)
            return;

        var report = VolvoP2CemIdentityResearchComparison
            .BuildReadOnlyDiff(first, second);
        var dialog = new ContentDialog
        {
            XamlRoot = RootLayout.XamlRoot,
            Title = "Compare CEM research claims (UNVERIFIED, offline)",
            Content = new ScrollViewer
            {
                MaxHeight = 350,
                Content = new TextBlock
                {
                    Text = report,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true
                }
            },
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Close
        };
        await dialog.ShowAsync();
        if (!_closing)
            SetStatus("Compared two offline CEM identity research cards. " +
                "No ECU identity was verified and no profile or vehicle was changed.");
    }

    /// <summary>
    /// Manual, offline VIDA identification notes. Never opens a J2534 session,
    /// imports raw DIDs, saves files or requests sensitive serial/VIN/PIN data.
    /// </summary>
    private async Task ShowP2CemVidaIdentityWorksheetAsync()
    {
        var year = new TextBox { Header = "XC90 model year (claimed)", MaxLength = 4 };
        var hardware = new TextBox { Header = "CEM hardware P/N", MaxLength = 40 };
        var software = new TextBox { Header = "CEM software P/N", MaxLength = 40 };
        var diagnostics = new TextBox
        {
            Header = "CEM diagnostic software P/N",
            MaxLength = 40
        };
        var fromVida = new CheckBox
        {
            Content = "I transcribed these three part numbers from VIDA"
        };
        var fields = new StackPanel { Spacing = 8 };
        fields.Children.Add(new TextBlock
        {
            Text = "Offline research notes only. Do NOT enter VIN, hardware serial, " +
                   "PIN, credentials or ECU response bytes. Source remains unverified.",
            TextWrapping = TextWrapping.Wrap
        });
        fields.Children.Add(year);
        fields.Children.Add(hardware);
        fields.Children.Add(software);
        fields.Children.Add(diagnostics);
        fields.Children.Add(fromVida);

        var enter = new ContentDialog
        {
            XamlRoot = RootLayout.XamlRoot,
            Title = "XC90 P2 CEM identity worksheet (offline)",
            Content = new ScrollViewer { MaxHeight = 380, Content = fields },
            PrimaryButtonText = "Review notes",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close
        };
        if (await enter.ShowAsync() != ContentDialogResult.Primary || _closing)
            return;

        var result = VolvoP2CemVidaIdentityWorksheet.Assess(
            year.Text, hardware.Text, software.Text, diagnostics.Text,
            fromVida.IsChecked == true);

        var canCopy = result.Kind == VolvoP2CemVidaWorksheetKind.ManualClaimUnverified;
        var preview = new ContentDialog
        {
            XamlRoot = RootLayout.XamlRoot,
            Title = "Manual CEM identity: unverified research only",
            Content = new ScrollViewer
            {
                MaxHeight = 350,
                Content = new TextBlock
                {
                    Text = result.Summary,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true
                }
            },
            PrimaryButtonText = canCopy ? "Copy worksheet" : "",
            SecondaryButtonText = canCopy ? "Save research JSON..." : "",
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Close
        };
        if (canCopy)
        {
            preview.PrimaryButtonClick += (_, args) =>
            {
                try
                {
                    var clipboardContent = new DataPackage();
                    clipboardContent.SetText(result.Summary);
                    Clipboard.SetContent(clipboardContent);
                }
                catch (Exception)
                {
                    args.Cancel = true;
                    if (!_closing)
                        SetStatus("Could not copy offline CEM identity notes.");
                }
            };
        }
        var choice = await preview.ShowAsync();
        if (_closing)
            return;

        if (choice == ContentDialogResult.Secondary && canCopy)
        {
            // The WinRT save picker creates a zero-byte placeholder before
            // authorization/path checks. Use the existing path-only picker
            // and atomic writer instead. No file on Cancel.
            try
            {
                var destinationPath = ReportSavePathPicker.PickPath(
                    WindowNative.GetWindowHandle(this),
                    "cem-identity-research", ".json", "JSON");
                if (destinationPath is null || _closing)
                {
                    if (!_closing)
                        SetStatus("CEM identity JSON export cancelled. No file saved.");
                    return;
                }

                await VolvoP2CemIdentityResearchExport.SaveToUserSelectedPathAsync(
                    year.Text, hardware.Text, software.Text, diagnostics.Text,
                    fromVida.IsChecked == true, destinationPath,
                    AppContext.BaseDirectory);
                if (!_closing)
                    SetStatus("Saved unverified manual CEM identity research JSON. " +
                        "Not a verified ECU or a restorable configuration backup.");
            }
            catch (IOException)
            {
                if (!_closing)
                    SetStatus("Could not save CEM research JSON. " +
                        "Choose a writable folder outside the application directory.");
            }
            catch (Exception)
            {
                if (!_closing)
                    SetStatus("CEM research JSON export failed. No ECU operation occurred.");
            }
            return;
        }

        SetStatus(choice == ContentDialogResult.Primary && canCopy
            ? "User-copied claimed CEM part numbers to clipboard. " +
              "No ECU identity or compatibility was verified."
            : "Offline CEM identity worksheet reviewed. " +
              "No diagnostic request, PIN, configuration edit or file write.");
    }

    private async void CompareSnapshots_Click(object sender, RoutedEventArgs e)
    {
        // Both file selections and the comparison are local-only. Never
        // populate any UDS controls, connect to J2534, or transmit CAN.
        if (_snapshotInspectionBusy || _closing)
            return;

        _snapshotInspectionBusy = true;
        P2PinReviewButton.IsEnabled = false;
        P2ConfigCatalogButton.IsEnabled = false;
        InspectSnapshotButton.IsEnabled = false;
        CompareSnapshotsButton.IsEnabled = false;
        try
        {
            SetStatus("Choose the first historical diagnostic JSON snapshot.");
            var firstPicker = new FileOpenPicker();
            InitializeWithWindow.Initialize(firstPicker, WindowNative.GetWindowHandle(this));
            firstPicker.FileTypeFilter.Add(".json");
            var first = await firstPicker.PickSingleFileAsync();
            if (first is null || _closing)
                return;

            var before = await EcuConfigurationSnapshotInspection.InspectFileAsync(first.Path);
            if (_closing)
                return;

            SetStatus("Choose the second historical diagnostic JSON snapshot.");
            var secondPicker = new FileOpenPicker();
            InitializeWithWindow.Initialize(secondPicker, WindowNative.GetWindowHandle(this));
            secondPicker.FileTypeFilter.Add(".json");
            var second = await secondPicker.PickSingleFileAsync();
            if (second is null || _closing)
                return;

            var after = await EcuConfigurationSnapshotInspection.InspectFileAsync(second.Path);
            if (_closing)
                return;

            var report = EcuHistoricalSnapshotComparer.Compare(before, after);
            // Analyze *two historical observations*, not an ECU identity.
            // Do not make the existing snapshot comparison depend on
            // chronology: equal timestamps still permit a normal DID diff.
            var repeatedSummary = before.CapturedAtUtc == after.CapturedAtUtc
                ? "Repeated-DID observation requires distinct UTC capture times; " +
                  "ordinary historical diff is still available."
                : EcuRepeatedDidEvidence.Compare(
                    before.CapturedAtUtc < after.CapturedAtUtc ? before : after,
                    before.CapturedAtUtc < after.CapturedAtUtc ? after : before).Summary;
            var dialog = new ContentDialog
            {
                XamlRoot = RootLayout.XamlRoot,
                Title = "Historical ECU DID comparison (offline)",
                Content = new ScrollViewer
                {
                    MaxHeight = 320,
                    Content = new TextBlock
                    {
                        Text = report.Summary + Environment.NewLine + Environment.NewLine +
                            repeatedSummary,
                        TextWrapping = TextWrapping.Wrap,
                        IsTextSelectionEnabled = true
                    }
                },
                CloseButtonText = "Close",
                DefaultButton = ContentDialogButton.Close
            };
            await dialog.ShowAsync();
            if (!_closing)
                SetStatus($"Compared {report.ComparedCount} historical DID(s); " +
                    $"{report.ChangedCount} DID(s) changed. Values hidden. " +
                    "No ECU request or configuration write was performed.");
        }
        catch (InvalidDataException)
        {
            SetStatus("Historical DID comparison rejected: invalid file, checksum, " +
                "CAN addressing, profile or DID set. No ECU operation was performed.");
        }
        catch (Exception)
        {
            // Never leak raw data, private paths or parser exception content.
            SetStatus("Historical DID comparison failed. Check local JSON files " +
                "and access permissions. No ECU operation was performed.");
        }
        finally
        {
            _snapshotInspectionBusy = false;
            if (!_closing)
            {
                P2PinReviewButton.IsEnabled = true;
                P2ConfigCatalogButton.IsEnabled = true;
                InspectSnapshotButton.IsEnabled = true;
                CompareSnapshotsButton.IsEnabled = true;
            }
        }
    }

    private async void InspectSnapshot_Click(object sender, RoutedEventArgs e)
    {
        // This action is fully offline, including when J2534 is disconnected.
        // Never apply historical CAN IDs, DIDs or profile metadata to the
        // current session, and never transmit a diagnostic request.
        if (_snapshotInspectionBusy || _closing)
            return;

        _snapshotInspectionBusy = true;
        P2PinReviewButton.IsEnabled = false;
        P2ConfigCatalogButton.IsEnabled = false;
        InspectSnapshotButton.IsEnabled = false;
        CompareSnapshotsButton.IsEnabled = false;
        try
        {
            var picker = new FileOpenPicker();
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            picker.FileTypeFilter.Add(".json");
            var selectedFile = await picker.PickSingleFileAsync();
            if (selectedFile is null || _closing)
                return;

            var inspected = await EcuConfigurationSnapshotInspection.InspectFileAsync(
                selectedFile.Path);
            if (_closing)
                return;

            var summary = EcuSnapshotInspectionDisplay.Build(inspected);
            // This second text is a deliberately redacted research *intake*,
            // never a supported CEM identification or decoded option map.
            var researchSummary = EcuCemResearchIntakeDisplay.Build(inspected);
            bool copiedResearchSummary = false;
            var dialog = new ContentDialog
            {
                XamlRoot = RootLayout.XamlRoot,
                Title = "Historical ECU DID snapshot (read-only)",
                Content = new ScrollViewer
                {
                    MaxHeight = 320,
                    Content = new TextBlock
                    {
                        Text = summary + Environment.NewLine + Environment.NewLine +
                            "Optional P2/CEM research metadata (select Copy to share):" +
                            Environment.NewLine + researchSummary,
                        TextWrapping = TextWrapping.Wrap,
                        IsTextSelectionEnabled = true
                    }
                },
                PrimaryButtonText = "Copy sanitized research metadata",
                SecondaryButtonText = "Save redacted DID inventory TXT",
                CloseButtonText = "Close",
                DefaultButton = ContentDialogButton.Close
            };
            dialog.PrimaryButtonClick += (_, args) =>
            {
                // Copy only on explicit user action. Clipboard may outlive the
                // app, and even CAN addresses/DID lengths can fingerprint a car.
                try
                {
                    var content = new DataPackage();
                    content.SetText(researchSummary);
                    Clipboard.SetContent(content);
                    copiedResearchSummary = true;
                }
                catch (Exception)
                {
                    args.Cancel = true;
                    if (!_closing)
                        SetStatus("Could not copy historical research metadata. " +
                            "No file or vehicle data was changed.");
                }
            };

            var choice = await dialog.ShowAsync();
            if (_closing)
                return;

            if (choice == ContentDialogResult.Secondary)
            {
                // Path-only Save As and guarded atomic writer. No empty file
                // on Cancel, no automatic persistence, no ECU request.
                var destination = ReportSavePathPicker.PickPath(
                    WindowNative.GetWindowHandle(this),
                    "did-inventory-redacted", ".txt", "Text");
                if (destination is null || _closing)
                {
                    if (!_closing)
                        SetStatus("Redacted DID report cancelled. No file was created.");
                    return;
                }

                await EcuSanitizedDidReport.SaveAsync(
                    inspected, destination, AppContext.BaseDirectory);
                if (!_closing)
                    SetStatus("Saved a redacted historical DID inventory. " +
                        "No raw DID bytes, profile metadata, CAN addresses or VIN were exported. " +
                        "Review DID identifiers and lengths before sharing.");
                return;
            }

            if (!_closing)
                SetStatus(copiedResearchSummary
                    ? "Copied historical CEM research metadata (CAN and DID lengths). " +
                      "Review before sharing; no raw DID bytes or profile names copied."
                    : "Local diagnostic snapshot verified against its SHA-256. " +
                      "No vehicle data was imported, restored or transmitted.");
        }
        catch (InvalidDataException)
        {
            SetStatus("Local diagnostic snapshot rejected: invalid format, data or SHA-256. " +
                "No vehicle data was imported.");
        }
        catch (Exception)
        {
            // Do not echo untrusted paths, raw DID values or exception content
            // into the application's global status line.
            SetStatus("Could not inspect or save the selected diagnostic snapshot report. " +
                "Check the file, access permissions and disk. No ECU operation occurred.");
        }
        finally
        {
            _snapshotInspectionBusy = false;
            if (!_closing)
            {
                P2PinReviewButton.IsEnabled = true;
                P2ConfigCatalogButton.IsEnabled = true;
                InspectSnapshotButton.IsEnabled = true;
                CompareSnapshotsButton.IsEnabled = true;
            }
        }
    }

    private void ClearProfileInputs()
    {
        // A cleared catalog/selection must not leave CAN IDs or a DID from a
        // previously selected profile looking like they belong to no profile.
        UdsRequestId.Text = string.Empty;
        UdsResponseId.Text = string.Empty;
        UdsDid.Text = string.Empty;
        CanIdFormat.SelectedIndex = -1;
    }

    private void InvalidateProfileContext()
    {
        // Selection is authoritative NOW, not when deferred TextBox updates
        // run. Even an A -> B -> A switch must invalidate the first read.
        ClearDiagnosticReadResult();
        // Cancellation is cooperative: this can stop remaining snapshot DID
        // requests, but cannot retract a request already sent to an ECU.
        _udsCts?.Cancel();
        RefreshSnapshotCaptureAvailability();
    }

    private void ProfileSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingProfiles)
            return;

        // Invalidate pending output before the queued profile apply. Without
        // this, two profiles with identical CAN IDs could retain an in-flight
        // VIN/DID/DTC response or a snapshot during a fast A -> B -> A switch.
        InvalidateProfileContext();
        // Drop prior queued applies after each selection (not only filtering).
        _profileFilterGeneration++;
        EditProfileButton.IsEnabled = ProfileSelector.SelectedItem is EcuProfile;

        // WinUI can raise selection notifications while the ComboBox is still
        // reconciling its selected item. Apply the final selection on the UI
        // queue so returning to a profile always restores its saved values,
        // rather than leaving a manually edited ID in the TextBox.
        var generation = _profileFilterGeneration;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_loadingProfiles || generation != _profileFilterGeneration)
                return;

            ApplySelectedProfile(ProfileSelector.SelectedItem as EcuProfile);
        });
    }

    private void ApplySelectedProfile(EcuProfile? profile)
    {
        EditProfileButton.IsEnabled = profile is not null;
        if (profile is null)
        {
            ClearProfileInputs();
            EcuInfoText.Text = "No ECU profile selected.";
            SetUdsEnabled(_connected && !_closing);
            return;
        }

        UdsRequestId.Text = profile.RequestId.ToString(profile.IsExtended ? "X8" : "X3");
        UdsResponseId.Text = profile.ResponseId.ToString(profile.IsExtended ? "X8" : "X3");
        CanIdFormat.SelectedIndex = profile.IsExtended ? 1 : 0;
        UdsDid.Text = profile.ReadableDataIdentifiers.Count > 0
            ? profile.ReadableDataIdentifiers.Order().First().ToString("X4")
            : string.Empty;

        EcuInfoText.Text = EcuProfileCatalogSearch.Describe(profile);
        // The replacement values may equal the previous text, so WinUI may
        // not raise TextChanged. Always recalculate read-button availability.
        SetUdsEnabled(_connected && !_closing);
        SetStatus(EcuProfileActivity.Message(EcuProfileActivityKind.Applied));
    }


    private static string CanBaudRateSettingsFile => Path.Combine(
        DvinholmUserDataDirectory.Current,
        "can-baud-rate.txt");

    private void LoadSavedBaudRate()
    {
        uint baudRate;
        try
        {
            baudRate = new CanBaudRateStore(CanBaudRateSettingsFile).Load();
        }
        catch (IOException)
        {
            baudRate = CanBaudRateStore.DefaultBaudRate;
        }
        catch (UnauthorizedAccessException)
        {
            baudRate = CanBaudRateStore.DefaultBaudRate;
        }

        foreach (var item in BaudRate.Items.OfType<ComboBoxItem>())
        {
            if (uint.TryParse(item.Tag?.ToString(), out var itemBaudRate) && itemBaudRate == baudRate)
            {
                BaudRate.SelectedItem = item;
                return;
            }
        }

        BaudRate.SelectedIndex = 0;
    }

    private void BaudRate_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        InvalidateAdapterConnectionFailure();
        if (BaudRate.SelectedItem is not ComboBoxItem item ||
            !uint.TryParse(item.Tag?.ToString(), out var baudRate))
            return;

        try
        {
            new CanBaudRateStore(CanBaudRateSettingsFile).Save(baudRate);
        }
        catch (IOException)
        {
            // Keep the UI responsive; Connect will still validate the selected rate.
        }
        catch (UnauthorizedAccessException)
        {
            // Settings are a convenience, not a prerequisite for connecting.
        }
    }

    private static string DllPathSettingsFile => Path.Combine(
        DvinholmUserDataDirectory.Current,
        "j2534-dll-path.txt");

    private static string LoadSavedDllPath()
    {
        try
        {
            return new J2534DllPathStore(DllPathSettingsFile).Load();
        }
        catch (IOException)
        {
            return string.Empty;
        }
        catch (UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    private void DllPath_TextChanged(object sender, TextChangedEventArgs e)
    {
        InvalidateAdapterConnectionFailure();
        try
        {
            new J2534DllPathStore(DllPathSettingsFile).Save(DllPath.Text);
        }
        catch (IOException)
        {
            // Keep the UI responsive; Connect will still validate the path.
        }
        catch (UnauthorizedAccessException)
        {
            // Settings are a convenience, not a prerequisite for connecting.
        }
        // Manual edits invalidate a previously selected registration hint.
        // No registry rescan or native driver call is required.
        RefreshJ2534RegistrationHint();
    }

    private void InvalidateAdapterConnectionFailure()
    {
        var wasVisible = _adapterConnectionFailure.Current.HasValue;
        _adapterConnectionFailure.Reset();
        if (wasVisible)
            RefreshLocalAdapterMetadataLanguage();
    }

    private void RefreshJ2534Devices_Click(object sender, RoutedEventArgs e) =>
        RefreshJ2534Devices(updateStatus: true);

    private J2534AdapterAuditSummary? _lastJ2534ArchitectureAudit;

    private void RefreshJ2534ArchitectureAuditPresentation()
    {
        if (J2534ArchitectureAuditText is null || J2534ArchitectureAuditExpander is null)
            return;
        // Keep the complete localized audit label visible at fixed 1280 DIP:
        // the Expander header presents a wrapping TextBlock, not clipped text.
        J2534ArchitectureAuditHeaderText.Text = L(
            "Аудит разрядности драйверов (офлайн)",
            "Driver architecture audit (offline)");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(
            J2534ArchitectureAuditExpander, J2534ArchitectureAuditHeaderText.Text);
        J2534ArchitectureAuditText.Text = _lastJ2534ArchitectureAudit is { } summary
            ? J2534AdapterAuditReport.Format(summary, _unifiedEnglish, Environment.Is64BitProcess)
            : L("Записи драйверов ещё не проверялись.",
                "Driver registrations have not been inspected.");
    }

    private void RefreshJ2534Devices(bool updateStatus)
    {
        var selectedPath = (J2534Devices.SelectedItem as J2534Device)?.DllPath;
        // Read both views and the physical PE headers. Never offer an x86
        // vendor DLL as directly loadable by the unified x64 executable.
        var audit = J2534DeviceDiscovery.AuditRegisteredDevices();
        _lastJ2534ArchitectureAudit = J2534AdapterAuditReport.Assess(
            audit, Environment.Is64BitProcess);
        RefreshJ2534ArchitectureAuditPresentation();
        var devices = J2534DeviceDiscovery.SelectCompatible(
            audit, Environment.Is64BitProcess);

        _j2534Devices.Clear();
        foreach (var device in devices)
            _j2534Devices.Add(device);

        var selectedIndex = selectedPath is null
            ? -1
            : _j2534Devices.ToList().FindIndex(device =>
                string.Equals(device.DllPath, selectedPath, StringComparison.OrdinalIgnoreCase));

        J2534Devices.SelectedIndex = selectedIndex;
        if (selectedIndex < 0 && devices.Count == 1)
            J2534Devices.SelectedIndex = 0;
        // Clearing the selector must not leave a stale DiCE/Mongoose hint.
        RefreshJ2534RegistrationHint();

        if (updateStatus)
        {
            var otherBitness = audit.Count(entry =>
                Environment.Is64BitProcess
                    ? entry.Architecture == J2534PeArchitecture.X86
                    : entry.Architecture == J2534PeArchitecture.X64);
            var unsafeImages = audit.Count(entry =>
                entry.Architecture is J2534PeArchitecture.Unknown or
                    J2534PeArchitecture.Arm64);
            var message = L(
                $"Совместимых J2534 DLL: {devices.Count}. Несовместимая разрядность: {otherBitness}, неподдерживаемые/нечитаемые: {unsafeImages}. Для подключения выберите DLL нужной разрядности.",
                $"Compatible J2534 DLLs: {devices.Count}. Wrong bitness: {otherBitness}, unsupported/unreadable: {unsafeImages}. Select a DLL matching this process.");
            SetStatus(message);
        }
    }

    private void RefreshJ2534RegistrationHint()
    {
        if (ConnectionRegistrationHintText is null || J2534Devices is null || DllPath is null)
            return;
        ConnectionRegistrationHintText.Text = J2534RegistrationIdentity.Caption(
            J2534Devices.SelectedItem as J2534Device, DllPath.Text, _unifiedEnglish);
    }

    private void RefreshLocalAdapterMetadataLanguage()
    {
        // Display sensitive vendor-reported values exclusively inside the
        // Connection workspace. Never route them through public SetStatus.
        if (AdapterMetadataText is null) return;
        AdapterMetadataText.Text = _adapterMetadataConnected && _connected && _session.IsConnected
            ? J2534ConnectionPresentation.LocalDetails(
                _session.AdapterVersion, _session.AdapterCapabilities, _unifiedEnglish)
            : _adapterConnectionFailure.Current is { } failure
                ? J2534ConnectionPresentation.LocalConnectionFailure(failure, _unifiedEnglish)
                : J2534ConnectionPresentation.DisconnectedDetailsForLanguage(_unifiedEnglish);
        RefreshJ2534RegistrationHint();
    }

    private void J2534Device_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (J2534Devices.SelectedItem is J2534Device device)
            DllPath.Text = device.DllPath;
        RefreshJ2534RegistrationHint();
    }


    // Passive ECU observations are immutable vehicle evidence. Only their UI
    // captions are translated, with no rescan or changes to RX/TX data.
    private sealed class EcuRow : System.ComponentModel.INotifyPropertyChanged
    {
        private bool _english;

        public UdsEcuCandidate Candidate { get; }
        public string Response => Candidate.ResponseId.ToString(Candidate.IsExtended ? "X8" : "X3");
        public string Request => Candidate.RequestId?.ToString(Candidate.IsExtended ? "X8" : "X3") ?? "-";
        public string RequestNote => Candidate.RequestIdNote;
        public string Type => Candidate.IsExtended ? "29-bit" : "11-bit";
        public int Frames => Candidate.ResponseCount;
        public string MaxPayload => Candidate.MaxDataLength?.ToString() ?? "-";
        public string FramesCaption => AuroraEcuInventoryCaptions.Frames(_english);
        public string MaxPayloadCaption => AuroraEcuInventoryCaptions.MaxPayload(_english);
        public string RequestBasis => AuroraEcuInventoryCaptions.RequestBasis(
            _english, Candidate.RequestId is not null);

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        internal EcuRow(UdsEcuCandidate candidate, bool english)
        {
            Candidate = candidate;
            _english = english;
        }

        internal void SetPresentationLanguage(bool english)
        {
            if (_english == english) return;
            _english = english;
            PropertyChanged?.Invoke(this,
                new System.ComponentModel.PropertyChangedEventArgs(nameof(FramesCaption)));
            PropertyChanged?.Invoke(this,
                new System.ComponentModel.PropertyChangedEventArgs(nameof(MaxPayloadCaption)));
            PropertyChanged?.Invoke(this,
                new System.ComponentModel.PropertyChangedEventArgs(nameof(RequestBasis)));
        }
    }

    private async void Discover_Click(object sender, RoutedEventArgs e)
    {
        if (!_connected) return;

        if (_discoveryCts is not null) return;

        // ECU discovery and active UDS requests share the same CAN bus.
        // Serialize them so passive discovery cannot overlap a diagnostic request.
        if (!await _udsGate.WaitAsync(0))
        {
            SetPassiveDiscoveryStatus("Уже выполняется запрос UDS",
                "UDS request is already running");
            return;
        }

        var cts = new CancellationTokenSource();
        _discoveryCts = cts;
        DiscoverButton.IsEnabled = false;
        CancelDiscoveryButton.IsEnabled = true;
        ConnectButton.IsEnabled = false;
        SetUdsEnabled(false);
        SetPassiveDiscoveryStatus("Сканирование...", "Scanning...");
        ClearDiagnosticReadResult();
        ClearPassiveDiscoverySelection();

        try
        {
            var discovery = new UdsEcuDiscovery(_session.Bus);
            _discoveryTask = discovery.ScanAsync(TimeSpan.FromSeconds(8), cts.Token);
            var found = await _discoveryTask;

            ShowDiscoveredEcus(found, complete: true);
            SetPassiveDiscoveryStatus(
                UdsPassiveEcuListPresentation.ScanSummary(found.Count, true, english: false),
                UdsPassiveEcuListPresentation.ScanSummary(found.Count, true, english: true));

            SetStatus(UdsPassiveDiscoveryActivity.Message(UdsPassiveDiscoveryOutcome.Completed));
        }
        catch (UdsEcuDiscoveryCancelledException ex)
        {
            ShowDiscoveredEcus(ex.Candidates, complete: false);
            var cancelledRu = "Отменено · " +
                UdsPassiveEcuListPresentation.ScanSummary(ex.Candidates.Count, false, english: false);
            var cancelledEn = "Cancelled · " +
                UdsPassiveEcuListPresentation.ScanSummary(ex.Candidates.Count, false, english: true);
            if (ex.DroppedFrameCount > 0)
            {
                cancelledRu += $" · потеряно кадров: {ex.DroppedFrameCount}";
                cancelledEn += $" · {ex.DroppedFrameCount} frame(s) dropped";
            }
            SetPassiveDiscoveryStatus(cancelledRu, cancelledEn);
            // Discovery exception messages are implementation details. The
            // status is mirrored to Aurora, so use a fixed outcome instead.
            SetStatus(UdsPassiveDiscoveryActivity.Message(UdsPassiveDiscoveryOutcome.CancelledWithObservations));
        }
        catch (UdsEcuDiscoveryIncompleteException ex)
        {
            ShowDiscoveredEcus(ex.Candidates, complete: false);
            SetPassiveDiscoveryStatus(
                UdsPassiveEcuListPresentation.ScanSummary(ex.Candidates.Count, false, english: false) +
                    $" · потеряно кадров: {ex.DroppedFrameCount}",
                UdsPassiveEcuListPresentation.ScanSummary(ex.Candidates.Count, false, english: true) +
                    $" · {ex.DroppedFrameCount} frame(s) dropped");
            SetStatus(UdsPassiveDiscoveryActivity.Message(UdsPassiveDiscoveryOutcome.IncompleteWithDrops));
        }
        catch (OperationCanceledException)
        {
            // Cancellation before the scan worker starts has no observations
            // to preserve.
            SetPassiveDiscoveryStatus("Отменено · результатов сканирования нет",
                "Cancelled · no scan results available");
            SetStatus(UdsPassiveDiscoveryActivity.Message(UdsPassiveDiscoveryOutcome.CancelledBeforeStart));
        }
        catch (Exception)
        {
            SetPassiveDiscoveryStatus("Ошибка сканирования", "Failed");
            SetStatus(UdsPassiveDiscoveryActivity.Message(UdsPassiveDiscoveryOutcome.Failed));
        }
        finally
        {
            _discoveryTask = null;
            _discoveryCts = null;
            cts.Dispose();
            CancelDiscoveryButton.IsEnabled = false;
            DiscoverButton.IsEnabled = _connected;
            ConnectButton.IsEnabled = true;
            _udsGate.Release();
            SetUdsEnabled(_connected);
        }
    }

    private void ClearPassiveDiscoverySelection()
    {
        // Never carry a guessed address across scans or adapter sessions.
        _ecuScanComplete = false;
        _hasEcuScanOutcome = false;
        EcusView.IsEnabled = false;
        EcuSelector.IsEnabled = false;
        EcusView.SelectedIndex = -1;
        EcuSelector.SelectedIndex = -1;
        _ecus.Clear();
        ClearAuroraEcuObservationRail();
        EcuSelector.Items.Clear();
        UdsRequestId.Text = string.Empty;
        UdsResponseId.Text = string.Empty;
        EcuSelectionInfo.Text = L(
            "Нет подтверждённого выбора ECU. Пассивные ответы не устанавливают идентичность блока.",
            "No verified ECU selection. Passive observations do not identify a module.");
    }

    private void ShowDiscoveredEcus(IReadOnlyList<UdsEcuCandidate> found, bool complete)
    {
        ClearPassiveDiscoverySelection();
        foreach (var candidate in found)
        {
            var row = new EcuRow(candidate, _unifiedEnglish);
            _ecus.Add(row);
            // Keep selected ComboBoxItem identity stable when its RU/EN caption changes.
            EcuSelector.Items.Add(new ComboBoxItem
            {
                Content = UdsPassiveEcuListPresentation.SelectorLabel(
                    candidate, complete, _unifiedEnglish)
            });
        }

        // Incomplete scans are visible but never selectable; complete scans
        // require explicit selection and manual TX address verification.
        _ecuScanComplete = complete;
        _hasEcuScanOutcome = true;
        EcusView.IsEnabled = complete && found.Count > 0;
        EcuSelector.IsEnabled = complete && found.Count > 0;
        EcuSelectionInfo.Text = UdsPassiveEcuListPresentation.ScanSummary(
            found.Count, complete, _unifiedEnglish);
        ShowAuroraEcuObservationRail(found, complete);
    }

    private void SetPassiveDiscoveryStatus(string russian, string english)
    {
        _ecuDiscoveryStatusRu = russian;
        _ecuDiscoveryStatusEn = english;
        DiscoveryStatus.Text = L(russian, english);
    }

    private void RefreshPassiveDiscoveryLanguage()
    {
        // Never replace or clear ComboBox items: that would change the selected
        // index and could clear the session-scoped read results.
        DiscoveryStatus.Text = L(_ecuDiscoveryStatusRu, _ecuDiscoveryStatusEn);
        for (var i = 0; i < _ecus.Count && i < EcuSelector.Items.Count; i++)
        {
            if (EcuSelector.Items[i] is ComboBoxItem item)
                item.Content = UdsPassiveEcuListPresentation.SelectorLabel(
                    _ecus[i].Candidate, _ecuScanComplete, _unifiedEnglish);
        }

        if (_ecuScanComplete && EcusView.SelectedItem is EcuRow selected)
            EcuSelectionInfo.Text = UdsPassiveEcuListPresentation.SelectionDetails(
                selected.Candidate, _unifiedEnglish);
        else if (_hasEcuScanOutcome)
            EcuSelectionInfo.Text = UdsPassiveEcuListPresentation.ScanSummary(
                _ecus.Count, _ecuScanComplete, _unifiedEnglish);
        else
            EcuSelectionInfo.Text = L(
                "Нет подтверждённого выбора ECU. Пассивные ответы не устанавливают идентичность блока.",
                "No verified ECU selection. Passive observations do not identify a module.");
    }

    private void CancelDiscovery_Click(object sender, RoutedEventArgs e)
    {
        _discoveryCts?.Cancel();
        SetPassiveDiscoveryStatus("Отмена сканирования...", "Cancelling...");
        CancelDiscoveryButton.IsEnabled = false;
    }

    private void Ecu_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ecuScanComplete || EcusView.SelectedItem is not EcuRow row)
            return;

        ApplyEcuSelection(row, EcusView.SelectedIndex);
    }

    private void EcuSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var index = EcuSelector.SelectedIndex;
        if (!_ecuScanComplete || index < 0 || index >= _ecus.Count)
            return;

        EcusView.SelectedIndex = index;
        ApplyEcuSelection(_ecus[index], index);
    }

    private void ApplyEcuSelection(EcuRow row, int index)
    {
        if (!_ecuScanComplete || index < 0 || index >= _ecus.Count ||
            !ReferenceEquals(_ecus[index], row))
            return;

        // Selection invalidates any read result of the prior response ID.
        ClearDiagnosticReadResult();
        // The passive scan only observed the RX ID; the inferred TX ID
        // stays BLANK until independently verified and manually entered.
        UdsRequestId.Text = string.Empty;
        UdsResponseId.Text = UdsPassiveEcuListPresentation.Hex(
            row.Candidate.ResponseId, row.Candidate.IsExtended);
        CanIdFormat.SelectedIndex = row.Candidate.IsExtended ? 1 : 0;
        EcuSelectionInfo.Text = UdsPassiveEcuListPresentation.SelectionDetails(
            row.Candidate, _unifiedEnglish);
        HighlightAuroraEcuObservation(index);

        if (EcuSelector.SelectedIndex != index)
            EcuSelector.SelectedIndex = index;
    }

    private void SetUdsEnabled(bool enabled)
    {
        // XAML may emit TextChanged before all named controls are ready.
        if (ReadDidButton is null || ReadVinButton is null ||
            ReadDtcButton is null || UdsReadinessHint is null)
            return;

        // An observed RX address or a connected adapter alone does not
        // authorize a diagnostic request. Never arm a guessed/default TX ID.
        var connected = enabled && _connected && _session.IsConnected && !_closing;
        var ready = UdsReadAddressReadiness.CanRead(
            connected,
            _udsGate.CurrentCount == 0 || _discoveryCts is not null,
            DvinholmUserDataDirectory.IsAcceptanceLaunch,
            CanIdFormat?.SelectedIndex ?? -1,
            UdsRequestId?.Text,
            UdsResponseId?.Text);
        ReadVinButton.IsEnabled = ready;
        ReadDtcButton.IsEnabled = ready && TryGetSelectedDtcStatusMask(out _);
        ReadDidButton.IsEnabled = ready &&
            UdsReadAddressReadiness.ValidDid(UdsDid?.Text);
        _udsReadinessConnected = connected;
        _udsReadinessReady = ready;
        RefreshUdsReadinessHint();
        RefreshSnapshotCaptureAvailability();
#if DVINHOLM_DEVELOPMENT_FEATURES
        RefreshCemPartReadAvailability();
#endif
    }

    private void RefreshUdsReadinessHint()
    {
        // Re-translate the last evaluated result. Never re-arm reads,
        // perform diagnostics or infer TX addresses from passive RX.
        if (UdsReadinessHint is null) return;
        UdsReadinessHint.Text = UdsReadinessCaption.Text(
            _udsReadinessConnected, _udsReadinessReady, _unifiedEnglish);
    }

    private long ClearDiagnosticReadResult()
    {
        // All handlers below run on the UI dispatcher. Invalidate the in-flight
        // generation before clearing so a late UDS completion cannot redisplay
        // sensitive VIN, DID bytes or DTCs under changed ECU inputs.
        var generation = _udsResultLifetime.Invalidate();
        ClearAuroraDtcTable();
#if DVINHOLM_DEVELOPMENT_FEATURES
        ClearCemPinMaterial();
#endif
        if (DiagnosticResultText is not null && DiagnosticResultExpander is not null)
        {
            DiagnosticResultText.Text = UdsDiagnosticReadResultPresentation.NoCompletedResult;
            DiagnosticResultExpander.IsExpanded = false;
        }
        // Input edits may happen while the worker is still in flight.
        // Update activity now; a late success/failure must not overwrite it.
        if (_udsCts is not null)
            SetStatus("Diagnostic context changed; pending UDS output will be discarded.");
        return generation;
    }

    private void ClearDiagnosticResult_Click(object sender, RoutedEventArgs e)
    {
        ClearDiagnosticReadResult();
        SetStatus("Diagnostic result cleared. Pending output will be discarded; no ECU command sent.");
    }

    private void SnapshotCanIdTextChanged(object sender, TextChangedEventArgs e)
    {
        ClearDiagnosticReadResult();
        SetUdsEnabled(_connected && !_closing);
    }

    private void SnapshotCanIdFormatChanged(object sender, SelectionChangedEventArgs e)
    {
        ClearDiagnosticReadResult();
        SetUdsEnabled(_connected && !_closing);
    }

    private void UdsDid_TextChanged(object sender, TextChangedEventArgs e)
    {
        ClearDiagnosticReadResult();
        SetUdsEnabled(_connected && !_closing);
    }

    private void DtcStatusMask_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // The selected filter is part of the diagnostic input context.
        // A late response to the old request must not overwrite a new choice.
        ClearDiagnosticReadResult();
        SetUdsEnabled(_connected && !_closing);
    }

    private bool TryGetSelectedDtcStatusMask(out byte statusMask) =>
        UdsDtcStatusMaskSelection.TryParseTag(
            (DtcStatusMaskSelector?.SelectedItem as ComboBoxItem)?.Tag?.ToString(),
            out statusMask);

    private bool CanCaptureSelectedSnapshot(EcuProfile? profile, bool busy)
    {
        if (CanIdFormat is null || UdsRequestId is null || UdsResponseId is null)
            return false;

        bool? extended = CanIdFormat.SelectedIndex switch
        {
            0 => false,
            1 => true,
            _ => null
        };

        uint? requestId = null;
        uint? responseId = null;
        if (extended is bool format &&
            TryParseCanId(UdsRequestId.Text, format, out var request, out _) &&
            TryParseCanId(UdsResponseId.Text, format, out var response, out _))
        {
            requestId = request;
            responseId = response;
        }

        return EcuSnapshotCaptureUiGate.CanCapture(
            profile, _connected && _session.IsConnected && !_closing,
            DvinholmUserDataDirectory.IsAcceptanceLaunch, busy,
            requestId, responseId, extended);
    }

    private void RefreshSnapshotCaptureAvailability()
    {
        // XAML may fire its initial TextChanged/SelectionChanged before all
        // named controls exist. Never enable an action on partial UI state.
        if (CaptureSnapshotButton is null || ProfileSelector is null)
            return;

        CaptureSnapshotButton.IsEnabled = CanCaptureSelectedSnapshot(
            ProfileSelector.SelectedItem as EcuProfile,
            _udsGate.CurrentCount == 0 || _discoveryCts is not null);
    }

    private bool TryGetUdsClient(out UdsClient? client, out string error)
    {
        client = null;
        error = string.Empty;

        // Button readiness is only a convenience. Recheck all addressing at
        // channel creation, including distinct TX/RX IDs, before subscribing.
        if (!UdsChannelStartPreflight.TryPrepare(
                _connected && _session.IsConnected, CanIdFormat.SelectedIndex,
                UdsRequestId.Text, UdsResponseId.Text,
                out var requestId, out var responseId, out var canExtendedId,
                out error))
            return false;

        try
        {
            var channel = new IsoTpChannel(
                _session.Bus,
                new IsoTpChannel.Options(requestId, responseId, canExtendedId));

            client = new UdsClient(channel);
            return true;
        }
        catch (Exception)
        {
            // Even sanitized vendor exceptions may contain paths or response
            // data. This text is mirrored on the public Aurora home screen.
            error = UdsChannelStartPreflight.ChannelFailureActivity;
            return false;
        }
    }

    internal static bool TryParseCanId(string text, bool extended, out uint id, out string error)
    {
        error = string.Empty;
        id = 0;

        var value = text.Trim();
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            value = value[2..];
        var maxId = extended ? 0x1FFFFFFFu : 0x7FFu;
        if (string.IsNullOrWhiteSpace(value) ||
            !uint.TryParse(value, System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out id) ||
            id > maxId)
        {
            error = extended
                ? "29-bit CAN ID must be a hexadecimal value between 00000000 and 1FFFFFFF."
                : "11-bit CAN ID must be a hexadecimal value between 000 and 7FF.";
            id = 0;
            return false;
        }

        return true;
    }

#if DVINHOLM_DEVELOPMENT_FEATURES
    private bool CanUseOfflineUdsSample() =>
        !_closing && !_connected && _demoTimer is null && _udsGate.CurrentCount > 0;

    private void PreviewUdsSample_Click(object sender, RoutedEventArgs e)
    {
        // A preview is independent of the live J2534/UDS stack. Keep it
        // distinct from real diagnostic output and from the CAN demo feed.
        if (!CanUseOfflineUdsSample())
        {
            SetStatus("OFFLINE UDS preview requires a disconnected, idle session. " +
                "Stop the CAN demo and any active diagnostic operation first.");
            return;
        }

        SetStatus(UdsOfflineSample.Format());
    }

    private async void ExportOfflineUdsTxt_Click(object sender, RoutedEventArgs e)
    {
        // Export only the *fixed synthetic fixture*. Do not export StatusText:
        // it can contain actual VIN, DID or DTC results in a live session.
        if (!CanUseOfflineUdsSample())
        {
            SetStatus("OFFLINE UDS TXT export requires a disconnected, idle session. " +
                "Stop the CAN demo and any active diagnostic operation first.");
            return;
        }

        try
        {
            // The WinRT FileSavePicker creates an empty placeholder on Save,
            // even when our destination guard rejects the selected folder.
            // Pick ONLY a path; do not create a file until checks have passed.
            var destinationPath = ReportSavePathPicker.PickPath(
                WindowNative.GetWindowHandle(this),
                UdsOfflineTextReport.SuggestedFileName, ".txt", "Text");
            if (destinationPath is null)
                return; // Cancel leaves the filesystem completely untouched.

            // UI may have changed while the picker was open. In all cases the
            // exported text comes from the immutable synthetic fixture.
            if (!CanUseOfflineUdsSample())
            {
                SetStatus("OFFLINE UDS TXT export cancelled: the session is no longer idle.");
                return;
            }

            // Files inside the app's installation tree can be removed by the
            // in-place updater. Never write report contents to that tree.
            if (ReportExportDestinationGuard.IsInsideApplicationDirectory(
                    destinationPath, AppContext.BaseDirectory))
            {
                SetStatus(ReportExportDestinationGuard.BlockedMessage);
                return;
            }

            await ReportExportFileWriter.WriteTextAsync(
                destinationPath, UdsOfflineTextReport.Build());
            SetStatus($"SYNTHETIC UDS TXT saved: {Path.GetFileName(destinationPath)}. " +
                "No vehicle data was exported.");
        }
        catch (Exception)
        {
            SetStatus("Synthetic UDS TXT export failed. " +
                "Check destination permissions and available disk space.");
        }
    }

#endif
    private bool IsSnapshotContextCurrent(EcuProfile? startedProfile, long generation) =>
        EcuSnapshotOperationContext.IsCurrent(
            startedProfile,
            ProfileSelector.SelectedItem as EcuProfile,
            generation,
            _udsResultLifetime.Generation,
            CanCaptureSelectedSnapshot(startedProfile, busy: false));

    private async void CaptureSnapshot_Click(object sender, RoutedEventArgs e)
    {
        var profile = ProfileSelector.SelectedItem as EcuProfile;
        if (!CanCaptureSelectedSnapshot(profile,
                _udsGate.CurrentCount == 0 || _discoveryCts is not null))
        {
            SetStatus("Select a profile with DIDs, connect to J2534 and restore its exact CAN IDs before reading a snapshot.");
            return;
        }

        // Keep all UDS work exclusive, including the consent and Save As
        // dialogs. No diagnostic request is transmitted before confirmation.
        if (!await _udsGate.WaitAsync(0))
        {
            SetStatus("Another ECU operation is running.");
            return;
        }

        using var cts = new CancellationTokenSource();
        long captureGeneration = 0;
        try
        {
            // Invalidate any previous diagnostic result before arming Cancel.
            // Starting a snapshot itself is not a mid-flight context edit.
            captureGeneration = ClearDiagnosticReadResult();
            _udsCts = cts;
            // Editing addresses, selecting another profile or pressing
            // Cancel invalidates export eligibility before another await.
            SetUdsEnabled(false);
            DiscoverButton.IsEnabled = false;
            ConnectButton.IsEnabled = false;
            CancelUdsButton.IsEnabled = true;

            var consent = new ContentDialog
            {
                XamlRoot = RootLayout.XamlRoot,
                Title = "Read and export ECU DID values?",
                Content = new TextBlock
                {
                    Text = $"Selected profile contains {profile!.ReadableDataIdentifiers.Count} candidate DID(s). " +
                           "Dvinholm will request those DIDs using read-only UDS 0x22. " +
                           "The JSON export can contain a VIN or other sensitive vehicle data. " +
                           "It is a diagnostic snapshot, NOT a restorable ECU backup. " +
                           "No configuration or PIN operation will be performed. " +
                           "Read the data and choose a local file?",
                    TextWrapping = TextWrapping.Wrap
                },
                PrimaryButtonText = "Read and choose Save As",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close
            };

            if (await consent.ShowAsync() != ContentDialogResult.Primary)
            {
                if (IsSnapshotContextCurrent(profile, captureGeneration))
                    SetStatus("ECU snapshot cancelled. No diagnostic request was sent.");
                return;
            }

            cts.Token.ThrowIfCancellationRequested();
            if (!IsSnapshotContextCurrent(profile, captureGeneration))
            {
                // The newer input activity must win over this old operation.
                if (_udsResultLifetime.CanDisplay(captureGeneration))
                    SetStatus("ECU snapshot cancelled: session, profile or CAN addressing changed.");
                return;
            }

            if (!TryGetUdsClient(out var client, out _) || client is null)
            {
                // Vendor channel-construction failures may contain DLL paths
                // or ECU data. The global Aurora activity must stay fixed.
                if (IsSnapshotContextCurrent(profile, captureGeneration))
                    SetStatus("ECU snapshot cannot start. Check adapter and selected CAN IDs.");
                return;
            }

            using var udsClient = client;
            SetStatus("Reading selected ECU DIDs (read-only)...");
            // Post only sanitized counts to the UI dispatcher, never raw DID
            // values. A queued callback must not overwrite completion, a
            // newer profile selection, cancellation or a Save As outcome.
            var readInProgress = true;
            EcuConfigurationReadSnapshot snapshot;
            try
            {
                snapshot = await Task.Run(() =>
                    EcuConfigurationReadback.Capture(profile!, udsClient, cts.Token,
                        reportProgress: (completed, total) =>
                        {
                            DispatcherQueue.TryEnqueue(() =>
                            {
                                if (readInProgress && !_closing &&
                                    !cts.IsCancellationRequested &&
                                    IsSnapshotContextCurrent(profile, captureGeneration))
                                    SetStatus($"Read-only ECU DID progress: {completed}/{total} complete. " +
                                        "Not a complete snapshot until every DID succeeds.");
                            });
                        }));
            }
            finally
            {
                // Executed on the UI thread, just like the queued callbacks.
                // Reject stale progress even if read, cancel or export failed.
                readInProgress = false;
            }

            cts.Token.ThrowIfCancellationRequested();
            if (!IsSnapshotContextCurrent(profile, captureGeneration))
            {
                if (_udsResultLifetime.CanDisplay(captureGeneration))
                    SetStatus("ECU snapshot discarded because the session or profile changed.");
                return;
            }

            // A successful generic UDS readback is NOT an identified P2 CEM.
            // This offline evaluation uses only trusted production signatures
            // (currently none), never the profile's verified checkbox or a
            // guessed year, and makes no additional J2534 request.
            var cemIdentity = VolvoP2CemCaptureIdentityReview.Assess(snapshot);

            // A completed capture is useful even when the user declines
            // sensitive JSON export. Keep the payload-free DID inventory in
            // the private Diagnostics panel, never the Aurora activity.
            // Input edits/Cancel invalidate its generation and clear it.
            if (IsSnapshotContextCurrent(profile, captureGeneration))
            {
                DiagnosticResultText.Text = EcuReadOnlyDidInventoryDisplay.Build(snapshot);
                DiagnosticResultExpander.IsExpanded = true;
            }

            // Path-only Save As: cancelling never creates a placeholder file.
            var destinationPath = ReportSavePathPicker.PickPath(
                WindowNative.GetWindowHandle(this),
                "ecu-did-snapshot", ".json", "JSON");
            if (destinationPath is null)
            {
                if (IsSnapshotContextCurrent(profile, captureGeneration))
                    SetStatus("ECU DID snapshot read, but export was cancelled. No file was saved. " +
                        cemIdentity.ActivityMessage);
                return;
            }

            cts.Token.ThrowIfCancellationRequested();
            if (!IsSnapshotContextCurrent(profile, captureGeneration))
            {
                if (_udsResultLifetime.CanDisplay(captureGeneration))
                    SetStatus("ECU snapshot export cancelled because the session or profile changed.");
                return;
            }

            // No file write begins after the UI context changes. Export is
            // atomic, but once its write starts, a later cancellation cannot
            // promise to undo a committed file on disk.
            await EcuConfigurationSnapshotExport.SaveToUserSelectedPathAsync(
                snapshot, destinationPath, AppContext.BaseDirectory,
                userApprovedSensitiveExport: true);
            if (IsSnapshotContextCurrent(profile, captureGeneration))
                SetStatus($"Read {snapshot.Values.Count} ECU DID(s) and saved a sensitive diagnostic snapshot to the selected file. Not a restorable backup. " +
                    cemIdentity.ActivityMessage);
        }
        catch (OperationCanceledException)
        {
            if (_udsResultLifetime.CanDisplay(captureGeneration))
                SetStatus("ECU DID snapshot cancelled. Check the selected file if saving had started.");
        }
        catch (UdsNegativeResponseException ex)
        {
            if (_udsResultLifetime.CanDisplay(captureGeneration))
                SetStatus("ECU snapshot " +
                    UdsDiagnosticReadResultPresentation.Error(UdsReadResultKind.Did, ex));
        }
        catch (Exception)
        {
            // Never copy vendor, transport, local path or raw ECU exception
            // messages to the global status / Aurora home activity.
            if (_udsResultLifetime.CanDisplay(captureGeneration))
                SetStatus("ECU snapshot read/export failed. Check adapter, profile and destination.");
        }
        finally
        {
            _udsCts = null;
            CancelUdsButton.IsEnabled = false;
            DiscoverButton.IsEnabled = _connected && !_closing;
            ConnectButton.IsEnabled = !_closing;
            _udsGate.Release();
            SetUdsEnabled(_connected && !_closing);
        }
    }

#if DVINHOLM_DEVELOPMENT_FEATURES
    // Respect the application's RU/EN selector, not the host Windows UI culture.
    // All callers are instance UI operations, including consent and PIN dialogs.
    private string CemText(string russian, string english) => L(russian, english);

    private bool CanUseCemPartRoute(bool requireIdle) =>
        _connected && _session.IsConnected && !_closing && _demoTimer is null && _monitorTask is null &&
        !DvinholmUserDataDirectory.IsAcceptanceLaunch && _activeHardwareFilterId is null &&
        _session.ConnectedBaudRate == 500_000 && _session.ConnectedExtended == true &&
        _session.AdapterCapabilities?.HardwareCanFilters == true && _discoveryCts is null &&
        (!requireIdle || _udsGate.CurrentCount != 0);

    private void RefreshCemPartReadAvailability()
    {
        if (CemPartNumberReadButton is not null)
            CemPartNumberReadButton.IsEnabled = CanUseCemPartRoute(requireIdle: true);
        if (CemPinReadButton is not null)
            CemPinReadButton.IsEnabled = CanUseCemPartRoute(requireIdle: true) &&
                _cemIdentityGuard?.IsCurrent == true && _cemIdentity is { } identity &&
                ExperimentalCemPinCanProvider.HasSourceProfile(identity.PartNumber) && TryGetCemPinRange(out _, out _);
        RefreshCemPinProgress();
    }
#endif

    private async void ReadCemPartNumber_Click(object sender, RoutedEventArgs e)
    {
#if DVINHOLM_DEVELOPMENT_FEATURES
        if (!CanUseCemPartRoute(requireIdle: true) || !await _udsGate.WaitAsync(0))
        {
            SetStatus(CemText("Нужен свободный канал 500 кбит/с, 29 бит, без пользовательского HW-фильтра.",
                "Requires an idle 500 kbit/s, 29-bit channel with no user hardware filter."));
            return;
        }
        var generation = ClearDiagnosticReadResult();
        ClearCemIdentity();
        using var cts = new CancellationTokenSource();
        _udsCts = cts;
        var filterWasEnabled = HardwareFilterButton.IsEnabled;
        var monitorWasEnabled = StartButton.IsEnabled;
        var cancelLabel = CancelUdsButton.Content;
        try
        {
            SetUdsEnabled(false);
            DiscoverButton.IsEnabled = false;
            ConnectButton.IsEnabled = false;
            HardwareFilterButton.IsEnabled = false;
            StartButton.IsEnabled = false;
            CancelUdsButton.IsEnabled = true;
            CancelUdsButton.Content = L("Отмена CEM", "Cancel CEM");
            var consent = new CheckBox
            {
                Content = new TextBlock
                {
                    Text = CemText("Я уполномочен выполнять диагностику этого автомобиля и согласен на один запрос.",
                        "I am authorized to diagnose this vehicle and consent to one request."),
                    TextWrapping = TextWrapping.Wrap
                }
            };
            var content = new StackPanel { Spacing = 10 };
            content.Children.Add(new TextBlock
            {
                Text = CemText("Экспериментальное чтение номера детали CEM по согласованному исходнику. " +
                    "Текущий канал: 500 кбит/с, 29 бит. Только один запрос; без PIN, программного режима, сбросов и автопоиска. " +
                    "Ответ не подтверждает физическую ревизию или совместимость с PIN-процедурой.",
                    "Experimental CEM part-number read from the approved source. " +
                    "Current channel: 500 kbit/s, 29-bit. One request only; no PIN, programming mode, resets or automatic probing. " +
                    "The reply does not verify physical revision or PIN compatibility."),
                TextWrapping = TextWrapping.Wrap
            });
            content.Children.Add(consent);
            var dialog = new ContentDialog
            {
                XamlRoot = RootLayout.XamlRoot,
                Title = CemText("Чтение номера CEM", "Read CEM part number"),
                Content = content,
                PrimaryButtonText = CemText("Прочитать", "Read"),
                CloseButtonText = CemText("Отмена", "Cancel"),
                IsPrimaryButtonEnabled = false,
                DefaultButton = ContentDialogButton.Close
            };
            consent.Checked += (_, _) => dialog.IsPrimaryButtonEnabled = true;
            consent.Unchecked += (_, _) => dialog.IsPrimaryButtonEnabled = false;
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || consent.IsChecked != true)
                return;
            if (!CanUseCemPartRoute(requireIdle: false) || !_udsResultLifetime.CanDisplay(generation))
                return;
            cts.Token.ThrowIfCancellationRequested();
            var context = new object();
            using var guard = CemPinSessionGuard.Capture(_session, context,
                () => !Volatile.Read(ref _closing) && _udsResultLifetime.CanDisplay(generation) ? context : null,
                ownerConsent: true);
            var hardwareFilterActive = _activeHardwareFilterId is not null;
            SetStatus(CemText("Чтение номера CEM…", "Reading CEM part number…"));
            var observation = await Task.Run(() => CemPartNumberReader.Read(_session, guard,
                routeApproved: true, hardwareFilterActive: hardwareFilterActive,
                cancellationToken: cts.Token));
            if (_closing || cts.IsCancellationRequested || !guard.IsCurrent ||
                !_udsResultLifetime.CanDisplay(generation)) return;
            DiagnosticResultText.Text = CemText("Наблюдаемый номер детали CEM: ", "Observed CEM part number: ") +
                observation.PartNumber.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                Environment.NewLine + CemText("Экспериментальный ответ; HW/SW и поддержка PIN не подтверждены.",
                    "Experimental reply; HW/SW identity and PIN support are unverified.") +
                Environment.NewLine + observation.Source;
            DiagnosticResultExpander.IsExpanded = true;
            _cemIdentity = observation;
            var identityContext = _cemIdentityContext;
            _cemIdentityGuard = CemPinSessionGuard.Capture(_session, identityContext,
                () => !Volatile.Read(ref _closing) ? Volatile.Read(ref _cemIdentityContext) : null, true);
            RefreshCemIdentityEvidencePresentation();
            // P/N and response payload must not enter the Aurora activity feed.
            SetStatus(CemText("Чтение номера CEM завершено (экспериментально).", "CEM part-number read completed (experimental)."));
        }
        catch (CemPartNumberCleanupException)
        {
            if (!_closing) SetStatus(CemText("Не удалось восстановить фильтр приёма. Переподключите адаптер перед диагностикой.",
                "Receive-filter cleanup failed. Reconnect the adapter before further diagnostics."));
        }
        catch (OperationCanceledException)
        {
            if (!_closing && _udsResultLifetime.CanDisplay(generation))
                SetStatus(CemText("Чтение CEM отменено.", "CEM read cancelled."));
        }
        catch (TimeoutException)
        {
            if (!_closing && _udsResultLifetime.CanDisplay(generation))
                SetStatus(CemText("Нет полного ответа CEM в заданный срок. Другие маршруты не проверялись.",
                    "No complete CEM reply before the deadline. No other routes were probed."));
        }
        catch (Exception)
        {
            if (!_closing && _udsResultLifetime.CanDisplay(generation))
                SetStatus(CemText("Чтение CEM не выполнено: ошибка адаптера или изменившийся контекст. Частные данные скрыты.",
                    "CEM read failed: adapter error or changed context. Private details are withheld."));
        }
        finally
        {
            _udsCts = null;
            CancelUdsButton.Content = cancelLabel;
            RefreshCancellationButtonLanguage();
            CancelUdsButton.IsEnabled = false;
            DiscoverButton.IsEnabled = _connected && _session.IsConnected && !_closing;
            ConnectButton.IsEnabled = !_closing;
            HardwareFilterButton.IsEnabled = filterWasEnabled && _session.IsConnected && !_closing;
            StartButton.IsEnabled = monitorWasEnabled && _session.IsConnected && !_closing;
            _udsGate.Release();
            SetUdsEnabled(_connected);
        }
#else
        await Task.CompletedTask;
#endif
    }

    private async void ReadDid_Click(object sender, RoutedEventArgs e)
    {
        if (!TryParseDid(out var did)) return;

        await RunUdsOperationAsync(UdsReadResultKind.Did, (client, token) =>
            UdsDidDisplayFormatter.Format(did, client.ReadDataByIdentifier(did, token)));
    }

    private async void ReadVin_Click(object sender, RoutedEventArgs e)
    {
        await RunUdsOperationAsync(UdsReadResultKind.Vin, (client, token) => client.ReadVin(token));
    }

    private async void ReadDtc_Click(object sender, RoutedEventArgs e)
    {
        // Capture the chosen mask before awaiting any I/O. Unknown, missing
        // or tampered UI tags fail closed rather than defaulting to "all".
        if (!TryGetSelectedDtcStatusMask(out var statusMask))
        {
            SetStatus("Choose a valid Read DTC status filter before querying the ECU.");
            return;
        }

        UdsDtcReadResult? completedRead = null;
        await RunUdsOperationAsync(UdsReadResultKind.Dtc, (client, token) =>
        {
            // Preserve the ECU's status availability mask from UDS 0x19/0x02.
            // The private table updates only after the same generation guard
            // that protects the existing diagnostic text results.
            var result = client.ReadDtcResultByStatusMask(statusMask, token);
            completedRead = result;
            return UdsDtcDisplayFormatter.FormatWithAvailability(result, statusMask);
        }, () =>
        {
            if (completedRead is not null)
                PublishAuroraDtcTable(completedRead);
        });
    }

    private bool TryParseDid(out ushort did)
    {
        did = 0;
        var value = UdsDid.Text.Trim();
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            value = value[2..];

        if (!ushort.TryParse(value, System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out did))
        {
            SetStatus("DID must be a valid 16-bit hexadecimal value.");
            return false;
        }

        return true;
    }

    private async Task RunUdsOperationAsync(
        UdsReadResultKind kind,
        Func<UdsClient, CancellationToken, string> action,
        Action? onAcceptedResult = null)
    {
        var operation = UdsDiagnosticReadResultPresentation.OperationName(kind);
        if (!await _udsGate.WaitAsync(0))
        {
            SetStatus("Another UDS request is already running.");
            return;
        }

        // Keep the generation in scope for every completion path, including
        // cancellation, negative responses, timeouts and unexpected faults.
        long resultGeneration = 0;
        try
        {
            // Each request owns a generation of diagnostic input context.
            // A failed/cancelled attempt cannot retain an old result.
            resultGeneration = ClearDiagnosticReadResult();
            if (!TryGetUdsClient(out var client, out var error) || client is null)
            {
                SetStatus(error);
                return;
            }

            using var udsClient = client;
            using var cts = new CancellationTokenSource();
            _udsCts = cts;

            SetUdsEnabled(false);
            DiscoverButton.IsEnabled = false;
            ConnectButton.IsEnabled = false;
            CancelUdsButton.IsEnabled = true;
            SetStatus(operation + "...");

            var data = await Task.Run(() => action(client, cts.Token));
            // Users may edit request/response IDs, DID or CAN format, or press
            // Clear while the asynchronous read is still running.
            // Never replace a more recent Clear, cancellation, or changed
            // ECU/DID status after the user invalidated this request.
            if (!_udsResultLifetime.CanDisplay(resultGeneration))
                return;
            // Data is displayed ONLY in the explicit result panel. SetStatus
            // also updates Aurora last-event, so never forward payload there.
            var presentation = UdsDiagnosticReadResultPresentation.Completed(kind, data);
            DiagnosticResultText.Text = presentation.Details;
            DiagnosticResultExpander.IsExpanded = true;
            onAcceptedResult?.Invoke();
            SetStatus(presentation.Activity);
        }
        catch (OperationCanceledException ex)
        {
            if (_udsResultLifetime.CanDisplay(resultGeneration))
                SetStatus(UdsDiagnosticReadResultPresentation.Error(kind, ex));
        }
        catch (UdsNegativeResponseException ex)
        {
            // Error activity goes to Aurora home too. Use only the trusted
            // structured UDS service/NRC values, never exception.Message.
            if (_udsResultLifetime.CanDisplay(resultGeneration))
                SetStatus(UdsDiagnosticReadResultPresentation.Error(kind, ex));
        }
        catch (TimeoutException ex)
        {
            if (_udsResultLifetime.CanDisplay(resultGeneration))
                SetStatus(UdsDiagnosticReadResultPresentation.Error(kind, ex));
        }
        catch (Exception ex)
        {
            if (_udsResultLifetime.CanDisplay(resultGeneration))
                SetStatus(UdsDiagnosticReadResultPresentation.Error(kind, ex));
        }
        finally
        {
            _udsCts = null;
            CancelUdsButton.IsEnabled = false;
            DiscoverButton.IsEnabled = _connected;
            ConnectButton.IsEnabled = true;
            _udsGate.Release();
            SetUdsEnabled(_connected);
        }
    }


    private void CancelUds_Click(object sender, RoutedEventArgs e)
    {
        if (_udsCts is not { } cts)
            return;

        // Cancellation is cooperative. Even a worker that races cancellation
        // and returns normally must not publish VIN, DID or DTC output.
        ClearDiagnosticReadResult();
        cts.Cancel();
        CancelUdsButton.IsEnabled = false;
        SetStatus("Diagnostic cancellation requested; late output will be discarded.");
    }

    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        if (DvinholmUserDataDirectory.IsAcceptanceLaunch)
        {
            SetStatus("Offline acceptance mode: J2534 connections are disabled.");
            return;
        }
#if DVINHOLM_DEVELOPMENT_FEATURES
        // Never connect a real J2534 session while a synthetic demo is active.
        if (_demoTimer is not null)
        {
            SetStatus("Stop the offline CAN demo before connecting a J2534 adapter.");
            return;
        }
#endif

        if (_connected)
        {
            if (_discoveryCts is not null || !_udsGate.Wait(0))
            {
                SetStatus("Wait for the active diagnostic operation to finish before disconnecting.");
                return;
            }
            _udsGate.Release();
            // Invalidate local vendor metadata before awaiting monitor teardown:
            // a RU/EN toggle during that await must not restore stale details.
            _adapterMetadataConnected = false;
            _adapterConnectionFailure.Reset();
            AdapterMetadataText.Text =
                J2534ConnectionPresentation.DisconnectedDetailsForLanguage(_unifiedEnglish);
            // StopMonitor requests cancellation and waits briefly, but retains
            // the task if its worker has not fully unwound. Do not dispose the
            // session/bus until that subscriber has exited.
            var monitorTask = _monitorTask;
            var monitorFailed = false;
            StopMonitor();
            if (monitorTask is not null)
            {
                try { await monitorTask; }
                catch (Exception)
                {
                    // A failed reader must not prevent session cleanup.
                    // Its vendor exception text is unsafe for public activity.
                    monitorFailed = true;
                }
            }

            ClearDiagnosticReadResult();
            ConnectButton.IsEnabled = false;
            HardwareFilterButton.IsEnabled = false;
            StartButton.IsEnabled = false;
            SetUdsEnabled(false);
            DiscoverButton.IsEnabled = false;
            SetStatus(monitorFailed
                ? J2534PublicFailureActivity.Message(J2534PublicFailure.MonitorFaultDuringDisconnect)
                : "Disconnecting J2534...");
            var disconnectTask = Task.Run(() => _session.Disconnect());
            _disconnectTask = disconnectTask;
            try
            {
                await disconnectTask;
                _connected = false;
                ClearPassiveDiscoverySelection();
                _activeHardwareFilterId = null;
                RefreshHardwareFilterCaption();
                HardwareFilterButton.IsEnabled = false;
                ConnectButton.Content = AuroraUiText("Подключить", "Connect");
                SetStatus("Disconnected");
            }
            catch (Exception)
            {
                // Disconnect may have partially torn down the native session
                // before a vendor API throws. Do not leave controls enabled
                // against a bus that may already be disposed; the next Connect
                // attempt will first retry session cleanup.
                _connected = false;
                ClearPassiveDiscoverySelection();
                _activeHardwareFilterId = null;
                RefreshHardwareFilterCaption();
                HardwareFilterButton.IsEnabled = false;
                StartButton.IsEnabled = false;
                SetUdsEnabled(false);
                DiscoverButton.IsEnabled = false;
                ConnectButton.Content = AuroraUiText("Подключить", "Connect");
                SetStatus(J2534PublicFailureActivity.Message(J2534PublicFailure.DisconnectFault));
            }
            finally
            {
                _disconnectTask = null;
                HardwareFilterButton.IsEnabled = _connected;
                ConnectButton.IsEnabled = true;
#if DVINHOLM_DEVELOPMENT_FEATURES
                _demoMonitorButton.IsEnabled = !_connected && !_closing;
#endif
                CanConnectionMode.IsEnabled = !_connected && !_closing;
            }
            return;
        }

        if (string.IsNullOrWhiteSpace(DllPath.Text))
        {
            SetStatus("Select a J2534 DLL.");
            return;
        }

        if (BaudRate.SelectedItem is not ComboBoxItem baudItem ||
            !uint.TryParse(baudItem.Tag?.ToString(), out var baud))
        {
            SetStatus("Select a valid CAN baud rate.");
            return;
        }

        var extendedChannel = false;
#if DVINHOLM_DEVELOPMENT_FEATURES
        if (CanConnectionMode.SelectedIndex is not (0 or 1))
        {
            SetStatus(CemText("Выберите формат ID канала CAN.", "Select a CAN channel ID format."));
            return;
        }
        extendedChannel = CanConnectionMode.SelectedIndex == 1;
#endif

#if DVINHOLM_DEVELOPMENT_FEATURES
        // Never combine previously generated demo rows with real CAN capture.
        if (_demoDataPresent)
            ClearDemoData();
        _demoMonitorButton.IsEnabled = false;
#endif

        var dllPath = DllPath.Text.Trim();
        ClearDiagnosticReadResult();
        // Stale information must not survive a failed replacement connection.
        _adapterMetadataConnected = false;
        var settingsRevision = _adapterConnectionFailure.Reset();
        AdapterMetadataText.Text =
            J2534ConnectionPresentation.DisconnectedDetailsForLanguage(_unifiedEnglish);
        ConnectButton.IsEnabled = false;
        StartButton.IsEnabled = false;
        SetUdsEnabled(false);
        DiscoverButton.IsEnabled = false;
        SetStatus("Connecting to J2534...");
        var connectTask = Task.Run(() =>
        {
            var connected = _session.Connect(dllPath, baud, out var error, extended: extendedChannel);
            // Keep the driver's text on the worker. The UI can retain only
            // a failure category and render it in the current language.
            return J2534ConnectionPresentation.ClassifyConnectionResult(connected, error);
        });
        // Track the actual native connect operation. Its UI continuation must
        // check _closing before inspecting session properties after this await.
        _connectTask = connectTask;
        CanConnectionMode.IsEnabled = false;
        try
        {
            var connectionFailure = await connectTask;
            if (_closing) return;
            if (connectionFailure is { } failure)
            {
                if (_adapterConnectionFailure.TrySet(settingsRevision, failure))
                    RefreshLocalAdapterMetadataLanguage();
                SetStatus(J2534PublicFailureActivity.Message(J2534PublicFailure.ConnectionRejected));
                return;
            }

            _connected = true;
            HardwareFilterButton.IsEnabled = true;
            ConnectButton.Content = AuroraUiText("Отключить", "Disconnect");
            StartButton.IsEnabled = true;
            SetUdsEnabled(true);
            DiscoverButton.IsEnabled = true;
            // Keep vendor-supplied version strings in the dedicated local
            // adapter area. The same SetStatus text is shared with Aurora home.
            _adapterMetadataConnected = true;
            AdapterMetadataText.Text = J2534ConnectionPresentation.LocalDetails(
                _session.AdapterVersion, _session.AdapterCapabilities, _unifiedEnglish);
            SetStatus(J2534ConnectionPresentation.ConnectedActivity);
        }
        catch (Exception)
        {
            if (!_closing)
                SetStatus(J2534PublicFailureActivity.Message(J2534PublicFailure.ConnectionFault));
        }
        finally
        {
            _connectTask = null;
            if (!_closing)
            {
                ConnectButton.IsEnabled = true;
                CanConnectionMode.IsEnabled = !_connected;
#if DVINHOLM_DEVELOPMENT_FEATURES
                _demoMonitorButton.IsEnabled = !_connected;
#endif
            }
        }
    }

    private void Start_Click(object sender, RoutedEventArgs e)
    { if (_cts is null) StartMonitor(); else StopMonitor(); }

    private void StartMonitor()
    {
        if (!_connected) return;
#if DVINHOLM_DEVELOPMENT_FEATURES
        if (_demoTimer is not null) return;
#endif

        // A cancelled monitor may still be unwinding from a native adapter call.
        // Never start a second reader until the previous task has actually ended.
        if (_monitorTask is { IsCompleted: false })
        {
            SetStatus("Waiting for the previous CAN monitor to stop.");
            return;
        }

        _monitorTask = null;
        // The prior worker can finish before its UI cleanup callback runs.
        // Finalize its counter now so a restart does not lose known drops.
        if (_monitorSubscription is { } previous)
        {
            _rxDropTracker.Complete(previous.DroppedFrameCount);
            _monitorSubscription = null;
        }
        // Subscription creation can throw after a native adapter teardown.
        // Do not leave _cts armed or the Start button stuck in Stop state.
        var monitorCts = new CancellationTokenSource();
        CanRxDispatcher.Subscription subscription;
        try
        {
            subscription = _session.Bus.Subscribe();
        }
        catch (Exception)
        {
            monitorCts.Dispose();
            SetStatus(J2534PublicFailureActivity.Message(J2534PublicFailure.MonitorStartFault));
            return;
        }

        _cts = monitorCts;
        var token = monitorCts.Token;
        _monitorSubscription = subscription;
        _rxDropTracker.Start(subscription.DroppedFrameCount);
        UpdateRxDropCountText();

        StartButton.Content = AuroraUiText("Остановить мониторинг", "Stop monitor");
        SetStatus("Monitoring CAN...");
        _rate.Restart();
        _rateFrames = 0;
        _lastMonitorRate = 0;
        UpdateMonitorRateText();

        _monitorTask = Task.Run(() =>
        {
            try { ReadLoop(subscription, token); }
            finally
            {
                subscription.Dispose();
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (ReferenceEquals(_monitorSubscription, subscription))
                    {
                        _rxDropTracker.Complete(subscription.DroppedFrameCount);
                        _monitorSubscription = null;
                        UpdateRxDropCountText();
                    }
                });
            }
        });
    }

    private void StopMonitor()
    {
        var cts = _cts;
        _cts = null;
        cts?.Cancel();
        StartButton.Content = AuroraUiText("Начать мониторинг", "Start monitor");

        var task = _monitorTask;

        // Never block the UI waiting for a worker that may be inside a native
        // J2534 read. Disconnect awaits this task explicitly; other callers
        // leave cleanup to the continuation below.
        if (task is null || task.IsCompleted)
        {
            _monitorTask = null;
            cts?.Dispose();
        }
        else
        {
            // Keep the task reference so StartMonitor cannot create a second
            // reader while the old one is still unwinding.
            _ = task.ContinueWith(
                completed =>
                {
                    cts?.Dispose();
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (ReferenceEquals(_monitorTask, completed))
                            _monitorTask = null;
#if DVINHOLM_DEVELOPMENT_FEATURES
                        RefreshCemPartReadAvailability();
#endif
                    });
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        if (_connected) SetStatus("Connected");
    }

    private void ReadLoop(CanRxDispatcher.Subscription subscription, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            if (!subscription.TryRead(TimeSpan.FromMilliseconds(250), token, out var canFrame))
                continue;

            var frame = CanMonitorRow.FromFrame(canFrame);
            DispatcherQueue.TryEnqueue(() => AddFrame(frame));
        }
    }

    private void AddFrame(CanMonitorRow frame)
    {
        // Preserve all received frames, even those currently hidden by the
        // software filter. The view is a projection of the last 5000 RX frames.
        var evicted = _monitorHistory.Append(frame);
        if (evicted is not null && _frames.Count > 0 &&
            ReferenceEquals(_frames[0], evicted))
            _frames.RemoveAt(0);

        UpdateRxDropCountText();
        if (CanMonitorHistory.MatchesCanIdFilter(IdFilter.Text, frame.Id))
            _frames.Add(frame);
        _total++;
        _rateFrames++;
        UpdateFrameCountText();

        if (_rate.ElapsedMilliseconds >= 1000)
        {
            _lastMonitorRate = _rateFrames;
            UpdateMonitorRateText();
            _rateFrames = 0;
            _rate.Restart();
        }
    }

    private void UpdateMonitorRateText() =>
        FrameRateText.Text = CanMonitorCounterCaptions.Rate(_lastMonitorRate, _unifiedEnglish);

    private void UpdateFrameCountText() =>
        FrameCountText.Text = CanMonitorCounterCaptions.Frames(
            _frames.Count, _total, _unifiedEnglish);

    private void UpdateRxDropCountText()
    {
        var drops = _rxDropTracker.Snapshot(_monitorSubscription?.DroppedFrameCount);
        DroppedFrameText.Text = CanMonitorCounterCaptions.Drops(drops, _unifiedEnglish);
    }

    private void RefreshCanMonitorCounterLanguage()
    {
        // Re-project the actual counters without clearing observed frames,
        // changing the filter or touching the physical bus.
        UpdateMonitorRateText();
        UpdateFrameCountText();
        UpdateRxDropCountText();
    }

    private void RefreshMonitorFilter()
    {
        var visible = _monitorHistory.Filter(IdFilter.Text);
        _frames.Clear();
        foreach (var frame in visible)
            _frames.Add(frame);
        UpdateFrameCountText();
    }

    internal static bool MatchesCanIdFilter(string query, string frameId) =>
        CanMonitorHistory.MatchesCanIdFilter(query, frameId);

    private void HardwareFilter_Click(object sender, RoutedEventArgs e)
    {
        if (!_connected)
        {
            SetStatus("Connect to J2534 before applying a hardware filter.");
            return;
        }

        try
        {
            var bus = _session.Bus;
            if (_activeHardwareFilterId is uint activeFilterId)
            {
                if (!bus.StopCanFilter(activeFilterId, out _))
                {
                    SetStatus(J2534PublicFailureActivity.Message(J2534PublicFailure.FilterRemoveRejected));
                    return;
                }

                _activeHardwareFilterId = null;
                RefreshHardwareFilterCaption();
                SetStatus("J2534 hardware filter removed.");
                return;
            }

            if (CanIdFormat.SelectedIndex is not (0 or 1))
            {
                SetStatus("Select 11-bit or 29-bit CAN ID format before applying a hardware filter.");
                return;
            }

            // A multi-ID query is a display filter only. J2534 hardware filters
            // are deliberately restricted to one exact arbitration identifier.
            if (IdFilter.Text.Contains(','))
            {
                SetStatus("Hardware filter requires one CAN ID; comma-separated IDs are software-only.");
                return;
            }

            var extended = CanIdFormat.SelectedIndex == 1;
            if (!TryParseCanId(IdFilter.Text, extended, out var id, out var parseError))
            {
                SetStatus(parseError);
                return;
            }

            if (!bus.StartCanIdFilter(id, extended, out var filterId, out _))
            {
                SetStatus(J2534PublicFailureActivity.Message(J2534PublicFailure.FilterApplyRejected));
                return;
            }

            _activeHardwareFilterId = filterId;
            RefreshHardwareFilterCaption();
            SetStatus($"J2534 hardware filter active for 0x{id:X} ({(extended ? "29-bit" : "11-bit")}).");
        }
        catch (Exception)
        {
            // Preserve the existing filter ID on failure. Never leak a vendor
            // error, driver path or raw adapter text to Aurora home activity.
            SetStatus(J2534PublicFailureActivity.Message(J2534PublicFailure.FilterUnexpected));
        }
    }

    private void Filter_Changed(object sender, TextChangedEventArgs e) =>
        RefreshMonitorFilter();

    private void ResetMonitorView()
    {
        // Clear the history and its matching drop-count epoch together.
        _rxDropTracker.Clear(_monitorSubscription?.DroppedFrameCount);
        _monitorHistory.Clear();
        _frames.Clear();
        _total = 0;
        _rateFrames = 0;
        _lastMonitorRate = 0;
        _rate.Restart();
        UpdateMonitorRateText();
        UpdateFrameCountText();
        UpdateRxDropCountText();
    }

#if DVINHOLM_DEVELOPMENT_FEATURES
    private void ClearDemoData()
    {
        // A stopped demo keeps its data for CSV until explicitly cleared or
        // the user begins a genuine J2534 connection.
        ResetMonitorView();
        _demoDataPresent = false;
        _demoStatusText.Visibility = Visibility.Collapsed;
    }

#endif
    private void Clear_Click(object sender, RoutedEventArgs e)
    {
#if DVINHOLM_DEVELOPMENT_FEATURES
        if (_demoTimer is null && _demoDataPresent)
        {
            ClearDemoData();
            return;
        }
#endif
        ResetMonitorView();
    }

#if DVINHOLM_DEVELOPMENT_FEATURES
    private void DemoMonitor_Click(object sender, RoutedEventArgs e)
    {
        if (_demoTimer is not null)
        {
            StopDemoMonitor();
            SetStatus("DEMO stopped. Synthetic frames remain available for filtering and CSV.");
            return;
        }

        if (_closing || _connected || _cts is not null ||
            _monitorTask is { IsCompleted: false } ||
            _connectTask is { IsCompleted: false } ||
            _disconnectTask is { IsCompleted: false })
        {
            SetStatus("Demo requires a disconnected and idle J2534 session.");
            return;
        }

        // All demo rows come from an in-process generator. No adapter is
        // opened, and no J2534 / ISO-TP / UDS operation is issued.
        ResetMonitorView();
        IdFilter.Text = string.Empty;
        _demoDataPresent = true;
        _demoTick = 0;
        _demoStatusText.Visibility = Visibility.Visible;
        ConnectButton.IsEnabled = false;
        DroppedFrameText.Text = "0 dropped";

        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(CanDemoFrameGenerator.IntervalMilliseconds);
        timer.IsRepeating = true;
        timer.Tick += DemoTimer_Tick;
        _demoTimer = timer;
        RefreshDevelopmentToolsLanguage();
        timer.Start();
        EmitDemoFrames(); // Make the first batch visible immediately.
        SetStatus("DEMO ONLY: synthetic CAN frames. J2534 and diagnostics are not connected.");
    }

    private void DemoTimer_Tick(DispatcherQueueTimer sender, object args) =>
        EmitDemoFrames();

    private void EmitDemoFrames()
    {
        if (_demoTimer is null || _closing)
            return;

        foreach (var row in CanDemoFrameGenerator.CreateBatch(_demoTick++))
            AddFrame(row);
    }

    private void StopDemoMonitor()
    {
        var timer = _demoTimer;
        _demoTimer = null;
        if (timer is null)
            return;

        timer.Stop();
        timer.Tick -= DemoTimer_Tick;
        RefreshDevelopmentToolsLanguage();
        if (!_closing && !_connected && _connectTask is not { IsCompleted: false })
            ConnectButton.IsEnabled = true;
    }

#endif
    /// <summary>
    /// Inspect existing bounded CAN RX history without transmitting,
    /// opening a file or copying anything until explicit user approval.
    /// Even CAN IDs/DLC counts can fingerprint a vehicle.
    /// </summary>
    private async void CanRxSummary_Click(object sender, RoutedEventArgs e)
    {
        if (_closing || _canRxSummaryBusy)
            return;

        _canRxSummaryBusy = true;
        try
        {
#if DVINHOLM_DEVELOPMENT_FEATURES
            var synthetic = _demoDataPresent;
#else
            const bool synthetic = false;
#endif
            // Filter("") reads the retained RX history regardless of the
            // current software view filter. This method never starts CAN.
            var snapshotRows = _monitorHistory.Filter("");
            var queueDrops = _rxDropTracker.Snapshot(_monitorSubscription?.DroppedFrameCount);
            var report = CanMonitorRxResearchSummary.Build(
                snapshotRows, _monitorHistory.TotalReceived, queueDrops, synthetic);
            // An offline, payload-redacted count of possible ISO-TP PCI
            // shapes. This examines the buffered payload in memory but
            // displays no bytes and never infers a physical CEM/transport.
            var pciShapes = CanMonitorIsoTpShapeSummary.Build(
                snapshotRows, _monitorHistory.TotalReceived, queueDrops, synthetic);
            // Track possible same-ID consecutive-frame counters in the
            // same buffered RX view, without reassembly or ECU identification.
            var candidateSequences = CanMonitorIsoTpCandidateSequences.Build(
                snapshotRows, _monitorHistory.TotalReceived, queueDrops, synthetic);
            // Proprietary-looking D2 envelope shapes from the SAME buffered
            // RX rows. This section only counts possible header patterns.
            // It never decodes, transmits or authenticates a Volvo CEM.
            var d2Shapes = CanMonitorD2EnvelopeCandidateSummary.Build(
                snapshotRows, _monitorHistory.TotalReceived, queueDrops, synthetic);
            var copyableReport = report + Environment.NewLine + pciShapes +
                                 Environment.NewLine + candidateSequences +
                                 Environment.NewLine + d2Shapes;
            // Existing JSON remains strictly ID/DLC metadata only.
            var jsonMetadata = CanMonitorRxMetadataJson.Build(
                snapshotRows, _monitorHistory.TotalReceived, queueDrops, synthetic);

            var copied = false;
            var preview = new ContentDialog
            {
                XamlRoot = RootLayout.XamlRoot,
                Title = "CAN RX research summary (payload hidden)",
                Content = new ScrollViewer
                {
                    MaxHeight = 380,
                    Content = new TextBlock
                    {
                        Text = copyableReport,
                        TextWrapping = TextWrapping.Wrap,
                        IsTextSelectionEnabled = true
                    }
                },
                PrimaryButtonText = "Copy RX metadata",
                SecondaryButtonText = "Copy JSON metadata",
                CloseButtonText = "Close",
                DefaultButton = ContentDialogButton.Close
            };
            preview.PrimaryButtonClick += (_, args) =>
            {
                try
                {
                    var package = new DataPackage();
                    package.SetText(copyableReport);
                    Clipboard.SetContent(package);
                    copied = true;
                }
                catch (Exception)
                {
                    args.Cancel = true;
                    if (!_closing)
                        SetStatus("CAN RX metadata could not be copied. No data was exported.");
                }
            };

            preview.SecondaryButtonClick += (_, args) =>
            {
                try
                {
                    var package = new DataPackage();
                    package.SetText(jsonMetadata);
                    Clipboard.SetContent(package);
                    copied = true;
                }
                catch (Exception)
                {
                    args.Cancel = true;
                    if (!_closing)
                        SetStatus("CAN RX JSON could not be copied. No data was exported.");
                }
            };

            await preview.ShowAsync();
            if (!_closing)
                SetStatus(copied
                    ? "Copied CAN RX ID/DLC metadata after approval. Review before sharing."
                    : "Reviewed buffered CAN RX metadata without copying or exporting.");
        }
        catch (InvalidDataException)
        {
            if (!_closing)
                SetStatus("Invalid CAN RX history metadata; research summary not created.");
        }
        catch (Exception)
        {
            if (!_closing)
                SetStatus("Could not display CAN RX metadata. No diagnostic request or file write.");
        }
        finally
        {
            _canRxSummaryBusy = false;
        }
    }

    /// <summary>
    /// Offline-only inspection of a selected Dvinholm CSV or schema-15
    /// J2534 metadata JSONL. Neither format starts an adapter or modifies
    /// the live CAN monitor, profiles or vehicle.
    /// </summary>
    private async void InspectCanCsv_Click(object sender, RoutedEventArgs e)
    {
        if (_closing || _canRxSummaryBusy)
            return;
        _canRxSummaryBusy = true;
        try
        {
            var picker = new FileOpenPicker();
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            picker.FileTypeFilter.Add(".csv");
            picker.FileTypeFilter.Add(".jsonl");
            var selected = await picker.PickSingleFileAsync();
            if (selected is null || _closing)
                return;

            string report;
            if (Path.GetExtension(selected.Path).Equals(
                    ".jsonl", StringComparison.OrdinalIgnoreCase))
            {
                report = await J2534OfflineTraceInspection.InspectFileAsync(
                    selected.Path);
            }
            else if (Path.GetExtension(selected.Path).Equals(
                         ".csv", StringComparison.OrdinalIgnoreCase))
            {
                var imported = await CanMonitorOfflineCsvInspection.InspectFileAsync(
                    selected.Path);
                report = CanMonitorOfflineCsvInspection.BuildRedactedReport(imported);
            }
            else
                throw new InvalidDataException("Unsupported offline trace format.");
            if (_closing)
                return;
            var copied = false;
            var dialog = new ContentDialog
            {
                XamlRoot = RootLayout.XamlRoot,
                Title = "Offline trace research (identifiers and payload hidden)",
                Content = new ScrollViewer
                {
                    MaxHeight = 380,
                    Content = new TextBlock
                    {
                        Text = report,
                        TextWrapping = TextWrapping.Wrap,
                        IsTextSelectionEnabled = true
                    }
                },
                PrimaryButtonText = "Copy redacted summary",
                CloseButtonText = "Close",
                DefaultButton = ContentDialogButton.Close
            };
            dialog.PrimaryButtonClick += (_, args) =>
            {
                try
                {
                    var package = new DataPackage();
                    package.SetText(report);
                    Clipboard.SetContent(package);
                    copied = true;
                }
                catch (Exception)
                {
                    args.Cancel = true;
                    if (!_closing)
                        SetStatus("Offline trace summary could not be copied.");
                }
            };
            await dialog.ShowAsync();
            if (!_closing)
                SetStatus(copied
                    ? "Copied redacted offline trace summary by request. Review before sharing."
                    : "Reviewed local trace offline. No monitor, ECU or file changed.");
        }
        catch (InvalidDataException)
        {
            if (!_closing)
                SetStatus("Invalid, oversized or unsupported offline trace. Nothing imported.");
        }
        catch (Exception)
        {
            if (!_closing)
                SetStatus("Offline trace inspection failed. No diagnostic request or file write.");
        }
        finally
        {
            _canRxSummaryBusy = false;
        }
    }

    private async void Csv_Click(object sender, RoutedEventArgs e)
    {
        try
        {
#if DVINHOLM_DEVELOPMENT_FEATURES
            var name = _demoDataPresent ? "can-demo-SYNTHETIC" : "can-log";
            var synthetic = _demoDataPresent;
#else
            const string name = "can-log";
            const bool synthetic = false;
#endif
            var destinationPath = ReportSavePathPicker.PickPath(
                WindowNative.GetWindowHandle(this),
                name, ".csv", "CSV");
            if (destinationPath is null) return;

            // Exported CAN logs also belong outside the application folder.
            // Guard exported CAN captures in both production and Development.
            if (ReportExportDestinationGuard.IsInsideApplicationDirectory(
                    destinationPath, AppContext.BaseDirectory))
            {
                SetStatus(ReportExportDestinationGuard.BlockedMessage);
                return;
            }

            var lines = CanMonitorCsv.BuildLines(_frames, synthetic);
            await ReportExportFileWriter.WriteLinesAsync(destinationPath, lines);
#if DVINHOLM_DEVELOPMENT_FEATURES
            SetStatus(synthetic
                ? $"SYNTHETIC DEMO CSV saved: {Path.GetFileName(destinationPath)}."
                : $"CSV saved: {Path.GetFileName(destinationPath)}.");
#else
            SetStatus($"CSV saved: {Path.GetFileName(destinationPath)}.");
#endif
        }
        catch (Exception)
        {
            // Picker and filesystem failures are expected user-environment errors.
            // Surface them in the status bar instead of escaping an async-void UI handler.
            SetStatus("CSV export failed. Check destination permissions and available disk space.");
        }
    }
}
