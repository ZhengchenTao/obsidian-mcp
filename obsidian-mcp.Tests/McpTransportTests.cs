using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using ModelContextProtocol.AspNetCore;

namespace ObsidianMcp.Tests;

public sealed class McpTransportTests : IDisposable
{
    private const string Issuer = "https://auth.example.test";
    private const string Resource = "https://obsidian.example.test";
    private const string ProtocolVersion = "2025-11-25";
    private const string Initialize = """
        {"jsonrpc":"2.0","id":1,"method":"initialize","params":{
          "protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"test","version":"1"}}}
        """;
    private const string ToolsList = """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""";
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;
    private readonly string _bearerToken;
    private readonly string _readToken;
    private readonly string _vaultRoot;

    public McpTransportTests()
    {
        var signingKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        _vaultRoot = Directory.CreateTempSubdirectory("obsidian-mcp-transport-").FullName;
        File.WriteAllText(Path.Combine(_vaultRoot, "transport-probe.md"), "test fixture");
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder
            .UseSetting("Vault:Root", _vaultRoot)
            .UseSetting("Jwt:Algorithm", "HS256")
            .UseSetting("Jwt:Issuer", Issuer)
            .UseSetting("Jwt:Audience", "obsidian")
            .UseSetting("Jwt:SigningKey:Current", signingKey)
            .UseSetting("Mcp:OAuthDiscovery:Issuer", Issuer)
            .UseSetting("Mcp:OAuthDiscovery:ResourceUrl", Resource));
        _client = _factory.CreateClient();
        _client.Timeout = TimeSpan.FromSeconds(5);
        string CreateToken(params Claim[] claims) => new JwtSecurityTokenHandler().WriteToken(
            new JwtSecurityToken(Issuer, "obsidian", [new Claim("sub", "test"), .. claims],
                expires: DateTime.UtcNow.AddMinutes(5), signingCredentials: new SigningCredentials(
                    new SymmetricSecurityKey(Encoding.UTF8.GetBytes(signingKey)), SecurityAlgorithms.HmacSha256)));
        _bearerToken = CreateToken();
        _readToken = CreateToken(new Claim("scope", "read:obsidian"));
    }

    [Fact]
    public async Task StatelessTransportAcceptsCachedIdOnlyWithAuthentication()
    {
        const string staleSession = "cached-session-from-an-earlier-process";

        using var anonymous = await SendAsync(HttpMethod.Post, ToolsList, session: staleSession);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        using var initialize = await SendAsync(HttpMethod.Post, Initialize, _bearerToken, staleSession);
        Assert.Equal(HttpStatusCode.OK, initialize.StatusCode);
        Assert.False(initialize.Headers.Contains("Mcp-Session-Id"));

        using var get = await SendAsync(HttpMethod.Get, bearer: _bearerToken, session: staleSession);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, get.StatusCode);
        Assert.Equal(new[] { "POST" }, get.Content.Headers.Allow);

        using var notification = await SendAsync(HttpMethod.Post,
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""", _bearerToken, staleSession);
        Assert.Equal(HttpStatusCode.Accepted, notification.StatusCode);
        Assert.Empty(await notification.Content.ReadAsStringAsync());

        using var list = await SendAsync(HttpMethod.Post, ToolsList, _bearerToken, staleSession);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.False(list.Headers.Contains("Mcp-Session-Id"));
        Assert.Contains("list_files", await list.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task StatelessToolCallUsesTheCurrentRequestsScope()
    {
        const string request = """
            {"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"list_files","arguments":{}}}
            """;
        const string staleSession = "cached-session-from-an-earlier-process";

        using var allowed = await SendAsync(HttpMethod.Post, request, _readToken, staleSession);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Contains("transport-probe.md", await allowed.Content.ReadAsStringAsync());

        using var denied = await SendAsync(HttpMethod.Post, request, _bearerToken, staleSession);
        Assert.Equal(HttpStatusCode.OK, denied.StatusCode);
        var deniedBody = await denied.Content.ReadAsStringAsync();
        Assert.Contains("\"isError\":true", deniedBody);
        Assert.DoesNotContain("transport-probe.md", deniedBody);
    }

    [Fact]
    public async Task StatefulOptOutRetainsSessionLifecycle()
    {
        using var factory = _factory.WithWebHostBuilder(builder => builder.UseSetting("Mcp:Stateless", "false"));
        using var client = factory.CreateClient();
        using var initialize = await SendAsync(HttpMethod.Post, Initialize, _bearerToken, client: client);
        Assert.Equal(HttpStatusCode.OK, initialize.StatusCode);
        Assert.Equal("text/event-stream", initialize.Content.Headers.ContentType?.MediaType);
        Assert.True(initialize.Headers.CacheControl?.NoTransform);
        var session = Assert.Single(initialize.Headers.GetValues("Mcp-Session-Id"));

        using var get = await SendAsync(HttpMethod.Get, bearer: _bearerToken, session: session, client: client);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, get.StatusCode);
        Assert.Equal(new[] { "POST", "DELETE" }, get.Content.Headers.Allow);
        Assert.Empty(await get.Content.ReadAsStringAsync());

        using var notification = await SendAsync(HttpMethod.Post,
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""", _bearerToken, session, client: client);
        Assert.Equal(HttpStatusCode.Accepted, notification.StatusCode);
        Assert.Empty(await notification.Content.ReadAsStringAsync());

        using var listing = await SendAsync(HttpMethod.Post, ToolsList, _bearerToken, session, client: client);
        Assert.Equal(HttpStatusCode.OK, listing.StatusCode);
        var toolList = await listing.Content.ReadAsStringAsync();
        var data = Assert.Single(toolList.Split('\n'), line => line.StartsWith("data: ", StringComparison.Ordinal));
        using var listed = JsonDocument.Parse(data[6..]);
        var tools = listed.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray()
            .ToDictionary(tool => tool.GetProperty("name").GetString()!, tool => tool.GetProperty("inputSchema"));
        Assert.True(tools.ContainsKey("list_files"));
        Assert.Equal(new[] { "path", "old_text", "new_text" }, Required("patch_file"));
        Assert.Equal(new[] { "source", "destination" }, Required("move_path"));
        Assert.Equal(new[] { "path" }, Required("delete_path"));
        Assert.True(tools["patch_file"].GetProperty("properties").TryGetProperty("replace_all", out _));
        Assert.True(tools["move_path"].GetProperty("properties").TryGetProperty("update_wikilinks", out _));
        Assert.True(tools["delete_path"].GetProperty("properties").TryGetProperty("recursive", out _));
        Assert.True(tools["list_vault_tree"].GetProperty("properties").TryGetProperty("include_meta", out _));

        string?[] Required(string tool) => tools[tool].GetProperty("required").EnumerateArray()
            .Select(parameter => parameter.GetString()).ToArray();

        using var close = await SendAsync(HttpMethod.Delete, bearer: _bearerToken, session: session, client: client);
        Assert.Equal(HttpStatusCode.OK, close.StatusCode);
        using var expired = await SendAsync(HttpMethod.Post, ToolsList, _bearerToken, session, client: client);
        Assert.Equal(HttpStatusCode.NotFound, expired.StatusCode);
    }

    [Fact]
    public async Task UnauthorizedPostAdvertisesEndpointSpecificResource()
    {
        using var anonymousGet = await SendAsync(HttpMethod.Get);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, anonymousGet.StatusCode);

        using var response = await SendAsync(HttpMethod.Post, Initialize);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var challenge = Assert.Single(response.Headers.WwwAuthenticate);
        Assert.Equal("Bearer", challenge.Scheme);
        const string metadataPath = "/.well-known/oauth-protected-resource/mcp";
        Assert.Equal($"resource_metadata=\"{Resource}{metadataPath}\"", challenge.Parameter);
        using var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(-32000, error.RootElement.GetProperty("error").GetProperty("code").GetInt32());

        using var metadata = await _client.GetAsync(metadataPath);
        Assert.Equal(HttpStatusCode.OK, metadata.StatusCode);
        using var doc = JsonDocument.Parse(await metadata.Content.ReadAsStringAsync());
        Assert.Equal(Resource + "/mcp", doc.RootElement.GetProperty("resource").GetString());
    }

    [Fact]
    public async Task MalformedJsonReturnsParseError()
    {
        using var response = await SendAsync(HttpMethod.Post, "{", _bearerToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("2.0", doc.RootElement.GetProperty("jsonrpc").GetString());
        Assert.Equal(-32700, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task FailingSessionSetupReturnsInternalError()
    {
        using var factory = _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.PostConfigure<HttpServerTransportOptions>(options =>
                options.ConfigureSessionOptions = (_, _, _) => throw new InvalidOperationException("session setup failed"))));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/event-stream");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _bearerToken);
        using var body = new StringContent(Initialize, Encoding.UTF8, "application/json");
        using var response = await client.PostAsync("/mcp", body);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(-32603, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string? body = null,
        string? bearer = null, string? session = null, HttpClient? client = null)
    {
        using var request = new HttpRequestMessage(method, "/mcp");
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (method == HttpMethod.Post) request.Headers.Accept.ParseAdd("application/json");
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (session is not null)
        {
            request.Headers.Add("Mcp-Session-Id", session);
            request.Headers.Add("MCP-Protocol-Version", ProtocolVersion);
        }
        return await (client ?? _client).SendAsync(request);
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
        File.Delete(Path.Combine(_vaultRoot, "transport-probe.md"));
        Directory.Delete(_vaultRoot);
    }
}
