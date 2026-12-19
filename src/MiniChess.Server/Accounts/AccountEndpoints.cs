using System.Globalization;
using System.Net;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using MiniChess.Protocol;
using MiniChess.Protocol.Accounts;
using MiniChess.Server.Users;

namespace MiniChess.Server.Accounts;

/// <summary>
/// 계정 HTTP API(Protocol 의 Accounts, 경로는 ProtocolInfo): 게스트 계정 만들기, 게스트 키로 로그인, 내 계정, 닉네임 바꾸기. 계정 일은 IAccounts 가 한다.
///   - 본문은 봉투 없는 JSON(ProtocolJson.EncodeBody, DecodeBody)이다. 실패는 HTTP 상태와 AccountFailure(AccountErrors 코드)이고, 화면 문구는 클라이언트가 정한다.
///   - 내 계정 API 는 헤더 Authorization: Bearer 접속 토큰으로 계정을 찾는다. 없거나 맞지 않거나 만료됐으면 LoginRequired 다.
///   - 답에 비밀 값(게스트 키, 접속 토큰)이 실리므로 모든 답을 캐시하지 않게 한다(no-store). 값은 로그에 남기지 않는다(계정은 닉네임#PlayerId 로 남긴다).
///   - 처리 중 예외(DB 연결 실패 등)는 로그에 남기고 본문 없는 500 으로 답한다(예외 내용을 밖에 보이지 않게).
///   - 웹 빌드가 다른 주소(페이지 주소)에서 부르므로 이 경로들에만 CORS 를 연다(Authorization, Content-Type 헤더).
///   - 게스트 계정 만들기는 주소(IP)별로 한 시간에 ServerOptions.GuestSignUpsPerAddressPerHour 개까지 받는다(남용 방지). 넘으면 TooManyRequests 와 Retry-After(초).
/// 대기방과 세션의 잠금을 잡지 않는다(DB 를 기다리는 일이다).
/// </summary>
public static class AccountEndpoints
{
    private const string Cors = "Accounts";
    private const string GuestSignUpLimit = "GuestSignUp";
    private const string BearerScheme = "Bearer ";

    /// <summary>요청 본문의 최대 길이(글자). 계정 요청은 짧으므로 이보다 길면 끝까지 읽지 않고 InvalidRequest 로 답한다.</summary>
    private const int MaxBodyChars = 4096;

    /// <summary>CORS 정책과 게스트 계정 만들기의 주소별 속도 제한을 등록한다.</summary>
    public static void AddServices(IServiceCollection services)
    {
        services.AddCors(options => options.AddPolicy(Cors, policy => policy.AllowAnyOrigin().WithMethods("GET", "POST", "PUT").WithHeaders("Authorization", "Content-Type")));
        services.AddRateLimiter(options =>
        {
            options.AddPolicy(GuestSignUpLimit, context => RateLimitPartition.GetFixedWindowLimiter(
                AddressOf(context),
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = context.RequestServices.GetRequiredService<ServerOptions>().GuestSignUpsPerAddressPerHour,
                    Window = TimeSpan.FromHours(1),
                    QueueLimit = 0,
                }));
            options.OnRejected = async (rejected, cancellation) =>
            {
                HttpContext context = rejected.HttpContext;
                if (rejected.Lease.TryGetMetadata(MetadataName.RetryAfter, out TimeSpan retryAfter))
                    context.Response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
                context.Response.Headers.CacheControl = "no-store";
                Logger(context).LogWarning("Guest sign-up refused for {Address}: too many requests", AddressOf(context));
                await Failure(AccountErrors.TooManyRequests).ExecuteAsync(context);
            };
        });
    }

    /// <summary>네 끝점을 연결한다. 속도 제한 값이 1 보다 작으면 서버가 시작하지 않는다.</summary>
    public static void Map(WebApplication app)
    {
        int perHour = app.Services.GetRequiredService<ServerOptions>().GuestSignUpsPerAddressPerHour;
        if (perHour < 1)
            throw new InvalidOperationException($"MiniChess:Server:GuestSignUpsPerAddressPerHour 는 1 이상이어야 한다(지금 {perHour})");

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

        accounts.MapPost(ProtocolInfo.GuestSignUpPath, SignUpAsync).RequireRateLimiting(GuestSignUpLimit);
        accounts.MapPost(ProtocolInfo.GuestLoginPath, LogInAsync);
        accounts.MapGet(ProtocolInfo.ProfilePath, ProfileAsync);
        accounts.MapPut(ProtocolInfo.NicknamePath, ChangeNicknameAsync);
    }

    /// <summary>게스트 계정을 만들고 로그인까지 한 결과(게스트 키 포함)를 준다. 닉네임은 꼭 있어야 한다.</summary>
    private static async Task<IResult> SignUpAsync(HttpContext context, IAccounts accounts, CancellationToken cancellation)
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

    /// <summary>게스트 키로 로그인해 새 접속 토큰을 준다. 키에 맞는 계정이 없으면 UnknownGuestKey 다.</summary>
    private static async Task<IResult> LogInAsync(HttpContext context, IAccounts accounts, CancellationToken cancellation)
    {
        GuestLoginRequest? request = await ReadAsync<GuestLoginRequest>(context.Request, cancellation);
        if (request?.GuestKey == null)
            return Failure(AccountErrors.InvalidRequest);

        AccessGrant? grant = await accounts.LogInGuestAsync(request.GuestKey, cancellation);
        if (grant == null)
            return Failure(AccountErrors.UnknownGuestKey);

        Logger(context).LogInformation("{Account} logged in", grant.Account);
        return Body(new LoginResponse
        {
            PlayerId = grant.Account.PlayerId, Nickname = grant.Account.Nickname, AccessToken = grant.AccessToken, ExpiresInSeconds = Seconds(grant.ExpiresIn),
        });
    }

    private static async Task<IResult> ProfileAsync(HttpContext context, IAccounts accounts, CancellationToken cancellation)
    {
        AccountInfo? account = await accounts.FindByAccessTokenAsync(BearerToken(context.Request), cancellation);
        return account == null ? Failure(AccountErrors.LoginRequired) : Body(Profile(account));
    }

    private static async Task<IResult> ChangeNicknameAsync(HttpContext context, IAccounts accounts, CancellationToken cancellation)
    {
        AccountInfo? account = await accounts.FindByAccessTokenAsync(BearerToken(context.Request), cancellation);
        if (account == null)
            return Failure(AccountErrors.LoginRequired);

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

    private static AccountProfile Profile(AccountInfo account) => new() { PlayerId = account.PlayerId, Nickname = account.Nickname };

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
