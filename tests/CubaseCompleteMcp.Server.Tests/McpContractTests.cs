using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Nodes;
using CubaseCompleteMcp.Core;
using CubaseCompleteMcp.Server;
using ModelContextProtocol.Server;

namespace CubaseCompleteMcp.Server.Tests;

/// <summary>Captures serialized broker requests written by the real MCP tool methods and answers with Ok.</summary>
internal sealed class CapturingPipe(List<BrokerRequest> received) : Stream
{
    private readonly MemoryStream _inbound = new();
    private MemoryStream? _response;
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override int Read(byte[] buffer, int offset, int count) => _response?.Read(buffer, offset, count) ?? 0;
    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        _inbound.Write(buffer.Span);
        var bytes = _inbound.ToArray();
        if (bytes.Length < 4) return ValueTask.CompletedTask;
        var length = BinaryPrimitives.ReadInt32BigEndian(bytes);
        if (bytes.Length < 4 + length) return ValueTask.CompletedTask;
        var request = JsonSerializer.Deserialize<BrokerRequest>(bytes.AsSpan(4, length), PipeProtocol.JsonOptions)!;
        received.Add(request);
        _inbound.SetLength(0);
        var payload = JsonSerializer.SerializeToUtf8Bytes(BrokerResponse.Success(request.Id, new JsonObject(), "capture"), PipeProtocol.JsonOptions);
        var framed = new byte[4 + payload.Length];
        BinaryPrimitives.WriteInt32BigEndian(framed, payload.Length);
        payload.CopyTo(framed, 4);
        _response = new MemoryStream(framed);
        return ValueTask.CompletedTask;
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(_response?.Read(buffer.Span) ?? 0);
}

public sealed class McpContractTests
{
    private static (CubaseTools Tools, List<BrokerRequest> Received) Tools()
    {
        var received = new List<BrokerRequest>();
        var client = new BrokerClient(_ => Task.FromResult<Stream>(new CapturingPipe(received)),
            new BuildIdentity(CubaseConstants.PipeProtocolVersion, null, null, "server.exe"));
        return (new CubaseTools(client), received);
    }

    private static JsonElement Properties(string method) =>
        McpServerTool.Create(typeof(CubaseTools).GetMethod(method)!, typeof(CubaseTools)).ProtocolTool.InputSchema.GetProperty("properties");

    [Fact]
    public void BAT01_BatchSchemaExposesEveryOption()
    {
        var properties = Properties(nameof(CubaseTools.Batch));
        foreach (var name in new[] { "operations", "operation_id", "confirmation_id", "continue_on_unverified", "timeout_ms", "resume_operation_id" })
            Assert.True(properties.TryGetProperty(name, out _), $"cubase_batch schema lacks {name}");
    }

    [Fact]
    public async Task BAT01_BatchOptionsReachTheBrokerRequest()
    {
        var (tools, received) = Tools();
        using var operations = JsonDocument.Parse("""[{"operation":"transport","arguments":{"action":"play"}}]""");
        await tools.Batch(operations.RootElement.Clone(), continue_on_unverified: true, timeout_ms: 5000);
        var request = Assert.Single(received);
        Assert.Equal("batch", request.Operation);
        Assert.True(request.Arguments!["continue_on_unverified"]!.GetValue<bool>());
        Assert.Equal(5000, request.Arguments["timeout_ms"]!.GetValue<int>());
        Assert.True(Guid.TryParse(request.OperationId, out _));
        Assert.Equal(CubaseConstants.PipeProtocolVersion, request.ClientProtocolVersion);
    }

    [Fact]
    public void API01_TargetTimeAndOperationArgumentsAreInTheSchemas()
    {
        foreach (var tool in new[] { nameof(CubaseTools.Mixer), nameof(CubaseTools.Track), nameof(CubaseTools.Plugin), nameof(CubaseTools.Direct), nameof(CubaseTools.Command) })
        {
            var properties = Properties(tool);
            foreach (var name in new[] { "target_handle", "target_scope", "bank_index", "operation_id" })
                Assert.True(properties.TryGetProperty(name, out _), $"{tool} lacks {name}");
        }
        var transport = Properties(nameof(CubaseTools.Transport));
        Assert.True(transport.TryGetProperty("position_text", out _));
        Assert.True(transport.TryGetProperty("time_format", out _));
        Assert.False(transport.TryGetProperty("value", out _)); // the ambiguous protocol-1 field is gone
        var project = Properties(nameof(CubaseTools.Project));
        Assert.True(project.TryGetProperty("expected_duration_seconds", out _));
        Assert.True(Properties(nameof(CubaseTools.Diagnostics)).TryGetProperty("operation_id", out _));
    }

    [Fact]
    public async Task API02_SnapshotLimitsAndContinuationsAreExposedAndForwarded()
    {
        var plugin = Properties(nameof(CubaseTools.Plugin));
        foreach (var name in new[] { "max_nodes", "max_depth", "max_parameters", "include_parameters",
                     "max_total_parameters", "node_offset", "parameter_offset", "time_budget_ms" })
            Assert.True(plugin.TryGetProperty(name, out _), $"cubase_plugin schema lacks {name}");
        var direct = Properties(nameof(CubaseTools.Direct));
        foreach (var name in new[] { "max_total_parameters", "node_offset", "parameter_offset", "time_budget_ms" })
            Assert.True(direct.TryGetProperty(name, out _), $"cubase_direct schema lacks {name}");

        var (tools, received) = Tools();
        await tools.Plugin("list", target_handle: "target-1", max_nodes: 12, max_depth: 3, max_parameters: 20,
            include_parameters: true, max_total_parameters: 64, node_offset: 5, parameter_offset: 10, time_budget_ms: 450);
        var pluginRequest = received.Last();
        Assert.Equal("plugin", pluginRequest.Operation);
        Assert.Equal(12, pluginRequest.Arguments!["max_nodes"]!.GetValue<int>());
        Assert.Equal(3, pluginRequest.Arguments["max_depth"]!.GetValue<int>());
        Assert.Equal(20, pluginRequest.Arguments["max_parameters"]!.GetValue<int>());
        Assert.True(pluginRequest.Arguments["include_parameters"]!.GetValue<bool>());
        Assert.Equal(64, pluginRequest.Arguments["max_total_parameters"]!.GetValue<int>());
        Assert.Equal(5, pluginRequest.Arguments["node_offset"]!.GetValue<int>());
        Assert.Equal(10, pluginRequest.Arguments["parameter_offset"]!.GetValue<int>());
        Assert.Equal(450, pluginRequest.Arguments["time_budget_ms"]!.GetValue<int>());
        Assert.Equal("target-1", pluginRequest.Arguments["target_handle"]!.GetValue<string>());

        await tools.Direct("list", max_total_parameters: 32, node_offset: 7, parameter_offset: 9, time_budget_ms: 300);
        var directRequest = received.Last();
        Assert.Equal("direct", directRequest.Operation);
        Assert.Equal(32, directRequest.Arguments!["max_total_parameters"]!.GetValue<int>());
        Assert.Equal(7, directRequest.Arguments["node_offset"]!.GetValue<int>());
        Assert.Equal(9, directRequest.Arguments["parameter_offset"]!.GetValue<int>());
        Assert.Equal(300, directRequest.Arguments["time_budget_ms"]!.GetValue<int>());
    }

    [Fact]
    public async Task API03_ReadOnlyCommandAndCompareFileGetNoOperationId_AndNonObjectMidiOptionsRejected()
    {
        var (tools, received) = Tools();
        await tools.Command(category: "Transport", name: "Start", action: "can_perform");
        Assert.Null(received.Last().OperationId);
        await tools.Midi("compare_file", document_id: "midi_1", path: @"C:\tmp\a.mid");
        Assert.Null(received.Last().OperationId);
        using var badOptions = JsonDocument.Parse("\"not-an-object\"");
        await Assert.ThrowsAsync<ArgumentException>(() => tools.Midi(options: badOptions.RootElement.Clone()));
    }

    [Fact]
    public void MIDI01_SchemaExposesOptionsAndDocumentsActionSpecificInputs()
    {
        var properties = Properties(nameof(CubaseTools.Midi));
        Assert.True(properties.TryGetProperty("options", out var options));
        Assert.Contains("events", options.GetProperty("description").GetString());
        Assert.False(properties.TryGetProperty("events", out _));
        var action = properties.GetProperty("action");
        var description = action.GetProperty("description").GetString();
        Assert.Contains("list_documents", description);
        Assert.Contains("create_document", description);
        Assert.Contains("add_notes", description);
    }

    [Fact]
    public async Task MIDI01_OptionsActionAndActionSpecificFieldsReachTheBroker()
    {
        using var options = JsonDocument.Parse("""
            {
              "action": "add_notes",
              "document_id": "midi_test",
              "track_id": "trk_test",
              "events": [{ "tick": 0, "duration_ticks": 480, "note": 60 }],
              "overwrite": true
            }
            """);
        var (tools, received) = Tools();
        await tools.Midi(options: options.RootElement.Clone());
        var request = Assert.Single(received);
        Assert.Equal("midi.compose", request.Operation);
        var arguments = request.Arguments!;
        Assert.Equal("add_notes", arguments["action"]!.GetValue<string>());
        Assert.Equal("midi_test", arguments["document_id"]!.GetValue<string>());
        Assert.Equal("trk_test", arguments["track_id"]!.GetValue<string>());
        Assert.Equal(60, arguments["events"]!.AsArray()[0]!["note"]!.GetValue<int>());
        Assert.True(arguments["overwrite"]!.GetValue<bool>());
        Assert.Null(arguments["options"]);
    }

    [Fact]
    public async Task MIDI01_TopLevelFieldsOverrideOptionsAndOmittedActionUsesBrokerDefault()
    {
        using var options = JsonDocument.Parse("""
            { "action": "create_document", "document_id": "midi_options", "name": "From options" }
            """);
        var (tools, received) = Tools();
        await tools.Midi("add_notes", document_id: "midi_top", options: options.RootElement.Clone());
        var overridden = Assert.Single(received).Arguments!;
        Assert.Equal("add_notes", overridden["action"]!.GetValue<string>());
        Assert.Equal("midi_top", overridden["document_id"]!.GetValue<string>());
        Assert.Equal("From options", overridden["name"]!.GetValue<string>());

        await tools.Midi();
        var implicitRead = received[1];
        Assert.False(implicitRead.Arguments!.ContainsKey("action"));
        Assert.True(OperationReplayPolicy.IsProvablyReadOnly(implicitRead));
        Assert.Null(implicitRead.OperationId);
        var normalized = OperationPlanner.Normalize(implicitRead.Operation, implicitRead.Arguments);
        Assert.Equal("list_documents", normalized.Action);
        Assert.Equal(OperationScope.Read, normalized.Scope);
    }

    [Fact]
    public async Task MIDI02_OptionsControlFieldsReachTheBrokerRequest()
    {
        const string optionOperationId = "11111111-1111-4111-8111-111111111111";
        using var options = JsonDocument.Parse("""
            {
              "action": "delete_document",
              "document_id": "midi_test",
              "operation_id": "11111111-1111-4111-8111-111111111111",
              "confirmation_id": "options-confirmation"
            }
            """);
        var (tools, received) = Tools();
        await tools.Midi(options: options.RootElement.Clone());
        var request = Assert.Single(received);
        Assert.Equal("midi.compose", request.Operation);
        Assert.Equal(optionOperationId, request.OperationId);
        Assert.Equal("options-confirmation", request.ConfirmationId);
        Assert.False(request.Arguments!.ContainsKey("operation_id"));
        Assert.False(request.Arguments.ContainsKey("confirmation_id"));
        Assert.Equal("delete_document", request.Arguments["action"]!.GetValue<string>());
        Assert.Equal("midi_test", request.Arguments["document_id"]!.GetValue<string>());
    }

    [Fact]
    public async Task MIDI02_TopLevelControlFieldsOverrideOptionsIndependently()
    {
        const string optionOperationId = "22222222-2222-4222-8222-222222222222";
        const string topOperationId = "33333333-3333-4333-8333-333333333333";
        using var options = JsonDocument.Parse("""
            {
              "operation_id": "22222222-2222-4222-8222-222222222222",
              "confirmation_id": "options-confirmation"
            }
            """);
        var (tools, received) = Tools();
        await tools.Midi("delete_document", document_id: "midi_top", operation_id: topOperationId,
            confirmation_id: "top-confirmation", options: options.RootElement.Clone());
        var overridden = received[0];
        Assert.Equal(topOperationId, overridden.OperationId);
        Assert.Equal("top-confirmation", overridden.ConfirmationId);
        Assert.False(overridden.Arguments!.ContainsKey("operation_id"));
        Assert.False(overridden.Arguments.ContainsKey("confirmation_id"));

        await tools.Midi("delete_document", document_id: "midi_top", confirmation_id: "top-confirmation",
            options: options.RootElement.Clone());
        var mixed = received[1];
        Assert.Equal(optionOperationId, mixed.OperationId);
        Assert.Equal("top-confirmation", mixed.ConfirmationId);
        Assert.False(mixed.Arguments!.ContainsKey("operation_id"));
        Assert.False(mixed.Arguments.ContainsKey("confirmation_id"));
    }

    [Fact]
    public async Task API01_LegacyTrackIdIsForwardedSoTheBrokerRejectsItInsteadOfIgnoringIt()
    {
        var (tools, received) = Tools();
        await tools.Mixer("set", parameter: "volume", process_value: 0.5, track_id: "3");
        Assert.Equal("3", Assert.Single(received).Arguments!["track_id"]!.GetValue<string>());
    }

    [Fact]
    public async Task API01_ReadsGetNoOperationIdAndCommitsKeepTheStoredOne()
    {
        var (tools, received) = Tools();
        await tools.Track("list");
        await tools.Track("delete", target_scope: "selected", confirmation_id: "c1");
        await tools.Transport("play");
        Assert.Null(received[0].OperationId);
        Assert.Null(received[1].OperationId); // the broker restores the operation_id stored with the approved plan
        Assert.NotNull(received[2].OperationId);
    }

    [Fact]
    public void API02_ProtocolTwoIsDeclaredAndOlderClientsAreRefused()
    {
        Assert.Equal("CubaseCompleteMcp.v2", CubaseConstants.PipeName);
        Assert.Equal(2, CubaseConstants.PipeProtocolVersion);
        var broker = new BuildIdentity(2, "r", "s", "broker.exe");
        Assert.False(BrokerCompatibility.Evaluate(1, "r", broker).ProtocolCompatible);
        Assert.False(BrokerCompatibility.Evaluate(null, "r", broker).ProtocolCompatible);
        Assert.True(BrokerCompatibility.Evaluate(2, "r", broker).ProtocolCompatible);
    }
}
