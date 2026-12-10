using System.Text.Json;

namespace ObsidianMcp.Endpoints;

internal static class McpEndpoints
{
    internal const string Route = "/mcp";

    public static void MapObsidianMcp(this WebApplication app, bool stateless)
    {
        // The tools only respond to client requests. Decline the optional GET stream
        // before authentication or the SDK can start an idle SSE connection.
        app.MapGet(Route, (HttpContext context) =>
        {
            context.Response.Headers.Allow = stateless ? "POST" : "POST, DELETE";
            context.Response.Headers.CacheControl = "no-store";
            return Results.StatusCode(StatusCodes.Status405MethodNotAllowed);
        }).WithOrder(-1).ShortCircuit();

        app.MapMcp(Route).RequireAuthorization();
    }

    public static async Task HandleTransportErrorsAsync(HttpContext context, RequestDelegate next)
    {
        context.Response.OnStarting(static state =>
        {
            var response = (HttpResponse)state;
            if (response.ContentType?.StartsWith("text/event-stream", StringComparison.OrdinalIgnoreCase) == true)
                response.Headers.CacheControl = "no-cache, no-store, no-transform";
            return Task.CompletedTask;
        }, context.Response);

        try
        {
            await next(context);
        }
        catch (JsonException) when (!context.Response.HasStarted && !context.RequestAborted.IsCancellationRequested)
        {
            context.Response.Clear();
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, -32700, "Parse error");
        }
        catch (BadHttpRequestException ex) when (!context.Response.HasStarted && !context.RequestAborted.IsCancellationRequested)
        {
            context.Response.Clear();
            await WriteErrorAsync(context, ex.StatusCode, -32000, "Invalid HTTP request");
        }
        catch (Exception ex) when (!context.Response.HasStarted && !context.RequestAborted.IsCancellationRequested)
        {
            context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(McpEndpoints))
                .LogError(ex, "MCP request failed before the response started");
            context.Response.Clear();
            await WriteErrorAsync(context, StatusCodes.Status500InternalServerError, -32603, "Internal error");
        }
    }

    internal static Task WriteErrorAsync(HttpContext context, int status, int code, string message)
    {
        context.Response.StatusCode = status;
        context.Response.Headers.CacheControl = "no-store";
        return context.Response.WriteAsJsonAsync(new
        {
            jsonrpc = "2.0",
            id = (object?)null,
            error = new { code, message },
        }, cancellationToken: context.RequestAborted);
    }
}
