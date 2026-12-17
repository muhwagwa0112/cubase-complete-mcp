using System.Text.Json.Nodes;
using CubaseCompleteMcp.Core;
using CubaseCompleteMcp.Tests.Fakes;

namespace CubaseCompleteMcp.Tests;

public sealed class CapabilitySearchTests
{
    private static readonly string[] Sections =
    [
        "capabilities", "commands", "direct_roots", "ui_actions", "midi_composition_actions"
    ];

    [Fact]
    public void Registry_IncludesCompareFileAndMatchesRequiredArguments()
    {
        var actions = CapabilityRegistry.MidiCompositionActions();
        var compare = Assert.Single(actions, item => item.Action == "compare_file");
        Assert.Equal(new[] { "document_id", "path" }, compare.RequiredArguments);
        Assert.Equal(RiskLevel.None, compare.Risk);
        Assert.Contains("advisory", compare.Description, StringComparison.OrdinalIgnoreCase);

        var replace = Assert.Single(actions, item => item.Action == "replace_range");
        Assert.Equal(new[] { "document_id", "track_id", "start_tick", "end_tick", "events" }, replace.RequiredArguments);

        var quantize = Assert.Single(actions, item => item.Action == "quantize");
        Assert.Equal(new[] { "document_id", "track_id" }, quantize.RequiredArguments);
        Assert.Contains("defaults", quantize.Description, StringComparison.OrdinalIgnoreCase);

        var export = Assert.Single(actions, item => item.Action == "export_file");
        Assert.Equal(new[] { "document_id" }, export.RequiredArguments);
        Assert.Contains("overwrite=true", export.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("confirmation", export.Description, StringComparison.OrdinalIgnoreCase);

        var import = Assert.Single(actions, item => item.Action == "import_to_cubase");
        Assert.Contains("stop_transport=true", import.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("confirmation", import.Description, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Search_LimitOneReportsExactPerSectionCounts()
    {
        using var harness = new ControllerHarness();
        var response = await harness.SendAsync("capabilities.search", new JsonObject { ["limit"] = 1 });
        Assert.Equal(ResultStatus.Ok, response.Status);
        var data = response.Data!.AsObject();
        Assert.Equal(Sections.Length, data["counts"]!.AsObject().Count);
        foreach (var section in Sections)
        {
            var items = data[section]!.AsArray();
            var counts = data["counts"]![section]!.AsObject();
            Assert.Single(items);
            Assert.Equal(1, counts["returned"]!.GetValue<int>());
            Assert.True(counts["total_before_limit"]!.GetValue<int>() > 1, $"{section} should contain more than one match");
            Assert.True(counts["has_more"]!.GetValue<bool>(), $"{section} should report truncation");
        }

        Assert.Equal(harness.Catalog.Commands.Count, data["command_total"]!.GetValue<int>());
        Assert.Equal("full_catalog", data["command_total_scope"]!.GetValue<string>());
    }

    [Fact]
    public async Task Search_QueryCategoryAndBoundaryCountsUseFilteredTotals()
    {
        using var harness = new ControllerHarness();
        var limited = await harness.SendAsync("capabilities.search", new JsonObject
        {
            ["query"] = "Transport",
            ["category"] = "Transport",
            ["limit"] = 2
        });
        Assert.Equal(ResultStatus.Ok, limited.Status);
        var data = limited.Data!.AsObject();
        var commandCounts = data["counts"]!["commands"]!.AsObject();
        Assert.Equal(3, commandCounts["total_before_limit"]!.GetValue<int>());
        Assert.Equal(2, commandCounts["returned"]!.GetValue<int>());
        Assert.True(commandCounts["has_more"]!.GetValue<bool>());
        Assert.Equal(2, data["commands"]!.AsArray().Count);

        var capabilityCounts = data["counts"]!["capabilities"]!.AsObject();
        Assert.Equal(1, capabilityCounts["total_before_limit"]!.GetValue<int>());
        Assert.Equal(1, capabilityCounts["returned"]!.GetValue<int>());
        Assert.False(capabilityCounts["has_more"]!.GetValue<bool>());
        foreach (var empty in new[] { "direct_roots", "ui_actions", "midi_composition_actions" })
        {
            Assert.Equal(0, data["counts"]![empty]!["total_before_limit"]!.GetValue<int>());
            Assert.Equal(0, data["counts"]![empty]!["returned"]!.GetValue<int>());
            Assert.False(data["counts"]![empty]!["has_more"]!.GetValue<bool>());
            Assert.Empty(data[empty]!.AsArray());
        }
        Assert.Equal(harness.Catalog.Commands.Count, data["command_total"]!.GetValue<int>());

        var boundary = await harness.SendAsync("capabilities.search", new JsonObject
        {
            ["query"] = "Transport",
            ["category"] = "Transport",
            ["limit"] = 3
        });
        var boundaryCounts = boundary.Data!["counts"]!["commands"]!.AsObject();
        Assert.Equal(3, boundaryCounts["total_before_limit"]!.GetValue<int>());
        Assert.Equal(3, boundaryCounts["returned"]!.GetValue<int>());
        Assert.False(boundaryCounts["has_more"]!.GetValue<bool>());
        Assert.Equal(3, boundary.Data["commands"]!.AsArray().Count);
    }

    [Fact]
    public async Task Search_QueryAndCategoryFiltersFindTheExpectedMidiActions()
    {
        using var harness = new ControllerHarness();
        var byQuery = await harness.SendAsync("capabilities.search", new JsonObject { ["query"] = "compare" });
        var compare = Assert.Single(byQuery.Data!["midi_composition_actions"]!.AsArray(),
            item => item!["action"]!.GetValue<string>() == "compare_file");
        Assert.Equal(new[] { "document_id", "path" },
            compare!["required_arguments"]!.AsArray().Select(item => item!.GetValue<string>()).ToArray());
        Assert.Equal(1, byQuery.Data!["counts"]!["midi_composition_actions"]!["total_before_limit"]!.GetValue<int>());
        Assert.Equal(1, byQuery.Data["counts"]!["midi_composition_actions"]!["returned"]!.GetValue<int>());
        Assert.False(byQuery.Data["counts"]!["midi_composition_actions"]!["has_more"]!.GetValue<bool>());

        var byCategory = await harness.SendAsync("capabilities.search", new JsonObject { ["category"] = "generator" });
        Assert.Equal(new[] { "add_chords", "add_drum_pattern" },
            byCategory.Data!["midi_composition_actions"]!.AsArray()
                .Select(item => item!["action"]!.GetValue<string>()).ToArray());
        var generatorCounts = byCategory.Data!["counts"]!["midi_composition_actions"]!.AsObject();
        Assert.Equal(2, generatorCounts["total_before_limit"]!.GetValue<int>());
        Assert.Equal(2, generatorCounts["returned"]!.GetValue<int>());
        Assert.False(generatorCounts["has_more"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Search_LargeLimitReturnsEveryMatchWithoutHasMore()
    {
        using var harness = new ControllerHarness();
        var response = await harness.SendAsync("capabilities.search", new JsonObject { ["limit"] = 500 });
        Assert.Equal(ResultStatus.Ok, response.Status);
        var data = response.Data!.AsObject();
        foreach (var section in Sections)
        {
            var counts = data["counts"]![section]!.AsObject();
            var total = counts["total_before_limit"]!.GetValue<int>();
            var returned = counts["returned"]!.GetValue<int>();
            Assert.Equal(total, returned);
            Assert.Equal(data[section]!.AsArray().Count, returned);
            Assert.False(counts["has_more"]!.GetValue<bool>());
        }
    }

    [Fact]
    public async Task AllCapabilities_SupportLevelsMatchValuesActuallyReturned()
    {
        using var harness = new ControllerHarness();
        var response = await harness.SendAsync("capabilities.list");
        Assert.Equal(ResultStatus.Ok, response.Status);
        var data = response.Data!.AsObject();
        var summary = data["summary"]!["support_levels"]!.GetValue<string>();
        var levels = Sections
            .SelectMany(section => data[section]!.AsArray())
            .Select(item => item!["support_level"]!.GetValue<string>())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        Assert.NotEmpty(levels);
        Assert.All(levels, level => Assert.Contains(level, summary, StringComparison.Ordinal));
        Assert.Contains("full", levels);
        Assert.Contains("command_and_ui", levels);
        Assert.Contains("dynamic", levels);
        Assert.Contains("uia", levels);
        Assert.Contains("guarded_send_input", levels);
        Assert.Contains("command_backed means the binding exists, not that its effect was verified", summary);
    }
}
