namespace ObsidianMcp.Config;

/// <summary>
/// /.well-known/oauth-authorization-server + /.well-known/oauth-protected-resource
/// 端点返回的元数据。环境变量前缀 Mcp__OAuthDiscovery__。
/// </summary>
public class McpDiscoveryOptions
{
    public const string Section = "Mcp:OAuthDiscovery";

    public string Issuer { get; set; } = string.Empty;
    public string AuthorizationEndpoint { get; set; } = string.Empty;
    public string TokenEndpoint { get; set; } = string.Empty;
    public string RegistrationEndpoint { get; set; } = string.Empty;

    /// <summary>
    /// 资源服务的公开 URL，可包含 /mcp。授权服务器须接受 /mcp 作为 OAuth resource。
    /// 留空时从请求推导，仅适合直接访问的环境。
    /// </summary>
    public string ResourceUrl { get; set; } = string.Empty;
}
