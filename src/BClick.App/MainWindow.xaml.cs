using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using BClick.App.Native;
using BClick.App.Services;
using BClick.Core.Models;
using BClick.Core.Networking;

namespace BClick.App;

public partial class MainWindow : Window
{
    private readonly AppSettings _settings;
    private readonly ClipboardSyncService _clipboardService;
    private readonly FileTransferService _fileTransferService;
    private readonly BClickHostService _hostService;
    private readonly BClickClientService _clientService;
    private readonly TrayIconService _trayService;
    private EdgeDropOverlayWindow? _edgeDropOverlay;

    private readonly ObservableCollection<PeerInfo> _connectedClients = new();
    private readonly ObservableCollection<DiscoveredHost> _discoveredHosts = new();
    private readonly ObservableCollection<FileTransferItem> _transfers = new();

    private string? _selectedLayoutPeerId;
    private bool _recordingReturnHotkey;
    private string? _recordingClientHotkeyPeerId;
    private bool _isExiting;
    private bool _isInitializing = true;
    private HwndSource? _hwndSource;

    public MainWindow()
    {
        InitializeComponent();

        _settings = AppSettings.Load();
        _clipboardService = new ClipboardSyncService { IsEnabled = _settings.ClipboardSyncEnabled };
        _fileTransferService = new FileTransferService(_settings.TransfersFolder);
        _hostService = new BClickHostService(_settings, _clipboardService, _fileTransferService);
        _clientService = new BClickClientService(_settings, _clipboardService, _fileTransferService);
        _trayService = new TrayIconService();

        ConnectedClientsList.ItemsSource = _connectedClients;
        ClientHotkeysList.ItemsSource = _connectedClients;
        DiscoveredHostsList.ItemsSource = _discoveredHosts;
        TransfersList.ItemsSource = _transfers;

        WireEvents();
        LoadSettingsIntoUi();
        RebuildLayoutGrid();

        string arch = Environment.Is64BitProcess ? "64-bit (x64)" : "32-bit (x86)";
        string priv = Win32Native.IsProcessElevated() ? "Administrator" : "Standard User";
        string portableTag = AppSettings.IsPortableMode ? " • Portable" : "";
        ElevationBadge.Text = $"{arch} • {priv}{portableTag}";

        _isInitializing = false;

        Loaded += OnWindowLoaded;
        Closing += OnWindowClosing;
        PreviewKeyDown += OnWindowPreviewKeyDown;
    }

    private void WireEvents()
    {
        _clipboardService.LocalTextCopied += text =>
        {
            if (_settings.Mode == AppMode.Host)
                _ = _hostService.BroadcastClipboardTextAsync(text);
            else
                _ = _clientService.SendClipboardTextAsync(text);
        };
        _clipboardService.LocalImageCopied += png =>
        {
            if (_settings.Mode == AppMode.Host)
                _ = _hostService.BroadcastClipboardImageAsync(png);
            else
                _ = _clientService.SendClipboardImageAsync(png);
        };
        _clipboardService.LocalFilesCopied += files =>
        {
            if (_settings.Mode == AppMode.Host)
            {
                foreach (var peer in _hostService.Layout.GetAllPeers().Where(p => !p.IsHost && p.IsConnected))
                    _ = _hostService.SendFilesToPeerAsync(peer.PeerId, files);
            }
            else if (_clientService.IsConnected)
            {
                _ = _clientService.SendFilesToHostAsync(files);
            }
        };
        _clipboardService.ClipboardStatusUpdated += msg => Dispatcher.BeginInvoke(() =>
        {
            StatusText.Text = msg;
        });
        _clipboardService.LogMessage += AppendLog;

        _fileTransferService.TransferUpdated += item => Dispatcher.BeginInvoke(() =>
        {
            var existing = _transfers.FirstOrDefault(t => t.TransferId == item.TransferId);
            if (existing is null)
            {
                _transfers.Insert(0, item);
            }
            else
            {
                int idx = _transfers.IndexOf(existing);
                _transfers[idx] = item;
            }
        });
        _fileTransferService.FileReceived += (peerName, savedPath) => Dispatcher.BeginInvoke(() =>
        {
            _clipboardService.PlaceReceivedFilesOnClipboard(new[] { savedPath });
            _trayService.ShowBalloon("File Received", $"'{Path.GetFileName(savedPath)}' from {peerName} saved & ready to paste (Ctrl+V).");
        });
        _fileTransferService.LogMessage += AppendLog;

        _hostService.EdgeDragDetected += (edge, peer) => Dispatcher.BeginInvoke(() =>
        {
            EnsureEdgeDropOverlay().ShowAtEdge(edge, peer.PeerId, peer.MachineName);
        });
        _hostService.EdgeDragCleared += () => Dispatcher.BeginInvoke(() => _edgeDropOverlay?.ScheduleHide());

        _hostService.StatusChanged += status => Dispatcher.BeginInvoke(() =>
        {
            UpdateStatusBar(status, _hostService.IsRunning, _hostService.IsPaused);
        });
        _hostService.LogMessage += AppendLog;
        _hostService.PeersChanged += peers => Dispatcher.BeginInvoke(() =>
        {
            int prevCount = _connectedClients.Count;
            _connectedClients.Clear();
            foreach (var p in peers.Where(x => !x.IsHost))
                _connectedClients.Add(p);
            MetricPeersText.Text = _connectedClients.Count == 1 ? "1 PC" : $"{_connectedClients.Count} PCs";
            RebuildLayoutGrid();

            // Auto-sync current clipboard when a new client connects so Ctrl+V works right away
            if (_connectedClients.Count > prevCount && _settings.ClipboardSyncEnabled)
                _clipboardService.ForceSyncNow();
        });

        _clientService.StatusChanged += status => Dispatcher.BeginInvoke(() =>
        {
            UpdateStatusBar(status, _clientService.IsConnected, false);
        });
        _clientService.LogMessage += AppendLog;
        _clientService.DiscoveredHostsChanged += hosts => Dispatcher.BeginInvoke(() =>
        {
            _discoveredHosts.Clear();
            foreach (var h in hosts)
                _discoveredHosts.Add(h);
        });
        _clientService.ConnectionStateChanged += connected => Dispatcher.BeginInvoke(() =>
        {
            MetricPeersText.Text = connected ? "1 Host" : "0 PCs";
            UpdateActionButtons();
        });

        _trayService.ShowWindowRequested += () => Dispatcher.BeginInvoke(() =>
        {
            Show();
            WindowState = WindowState.Normal;
            Activate();
        });
        _trayService.ReturnToHostRequested += () => Dispatcher.BeginInvoke(() => _hostService.ReturnFocusToHost());
        _trayService.PauseToggleRequested += () => Dispatcher.BeginInvoke(() =>
        {
            _hostService.IsPaused = !_hostService.IsPaused;
            AppendLog(_hostService.IsPaused ? "Sharing paused." : "Sharing resumed.");
        });
        _trayService.LockAllRequested += () => Dispatcher.BeginInvoke(() =>
        {
            _ = _hostService.BroadcastSystemCommandAsync(SystemCommandKind.LockWorkStation, executeLocally: true);
        });
        _trayService.ScreenSaverAllRequested += () => Dispatcher.BeginInvoke(() =>
        {
            _ = _hostService.BroadcastSystemCommandAsync(SystemCommandKind.StartScreenSaver, executeLocally: true);
        });
        _trayService.ExitRequested += () => Dispatcher.BeginInvoke(ExitApplication);
    }

    private void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        _clipboardService.AttachToWindow(this);

        var helper = new WindowInteropHelper(this);
        _hwndSource = HwndSource.FromHwnd(helper.Handle);
        _hwndSource?.AddHook(SessionWndProc);
        Win32Native.WTSRegisterSessionNotification(helper.Handle, Win32Native.NOTIFY_FOR_THIS_SESSION);
        // Allow drag-and-drop from standard Windows Explorer into elevated BClick (UIPI bypass for WM_DROPFILES)
        Win32Native.EnableElevatedFileDrop(helper.Handle);

        var ips = LanDiscoveryService.GetLocalLanIPv4Addresses();
        LocalIpText.Text = ips.Count > 0 ? ips[0] : "127.0.0.1";

        if (_settings.Mode == AppMode.Client)
        {
            _clientService.StartDiscovery();
        }
    }

    private IntPtr SessionWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32Native.WM_DROPFILES)
        {
            string[] files = Win32Native.ExtractDroppedFiles(wParam);
            if (files.Length > 0)
            {
                HandleDroppedFilesOnMainWindow(files);
            }
            handled = true;
            return IntPtr.Zero;
        }

        if (msg == Win32Native.WM_WTSSESSION_CHANGE)
        {
            int evt = wParam.ToInt32();
            if (evt == Win32Native.WTS_SESSION_LOCK)
            {
                if (_settings.Mode == AppMode.Host)
                    _hostService.HandleLocalSessionLocked();
                else
                    _clientService.HandleLocalSessionLocked();
            }
            else if (evt == Win32Native.WTS_SESSION_UNLOCK)
            {
                if (_settings.Mode == AppMode.Host)
                    _hostService.RefreshHooks();
            }
        }
        return IntPtr.Zero;
    }

    private void HandleDroppedFilesOnMainWindow(string[] files)
    {
        if (_settings.Mode == AppMode.Client)
        {
            if (_clientService.IsConnected)
            {
                _ = _clientService.SendFilesToHostAsync(files);
            }
            else
            {
                AppendLog("Connect to a Host PC first before dropping files.");
            }
            return;
        }

        // Host mode: send to selected layout peer, active peer, or all connected clients
        var connected = _hostService.Layout.GetAllPeers().Where(p => !p.IsHost && p.IsConnected).ToList();
        if (connected.Count == 0)
        {
            AppendLog("No connected Client PCs to receive dropped files.");
            return;
        }

        if (_selectedLayoutPeerId is not null && connected.Any(p => p.PeerId == _selectedLayoutPeerId))
        {
            _ = _hostService.SendFilesToPeerAsync(_selectedLayoutPeerId, files);
        }
        else if (_hostService.ActivePeerId != "HOST" && connected.Any(p => p.PeerId == _hostService.ActivePeerId))
        {
            _ = _hostService.SendFilesToPeerAsync(_hostService.ActivePeerId, files);
        }
        else
        {
            foreach (var peer in connected)
                _ = _hostService.SendFilesToPeerAsync(peer.PeerId, files);
        }
    }

    private EdgeDropOverlayWindow EnsureEdgeDropOverlay()
    {
        if (_edgeDropOverlay is null)
        {
            _edgeDropOverlay = new EdgeDropOverlayWindow();
            _edgeDropOverlay.FilesDroppedForPeer += (peerId, files) =>
            {
                _ = _hostService.SendFilesToPeerAsync(peerId, files);
            };
        }
        return _edgeDropOverlay;
    }

    private void OnHeaderDragMove(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }

    private void OnMinimizeButtonClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void OnCloseButtonClick(object sender, RoutedEventArgs e) => Close();

    private void OnNavTabChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing || ConnectionView is null) return;

        ConnectionView.Visibility = NavConnectionTab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        LayoutView.Visibility = NavLayoutTab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        FeaturesView.Visibility = NavFeaturesTab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ActivityView.Visibility = NavActivityTab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        AboutView.Visibility = NavAboutTab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

        SectionTitleText.Text =
            NavConnectionTab.IsChecked == true ? "LAN Connection & Pairing" :
            NavLayoutTab.IsChecked == true ? "Visual Screen Arrangement" :
            NavFeaturesTab.IsChecked == true ? "Shared Features & Hotkeys" :
            NavActivityTab.IsChecked == true ? "File Transfers & Activity Log" :
            "About BClick & Developer";
    }

    private void LoadSettingsIntoUi()
    {
        HostModeRadio.IsChecked = _settings.Mode == AppMode.Host;
        ClientModeRadio.IsChecked = _settings.Mode == AppMode.Client;

        MachineNameBox.Text = _settings.MachineName;
        HeroMachineName.Text = _settings.MachineName;
        TcpPortBox.Text = _settings.TcpPort.ToString();
        MetricPortText.Text = _settings.TcpPort.ToString();
        PairingCodeVisibleBox.Text = _settings.PairingCode;
        PairingCodeHiddenBox.Password = _settings.PairingCode;
        HostAddressBox.Text = _settings.HostAddress;
        TransfersFolderBox.Text = _settings.TransfersFolder;

        ClipboardSyncCheck.IsChecked = _settings.ClipboardSyncEnabled;
        DragDropCheck.IsChecked = _settings.DragDropTransferEnabled;
        SyncedLockCheck.IsChecked = _settings.SyncedLockEnabled;
        AutoDiscoveryCheck.IsChecked = _settings.AutoDiscoveryEnabled;
        MinimizeToTrayCheck.IsChecked = _settings.MinimizeToTray;

        QuickClipboardPill.IsChecked = _settings.ClipboardSyncEnabled;
        QuickDragDropPill.IsChecked = _settings.DragDropTransferEnabled;
        QuickLockPill.IsChecked = _settings.SyncedLockEnabled;

        ReturnHotkeyBox.Text = _settings.ReturnToHostHotkey.ToString();
        HeroHotkeyShort.Text = $"Return: {_settings.ReturnToHostHotkey}";
        QuickHotkeyHint.Text = $"Press {_settings.ReturnToHostHotkey} anytime to return to Host.";

        UpdateModePanels();
        UpdateActionButtons();
    }

    private void PersistSettingsFromUi()
    {
        _settings.MachineName = string.IsNullOrWhiteSpace(MachineNameBox.Text) ? Environment.MachineName : MachineNameBox.Text.Trim();
        HeroMachineName.Text = _settings.MachineName;

        if (int.TryParse(TcpPortBox.Text, out int port) && port is >= 1024 and <= 65535)
        {
            _settings.TcpPort = port;
            MetricPortText.Text = port.ToString();
        }

        _settings.PairingCode = PairingCodeVisibleBox.Visibility == Visibility.Visible
            ? PairingCodeVisibleBox.Text.Trim()
            : PairingCodeHiddenBox.Password.Trim();

        if (string.IsNullOrWhiteSpace(_settings.PairingCode))
            _settings.PairingCode = AppSettings.GenerateDefaultPairingCode();

        _settings.HostAddress = HostAddressBox.Text.Trim();
        if (!string.IsNullOrWhiteSpace(TransfersFolderBox.Text))
        {
            _settings.TransfersFolder = TransfersFolderBox.Text.Trim();
            _fileTransferService.TransfersFolder = _settings.TransfersFolder;
        }

        _settings.ClipboardSyncEnabled = ClipboardSyncCheck.IsChecked == true;
        _settings.DragDropTransferEnabled = DragDropCheck.IsChecked == true;
        _settings.SyncedLockEnabled = SyncedLockCheck.IsChecked == true;
        _settings.AutoDiscoveryEnabled = AutoDiscoveryCheck.IsChecked == true;
        _settings.MinimizeToTray = MinimizeToTrayCheck.IsChecked == true;

        _clipboardService.IsEnabled = _settings.ClipboardSyncEnabled;
        _settings.Save();
    }

    private void OnModeRadioChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;

        bool isHost = HostModeRadio.IsChecked == true;
        _settings.Mode = isHost ? AppMode.Host : AppMode.Client;

        _hostService.Stop();
        _clientService.Disconnect();
        _clientService.StopDiscovery();

        if (!isHost)
            _clientService.StartDiscovery();

        UpdateModePanels();
        UpdateActionButtons();
        _settings.Save();
    }

    private void UpdateModePanels()
    {
        bool isHost = _settings.Mode == AppMode.Host;
        HostConnectionPanel.Visibility = isHost ? Visibility.Visible : Visibility.Collapsed;
        ClientConnectionPanel.Visibility = isHost ? Visibility.Collapsed : Visibility.Visible;
        NavLayoutTab.IsEnabled = isHost;
        if (!isHost && NavLayoutTab.IsChecked == true)
            NavConnectionTab.IsChecked = true;

        HeroModeGlyph.Text = isHost ? "H" : "C";
        HeroModeSubtitle.Text = isHost ? "Host • Controller" : "Client • Controlled";
        MetricModeText.Text = isHost ? "Host" : "Client";
    }

    private void UpdateActionButtons()
    {
        if (_settings.Mode == AppMode.Host)
        {
            PrimaryActionButton.Content = _hostService.IsRunning ? "Stop Host" : "Start Host";
        }
        else
        {
            PrimaryActionButton.Content = _clientService.IsConnected ? "Disconnect" : "Connect";
        }
    }

    private async void OnPrimaryActionClick(object sender, RoutedEventArgs e)
    {
        PersistSettingsFromUi();

        if (_settings.Mode == AppMode.Host)
        {
            if (_hostService.IsRunning)
            {
                _hostService.Stop();
            }
            else
            {
                try
                {
                    _hostService.Start();
                }
                catch (Exception ex)
                {
                    System.Windows.MessageBox.Show($"Could not start Host on port {_settings.TcpPort}:\n{ex.Message}", "BClick", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
            UpdateActionButtons();
        }
        else
        {
            if (_clientService.IsConnected)
            {
                _clientService.Disconnect();
                UpdateActionButtons();
            }
            else
            {
                string addr = HostAddressBox.Text.Trim();
                if (string.IsNullOrWhiteSpace(addr))
                {
                    System.Windows.MessageBox.Show("Select a discovered Host or enter the Host's LAN IP address.", "BClick", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                PrimaryActionButton.IsEnabled = false;
                try
                {
                    await _clientService.ConnectAsync(addr, _settings.TcpPort);
                }
                catch (Exception ex)
                {
                    System.Windows.MessageBox.Show($"Could not connect to Host:\n{ex.Message}", "BClick", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                finally
                {
                    PrimaryActionButton.IsEnabled = true;
                    UpdateActionButtons();
                }
            }
        }
    }

    private void OnToggleCodeVisibility(object sender, RoutedEventArgs e)
    {
        if (PairingCodeVisibleBox.Visibility == Visibility.Visible)
        {
            PairingCodeHiddenBox.Password = PairingCodeVisibleBox.Text;
            PairingCodeVisibleBox.Visibility = Visibility.Collapsed;
            PairingCodeHiddenBox.Visibility = Visibility.Visible;
            ToggleCodeVisibilityBtn.Content = "Show";
        }
        else
        {
            PairingCodeVisibleBox.Text = PairingCodeHiddenBox.Password;
            PairingCodeHiddenBox.Visibility = Visibility.Collapsed;
            PairingCodeVisibleBox.Visibility = Visibility.Visible;
            ToggleCodeVisibilityBtn.Content = "Hide";
        }
    }

    private void OnGeneratePairingCode(object sender, RoutedEventArgs e)
    {
        string code = AppSettings.GenerateDefaultPairingCode();
        PairingCodeVisibleBox.Text = code;
        PairingCodeHiddenBox.Password = code;
        PersistSettingsFromUi();
        AppendLog("Generated a new pairing code.");
    }

    private void OnDiscoveredHostSelected(object sender, SelectionChangedEventArgs e)
    {
        if (DiscoveredHostsList.SelectedItem is DiscoveredHost host)
        {
            HostAddressBox.Text = host.IpAddress;
            TcpPortBox.Text = host.TcpPort.ToString();
            MetricPortText.Text = host.TcpPort.ToString();
        }
    }

    private void OnFocusPeerClick(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string peerId)
            _hostService.SwitchFocusToPeer(peerId);
    }

    private void OnSendFileToPeerClick(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button btn || btn.Tag is not string peerId)
            return;

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select file(s) to send over LAN",
            Multiselect = true
        };
        if (dialog.ShowDialog() == true && dialog.FileNames.Length > 0)
        {
            _ = _hostService.SendFilesToPeerAsync(peerId, dialog.FileNames);
        }
    }

    private void OnReturnFocusClick(object sender, RoutedEventArgs e) => _hostService.ReturnFocusToHost();
    private void OnGoToLayoutTabClick(object sender, RoutedEventArgs e) => NavLayoutTab.IsChecked = true;
    private void OnSyncClipboardNowClick(object sender, RoutedEventArgs e) => _clipboardService.ForceSyncNow();

    private void OnOpenDeveloperEmailClick(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("mailto:bomboogalway@gmail.com") { UseShellExecute = true }); }
        catch { }
    }

    private void OnOpenDeveloperWebsiteClick(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("https://bomboogalway.com") { UseShellExecute = true }); }
        catch { }
    }

    // ---------------- Visual 3x3 Screen Arrangement Grid ----------------

    private void RebuildLayoutGrid()
    {
        ScreenLayoutGrid.Children.Clear();
        var peers = _hostService.Layout.GetAllPeers();

        for (int gy = -1; gy <= 1; gy++)
        {
            for (int gx = -1; gx <= 1; gx++)
            {
                int cellX = gx;
                int cellY = gy;
                var occupant = peers.FirstOrDefault(p => p.GridX == cellX && p.GridY == cellY);

                var card = new Border
                {
                    Margin = new Thickness(7),
                    CornerRadius = new CornerRadius(18),
                    BorderThickness = new Thickness(2),
                    AllowDrop = occupant is not null && !occupant.IsHost,
                    Cursor = System.Windows.Input.Cursors.Hand
                };

                if (occupant is not null && occupant.IsHost)
                {
                    card.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 32, 34));
                    card.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(255, 87, 51));
                    card.Child = BuildMonitorCardContent(occupant, "HOST (Center)", isDark: true, isAccent: false);
                }
                else if (occupant is not null)
                {
                    bool isSelected = _selectedLayoutPeerId == occupant.PeerId;
                    card.Background = new SolidColorBrush(isSelected
                        ? System.Windows.Media.Color.FromRgb(255, 87, 51)
                        : System.Windows.Media.Color.FromRgb(247, 247, 245));
                    card.BorderBrush = new SolidColorBrush(isSelected
                        ? System.Windows.Media.Color.FromRgb(30, 32, 34)
                        : System.Windows.Media.Color.FromRgb(212, 214, 217));
                    card.Child = BuildMonitorCardContent(occupant, isSelected ? "Selected — click an empty slot" : "Click to move • Drop files", isDark: false, isAccent: isSelected);

                    string peerId = occupant.PeerId;
                    card.MouseLeftButtonDown += (_, _) =>
                    {
                        _selectedLayoutPeerId = _selectedLayoutPeerId == peerId ? null : peerId;
                        SelectedLayoutPeerHint.Text = _selectedLayoutPeerId is null
                            ? ""
                            : $"Moving '{occupant.MachineName}' — click a target slot";
                        SelectedLayoutHintPill.Visibility = _selectedLayoutPeerId is null ? Visibility.Collapsed : Visibility.Visible;
                        RebuildLayoutGrid();
                    };

                    card.DragOver += (_, ev) =>
                    {
                        ev.Effects = ev.Data.GetDataPresent(System.Windows.DataFormats.FileDrop)
                            ? System.Windows.DragDropEffects.Copy
                            : System.Windows.DragDropEffects.None;
                        ev.Handled = true;
                    };
                    card.Drop += (_, ev) =>
                    {
                        if (ev.Data.GetDataPresent(System.Windows.DataFormats.FileDrop) &&
                            ev.Data.GetData(System.Windows.DataFormats.FileDrop) is string[] files)
                        {
                            _ = _hostService.SendFilesToPeerAsync(peerId, files);
                        }
                        ev.Handled = true;
                    };
                }
                else
                {
                    string slotName = (cellX, cellY) switch
                    {
                        (-1, 0) => "Left",
                        (1, 0) => "Right",
                        (0, -1) => "Above",
                        (0, 1) => "Below",
                        _ => $"({cellX}, {cellY})"
                    };

                    card.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(238, 238, 232));
                    card.BorderBrush = new SolidColorBrush(_selectedLayoutPeerId is not null
                        ? System.Windows.Media.Color.FromRgb(35, 37, 34)
                        : System.Windows.Media.Color.FromRgb(218, 218, 210));

                    card.Child = new StackPanel
                    {
                        VerticalAlignment = VerticalAlignment.Center,
                        HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                        Children =
                        {
                            new TextBlock
                            {
                                Text = slotName,
                                Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(71, 73, 70)),
                                FontWeight = FontWeights.SemiBold,
                                FontSize = 13,
                                HorizontalAlignment = System.Windows.HorizontalAlignment.Center
                            },
                            new TextBlock
                            {
                                Text = _selectedLayoutPeerId is not null ? "Click to place here" : "Open slot",
                                Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(130, 133, 127)),
                                FontSize = 11,
                                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                                Margin = new Thickness(0, 2, 0, 0)
                            }
                        }
                    };

                    card.MouseLeftButtonDown += (_, _) =>
                    {
                        if (_selectedLayoutPeerId is not null)
                        {
                            _hostService.MovePeerInLayout(_selectedLayoutPeerId, cellX, cellY);
                            _selectedLayoutPeerId = null;
                            SelectedLayoutPeerHint.Text = "";
                            SelectedLayoutHintPill.Visibility = Visibility.Collapsed;
                        }
                    };
                }

                ScreenLayoutGrid.Children.Add(card);
            }
        }
    }

    private static UIElement BuildMonitorCardContent(PeerInfo peer, string subtitle, bool isDark, bool isAccent)
    {
        var appFont = (System.Windows.Media.FontFamily)System.Windows.Application.Current.Resources["AppFont"];
        var primaryBrush = (isDark || isAccent)
            ? System.Windows.Media.Brushes.White
            : new SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 32, 34));
        var secondaryBrush = isDark
            ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(255, 87, 51))
            : isAccent
                ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(255, 232, 224))
                : new SolidColorBrush(System.Windows.Media.Color.FromRgb(138, 142, 147));

        return new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            Margin = new Thickness(8),
            Children =
            {
                new TextBlock
                {
                    Text = peer.MachineName,
                    FontFamily = appFont,
                    Foreground = primaryBrush,
                    FontWeight = FontWeights.ExtraBold,
                    FontSize = 13.5,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                },
                new TextBlock
                {
                    Text = peer.ResolutionText,
                    FontFamily = appFont,
                    Foreground = secondaryBrush,
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                    Margin = new Thickness(0, 3, 0, 0)
                },
                new TextBlock
                {
                    Text = subtitle,
                    FontFamily = appFont,
                    Foreground = isDark ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(190, 194, 187)) : secondaryBrush,
                    FontWeight = FontWeights.Light,
                    FontSize = 10,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                    Margin = new Thickness(0, 3, 0, 0)
                }
            }
        };
    }

    // ---------------- Client Drop Zone ----------------

    private void OnClientDropZoneDragOver(object sender, System.Windows.DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop) && _clientService.IsConnected
            ? System.Windows.DragDropEffects.Copy
            : System.Windows.DragDropEffects.None;
        e.Handled = true;
    }

    private void OnClientDropZoneDrop(object sender, System.Windows.DragEventArgs e)
    {
        if (e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop) &&
            e.Data.GetData(System.Windows.DataFormats.FileDrop) is string[] files &&
            _clientService.IsConnected)
        {
            _ = _clientService.SendFilesToHostAsync(files);
        }
        e.Handled = true;
    }

    // ---------------- Features & Hotkeys ----------------

    private void OnQuickPillChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _isInitializing = true;
        ClipboardSyncCheck.IsChecked = QuickClipboardPill.IsChecked;
        DragDropCheck.IsChecked = QuickDragDropPill.IsChecked;
        SyncedLockCheck.IsChecked = QuickLockPill.IsChecked;
        _isInitializing = false;
        PersistSettingsFromUi();
    }

    private void OnSettingToggleChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _isInitializing = true;
        QuickClipboardPill.IsChecked = ClipboardSyncCheck.IsChecked;
        QuickDragDropPill.IsChecked = DragDropCheck.IsChecked;
        QuickLockPill.IsChecked = SyncedLockCheck.IsChecked;
        _isInitializing = false;
        PersistSettingsFromUi();
    }

    private void OnOpenTransfersFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_settings.TransfersFolder);
            Process.Start(new ProcessStartInfo
            {
                FileName = _settings.TransfersFolder,
                UseShellExecute = true
            });
        }
        catch { }
    }

    private void OnLockAllClick(object sender, RoutedEventArgs e)
    {
        if (_settings.Mode == AppMode.Host)
            _ = _hostService.BroadcastSystemCommandAsync(SystemCommandKind.LockWorkStation, executeLocally: true);
        else
            Win32Native.LockWorkStation();
    }

    private void OnScreenSaverAllClick(object sender, RoutedEventArgs e)
    {
        if (_settings.Mode == AppMode.Host)
            _ = _hostService.BroadcastSystemCommandAsync(SystemCommandKind.StartScreenSaver, executeLocally: true);
        else
            Win32Native.TriggerScreenSaver();
    }

    private void OnUninstallAppClick(object sender, RoutedEventArgs e)
    {
        string baseDir = AppContext.BaseDirectory;
        string uninstaller = Path.Combine(baseDir, "unins000.exe");

        if (File.Exists(uninstaller))
        {
            var confirm = System.Windows.MessageBox.Show(
                "This will close BClick and launch the full uninstaller to remove the app, settings, firewall rules, and leftovers.\n\nContinue?",
                "Uninstall BClick",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (confirm != MessageBoxResult.Yes) return;

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = uninstaller,
                    UseShellExecute = true
                });
                ExitApplication();
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show($"Could not launch uninstaller:\n{ex.Message}", "Uninstall BClick", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            return;
        }

        // Portable / standalone mode clean removal
        var portableConfirm = System.Windows.MessageBox.Show(
            "Remove BClick and all leftovers (settings, firewall rule, auto-start task, and temporary cache) from this PC?",
            "Uninstall BClick",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (portableConfirm != MessageBoxResult.Yes) return;

        bool deleteTransfers = false;
        if (Directory.Exists(_settings.TransfersFolder))
        {
            var trConfirm = System.Windows.MessageBox.Show(
                $"Also delete received files in:\n{_settings.TransfersFolder}?",
                "Delete Transferred Files?",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            deleteTransfers = trConfirm == MessageBoxResult.Yes;
        }

        try
        {
            // Clean firewall rule & scheduled task
            RunHiddenProcess("netsh", "advfirewall firewall delete rule name=\"BClick LAN Sharing\"");
            RunHiddenProcess("schtasks", "/Delete /TN \"BClick AutoStart\" /F");

            // Clean %APPDATA%\BClick and .NET single-file extraction cache
            string appDataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BClick");
            string netTempDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp", ".net", "BClick");
            string localDataDir = Path.Combine(baseDir, "Data");

            if (Directory.Exists(appDataDir)) Directory.Delete(appDataDir, true);
            if (Directory.Exists(netTempDir)) Directory.Delete(netTempDir, true);
            if (AppSettings.IsPortableMode && Directory.Exists(localDataDir)) Directory.Delete(localDataDir, true);
            if (deleteTransfers && Directory.Exists(_settings.TransfersFolder)) Directory.Delete(_settings.TransfersFolder, true);

            // Schedule self-removal of BClick.exe after exit
            string exePath = Environment.ProcessPath ?? Path.Combine(baseDir, "BClick.exe");
            string cleanupCmd = $"/c timeout /t 2 /nobreak >nul & del /f /q \"{exePath}\"";
            Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = cleanupCmd,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                UseShellExecute = false
            });
        }
        catch { }

        ExitApplication();
    }

    private static void RunHiddenProcess(string fileName, string arguments)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                UseShellExecute = false
            });
            p?.WaitForExit(3000);
        }
        catch { }
    }

    private void OnRecordReturnHotkeyClick(object sender, RoutedEventArgs e)
    {
        _recordingReturnHotkey = true;
        _recordingClientHotkeyPeerId = null;
        HotkeyCaptureStatus.Text = "Press your desired key combination for Return-to-Host (Esc to cancel)...";
    }

    private void OnRecordClientHotkeyClick(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string peerId)
        {
            _recordingReturnHotkey = false;
            _recordingClientHotkeyPeerId = peerId;
            HotkeyCaptureStatus.Text = "Press your desired key combination for this Client PC (Esc to cancel)...";
        }
    }

    private void OnWindowPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (!_recordingReturnHotkey && _recordingClientHotkeyPeerId is null)
            return;

        e.Handled = true;
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key == Key.Escape)
        {
            _recordingReturnHotkey = false;
            _recordingClientHotkeyPeerId = null;
            HotkeyCaptureStatus.Text = "Hotkey recording cancelled.";
            return;
        }

        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
        {
            return;
        }

        KeyModifiers mods = KeyModifiers.None;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) mods |= KeyModifiers.Control;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) mods |= KeyModifiers.Alt;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) mods |= KeyModifiers.Shift;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Windows)) mods |= KeyModifiers.Win;

        uint vk = (uint)KeyInterop.VirtualKeyFromKey(key);
        var binding = new HotkeyBinding(mods, vk);

        if (_recordingReturnHotkey)
        {
            _settings.ReturnToHostHotkey = binding;
            _settings.Save();
            ReturnHotkeyBox.Text = binding.ToString();
            HeroHotkeyShort.Text = $"Return: {binding}";
            QuickHotkeyHint.Text = $"Press {binding} anytime to return to Host.";
            HotkeyCaptureStatus.Text = $"Saved Return-to-Host hotkey: {binding}";
            _recordingReturnHotkey = false;
        }
        else if (_recordingClientHotkeyPeerId is not null)
        {
            _hostService.SetPeerHotkey(_recordingClientHotkeyPeerId, binding);
            HotkeyCaptureStatus.Text = $"Saved client switch hotkey: {binding}";
            _recordingClientHotkeyPeerId = null;
        }
    }

    // ---------------- Status, Logging & Tray Lifecycle ----------------

    private void UpdateStatusBar(string status, bool isActive, bool isPaused)
    {
        StatusText.Text = status;
        StatusDot.Fill = new SolidColorBrush(isPaused
            ? System.Windows.Media.Color.FromRgb(245, 158, 11)
            : isActive
                ? System.Windows.Media.Color.FromRgb(255, 87, 51)
                : System.Windows.Media.Color.FromRgb(138, 142, 147));
        _trayService.UpdateStatus(status, isActive, isPaused);
    }

    private void AppendLog(string message)
    {
        Dispatcher.BeginInvoke(() =>
        {
            string line = $"[{DateTime.Now:HH:mm:ss}] {message}";
            if (ActivityLogBox.Text.Length > 24000)
                ActivityLogBox.Text = ActivityLogBox.Text[^12000..];
            ActivityLogBox.AppendText(line + Environment.NewLine);
            ActivityLogBox.ScrollToEnd();
        });
    }

    private void OnClearLogClick(object sender, RoutedEventArgs e) => ActivityLogBox.Clear();

    private void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_isExiting && _settings.MinimizeToTray)
        {
            e.Cancel = true;
            Hide();
            _trayService.ShowBalloon("BClick is still running", "BClick minimized to the system tray. Right-click the tray icon to exit.");
            return;
        }

        CleanupAndExit();
    }

    private void ExitApplication()
    {
        _isExiting = true;
        Close();
        System.Windows.Application.Current.Shutdown();
    }

    private void CleanupAndExit()
    {
        PersistSettingsFromUi();
        try
        {
            var helper = new WindowInteropHelper(this);
            if (helper.Handle != IntPtr.Zero)
                Win32Native.WTSUnRegisterSessionNotification(helper.Handle);
        }
        catch { }

        _edgeDropOverlay?.Close();
        _hostService.Dispose();
        _clientService.Dispose();
        _clipboardService.Dispose();
        _fileTransferService.Dispose();
        _trayService.Dispose();
    }
}
