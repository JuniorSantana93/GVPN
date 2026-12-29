using System;
using System.IO;
using System.Text.Json;
using System.Security.Cryptography;
using System.Threading.Tasks;

namespace GVPN.Services
{
    public sealed record ProtonServer(string Name, string Country, string City, string Tier, int Load, double Score, int? PingMs)
    {
        public string EntryIP { get; init; } = "";
        public IReadOnlyList<string> EntryIPs { get; init; } = Array.Empty<string>();
        public bool LoadKnown { get; init; } = true;
        public string Provider { get; init; } = "PROTON";
        public string WireGuardIp { get; init; } = "";
        public int WireGuardPort { get; init; }
        public string UrbanHost { get; init; } = "";
        public int UrbanPort { get; init; }
        public string UrbanSignature { get; init; } = "";
        public string PingDisplay => PingMs is > 0 ? $"{PingMs} ms" : "—";
        public string RegionDisplay
        {
            get
            {
                try { return $"{City}, {new System.Globalization.RegionInfo(Country).DisplayName}"; }
                catch (ArgumentException) { return $"{City}, {Country}"; }
            }
        }
    }

    public sealed record ProtonResult(bool Success, string? Code = null, string? Error = null, string? CaptchaUrl = null)
    {
        public bool CaptchaRequired => string.Equals(Code, "CAPTCHA_REQUIRED", StringComparison.Ordinal);
    }

    /// <summary>Raised when the user closes the human-verification dialog without solving it.</summary>
    public sealed class HumanVerificationCancelledException : Exception
    {
        public HumanVerificationCancelledException()
            : base("A verificação de segurança não foi concluída.") { }
    }

    /// <summary>Raised when the human-verification dialog itself cannot be opened.</summary>
    public sealed class HumanVerificationUnavailableException : Exception
    {
        public HumanVerificationUnavailableException(string message, Exception? inner = null)
            : base(message, inner) { }
    }

    public sealed class ProtonVpnService
    {
        private readonly string _appData;
        private readonly string _sessionFile;
        private readonly string _profileFile;
        private readonly ProtonDirectApi _direct;

        public ProtonVpnService()
        {
            _appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GVPN");
            Directory.CreateDirectory(_appData);
            _sessionFile = Path.Combine(_appData, "proton-session.enc");
            _profileFile = Path.Combine(_appData, "GVPN_Tunnel.conf");
            _direct = new ProtonDirectApi(_sessionFile);
        }

        public string ProfileFile => _profileFile;
        public bool HasSession => File.Exists(_sessionFile);

        public async Task<string?> GetStoredUsernameAsync()
        {
            await Task.CompletedTask;
            return _direct.GetStoredUsername();
        }

        public async Task<ProtonResult> LoginAsync(string username, string password, string? twoFactorCode = null,
            Func<string, string?>? solveHumanVerification = null)
        {
            return await _direct.LoginAsync(username, password, twoFactorCode, solveHumanVerification);
        }

        public async Task<(bool Success, string Message, bool IsFree, List<ProtonServer> Servers)> LoadServersAsync(
            string username, Func<IReadOnlyList<ProtonServer>, Task>? onProgress = null)
        {
            return await _direct.LoadServersAsync(username, onProgress);
        }

        public async Task<(bool Success, string Message, List<string> ProfilePaths)> GenerateProfilesAsync(string username, ProtonServer server)
        {
            return await _direct.GenerateProfilesAsync(username, server.Name, _profileFile, server.EntryIP);
        }

        public void ClearSession()
        {
            try { _direct.DeleteSession(); }
            finally { ClearProfiles(); }
        }

        public void ClearProfiles()
        {
            string directory = Path.GetDirectoryName(_profileFile)!;
            foreach (string path in new[]
            {
                _profileFile,
                _profileFile + ".2.conf",
                _profileFile + ".3.conf",
                _profileFile + ".tmp",
                _profileFile + ".2.conf.tmp",
                _profileFile + ".3.conf.tmp",
                Path.Combine(directory, "GVPN_Tunnel_Split.conf"),
                Path.Combine(directory, "GVPN_Tunnel_Split.conf.tmp")
            })
                if (File.Exists(path)) File.Delete(path);
        }

    }

    public sealed class SavedProtonCredentials
    {
        private readonly string _path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GVPN", "proton-credentials.dpapi");

        public (string Username, string Password)? Load()
        {
            if (!File.Exists(_path)) return null;
            try
            {
                byte[] encrypted = File.ReadAllBytes(_path);
                byte[] plaintext = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
                using var document = JsonDocument.Parse(plaintext);
                string? username = document.RootElement.GetProperty("username").GetString();
                string? password = document.RootElement.GetProperty("password").GetString();
                return string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password) ? null : (username, password);
            }
            catch (Exception ex) when (ex is CryptographicException or IOException or JsonException or KeyNotFoundException)
            {
                return null;
            }
        }

        public void Save(string username, string password)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            byte[] plaintext = JsonSerializer.SerializeToUtf8Bytes(new { username, password });
            byte[] encrypted = ProtectedData.Protect(plaintext, null, DataProtectionScope.CurrentUser);
            File.WriteAllBytes(_path, encrypted);
            CryptographicOperations.ZeroMemory(plaintext);
        }

        public void Delete()
        {
            if (File.Exists(_path)) File.Delete(_path);
        }

        public bool Exists => File.Exists(_path);
    }
}

