using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;

namespace GVPN;

/// <summary>
/// Hosts Proton's human-verification (captcha) page and returns the token it
/// posts back through the WebView2 message channel. The layout mirrors Proton's
/// own <c>CaptchaContentDialogStyle</c>: a 420 px dark dialog with a 370x536
/// WebView2 and a single circular close button.
/// </summary>
public partial class CaptchaWindow : Window
{
    // Recolors Proton's captcha page with the GVPN palette. The primary
    // button may be painted with a purple gradient, so the script also
    // removes gradients and matches the localized "Próximo" label.
    private const string GvpnThemeScript = """
(function () {
    var BG = '#101923';
    var GREEN = '#00D395';
    var GREEN_HOVER = '#09F0BD';
    var GREEN_GRADIENT = 'linear-gradient(100deg, #00D395, #00EAB3)';
    var GREEN_TEXT = '#061B15';
    var PRIMARY_LABELS = ['próximo', 'proximo', 'next', 'continuar', 'verificar', 'confirmar', 'enviar', 'submit'];

    function injectStyle() {
        var id = 'gvpn-captcha-theme';
        var style = document.getElementById(id);
        if (!style) {
            style = document.createElement('style');
            style.id = id;
            (document.head || document.documentElement).appendChild(style);
        }
        var css = `
            html, body { background-color: ${BG} !important; }
            body { color: #F2F6FB !important; }
            #html_element { background-color: transparent !important; }
            a { color: ${GREEN} !important; }
            :root {
                --primary: ${GREEN} !important;
                --primary-hover: ${GREEN_HOVER} !important;
                --interaction-norm: ${GREEN} !important;
                --interaction-norm-hover: ${GREEN_HOVER} !important;
                --interaction-norm-active: #00B37E !important;
                --color-primary: ${GREEN} !important;
                --color-primary-hover: ${GREEN_HOVER} !important;
                --background-norm: ${BG} !important;
                --background-weak: #111C29 !important;
                --background-strong: #0B1119 !important;
                --text-norm: #F2F6FB !important;
                --text-weak: #9AABC0 !important;
                --border-norm: #243447 !important;
                --border-weak: #1D2B3A !important;
            }
        `;
        if (style.textContent !== css) style.textContent = css;
    }

    function parseColor(value) {
        if (!value) return null;
        var m = value.match(/rgba?\(\s*(\d+)\s*,\s*(\d+)\s*,\s*(\d+)/i);
        if (m) return [+m[1], +m[2], +m[3]];
        m = value.match(/#([0-9a-f]{6})(?:[0-9a-f]{2})?/i);
        if (m) return [parseInt(m[1].slice(0, 2), 16), parseInt(m[1].slice(2, 4), 16), parseInt(m[1].slice(4, 6), 16)];
        m = value.match(/#([0-9a-f]{3})(?:[0-9a-f]{3})?/i);
        if (m) return [parseInt(m[1][0] + m[1][0], 16), parseInt(m[1][1] + m[1][1], 16), parseInt(m[1][2] + m[1][2], 16)];
        return null;
    }

    function isPurple(rgb) {
        if (!rgb) return false;
        var r = rgb[0], g = rgb[1], b = rgb[2];
        return b > 110 && b > g + 30 && r > 40 && r < 180 && g < 140;
    }

    function paint(el) {
        el.style.setProperty('background', GREEN_GRADIENT, 'important');
        el.style.setProperty('background-color', GREEN, 'important');
        el.style.setProperty('background-image', GREEN_GRADIENT, 'important');
        el.style.setProperty('border-color', GREEN, 'important');
        el.style.setProperty('color', GREEN_TEXT, 'important');
    }

    function labelOf(el) {
        var text = (el.textContent || '').replace(/\s+/g, ' ').trim().toLowerCase();
        if (!text && el.value) text = String(el.value).replace(/\s+/g, ' ').trim().toLowerCase();
        return text;
    }

    function isPrimaryLabel(el) {
        var text = labelOf(el);
        if (!text || text.length > 40) return false;
        for (var i = 0; i < PRIMARY_LABELS.length; i++) {
            if (text === PRIMARY_LABELS[i] || text.indexOf(PRIMARY_LABELS[i]) === 0) return true;
        }
        return false;
    }

    function isButtonLike(el) {
        var tag = (el.tagName || '').toLowerCase();
        var role = (el.getAttribute && el.getAttribute('role') || '').toLowerCase();
        if (tag === 'button' || tag === 'a' || role === 'button') return true;
        if (tag === 'input' && /submit|button/i.test(el.type || '')) return true;
        return false;
    }

    function recolor(el) {
        if (!el || el.nodeType !== 1) return;
        if (isButtonLike(el) && isPrimaryLabel(el)) {
            paint(el);
            return;
        }
        var cs;
        try { cs = getComputedStyle(el); } catch (e) { return; }
        if (!cs) return;
        if (isPurple(parseColor(cs.backgroundColor))) {
            paint(el);
            return;
        }
        var image = cs.backgroundImage || '';
        if (image && image !== 'none') {
            var colors = image.match(/(?:rgba?\([^)]*\)|#[0-9a-f]{3,8})/gi) || [];
            for (var i = 0; i < colors.length; i++) {
                if (isPurple(parseColor(colors[i]))) {
                    paint(el);
                    return;
                }
            }
        }
    }

    function walk(root) {
        if (!root || !root.querySelectorAll) return;
        var selector = 'button, [role="button"], input, a, [class*="button"], [class*="primary"], [class*="submit"]';
        var nodes = root.querySelectorAll(selector);
        for (var i = 0; i < nodes.length; i++) recolor(nodes[i]);
        var all = root.querySelectorAll('*');
        for (var j = 0; j < all.length; j++) {
            if (all[j].shadowRoot) walk(all[j].shadowRoot);
        }
    }

    function recolorAll() {
        injectStyle();
        walk(document);

        // Safety net: find the "Próximo" text and paint the button that owns it.
        var all = document.querySelectorAll('*');
        for (var i = 0; i < all.length; i++) {
            var el = all[i];
            if (el.children.length !== 0 || !isPrimaryLabel(el)) continue;
            var target = el;
            for (var depth = 0; depth < 5 && target; depth++) {
                if (isButtonLike(target)) { paint(target); break; }
                target = target.parentElement;
            }
        }
    }

    var scheduled = false;
    function schedule() {
        if (scheduled) return;
        scheduled = true;
        setTimeout(function () { scheduled = false; recolorAll(); }, 80);
    }

    function start() {
        recolorAll();
        if (window.MutationObserver && document.body) {
            new MutationObserver(schedule).observe(document.body, { childList: true, subtree: true });
        }
        // The widget can render after load; reinforce for a few seconds.
        var attempts = 0;
        var timer = setInterval(function () {
            recolorAll();
            if (++attempts >= 20) clearInterval(timer);
        }, 250);
    }

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', start, { once: true });
    } else {
        start();
    }
})();
""";

    // Proton's HumanVerificationOverlayView adds this to the page-reported
    // height to obtain the WebView2 height.
    private const int WebViewAddedHeight = 124;

    // Window height minus the WebView2 height (24 top + 32 close row +
    // 8 + 8 content padding + 24 bottom + 2 border).
    private const int WindowChromeHeight = 98;

    private static readonly SemaphoreSlim EnvironmentGate = new(1, 1);
    private static CoreWebView2Environment? _environment;
    private readonly string _captchaUrl;
    private bool _initialized;
    private bool _closed;

    public string? ResolvedToken { get; private set; }

    public CaptchaWindow(string captchaUrl)
    {
        if (!Uri.TryCreate(captchaUrl, UriKind.Absolute, out Uri? uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !IsTrustedHost(uri.Host))
            throw new ArgumentException("O endereço da verificação de segurança da Proton é inválido.", nameof(captchaUrl));

        _captchaUrl = uri.AbsoluteUri;
        InitializeComponent();

        // Proton uses TextInvertColor (#1C1B24) as the WebView2 background;
        // use the GVPN panel color so the dialog blends with the app.
        CaptchaWebView.DefaultBackgroundColor = System.Drawing.Color.FromArgb(0x10, 0x19, 0x23);
        SourceInitialized += (_, _) => ApplyWindowChrome();
        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    /// <summary>Shows the captcha dialog and returns the verification token, or null when cancelled.</summary>
    public static string? Prompt(Window owner, string captchaUrl)
    {
        var dialog = new CaptchaWindow(captchaUrl) { Owner = owner };
        return dialog.ShowDialog() == true ? dialog.ResolvedToken : null;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        await InitializeAsync();
    }

    private async System.Threading.Tasks.Task InitializeAsync()
    {
        if (_initialized || _closed) return;

        try
        {
            CoreWebView2Environment environment = await GetEnvironmentAsync();
            if (_closed) return;

            await CaptchaWebView.EnsureCoreWebView2Async(environment);
            if (_closed) return;

            CoreWebView2 core = CaptchaWebView.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;

            // Recolor Proton's captcha page with the GVPN palette. This only
            // affects the host page; a cross-origin puzzle iframe keeps its own
            // styles, but the surrounding dialog matches the rest of the app.
            await core.AddScriptToExecuteOnDocumentCreatedAsync(GvpnThemeScript);
            if (_closed) return;

            core.WebMessageReceived += OnWebMessageReceived;
            core.NavigationCompleted += OnNavigationCompleted;
            _initialized = true;
            Navigate();
        }
        catch (Exception ex)
        {
            if (_closed) return;
            ShowError($"Não foi possível iniciar a verificação de segurança: {ex.Message}");
        }
    }

    private static async System.Threading.Tasks.Task<CoreWebView2Environment> GetEnvironmentAsync()
    {
        if (_environment is not null) return _environment;

        await EnvironmentGate.WaitAsync();
        try
        {
            if (_environment is null)
            {
                string userDataFolder = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "GVPN", "WebView2-Captcha");
                Directory.CreateDirectory(userDataFolder);
                _environment = await CoreWebView2Environment.CreateAsync(userDataFolder: userDataFolder);
            }

            return _environment;
        }
        finally { EnvironmentGate.Release(); }
    }

    private void Navigate()
    {
        if (_closed) return;

        ErrorPanel.Visibility = Visibility.Collapsed;
        CaptchaWebView.Visibility = Visibility.Visible;

        try
        {
            CaptchaWebView.Source = new Uri(_captchaUrl);
        }
        catch (Exception ex)
        {
            ShowError($"Não foi possível abrir a verificação de segurança: {ex.Message}");
        }
    }

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (_closed || e.IsSuccess) return;

        ShowError($"Não foi possível carregar a verificação de segurança (código {e.WebErrorStatus}).");
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (_closed || !IsTrustedSource(e.Source)) return;

        try
        {
            using JsonDocument document = JsonDocument.Parse(e.WebMessageAsJson);
            JsonElement root = document.RootElement;

            string type = GetString(root, "Type") ?? "";
            if (string.Equals(type, "pm_height", StringComparison.OrdinalIgnoreCase))
            {
                if (TryGetInt(root, "Height", out int height))
                    AdjustHeight(height);
                return;
            }

            if (!string.Equals(type, "pm_captcha", StringComparison.OrdinalIgnoreCase))
                return;

            string? token = GetString(root, "Token");
            if (string.IsNullOrWhiteSpace(token))
                return;

            ResolvedToken = token.Trim();
            try { DialogResult = true; }
            catch (InvalidOperationException) { Close(); }
        }
        catch (JsonException)
        {
            // The captcha page may post unrelated messages; ignore malformed ones.
        }
    }

    private void AdjustHeight(int contentHeight)
    {
        if (contentHeight <= 0) return;

        // Same math as Proton's HumanVerificationOverlayView.
        int webViewHeight = Math.Clamp(contentHeight + WebViewAddedHeight, 300, 900);
        CaptchaWebView.Height = webViewHeight;
        Height = webViewHeight + WindowChromeHeight;
    }

    private void ShowError(string message)
    {
        if (_closed) return;

        ErrorText.Text = message;
        ErrorPanel.Visibility = Visibility.Visible;
        CaptchaWebView.Visibility = Visibility.Collapsed;
    }

    private async void Retry_Click(object sender, RoutedEventArgs e)
    {
        if (_initialized)
        {
            Navigate();
            return;
        }

        await InitializeAsync();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Close();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;

        // Dispose after the current event handler returns; disposing the WebView2
        // control from inside its own message callback can deadlock the browser.
        Dispatcher.BeginInvoke(new Action(() =>
        {
            try { CaptchaWebView.Dispose(); }
            catch (Exception) { }
        }));
    }

    private static string? GetString(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;

        foreach (JsonProperty property in root.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase) &&
                property.Value.ValueKind == JsonValueKind.String)
                return property.Value.GetString();
        }

        return null;
    }

    private static bool TryGetInt(JsonElement root, string name, out int value)
    {
        if (root.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in root.EnumerateObject())
            {
                if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (property.Value.TryGetInt32(out value))
                    return true;
                if (property.Value.TryGetDouble(out double number))
                {
                    value = (int)Math.Round(number);
                    return true;
                }
            }
        }

        value = 0;
        return false;
    }

    private static bool IsTrustedSource(string? source)
    {
        // WebView2 may omit the source for messages posted from the top-level document.
        if (string.IsNullOrWhiteSpace(source)) return true;
        if (!Uri.TryCreate(source, UriKind.Absolute, out Uri? uri)) return false;
        return uri.Scheme == Uri.UriSchemeHttps && IsTrustedHost(uri.Host);
    }

    private static bool IsTrustedHost(string host) =>
        host.Equals("proton.me", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".proton.me", StringComparison.OrdinalIgnoreCase) ||
        host.Equals("protonvpn.ch", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".protonvpn.ch", StringComparison.OrdinalIgnoreCase) ||
        host.Equals("protonvpn.com", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".protonvpn.com", StringComparison.OrdinalIgnoreCase) ||
        host.Equals("protonmail.com", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".protonmail.com", StringComparison.OrdinalIgnoreCase) ||
        host.Equals("protonmail.ch", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".protonmail.ch", StringComparison.OrdinalIgnoreCase);

    private void ApplyWindowChrome()
    {
        IntPtr handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero) return;

        uint enabled = 1;
        SetDwmAttribute(handle, 20, ref enabled); // DWMWA_USE_IMMERSIVE_DARK_MODE

        // DWMWA_WINDOW_CORNER_PREFERENCE = 33, DWMWCP_ROUND = 2.
        uint round = 2;
        SetDwmAttribute(handle, 33, ref round);

        // Keep the 1 px border drawn by the root Border; the DWM border would
        // add a second, lighter outline around the dialog.
        uint noBorderColor = 0xFFFFFFFE; // DWMWA_COLOR_NONE
        SetDwmAttribute(handle, 34, ref noBorderColor);
    }

    private static void SetDwmAttribute(IntPtr handle, int attribute, ref uint value)
    {
        try { _ = DwmSetWindowAttribute(handle, attribute, ref value, sizeof(uint)); }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref uint value, uint valueSize);
}
