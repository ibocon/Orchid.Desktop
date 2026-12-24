using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Garden.Share;
using Microsoft.Extensions.Options;

namespace Orchid.Desktop.Service;

/// <summary>
/// Oxy.Desktop 및 Peony.Mobile의 Garden.Maui 인증 구성을 참고하여 데스크톱 Keycloak OIDC 루프백 로그인 상태를 관리하는 서비스입니다.
/// </summary>
public sealed partial class OrchidDesktopAuthService : IOrchidDesktopAuthService, IDisposable
{
    private const string DefaultKeycloakBaseAddress = "https://stag.botanicsoft.com/keycloak";
    private const string DefaultRealm = "garden-staging";
    private const string DefaultAuthorityUrl = "https://stag.botanicsoft.com/keycloak/realms/garden-staging";
    private const string DefaultClientId = "orchid-desktop";
    private const string DefaultValidAudience = "peony-api-gateway";
    private const string DefaultScope = "openid profile email";
    private const int GardenStagingLoopbackPort = 43717;
    private const string CallbackPath = "/callback";
    private const int DefaultTokenLifetimeSeconds = 60;
    private static readonly TimeSpan TokenRefreshMargin = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SignInTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan WindowMonitorPollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan WindowReactivationGraceDelay = TimeSpan.FromSeconds(1.2);

    private readonly IdentityOptions _identityOptions;
    private readonly Func<Uri, Process?> _browserLauncher;
    private readonly Func<HttpClient> _httpClientFactory;
    private readonly IOrchidTokenStore? _tokenStore;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _sessionGate = new(1, 1);
    private readonly Lock _activeSignInLock = new();
    private CancellationTokenSource? _activeSignInCts;
    private TcpListener? _activeListener;
    private OrchidTokenSession? _session;
    private bool _isStoredSessionLoaded;

    /// <summary>
    /// 기본 <see cref="IdentityOptions"/>와 시스템 브라우저 실행기를 사용하여 <see cref="OrchidDesktopAuthService"/>를 초기화합니다.
    /// </summary>
    public OrchidDesktopAuthService()
        : this(null, null, null)
    {
    }

    /// <summary>
    /// DI 컨테이너에서 주입된 <see cref="IOptions{IdentityOptions}"/>와 토큰 저장소를 사용하여 <see cref="OrchidDesktopAuthService"/>를 초기화합니다.
    /// </summary>
    /// <param name="identityOptions">Peony.Mobile 및 Garden.Share 규약의 Identity 설정 옵션</param>
    /// <param name="tokenStore">로그인으로 받은 토큰을 보관하는 저장소</param>
    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public OrchidDesktopAuthService(IOptions<IdentityOptions> identityOptions, IOrchidTokenStore tokenStore)
        : this(identityOptions, null, null, tokenStore)
    {
    }

    /// <summary>
    /// 지정한 브라우저 실행기로 <see cref="OrchidDesktopAuthService"/>를 초기화합니다.
    /// </summary>
    /// <param name="browserLauncher">인가 URI를 받아 시스템 브라우저를 여는 실행기 (null이면 기본 실행기 사용)</param>
    public OrchidDesktopAuthService(Func<Uri, Process?>? browserLauncher)
        : this(null, browserLauncher, null)
    {
    }

    internal OrchidDesktopAuthService(
        IOptions<IdentityOptions>? identityOptions,
        Func<Uri, Process?>? browserLauncher,
        Func<HttpClient>? httpClientFactory,
        IOrchidTokenStore? tokenStore = null,
        TimeProvider? timeProvider = null)
    {
        _identityOptions = identityOptions?.Value ?? CreateDefaultIdentityOptions();
        _browserLauncher = browserLauncher ?? OpenSystemBrowser;
        _httpClientFactory = httpClientFactory ?? CreateHttpClient;
        _tokenStore = tokenStore;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public bool IsAuthenticated { get; private set; }

    /// <inheritdoc />
    public string CurrentUserName { get; private set; } = string.Empty;

    /// <inheritdoc />
    public string CurrentUserEmail { get; private set; } = string.Empty;

    /// <inheritdoc />
    public string CurrentUserInitial =>
        string.IsNullOrWhiteSpace(CurrentUserName)
            ? "O"
            : CurrentUserName[..1].ToUpperInvariant();

    /// <inheritdoc />
    public string AuthorityUrl => ResolveDefaultAuthorityUrl(_identityOptions);

    internal static IdentityOptions CreateDefaultIdentityOptions()
    {
        return new IdentityOptions
        {
            BaseAddress = new Uri(DefaultKeycloakBaseAddress),
            Realm = DefaultRealm,
            ClientId = DefaultClientId,
            RedirectUrl = new Uri($"http://127.0.0.1:{GardenStagingLoopbackPort}{CallbackPath}"),
            ValidAudience = DefaultValidAudience,
        };
    }

    /// <inheritdoc />
    public void CancelSignIn()
    {
        CancellationTokenSource? cts;
        TcpListener? listener;
        lock (_activeSignInLock)
        {
            cts = _activeSignInCts;
            listener = _activeListener;
        }

        StopListener(listener);
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    /// <inheritdoc />
    public async Task SignInInteractiveAsync(string provider, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        cancellationToken.ThrowIfCancellationRequested();

        CancelSignIn();

        OidcEndpoint endpoint = ResolveEndpoint();
        string redirectUri = endpoint.RedirectUri;
        (string codeVerifier, string codeChallenge) = CreatePkcePair();
        Uri authorizeUri = BuildAuthorizationUrl(provider, redirectUri, codeChallenge);

        TcpListener? listener = await TryStartLoopbackListenerAsync(endpoint.LoopbackPort, cancellationToken).ConfigureAwait(false);
        if (listener is null)
        {
            return;
        }

        using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linkedCts.CancelAfter(SignInTimeout);
        using CancellationTokenSource monitorCts = new();
        lock (_activeSignInLock)
        {
            _activeSignInCts = linkedCts;
            _activeListener = listener;
        }

        Process? browserProcess = null;
        try
        {
            browserProcess = _browserLauncher(authorizeUri);
            Task monitorTask = MonitorWindowReactivationAsync(monitorCts.Token);
            Task<OidcLoopbackCallbackResult?> callbackTask = WaitForActiveLoopbackCallbackAsync(linkedCts.Token);

            OidcLoopbackCallbackResult? callbackResult;
            try
            {
                if (await Task.WhenAny(callbackTask, monitorTask).ConfigureAwait(false) != callbackTask)
                {
                    // 사용자가 브라우저를 닫고 앱 창으로 되돌아온 경우: 진행 중인 루프백 리다이렉트를 유예 시간만큼 마저 기다린다.
                    Task graceTask = Task.Delay(WindowReactivationGraceDelay, linkedCts.Token);
                    if (await Task.WhenAny(callbackTask, graceTask).ConfigureAwait(false) != callbackTask)
                    {
                        return;
                    }
                }

                callbackResult = await callbackTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested || _activeSignInCts?.IsCancellationRequested == true)
            {
                return;
            }
            catch (SocketException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            monitorCts.Cancel();

            if (callbackResult is null ||
                !string.IsNullOrWhiteSpace(callbackResult.Error) ||
                string.IsNullOrWhiteSpace(callbackResult.Code))
            {
                return;
            }

            await ExchangeCodeAsync(
                    endpoint,
                    callbackResult.Code,
                    redirectUri,
                    codeVerifier,
                    linkedCts.Token)
                .ConfigureAwait(false);
        }
        finally
        {
            lock (_activeSignInLock)
            {
                if (ReferenceEquals(_activeSignInCts, linkedCts))
                {
                    _activeSignInCts = null;
                }

                if (ReferenceEquals(_activeListener, listener))
                {
                    _activeListener = null;
                }
            }

            monitorCts.Cancel();
            StopListener(listener);
            browserProcess?.Dispose();
        }
    }

    /// <inheritdoc />
    public async Task<string?> GetAccessTokenAsync(CancellationToken cancellationToken = default)
    {
        await _sessionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_isStoredSessionLoaded)
            {
                _isStoredSessionLoaded = true;
                _session ??= _tokenStore is null ? null : await _tokenStore.LoadAsync().ConfigureAwait(false);
            }

            if (_session is null)
            {
                return null;
            }

            if (_session.ExpiresAt - TokenRefreshMargin > _timeProvider.GetUtcNow())
            {
                ApplySession(_session);
                return _session.AccessToken;
            }

            return await RefreshSessionAsync(_session, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task SignOutAsync(CancellationToken cancellationToken = default)
    {
        // 진행 중인 갱신이 로그아웃 뒤에 세션을 되살리지 않도록 같은 게이트에서 지운다.
        await _sessionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ClearSession();
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _sessionGate.Dispose();
    }

    /// <inheritdoc />
    public Uri BuildAuthorizationUrl(string provider, string redirectUri)
    {
        (_, string codeChallenge) = CreatePkcePair();
        return BuildAuthorizationUrl(provider, redirectUri, codeChallenge);
    }

    /// <summary>
    /// Keycloak에 등록된 고정 루프백 리다이렉트 URI를 사용하여 인가 URL을 생성합니다.
    /// </summary>
    /// <param name="provider">로그인 공급자 식별자 (google, kakao, microsoft)</param>
    /// <returns>Keycloak OIDC 인가 엔드포인트 URI</returns>
    public Uri BuildAuthorizationUrl(string provider)
    {
        OidcEndpoint endpoint = ResolveEndpoint();
        return BuildAuthorizationUrl(provider, endpoint.RedirectUri);
    }

    private static string ResolveDefaultAuthorityUrl(IdentityOptions identityOptions)
    {
        string baseUrl = identityOptions.BaseAddress?.AbsoluteUri.TrimEnd('/') ?? DefaultKeycloakBaseAddress;
        string realm = string.IsNullOrWhiteSpace(identityOptions.Realm) ? DefaultRealm : identityOptions.Realm.Trim('/');
        if (baseUrl.EndsWith($"/realms/{realm}", StringComparison.OrdinalIgnoreCase))
        {
            return baseUrl;
        }

        return $"{baseUrl}/realms/{realm}";
    }

    private OidcEndpoint ResolveEndpoint()
    {
        string authorityUrl = ResolveDefaultAuthorityUrl(_identityOptions);
        string clientId = string.IsNullOrWhiteSpace(_identityOptions.ClientId)
            ? DefaultClientId
            : _identityOptions.ClientId;
        Uri configuredRedirect = _identityOptions.RedirectUrl is { IsAbsoluteUri: true } uri &&
                                 string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            ? uri
            : new Uri($"http://127.0.0.1:{GardenStagingLoopbackPort}{CallbackPath}");
        int loopbackPort = configuredRedirect.Port > 0 ? configuredRedirect.Port : GardenStagingLoopbackPort;
        string callbackPath = string.IsNullOrWhiteSpace(configuredRedirect.AbsolutePath) || configuredRedirect.AbsolutePath == "/"
            ? CallbackPath
            : configuredRedirect.AbsolutePath.TrimEnd('/');
        string redirectUri = $"{configuredRedirect.Scheme}://{configuredRedirect.Host}:{loopbackPort}{callbackPath}";

        return new OidcEndpoint(
            authorityUrl,
            clientId,
            DefaultScope,
            loopbackPort,
            redirectUri);
    }

    private static async Task<TcpListener?> TryStartLoopbackListenerAsync(int port, CancellationToken cancellationToken)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            TcpListener listener = new(IPAddress.Loopback, port);
            try
            {
                listener.Start();
                return listener;
            }
            catch (SocketException) when (attempt == 0)
            {
                listener.Stop();
                await Task.Delay(300, cancellationToken).ConfigureAwait(false);
            }
            catch (SocketException)
            {
                listener.Stop();
                return null;
            }
        }

        return null;
    }

    private async Task<OidcLoopbackCallbackResult?> WaitForActiveLoopbackCallbackAsync(
        CancellationToken cancellationToken)
    {
        TcpListener? listener;
        lock (_activeSignInLock)
        {
            listener = _activeListener;
        }

        if (listener is null)
        {
            return null;
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            using TcpClient client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            client.ReceiveTimeout = 5000;
            client.SendTimeout = 5000;

            using NetworkStream stream = client.GetStream();
            using StreamReader reader = new(stream, Encoding.ASCII, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
            string? requestLine = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            await DrainHttpHeadersAsync(reader, cancellationToken).ConfigureAwait(false);
            if (!TryParseHttpRequestTarget(requestLine, out string requestPath, out Dictionary<string, string> queryParams) ||
                !string.Equals(requestPath, CallbackPath, StringComparison.Ordinal))
            {
                await WriteHttpResponseAsync(
                        client,
                        stream,
                        statusCode: 404,
                        reasonPhrase: "Not Found",
                        bodyHtml: "<!doctype html><meta charset=\"utf-8\"><title>Not Found</title><p>Not Found</p>",
                        cancellationToken)
                    .ConfigureAwait(false);
                continue;
            }

            queryParams.TryGetValue("code", out string? code);
            queryParams.TryGetValue("error", out string? error);

            string html = string.IsNullOrWhiteSpace(error)
                ? "<html><head><meta charset=\"utf-8\"/></head><body style=\"font-family:sans-serif;text-align:center;padding:48px;\"><h2>모두클립 로그인이 완료되었습니다.</h2><p>이 브라우저 탭을 닫고 앱으로 돌아가세요.</p></body></html>"
                : "<html><head><meta charset=\"utf-8\"/></head><body style=\"font-family:sans-serif;text-align:center;padding:48px;\"><h2>로그인이 취소되었거나 실패했습니다.</h2><p>이 브라우저 탭을 닫고 앱에서 다시 시도하세요.</p></body></html>";

            await WriteHttpResponseAsync(
                    client,
                    stream,
                    statusCode: 200,
                    reasonPhrase: "OK",
                    bodyHtml: html,
                    cancellationToken)
                .ConfigureAwait(false);

            return new OidcLoopbackCallbackResult(code, error);
        }

        return null;
    }

    private static async Task DrainHttpHeadersAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                string? headerLine = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrEmpty(headerLine))
                {
                    break;
                }
            }
        }
        catch (IOException)
        {
        }
    }

    private static bool TryParseHttpRequestTarget(
        string? requestLine,
        out string path,
        out Dictionary<string, string> queryParams)
    {
        path = string.Empty;
        queryParams = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(requestLine))
        {
            return false;
        }

        string[] parts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            return false;
        }

        string target = parts[1];
        int queryIndex = target.IndexOf('?', StringComparison.Ordinal);
        if (queryIndex < 0)
        {
            path = target;
            return true;
        }

        path = target[..queryIndex];
        string query = target[(queryIndex + 1)..];
        foreach (string pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eqIndex = pair.IndexOf('=', StringComparison.Ordinal);
            if (eqIndex <= 0)
            {
                continue;
            }

            string key = Uri.UnescapeDataString(pair[..eqIndex].Replace('+', ' '));
            string value = Uri.UnescapeDataString(pair[(eqIndex + 1)..].Replace('+', ' '));
            queryParams[key] = value;
        }

        return true;
    }

    private static async Task WriteHttpResponseAsync(
        TcpClient client,
        Stream stream,
        int statusCode,
        string reasonPhrase,
        string bodyHtml,
        CancellationToken cancellationToken)
    {
        byte[] bodyBytes = Encoding.UTF8.GetBytes(bodyHtml);
        byte[] headerBytes = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {statusCode} {reasonPhrase}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(headerBytes, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(bodyBytes, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            client.Client.Shutdown(SocketShutdown.Send);
        }
        catch (SocketException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static async Task MonitorWindowReactivationAsync(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            bool lostForeground = false;
            while (!cancellationToken.IsCancellationRequested)
            {
                bool isForegroundOwnedByApp = IsForegroundWindowOwnedByCurrentProcess();
                if (isForegroundOwnedByApp && lostForeground)
                {
                    return;
                }

                lostForeground = !isForegroundOwnedByApp;
                await Task.Delay(WindowMonitorPollInterval, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static bool IsForegroundWindowOwnedByCurrentProcess()
    {
        nint foregroundWindow = GetForegroundWindow();
        if (foregroundWindow == nint.Zero)
        {
            return false;
        }

        _ = GetWindowThreadProcessId(foregroundWindow, out uint processId);
        return processId == Environment.ProcessId;
    }

    private static void StopListener(TcpListener? listener)
    {
        if (listener is null)
        {
            return;
        }

        try
        {
            listener.Stop();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SocketException)
        {
        }
    }

    private static Process? OpenSystemBrowser(Uri authorizeUri)
    {
        return Process.Start(new ProcessStartInfo
        {
            FileName = authorizeUri.AbsoluteUri,
            UseShellExecute = true
        });
    }

    [LibraryImport("user32.dll")]
    private static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    private Uri BuildAuthorizationUrl(string provider, string redirectUri, string codeChallenge)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(redirectUri);

        OidcEndpoint endpoint = ResolveEndpoint();
        string escapedRedirect = Uri.EscapeDataString(redirectUri);
        string escapedProvider = Uri.EscapeDataString(provider.Trim().ToLowerInvariant());
        string escapedChallenge = Uri.EscapeDataString(codeChallenge);
        string escapedScope = Uri.EscapeDataString(endpoint.Scope);
        return new Uri(
            $"{endpoint.AuthorityUrl}/protocol/openid-connect/auth?client_id={endpoint.ClientId}&response_type=code&scope={escapedScope}&kc_idp_hint={escapedProvider}&code_challenge={escapedChallenge}&code_challenge_method=S256&redirect_uri={escapedRedirect}");
    }

    private async Task ExchangeCodeAsync(
        OidcEndpoint endpoint,
        string code,
        string redirectUri,
        string codeVerifier,
        CancellationToken cancellationToken)
    {
        try
        {
            using HttpClient httpClient = _httpClientFactory();
            using FormUrlEncodedContent form = new(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["client_id"] = endpoint.ClientId,
                ["code"] = code,
                ["redirect_uri"] = redirectUri,
                ["code_verifier"] = codeVerifier
            });
            using HttpResponseMessage response = await httpClient
                .PostAsync(new Uri($"{endpoint.AuthorityUrl}/protocol/openid-connect/token"), form, cancellationToken)
                .ConfigureAwait(false);
            OrchidTokenSession? session = response.IsSuccessStatusCode
                ? ParseTokenResponse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false), null)
                : null;
            await ReplaceSessionAsync(session, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or FormatException)
        {
            await ReplaceSessionAsync(null, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<string?> RefreshSessionAsync(OrchidTokenSession session, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(session.RefreshToken))
        {
            ClearSession();
            return null;
        }

        try
        {
            OidcEndpoint endpoint = ResolveEndpoint();
            using HttpClient httpClient = _httpClientFactory();
            using FormUrlEncodedContent form = new(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["client_id"] = endpoint.ClientId,
                ["refresh_token"] = session.RefreshToken
            });
            using HttpResponseMessage response = await httpClient
                .PostAsync(new Uri($"{endpoint.AuthorityUrl}/protocol/openid-connect/token"), form, cancellationToken)
                .ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
            {
                // 리프레시 토큰이 만료되거나 폐기되었다. 다시 로그인해야 한다.
                ClearSession();
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            string json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (ParseTokenResponse(json, session) is not { } refreshed)
            {
                return null;
            }

            await SetSessionAsync(refreshed).ConfigureAwait(false);
            return refreshed.AccessToken;
        }
        catch (Exception exception) when (
            exception is HttpRequestException or JsonException or FormatException ||
            (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            // 일시적인 네트워크 실패면 세션을 남겨 다음 호출에서 다시 갱신한다.
            return null;
        }
    }

    private OrchidTokenSession? ParseTokenResponse(string json, OrchidTokenSession? previous)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        string? accessToken = root.TryGetProperty("access_token", out JsonElement accessTokenElement)
            ? accessTokenElement.GetString()
            : null;
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            return null;
        }

        if (!TryExtractProfileFromTokenResponse(root, out string? name, out string? email))
        {
            if (previous is null)
            {
                return null;
            }

            name = previous.UserName;
            email = previous.UserEmail;
        }

        string? refreshToken = root.TryGetProperty("refresh_token", out JsonElement refreshTokenElement)
            ? refreshTokenElement.GetString()
            : previous?.RefreshToken;
        int lifetimeSeconds = root.TryGetProperty("expires_in", out JsonElement expiresInElement) &&
                              expiresInElement.TryGetInt32(out int expiresIn)
            ? expiresIn
            : DefaultTokenLifetimeSeconds;
        return new OrchidTokenSession(
            accessToken,
            refreshToken,
            _timeProvider.GetUtcNow().AddSeconds(lifetimeSeconds),
            name!,
            email ?? string.Empty);
    }

    private async Task ReplaceSessionAsync(OrchidTokenSession? session, CancellationToken cancellationToken)
    {
        await _sessionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (session is null)
            {
                ClearSession();
                return;
            }

            await SetSessionAsync(session).ConfigureAwait(false);
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    private async Task SetSessionAsync(OrchidTokenSession session)
    {
        _isStoredSessionLoaded = true;
        _session = session;
        ApplySession(session);
        if (_tokenStore is not null)
        {
            await _tokenStore.SaveAsync(session).ConfigureAwait(false);
        }
    }

    private void ApplySession(OrchidTokenSession session)
    {
        CurrentUserName = session.UserName;
        CurrentUserEmail = session.UserEmail;
        IsAuthenticated = true;
    }

    private static HttpClient CreateHttpClient()
    {
        return new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
    }

    private void ClearSession()
    {
        _isStoredSessionLoaded = true;
        _session = null;
        _tokenStore?.Clear();
        IsAuthenticated = false;
        CurrentUserName = string.Empty;
        CurrentUserEmail = string.Empty;
    }

    private static bool TryExtractProfileFromTokenResponse(
        JsonElement tokenRoot,
        out string? name,
        out string? email)
    {
        name = null;
        email = null;
        if (tokenRoot.TryGetProperty("id_token", out JsonElement idTokenEl) &&
            TryExtractJwtProfile(idTokenEl.GetString(), out name, out email))
        {
            return true;
        }

        if (tokenRoot.TryGetProperty("access_token", out JsonElement accessTokenEl) &&
            TryExtractJwtProfile(accessTokenEl.GetString(), out name, out email))
        {
            return true;
        }

        return false;
    }

    private static bool TryExtractJwtProfile(string? jwt, out string? name, out string? email)
    {
        name = null;
        email = null;
        if (string.IsNullOrWhiteSpace(jwt))
        {
            return false;
        }

        string[] parts = jwt.Split('.');
        if (parts.Length < 2)
        {
            return false;
        }

        string payload = parts[1].Replace('-', '+').Replace('_', '/');
        payload = (payload.Length % 4) switch
        {
            2 => payload + "==",
            3 => payload + "=",
            _ => payload
        };

        byte[] bytes = Convert.FromBase64String(payload);
        using JsonDocument claims = JsonDocument.Parse(bytes);
        email = claims.RootElement.TryGetProperty("email", out JsonElement emailEl) ? emailEl.GetString() : null;
        name = claims.RootElement.TryGetProperty("name", out JsonElement nameEl)
            ? nameEl.GetString()
            : claims.RootElement.TryGetProperty("preferred_username", out JsonElement prefEl)
                ? prefEl.GetString()
                : email;
        return !string.IsNullOrWhiteSpace(name);
    }

    private static (string Verifier, string Challenge) CreatePkcePair()
    {
        byte[] bytes = RandomNumberGenerator.GetBytes(32);
        string verifier = Base64UrlEncode(bytes);
        byte[] hash = SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
        string challenge = Base64UrlEncode(hash);
        return (verifier, challenge);
    }

    private static string Base64UrlEncode(byte[] data)
    {
        return Convert.ToBase64String(data)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    private sealed record OidcEndpoint(
        string AuthorityUrl,
        string ClientId,
        string Scope,
        int LoopbackPort,
        string RedirectUri);

    private sealed record OidcLoopbackCallbackResult(
        string? Code,
        string? Error);
}
