using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Runtime.InteropServices;
using System.Net.Http;
using System.Reflection;
using System.Windows.Interop;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using GVPN.Services;
using Microsoft.Win32;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using MessageBox = System.Windows.MessageBox;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;

namespace GVPN;

public partial class MainWindow : Window
{
    private static readonly HttpClient UpdateHttpClient = new() { Timeout = TimeSpan.FromSeconds(20) };
    private const string LatestReleaseApi = "https://api.github.com/repos/JuniorSantana93/GVPN/releases/latest";
    private const string UpdateScript = """
        param([int]$ProcessId,[string]$DownloadedPath,[string]$TargetPath,[string]$BackupPath)
        $ErrorActionPreference = 'Stop'
        try {
            try { Wait-Process -Id $ProcessId -ErrorAction Stop } catch { }
            if (-not (Test-Path -LiteralPath $DownloadedPath -PathType Leaf)) { throw 'O executável baixado não foi encontrado.' }
            if (-not (Test-Path -LiteralPath $TargetPath -PathType Leaf)) { throw 'O executável atual não foi encontrado.' }
            Move-Item -LiteralPath $TargetPath -Destination $BackupPath -Force
            try {
                Move-Item -LiteralPath $DownloadedPath -Destination $TargetPath -Force
                Start-Process -FilePath $TargetPath
                Remove-Item -LiteralPath $BackupPath -Force
            }
            catch {
                if (Test-Path -LiteralPath $TargetPath) { Remove-Item -LiteralPath $TargetPath -Force }
                if (Test-Path -LiteralPath $BackupPath) { Move-Item -LiteralPath $BackupPath -Destination $TargetPath -Force }
                throw
            }
        }
        catch {
            Add-Type -AssemblyName System.Windows.Forms
            [System.Windows.Forms.MessageBox]::Show("Não foi possível concluir a atualização do GVPN. O executável anterior foi restaurado quando possível.`n`n$($_.Exception.Message)", 'Atualização do GVPN', 'OK', 'Error') | Out-Null
        }
        finally {
            if (Test-Path -LiteralPath $DownloadedPath) { Remove-Item -LiteralPath $DownloadedPath -Force -ErrorAction SilentlyContinue }
        }
        """;
    private readonly ProtonVpnService _proton = new();
    private readonly GuestVpnService _guestVpn = new();
    private readonly SavedProtonCredentials _savedCredentials = new();
    private readonly NetworkTunnelManager _tunnel = new();
    private readonly DispatcherTimer _connectionTimer;
    private readonly string _settingsFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GVPN", "app-settings.json");
    private readonly string _splitAppsFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GVPN", "split-apps.json");
    private readonly List<string> _tunneledApps = new();
    private readonly Dictionary<string, string> _appIconCache = new(StringComparer.OrdinalIgnoreCase);
    private List<ProtonServer> _servers = new();
    private AppSettings _settings = new();
    private string _username = "";
    private string _loginHint = "";
    private string _selectedServer = "";
    private string _sort = "Ordem alfabética";
    private string _region = "";
    private string _serverSummary = "";
    private string _loginError = "";
    private string _connectionStatus = "VPN DESCONECTADA";
    private bool _busy;
    private bool _refreshingServers;
    private bool _waitingForTwoFactor;
    private bool _saveLogin;
    private bool _isFree = true;
    private bool _isGuestMode;
    private bool _updateAvailable;
    private bool _showStartupUpdatePrompt;
    private bool _updateApplying;
    private string _updateStatus = "Atualização automática ativada. Será verificada ao iniciar.";
    private string _latestVersion = "";
    private string _latestReleaseUrl = "https://github.com/JuniorSantana93/GVPN/releases/latest";
    private string _latestAssetDownloadUrl = "";
    private string _latestAssetSha256 = "";
    private long _latestAssetSize;
    private long _settingsSaveRevision;
    private string _settingsSaveError = "";
    private bool _allowExit;
    private bool _shutdownInProgress;
    private bool _shutdownComplete;
    private bool _webMessageHandlerRegistered;
    private bool _webProcessFailureHandlerRegistered;
    private bool _webControlNeedsRecreation;
    private int _webRecoveryRetryScheduled;
    private bool _webUiRendered;
    private TaskCompletionSource<bool>? _webUiReadySource;
    private WebView2? AppWebView;
    private bool _startupCompleted;
    private readonly SemaphoreSlim _webRecoveryGate = new(1, 1);
    private readonly CancellationTokenSource _webRecoveryCancellation = new();
    private string? _embeddedHtml;
    private bool _autoReconnectInProgress;
    private CancellationTokenSource? _autoReconnectCancellation;
    private CancellationTokenSource? _connectionAttemptCancellation;
    private ProtonServer? _connectedServer;
    private DateTime _connectedAt;
    private System.Windows.Forms.NotifyIcon? _trayIcon;

    private string ActiveProfilePath => _isGuestMode ? _guestVpn.ProfilePath : _proton.ProfileFile;

    public MainWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => ApplyDarkTitleBar();
        Closing += MainWindow_Closing;
        LoadAppSettings();
        LoadSplitApps();
        if (_settings.CloseToTray) InitializeTrayIcon();
        _connectionTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _connectionTimer.Tick += (_, _) => _ = AppWebView?.ExecuteScriptAsync($"window.gvpn?.updateDuration({JsonSerializer.Serialize(ConnectionDuration)})");
        _tunnel.ConnectionLost += (_, message) => Dispatcher.BeginInvoke(new Action(async () => await HandleConnectionLostAsync(message)));
    }

    private string ConnectionDuration
    {
        get
        {
            if (!_tunnel.IsConnected) return "00:00:00";
            var elapsed = DateTime.Now - _connectedAt;
            return $"{(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}";
        }
    }

    private void ApplyDarkTitleBar()
    {
        IntPtr handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero) return;

        uint enabled = 1;
        SetDwmAttribute(handle, 20, ref enabled); // DWMWA_USE_IMMERSIVE_DARK_MODE

        // Windows 11 supports explicit non-client colors; older versions keep the dark-mode fallback above.
        uint captionColor = ToColorRef(0x0B, 0x11, 0x19);
        uint borderColor = ToColorRef(0x0B, 0x11, 0x19);
        uint textColor = ToColorRef(0xF2, 0xF6, 0xFB);
        SetDwmAttribute(handle, 35, ref captionColor); // DWMWA_CAPTION_COLOR
        SetDwmAttribute(handle, 34, ref borderColor);  // DWMWA_BORDER_COLOR
        SetDwmAttribute(handle, 36, ref textColor);    // DWMWA_TEXT_COLOR
    }

    private static uint ToColorRef(byte red, byte green, byte blue) => (uint)(red | (green << 8) | (blue << 16));

    private static void SetDwmAttribute(IntPtr handle, int attribute, ref uint value)
    {
        try { _ = DwmSetWindowAttribute(handle, attribute, ref value, sizeof(uint)); }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref uint value, uint valueSize);

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        await InitializeAndCompleteStartupAsync();
    }

    private async Task InitializeAndCompleteStartupAsync()
    {
        ShowRecoveryCover();
        if (!await _webRecoveryGate.WaitAsync(0))
        {
            if (_webControlNeedsRecreation && Interlocked.CompareExchange(ref _webRecoveryRetryScheduled, 1, 0) == 0)
                _ = RetryWebRecoveryWhenIdleAsync();
            return;
        }
        int attempt = 0;
        try
        {
            while (!_shutdownInProgress && !_webRecoveryCancellation.IsCancellationRequested)
            {
                try
                {
                    if (attempt > 0)
                        ShowRecoveryCover();
                    if (_webControlNeedsRecreation)
                        RecreateWebViewControl();
                    var saved = _savedCredentials.Load();
                    _saveLogin = saved.HasValue;
                    string? sessionUser = await _proton.GetStoredUsernameAsync();
                    if (_settings.StartAsGuest)
                    {
                        _username = "Convidado";
                        _isGuestMode = true;
                        _busy = true;
                        _serverSummary = "Iniciando modo convidado…";
                    }
                    else if (!string.IsNullOrWhiteSpace(sessionUser))
                    {
                        _username = sessionUser;
                        _busy = true;
                        _serverSummary = "Carregando servidores disponíveis…";
                    }
                    await InitializeWebViewAsync();
                    if (_startupCompleted)
                    {
                        await PushWebStateAsync();
                        RevealStartupWindow();
                        return;
                    }

                    _startupCompleted = true;
                    try
                    {
                        if (_settings.CheckUpdatesOnStartup) _ = CheckForUpdatesAsync(silent: true, showStartupPrompt: true);
                        if (_settings.StartAsGuest)
                        {
                            _username = "Convidado";
                            _isGuestMode = true;
                            _serverSummary = "Iniciando modo convidado…";
                            await PushWebStateAsync();
                            RevealStartupWindow();
                            await EnterGuestModeAsync();
                            await TryAutoConnectLastServerAsync();
                        }
                        else if (!string.IsNullOrWhiteSpace(sessionUser))
                        {
                            _username = sessionUser;
                            _serverSummary = "Carregando servidores disponíveis…";
                            await PushWebStateAsync();
                            RevealStartupWindow();
                            await LoadAccountAndServersAsync(sessionUser);
                            await TryAutoConnectLastServerAsync();
                        }
                        else
                        {
                            // Sem sessão: abre na tela de login com os dados
                            // salvos preenchidos, sem autenticar automaticamente.
                            _username = "";
                            _loginHint = saved?.Username ?? "";
                            await PushWebStateAsync();
                            RevealStartupWindow();
                        }
                        ApplyStartMinimized();
                    }
                    catch (Exception ex)
                    {
                        _loginError = $"A interface abriu, mas não foi possível restaurar os dados da sessão: {ex.Message}";
                        await PushWebStateAsync();
                    }
                    return;
                }
                catch (Exception ex)
                {
                    attempt++;
                    int delaySeconds = _webControlNeedsRecreation ? 0 : Math.Min(attempt, 3);
                    ShowRecoveryCover();
                    Debug.WriteLine($"Falha ao inicializar a interface WebView2; nova tentativa em {delaySeconds}s: {ex}");
                    try { if (delaySeconds > 0) await Task.Delay(TimeSpan.FromSeconds(delaySeconds), _webRecoveryCancellation.Token); }
                    catch (OperationCanceledException) { return; }
                }
            }
        }
        finally { _webRecoveryGate.Release(); }
    }

    private async Task RetryWebRecoveryWhenIdleAsync()
    {
        try
        {
            while (!_shutdownInProgress && !_webRecoveryCancellation.IsCancellationRequested && _webControlNeedsRecreation)
            {
                await Task.Delay(150, _webRecoveryCancellation.Token);
                if (_webRecoveryGate.CurrentCount > 0)
                    await InitializeAndCompleteStartupAsync();
            }
        }
        catch (OperationCanceledException) { }
        finally { Interlocked.Exchange(ref _webRecoveryRetryScheduled, 0); }
    }

    private void ShowRecoveryCover()
    {
        StartupFallback.Visibility = Visibility.Visible;
        ShowInTaskbar = true;
        Opacity = 1;
    }

    private void RecreateWebViewControl()
    {
        WebView2? failedView = AppWebView;
        AppWebView = null;
        if (failedView is not null)
        {
            WebViewHost.Children.Remove(failedView);
            try { failedView.Dispose(); }
            catch (ObjectDisposedException) { }
        }
        _webMessageHandlerRegistered = false;
        _webProcessFailureHandlerRegistered = false;
        _webControlNeedsRecreation = false;
    }

    private WebView2 CreateWebViewControl()
    {
        var view = new WebView2();
        WebViewHost.Children.Add(view);
        AppWebView = view;
        return view;
    }

    private void RevealStartupWindow()
    {
        if (_webUiRendered)
        {
            StartupFallback.Visibility = Visibility.Collapsed;
            ShowInTaskbar = true;
            Opacity = 1;
        }
    }

    private async Task InitializeWebViewAsync()
    {
        WebView2 webView = AppWebView ?? CreateWebViewControl();
        if (webView.CoreWebView2 is null)
        {
            var webViewEnvironment = await WebViewEnvironmentProvider.GetAsync();
            await webView.EnsureCoreWebView2Async(webViewEnvironment);
        }
        CoreWebView2 core = webView.CoreWebView2 ?? throw new InvalidOperationException("O WebView2 não foi inicializado.");
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.AreDevToolsEnabled = false;
        if (!_webMessageHandlerRegistered)
        {
            core.WebMessageReceived += WebView_WebMessageReceived;
            _webMessageHandlerRegistered = true;
        }
        if (!_webProcessFailureHandlerRegistered)
        {
            core.ProcessFailed += (_, args) =>
            {
                if (args.ProcessFailedKind is not (CoreWebView2ProcessFailedKind.BrowserProcessExited or CoreWebView2ProcessFailedKind.RenderProcessExited))
                    return;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_shutdownInProgress) return;
                    _webControlNeedsRecreation = true;
                    ShowRecoveryCover();
                    _ = InitializeAndCompleteStartupAsync();
                }));
            };
            _webProcessFailureHandlerRegistered = true;
        }
        _embeddedHtml ??= await EmbeddedResources.ReadTextAsync("GVPN.Embedded.Web.index.html");
        _webUiRendered = false;
        _webUiReadySource = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnLoaded(object? _, CoreWebView2NavigationCompletedEventArgs args)
        {
            webView.NavigationCompleted -= OnLoaded;
            if (args.IsSuccess) loaded.TrySetResult(true);
            else loaded.TrySetException(new InvalidOperationException($"O WebView2 não carregou a interface (código {args.WebErrorStatus})."));
        }
        webView.NavigationCompleted += OnLoaded;
        webView.NavigateToString(CreateInitialHtml());
        Task timeout = Task.Delay(TimeSpan.FromSeconds(30));
        if (await Task.WhenAny(loaded.Task, timeout) != loaded.Task)
        {
            webView.NavigationCompleted -= OnLoaded;
            throw new TimeoutException("A interface WebView2 não respondeu em 30 segundos.");
        }
        await loaded.Task;
        Task renderTimeout = Task.Delay(TimeSpan.FromSeconds(12));
        if (await Task.WhenAny(_webUiReadySource.Task, renderTimeout) != _webUiReadySource.Task)
            throw new TimeoutException("A interface ainda não confirmou a renderização.");
        await _webUiReadySource.Task;
    }

    private async void WebView_WebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var message = JsonDocument.Parse(e.WebMessageAsJson);
            var root = message.RootElement;
            string action = ReadString(root, "action");
            if (_busy && (action is "connect" or "disconnect" or "refresh" or "login" or "guest-mode")) return;
            switch (action)
            {
                case "ui-ready":
                    _webUiRendered = true;
                    _webUiReadySource?.TrySetResult(true);
                    RevealStartupWindow();
                    break;
                case "ui-render-error":
                    Debug.WriteLine($"Falha ao renderizar a interface GVPN: {ReadString(root, "message")}");
                    break;
                case "login": await LoginAsync(root); break;
                case "guest-mode": await EnterGuestModeAsync(); break;
                case "create-account": OpenProtonSignup(); break;
                case "select-server": await SelectServerAsync(ReadString(root, "name")); break;
                case "sort":
                    _sort = ReadString(root, "value");
                    _settings.ServerSort = _sort;
                    PersistViewPreferences();
                    await PushWebStateAsync();
                    break;
                case "region":
                    _region = ReadString(root, "value");
                    _settings.ServerRegion = _region;
                    PersistViewPreferences();
                    await PushWebStateAsync();
                    break;
                case "connect": case "disconnect": await ToggleConnectionAsync(); break;
                case "refresh": await RefreshServersAsync(); break;
                case "add-app": AddSplitApp(); await PushWebStateAsync(); break;
                case "remove-app": RemoveSplitApp(root); await PushWebStateAsync(); break;
                case "logout": await LogoutAsync(); break;
                case "update-setting": await UpdateSettingAsync(root); break;
                case "check-updates": await CheckForUpdatesAsync(silent: false); break;
                case "dismiss-update": _showStartupUpdatePrompt = false; await PushWebStateAsync(); break;
                case "open-update": OpenLatestRelease(); break;
                case "update-app": await DownloadAndInstallUpdateAsync(); break;
                case "account": ShowAccount(); break;
                case "support": OpenSupport(); break;
                case "minimize": WindowState = WindowState.Minimized; break;
                case "close": Close(); break;
            }
        }
        catch (Exception ex)
        {
            _loginError = ex.Message;
            await PushWebStateAsync();
        }
    }

    private async Task LoginAsync(JsonElement root)
    {
        string username = ReadString(root, "username").Trim();
        string password = ReadString(root, "password");
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
        {
            _loginError = "Informe seu usuário e senha Proton.";
            await PushWebStateAsync();
            return;
        }
        _busy = true; _loginError = "";
        _isGuestMode = false;
        _loginHint = username;
        _saveLogin = ReadBool(root, "saveLogin");
        if (!_saveLogin) _savedCredentials.Delete();
        await PushWebStateAsync();
        try
        {
            var result = await LoginWithHumanVerificationAsync(username, password,
                _waitingForTwoFactor ? ReadString(root, "twoFactor").Trim() : null);
            if (!result.Success)
            {
                if (result.Code == "TWO_FACTOR_REQUIRED") _waitingForTwoFactor = true;
                _loginError = await FriendlyLoginErrorAsync($"{result.Code} {result.Error ?? "Não foi possível autenticar a conta Proton."}");
                return;
            }

            if (_saveLogin) _savedCredentials.Save(username, password);
            else _savedCredentials.Delete();
            _settings.StartAsGuest = false;
            PersistSettingsSafely();
            _waitingForTwoFactor = false;
            _username = username;
            _loginHint = "";
            await LoadAccountAndServersAsync(username);
            ApplyStartMinimized();
        }
        catch (Exception ex) { _loginError = await FriendlyLoginErrorAsync(ex.Message); }
        finally { _busy = false; await PushWebStateAsync(); }
    }

    private async Task LoadAccountAndServersAsync(string username)
    {
        _busy = true;
        _serverSummary = "Carregando servidores da assinatura…";
        await PushWebStateAsync();
        try
        {
            var result = await _proton.LoadServersAsync(username, PublishServerProgressAsync);
            if (!result.Success && IsExpiredProtonSession(result.Message))
            {
                // Não autentica automaticamente com as credenciais salvas:
                // volta para a tela de login com os dados já preenchidos.
                _username = "";
                _loginHint = username;
                _serverSummary = "A sessão Proton expirou. Entre novamente para carregar os servidores.";
                _loginError = _serverSummary;
                _servers.Clear();
                return;
            }
            if (!result.Success)
            {
                _serverSummary = result.Message;
                _loginError = result.Message;
                return;
            }
            _username = username;
            _loginHint = "";
            _servers = result.Servers;
            _isFree = result.IsFree;
            if (!_tunnel.IsConnected || !_servers.Any(s => s.Name == _selectedServer))
                _selectedServer = GetPreferredServerName() ?? _servers.FirstOrDefault()?.Name ?? "";
            _serverSummary = result.Message;
            _loginError = "";
            _connectedServer = null;
            _connectionStatus = _tunnel.IsConnected ? "VPN CONECTADA" : "VPN DESCONECTADA";
        }
        catch (Exception ex)
        {
            _serverSummary = _servers.Count > 0
                ? $"{_servers.Count} servidores carregados; não foi possível concluir a medição de ping: {ex.Message}"
                : await FriendlyLoginErrorAsync(ex.Message);
            _loginError = _serverSummary;
        }
        finally { _busy = false; await PushWebStateAsync(); }
    }

    private async Task PublishServerProgressAsync(IReadOnlyList<ProtonServer> servers)
    {
        _servers = servers.ToList();
        if (!_servers.Any(server => server.Name == _selectedServer))
            _selectedServer = GetPreferredServerName() ?? _servers.FirstOrDefault()?.Name ?? "";
        _serverSummary = $"Lista e latências carregadas para {_servers.Count} servidores.";
        await PushWebStateAsync();
    }

    private async Task EnterGuestModeAsync()
    {
        _busy = true;
        _isGuestMode = true;
        _username = "Convidado";
        _loginHint = "";
        _loginError = "";
        _servers.Clear();
        _selectedServer = "";
        _serverSummary = "Iniciando sessão convidado…";
        await PushWebStateAsync();
        try
        {
            var result = await _guestVpn.EnterGuestAsync(PublishServerProgressAsync);
            if (!result.Success)
            {
                _username = "";
                _isGuestMode = false;
                _servers.Clear();
                _loginError = result.Message;
                _serverSummary = result.Message;
                return;
            }

            _servers = result.Servers;
            _isFree = true;
            _settings.StartAsGuest = true;
            PersistSettingsSafely();
            _selectedServer = GetPreferredServerName() ?? _servers.FirstOrDefault()?.Name ?? "";
            _serverSummary = result.Message;
            _connectionStatus = "VPN DESCONECTADA";
            _loginError = "";
            ApplyStartMinimized();
        }
        catch (Exception)
        {
            _username = "";
            _isGuestMode = false;
            _loginError = "Não foi possível iniciar o modo convidado. Verifique sua conexão com a internet e tente novamente.";
            _serverSummary = _loginError;
        }
        finally
        {
            _busy = false;
            await PushWebStateAsync();
        }
    }

    private async Task RefreshServersAsync()
    {
        if (string.IsNullOrWhiteSpace(_username)) return;
        _refreshingServers = true;
        _busy = true; _serverSummary = "Atualizando servidores e latência…";
        await PushWebStateAsync();
        try
        {
            var result = _isGuestMode
                ? await _guestVpn.RefreshServersAsync(PublishServerProgressAsync)
                : await _proton.LoadServersAsync(_username, PublishServerProgressAsync);
            if (!result.Success)
            {
                _serverSummary = result.Message;
                await ShowToastAsync(result.Message);
                return;
            }
            _servers = result.Servers;
            if (!_isGuestMode) _isFree = result.IsFree;
            _serverSummary = result.Message;
            if (!_tunnel.IsConnected || !_servers.Any(s => s.Name == _selectedServer))
                _selectedServer = _servers.FirstOrDefault()?.Name ?? "";
        }
        catch (Exception)
        {
            _serverSummary = "Não foi possível atualizar os servidores. Verifique sua conexão com a internet e tente novamente.";
            await ShowToastAsync(_serverSummary);
        }
        finally
        {
            _refreshingServers = false;
            _busy = false;
            await PushWebStateAsync();
        }
    }

    private async Task SelectServerAsync(string serverName)
    {
        if (_busy) return;
        var server = _servers.FirstOrDefault(s => s.Name == serverName);
        if (server is null) return;

        _selectedServer = server.Name;
        RememberSelectedServer();
        PersistViewPreferences();
        if (_tunnel.IsConnected && _connectedServer?.Name == server.Name)
        {
            await PushWebStateAsync();
            return;
        }

        if (_tunnel.IsConnected)
        {
            _busy = true;
            _connectionStatus = "TROCANDO SERVIDOR…";
            await PushWebStateAsync();
            try
            {
                await _tunnel.DisconnectAsync(ActiveProfilePath);
                string? releaseMessage = await ReleaseActivePeerAsync();
                _connectedServer = null;
                _connectionTimer.Stop();
                _connectionStatus = "VPN DESCONECTADA";
                if (!string.IsNullOrWhiteSpace(releaseMessage)) _serverSummary = releaseMessage;
            }
            catch (Exception ex)
            {
                _connectionStatus = _isGuestMode
                    ? "Não foi possível trocar de servidor convidado. A conexão atual foi mantida; tente novamente."
                    : $"Falha ao trocar servidor: {ex.Message}";
                _serverSummary = "A conexão atual foi mantida; tente novamente.";
                _busy = false;
                await PushWebStateAsync();
                return;
            }
            finally
            {
                if (_busy)
                {
                    _busy = false;
                    await PushWebStateAsync();
                }
            }
        }

        await ToggleConnectionAsync();
    }

    private async Task ToggleConnectionAsync(bool autoReconnect = false, int reconnectAttempt = 0)
    {
        if (_tunnel.IsConnected)
        {
            _busy = true; await PushWebStateAsync();
            try
            {
                await _tunnel.DisconnectAsync(ActiveProfilePath);
                string? releaseMessage = await ReleaseActivePeerAsync();
                _proton.ClearProfiles();
                _connectedServer = null;
                _connectionStatus = "VPN DESCONECTADA";
                _connectionTimer.Stop();
                _serverSummary = "";
                if (!string.IsNullOrWhiteSpace(releaseMessage))
                    Debug.WriteLine($"Desconexão local concluída; confirmação de remoção do peer convidado pendente: {releaseMessage}");
            }
            catch (Exception ex)
            {
                _connectionStatus = _isGuestMode
                    ? "Não foi possível desconectar o servidor convidado. Tente novamente."
                    : $"Falha ao desconectar: {ex.Message}";
            }
            finally { _busy = false; await PushWebStateAsync(); }
            return;
        }
        var server = _servers.FirstOrDefault(s => s.Name == _selectedServer);
        if (server is null) { _serverSummary = "Selecione um servidor da lista."; await PushWebStateAsync(); return; }
        RememberSelectedServer();
        PersistViewPreferences();
        if (_isGuestMode && _guestVpn.HasActivePeer)
            _ = await _guestVpn.DisconnectPeerAsync();
        _busy = true;
        _connectionStatus = autoReconnect ? $"RECONEXÃO AUTOMÁTICA ({reconnectAttempt}/5)…" : "PREPARANDO CONEXÃO…";
        _connectedServer = server;
        _serverSummary = autoReconnect ? $"Gerando um novo perfil para o servidor {server.Name}…" : _isGuestMode
            ? "Registrando conexão WireGuard convidada…"
            : "Solicitando o perfil WireGuard à Proton…";
        await PushWebStateAsync();
        using var connectionAttempt = new CancellationTokenSource();
        _connectionAttemptCancellation = connectionAttempt;
        List<string> generatedProfilePaths = [];
        try
        {
            RefreshDiscordSplitAppPaths();
            var generated = _isGuestMode
                ? await _guestVpn.GenerateProfileAsync(server)
                : await _proton.GenerateProfilesAsync(_username, server);
            if (!generated.Success)
            {
                if (_isGuestMode) _ = await _guestVpn.DisconnectPeerAsync();
                _connectionStatus = "FALHA AO GERAR PERFIL";
                _serverSummary = generated.Message;
                _connectedServer = null;
                return;
            }
            generatedProfilePaths = generated.ProfilePaths;

            if (!_tunnel.HasWireSock && autoReconnect && _tunneledApps.Count > 0)
            {
                _connectionStatus = "FALHA NA CONEXÃO";
                _serverSummary = "A reconexão automática não pode restaurar o Split Tunneling porque o WireSock não está disponível.";
                _connectedServer = null;
                return;
            }

            if (!_tunnel.HasWireSock && !autoReconnect)
            {
                if (WireSockInstallDialog.Confirm(this))
                {
                    _connectionStatus = "INSTALANDO WIRESOCK…";
                    _serverSummary = "O WinGet está instalando o WireSock SDK. A janela do instalador pode solicitar sua confirmação.";
                    await PushWebStateAsync();
                    var installation = await _tunnel.InstallWireSockSdkAsync();
                    if (!installation.Success && _tunneledApps.Count > 0)
                    {
                        _connectionStatus = "FALHA NA CONEXÃO";
                        _serverSummary = installation.Message;
                        _connectedServer = null;
                        return;
                    }
                }
                else if (_tunneledApps.Count > 0)
                {
                    _connectionStatus = "FALHA NA CONEXÃO";
                    _serverSummary = "Split Tunneling precisa do WireSock SDK. Instale-o para usar a VPN com programas selecionados.";
                    _connectedServer = null;
                    return;
                }
            }

            _connectionStatus = "PREPARANDO CONEXÃO…";
            _serverSummary = "Verificando a conexão de internet antes de iniciar o túnel…";
            await PushWebStateAsync();
            var probe = await NetworkTunnelManager.CaptureProbeTargetAsync(connectionAttempt.Token);
            if (probe is null)
            {
                _connectionStatus = "FALHA NA CONEXÃO";
                _serverSummary = "Não foi possível verificar sua conexão de internet. Confira a rede e tente novamente.";
                _connectedServer = null;
                return;
            }

            (bool Success, string StatusMessage) connected = (false, "Nenhum endpoint WireGuard foi testado.");
            for (int i = 0; i < generated.ProfilePaths.Count; i++)
            {
                _connectionStatus = autoReconnect
                    ? $"RECONEXÃO AUTOMÁTICA ({reconnectAttempt}/5)…"
                    : generated.ProfilePaths.Count > 1 ? $"TESTANDO ENDPOINT ({i + 1}/{generated.ProfilePaths.Count})…" : "INICIANDO TÚNEL VPN…";
                _serverSummary = i == 0
                    ? _isGuestMode ? "Validando a conexão WireGuard convidada…" : "Validando a conexão WireGuard com a Proton…"
                    : $"O endpoint anterior não confirmou a conexão. Tentando outra rota do servidor {server.Name}…";
                await PushWebStateAsync();
                if (connectionAttempt.IsCancellationRequested) break;
                connected = await _tunnel.ConnectAsync(generated.ProfilePaths[i], _tunneledApps, probe, connectionAttempt.Token);
                if (connected.Success)
                {
                    foreach (string unusedProfile in generated.ProfilePaths.Where(path => !string.Equals(path, generated.ProfilePaths[i], StringComparison.OrdinalIgnoreCase)))
                    {
                        try { File.Delete(unusedProfile); }
                        catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                    }
                    break;
                }
            }
            if (!connected.Success)
            {
                foreach (string failedProfile in generated.ProfilePaths)
                {
                    try { File.Delete(failedProfile); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                _connectionStatus = "FALHA NA CONEXÃO";
                _serverSummary = generated.ProfilePaths.Count > 1
                    ? $"Nenhum dos {generated.ProfilePaths.Count} endpoints WireGuard deste servidor confirmou a saída pela VPN. Último erro: {connected.StatusMessage}"
                    : connected.StatusMessage;
                _connectedServer = null;
                return;
            }
            _connectionStatus = "VPN CONECTADA"; _connectedAt = DateTime.Now; _connectionTimer.Start();
            _serverSummary = generated.ProfilePaths.Count > 1
                ? $"Conectado após validar um dos {generated.ProfilePaths.Count} endpoints. {connected.StatusMessage}"
                : connected.StatusMessage;
        }
        catch (OperationCanceledException) when (connectionAttempt.IsCancellationRequested)
        {
            _connectionStatus = "VPN DESCONECTADA";
            _connectedServer = null;
        }
        catch (Exception ex)
        {
            _connectionStatus = "FALHA NA CONEXÃO";
            _serverSummary = _isGuestMode
                ? "Não foi possível concluir a conexão com o servidor convidado. Verifique sua conexão e tente novamente."
                : ex.Message;
            _connectedServer = null;
        }
        finally
        {
            if (!_tunnel.IsConnected)
            {
                if (_isGuestMode)
                    try { _ = await _guestVpn.DisconnectPeerAsync(); }
                    catch (Exception ex) { Debug.WriteLine($"Falha ao remover peer convidado após tentativa: {ex.Message}"); }
                foreach (string profilePath in generatedProfilePaths)
                {
                    try { File.Delete(profilePath); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
            if (ReferenceEquals(_connectionAttemptCancellation, connectionAttempt)) _connectionAttemptCancellation = null;
            if (!autoReconnect) _busy = false;
            if (!_shutdownInProgress) await PushWebStateAsync();
        }
    }

    private async Task HandleConnectionLostAsync(string message)
    {
        _connectionTimer.Stop();
        if (_busy) return;
        bool unexpectedDrop = message.Contains("perdeu acesso", StringComparison.OrdinalIgnoreCase) ||
                              message.Contains("encerrou inesperadamente", StringComparison.OrdinalIgnoreCase) ||
                              message.Contains("parou em três verificações", StringComparison.OrdinalIgnoreCase) ||
                              message.Contains("recuperação automática falhou", StringComparison.OrdinalIgnoreCase);
        if (unexpectedDrop && _settings.AutoReconnect && !_shutdownInProgress && !_busy &&
            !_autoReconnectInProgress && _connectedServer is { } server && !string.IsNullOrWhiteSpace(_username))
        {
            await AutoReconnectAsync(server, message);
            return;
        }

        _connectedServer = null;
        _connectionStatus = "FALHA NA CONEXÃO";
        _serverSummary = message;
        await PushWebStateAsync();
    }

    private async Task AutoReconnectAsync(ProtonServer server, string reason)
    {
        if (_autoReconnectInProgress) return;
        _autoReconnectInProgress = true;
        _autoReconnectCancellation = new CancellationTokenSource();
        CancellationToken cancellationToken = _autoReconnectCancellation.Token;
        _busy = true;
        int[] retryDelaysSeconds = { 5, 10, 20, 30 };
        bool reconnected = false;

        try
        {
            for (int attempt = 1; attempt <= 5; attempt++)
            {
                if (!_settings.AutoReconnect || _shutdownInProgress || cancellationToken.IsCancellationRequested) break;
                if (attempt > 1)
                    await Task.Delay(TimeSpan.FromSeconds(retryDelaysSeconds[attempt - 2]), cancellationToken);
                if (!_settings.AutoReconnect || _shutdownInProgress || cancellationToken.IsCancellationRequested) break;

                _selectedServer = server.Name;
                _connectedServer = server;
                _connectionStatus = $"RECONEXÃO AUTOMÁTICA ({attempt}/5)…";
                _serverSummary = attempt == 1 ? reason : $"Tentando reconectar ao servidor {server.Name} ({attempt}/5)…";
                await PushWebStateAsync();

                await ToggleConnectionAsync(autoReconnect: true, reconnectAttempt: attempt);
                if (_tunnel.IsConnected)
                {
                    reconnected = true;
                    break;
                }
            }

            if (!reconnected)
            {
                _connectionTimer.Stop();
                _connectedServer = null;
                _connectionStatus = "FALHA NA CONEXÃO";
                _serverSummary = _settings.AutoReconnect
                    ? "Não foi possível reconectar ao mesmo servidor após cinco tentativas. Você pode tentar conectar manualmente."
                    : "A reconexão automática foi desativada antes de restabelecer a VPN.";
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (!_tunnel.IsConnected)
            {
                _connectedServer = null;
                _connectionStatus = "FALHA NA CONEXÃO";
                _serverSummary = "A reconexão automática foi cancelada.";
            }
        }
        finally
        {
            _busy = false;
            _autoReconnectInProgress = false;
            _autoReconnectCancellation?.Dispose();
            _autoReconnectCancellation = null;
            await PushWebStateAsync();
        }
    }

    private async Task LogoutAsync()
    {
        _busy = true; await PushWebStateAsync();
        try
        {
            if (_tunnel.IsConnected) await _tunnel.DisconnectAsync(ActiveProfilePath);
            string? releaseMessage = await ReleaseActivePeerAsync();
            if (_isGuestMode) _guestVpn.CancelCityLookups();
            if (!_isGuestMode) _proton.ClearSession();
            if (_isGuestMode)
            {
                _settings.StartAsGuest = false;
                PersistSettingsSafely();
            }
            _username = ""; _loginHint = ""; _servers.Clear(); _selectedServer = ""; _connectedServer = null;
            _connectionStatus = "VPN DESCONECTADA"; _connectionTimer.Stop();
            _waitingForTwoFactor = false; _loginError = ""; _serverSummary = releaseMessage ?? "";
            _isGuestMode = false;
        }
        catch (Exception ex)
        {
            _loginError = _isGuestMode
                ? "Não foi possível encerrar a sessão convidado. Tente novamente."
                : _tunnel.IsConnected
                    ? $"Não foi possível desconectar a VPN; a sessão continua ativa: {ex.Message}"
                    : $"Não foi possível limpar os dados da sessão: {ex.Message}";
        }
        finally
        {
            _busy = false; await PushWebStateAsync();
        }
    }

    private Task<string?> ReleaseActivePeerAsync() => _isGuestMode
        ? _guestVpn.DisconnectPeerAsync()
        : Task.FromResult<string?>(null);

    private void AddSplitApp()
    {
        var picker = new OpenFileDialog { Title = "Selecione o programa que usará a VPN", Filter = "Programas (*.exe)|*.exe|Todos os arquivos (*.*)|*.*", CheckFileExists = true, Multiselect = false };
        if (picker.ShowDialog(this) != true || _tunneledApps.Contains(picker.FileName, StringComparer.OrdinalIgnoreCase)) return;
        _tunneledApps.Add(picker.FileName); SaveSplitApps();
    }

    private void RemoveSplitApp(JsonElement root)
    {
        if (root.TryGetProperty("index", out var idx) && idx.TryGetInt32(out int index) && index >= 0 && index < _tunneledApps.Count)
        { _tunneledApps.RemoveAt(index); SaveSplitApps(); }
    }

    private void LoadSplitApps()
    {
        try
        {
            if (File.Exists(_splitAppsFile))
            {
                var configured = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(_splitAppsFile)) ?? new();
                _tunneledApps.AddRange(configured.Select(ResolveDiscordExecutable).Distinct(StringComparer.OrdinalIgnoreCase));
                if (!_tunneledApps.SequenceEqual(configured, StringComparer.OrdinalIgnoreCase)) SaveSplitApps();
            }
        }
        catch { _tunneledApps.Clear(); }
    }

    private void RefreshDiscordSplitAppPaths()
    {
        bool changed = false;
        for (int i = 0; i < _tunneledApps.Count; i++)
        {
            string resolved = ResolveDiscordExecutable(_tunneledApps[i]);
            if (string.Equals(resolved, _tunneledApps[i], StringComparison.OrdinalIgnoreCase)) continue;
            _tunneledApps[i] = resolved;
            changed = true;
        }
        if (changed) SaveSplitApps();
    }

    private static string ResolveDiscordExecutable(string configuredPath)
    {
        string? fileName = Path.GetFileName(configuredPath);
        string? installFolder = fileName?.ToLowerInvariant() switch
        {
            "discord.exe" => "Discord",
            "discordptb.exe" => "DiscordPTB",
            "discordcanary.exe" => "DiscordCanary",
            _ => null
        };
        if (installFolder is null) return configuredPath;

        string installRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), installFolder);
        if (!Directory.Exists(installRoot)) return configuredPath;
        try
        {
            var latest = Directory.EnumerateDirectories(installRoot, "app-*", SearchOption.TopDirectoryOnly)
                .Select(directory => new { Directory = directory, Executable = Path.Combine(directory, fileName!) })
                .Where(candidate => File.Exists(candidate.Executable))
                .Select(candidate => new
                {
                    candidate.Executable,
                    Version = Version.TryParse(Path.GetFileName(candidate.Directory).Substring("app-".Length), out var version) ? version : null,
                    Modified = Directory.GetLastWriteTimeUtc(candidate.Directory)
                })
                .OrderByDescending(candidate => candidate.Version is not null)
                .ThenByDescending(candidate => candidate.Version)
                .ThenByDescending(candidate => candidate.Modified)
                .FirstOrDefault();
            return latest?.Executable ?? configuredPath;
        }
        catch (IOException) { return configuredPath; }
        catch (UnauthorizedAccessException) { return configuredPath; }
    }

    private void SaveSplitApps()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_splitAppsFile)!);
        File.WriteAllText(_splitAppsFile, JsonSerializer.Serialize(_tunneledApps));
    }

    private string GetAppIcon(string executablePath)
    {
        if (_appIconCache.TryGetValue(executablePath, out string? cached)) return cached;
        string iconData = "";
        try
        {
            var info = new ShellFileInfo();
            if (SHGetFileInfo(executablePath, 0, ref info, (uint)Marshal.SizeOf<ShellFileInfo>(), 0x100 | 0x1) != IntPtr.Zero && info.Icon != IntPtr.Zero)
            {
                try
                {
                    using var icon = System.Drawing.Icon.FromHandle(info.Icon);
                    using var bitmap = icon.ToBitmap();
                    using var stream = new MemoryStream();
                    bitmap.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
                    iconData = "data:image/png;base64," + Convert.ToBase64String(stream.ToArray());
                }
                finally { DestroyIcon(info.Icon); }
            }
        }
        catch { }
        _appIconCache[executablePath] = iconData;
        return iconData;
    }

    private static string GetFlagDataUri(string country)
    {
        string svg = country.ToUpperInvariant() switch
        {
            "US" => "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 60 40'><path fill='#fff' d='M0 0h60v40H0z'/><path fill='#b22234' d='M0 0h60v3H0zm0 6h60v3H0zm0 6h60v3H0zm0 6h60v3H0zm0 6h60v3H0zm0 6h60v3H0zm0 6h60v2H0z'/><path fill='#3c3b6e' d='M0 0h27v21H0z'/><g fill='#fff'><circle cx='4' cy='4' r='1'/><circle cx='10' cy='4' r='1'/><circle cx='16' cy='4' r='1'/><circle cx='22' cy='4' r='1'/><circle cx='7' cy='8' r='1'/><circle cx='13' cy='8' r='1'/><circle cx='19' cy='8' r='1'/><circle cx='4' cy='12' r='1'/><circle cx='10' cy='12' r='1'/><circle cx='16' cy='12' r='1'/><circle cx='22' cy='12' r='1'/><circle cx='7' cy='16' r='1'/><circle cx='13' cy='16' r='1'/><circle cx='19' cy='16' r='1'/></g></svg>",
            "CA" => "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 60 40'><path fill='#d80621' d='M0 0h60v40H0z'/><path fill='#fff' d='M14 0h32v40H14z'/><path fill='#d80621' d='m30 7 3 6 4-2-2 6 4 3-6 1 1 10-4-3-4 3 1-10-6-1 4-3-2-6 4 2z'/></svg>",
            "NL" => "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 60 40'><path fill='#ae1c28' d='M0 0h60v13.34H0z'/><path fill='#fff' d='M0 13.33h60v13.34H0z'/><path fill='#21468b' d='M0 26.66h60V40H0z'/></svg>",
            "DE" => "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 60 40'><path d='M0 0h60v13.34H0z'/><path fill='#d00' d='M0 13.33h60v13.34H0z'/><path fill='#ffce00' d='M0 26.66h60V40H0z'/></svg>",
            "FR" => "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 60 40'><path fill='#0055a4' d='M0 0h20v40H0z'/><path fill='#fff' d='M20 0h20v40H20z'/><path fill='#ef4135' d='M40 0h20v40H40z'/></svg>",
            "GB" => "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 60 40'><path fill='#012169' d='M0 0h60v40H0z'/><path stroke='#fff' stroke-width='9' d='m0 0 60 40M60 0 0 40'/><path stroke='#c8102e' stroke-width='4' d='m0 0 60 40M60 0 0 40'/><path stroke='#fff' stroke-width='14' d='M30 0v40M0 20h60'/><path stroke='#c8102e' stroke-width='7' d='M30 0v40M0 20h60'/></svg>",
            "JP" => "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 60 40'><path fill='#fff' d='M0 0h60v40H0z'/><circle cx='30' cy='20' r='10' fill='#bc002d'/></svg>",
            "CH" => "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 40 40'><path fill='#d52b1e' d='M0 0h40v40H0z'/><path fill='#fff' d='M17 7h6v10h10v6H23v10h-6V23H7v-6h10z'/></svg>",
            "BR" => "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 60 40'><path fill='#009739' d='M0 0h60v40H0z'/><path fill='#ffdf00' d='m30 4 24 16-24 16L6 20z'/><circle cx='30' cy='20' r='9' fill='#002776'/></svg>",
            "ES" => "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 60 40'><path fill='#aa151b' d='M0 0h60v40H0z'/><path fill='#f1bf00' d='M0 10h60v20H0z'/></svg>",
            "IT" => "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 60 40'><path fill='#009246' d='M0 0h20v40H0z'/><path fill='#fff' d='M20 0h20v40H20z'/><path fill='#ce2b37' d='M40 0h20v40H40z'/></svg>",
            "SE" => "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 60 40'><path fill='#006aa7' d='M0 0h60v40H0z'/><path fill='#fecc00' d='M18 0h6v40h-6zM0 17h60v6H0z'/></svg>",
            "NO" => "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 60 40'><path fill='#ba0c2f' d='M0 0h60v40H0z'/><path fill='#fff' d='M16 0h12v40H16zM0 14h60v12H0z'/><path fill='#00205b' d='M19 0h6v40h-6zM0 17h60v6H0z'/></svg>",
            "FI" => "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 60 40'><path fill='#fff' d='M0 0h60v40H0z'/><path fill='#003580' d='M17 0h8v40h-8zM0 16h60v8H0z'/></svg>",
            "DK" => "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 60 40'><path fill='#c8102e' d='M0 0h60v40H0z'/><path fill='#fff' d='M17 0h6v40h-6zM0 17h60v6H0z'/></svg>",
            "PL" => "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 60 40'><path fill='#fff' d='M0 0h60v20H0z'/><path fill='#dc143c' d='M0 20h60v20H0z'/></svg>",
            "RO" => "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 60 40'><path fill='#002b7f' d='M0 0h20v40H0z'/><path fill='#fcd116' d='M20 0h20v40H20z'/><path fill='#ce1126' d='M40 0h20v40H40z'/></svg>",
            "SG" => "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 60 40'><path fill='#ed2939' d='M0 0h60v20H0z'/><path fill='#fff' d='M0 20h60v20H0z'/><path fill='#fff' d='M19 7a8 8 0 1 0 0 14 7 7 0 1 1 0-14'/><g fill='#fff'><circle cx='24' cy='7' r='1.3'/><circle cx='29' cy='11' r='1.3'/><circle cx='27' cy='17' r='1.3'/><circle cx='21' cy='17' r='1.3'/><circle cx='19' cy='11' r='1.3'/></g></svg>",
            "MX" => "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 60 40'><path fill='#006847' d='M0 0h20v40H0z'/><path fill='#fff' d='M20 0h20v40H20z'/><path fill='#ce1126' d='M40 0h20v40H40z'/><circle cx='30' cy='20' r='5.5' fill='#a87935'/><path d='M27 23c1-3 1-7 3-9l2 3 2-1-1 4 2 2-3 1-1 3-2-2z' fill='#79552d'/><path d='M24.5 23c1 4 3 6 5.5 6m5.5-6c-1 4-3 6-5.5 6' fill='none' stroke='#287447' stroke-width='1.4'/></svg>",
            "AU" => "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 60 40'><path fill='#012169' d='M0 0h60v40H0z'/><path stroke='#fff' stroke-width='7' d='m0 0 30 20M30 0 0 20'/><path stroke='#c8102e' stroke-width='3' d='m0 0 30 20M30 0 0 20'/><path stroke='#fff' stroke-width='9' d='M15 0v20M0 10h30'/><path stroke='#c8102e' stroke-width='4' d='M15 0v20M0 10h30'/><circle cx='44' cy='12' r='2' fill='#fff'/><circle cx='50' cy='24' r='2' fill='#fff'/><circle cx='39' cy='30' r='2' fill='#fff'/></svg>",
            _ => ""
        };
        if (string.IsNullOrEmpty(svg) && country.Length == 2 && country.All(char.IsAsciiLetter))
            return $"https://flagcdn.com/w80/{country.ToLowerInvariant()}.png";
        if (string.IsNullOrEmpty(svg))
            svg = $"<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 60 40'><rect width='60' height='40' rx='4' fill='#26384b'/><path fill='#00d395' d='M0 0h60v7H0z'/><text x='30' y='27' text-anchor='middle' font-family='Arial' font-size='18' font-weight='700' fill='white'>{(country.Length == 2 ? country.ToUpperInvariant() : "??")}</text></svg>";
        return "data:image/svg+xml;base64," + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(svg));
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellFileInfo
    {
        public IntPtr Icon;
        public int IconIndex;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string path, uint attributes, ref ShellFileInfo info, uint fileInfoSize, uint flags);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr handle, int command);

    private async Task UpdateSettingAsync(JsonElement root)
    {
        string name = ReadString(root, "name");
        bool value = ReadBool(root, "value");
        switch (name)
        {
            case "startWithWindows": _settings.StartWithWindows = value; break;
            case "startMinimized": _settings.StartMinimized = value; break;
            case "closeToTray": _settings.CloseToTray = value; break;
            case "checkUpdatesOnStartup": _settings.CheckUpdatesOnStartup = value; break;
            case "autoReconnect": _settings.AutoReconnect = value; if (!value) _autoReconnectCancellation?.Cancel(); break;
            case "autoConnect":
                _settings.AutoConnect = value;
                if (value) RememberSelectedServer();
                break;
            default: return;
        }

        _settingsSaveError = "";
        try
        {
            PersistSettings();
            _settingsSaveRevision++;
        }
        catch (Exception ex)
        {
            _settingsSaveError = ex.Message;
            Debug.WriteLine($"Falha ao salvar configuração '{name}': {ex}");
        }
        await PushWebStateAsync();
    }

    private void PersistSettings()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_settingsFile)!);
        File.WriteAllText(_settingsFile, JsonSerializer.Serialize(_settings, new JsonSerializerOptions { WriteIndented = true }));
        SetStartWithWindows(_settings.StartWithWindows);
        if (_settings.CloseToTray) InitializeTrayIcon(); else { _trayIcon?.Dispose(); _trayIcon = null; }
    }

    private void PersistSettingsSafely()
    {
        try { PersistSettings(); }
        catch (Exception ex) { Debug.WriteLine($"Falha ao salvar o modo de inicialização: {ex}"); }
    }

    private async Task<bool> CheckForUpdatesAsync(bool silent, bool showStartupPrompt = false)
    {
        bool checkSucceeded = false;
        if (showStartupPrompt) _showStartupUpdatePrompt = false;
        _updateStatus = "Verificando atualizações no GitHub…";
        if (!silent) await PushWebStateAsync();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApi);
            request.Headers.UserAgent.ParseAdd("GVPN-Updater/1.1");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
            using var response = await UpdateHttpClient.SendAsync(request);
            if (!response.IsSuccessStatusCode)
            {
                _updateAvailable = false;
                _updateStatus = $"GitHub respondeu HTTP {(int)response.StatusCode} ({response.ReasonPhrase}). Tente novamente mais tarde.";
                Debug.WriteLine($"Falha ao verificar atualizações: HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).");
                await PushWebStateAsync();
                return false;
            }
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            string tag = json.RootElement.TryGetProperty("tag_name", out var tagValue) ? tagValue.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(tag)) throw new InvalidDataException("A resposta da API não contém a tag da release.");
            _latestReleaseUrl = json.RootElement.TryGetProperty("html_url", out var urlValue) ? urlValue.GetString() ?? "https://github.com/JuniorSantana93/GVPN/releases/latest" : "https://github.com/JuniorSantana93/GVPN/releases/latest";
            _latestAssetDownloadUrl = "";
            _latestAssetSha256 = "";
            _latestAssetSize = 0;
            if (json.RootElement.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    if (!asset.TryGetProperty("name", out var assetName) || !string.Equals(assetName.GetString(), "GVPN.exe", StringComparison.OrdinalIgnoreCase)) continue;
                    _latestAssetDownloadUrl = asset.TryGetProperty("browser_download_url", out var downloadUrl) ? downloadUrl.GetString() ?? "" : "";
                    string digest = asset.TryGetProperty("digest", out var digestValue) ? digestValue.GetString() ?? "" : "";
                    _latestAssetSha256 = digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? digest[7..] : "";
                    _latestAssetSize = asset.TryGetProperty("size", out var sizeValue) && sizeValue.TryGetInt64(out long size) ? size : 0;
                    break;
                }
            }
            _latestVersion = tag.TrimStart('v', 'V');
            Version? current = Assembly.GetExecutingAssembly().GetName().Version;
            bool hasCurrent = Version.TryParse(current?.ToString(3), out var currentVersion);
            bool hasLatest = Version.TryParse(_latestVersion, out var latestVersion);
            if (!hasCurrent || !hasLatest) throw new InvalidDataException($"Não foi possível interpretar as versões (instalada: {current}; GitHub: {tag}).");
            _updateAvailable = hasCurrent && hasLatest && latestVersion! > currentVersion!;
            if (showStartupPrompt) _showStartupUpdatePrompt = _updateAvailable;
            _updateStatus = _updateAvailable
                ? string.IsNullOrWhiteSpace(_latestAssetDownloadUrl) || string.IsNullOrWhiteSpace(_latestAssetSha256)
                    ? $"A versão {_latestVersion} está disponível, mas o executável ou seu SHA-256 não foi publicado corretamente."
                    : $"Nova versão {_latestVersion} disponível (instalada: {currentVersion})."
                : $"Você está usando a versão mais recente ({current?.ToString(3) ?? "desconhecida"}).";
            checkSucceeded = true;
        }
        catch (Exception ex)
        {
            _updateAvailable = false;
            _updateStatus = ex switch
            {
                TaskCanceledException => "A consulta ao GitHub expirou após 20 segundos. Confira sua conexão e tente novamente.",
                HttpRequestException { StatusCode: not null } httpError => $"Falha de comunicação com o GitHub (HTTP {(int)httpError.StatusCode}: {httpError.Message}).",
                HttpRequestException => $"Não foi possível alcançar a API do GitHub: {ex.Message}",
                JsonException => "O GitHub respondeu, mas os dados da release estavam inválidos.",
                _ => $"Não foi possível verificar atualizações: {ex.Message}"
            };
            Debug.WriteLine($"Falha ao verificar atualizações: {ex.Message}");
        }
        await PushWebStateAsync();
        return checkSucceeded;
    }

    private async Task DownloadAndInstallUpdateAsync()
    {
        if (_updateApplying) return;
        if (!_updateAvailable || string.IsNullOrWhiteSpace(_latestAssetDownloadUrl) || string.IsNullOrWhiteSpace(_latestAssetSha256))
        {
            _updateStatus = "Faça uma nova verificação e confirme que a release contém GVPN.exe e o SHA-256.";
            await PushWebStateAsync();
            return;
        }
        if (_tunnel.IsConnected)
        {
            _updateStatus = "Desconecte a VPN antes de atualizar o aplicativo.";
            await PushWebStateAsync();
            return;
        }
        if (!Uri.TryCreate(_latestAssetDownloadUrl, UriKind.Absolute, out var downloadUri) || downloadUri.Scheme != Uri.UriSchemeHttps || downloadUri.Host != "github.com")
        {
            _updateStatus = "O endereço do executável da release não é válido.";
            await PushWebStateAsync();
            return;
        }

        _updateApplying = true;
        _showStartupUpdatePrompt = false;
        _updateStatus = $"Baixando a versão {_latestVersion}… O GVPN será reiniciado para substituir o executável.";
        await PushWebStateAsync();
        string? stagedPath = null;
        try
        {
            string targetPath = Environment.ProcessPath ?? throw new InvalidOperationException("Não foi possível localizar o executável em execução.");
            string updateDirectory = Path.Combine(Path.GetTempPath(), $"GVPN-update-{Guid.NewGuid():N}");
            Directory.CreateDirectory(updateDirectory);
            stagedPath = Path.Combine(updateDirectory, "GVPN.exe.download");

            using var response = await UpdateHttpClient.GetAsync(downloadUri, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();
            await using (var output = new FileStream(stagedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true))
            await using (var input = await response.Content.ReadAsStreamAsync())
                await input.CopyToAsync(output);

            var fileInfo = new FileInfo(stagedPath);
            if (_latestAssetSize > 0 && fileInfo.Length != _latestAssetSize)
                throw new InvalidDataException($"O tamanho do arquivo baixado ({fileInfo.Length} bytes) não corresponde ao publicado ({_latestAssetSize} bytes).");
            await using (var verifyStream = File.OpenRead(stagedPath))
            {
                byte[] hash = await System.Security.Cryptography.SHA256.HashDataAsync(verifyStream);
                string actualDigest = Convert.ToHexString(hash);
                if (!actualDigest.Equals(_latestAssetSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("A verificação SHA-256 do executável falhou. A versão baixada foi descartada.");
            }

            string backupPath = targetPath + ".previous";
            string scriptPath = Path.Combine(updateDirectory, "apply-update.ps1");
            await File.WriteAllTextAsync(scriptPath, UpdateScript);
            var helper = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            helper.ArgumentList.Add("-NoProfile");
            helper.ArgumentList.Add("-NonInteractive");
            helper.ArgumentList.Add("-ExecutionPolicy");
            helper.ArgumentList.Add("Bypass");
            helper.ArgumentList.Add("-File");
            helper.ArgumentList.Add(scriptPath);
            helper.ArgumentList.Add(Environment.ProcessId.ToString());
            helper.ArgumentList.Add(stagedPath);
            helper.ArgumentList.Add(targetPath);
            helper.ArgumentList.Add(backupPath);
            using var updaterProcess = Process.Start(helper) ?? throw new InvalidOperationException("Não foi possível iniciar o atualizador.");
            _allowExit = true;
            Close();
        }
        catch (Exception ex)
        {
            _updateApplying = false;
            _updateStatus = $"Falha ao preparar a atualização: {ex.Message}";
            Debug.WriteLine($"Falha ao preparar atualização: {ex}");
            if (stagedPath is not null)
            {
                try { File.Delete(stagedPath); Directory.Delete(Path.GetDirectoryName(stagedPath)!, recursive: true); }
                catch { }
            }
            await PushWebStateAsync();
        }
    }

    private void OpenLatestRelease()
    {
        if (!Uri.TryCreate(_latestReleaseUrl, UriKind.Absolute, out var uri) || uri.Host != "github.com") return;
        try { Process.Start(new ProcessStartInfo(uri.ToString()) { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show($"Não foi possível abrir a página da atualização: {ex.Message}", "GVPN", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void LoadAppSettings()
    {
        try { if (File.Exists(_settingsFile)) _settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_settingsFile)) ?? new(); }
        catch { _settings = new(); }
        _sort = _settings.ServerSort is "Ordem alfabética" or "Ping (menor primeiro)"
            ? _settings.ServerSort
            : "Ordem alfabética";
        _region = _settings.ServerRegion ?? "";
        if (_settings.StartWithWindows) SetStartWithWindows(true);
    }

    private void PersistViewPreferences()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_settingsFile)!);
            File.WriteAllText(_settingsFile, JsonSerializer.Serialize(_settings, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) { Debug.WriteLine($"Falha ao salvar as preferências da lista de servidores: {ex}"); }
    }

    private string? GetPreferredServerName()
    {
        string preferred = _isGuestMode ? _settings.LastGuestServer : _settings.LastProtonServer;
        return _servers.FirstOrDefault(server => string.Equals(server.Name, preferred, StringComparison.Ordinal))?.Name;
    }

    private void RememberSelectedServer()
    {
        if (string.IsNullOrWhiteSpace(_selectedServer)) return;
        if (_isGuestMode) _settings.LastGuestServer = _selectedServer;
        else _settings.LastProtonServer = _selectedServer;
    }

    private async Task TryAutoConnectLastServerAsync()
    {
        if (!_settings.AutoConnect || _tunnel.IsConnected || string.IsNullOrWhiteSpace(_username)) return;
        string? preferred = GetPreferredServerName();
        if (preferred is null) return;
        _selectedServer = preferred;
        await ToggleConnectionAsync();
    }

    private void SetStartWithWindows(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            if (key == null) return;
            const string valueName = "GVPN";
            if (enabled)
            {
                string minimized = _settings.StartMinimized ? " --minimized" : "";
                key.SetValue(valueName, $"\"{Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName}\"{minimized}");
            }
            else key.DeleteValue(valueName, throwOnMissingValue: false);
        }
        catch (Exception ex) { MessageBox.Show($"Não foi possível atualizar a inicialização do Windows: {ex.Message}", "GVPN", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void ApplyStartMinimized()
    {
        if (!_settings.StartMinimized && !Environment.GetCommandLineArgs().Contains("--minimized", StringComparer.OrdinalIgnoreCase)) return;
        WindowState = WindowState.Minimized;
    }

    private void InitializeTrayIcon()
    {
        if (_trayIcon != null) return;
        var appIcon = !string.IsNullOrWhiteSpace(Environment.ProcessPath)
            ? System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath)
            : null;
        _trayIcon = new System.Windows.Forms.NotifyIcon { Icon = appIcon ?? System.Drawing.SystemIcons.Application, Text = "GVPN", Visible = true };
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("Abrir GVPN", null, (_, _) => Dispatcher.Invoke(ShowFromTray));
        menu.Items.Add("Sair", null, (_, _) => Dispatcher.Invoke(ExitFromTray));
        _trayIcon.ContextMenuStrip = menu;
        _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(ShowFromTray);
    }

    public void BringToForeground()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();

        IntPtr handle = new WindowInteropHelper(this).Handle;
        if (handle != IntPtr.Zero)
        {
            _ = ShowWindow(handle, 9);
            _ = SetForegroundWindow(handle);
        }
    }

    private void HideToTray() { if (_trayIcon == null) InitializeTrayIcon(); Hide(); }
    private void ShowFromTray() { Show(); WindowState = WindowState.Normal; Activate(); }
    private void ExitFromTray() { _allowExit = true; _trayIcon?.Dispose(); _trayIcon = null; Close(); }
    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_settings.CloseToTray && !_allowExit)
        {
            e.Cancel = true;
            HideToTray();
            return;
        }

        if (_shutdownComplete)
        {
            _trayIcon?.Dispose();
            _trayIcon = null;
            return;
        }

        e.Cancel = true;
        if (_shutdownInProgress) return;

        _shutdownInProgress = true;
        _webRecoveryCancellation.Cancel();
        _autoReconnectCancellation?.Cancel();
        _connectionAttemptCancellation?.Cancel();
        Hide();
        ShowInTaskbar = false;
        _ = CompleteShutdownAsync();
    }

    private async Task CompleteShutdownAsync()
    {
        try
        {
            await Task.Run(() => _tunnel.DisconnectAsync(ActiveProfilePath));
            string? releaseMessage = await ReleaseActivePeerAsync();
            if (!string.IsNullOrWhiteSpace(releaseMessage))
                Debug.WriteLine(releaseMessage);
            _proton.ClearProfiles();
            _guestVpn.Dispose();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Falha ao encerrar o túnel durante a saída: {ex}");
            await Dispatcher.InvokeAsync(() =>
            {
                _shutdownInProgress = false;
                _allowExit = false;
                Show();
                ShowInTaskbar = true;
                Activate();
                MessageBox.Show(this,
                    $"O GVPN permaneceu aberto porque não foi possível confirmar o encerramento do túnel. {ex.Message}",
                    "Falha ao desconectar", MessageBoxButton.OK, MessageBoxImage.Warning);
            });
            return;
        }

        await Dispatcher.InvokeAsync(() =>
        {
            _shutdownComplete = true;
            _allowExit = true;
            _trayIcon?.Dispose();
            _trayIcon = null;
            Close();
        });
    }

    private void ShowAccount() => MessageBox.Show($"{(_isGuestMode ? "Modo convidado" : "Conta Proton")}: {_username}\n{(_isFree ? "Plano Free" : "Plano Premium")}\n{_serverSummary}", "Minha Conta", MessageBoxButton.OK, MessageBoxImage.Information);
    private void OpenSupport() { try { Process.Start(new ProcessStartInfo("https://protonvpn.com/support/") { UseShellExecute = true }); } catch (Exception ex) { MessageBox.Show(ex.Message, "GVPN", MessageBoxButton.OK, MessageBoxImage.Error); } }
    private void OpenProtonSignup()
    {
        try { Process.Start(new ProcessStartInfo("https://account.protonvpn.com/signup?ref=windows") { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show($"Não foi possível abrir a página de criação da conta Proton: {ex.Message}", "GVPN", MessageBoxButton.OK, MessageBoxImage.Error); }
    }
    private async Task<ProtonResult> LoginWithHumanVerificationAsync(string username, string password, string? twoFactorCode = null)
    {
        try
        {
            return await _proton.LoginAsync(username, password, twoFactorCode, SolveCaptcha);
        }
        catch (HumanVerificationCancelledException)
        {
            return new(false, "CAPTCHA_CANCELLED",
                "A verificação de segurança não foi concluída. Tente entrar novamente.");
        }
        catch (HumanVerificationUnavailableException ex)
        {
            return new(false, "CAPTCHA_ERROR", ex.Message);
        }
    }

    private string? SolveCaptcha(string captchaUrl)
    {
        try { return CaptchaWindow.Prompt(this, captchaUrl); }
        catch (Exception ex)
        {
            Debug.WriteLine($"Falha ao abrir a verificação de segurança da Proton: {ex}");
            throw new HumanVerificationUnavailableException(
                $"Não foi possível abrir a verificação de segurança da Proton: {ex.Message}", ex);
        }
    }

    private static string FriendlyLoginError(string value)
    {
        if (value.Contains("temporary Proton session operation failure", StringComparison.OrdinalIgnoreCase))
            return "A Proton não respondeu neste momento. Isso não significa que sua senha esteja errada. Verifique a conexão e tente novamente em instantes.";

        if (value.StartsWith("CAPTCHA_REQUIRED", StringComparison.OrdinalIgnoreCase))
            return "A Proton solicitou uma verificação de segurança. Tente entrar novamente.";

        if (value.StartsWith("CAPTCHA_CANCELLED", StringComparison.OrdinalIgnoreCase))
            return "A verificação de segurança da Proton não foi concluída. Tente entrar novamente.";

        if (value.StartsWith("CAPTCHA_ERROR", StringComparison.OrdinalIgnoreCase))
            return "Não foi possível abrir a verificação de segurança da Proton. Tente novamente.";

        if (value.StartsWith("HUMAN_VERIFICATION_UNSUPPORTED", StringComparison.OrdinalIgnoreCase))
            return "A Proton solicitou um método de verificação de segurança que o GVPN ainda não oferece.";

        return value;
    }

    private async Task<string> FriendlyLoginErrorAsync(string value)
    {
        bool isVersionError = value.Contains("5003", StringComparison.OrdinalIgnoreCase) ||
            value.Contains("APP_VERSION_BAD", StringComparison.OrdinalIgnoreCase);
        if (!isVersionError) return FriendlyLoginError(value);

        bool verifiedLatest = await CheckForUpdatesAsync(silent: true);
        string installedVersion = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "desconhecida";
        if (!verifiedLatest)
            return "A Proton recusou a versão do componente de autenticação (erro 5003). Não foi possível confirmar se há uma atualização do GVPN; tente verificar em Configurações > Atualizações quando a conexão voltar.";

        if (_updateAvailable)
            return $"A Proton recusou a versão do componente de autenticação (erro 5003). O GVPN instalado (v{installedVersion}) está desatualizado; atualize para a versão {_latestVersion} em Configurações > Atualizações.";

        return $"A Proton recusou a versão do componente de autenticação (erro 5003), mas o GVPN v{installedVersion} já está atualizado. Não há atualização do app disponível; este erro depende de uma atualização do componente de autenticação.";
    }

    private static bool IsExpiredProtonSession(string message) =>
        message.Contains("expirad", StringComparison.OrdinalIgnoreCase) &&
        (message.Contains("encontrad", StringComparison.OrdinalIgnoreCase) ||
         message.Contains("not found", StringComparison.OrdinalIgnoreCase));

    private static string ReadString(JsonElement root, string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
    private static bool ReadBool(JsonElement root, string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private async Task PushWebStateAsync()
    {
        if (AppWebView?.CoreWebView2 == null) return;
        AppWebView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "state", state = BuildWebState() }));
        await Task.CompletedTask;
    }

    private Task ShowToastAsync(string message)
    {
        if (AppWebView?.CoreWebView2 is { } webView)
            webView.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "toast", message }));
        return Task.CompletedTask;
    }

    private object BuildWebState()
    {
        var saved = _savedCredentials.Load();
        var servers = _servers.Select(s =>
        {
            string countryName = CountryNamesPtBr.Get(s.Country);
            string displayName = CountryNamesPtBr.GetServerName(s.Name, s.Country);
            string flag = GetFlagDataUri(s.Country);
            string city = string.Equals(s.City, countryName, StringComparison.OrdinalIgnoreCase) ? "" : s.City;
            return new { name = s.Name, displayName, country = s.Country, countryName, city, tier = s.Tier, load = s.LoadKnown ? s.Load : (int?)null, pingMs = s.PingMs, pingDisplay = s.PingDisplay, flag };
        }).ToArray();
        var active = _connectedServer is null ? new { name = "", displayName = "", city = "", pingDisplay = "—" } : new { name = _connectedServer.Name, displayName = CountryNamesPtBr.GetServerName(_connectedServer.Name, _connectedServer.Country), city = _connectedServer.City, pingDisplay = _connectedServer.PingDisplay };
        var state = new
        {
            authenticated = !string.IsNullOrWhiteSpace(_username), username = _username, isGuestMode = _isGuestMode,
            loginHint = _loginHint, savedUsername = saved?.Username ?? "",
            saveLogin = _saveLogin || saved.HasValue, savedPassword = saved?.Password ?? "",
            error = _loginError, busy = _busy, refreshingServers = _refreshingServers, twoFactor = _waitingForTwoFactor,
            plan = _isFree ? "Plano Free" : "Plano Premium", connected = _tunnel.IsConnected,
            status = _connectionStatus, duration = ConnectionDuration, activeServer = active,
            servers, selected = _selectedServer, sort = _sort, region = _region,
            apps = _tunneledApps.Select(path => new { path, name = Path.GetFileName(path), icon = GetAppIcon(path) }).ToArray(),
            settings = new { startWithWindows = _settings.StartWithWindows, startMinimized = _settings.StartMinimized, closeToTray = _settings.CloseToTray, checkUpdatesOnStartup = _settings.CheckUpdatesOnStartup, autoReconnect = _settings.AutoReconnect, autoConnect = _settings.AutoConnect },
            settingsSaveRevision = _settingsSaveRevision, settingsSaveError = _settingsSaveError,
            currentVersion = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "—",
            checkUpdatesOnStartup = _settings.CheckUpdatesOnStartup, updateAvailable = _updateAvailable,
            showStartupUpdatePrompt = _showStartupUpdatePrompt,
            updateCanInstall = _updateAvailable && !string.IsNullOrWhiteSpace(_latestAssetDownloadUrl) && !string.IsNullOrWhiteSpace(_latestAssetSha256),
            updateApplying = _updateApplying,
            updateStatus = _updateStatus, latestVersion = _latestVersion,
            statusText = _serverSummary
        };
        return state;
    }

    private string CreateInitialHtml()
    {
        string html = _embeddedHtml ?? throw new InvalidOperationException("A interface do GVPN não foi carregada.");
        string initialState = JsonSerializer.Serialize(BuildWebState());
        string bootstrap = $"<script>window.gvpn?.render({initialState});</script>";
        int closingBody = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
        return closingBody < 0 ? html + bootstrap : html.Insert(closingBody, bootstrap);
    }

    private sealed class AppSettings
    {
        public bool StartWithWindows { get; set; }
        public bool StartMinimized { get; set; }
        public bool CloseToTray { get; set; }
        public bool CheckUpdatesOnStartup { get; set; } = true;
        public bool AutoReconnect { get; set; }
        public bool AutoConnect { get; set; }
        public bool StartAsGuest { get; set; }
        public string LastProtonServer { get; set; } = "";
        public string LastGuestServer { get; set; } = "";
        public string ServerSort { get; set; } = "Ordem alfabética";
        public string ServerRegion { get; set; } = "";
    }
}
