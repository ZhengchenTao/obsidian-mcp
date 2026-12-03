using ObsidianMcp.Config;

namespace ObsidianMcp.Endpoints;

public static class DiscoveryEndpoints
{
    private const string ProtectedResourceMetadataPath = "/.well-known/oauth-protected-resource";

    /// <summary>
    /// 发布授权服务器元数据和 RFC 9728 保护资源元数据。
    /// </summary>
    public static void MapDiscoveryEndpoints(this WebApplication app)
    {
        app.MapGet("/.well-known/oauth-authorization-server", (McpDiscoveryOptions opts) =>
        {
            return Results.Ok(new
            {
                issuer = opts.Issuer,
                authorization_endpoint = opts.AuthorizationEndpoint,
                token_endpoint = opts.TokenEndpoint,
                registration_endpoint = opts.RegistrationEndpoint,
                response_types_supported = new[] { "code" },
                grant_types_supported = new[] { "authorization_code", "refresh_token" },
                code_challenge_methods_supported = new[] { "S256" },
                scopes_supported = new[] { "read:obsidian", "write:obsidian" },
            });
        })
        .AllowAnonymous()
        .WithName("OAuthDiscovery");

        app.MapGet(ProtectedResourceMetadataPath, (HttpRequest request, McpDiscoveryOptions opts) =>
            ProtectedResource(GetPublicBaseUrl(request, opts), opts)).AllowAnonymous();
        app.MapGet(ProtectedResourceMetadataPath + McpEndpoints.Route, (HttpRequest request, McpDiscoveryOptions opts) =>
            ProtectedResource(GetPublicBaseUrl(request, opts) + McpEndpoints.Route, opts)).AllowAnonymous();
    }

    internal static string GetMcpMetadataUrl(HttpRequest request, McpDiscoveryOptions opts)
    {
        var resource = new Uri(GetPublicBaseUrl(request, opts) + McpEndpoints.Route);
        return resource.GetLeftPart(UriPartial.Authority) + ProtectedResourceMetadataPath + resource.AbsolutePath;
    }

    private static string GetPublicBaseUrl(HttpRequest request, McpDiscoveryOptions opts)
    {
        var url = string.IsNullOrWhiteSpace(opts.ResourceUrl)
            ? $"{request.Scheme}://{request.Host}{request.PathBase}"
            : opts.ResourceUrl;
        url = url.TrimEnd('/');
        return url.EndsWith(McpEndpoints.Route, StringComparison.OrdinalIgnoreCase) ? url[..^McpEndpoints.Route.Length] : url;
    }

    private static IResult ProtectedResource(string resource, McpDiscoveryOptions opts) => Results.Ok(new
    {
        resource,
        authorization_servers = new[] { opts.Issuer },
        scopes_supported = new[] { "read:obsidian", "write:obsidian" },
        bearer_methods_supported = new[] { "header" },
    });
}
