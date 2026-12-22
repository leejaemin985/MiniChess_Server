using System.Globalization;
using System.Net;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using MiniChess.Protocol;
using MiniChess.Protocol.Accounts;
using MiniChess.Server.Game;
using MiniChess.Server.Lobby;
using MiniChess.Server.Users;

namespace MiniChess.Server.Accounts;

/// <summary>
/// 계정 HTTP API(Protocol 의 Accounts, 경로는 ProtocolInfo): 아이디/비밀번호 계정 만들기와 로그인, 게스트 계정 만들기와 게스트 키로 로그인,
/// 내 계정, 닉네임 바꾸기. 계정 일은 IAccounts 가 한다.
///   - 본문은 봉투 없는 JSON(ProtocolJson.EncodeBody, DecodeBody)이다. 실패는 HTTP 상태와 AccountFailure(AccountErrors 코드)이고, 화면 문구는 클라이언트가 정한다.
///   - 아이디는 다듬은 뒤(LoginIds.Normalize) 검사한다. 비밀번호는 받은 그대로 쓴다. 로그인 실패는 없는 아이디와 틀린 비밀번호를 구분하지 않는다(WrongCredentials).
///   - 한 계정은 한 곳에서만 로그인한다. 로그인하면 IAccounts 가 그 계정의 앞 접속 토큰을 무효로 하고, 여기서 그 계정이 대기방에 붙어 있던 연결과
///     경기 연결을 닫는다(Matchmaker.SignOut, GameHost.SignOut). 진행 중인 경기가 남았으면 답에 다시 들어갈 수 있는 남은 시간(RejoinSecondsLeft)을 싣는다.
///   - 내 계정 API 는 헤더 Authorization: Bearer 접속 토큰으로 계정을 찾는다. 없거나 맞지 않거나 만료됐으면 LoginRequired,
///     다른 곳에서 로그인해 무효가 된 토큰이면 LoggedInElsewhere 다.
///   - 요청과 답에 비밀 값(비밀번호, 게스트 키, 접속 토큰)이 실리므로 모든 답을 캐시하지 않게 한다(no-store).
///     비밀 값과 로그인에 실패한 아이디(비밀번호를 잘못 넣었을 수 있다)는 로그에 남기지 않는다(계정은 닉네임#PlayerId 로 남긴다).
///   - 처리 중 예외(DB 연결 실패 등)는 로그에 남기고 본문 없는 500 으로 답한다(예외 내용을 밖에 보이지 않게).
///   - 웹 빌드가 다른 주소(페이지 주소)에서 부르므로 이 경로들에만 CORS 를 연다(Authorization, Content-Type 헤더).
///   - 주소(IP)별 속도 제한: 계정 만들기(두 수단을 합쳐)는 한 시간에 ServerOptions.SignUpsPerAddressPerHour 개,
///     아이디/비밀번호 로그인은 1분에 ServerOptions.PasswordLoginsPerAddressPerMinute 번까지 받는다. 넘으면 TooManyRequests 와 Retry-After(초).
/// DB 를 기다리는 동안 대기방과 세션의 잠금을 잡지 않는다(로그인을 마친 뒤 앞 로그인의 연결을 닫을 때만 대기방 잠금, 세션 잠금을 차례로 잠깐 잡는다).
/// </summary>
public static class AccountEndpoints
{
    private const string Cors = "Accounts";
    private const string SignUpLimit = "SignUp";
    private const string PasswordLoginLimit = "PasswordLogin";
    private const string BearerScheme = "Bearer ";

    /// <summary>요청 본문의 최대 길이(글자). 계정 요청은 짧으므로 이보다 길면 끝까지 읽지 않고 InvalidRequest 로 답한다.</summary>
    private const int MaxBodyChars = 4096;

    /// <summary>CORS 정책과 계정 만들기, 아이디/비밀번호 로그인의 주소별 속도 제한을 등록한다.</summary>
    public static void AddServices(IServiceCollection services)
    {
        services.AddCors(options => options.AddPolicy(Cors, policy => policy.AllowAnyOrigin().WithMethods("GET", "POST", "PUT").WithHeaders("Authorization", "Content-Type")));
        services.AddRateLimiter(options =>
        {
            options.AddPolicy(SignUpLimit, context => PerAddress(context, server => server.SignUpsPerAddressPerHour, TimeSpan.FromHours(1)));
            options.AddPolicy(PasswordLoginLimit, context => PerAddress(context, server => server.PasswordLoginsPerAddressPerMinute, TimeSpan.FromMinutes(1)));
            options.OnRejected = async (rejected, cancellation) =>
            {
                HttpContext context = rejected.HttpContext;
                if (rejected.Lease.TryGetMetadata(MetadataName.RetryAfter, out TimeSpan retryAfter))
                    context.Response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
                context.Response.Headers.CacheControl = "no-store";
                Logger(context).LogWarning("Account request {Path} refused for {Address}: too many requests", context.Request.Path, AddressOf(context));
                await Failure(AccountErrors.TooManyRequests).ExecuteAsync(context);
            };
        });
    }

    /// <summary>여섯 끝점을 연결한다. 속도 제한 값이 1 보다 작으면 서버가 시작하지 않는다.</summary>
    public static void Map(WebApplication app)
    {
        ServerOptions server = app.Services.GetRequiredService<ServerOptions>();
        RequireAtLeastOne(nameof(ServerOptions.SignUpsPerAddressPerHour), server.SignUpsPerAddressPerHour);
        RequireAtLeastOne(nameof(ServerOptions.PasswordLoginsPerAddressPerMinute), server.PasswordLoginsPerAddressPerMinute);

        RouteGroupBuilder accounts = app.MapGroup("/").RequireCors(Cors).AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            try
            {
                return await next(context);
            }
            catch (Exception exception) when (!context.HttpContext.RequestAborted.IsCancellationRequested)
            {
                Logger(context.HttpContext).LogError(exception, "Account request {Path} failed", context.HttpContext.Request.Path);
                return Results.StatusCode(StatusCodes.Status500InternalServerError);
            }
        });

        accounts.MapPost(ProtocolInfo.PasswordSignUpPath, PasswordSignUpAsync).RequireRateLimiting(SignUpLimit);
        accounts.MapPost(ProtocolInfo.PasswordLoginPath, PasswordLogInAsync).RequireRateLimiting(PasswordLoginLimit);
        accounts.MapPost(ProtocolInfo.GuestSignUpPath, GuestSignUpAsync).RequireRateLimiting(SignUpLimit);
        accounts.MapPost(ProtocolInfo.GuestLoginPath, GuestLogInAsync);
        accounts.MapGet(ProtocolInfo.ProfilePath, ProfileAsync);
        accounts.MapPut(ProtocolInfo.NicknamePath, ChangeNicknameAsync);
    }

    /// <summary>아이디/비밀번호 계정을 만들고 로그인까지 한 결과를 준다(첫 닉네임은 아이디). 다른 계정이 쓰는 아이디면 LoginIdTaken 이다.</summary>
    private static async Task<IResult> PasswordSignUpAsync(HttpContext context, IAccounts accounts, CancellationToken cancellation)
    {
        PasswordSignUpRequest? request = await ReadAsync<PasswordSignUpRequest>(context.Request, cancellation);
        if (request?.LoginId == null || request.Password == null)
            return Failure(AccountErrors.InvalidRequest);
        string? loginId = LoginIds.Normalize(request.LoginId);
        if (!LoginIds.IsValid(loginId))
            return Failure(AccountErrors.InvalidLoginId);
        if (!Passwords.IsValid(request.Password))
            return Failure(AccountErrors.InvalidPassword);

        AccessGrant? grant = await accounts.CreateWithPasswordAsync(loginId!, request.Password, cancellation);
        if (grant == null)
            return Failure(AccountErrors.LoginIdTaken);

        Logger(context).LogInformation("Account {Account} created with a password from {Address}", grant.Account, AddressOf(context));
        return Body(Login(grant));
    }

    /// <summary>아이디/비밀번호로 로그인해 새 접속 토큰을 준다. 없는 아이디거나 비밀번호가 틀리면 WrongCredentials 다. 그 계정의 앞 로그인은 끊긴다.</summary>
    private static async Task<IResult> PasswordLogInAsync(HttpContext context, IAccounts accounts, Matchmaker rooms, GameHost games, CancellationToken cancellation)
    {
        PasswordLoginRequest? request = await ReadAsync<PasswordLoginRequest>(context.Request, cancellation);
        if (request?.LoginId == null || request.Password == null)
            return Failure(AccountErrors.InvalidRequest);

        AccessGrant? grant = await accounts.LogInWithPasswordAsync(LoginIds.Normalize(request.LoginId), request.Password, cancellation);
        if (grant == null)
        {
            Logger(context).LogInformation("Password login failed from {Address}", AddressOf(context));
            return Failure(AccountErrors.WrongCredentials);
        }

        Logger(context).LogInformation("{Account} logged in with a password", grant.Account);
        return Body(Login(grant, SignOutElsewhere(context, grant.Account, rooms, games)));
    }

    /// <summary>게스트 계정을 만들고 로그인까지 한 결과(게스트 키 포함)를 준다. 닉네임은 꼭 있어야 한다.</summary>
    private static async Task<IResult> GuestSignUpAsync(HttpContext context, IAccounts accounts, CancellationToken cancellation)
    {
        GuestSignUpRequest? request = await ReadAsync<GuestSignUpRequest>(context.Request, cancellation);
        if (request?.Nickname == null)
            return Failure(AccountErrors.InvalidRequest);
        string? nickname = Nicknames.Normalize(request.Nickname);
        if (!Nicknames.IsValid(nickname))
            return Failure(AccountErrors.InvalidNickname);

        GuestSignUp signUp = await accounts.CreateGuestAsync(nickname!, cancellation);
        Logger(context).LogInformation("Guest account {Account} created from {Address}", signUp.Account, AddressOf(context));
        return Body(new GuestSignUpResponse
        {
            PlayerId = signUp.Account.PlayerId, Nickname = signUp.Account.Nickname,
            AccessToken = signUp.Login.AccessToken, ExpiresInSeconds = Seconds(signUp.Login.ExpiresIn), GuestKey = signUp.GuestKey,
        });
    }

    /// <summary>게스트 키로 로그인해 새 접속 토큰을 준다. 키에 맞는 계정이 없으면 UnknownGuestKey 다. 그 계정의 앞 로그인은 끊긴다.</summary>
    private static async Task<IResult> GuestLogInAsync(HttpContext context, IAccounts accounts, Matchmaker rooms, GameHost games, CancellationToken cancellation)
    {
        GuestLoginRequest? request = await ReadAsync<GuestLoginRequest>(context.Request, cancellation);
        if (request?.GuestKey == null)
            return Failure(AccountErrors.InvalidRequest);

        AccessGrant? grant = await accounts.LogInGuestAsync(request.GuestKey, cancellation);
        if (grant == null)
            return Failure(AccountErrors.UnknownGuestKey);

        Logger(context).LogInformation("{Account} logged in with a guest key", grant.Account);
        return Body(Login(grant, SignOutElsewhere(context, grant.Account, rooms, games)));
    }

    /// <summary>
    /// 그 계정의 앞 로그인을 대기방과 경기에서 내보낸다(Matchmaker.SignOut, GameHost.SignOut). 진행 중인 경기가 남았으면
    /// 그 경기에 다시 들어갈 수 있는 남은 시간, 없으면 null. 두 잠금을 따로 잡는다(대기방 잠금 안에서 세션을 부르지 않는다).
    /// </summary>
    private static TimeSpan? SignOutElsewhere(HttpContext context, AccountInfo account, Matchmaker rooms, GameHost games)
    {
        rooms.SignOut(account.PlayerId);
        TimeSpan? rejoin = games.SignOut(account.PlayerId);
        if (rejoin is { } left)
            Logger(context).LogInformation("{Account} has a match in progress; {Seconds}s left to rejoin", account, Seconds(left));
        return rejoin;
    }

    private static async Task<IResult> ProfileAsync(HttpContext context, IAccounts accounts, CancellationToken cancellation)
    {
        AccessTokenCheck check = await accounts.CheckAccessTokenAsync(BearerToken(context.Request), cancellation);
        return check.Account is { } account ? Body(Profile(account)) : Failure(Unusable(check));
    }

    private static async Task<IResult> ChangeNicknameAsync(HttpContext context, IAccounts accounts, CancellationToken cancellation)
    {
        AccessTokenCheck check = await accounts.CheckAccessTokenAsync(BearerToken(context.Request), cancellation);
        if (check.Account is not { } account)
            return Failure(Unusable(check));

        NicknameChangeRequest? request = await ReadAsync<NicknameChangeRequest>(context.Request, cancellation);
        if (request?.Nickname == null)
            return Failure(AccountErrors.InvalidRequest);
        string? nickname = Nicknames.Normalize(request.Nickname);
        if (!Nicknames.IsValid(nickname))
            return Failure(AccountErrors.InvalidNickname);

        AccountInfo? changed = await accounts.ChangeNicknameAsync(account.Id, nickname!, cancellation);
        if (changed == null)
            return Failure(AccountErrors.LoginRequired);

        Logger(context).LogInformation("{Account} renamed to {Nickname}", account, changed.Nickname);
        return Body(Profile(changed));
    }

    /// <summary>쓸 수 없는 접속 토큰의 실패 코드: 다른 곳에서 로그인해 무효가 됐으면 LoggedInElsewhere, 아니면 LoginRequired.</summary>
    private static string Unusable(AccessTokenCheck check) =>
        check.Status == AccessTokenStatus.LoggedInElsewhere ? AccountErrors.LoggedInElsewhere : AccountErrors.LoginRequired;

    private static AccountProfile Profile(AccountInfo account) => new() { PlayerId = account.PlayerId, Nickname = account.Nickname };

    /// <summary>로그인의 답. rejoin: 진행 중인 경기에 다시 들어갈 수 있는 남은 시간(없으면 null).</summary>
    private static LoginResponse Login(AccessGrant grant, TimeSpan? rejoin = null) => new()
    {
        PlayerId = grant.Account.PlayerId, Nickname = grant.Account.Nickname, AccessToken = grant.AccessToken, ExpiresInSeconds = Seconds(grant.ExpiresIn),
        RejoinSecondsLeft = rejoin is { } left ? Seconds(left) : null,
    };

    /// <summary>요청한 주소마다 window 동안 limit(ServerOptions 의 값) 번까지 받는 고정 창 제한. 기다리는 줄은 두지 않는다.</summary>
    private static RateLimitPartition<string> PerAddress(HttpContext context, Func<ServerOptions, int> limit, TimeSpan window) =>
        RateLimitPartition.GetFixedWindowLimiter(
            AddressOf(context),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = limit(context.RequestServices.GetRequiredService<ServerOptions>()),
                Window = window,
                QueueLimit = 0,
            });

    private static void RequireAtLeastOne(string setting, int value)
    {
        if (value < 1)
            throw new InvalidOperationException($"MiniChess:Server:{setting} 는 1 이상이어야 한다(지금 {value})");
    }

    /// <summary>Authorization: Bearer 뒤의 접속 토큰. 헤더가 없거나 다른 방식이면 null.</summary>
    private static string? BearerToken(HttpRequest request)
    {
        string? header = request.Headers.Authorization;
        return header != null && header.StartsWith(BearerScheme, StringComparison.OrdinalIgnoreCase) ? header[BearerScheme.Length..].Trim() : null;
    }

    /// <summary>본문을 T 로 읽는다. 너무 길거나 JSON 객체가 아니면 null.</summary>
    private static async Task<T?> ReadAsync<T>(HttpRequest request, CancellationToken cancellation) where T : class
    {
        using var reader = new StreamReader(request.Body, Encoding.UTF8);
        var buffer = new char[MaxBodyChars + 1];
        int read = await reader.ReadBlockAsync(buffer.AsMemory(), cancellation);
        return read > MaxBodyChars ? null : ProtocolJson.DecodeBody<T>(new string(buffer, 0, read));
    }

    private static IResult Body(object body) => Results.Text(ProtocolJson.EncodeBody(body), "application/json", Encoding.UTF8);

    private static IResult Failure(string code) =>
        Results.Text(ProtocolJson.EncodeBody(new AccountFailure { Code = code }), "application/json", Encoding.UTF8, AccountErrors.StatusOf(code));

    private static int Seconds(TimeSpan span) => (int)Math.Clamp(span.TotalSeconds, 0, int.MaxValue);

    /// <summary>요청한 쪽의 주소(프록시 뒤면 X-Forwarded-For 의 주소). 모르면 "unknown" 하나로 묶는다.</summary>
    private static string AddressOf(HttpContext context)
    {
        IPAddress? address = context.Connection.RemoteIpAddress;
        if (address == null)
            return "unknown";
        return (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();
    }

    private static ILogger Logger(HttpContext context) =>
        context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(AccountEndpoints).FullName!);
}
