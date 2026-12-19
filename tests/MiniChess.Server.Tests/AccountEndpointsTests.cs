using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using MiniChess.Protocol;
using MiniChess.Protocol.Accounts;
using MiniChess.Server.Tests.Support;
using static MiniChess.Server.Tests.Support.MatchSteps;

namespace MiniChess.Server.Tests;

/// <summary>
/// 계정 HTTP API(AccountEndpoints): 게스트 계정 만들기와 로그인, 내 계정, 닉네임 바꾸기, 실패 코드와 HTTP 상태, 주소별 속도 제한, CORS, 캐시 금지.
/// 계정은 메모리 가짜(FakeAccounts)다. 해시 저장, 만료 같은 실제 규칙은 MiniChess.Server.Users.Tests 가 본다.
/// </summary>
public class AccountEndpointsTests : IClassFixture<ServerFactory>
{
    private static readonly IPAddress Address = IPAddress.Parse("203.0.113.7");

    private readonly ServerFactory _server;

    public AccountEndpointsTests(ServerFactory server)
    {
        _server = server;
    }

    // 게스트 계정을 만들면 게스트 키와 접속 토큰이 온다(닉네임은 앞뒤 공백을 자른다). 키로 다시 로그인하면 같은 계정의 새 토큰이 오고,
    // 그 토큰으로 내 계정을 보고 대기방에 들어간다. 답은 캐시하지 않게 한다.
    [Fact]
    public async Task SignUp_ThenLogInWithTheKey_AndUseTheTokenForTheProfileAndTheLobby()
    {
        HttpClient http = _server.CreateClient();

        using HttpResponseMessage created = await PostAsync(http, ProtocolInfo.GuestSignUpPath, new GuestSignUpRequest { Nickname = " 홍길동 " });
        GuestSignUpResponse signUp = await ReadAsync<GuestSignUpResponse>(created, HttpStatusCode.OK);
        Assert.Equal("홍길동", signUp.Nickname);
        Assert.Equal(PlayerIds.Length, signUp.PlayerId.Length);
        Assert.Equal((int)FakeAccounts.Lifetime.TotalSeconds, signUp.ExpiresInSeconds);
        Assert.False(string.IsNullOrEmpty(signUp.GuestKey));
        Assert.True(created.Headers.CacheControl?.NoStore);

        using HttpResponseMessage loggedIn = await PostAsync(http, ProtocolInfo.GuestLoginPath, new GuestLoginRequest { GuestKey = signUp.GuestKey });
        LoginResponse login = await ReadAsync<LoginResponse>(loggedIn, HttpStatusCode.OK);
        Assert.Equal((signUp.PlayerId, "홍길동"), (login.PlayerId, login.Nickname));
        Assert.NotEqual(signUp.AccessToken, login.AccessToken);
        Assert.DoesNotContain("GuestKey", await loggedIn.Content.ReadAsStringAsync());

        using HttpResponseMessage me = await SendAsync(http, HttpMethod.Get, ProtocolInfo.ProfilePath, login.AccessToken);
        Assert.Equal((signUp.PlayerId, "홍길동"), Of(await ReadAsync<AccountProfile>(me, HttpStatusCode.OK)));

        await using TestClient lobby = await TestClient.ConnectAsync(_server);
        await lobby.SendAsync(Join(MatchMode.CreateRoom, accessToken: login.AccessToken));
        Assert.Equal(signUp.PlayerId, MyPlayerId(await lobby.NextAsync("RoomState")));
    }

    // 닉네임을 바꾸면 내 계정과 그 뒤의 대기방에 새 닉네임이 보인다. 규칙에 맞지 않는 닉네임은 InvalidNickname 이다.
    [Fact]
    public async Task ChangeNickname_RenamesTheAccount()
    {
        HttpClient http = _server.CreateClient();
        string token = FakeAccounts.Shared.NewToken("옛이름");

        using HttpResponseMessage renamed = await SendAsync(http, HttpMethod.Put, ProtocolInfo.NicknamePath, token, new NicknameChangeRequest { Nickname = "새이름" });
        AccountProfile profile = await ReadAsync<AccountProfile>(renamed, HttpStatusCode.OK);
        Assert.Equal("새이름", profile.Nickname);

        using HttpResponseMessage me = await SendAsync(http, HttpMethod.Get, ProtocolInfo.ProfilePath, token);
        Assert.Equal((profile.PlayerId, "새이름"), Of(await ReadAsync<AccountProfile>(me, HttpStatusCode.OK)));
        await AssertFailureAsync(await SendAsync(http, HttpMethod.Put, ProtocolInfo.NicknamePath, token, new NicknameChangeRequest { Nickname = "새 이름!" }),
            AccountErrors.InvalidNickname);
    }

    // 실패는 HTTP 상태와 코드로 온다: 읽을 수 없거나 값이 빠진 본문, 규칙에 맞지 않는 닉네임, 모르는 게스트 키, 없거나 맞지 않는 접속 토큰.
    [Fact]
    public async Task Failures_ComeWithAStatusAndACode()
    {
        HttpClient http = _server.CreateClient();

        await AssertFailureAsync(await PostTextAsync(http, ProtocolInfo.GuestSignUpPath, "not json"), AccountErrors.InvalidRequest);
        await AssertFailureAsync(await PostTextAsync(http, ProtocolInfo.GuestSignUpPath, "{}"), AccountErrors.InvalidRequest);
        await AssertFailureAsync(await PostTextAsync(http, ProtocolInfo.GuestSignUpPath, "{\"Nickname\":\"" + new string('가', 5000) + "\"}"), AccountErrors.InvalidRequest);
        await AssertFailureAsync(await PostAsync(http, ProtocolInfo.GuestSignUpPath, new GuestSignUpRequest { Nickname = "가" }), AccountErrors.InvalidNickname);
        await AssertFailureAsync(await PostTextAsync(http, ProtocolInfo.GuestLoginPath, "{}"), AccountErrors.InvalidRequest);
        await AssertFailureAsync(await PostAsync(http, ProtocolInfo.GuestLoginPath, new GuestLoginRequest { GuestKey = "unknown" }), AccountErrors.UnknownGuestKey);

        await AssertFailureAsync(await SendAsync(http, HttpMethod.Get, ProtocolInfo.ProfilePath, null), AccountErrors.LoginRequired);
        await AssertFailureAsync(await SendAsync(http, HttpMethod.Get, ProtocolInfo.ProfilePath, "wrong-token"), AccountErrors.LoginRequired);
        using var basic = new HttpRequestMessage(HttpMethod.Get, "/" + ProtocolInfo.ProfilePath);
        basic.Headers.Authorization = new AuthenticationHeaderValue("Basic", FakeAccounts.Shared.NewToken());
        await AssertFailureAsync(await http.SendAsync(basic), AccountErrors.LoginRequired);
        await AssertFailureAsync(await SendAsync(http, HttpMethod.Put, ProtocolInfo.NicknamePath, null, new NicknameChangeRequest { Nickname = "새이름" }),
            AccountErrors.LoginRequired);
    }

    // 게스트 계정 만들기는 주소마다 한 시간에 정한 수까지 받고, 넘으면 TooManyRequests 와 기다릴 시간(Retry-After)을 준다. 로그인은 막지 않는다.
    [Fact]
    public async Task GuestSignUp_IsLimitedPerAddress()
    {
        HttpClient http = _server.With(server: options => options.GuestSignUpsPerAddressPerHour = 2, remoteAddress: Address).CreateClient();
        var request = new GuestSignUpRequest { Nickname = "홍길동" };
        GuestSignUpResponse first = await ReadAsync<GuestSignUpResponse>(await PostAsync(http, ProtocolInfo.GuestSignUpPath, request), HttpStatusCode.OK);
        await ReadAsync<GuestSignUpResponse>(await PostAsync(http, ProtocolInfo.GuestSignUpPath, request), HttpStatusCode.OK);

        using HttpResponseMessage refused = await PostAsync(http, ProtocolInfo.GuestSignUpPath, request);

        await AssertFailureAsync(refused, AccountErrors.TooManyRequests);
        Assert.True(int.Parse(Assert.Single(refused.Headers.GetValues("Retry-After"))) > 0);
        Assert.True(refused.Headers.CacheControl?.NoStore);
        await ReadAsync<LoginResponse>(await PostAsync(http, ProtocolInfo.GuestLoginPath, new GuestLoginRequest { GuestKey = first.GuestKey }), HttpStatusCode.OK);
    }

    // 웹 빌드가 다른 주소에서 부를 수 있게 계정 경로에 CORS 를 연다(미리 묻는 요청에 Authorization, Content-Type 헤더 허용).
    [Fact]
    public async Task AccountPaths_AllowCrossOriginCalls()
    {
        HttpClient http = _server.CreateClient();
        foreach ((string path, string method, string headers) in new[]
        {
            (ProtocolInfo.GuestSignUpPath, "POST", "content-type"),
            (ProtocolInfo.NicknamePath, "PUT", "authorization,content-type"),
        })
        {
            using var preflight = new HttpRequestMessage(HttpMethod.Options, "/" + path);
            preflight.Headers.Add("Origin", "https://example.github.io");
            preflight.Headers.Add("Access-Control-Request-Method", method);
            preflight.Headers.Add("Access-Control-Request-Headers", headers);
            using HttpResponseMessage response = await http.SendAsync(preflight);

            Assert.True(response.IsSuccessStatusCode, $"{path}: {response.StatusCode}");
            Assert.Equal("*", Assert.Single(response.Headers.GetValues("Access-Control-Allow-Origin")));
            Assert.Contains(method, Assert.Single(response.Headers.GetValues("Access-Control-Allow-Methods")));
        }

        using var get = new HttpRequestMessage(HttpMethod.Get, "/" + ProtocolInfo.ProfilePath);
        get.Headers.Add("Origin", "https://example.github.io");
        using HttpResponseMessage unauthorized = await http.SendAsync(get);
        Assert.Equal("*", Assert.Single(unauthorized.Headers.GetValues("Access-Control-Allow-Origin")));
    }

    // 속도 제한 값이 1 보다 작으면 서버가 시작하지 않는다.
    [Fact]
    public void ZeroSignUpLimit_StopsTheServer()
    {
        WebApplicationFactory<Program> server = _server.With(server: options => options.GuestSignUpsPerAddressPerHour = 0);

        Exception error = Assert.ThrowsAny<Exception>(() => server.CreateClient());
        Assert.Contains("GuestSignUpsPerAddressPerHour", error.ToString());
    }

    private static (string, string) Of(AccountProfile profile) => (profile.PlayerId, profile.Nickname);

    private static Task<HttpResponseMessage> PostAsync(HttpClient http, string path, object body) => PostTextAsync(http, path, ProtocolJson.EncodeBody(body));

    private static Task<HttpResponseMessage> PostTextAsync(HttpClient http, string path, string body) =>
        http.PostAsync("/" + path, new StringContent(body, Encoding.UTF8, "application/json"));

    /// <summary>accessToken 이 있으면 Authorization: Bearer 로 보낸다.</summary>
    private static Task<HttpResponseMessage> SendAsync(HttpClient http, HttpMethod method, string path, string? accessToken, object? body = null)
    {
        var request = new HttpRequestMessage(method, "/" + path);
        if (accessToken != null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        if (body != null)
            request.Content = new StringContent(ProtocolJson.EncodeBody(body), Encoding.UTF8, "application/json");
        return http.SendAsync(request);
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, HttpStatusCode status) where T : class
    {
        string body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"{response.StatusCode}: {body}");
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        return ProtocolJson.DecodeBody<T>(body)!;
    }

    /// <summary>실패 응답이 그 코드와 코드의 HTTP 상태인지.</summary>
    private static async Task AssertFailureAsync(HttpResponseMessage response, string code)
    {
        using (response)
        {
            string body = await response.Content.ReadAsStringAsync();
            Assert.True((int)response.StatusCode == AccountErrors.StatusOf(code), $"{code}: {(int)response.StatusCode} {body}");
            Assert.Equal(code, JsonDocument.Parse(body).RootElement.GetProperty("Code").GetString());
        }
    }
}
