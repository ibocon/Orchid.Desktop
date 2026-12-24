using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Garden.Share;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Orchid.Desktop.Service;
using Xunit;

namespace Orchid.UnitTests.Desktop;

/// <summary>
/// 로그인으로 받은 토큰의 보관·갱신과 Orchid 전용 client ID를 검증합니다.
/// </summary>
public sealed class DesktopRelayTokenTest : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private readonly int _port = GetFreePort();
    private readonly ManualTimeProvider _time = new();
    private readonly InMemoryTokenStore _store = new();
    private readonly StubTokenEndpoint _endpoint = new();

    /// <summary>
    /// 토큰 엔드포인트 대역을 정리합니다.
    /// </summary>
    public void Dispose()
    {
        _endpoint.Dispose();
    }

    [Fact]
    public async Task SignInWhenTokenIssuedShouldExposeAccessToken()
    {
        // Given
        string issued = CreateJwt("first");
        _endpoint.Respond = () => CreateTokenResponse(issued, "refresh-1");
        OrchidDesktopAuthService sut = CreateService();

        // When
        await SignInAsync(sut);

        // Then
        sut.IsAuthenticated.Should().BeTrue();
        (await sut.GetAccessTokenAsync()).Should().Be(issued);
        _store.Session!.AccessToken.Should().Be(issued);
        _store.Session.RefreshToken.Should().Be("refresh-1");
        _endpoint.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task SignInWithoutTokenShouldStayAnonymous()
    {
        // Given
        _endpoint.Respond = () => new HttpResponseMessage(HttpStatusCode.BadRequest);
        OrchidDesktopAuthService sut = CreateService();

        // When
        await SignInAsync(sut);

        // Then
        _endpoint.Requests.Should().ContainSingle();
        sut.IsAuthenticated.Should().BeFalse();
        (await sut.GetAccessTokenAsync()).Should().BeNull();
        _store.Session.Should().BeNull();
    }

    [Fact]
    public async Task SignInWhenResponseHasNoAccessTokenShouldStayAnonymous()
    {
        // Given
        _endpoint.Respond = () => CreateJsonResponse(new { id_token = CreateJwt("id-only") });
        OrchidDesktopAuthService sut = CreateService();

        // When
        await SignInAsync(sut);

        // Then
        _endpoint.Requests.Should().ContainSingle();
        sut.IsAuthenticated.Should().BeFalse();
        (await sut.GetAccessTokenAsync()).Should().BeNull();
    }

    [Fact]
    public async Task GetAccessTokenWhenExpiredShouldRefreshAndStoreNewTokens()
    {
        // Given
        string refreshed = CreateJwt("second");
        _store.Session = CreateSession(_time.GetUtcNow().AddMinutes(5));
        _endpoint.Respond = () => CreateTokenResponse(refreshed, "refresh-2");
        OrchidDesktopAuthService sut = CreateService();
        (await sut.GetAccessTokenAsync()).Should().Be("stored-access");

        // When
        _time.Advance(TimeSpan.FromMinutes(5));
        string?[] tokens = await Task.WhenAll(sut.GetAccessTokenAsync(), sut.GetAccessTokenAsync());

        // Then
        tokens.Should().AllBe(refreshed);
        _endpoint.Requests.Should().ContainSingle()
            .Which.Should().Contain("grant_type=refresh_token")
            .And.Contain("client_id=orchid-desktop")
            .And.Contain("refresh_token=stored-refresh");
        _store.Session.AccessToken.Should().Be(refreshed);
        _store.Session.RefreshToken.Should().Be("refresh-2");
    }

    [Fact]
    public async Task GetAccessTokenWhenRefreshRejectedShouldSignOut()
    {
        // Given
        _store.Session = CreateSession(_time.GetUtcNow().AddMinutes(5));
        _endpoint.Respond = () => new HttpResponseMessage(HttpStatusCode.BadRequest);
        OrchidDesktopAuthService sut = CreateService();
        await sut.GetAccessTokenAsync();
        _time.Advance(TimeSpan.FromMinutes(5));

        // When
        string? token = await sut.GetAccessTokenAsync();

        // Then
        token.Should().BeNull();
        sut.IsAuthenticated.Should().BeFalse();
        _store.Session.Should().BeNull();
    }

    [Fact]
    public async Task GetAccessTokenWhenRefreshFailsTemporarilyShouldRetryNextCall()
    {
        // Given
        string refreshed = CreateJwt("second");
        _store.Session = CreateSession(_time.GetUtcNow());
        _endpoint.Respond = () => throw new HttpRequestException("offline");
        OrchidDesktopAuthService sut = CreateService();

        // When
        string? offline = await sut.GetAccessTokenAsync();
        bool authenticatedOffline = sut.IsAuthenticated;
        _endpoint.Respond = () => CreateTokenResponse(refreshed, "refresh-2");
        string? online = await sut.GetAccessTokenAsync();

        // Then
        offline.Should().BeNull();
        authenticatedOffline.Should().BeFalse();
        online.Should().Be(refreshed);
        sut.IsAuthenticated.Should().BeTrue();
    }

    [Fact]
    public async Task GetAccessTokenWhenSessionStoredShouldRestoreSignIn()
    {
        // Given
        _store.Session = CreateSession(_time.GetUtcNow().AddMinutes(5));
        OrchidDesktopAuthService sut = CreateService();

        // When
        string? token = await sut.GetAccessTokenAsync();

        // Then
        token.Should().Be("stored-access");
        sut.IsAuthenticated.Should().BeTrue();
        sut.CurrentUserName.Should().Be("Stored User");
        _endpoint.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task SignOutShouldDiscardTokens()
    {
        // Given
        _store.Session = CreateSession(_time.GetUtcNow().AddMinutes(5));
        OrchidDesktopAuthService sut = CreateService();
        await sut.GetAccessTokenAsync();

        // When
        await sut.SignOutAsync();

        // Then
        sut.IsAuthenticated.Should().BeFalse();
        (await sut.GetAccessTokenAsync()).Should().BeNull();
        _store.Session.Should().BeNull();
    }

    [Fact]
    public async Task ServiceFromContainerShouldUseRegisteredTokenStore()
    {
        // Given
        _store.Session = CreateSession(DateTimeOffset.UtcNow.AddHours(1));
        ServiceCollection services = new();
        services.AddSingleton(Options.Create(OrchidDesktopAuthService.CreateDefaultIdentityOptions()));
        services.AddSingleton<IOrchidTokenStore>(_store);
        services.AddSingleton<IOrchidDesktopAuthService, OrchidDesktopAuthService>();
        await using ServiceProvider provider = services.BuildServiceProvider();

        // When
        string? token = await provider.GetRequiredService<IOrchidDesktopAuthService>().GetAccessTokenAsync();

        // Then
        token.Should().Be("stored-access");
    }

    [Fact]
    public void EmbeddedIdentityShouldUseOrchidDesktopClient()
    {
        // Given
        string path = Path.Combine(FindRepositoryRoot(), "src/Resources/appsettings.Staging.json");

        // When
        using JsonDocument settings = JsonDocument.Parse(File.ReadAllText(path));

        // Then
        settings.RootElement.GetProperty("Identity").GetProperty("ClientId").GetString().Should().Be("orchid-desktop");
        OrchidDesktopAuthService.CreateDefaultIdentityOptions().ClientId.Should().Be("orchid-desktop");
    }

    [Fact]
    public void MicrosoftSignInShouldUseOrchidDesktopClient()
    {
        // Given
        OrchidDesktopAuthService sut = new();

        // When
        Uri microsoft = sut.BuildAuthorizationUrl("microsoft");
        Uri google = sut.BuildAuthorizationUrl("google");

        // Then
        microsoft.Query.Should().Contain("client_id=orchid-desktop").And.Contain("kc_idp_hint=microsoft");
        microsoft.GetLeftPart(UriPartial.Path).Should().Be(google.GetLeftPart(UriPartial.Path));
    }

    [Fact]
    public void TokenSessionToStringShouldNotExposeTokens()
    {
        // Given
        OrchidTokenSession session = CreateSession(_time.GetUtcNow());

        // When
        string text = $"{session}";

        // Then
        text.Should().NotContain("stored-access").And.NotContain("stored-refresh");
    }

    [Fact]
    public void RelayShouldUseSignedInTokenAndStartOnlyAfterSignIn()
    {
        // Given
        string root = FindRepositoryRoot();
        string mauiProgram = File.ReadAllText(Path.Combine(root, "src/MauiProgram.cs"));
        string desktopApp = File.ReadAllText(Path.Combine(root, "src/Component/DesktopApp/DesktopApp.razor"));

        // When
        int gate = desktopApp.IndexOf("@if (!AuthService.IsAuthenticated)", StringComparison.Ordinal);
        int otherwise = desktopApp.IndexOf("else", gate, StringComparison.Ordinal);
        int pairingPanel = desktopApp.IndexOf("<PairingPanel />", StringComparison.Ordinal);

        // Then
        // 동기화는 PairingPanel이 시작하므로 로그인한 화면에만 있어야 한다.
        mauiProgram.Should().Contain("GetRequiredService<IOrchidDesktopAuthService>().GetAccessTokenAsync()");
        gate.Should().BePositive();
        pairingPanel.Should().BeGreaterThan(otherwise);
    }

    private static int GetFreePort()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static OrchidTokenSession CreateSession(DateTimeOffset expiresAt)
    {
        return new OrchidTokenSession("stored-access", "stored-refresh", expiresAt, "Stored User", "stored@example.com");
    }

    private static string CreateJwt(string id)
    {
        string payload = Convert.ToBase64String(
                JsonSerializer.SerializeToUtf8Bytes(new { name = "Test User", email = "user@example.com", jti = id }))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
        return $"header.{payload}.signature";
    }

    private static HttpResponseMessage CreateTokenResponse(string accessToken, string refreshToken)
    {
        return CreateJsonResponse(new { access_token = accessToken, refresh_token = refreshToken, expires_in = 300 });
    }

    private static HttpResponseMessage CreateJsonResponse(object body)
    {
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body)) };
    }

    private static string FindRepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Orchid.Desktop.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Orchid.Desktop.slnx not found.");
    }

    private OrchidDesktopAuthService CreateService()
    {
        // 기본 콜백 포트를 쓰는 다른 테스트 클래스와 병렬로 돌아도 겹치지 않게 빈 포트를 쓴다.
        IdentityOptions options = OrchidDesktopAuthService.CreateDefaultIdentityOptions();
        options.RedirectUrl = new Uri($"http://127.0.0.1:{_port}/callback");
        return new OrchidDesktopAuthService(
            Options.Create(options),
            browserLauncher: _ => null,
            httpClientFactory: () => new HttpClient(_endpoint, disposeHandler: false),
            tokenStore: _store,
            timeProvider: _time);
    }

    private async Task SignInAsync(OrchidDesktopAuthService sut)
    {
        Task signIn = sut.SignInInteractiveAsync("google");
        using TcpClient browser = new();
        await browser.ConnectAsync(IPAddress.Loopback, _port).WaitAsync(Timeout).ConfigureAwait(false);
        using NetworkStream stream = browser.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes("GET /callback?code=test-code HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n")).ConfigureAwait(false);
        await signIn.WaitAsync(Timeout).ConfigureAwait(false);
    }

    private sealed class InMemoryTokenStore : IOrchidTokenStore
    {
        public OrchidTokenSession? Session { get; set; }

        public Task<OrchidTokenSession?> LoadAsync()
        {
            return Task.FromResult(Session);
        }

        public Task SaveAsync(OrchidTokenSession session)
        {
            Session = session;
            return Task.CompletedTask;
        }

        public void Clear()
        {
            Session = null;
        }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow()
        {
            return _now;
        }

        public void Advance(TimeSpan duration)
        {
            _now += duration;
        }
    }

    private sealed class StubTokenEndpoint : HttpMessageHandler
    {
        public Func<HttpResponseMessage> Respond { get; set; } = () => new HttpResponseMessage(HttpStatusCode.NotFound);

        public List<string> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add(await request.Content!.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            return Respond();
        }
    }
}
