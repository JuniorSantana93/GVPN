using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;

namespace GVPN.Services;

internal static class WebViewEnvironmentProvider
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static CoreWebView2Environment? _environment;

    public static async Task<CoreWebView2Environment> GetAsync()
    {
        if (_environment is not null) return _environment;

        await Gate.WaitAsync();
        try
        {
            if (_environment is not null) return _environment;

            string appFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GVPN");
            string userDataFolder = Path.Combine(appFolder, "WebView2");
            Directory.CreateDirectory(userDataFolder);

            // Older versions used a separate profile for the Proton captcha.
            // It contains only WebView cache/session data and is no longer used.
            string legacyCaptchaFolder = Path.Combine(appFolder, "WebView2-Captcha");
            if (Directory.Exists(legacyCaptchaFolder))
            {
                try { Directory.Delete(legacyCaptchaFolder, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }

            _environment = await CoreWebView2Environment.CreateAsync(userDataFolder: userDataFolder);
            return _environment;
        }
        finally { Gate.Release(); }
    }
}

