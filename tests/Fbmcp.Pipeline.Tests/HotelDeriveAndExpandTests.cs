// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Fbmcp.Config.Loading;
using Fbmcp.Config.Model;
using Fbmcp.Config.Validation;
using Xunit;

namespace Fbmcp.Pipeline.Tests;

public sealed class HotelDeriveAndExpandTests
{
    [Fact]
    public void Config_validator_accepts_dateDiffDays_and_expand()
    {
        const string json = """
        {
          "schemaVersion": 10,
          "id": "hotel-bookings-expanded",
          "extract": { "kind": "file" },
          "parse": { "parser": "csv", "settings": { "header": true } },
          "derive": [
            { "name": "nights", "dateDiffDays": { "from": "arrival_date", "to": "departure_date" } },
            { "name": "lead_time_band", "dateDiffDays": { "from": "booking_date", "to": "arrival_date" },
              "buckets": [ { "min": 0, "max": 8, "label": "0-7 d" }, { "min": 8, "label": "8+ d" } ] }
          ],
          "expand": {
            "startAttr": "arrival_date",
            "endAttr": "departure_date",
            "nightAttr": "stay_date",
            "splitAttrs": [ "room_revenue" ],
            "maxNights": 90
          },
          "report": {
            "attributes": [ "booking_id", "arrival_date", "departure_date", "booking_date", "room_revenue" ],
            "reporters": [ { "type": "csv", "path": "out.csv" } ]
          }
        }
        """;

        LoadedConfig<WorkflowConfig> wf = ConfigLoader.LoadWorkflow("hotel-bookings-expanded.json", null, JsonNode.Parse(json)!.AsObject());
        IReadOnlyList<ConfigIssue> issues = ConfigValidator.ValidateWorkflow(wf);
        Assert.DoesNotContain(issues, i => i.Severity == IssueSeverity.Error);
    }

    [Fact]
    public void StayNightExpander_explodes_multi_night_booking_and_prorates_revenue()
    {
        var row = new Dictionary<string, string?>
        {
            ["booking_id"] = "B-100",
            ["arrival_date"] = "2026-07-30",
            ["departure_date"] = "2026-08-02",
            ["room_revenue"] = "450",
        };
        var cfg = new ExpandConfig
        {
            StartAttr = "arrival_date",
            EndAttr = "departure_date",
            NightAttr = "stay_date",
            SplitAttrs = ["room_revenue"],
        };

        var nights = StayNightExpander.Expand(row, cfg);
        Assert.Equal(3, nights.Count);
        Assert.Equal("2026-07-30", nights[0]["stay_date"]);
        Assert.Equal("2026-07-31", nights[1]["stay_date"]);
        Assert.Equal("2026-08-01", nights[2]["stay_date"]);
        Assert.All(nights, n => Assert.Equal("150", n["room_revenue"]));
        Assert.Equal("1", nights[0]["night_index"]);
        Assert.Equal("3", nights[2]["night_index"]);
    }

    [Fact]
    public void StayNightExpander_respects_maxNights_cap()
    {
        var row = new Dictionary<string, string?>
        {
            ["arrival_date"] = "2026-01-01",
            ["departure_date"] = "2026-12-31",
            ["room_revenue"] = "1000",
        };
        var cfg = new ExpandConfig
        {
            StartAttr = "arrival_date",
            EndAttr = "departure_date",
            MaxNights = 10,
            SplitAttrs = ["room_revenue"],
        };

        var nights = StayNightExpander.Expand(row, cfg);
        Assert.Equal(10, nights.Count);
        Assert.Equal("100", nights[0]["room_revenue"]);
    }
}
