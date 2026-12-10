using System.Text.Json;
using System.Text.Json.Serialization;
using ClrVoyant.Server.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace ClrVoyant.Server;

/// <summary>
/// The one MCP server configuration. Stdio and HTTP differ only in the transport added after
/// it, and the tests build the server through the same code, so what a test exercises is what runs.
/// </summary>
public static class McpRegistration
{
    /// <summary>Add the MCP server with the ClrVoyant tools (every <c>[McpServerToolType]</c> in this
    /// assembly) and request pipeline. The caller adds the transport to the returned builder.</summary>
    public static IMcpServerBuilder AddClrVoyantMcpServer(this IServiceCollection services)
        => services.AddMcpServer()
            .WithToolsFromAssembly(typeof(McpRegistration).Assembly, ToolJson)
            .UseClrVoyantPipeline();

    /// <summary>How tool results are written. A null member is omitted, so an unknown value (a page's
    /// <c>total</c>, the last page's <c>nextOffset</c>, an unset field) is an absent key rather than
    /// <c>"key": null</c>: the tool descriptions and the playbook promise that shape, and it keeps
    /// answers to the LLM short. The SDK's own default writes nulls since 2.4.1, so the server states
    /// its choice here instead of inheriting whatever the SDK default is.</summary>
    // NOTE: the SDK switched to writing nulls so structured content conforms to a tool's outputSchema
    // (a nullable member listed as required). No tool here uses UseStructuredContent; if one ever
    // does, revisit this, because an omitted required member fails client-side schema validation.
    internal static readonly JsonSerializerOptions ToolJson = new(McpJsonUtilities.DefaultOptions)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>The tool-independent part of the configuration: the server instructions (the playbook,
    /// sent to the client in the initialize handshake) and the call-tool filters. Order matters, see
    /// <see cref="ToolErrors"/>: error mapping outermost, audit inside it.</summary>
    public static IMcpServerBuilder UseClrVoyantPipeline(this IMcpServerBuilder builder)
    {
        builder.Services.Configure<McpServerOptions>(o => o.ServerInstructions = DebugInstructions.Text);
        return builder.WithRequestFilters(filters =>
        {
            ToolErrors.Register(filters);
            AuditLog.Register(filters);
        });
    }
}
