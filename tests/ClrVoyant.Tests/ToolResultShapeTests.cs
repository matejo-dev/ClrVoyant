using System.Text.Json;
using ClrVoyant.Core;
using ClrVoyant.Server;
using ClrVoyant.Server.Tools;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace ClrVoyant.Tests;

/// <summary>
/// The 2.0 SDK stopped wrapping non-object structured results in <c>{"result": ...}</c>,
/// which only matters for tools that opt in to structured content. ClrVoyant tools do not:
/// clients get the value serialized as JSON text and no <c>outputSchema</c>. This pins that
/// wire contract, so turning structured content on (or an SDK default flipping) is a
/// conscious, visible change for existing clients.
/// </summary>
public class ToolResultShapeTests
{
    [Fact]
    public async Task Tools_return_json_text_and_advertise_no_output_schema()
    {
        var list = McpServerTool.Create(typeof(LifecycleTools).GetMethod(nameof(LifecycleTools.ListProcesses))!, target: null);
        var describe = McpServerTool.Create(typeof(LifecycleTools).GetMethod(nameof(LifecycleTools.GetDebugInstructions))!, target: null);

        CallToolResult? listResult = null, textResult = null;
        IList<McpClientTool>? advertised = null;
        await McpInMemory.RunAsync([list, describe], async (client, ct) =>
        {
            advertised = await client.ListToolsAsync(cancellationToken: ct);
            listResult = await client.CallToolAsync("list_processes",
                new Dictionary<string, object?> { ["dotnetOnly"] = true }, cancellationToken: ct);
            textResult = await client.CallToolAsync("get_debug_instructions", cancellationToken: ct);
        });

        Assert.Equal(2, advertised!.Count);
        Assert.All(advertised, t => Assert.Null(t.ProtocolTool.OutputSchema));

        // A list return is the serialized array as text, with no structuredContent and no wrapper object.
        Assert.Null(listResult!.StructuredContent);
        string json = Assert.IsType<TextContentBlock>(Assert.Single(listResult.Content)).Text;
        Assert.Equal(JsonValueKind.Array, JsonDocument.Parse(json).RootElement.ValueKind);

        // A string return is the raw string, not JSON-quoted.
        Assert.Null(textResult!.StructuredContent);
        Assert.StartsWith("ClrVoyant", Assert.IsType<TextContentBlock>(Assert.Single(textResult.Content)).Text);
    }

    /// <summary>The wire names of an async node's reasons, and that a reason which does not apply
    /// is an absent key: a node parked on a Task carries no awaiting reason, and only the last node
    /// of an async call stack carries chainEnd.</summary>
    [Fact]
    public void An_async_node_writes_the_reasons_that_apply_and_omits_the_others()
    {
        var parked = new AsyncNode("0x10", "WaitingForActivation", "Run", "Jobs", "Box<Run>", ["0x20"], null, 7,
            null, null, null, WaitReasons.NotATask, "System.Threading.Tasks.Task+SetOnInvokeMres", WaitReasons.NotATask);
        var onChannel = new AsyncNode("0x30", "WaitingForActivation", null, "Jobs", "Box<lambda>", [], "0x40", 7,
            WaitReasons.AwaiterHoldsNoTask, "ValueTaskAwaiter<Int32>", "AsyncOperation<Int32>", null, null);

        var p = JsonDocument.Parse(JsonSerializer.Serialize(parked, McpRegistration.ToolJson)).RootElement;
        var c = JsonDocument.Parse(JsonSerializer.Serialize(onChannel, McpRegistration.ToolJson)).RootElement;

        Assert.Equal(
            ["address", "status", "asyncMethod", "asyncType", "typeName", "awaiting", "stopId", "noContinuationReason", "continuationType", "chainEnd", "variablesReference"],
            p.EnumerateObject().Select(x => x.Name));
        Assert.Equal("notATask", p.GetProperty("chainEnd").GetString());
        Assert.Equal(
            ["address", "status", "asyncType", "typeName", "awaiting", "continuationAddress", "stopId", "awaitingEmptyReason", "awaiterType", "awaitedObjectType", "variablesReference"],
            c.EnumerateObject().Select(x => x.Name));
        Assert.Equal("awaiterHoldsNoTask", c.GetProperty("awaitingEmptyReason").GetString());
    }
}
