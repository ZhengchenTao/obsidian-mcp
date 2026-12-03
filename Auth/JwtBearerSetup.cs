using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using ObsidianMcp.Config;
using ObsidianMcp.Endpoints;
using System.Text;

namespace ObsidianMcp.Auth;

public static class JwtBearerSetup
{
    private static readonly TimeSpan OidcRequestTimeout = TimeSpan.FromSeconds(3);
    private static readonly JsonWebTokenHandler JwtReader = new();

    /// <summary>
    /// 配置 JWT Bearer 认证。根据 JwtOptions.Algorithm 选择：
    /// <list type="bullet">
    ///   <item><c>HS256</c>：与 AS 共享对称密钥（Current + Previous 双密钥用于轮换）。</item>
    ///   <item><c>RS256</c>：委托 ASP.NET Core 通过 OIDC discovery 拉 JWKS，
    ///     自动刷新公钥（默认 24h），AS 端密钥轮换无需重启本服务。</item>
    /// </list>
    /// </summary>
    public static IServiceCollection AddObsidianJwtBearer(
        this IServiceCollection services,
        JwtOptions opts)
    {
        var algorithm = (opts.Algorithm ?? "HS256").Trim().ToUpperInvariant();

        services
            .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                // 关闭默认的入站 claim type 映射，否则 "sub"/"scope" 会被改写成
                // ClaimTypes.NameIdentifier 之类的长 URI，下游 FindFirst("sub") 取不到。
                options.MapInboundClaims = false;
                options.IncludeErrorDetails = false;
                options.Events = new JwtBearerEvents { OnChallenge = WriteChallengeAsync };

                var tvp = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = opts.Issuer,

                    ValidateAudience = true,
                    ValidAudience = opts.Audience,

                    ValidateIssuerSigningKey = true,
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.FromMinutes(2),

                    NameClaimType = "sub",
                };

                if (algorithm == "RS256")
                {
                    if (string.IsNullOrWhiteSpace(opts.Issuer))
                        throw new InvalidOperationException(
                            "Jwt:Issuer 未配置，RS256 模式无法启动。");

                    // Authority = Issuer 时，JwtBearer 会自动从
                    // <Issuer>/.well-known/openid-configuration 拉 OIDC 元数据，
                    // 再从其中的 jwks_uri 拉公钥并周期性刷新。IssuerSigningKeys
                    // 由 ConfigurationManager 在验签时动态注入，无需在此设置。
                    options.Authority = opts.Issuer;
                    options.RequireHttpsMetadata = !IsLocalhostUrl(opts.Issuer);
                    options.BackchannelTimeout = OidcRequestTimeout;
                    options.Events.OnMessageReceived = CheckOidcConfigurationAsync;

                    // 钉死 RS256，防算法混淆。typ 校验按配置开（见 JwtOptions.ValidTypes）：
                    // nas-auth 这类 AS 用同一把 RSA 钥也签 id_token，要设 at+jwt 才能把它挡在外面。
                    tvp.ValidAlgorithms = new[] { SecurityAlgorithms.RsaSha256 };
                    var validTypes = (opts.ValidTypes ?? Array.Empty<string>())
                        .Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).ToArray();
                    if (validTypes.Length > 0) tvp.ValidTypes = validTypes;
                }
                else if (algorithm == "HS256")
                {
                    tvp.IssuerSigningKeys = BuildHs256Keys(opts).ToList();
                }
                else
                {
                    throw new InvalidOperationException(
                        $"Jwt:Algorithm '{opts.Algorithm}' 不支持。可选值：HS256, RS256");
                }

                options.TokenValidationParameters = tvp;
            });

        return services;
    }

    private static async Task CheckOidcConfigurationAsync(MessageReceivedContext context)
    {
        const string bearer = "Bearer ";
        var header = context.Request.Headers.Authorization.ToString();
        if (!header.StartsWith(bearer, StringComparison.OrdinalIgnoreCase) ||
            !JwtReader.CanReadToken(header[bearer.Length..].Trim()))
            return;

        // The JWT handler treats discovery failures like invalid signatures. Check the same
        // cached configuration first, with one deadline covering both discovery and JWKS.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.HttpContext.RequestAborted);
        deadline.CancelAfter(OidcRequestTimeout);
        try
        {
            var configuration = await context.Options.ConfigurationManager!
                .GetConfigurationAsync(deadline.Token).WaitAsync(deadline.Token);
            if (configuration.SigningKeys.Count == 0)
                context.Fail(new OidcUnavailableException());
        }
        catch (Exception ex) when (!context.HttpContext.RequestAborted.IsCancellationRequested &&
            ex is InvalidOperationException or OperationCanceledException or IOException or HttpRequestException)
        {
            context.Fail(new OidcUnavailableException(ex));
        }
    }

    private static Task WriteChallengeAsync(JwtBearerChallengeContext context)
    {
        context.HandleResponse();
        if (context.AuthenticateFailure is OidcUnavailableException error)
        {
            context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(JwtBearerSetup))
                .LogWarning("OIDC metadata or signing keys are unavailable ({FailureType})",
                    error.InnerException?.GetType().Name ?? "NoSigningKeys");
            context.Response.Headers.RetryAfter = "3";
            return McpEndpoints.WriteErrorAsync(context.HttpContext, StatusCodes.Status503ServiceUnavailable,
                -32603, "Authorization service temporarily unavailable");
        }

        var discovery = context.HttpContext.RequestServices.GetRequiredService<McpDiscoveryOptions>();
        var metadata = DiscoveryEndpoints.GetMcpMetadataUrl(context.Request, discovery);
        context.Response.Headers.WWWAuthenticate = context.AuthenticateFailure is null
            ? $"Bearer resource_metadata=\"{metadata}\""
            : $"Bearer error=\"invalid_token\", resource_metadata=\"{metadata}\"";
        return McpEndpoints.WriteErrorAsync(context.HttpContext, StatusCodes.Status401Unauthorized,
            -32000, "A valid bearer access token is required");
    }

    private sealed class OidcUnavailableException(Exception? inner = null)
        : Exception("OIDC metadata or signing keys are unavailable.", inner);

    private static IEnumerable<SecurityKey> BuildHs256Keys(JwtOptions opts)
    {
        if (string.IsNullOrWhiteSpace(opts.SigningKey.Current))
            throw new InvalidOperationException(
                "Jwt:SigningKey:Current 未配置，HS256 模式无法启动。");

        yield return new SymmetricSecurityKey(
            Encoding.UTF8.GetBytes(opts.SigningKey.Current));

        if (!string.IsNullOrWhiteSpace(opts.SigningKey.Previous))
            yield return new SymmetricSecurityKey(
                Encoding.UTF8.GetBytes(opts.SigningKey.Previous));
    }

    private static bool IsLocalhostUrl(string url) =>
        url.StartsWith("http://localhost", StringComparison.OrdinalIgnoreCase) ||
        url.StartsWith("http://127.0.0.1", StringComparison.OrdinalIgnoreCase);
}
