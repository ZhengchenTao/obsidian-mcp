using Microsoft.AspNetCore.Authorization;
using ObsidianMcp.Auth;
using ObsidianMcp.Config;
using ObsidianMcp.Endpoints;
using ObsidianMcp.Services;

var builder = WebApplication.CreateBuilder(args);

// ─── 配置绑定 ───────────────────────────────────────────────────────────────

var jwtOpts = builder.Configuration.GetSection(JwtOptions.Section).Get<JwtOptions>()
    ?? new JwtOptions();

// ─── 配置对象注册到 DI ───────────────────────────────────────────────────────

builder.Services.Configure<VaultOptions>(
    builder.Configuration.GetSection(VaultOptions.Section));
builder.Services.Configure<JwtOptions>(
    builder.Configuration.GetSection(JwtOptions.Section));

// McpDiscoveryOptions 直接注册为单例（供 DiscoveryEndpoints 依赖注入）
var discoveryOpts = builder.Configuration.GetSection(McpDiscoveryOptions.Section).Get<McpDiscoveryOptions>()
    ?? new McpDiscoveryOptions();
builder.Services.AddSingleton(discoveryOpts);

// ─── 认证与授权 ──────────────────────────────────────────────────────────────

builder.Services.AddObsidianJwtBearer(jwtOpts);

builder.Services.AddAuthorization(opts =>
{
    opts.AddScopePolicies();
    // 默认 policy：只要求已认证（JWT 验签通过即可），不要求特定 scope
    opts.DefaultPolicy = new AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .Build();
});

// scope 自定义 handler
builder.Services.AddSingleton<IAuthorizationHandler, ScopeAuthorizationHandler>();

// IHttpContextAccessor（Tool 里取 User / scope 用）
builder.Services.AddHttpContextAccessor();

// ─── MCP SDK ─────────────────────────────────────────────────────────────────

// Vault tools use per-request credentials and do not require transport sessions.
var statelessMcp = builder.Configuration.GetValue("Mcp:Stateless", true);
builder.Services.AddMcpServer()
    .WithHttpTransport(options => options.Stateless = statelessMcp)
    .WithToolsFromAssembly();        // 自动扫描 [McpServerToolType]

// ─── 业务服务 ────────────────────────────────────────────────────────────────

builder.Services.AddSingleton<VaultPathResolver>();
builder.Services.AddSingleton<VaultSearchService>();
builder.Services.AddSingleton<AuditLogger>();

// ─── Build ───────────────────────────────────────────────────────────────────

var app = builder.Build();

// ─── Middleware 顺序（顺序不能乱）───────────────────────────────────────────

app.UseWhen(ctx => ctx.Request.Path.StartsWithSegments(McpEndpoints.Route),
    branch => branch.Use(McpEndpoints.HandleTransportErrorsAsync));
app.UseAuthentication();
app.UseAuthorization();

if (statelessMcp)
{
    // The v1 SDK rejects cached session IDs in stateless mode, even for valid requests.
    // Continue only after normal authentication and only on this MCP POST endpoint.
    app.Use((context, next) =>
    {
        if (HttpMethods.IsPost(context.Request.Method) &&
            context.User.Identity?.IsAuthenticated == true &&
            string.Equals(context.Request.Path.Value?.TrimEnd('/'), McpEndpoints.Route, StringComparison.OrdinalIgnoreCase))
        {
            context.Request.Headers.Remove("Mcp-Session-Id");
        }

        return next(context);
    });
}

// ─── 路由 ────────────────────────────────────────────────────────────────────

// /.well-known/oauth-authorization-server（不需要认证）
app.MapDiscoveryEndpoints();

// 健康检查（方便 Docker 和反代探活）
app.MapGet("/health", () => Results.Ok(new { status = "ok", time = DateTime.UtcNow }))
    .AllowAnonymous();

// MCP 端点（必须认证，Bearer JWT）。
// 端点级只校验"已认证"，scope 校验放在每个 Tool 里：
//   - 读 tool 校验 read:obsidian
//   - 写 tool 校验 write:obsidian
// 这样客户端拿单一 scope（仅读 / 仅写）的 Token 都能正常用对应工具。
app.MapObsidianMcp(statelessMcp);

app.Run();

public partial class Program { }
