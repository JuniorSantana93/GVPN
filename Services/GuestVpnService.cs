using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.IO;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;

namespace GVPN.Services;

/// <summary>
/// Guest mode uses anonymous registration, a locations catalog, and a WireGuard peer registration, isolated from Proton authentication.
/// </summary>
public sealed class GuestVpnService : IDisposable
{
    private const string ClientAppName = "URBAN_VPN_WINDOWS_APPLICATION";
    private const string ApiRoot = "https://api-pro.urban-vpn.com";
    private const string LocationsRoot = "https://stats.urban-vpn.com";
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private readonly string _stateDirectory;
    private readonly string _profilePath;
    private readonly string _cityCachePath;
    private readonly Dictionary<string, string> _cityCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _cityCacheLock = new();
    private CancellationTokenSource? _cityLookupCancellation;
    private string? _anonymousToken;
    private string? _accessToken;
    private string? _peerToken;
    private string? _clientPublicKey;
    private string? _peerIp;
    private int _peerPort;

    public GuestVpnService()
    {
        _stateDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GVPN");
        Directory.CreateDirectory(_stateDirectory);
        _profilePath = Path.Combine(_stateDirectory, "Guest_Tunnel.conf");
        _cityCachePath = Path.Combine(_stateDirectory, "guest-server-city-cache.json");
        LoadCityCache();
    }

    public string ProfilePath => _profilePath;
    public bool HasActivePeer => !string.IsNullOrWhiteSpace(_clientPublicKey) && !string.IsNullOrWhiteSpace(_peerIp) && _peerPort > 0;

    public async Task<(bool Success, string Message, bool IsFree, List<ProtonServer> Servers)> EnterGuestAsync(
        Func<IReadOnlyList<ProtonServer>, Task>? onProgress = null)
    {
        try
        {
            _anonymousToken = await RegisterAnonymousAsync();
            _accessToken = await GetAccessTokenAsync(_anonymousToken);
            var servers = await LoadServersAsync(_accessToken, onProgress);
            if (servers.Count == 0)
                return (false, "O serviço de convidados não retornou servidores WireGuard acessíveis.", true, []);
            return (true, $"{servers.Count} servidores WireGuard carregados no modo convidado.", true, servers);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidDataException)
        {
            _anonymousToken = null;
            _accessToken = null;
            return (false, DescribeGuestError(ex, "iniciar o modo convidado", "A solicitação para iniciar o modo convidado demorou demais. Tente novamente."), true, []);
        }
    }

    public async Task<(bool Success, string Message, bool IsFree, List<ProtonServer> Servers)> RefreshServersAsync(
        Func<IReadOnlyList<ProtonServer>, Task>? onProgress = null)
    {
        if (string.IsNullOrWhiteSpace(_anonymousToken))
            return (false, "A sessão convidado expirou. Entre novamente como convidado.", true, []);
        try
        {
            await RenewAccessTokenAsync();
            List<ProtonServer> servers = await LoadServersAsync(_accessToken!, onProgress);
            if (servers.Count == 0) return (false, "O serviço de convidados não retornou servidores WireGuard acessíveis.", true, []);
            return (true, $"{servers.Count} servidores WireGuard atualizados.", true, servers);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidDataException)
        {
            return (false, DescribeGuestError(ex, "atualizar os servidores convidados", "A solicitação para atualizar os servidores convidados demorou demais."), true, []);
        }
    }

    public async Task<(bool Success, string Message, List<string> ProfilePaths)> GenerateProfileAsync(ProtonServer server)
    {
        if (server.Provider != "GUEST" || string.IsNullOrWhiteSpace(server.WireGuardIp) || server.WireGuardPort is < 1 or > 65535)
            return (false, "Este servidor não contém um endpoint WireGuard convidado válido.", []);
        if (string.IsNullOrWhiteSpace(_anonymousToken))
            return (false, "A sessão convidado expirou. Entre novamente como convidado.", []);

        try
        {
            await RenewAccessTokenAsync();
            // Server signatures are time-sensitive. A server selected from a list that
            // has been open for a long time must use the signature from a fresh catalog.
            server = await RefreshServerCredentialsAsync(server);
            string proxyToken = await GetProxyTokenAsync(server.GuestSignature);
            var privateKey = new X25519PrivateKeyParameters(new SecureRandom());
            string publicKey = Convert.ToBase64String(privateKey.GeneratePublicKey().GetEncoded());
            string privateKeyText = Convert.ToBase64String(privateKey.GetEncoded());
            using JsonDocument response = await SendJsonAsync(HttpMethod.Post, ApiRoot + "/rest/v1/api/wg/peers/register",
                new
                {
                    clientPublicKey = publicKey,
                    wg = new { ip = server.WireGuardIp, port = server.WireGuardPort }
                }, proxyToken);

            _clientPublicKey = publicKey;
            _peerIp = server.WireGuardIp;
            _peerPort = server.WireGuardPort;
            _peerToken = proxyToken;

            string config = ReadString(response.RootElement, "clientConfig");
            if (string.IsNullOrWhiteSpace(config) && response.RootElement.TryGetProperty("data", out var data))
                config = ReadString(data, "clientConfig");
            if (string.IsNullOrWhiteSpace(config))
                return (false, "O serviço convidado registrou o peer, mas não retornou a configuração WireGuard esperada.", []);

            config = PutPrivateKey(config, privateKeyText);
            ValidateWireGuardConfig(config);
            string temporary = _profilePath + ".tmp";
            await File.WriteAllTextAsync(temporary, config, new UTF8Encoding(false));
            File.Move(temporary, _profilePath, overwrite: true);
            return (true, "Perfil WireGuard convidado preparado.", [_profilePath]);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidDataException or IOException)
        {
            return (false, DescribeGuestError(ex, "preparar o perfil WireGuard convidado", "A solicitação para preparar o perfil WireGuard convidado demorou demais."), []);
        }
    }

    public async Task<string?> DisconnectPeerAsync()
    {
        if (!HasActivePeer || string.IsNullOrWhiteSpace(_peerToken)) return null;
        try
        {
            using JsonDocument _ = await SendJsonAsync(HttpMethod.Post, ApiRoot + "/rest/v1/api/wg/peers/disconnect",
                new { clientPublicKey = _clientPublicKey, wg = new { ip = _peerIp, port = _peerPort } }, _peerToken);
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidDataException or IOException)
        {
            return "O túnel local foi encerrado, mas não foi possível confirmar a remoção do peer convidado.";
        }
        finally
        {
            _clientPublicKey = null;
            _peerIp = null;
            _peerPort = 0;
            _peerToken = null;
            ClearProfile();
        }
    }

    public void ClearProfile()
    {
        foreach (string path in new[] { _profilePath, _profilePath + ".tmp" })
            if (File.Exists(path)) File.Delete(path);
    }

    private async Task<string> RegisterAnonymousAsync()
    {
        string externalIdPath = Path.Combine(_stateDirectory, "device-anon-guid.txt");
        string externalId;
        if (File.Exists(externalIdPath) && Guid.TryParse((await File.ReadAllTextAsync(externalIdPath)).Trim(), out Guid stored))
            externalId = stored.ToString("D");
        else
        {
            externalId = Guid.NewGuid().ToString("D");
            await File.WriteAllTextAsync(externalIdPath, externalId, new UTF8Encoding(false));
        }

        using JsonDocument response = await SendJsonAsync(HttpMethod.Post,
            ApiRoot + $"/rest/v1/registrations/clientApps/{ClientAppName}/users/anonymous",
            new { clientApp = new { name = ClientAppName }, externalId }, null);
        return RequireValue(response.RootElement, "O registro anônimo do modo convidado");
    }

    private async Task<string> GetAccessTokenAsync(string anonymousToken)
    {
        using JsonDocument response = await SendJsonAsync(HttpMethod.Post, ApiRoot + "/rest/v1/security/tokens/accs",
            new { type = "accs", clientApp = new { name = ClientAppName } }, anonymousToken);
        return RequireValue(response.RootElement, "O token de acesso do modo convidado");
    }

    private async Task RenewAccessTokenAsync()
    {
        if (string.IsNullOrWhiteSpace(_anonymousToken))
            throw new InvalidDataException("A sessão anônima do modo convidado expirou. Entre novamente como convidado.");

        try
        {
            _accessToken = await GetAccessTokenAsync(_anonymousToken);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
        {
            // Anonymous registrations can expire with either 400 or 401 depending on
            // which guest API node handles the request. Re-register once and refresh
            // the access token before attempting the operation again.
            _anonymousToken = await RegisterAnonymousAsync();
            _accessToken = await GetAccessTokenAsync(_anonymousToken);
        }
    }

    private async Task<ProtonServer> RefreshServerCredentialsAsync(ProtonServer selected)
    {
        using JsonDocument response = await SendJsonAsync(HttpMethod.Get,
            LocationsRoot + "/api/rest/v2/entrypoints/countries", null, _accessToken);
        JsonElement root = response.RootElement;
        if (!root.TryGetProperty("countries", out JsonElement countries) ||
            !countries.TryGetProperty("elements", out JsonElement countryItems) || countryItems.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("A resposta atualizada dos locais convidados não tem o formato esperado.");

        foreach (JsonElement country in countryItems.EnumerateArray())
        {
            string countryCode = ReadString(country.TryGetProperty("code", out var code) ? code : default, "iso2");
            if (!countryCode.Equals(selected.Country, StringComparison.OrdinalIgnoreCase)) continue;
            string countryName = CountryNamesPtBr.Get(countryCode);
            if (!country.TryGetProperty("servers", out var serverGroup) ||
                !serverGroup.TryGetProperty("elements", out var items) || items.ValueKind != JsonValueKind.Array) continue;

            foreach (JsonElement item in items.EnumerateArray())
            {
                string rawName = ReadString(item, "name");
                if (!FormatServerName(rawName, countryName).Equals(selected.Name, StringComparison.OrdinalIgnoreCase)) continue;
                string signature = ReadString(item, "signature");
                if (string.IsNullOrWhiteSpace(signature) || !item.TryGetProperty("address", out var address) ||
                    !address.TryGetProperty("wg", out var wg) || !address.TryGetProperty("primary", out var primary)) continue;
                string wgIp = ReadString(wg, "ip");
                int wgPort = ReadInt(wg, "port");
                string entryIp = ReadString(primary, "ip");
                int entryPort = ReadInt(primary, "port");
                if (!IPAddress.TryParse(wgIp, out _) || wgPort is < 1 or > 65535 ||
                    !IPAddress.TryParse(entryIp, out _) || entryPort is < 1 or > 65535) continue;

                return selected with
                {
                    EntryIP = entryIp,
                    EntryIPs = [entryIp],
                    WireGuardIp = wgIp,
                    WireGuardPort = wgPort,
                    GuestPort = entryPort,
                    GuestSignature = signature
                };
            }
        }

        throw new InvalidDataException($"Não foi possível atualizar a assinatura do servidor convidado {selected.Name}. Atualize a lista e tente novamente.");
    }

    private async Task<string> GetProxyTokenAsync(string signature)
    {
        if (string.IsNullOrWhiteSpace(signature) || string.IsNullOrWhiteSpace(_accessToken))
            throw new InvalidDataException("A assinatura do servidor ou a sessão de acesso está ausente.");
        using JsonDocument response = await SendJsonAsync(HttpMethod.Post, ApiRoot + "/rest/v1/security/tokens/accs-proxy",
            new { type = "accs-proxy", clientApp = new { name = ClientAppName }, signature }, _accessToken);
        return RequireValue(response.RootElement, "O token intermediário do modo convidado");
    }

    private async Task<List<ProtonServer>> LoadServersAsync(string accessToken,
        Func<IReadOnlyList<ProtonServer>, Task>? onProgress = null)
    {
        using JsonDocument response = await SendJsonAsync(HttpMethod.Get,
            LocationsRoot + "/api/rest/v2/entrypoints/countries", null, accessToken);
        JsonElement root = response.RootElement;
        if (!root.TryGetProperty("countries", out JsonElement countries) ||
            !countries.TryGetProperty("elements", out JsonElement countryItems) || countryItems.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("A resposta da lista de locais não tem o formato esperado.");

        var servers = new List<ProtonServer>();
        foreach (JsonElement country in countryItems.EnumerateArray())
        {
            string countryAccess = ReadString(country, "accessType");
            if (!string.IsNullOrWhiteSpace(countryAccess) && !countryAccess.Equals("ACCESSIBLE", StringComparison.OrdinalIgnoreCase)) continue;
            string countryTitle = ReadString(country, "title");
            string countryCode = ReadString(country.TryGetProperty("code", out var code) ? code : default, "iso2");
            if (string.IsNullOrWhiteSpace(countryTitle) || countryCode.Length != 2) continue;
            string countryName = CountryNamesPtBr.Get(countryCode);
            if (!country.TryGetProperty("servers", out var serverGroup) ||
                !serverGroup.TryGetProperty("elements", out var items) || items.ValueKind != JsonValueKind.Array) continue;

            foreach (JsonElement item in items.EnumerateArray())
            {
                string type = ReadString(item, "type");
                string access = ReadString(item, "accessType");
                if (!type.Equals("VPN", StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrWhiteSpace(access) && !access.Equals("ACCESSIBLE", StringComparison.OrdinalIgnoreCase))) continue;
                string rawName = ReadString(item, "name");
                string signature = ReadString(item, "signature");
                if (string.IsNullOrWhiteSpace(rawName) || string.IsNullOrWhiteSpace(signature) ||
                    !item.TryGetProperty("address", out var address) ||
                    !address.TryGetProperty("wg", out var wg) ||
                    !address.TryGetProperty("primary", out var primary)) continue;
                string wgIp = ReadString(wg, "ip");
                int wgPort = ReadInt(wg, "port");
                string primaryIp = ReadString(primary, "ip");
                int primaryPort = ReadInt(primary, "port");
                if (!IPAddress.TryParse(wgIp, out _) || wgPort is < 1 or > 65535 ||
                    !IPAddress.TryParse(primaryIp, out _) || primaryPort is < 1 or > 65535) continue;
                if (!TryGetCachedCity(primaryIp, out string city)) city = "";
                servers.Add(new ProtonServer(FormatServerName(rawName, countryName), countryCode, city, "Free", 0, 0, null)
                {
                    LoadKnown = false,
                    Provider = "GUEST",
                    EntryIP = primaryIp,
                    EntryIPs = [primaryIp],
                    WireGuardIp = wgIp,
                    WireGuardPort = wgPort,
                    GuestPort = primaryPort,
                    GuestSignature = signature
                });
            }
        }
        servers = servers.OrderBy(server => server.Country, StringComparer.OrdinalIgnoreCase)
            .ThenBy(server => server.City, StringComparer.OrdinalIgnoreCase)
            .ThenBy(server => server.Name, StringComparer.OrdinalIgnoreCase).ToList();

        if (onProgress is not null && servers.Count > 0) await onProgress(servers.ToList());
        using var concurrency = new SemaphoreSlim(20);
        await Task.WhenAll(servers.Select(async (server, index) =>
        {
            await concurrency.WaitAsync();
            try
            {
                int? ping = await ProbeServerLatencyAsync(server.EntryIP, server.GuestPort);
                servers[index] = server with { PingMs = ping };
            }
            finally { concurrency.Release(); }
        }));
        if (onProgress is not null && servers.Count > 0) await onProgress(servers.ToList());
        StartCityLookups(servers, onProgress);
        return servers;
    }

    private static string FormatServerName(string rawName, string countryName)
    {
        Match sequence = Regex.Match(rawName, @"(\d+)$");
        return sequence.Success ? $"{countryName} #{sequence.Groups[1].Value}" : $"{countryName} · {rawName}";
    }

    private static async Task<int?> ProbeServerLatencyAsync(string ip, int tcpPort)
    {
        if (!IPAddress.TryParse(ip, out _)) return null;
        if (tcpPort is >= 1 and <= 65535)
        {
            using var client = new TcpClient();
            var timer = Stopwatch.StartNew();
            try
            {
                await client.ConnectAsync(ip, tcpPort).WaitAsync(TimeSpan.FromMilliseconds(900));
                if (client.Connected) return Math.Max(1, (int)timer.ElapsedMilliseconds);
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException or TimeoutException or ArgumentException) { }
        }

        try
        {
            using var ping = new Ping();
            PingReply reply = await ping.SendPingAsync(ip, 900);
            if (reply.Status == IPStatus.Success) return Math.Max(1, (int)reply.RoundtripTime);
        }
        catch (Exception ex) when (ex is PingException or InvalidOperationException or ArgumentException) { }
        return null;
    }

    private void LoadCityCache()
    {
        try
        {
            if (!File.Exists(_cityCachePath)) return;
            var saved = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(_cityCachePath));
            if (saved is null) return;
            foreach (var pair in saved)
                if (!string.IsNullOrWhiteSpace(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value))
                    _cityCache[pair.Key] = pair.Value;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
    }

    private bool TryGetCachedCity(string ip, out string city)
    {
        lock (_cityCacheLock) return _cityCache.TryGetValue(ip, out city!);
    }

    private void StartCityLookups(List<ProtonServer> servers,
        Func<IReadOnlyList<ProtonServer>, Task>? onProgress)
    {
        _cityLookupCancellation?.Cancel();
        var cancellation = new CancellationTokenSource();
        _cityLookupCancellation = cancellation;
        _ = EnrichCitiesAsync(servers, onProgress, cancellation);
    }

    public void CancelCityLookups() => _cityLookupCancellation?.Cancel();

    private async Task EnrichCitiesAsync(List<ProtonServer> servers,
        Func<IReadOnlyList<ProtonServer>, Task>? onProgress, CancellationTokenSource owner)
    {
        CancellationToken cancellationToken = owner.Token;
        int lookupsSinceProgress = 0;
        bool changed = false;
        try
        {
            for (int index = 0; index < servers.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ProtonServer server = servers[index];
                if (string.IsNullOrWhiteSpace(server.EntryIP) || !string.IsNullOrWhiteSpace(server.City)) continue;
                if (index > 0) await Task.Delay(TimeSpan.FromMilliseconds(1100), cancellationToken);
                string? city = await LookupCityAsync(server.EntryIP, cancellationToken);
                if (string.IsNullOrWhiteSpace(city)) continue;

                lock (_cityCacheLock) _cityCache[server.EntryIP] = city;
                servers[index] = server with { City = city };
                changed = true;
                lookupsSinceProgress++;
                if (lookupsSinceProgress >= 25)
                {
                    SaveCityCache();
                    await NotifyCityProgressAsync(servers, onProgress);
                    lookupsSinceProgress = 0;
                }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (changed)
            {
                SaveCityCache();
                if (!cancellationToken.IsCancellationRequested)
                    await NotifyCityProgressAsync(servers, onProgress);
            }
            if (ReferenceEquals(_cityLookupCancellation, owner)) _cityLookupCancellation = null;
            owner.Dispose();
        }
    }

    private static async Task NotifyCityProgressAsync(List<ProtonServer> servers,
        Func<IReadOnlyList<ProtonServer>, Task>? onProgress)
    {
        if (onProgress is null) return;
        try { await onProgress(servers.ToList()); }
        catch (Exception ex) { Debug.WriteLine($"Falha ao atualizar cidades dos servidores convidados: {ex.Message}"); }
    }

    private async Task<string?> LookupCityAsync(string ip, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            using HttpResponseMessage response = await _http.GetAsync(
                $"https://free.freeipapi.com/api/v1/json/{Uri.EscapeDataString(ip)}", timeout.Token);
            if (!response.IsSuccessStatusCode) return null;
            using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            return ReadString(document.RootElement, "cityName");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidDataException)
        {
            return null;
        }
    }

    private void SaveCityCache()
    {
        try
        {
            Dictionary<string, string> snapshot;
            lock (_cityCacheLock) snapshot = new Dictionary<string, string>(_cityCache, StringComparer.OrdinalIgnoreCase);
            string temporaryPath = _cityCachePath + ".tmp";
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(snapshot), new UTF8Encoding(false));
            File.Move(temporaryPath, _cityCachePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
    }

    private async Task<JsonDocument> SendJsonAsync(HttpMethod method, string url, object? body, string? bearerToken)
    {
        string? serializedBody = body is null ? null : JsonSerializer.Serialize(body);
        const int maxAttempts = 3;
        HttpRequestException? lastTransportError = null;

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            using var request = new HttpRequestMessage(method, url);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.TryAddWithoutValidation("x-client-app", ClientAppName);
            if (!string.IsNullOrWhiteSpace(bearerToken))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
            if (serializedBody is not null)
                request.Content = new StringContent(serializedBody, Encoding.UTF8, "application/json");

            try
            {
                using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
                string content = await response.Content.ReadAsStringAsync();
                if (!response.IsSuccessStatusCode)
                    throw new HttpRequestException($"HTTP {(int)response.StatusCode} ao acessar o serviço de convidados.", null, response.StatusCode);
                if (string.IsNullOrWhiteSpace(content))
                    throw new InvalidDataException("O serviço de convidados retornou uma resposta vazia.");
                return JsonDocument.Parse(content);
            }
            catch (HttpRequestException ex) when (ex.StatusCode is null && attempt < maxAttempts)
            {
                // After WireGuard stops, Windows may need a moment to restore the
                // direct route. Retry only transport failures; HTTP responses such
                // as 400/401 are handled by their specific recovery paths.
                lastTransportError = ex;
                await Task.Delay(TimeSpan.FromMilliseconds(attempt * 700));
            }
            catch (HttpRequestException ex) when (ex.StatusCode is null)
            {
                throw new HttpRequestException(
                    $"Não foi possível alcançar o serviço de convidados após {maxAttempts} tentativas.",
                    lastTransportError ?? ex);
            }
        }

        throw new HttpRequestException("Não foi possível alcançar o serviço de convidados.", lastTransportError);
    }

    private static string DescribeGuestError(Exception exception, string action, string timeoutMessage)
    {
        if (exception is TaskCanceledException) return timeoutMessage;
        if (exception is HttpRequestException { StatusCode: not null } responseError)
            return $"O serviço de convidados respondeu com HTTP {(int)responseError.StatusCode.Value} ao {action}.";
        if (exception is HttpRequestException)
            return $"Não foi possível comunicar com o serviço de convidados ao {action}. Verifique sua conexão com a internet e tente novamente.";
        if (exception is JsonException)
            return $"O serviço de convidados retornou uma resposta inválida ao {action}.";
        if (exception is IOException)
            return $"Não foi possível acessar os arquivos necessários ao {action}.";
        if (exception is InvalidDataException) return exception.Message;
        return $"Ocorreu uma falha ao {action}. Tente novamente.";
    }

    private static string RequireValue(JsonElement root, string description)
    {
        string value = ReadString(root, "value");
        if (string.IsNullOrWhiteSpace(value) && root.TryGetProperty("data", out var data)) value = ReadString(data, "value");
        return string.IsNullOrWhiteSpace(value) ? throw new InvalidDataException($"{description} não contém o campo value.") : value;
    }

    private static string ReadString(JsonElement root, string property) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? "" : "";

    private static int ReadInt(JsonElement root, string property) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(property, out var value) && value.TryGetInt32(out int number)
            ? number : 0;

    private static string PutPrivateKey(string config, string privateKey)
    {
        if (Regex.IsMatch(config, @"(?im)^\s*PrivateKey\s*="))
            return Regex.Replace(config, @"(?im)^\s*PrivateKey\s*=\s*.*$", "PrivateKey = " + privateKey);
        Match section = Regex.Match(config, @"(?im)^\s*\[Interface\]\s*$");
        if (!section.Success) throw new InvalidDataException("A configuração retornada não contém [Interface].");
        int insertAt = section.Index + section.Length;
        return config.Insert(insertAt, Environment.NewLine + "PrivateKey = " + privateKey);
    }

    private static void ValidateWireGuardConfig(string config)
    {
        static string GetValue(string section, string key) => Regex.Match(section,
            $@"(?im)^\s*{Regex.Escape(key)}\s*=\s*(.*?)\s*$").Groups[1].Value.Trim();
        string[] sections = Regex.Split(config, @"(?im)^\s*\[(Interface|Peer)\]\s*$");
        if (!Regex.IsMatch(config, @"(?im)^\s*\[Interface\]\s*$") || !Regex.IsMatch(config, @"(?im)^\s*\[Peer\]\s*$"))
            throw new InvalidDataException("O perfil retornado não contém as seções [Interface] e [Peer].");
        string privateKey = GetValue(sections.Length > 1 ? sections[2] : config, "PrivateKey");
        string peerPart = config[(Regex.Match(config, @"(?im)^\s*\[Peer\]\s*$").Index)..];
        string publicKey = GetValue(peerPart, "PublicKey");
        string endpoint = GetValue(peerPart, "Endpoint");
        string allowedIps = GetValue(peerPart, "AllowedIPs");
        if (!IsWireGuardKey(privateKey) || !IsWireGuardKey(publicKey) || string.IsNullOrWhiteSpace(allowedIps) ||
            !Regex.IsMatch(endpoint, @"^[^\s:]+:\d{1,5}$"))
            throw new InvalidDataException("O perfil WireGuard retornado está incompleto ou inválido.");
    }

    private static bool IsWireGuardKey(string value)
    {
        try { return Convert.FromBase64String(value).Length == 32; }
        catch (FormatException) { return false; }
    }

    public void Dispose()
    {
        _cityLookupCancellation?.Cancel();
        _http.Dispose();
    }
}

