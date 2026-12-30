using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.IO;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Org.BouncyCastle.Crypto.Parameters;

namespace GVPN.Services;

/// <summary>Direct C# implementation of the Proton authentication and catalog API.</summary>
internal sealed class ProtonDirectApi : IDisposable
{
    private const string ApiRoot = "https://vpn-api.proton.me";
    private const string AppVersion = "windows-vpn@5.1.10+X64";
    private const string UserAgent = "ProtonVPN/5.1.10 (Microsoft Windows NT 10.0; X64)";
    private const string SessionHeader = "GoLiveBypass-DPAPI-Session-v1\n";
    private const int SuccessCode = 1000;
    private const int MultiStatusCode = 1001;

    private readonly HttpClient _http = new(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All })
    {
        Timeout = TimeSpan.FromSeconds(30)
    };
    private readonly string _sessionPath;
    private readonly JsonSerializerOptions _json = new() { PropertyNameCaseInsensitive = true };
    private ProtonSession? _pendingTwoFactorSession;
    private string? _pendingTwoFactorUsername;

    public ProtonDirectApi(string sessionPath) => _sessionPath = sessionPath;

    public async Task<ProtonResult> LoginAsync(string username, string password,
        string? twoFactorCode = null, Func<string, string?>? solveHumanVerification = null)
    {
        username = username.Trim();
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
            return new(false, "INVALID_INPUT", "Informe usuário e senha da conta Proton.");

        // Keep the short-lived SRP session in memory while the user enters 2FA.
        // Repeating /auth/info and /auth here can replace or invalidate that session.
        if (_pendingTwoFactorSession is not null &&
            string.Equals(_pendingTwoFactorUsername, username, StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(twoFactorCode))
                return new(false, "TWO_FACTOR_REQUIRED", "Digite o código de autenticação em duas etapas.");
            return await CompleteTwoFactorAsync(_pendingTwoFactorSession, username, twoFactorCode, solveHumanVerification);
        }
        _pendingTwoFactorSession = null;
        _pendingTwoFactorUsername = null;

        DeleteSession();
        AuthInfo? info = await SendWithCaptchaAsync<AuthInfo>(HttpMethod.Post, "/auth/info",
            new { Username = username, Intent = "Proton" }, null, solveHumanVerification);
        if (info is null)
            return new(false, "API_ERROR", "A Proton não retornou uma resposta válida.");
        if (!IsSuccess(info.Code))
        {
            if (info.Code == 9001)
                return HumanVerificationFailure(info.Details, info.Error);
            return ApiFailure(info.Code, info.Error);
        }

        ProtonSrpProof proof;
        try
        {
            proof = ProtonSrp.CreateProof(info.Version, username, password,
                info.Salt, info.Modulus, info.ServerEphemeral);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or NotSupportedException)
        {
            return new(false, "SRP_ERROR", $"Não foi possível preparar a autenticação Proton: {ex.Message}");
        }

        ProtonSession? session = await SendWithCaptchaAsync<ProtonSession>(HttpMethod.Post, "/auth",
            new
            {
                Username = username,
                ClientProof = Convert.ToBase64String(proof.ClientProof),
                ClientEphemeral = Convert.ToBase64String(proof.ClientEphemeral),
                SRPSession = info.SRPSession
            }, null, solveHumanVerification);

        if (session is null)
            return new(false, "API_ERROR", "A Proton não retornou uma resposta válida.");
        if (!IsSuccess(session.Code))
        {
            if (session.Code == 9001)
                return HumanVerificationFailure(session.Details, session.Error);
            return ApiFailure(session.Code, session.Error);
        }

        if (string.IsNullOrWhiteSpace(session.ServerProof))
            return new(false, "SRP_PROOF_INVALID", "A Proton não retornou a prova de autenticação esperada.");
        byte[] received;
        try { received = Convert.FromBase64String(session.ServerProof); }
        catch (FormatException) { return new(false, "SRP_PROOF_INVALID", "A prova de autenticação da Proton é inválida."); }
        bool valid = CryptographicOperations.FixedTimeEquals(received, proof.ExpectedServerProof);
        CryptographicOperations.ZeroMemory(received);
        if (!valid) return new(false, "SRP_PROOF_INVALID", "A Proton não confirmou a prova de autenticação.");

        bool hasVpnScope = HasScope(session, "vpn");
        bool needsTwoFactor = session.TwoFactor?.Enabled > 0 || HasScope(session, "twofactor");
        if (needsTwoFactor)
        {
            // TOTP is the only factor currently exposed by the GVPN login form.
            // Proton uses bit 0 for TOTP and bit 1 for FIDO2 in the 2FA flags.
            if (session.TwoFactor is { Enabled: > 0 } factor && (factor.Enabled & 1) == 0)
                return new(false, "TWO_FACTOR_FIDO2_REQUIRED",
                    "Esta conta exige uma chave de segurança FIDO2, ainda não suportada pelo login GVPN.");
            _pendingTwoFactorSession = session;
            _pendingTwoFactorUsername = username;
            if (string.IsNullOrWhiteSpace(twoFactorCode))
                return new(false, "TWO_FACTOR_REQUIRED", "Digite o código de autenticação em duas etapas.");
            return await CompleteTwoFactorAsync(session, username, twoFactorCode, solveHumanVerification);
        }
        if (!hasVpnScope || string.IsNullOrWhiteSpace(session.AccessToken) ||
            string.IsNullOrWhiteSpace(session.UID))
            return new(false, "AUTH_PROTOCOL_ERROR", "A Proton não concedeu acesso VPN a esta sessão.");

        await SaveSessionAsync(session, username);
        return new(true);
    }

    private async Task<ProtonResult> CompleteTwoFactorAsync(ProtonSession session, string username,
        string twoFactorCode, Func<string, string?>? solveHumanVerification)
    {
        TwoFactorResponse? upgraded = await SendWithCaptchaAsync<TwoFactorResponse>(HttpMethod.Post, "/auth/2fa",
            new { TwoFactorCode = twoFactorCode.Trim() }, session, solveHumanVerification);
        if (upgraded is null)
            return new(false, "API_ERROR", "A Proton não retornou uma resposta válida.");
        if (!IsSuccess(upgraded.Code))
        {
            if (upgraded.Code == 9001)
                return HumanVerificationFailure(upgraded.Details, upgraded.Error);
            return ApiFailure(upgraded.Code, upgraded.Error);
        }

        if (!string.IsNullOrWhiteSpace(upgraded.Scope)) session.Scope = upgraded.Scope;
        if (upgraded.Scopes is { Count: > 0 }) session.Scopes = upgraded.Scopes;
        if (string.IsNullOrWhiteSpace(session.AccessToken) || string.IsNullOrWhiteSpace(session.UID))
            return new(false, "AUTH_PROTOCOL_ERROR", "A Proton não concedeu acesso à sessão após a verificação.");

        _pendingTwoFactorSession = null;
        _pendingTwoFactorUsername = null;
        await SaveSessionAsync(session, username);
        return new(true);
    }

    private static bool HasScope(ProtonSession session, string scope) =>
        session.Scopes?.Contains(scope, StringComparer.OrdinalIgnoreCase) == true ||
        (session.Scope?.Split([' ', ',', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Contains(scope, StringComparer.OrdinalIgnoreCase) == true);

    public async Task<(bool Success, string Message, bool IsFree, List<ProtonServer> Servers)> LoadServersAsync(
        string username, Func<IReadOnlyList<ProtonServer>, Task>? onProgress = null)
    {
        SavedSession? saved = await LoadSessionAsync(username);
        if (saved?.Session is null)
            return (false, "A sessão Proton expirou ou não foi encontrada. Entre novamente.", false, new());
        ProtonSession session = saved.Session;
        if (saved.ExpiresAt <= DateTimeOffset.UtcNow.AddMinutes(2))
        {
            ProtonSession? refreshed = await SendAsync<ProtonSession>(HttpMethod.Post, "/auth/refresh",
                new { ResponseType = "token", GrantType = "refresh_token", RefreshToken = session.RefreshToken, RedirectURI = "http://protonmail.ch" }, session);
            if (refreshed is null || !IsSuccess(refreshed.Code) || string.IsNullOrWhiteSpace(refreshed.AccessToken))
                return (false, "A sessão Proton expirou. Entre novamente para carregar os servidores.", false, new());
            refreshed.Scopes ??= session.Scopes;
            session = refreshed;
            await SaveSessionAsync(session, username);
        }

        VpnSettings? settings = await SendAsync<VpnSettings>(HttpMethod.Get, "/vpn/v2", null, session);
        if (settings is null || (settings.Code != 0 && !IsSuccess(settings.Code)) || settings.VPN?.MaxTier is null)
            return (false, settings?.Error ?? "Não foi possível confirmar o plano Proton.", false, new());
        bool isFree = settings.VPN.MaxTier == 0;

        LogicalsResponse? response = await SendAsync<LogicalsResponse>(HttpMethod.Get, "/vpn/v1/logicals", null, session);
        if (response is null || !IsSuccess(response.Code))
            return (false, response?.Error ?? "A Proton não retornou a lista de servidores.", isFree, new());

        var servers = new List<ProtonServer>();
        foreach (LogicalServer server in response.LogicalServers ?? [])
        {
            if (server.Status != 1 || server.Servers is null || server.Servers.Count == 0 ||
                (server.Tier == 0) != isFree)
                continue;
            List<PhysicalServer> peers = server.Servers.Where(peer => peer.Status == 1 &&
                string.IsNullOrWhiteSpace(peer.ServicesDownReason) && IPAddress.TryParse(peer.EntryIP, out _) &&
                ValidWireGuardKey(peer.X25519PublicKey)).GroupBy(peer => peer.EntryIP, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First()).Take(3).ToList();
            if (peers.Count == 0) continue;
            servers.Add(new ProtonServer(server.Name ?? "", server.ExitCountry ?? "", server.City ?? "",
                server.Tier == 0 ? "Free" : "Plus", server.Load ?? 0, server.Score, null)
            {
                LoadKnown = server.Load is >= 0 and <= 100,
                EntryIP = peers[0].EntryIP,
                EntryIPs = peers.Select(peer => peer.EntryIP).ToList()
            });
        }
        servers = servers.Where(s => !string.IsNullOrWhiteSpace(s.Name)).ToList();
        using (var concurrency = new SemaphoreSlim(24))
        {
            await Task.WhenAll(servers.Select(async (server, index) =>
            {
                await concurrency.WaitAsync();
                try
                {
                    (string EntryIP, int? PingMs) best = await ProbeBestServerRouteAsync(server.EntryIPs);
                    servers[index] = server with { EntryIP = best.EntryIP, PingMs = best.PingMs };
                }
                finally { concurrency.Release(); }
            }));
        }
        if (onProgress is not null && servers.Count > 0)
            await onProgress(servers.ToList());
        servers = servers.OrderBy(server => server.PingMs ?? int.MaxValue)
            .ThenBy(server => server.Load)
            .ThenBy(server => server.Score)
            .ThenBy(server => server.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return servers.Count == 0
            ? (false, "A Proton não retornou servidores disponíveis para esta assinatura.", isFree, servers)
            : (true, $"Plano {settings.VPN.PlanTitle ?? (isFree ? "Free" : "Premium")}. {servers.Count} servidores carregados; latências medidas.", isFree, servers);
    }

    private static async Task<(string EntryIP, int? PingMs)> ProbeBestServerRouteAsync(IReadOnlyList<string> entryIps)
    {
        string fastestIp = entryIps.FirstOrDefault() ?? "";
        int? fastestPing = null;
        var probes = await Task.WhenAll(entryIps.Select(async ip =>
            (Ip: ip, Ping: await ProbeServerPingAsync(ip))));
        foreach (var probe in probes)
            if (probe.Ping is not null && (fastestPing is null || probe.Ping < fastestPing))
            {
                fastestIp = probe.Ip;
                fastestPing = probe.Ping;
            }
        return (fastestIp, fastestPing);
    }

    private static async Task<int?> ProbeServerPingAsync(string ip)
    {
        if (!IPAddress.TryParse(ip, out _)) return null;
        try
        {
            using var ping = new Ping();
            PingReply reply = await ping.SendPingAsync(ip, 400);
            if (reply.Status == IPStatus.Success)
                return Math.Max(1, (int)reply.RoundtripTime);
        }
        catch (Exception ex) when (ex is PingException or InvalidOperationException or ArgumentException) { }

        foreach (int port in new[] { 443, 80 })
        {
            using var client = new TcpClient();
            var timer = Stopwatch.StartNew();
            try
            {
                await client.ConnectAsync(ip, port).WaitAsync(TimeSpan.FromMilliseconds(400));
                return Math.Max(1, (int)timer.ElapsedMilliseconds);
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException or TimeoutException or ArgumentException) { }
        }
        return null;
    }

    public async Task<(bool Success, string Message, List<string> ProfilePaths)> GenerateProfilesAsync(string username, string serverName, string outputPath, string? preferredEntryIP = null)
    {
        SavedSession? saved = await LoadSessionAsync(username);
        if (saved?.Session is null)
            return (false, "A sessão Proton expirou ou não foi encontrada. Entre novamente.", []);
        ProtonSession session = saved.Session;
        if (saved.ExpiresAt <= DateTimeOffset.UtcNow.AddMinutes(2))
        {
            ProtonSession? refreshed = await SendAsync<ProtonSession>(HttpMethod.Post, "/auth/refresh",
                new { ResponseType = "token", GrantType = "refresh_token", RefreshToken = session.RefreshToken, RedirectURI = "http://protonmail.ch" }, session);
            if (refreshed is null || !IsSuccess(refreshed.Code) || string.IsNullOrWhiteSpace(refreshed.AccessToken))
                return (false, "A sessão Proton expirou. Entre novamente para conectar.", []);
            refreshed.Scopes ??= session.Scopes;
            session = refreshed;
            await SaveSessionAsync(session, username);
        }

        LogicalsResponse? response = await SendAsync<LogicalsResponse>(HttpMethod.Get, "/vpn/v1/logicals", null, session);
        if (response is null || !IsSuccess(response.Code))
            return (false, response?.Error ?? "A Proton não retornou a lista de servidores.", []);
        LogicalServer? logical = response.LogicalServers?.FirstOrDefault(item =>
            string.Equals(item.Name, serverName, StringComparison.OrdinalIgnoreCase) && item.Status == 1);
        List<PhysicalServer> physicalServers = logical?.Servers?.Where(peer => peer.Status == 1 &&
            string.IsNullOrWhiteSpace(peer.ServicesDownReason) && IPAddress.TryParse(peer.EntryIP, out _) &&
            ValidWireGuardKey(peer.X25519PublicKey)).ToList() ?? [];
        if (!string.IsNullOrWhiteSpace(preferredEntryIP))
            physicalServers = physicalServers.OrderByDescending(peer => string.Equals(peer.EntryIP, preferredEntryIP, StringComparison.OrdinalIgnoreCase)).ToList();
        physicalServers = physicalServers.Take(3).ToList();
        if (logical is null || physicalServers.Count == 0)
            return (false, $"O servidor {serverName} não tem um endpoint WireGuard disponível.", []);

        byte[] seed = RandomNumberGenerator.GetBytes(32);
        byte[] privateKey = [];
        var profilePaths = new List<string>(physicalServers.Count);
        try
        {
            var signingKey = new Ed25519PrivateKeyParameters(seed, 0);
            byte[] subjectPublicKeyInfo = [
                0x30, 0x2A, 0x30, 0x05, 0x06, 0x03, 0x2B, 0x65, 0x70, 0x03, 0x21, 0x00,
                .. signingKey.GeneratePublicKey().GetEncoded()
            ];
            string publicPem = ToPem("PUBLIC KEY", subjectPublicKeyInfo);
            byte[] x25519 = SHA512.HashData(seed);
            x25519[0] &= 0xF8;
            x25519[31] &= 0x7F;
            x25519[31] |= 0x40;
            privateKey = x25519[..32];
            CryptographicOperations.ZeroMemory(x25519);

            var certificate = await SendAsync<VpnCertificateResponse>(HttpMethod.Post, "/vpn/v1/certificate",
                new
                {
                    ClientPublicKey = publicPem,
                    ClientPublicKeyMode = "EC",
                    Duration = "10080 min",
                    Features = new { NetShieldLevel = 0, RandomNAT = true, PortForwarding = false, SplitTCP = true }
                }, session);
            if (certificate is null || !IsSuccess(certificate.Code))
                return (false, certificate?.Error ?? "A Proton não emitiu um certificado WireGuard para este servidor.", []);

            string[] dns = ["10.2.0.1", "2a07:b944::2:1"];
            string[] allowedIps = ["0.0.0.0/0", "::/0"];
            string privateKeyText = Convert.ToBase64String(privateKey);
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            for (int i = 0; i < physicalServers.Count; i++)
            {
                PhysicalServer physical = physicalServers[i];
                string config = $"[Interface]\nPrivateKey = {privateKeyText}\nAddress = 10.2.0.2/32, 2a07:b944::2:2/128\nDNS = {string.Join(", ", dns)}\n\n[Peer]\nPublicKey = {physical.X25519PublicKey}\nAllowedIPs = {string.Join(", ", allowedIps)}\nEndpoint = {physical.EntryIP}:51820\nPersistentKeepalive = 10\n";
                string profilePath = i == 0 ? outputPath : $"{outputPath}.{i + 1}.conf";
                string temporary = profilePath + ".tmp";
                try
                {
                    await File.WriteAllTextAsync(temporary, config, new UTF8Encoding(false));
                    File.Move(temporary, profilePath, overwrite: true);
                    profilePaths.Add(profilePath);
                }
                finally
                {
                    try { if (File.Exists(temporary)) File.Delete(temporary); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
            return (true, $"{profilePaths.Count} endpoint(s) WireGuard preparados para {logical.Name} ({logical.ExitCountry}).", profilePaths);
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException or HttpRequestException)
        {
            foreach (string profilePath in profilePaths)
            {
                try { if (File.Exists(profilePath)) File.Delete(profilePath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return (false, $"Não foi possível gerar o perfil WireGuard: {ex.Message}", []);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
            if (privateKey.Length > 0) CryptographicOperations.ZeroMemory(privateKey);
        }
    }

    public string? GetStoredUsername()
    {
        SavedSession? saved = LoadSession();
        return saved?.Username;
    }

    public void DeleteSession()
    {
        _pendingTwoFactorSession = null;
        _pendingTwoFactorUsername = null;
        if (File.Exists(_sessionPath)) File.Delete(_sessionPath);
    }

    private async Task<T?> SendWithCaptchaAsync<T>(HttpMethod method, string path, object? body,
        ProtonSession? session, Func<string, string?>? solveHumanVerification) where T : class
    {
        T? result = await SendAsync<T>(method, path, body, session);
        if (result is not IHumanVerifiableResponse response || response.Code != 9001 ||
            solveHumanVerification is null)
            return result;

        ProtonResult verification = HumanVerificationFailure(response.Details, response.Error);
        if (!verification.CaptchaRequired || string.IsNullOrWhiteSpace(verification.CaptchaUrl))
            return result;

        string? token = solveHumanVerification(verification.CaptchaUrl);
        if (string.IsNullOrWhiteSpace(token))
            throw new HumanVerificationCancelledException();

        // Mirror Proton's own client: retry only the request that was challenged,
        // attaching the resolved token to that request.
        return await SendAsync<T>(method, path, body, session, token);
    }

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, object? body, ProtonSession? session = null,
        string? humanVerificationToken = null) where T : class
    {
        using var request = new HttpRequestMessage(method, ApiRoot + path);
        request.Headers.TryAddWithoutValidation("x-pm-apiversion", "3");
        request.Headers.TryAddWithoutValidation("x-pm-appversion", AppVersion);
        request.Headers.UserAgent.ParseAdd(UserAgent);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.protonmail.v1+json"));
        if (session is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + session.AccessToken);
            request.Headers.TryAddWithoutValidation("x-pm-uid", session.UID);
        }
        if (!string.IsNullOrWhiteSpace(humanVerificationToken))
        {
            request.Headers.TryAddWithoutValidation("x-pm-human-verification-token", humanVerificationToken);
            request.Headers.TryAddWithoutValidation("x-pm-human-verification-token-type", "captcha");
        }
        if (body is not null)
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await _http.SendAsync(request);
        await using Stream stream = await response.Content.ReadAsStreamAsync();
        try { return await JsonSerializer.DeserializeAsync<T>(stream, _json); }
        catch (JsonException) { return null; }
    }

    private async Task SaveSessionAsync(ProtonSession session, string username)
    {
        var saved = new SavedSession
        {
            Session = session,
            Username = username,
            SavedAt = DateTimeOffset.UtcNow,
            // The Proton Windows auth response does not always include ExpiresIn.
            // Use a conservative refresh window when it is omitted.
            ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(session.ExpiresIn > 0 ? session.ExpiresIn : 1800)
        };
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(saved);
        byte[] protectedBytes = ProtectedData.Protect(json, null, DataProtectionScope.CurrentUser);
        byte[] header = Encoding.UTF8.GetBytes(SessionHeader);
        byte[] file = [.. header, .. protectedBytes];
        Directory.CreateDirectory(Path.GetDirectoryName(_sessionPath)!);
        string temporary = _sessionPath + ".tmp";
        await File.WriteAllBytesAsync(temporary, file);
        File.Move(temporary, _sessionPath, overwrite: true);
        CryptographicOperations.ZeroMemory(json);
        CryptographicOperations.ZeroMemory(protectedBytes);
        CryptographicOperations.ZeroMemory(file);
    }

    private SavedSession? LoadSession()
    {
        if (!File.Exists(_sessionPath)) return null;
        byte[] file = File.ReadAllBytes(_sessionPath);
        byte[] header = Encoding.UTF8.GetBytes(SessionHeader);
        if (file.Length <= header.Length || !file.AsSpan(0, header.Length).SequenceEqual(header)) return null;
        byte[] clear = ProtectedData.Unprotect(file.AsSpan(header.Length).ToArray(), null, DataProtectionScope.CurrentUser);
        try { return JsonSerializer.Deserialize<SavedSession>(clear, _json); }
        finally { CryptographicOperations.ZeroMemory(file); CryptographicOperations.ZeroMemory(clear); }
    }

    private Task<SavedSession?> LoadSessionAsync(string username)
    {
        SavedSession? saved;
        try { saved = LoadSession(); }
        catch (CryptographicException) { return Task.FromResult<SavedSession?>(null); }
        return Task.FromResult(saved is not null && string.Equals(saved.Username, username, StringComparison.OrdinalIgnoreCase)
            ? saved : null);
    }

    private static bool IsSuccess(int code) => code is SuccessCode or MultiStatusCode;
    private static bool ValidWireGuardKey(string? key)
    {
        try { return Convert.FromBase64String(key ?? "").Length == 32; }
        catch (FormatException) { return false; }
    }

    private static ProtonResult HumanVerificationFailure(ErrorDetails? details, string? message)
    {
        string? challengeToken = details?.HumanVerificationToken;
        if (string.IsNullOrWhiteSpace(challengeToken))
            return new(false, "CAPTCHA_REQUIRED",
                message ?? "A Proton solicitou uma verificação de segurança.");

        bool captchaSupported = details?.HumanVerificationMethods is not { Count: > 0 } methods ||
            methods.Any(method => string.Equals(method, "captcha", StringComparison.OrdinalIgnoreCase));
        if (!captchaSupported)
            return new(false, "HUMAN_VERIFICATION_UNSUPPORTED",
                "A Proton solicitou um método de verificação de segurança que o GVPN ainda não oferece.");

        return new(false, "CAPTCHA_REQUIRED",
            message ?? "A Proton solicitou uma verificação de segurança.",
            CaptchaUrl(challengeToken));
    }

    private static ProtonResult ApiFailure(int code, string? message) => code switch
    {
        8002 => new(false, "INVALID_CREDENTIALS", "Usuário ou senha Proton incorretos."),
        9001 => new(false, "CAPTCHA_REQUIRED", "A Proton solicitou uma verificação de segurança."),
        10013 => new(false, "MAILBOX_PASSWORD_REQUIRED", "Esta conta Proton precisa usar o modo de senha única."),
        0 => new(false, "API_ERROR", message ?? "A Proton não retornou uma resposta válida."),
        _ => new(false, code.ToString(System.Globalization.CultureInfo.InvariantCulture), message ?? "A Proton recusou a solicitação.")
    };

    private static string? CaptchaUrl(string? token) => string.IsNullOrWhiteSpace(token)
        ? null : ApiRoot + "/core/v4/captcha?Token=" + Uri.EscapeDataString(token) + "&Dark=1";

    private static string ToPem(string label, byte[] data)
    {
        string encoded = Convert.ToBase64String(data);
        var builder = new StringBuilder($"-----BEGIN {label}-----\n");
        for (int i = 0; i < encoded.Length; i += 64)
            builder.AppendLine(encoded.Substring(i, Math.Min(64, encoded.Length - i)));
        builder.Append($"-----END {label}-----\n");
        return builder.ToString();
    }

    public void Dispose() => _http.Dispose();

    private interface IHumanVerifiableResponse
    {
        int Code { get; }
        string? Error { get; }
        ErrorDetails? Details { get; }
    }

    private sealed class AuthInfo : IHumanVerifiableResponse
    {
        public int Code { get; set; }
        public string? Error { get; set; }
        public int Version { get; set; }
        public string Salt { get; set; } = "";
        public string Modulus { get; set; } = "";
        public string ServerEphemeral { get; set; } = "";
        public string SRPSession { get; set; } = "";
        public ErrorDetails? Details { get; set; }
    }

    private sealed class ProtonSession : IHumanVerifiableResponse
    {
        public int Code { get; set; }
        public string? Error { get; set; }
        public string AccessToken { get; set; } = "";
        public string RefreshToken { get; set; } = "";
        public string UID { get; set; } = "";
        public string ServerProof { get; set; } = "";
        public int ExpiresIn { get; set; }
        public string? Scope { get; set; }
        public List<string>? Scopes { get; set; }
        [JsonPropertyName("2FA")] public TwoFactorInfo? TwoFactor { get; set; }
        public ErrorDetails? Details { get; set; }
    }

    private sealed class TwoFactorInfo
    {
        public int Enabled { get; set; }
        public int TOTP { get; set; }
    }

    private sealed class ErrorDetails
    {
        public string? HumanVerificationToken { get; set; }
        public List<string>? HumanVerificationMethods { get; set; }
    }

    private sealed class TwoFactorResponse : IHumanVerifiableResponse
    {
        public int Code { get; set; }
        public string? Error { get; set; }
        public string? Scope { get; set; }
        public List<string>? Scopes { get; set; }
        public ErrorDetails? Details { get; set; }
    }
    private sealed class SavedSession
    {
        [JsonPropertyName("session")] public ProtonSession? Session { get; set; }
        [JsonPropertyName("username")] public string Username { get; set; } = "";
        [JsonPropertyName("saved_at")] public DateTimeOffset SavedAt { get; set; }
        [JsonPropertyName("expires_at")] public DateTimeOffset ExpiresAt { get; set; }
    }
    private sealed class VpnSettings { public int Code { get; set; } public string? Error { get; set; } public PlanInfo? VPN { get; set; } }
    private sealed class PlanInfo { public string? PlanTitle { get; set; } public int? MaxTier { get; set; } }
    private sealed class LogicalsResponse { public int Code { get; set; } public string? Error { get; set; } public List<LogicalServer>? LogicalServers { get; set; } }
    private sealed class LogicalServer
    {
        public string? Name { get; set; }
        public string? ExitCountry { get; set; }
        public string? City { get; set; }
        public int Tier { get; set; }
        public int? Load { get; set; }
        public double Score { get; set; }
        public int Status { get; set; }
        public List<PhysicalServer>? Servers { get; set; }
    }
    private sealed class PhysicalServer { public string EntryIP { get; set; } = ""; public string X25519PublicKey { get; set; } = ""; public int Status { get; set; } public string? ServicesDownReason { get; set; } }
    private sealed class VpnCertificateResponse { public int Code { get; set; } public string? Error { get; set; } }
}
