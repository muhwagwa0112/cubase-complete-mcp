using System.Text.Json;
using CubaseCompleteMcp.Core;
using CubaseCompleteMcp.Broker;
using CubaseCompleteMcp.Tests.Fakes;

namespace CubaseCompleteMcp.Tests;

public sealed class StatusContractTests
{
    [Fact]
    public void LoopMidiFieldsUsePublicContractNames()
    {
        var snapshot = new CubaseStatusSnapshot(false, null, null, null, true, false, false, false,
            false, 2777, 69, 0, [], "ports_missing", true, false, false, "not_checked", [], [],
            false, "client", "broker", true);
        var json = JsonSerializer.Serialize(snapshot, PipeProtocol.JsonOptions);
        Assert.Contains("\"loopmidi_installed\"", json, StringComparison.Ordinal);
        Assert.Contains("\"configured_loopmidi_ports\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\"loop_midi_installed\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Status_RefreshesLoopMidi_WhenCubaseIsNotRunning()
    {
        using var harness = new ControllerHarness();
        harness.Process.Running = false;
        var ports = new[]
        {
            new MidiPortSnapshot(1, CubaseConstants.OutputPortName, true),
            new MidiPortSnapshot(2, CubaseConstants.InputPortName, false)
        };
        harness.Driver.LoopMidiSnapshot = new LoopMidiRuntimeSnapshot(
            true, true, false, "ready_existing",
            [CubaseConstants.InputPortName, CubaseConstants.OutputPortName], ports, true, false);

        var response = await harness.SendAsync("status");

        Assert.Equal(ResultStatus.Ok, response.Status);
        var data = response.Data!;
        Assert.False(data["cubase_running"]!.GetValue<bool>());
        Assert.True(data["loopmidi_process_running"]!.GetValue<bool>());
        Assert.True(data["midi_input_available"]!.GetValue<bool>());
        Assert.True(data["midi_output_available"]!.GetValue<bool>());
        Assert.Equal(2, data["configured_loopmidi_ports"]!.AsArray().Count);
        Assert.Equal("cubase_not_running", data["connection_state"]!.GetValue<string>());
    }
}

public sealed class LoopMidiInspectionTests
{
    [Fact]
    public async Task Inspect_ReportsRunningProcessAndPorts_WithoutStartingLoopMidi()
    {
        var environment = new InspectEnvironment { Running = true };
        var runtime = new LoopMidiRuntime(environment, TimeSpan.Zero, TimeSpan.Zero, (_, _) => Task.CompletedTask);
        var ports = new[]
        {
            new MidiPortSnapshot(1, CubaseConstants.OutputPortName, true),
            new MidiPortSnapshot(2, CubaseConstants.InputPortName, false)
        };

        var snapshot = await Task.Run(() => runtime.Inspect(() => ports));

        Assert.True(snapshot.Installed);
        Assert.True(snapshot.ProcessRunning);
        Assert.True(snapshot.PortsAvailable);
        Assert.Equal(2, snapshot.ConfiguredPorts.Length);
        Assert.False(snapshot.AutostartAttempted);
        Assert.Equal(0, environment.StartCount);
    }

    [Fact]
    public void Inspect_PreservesAnAutostartFailureUntilPortsBecomeAvailable()
    {
        var environment = new InspectEnvironment { Running = false };
        var runtime = new LoopMidiRuntime(environment, TimeSpan.Zero, TimeSpan.Zero, (_, _) => Task.CompletedTask);
        var previous = new LoopMidiRuntimeSnapshot(
            true, false, false, "invalid_executable", [CubaseConstants.InputPortName], [], false, false);

        var failed = runtime.Inspect(() => [], previous);
        Assert.Equal("invalid_executable", failed.AutostartResult);
        Assert.False(failed.PortsAvailable);

        var ports = new[]
        {
            new MidiPortSnapshot(1, CubaseConstants.OutputPortName, true),
            new MidiPortSnapshot(2, CubaseConstants.InputPortName, false)
        };
        var ready = runtime.Inspect(() => ports, failed);
        Assert.Equal("ready_existing", ready.AutostartResult);
        Assert.True(ready.PortsAvailable);
    }

    private sealed class InspectEnvironment : ILoopMidiEnvironment
    {
        public bool Running { get; set; }
        public int StartCount { get; private set; }
        public bool IsProcessRunning() => Running;
        public bool FileExists(string path) => true;
        public (string? ProductName, string? CompanyName) GetProductIdentity(string path) => ("loopMIDI", "Tobias Erichsen");
        public void Start(string path) => StartCount++;
        public string[] GetConfiguredPorts() => [CubaseConstants.InputPortName, CubaseConstants.OutputPortName];
    }
}
