using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using MiniChess.Core.Common;
using MiniChess.Protocol;
using MiniChess.Protocol.Accounts;
using MiniChess.Protocol.Connection;
using MiniChess.Server.Game;
using MiniChess.Server.Tests.Support;
using static MiniChess.Server.Tests.Support.MatchSteps;

namespace MiniChess.Server.Tests;

/// <summary>
/// 계정 HTTP API(AccountEndpoints): 아이디/비밀번호와 게스트의 계정 만들기와 로그인, 내 계정, 닉네임 바꾸기, 실패 코드와 HTTP 상태, 주소별 속도 제한, CORS, 캐시 금지.
/// 계정은 메모리 가짜(FakeAccounts)다. 해시 저장, 만료 같은 실제 규칙은 MiniChess.Server.Users.Tests 가 본다.
/// 가짜 계정 목록은 테스트 서버끼리 같이 쓰므로 테스트마다 다른 아이디를 쓴다.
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

    // 아이디/비밀번호 계정을 만들면 바로 로그인된다(아이디는 다듬어 소문자로, 첫 닉네임은 아이디). 대소문자만 다른 아이디로도 로그인하고,
    // 같은 계정의 새 토큰으로 내 계정을 보고 대기방에 들어간다. 답은 캐시하지 않게 한다.
    [Fact]
    public async Task PasswordSignUp_ThenLogIn_AndUseTheTokenForTheProfileAndTheLobby()
    {
        HttpClient http = _server.CreateClient();

        using HttpResponseMessage created = await PostAsync(http, ProtocolInfo.PasswordSignUpPath, new PasswordSignUpRequest { LoginId = " Hong12 ", Password = "secret pass" });
        LoginResponse signUp = await ReadAsync<LoginResponse>(created, HttpStatusCode.OK);
        Assert.Equal("hong12", signUp.Nickname);
        Assert.Equal(PlayerIds.Length, signUp.PlayerId.Length);
        Assert.Equal((int)FakeAccounts.Lifetime.TotalSeconds, signUp.ExpiresInSeconds);
        Assert.True(created.Headers.CacheControl?.NoStore);

        using HttpResponseMessage loggedIn = await PostAsync(http, ProtocolInfo.PasswordLoginPath, new PasswordLoginRequest { LoginId = "HONG12", Password = "secret pass" });
        LoginResponse login = await ReadAsync<LoginResponse>(loggedIn, HttpStatusCode.OK);
        Assert.Equal((signUp.PlayerId, "hong12"), (login.PlayerId, login.Nickname));
        Assert.NotEqual(signUp.AccessToken, login.AccessToken);
        Assert.True(loggedIn.Headers.CacheControl?.NoStore);

        using HttpResponseMessage me = await SendAsync(http, HttpMethod.Get, ProtocolInfo.ProfilePath, login.AccessToken);
        Assert.Equal((signUp.PlayerId, "hong12"), Of(await ReadAsync<AccountProfile>(me, HttpStatusCode.OK)));

        await using TestClient lobby = await TestClient.ConnectAsync(_server);
        await lobby.SendAsync(Join(MatchMode.CreateRoom, accessToken: login.AccessToken));
        Assert.Equal(signUp.PlayerId, MyPlayerId(await lobby.NextAsync("RoomState")));
    }

    // 아이디/비밀번호의 실패: 값이 빠진 본문, 규칙에 맞지 않는 아이디나 비밀번호, 이미 쓰는 아이디(대소문자만 달라도), 틀린 비밀번호, 없는 아이디.
    // 틀린 비밀번호와 없는 아이디는 같은 코드다.
    [Fact]
    public async Task PasswordFailures_ComeWithAStatusAndACode()
    {
        HttpClient http = _server.CreateClient();
        await ReadAsync<LoginResponse>(await PostAsync(http, ProtocolInfo.PasswordSignUpPath, new PasswordSignUpRequest { LoginId = "taken01", Password = "password1" }), HttpStatusCode.OK);

        await AssertFailureAsync(await PostTextAsync(http, ProtocolInfo.PasswordSignUpPath, "{\"LoginId\":\"someone\"}"), AccountErrors.InvalidRequest);
        await AssertFailureAsync(await PostAsync(http, ProtocolInfo.PasswordSignUpPath, new PasswordSignUpRequest { LoginId = "abc", Password = "password1" }), AccountErrors.InvalidLoginId);
        await AssertFailureAsync(await PostAsync(http, ProtocolInfo.PasswordSignUpPath, new PasswordSignUpRequest { LoginId = "홍길동님", Password = "password1" }), AccountErrors.InvalidLoginId);
        await AssertFailureAsync(await PostAsync(http, ProtocolInfo.PasswordSignUpPath, new PasswordSignUpRequest { LoginId = "someone", Password = "short" }), AccountErrors.InvalidPassword);
        await AssertFailureAsync(await PostAsync(http, ProtocolInfo.PasswordSignUpPath, new PasswordSignUpRequest { LoginId = "TAKEN01", Password = "password2" }), AccountErrors.LoginIdTaken);

        await AssertFailureAsync(await PostTextAsync(http, ProtocolInfo.PasswordLoginPath, "{\"Password\":\"password1\"}"), AccountErrors.InvalidRequest);
        await AssertFailureAsync(await PostAsync(http, ProtocolInfo.PasswordLoginPath, new PasswordLoginRequest { LoginId = "taken01", Password = "password2" }), AccountErrors.WrongCredentials);
        await AssertFailureAsync(await PostAsync(http, ProtocolInfo.PasswordLoginPath, new PasswordLoginRequest { LoginId = "nobody01", Password = "password1" }), AccountErrors.WrongCredentials);
    }

    // 아이디/비밀번호 로그인은 주소마다 1분에 정한 수까지 받는다(성공도 센다). 넘으면 맞는 비밀번호여도 TooManyRequests 와 Retry-After 다.
    [Fact]
    public async Task PasswordLogin_IsLimitedPerAddress()
    {
        HttpClient http = _server.With(server: options => options.PasswordLoginsPerAddressPerMinute = 2, remoteAddress: Address).CreateClient();
        await ReadAsync<LoginResponse>(await PostAsync(http, ProtocolInfo.PasswordSignUpPath, new PasswordSignUpRequest { LoginId = "limited01", Password = "password1" }), HttpStatusCode.OK);
        await AssertFailureAsync(await PostAsync(http, ProtocolInfo.PasswordLoginPath, new PasswordLoginRequest { LoginId = "limited01", Password = "wrong pass" }), AccountErrors.WrongCredentials);
        await ReadAsync<LoginResponse>(await PostAsync(http, ProtocolInfo.PasswordLoginPath, new PasswordLoginRequest { LoginId = "limited01", Password = "password1" }), HttpStatusCode.OK);

        using HttpResponseMessage refused = await PostAsync(http, ProtocolInfo.PasswordLoginPath, new PasswordLoginRequest { LoginId = "limited01", Password = "password1" });

        await AssertFailureAsync(refused, AccountErrors.TooManyRequests);
        Assert.True(int.Parse(Assert.Single(refused.Headers.GetValues("Retry-After"))) > 0);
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

    // 한 계정은 한 곳에서만: 같은 계정으로 다시 로그인하면 대기방에 있던 앞 로그인의 연결은 LoggedInElsewhere 를 받고 닫히며 자리가 빈다(같은 방의 상대는 그대로).
    // 앞 토큰으로는 내 계정도 대기방 참가도 LoggedInElsewhere 이고, 새 토큰으로는 그 방에 다시 들어간다.
    [Fact]
    public async Task LoggingInAgain_SignsTheEarlierLoginOutOfItsRoom_AndRefusesItsToken()
    {
        HttpClient http = _server.CreateClient();
        GuestSignUpResponse signUp = await ReadAsync<GuestSignUpResponse>(await PostAsync(http, ProtocolInfo.GuestSignUpPath, new GuestSignUpRequest { Nickname = "앞기기" }), HttpStatusCode.OK);
        await using TestClient first = await TestClient.ConnectAsync(_server);
        await using TestClient opponent = await TestClient.ConnectAsync(_server);
        (JsonElement room, _) = await EnterOneRoomAsync(first, opponent, Join(accessToken: signUp.AccessToken));
        string roomId = room.GetProperty("RoomId").GetString()!;

        LoginResponse login = await ReadAsync<LoginResponse>(await PostAsync(http, ProtocolInfo.GuestLoginPath, new GuestLoginRequest { GuestKey = signUp.GuestKey }), HttpStatusCode.OK);

        Assert.Equal(ConnectionErrors.LoggedInElsewhere, await first.NextErrorAsync());
        await first.WaitClosedAsync();
        Assert.Single((await opponent.NextAsync("RoomState")).GetProperty("Members").EnumerateArray());

        await AssertFailureAsync(await SendAsync(http, HttpMethod.Get, ProtocolInfo.ProfilePath, signUp.AccessToken), AccountErrors.LoggedInElsewhere);
        await using (TestClient stale = await TestClient.ConnectAsync(_server))
        {
            await stale.SendAsync(Join(MatchMode.JoinRoom, roomId, accessToken: signUp.AccessToken));
            Assert.Equal(ConnectionErrors.LoggedInElsewhere, await stale.NextErrorAsync());
        }

        await using TestClient again = await TestClient.ConnectAsync(_server);
        await again.SendAsync(Join(MatchMode.JoinRoom, roomId, accessToken: login.AccessToken));
        Assert.Equal(signUp.PlayerId, MyPlayerId(await again.NextAsync("RoomState")));
        Assert.Null(login.RejoinSecondsLeft);
    }

    // 경기 중에 같은 계정으로 로그인하면 앞 기기의 경기 연결은 LoggedInElsewhere 로 닫히고, 상대에게는 끊김으로 보인다.
    // 로그인의 답에는 다시 들어갈 수 있는 남은 시간이 실리고, 새 로그인은 경기 다시 들어가기로 같은 방(같은 방 토큰)과 그 좌석을 받아 지금 상태부터 이어서 한다.
    [Fact]
    public async Task LoggingInDuringAMatch_HandsTheMatchToTheNewLogin()
    {
        HttpClient http = _server.CreateClient();
        GuestSignUpResponse signUp = await ReadAsync<GuestSignUpResponse>(await PostAsync(http, ProtocolInfo.GuestSignUpPath, new GuestSignUpRequest { Nickname = "경기중" }), HttpStatusCode.OK);
        Assert.Null(signUp.RejoinSecondsLeft);
        await using TestClient lobby = await TestClient.ConnectAsync(_server);
        await using TestClient opponentLobby = await TestClient.ConnectAsync(_server);
        (JsonElement room, _) = await EnterOneRoomAsync(lobby, opponentLobby, Join(accessToken: signUp.AccessToken));
        await ReadyBothAsync(lobby, opponentLobby);
        await using TestClient game = await EnterAssignedGameAsync(_server, lobby);
        await using TestClient opponent = await EnterAssignedGameAsync(_server, opponentLobby);
        await game.NextAsync("MatchStarted");
        await opponent.NextAsync("MatchStarted");

        LoginResponse login = await ReadAsync<LoginResponse>(await PostAsync(http, ProtocolInfo.GuestLoginPath, new GuestLoginRequest { GuestKey = signUp.GuestKey }), HttpStatusCode.OK);

        Assert.Equal(ConnectionErrors.LoggedInElsewhere, await game.NextErrorAsync());
        await game.WaitClosedAsync();
        Assert.False((await opponent.NextAsync("OpponentConnection")).GetProperty("Connected").GetBoolean());
        Assert.InRange(login.RejoinSecondsLeft ?? -1, 1, (int)new GameSessionOptions().ReconnectGrace.TotalSeconds);

        await using TestClient newLobby = await TestClient.ConnectAsync(_server);
        await newLobby.SendAsync(Join(MatchMode.Rejoin, accessToken: login.AccessToken));
        Assert.Equal(room.GetProperty("RoomToken").GetString(), (await newLobby.NextAsync("RoomState")).GetProperty("RoomToken").GetString());
        await using TestClient newGame = await EnterAssignedGameAsync(_server, newLobby);
        Assert.Equal(nameof(Team.Player1), (await newGame.NextAsync("MatchStarted")).GetProperty("YourTeam").GetString());
        Assert.True((await opponent.NextAsync("OpponentConnection")).GetProperty("Connected").GetBoolean());
    }

    // 계정 만들기는 아이디/비밀번호와 게스트를 합쳐 주소마다 한 시간에 정한 수까지 받고, 넘으면 TooManyRequests 와 기다릴 시간(Retry-After)을 준다.
    // 게스트 로그인은 막지 않는다.
    [Fact]
    public async Task SignUps_OfBothKinds_AreLimitedTogetherPerAddress()
    {
        HttpClient http = _server.With(server: options => options.SignUpsPerAddressPerHour = 2, remoteAddress: Address).CreateClient();
        GuestSignUpResponse guest = await ReadAsync<GuestSignUpResponse>(await PostAsync(http, ProtocolInfo.GuestSignUpPath, new GuestSignUpRequest { Nickname = "홍길동" }), HttpStatusCode.OK);
        await ReadAsync<LoginResponse>(await PostAsync(http, ProtocolInfo.PasswordSignUpPath, new PasswordSignUpRequest { LoginId = "signup01", Password = "password1" }), HttpStatusCode.OK);

        using HttpResponseMessage refused = await PostAsync(http, ProtocolInfo.PasswordSignUpPath, new PasswordSignUpRequest { LoginId = "signup02", Password = "password1" });

        await AssertFailureAsync(refused, AccountErrors.TooManyRequests);
        Assert.True(int.Parse(Assert.Single(refused.Headers.GetValues("Retry-After"))) > 0);
        Assert.True(refused.Headers.CacheControl?.NoStore);
        await AssertFailureAsync(await PostAsync(http, ProtocolInfo.GuestSignUpPath, new GuestSignUpRequest { Nickname = "홍길동" }), AccountErrors.TooManyRequests);
        await ReadAsync<LoginResponse>(await PostAsync(http, ProtocolInfo.GuestLoginPath, new GuestLoginRequest { GuestKey = guest.GuestKey }), HttpStatusCode.OK);
    }

    // 웹 빌드가 다른 주소에서 부를 수 있게 계정 경로에 CORS 를 연다(미리 묻는 요청에 Authorization, Content-Type 헤더 허용).
    [Fact]
    public async Task AccountPaths_AllowCrossOriginCalls()
    {
        HttpClient http = _server.CreateClient();
        foreach ((string path, string method, string headers) in new[]
        {
            (ProtocolInfo.PasswordSignUpPath, "POST", "content-type"),
            (ProtocolInfo.PasswordLoginPath, "POST", "content-type"),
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
    public void ZeroRateLimits_StopTheServer()
    {
        WebApplicationFactory<Program> noSignUps = _server.With(server: options => options.SignUpsPerAddressPerHour = 0);
        WebApplicationFactory<Program> noLogins = _server.With(server: options => options.PasswordLoginsPerAddressPerMinute = 0);

        Assert.Contains(nameof(ServerOptions.SignUpsPerAddressPerHour), Assert.ThrowsAny<Exception>(() => noSignUps.CreateClient()).ToString());
        Assert.Contains(nameof(ServerOptions.PasswordLoginsPerAddressPerMinute), Assert.ThrowsAny<Exception>(() => noLogins.CreateClient()).ToString());
    }

    // 비밀번호 페퍼가 없거나 짧으면 서버가 시작하지 않는다(어디에 넣는지 알려 준다).
    [Theory]
    [InlineData("")]
    [InlineData("c2hvcnQ=")]
    [InlineData("not base64!")]
    public void MissingOrBadPepper_StopsTheServer(string pepper)
    {
        WebApplicationFactory<Program> server = _server.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["PasswordPeppers:1"] = pepper })));

        Assert.Contains("PasswordPeppers", Assert.ThrowsAny<Exception>(() => server.CreateClient()).ToString());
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
