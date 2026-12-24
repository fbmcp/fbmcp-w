// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Fbmcp.Config.Loading;
using Fbmcp.Config.Model;
using Fbmcp.Config.Validation;
using Xunit;

namespace Fbmcp.Pipeline.Tests;

public sealed class HotelDeriveTests
{
    [Fact]
    public void Config_validator_accepts_dateDiffDays()
    {
        const string json = """
        {
          "schemaVersion": 10,
          "id": "hotel-bookings",
          "extract": { "kind": "file" },
          "parse": { "parser": "csv", "settings": { "header": true } },
          "derive": [
            { "name": "nights", "dateDiffDays": { "from": "arrival_date", "to": "departure_date" } },
            { "name": "lead_time_band", "dateDiffDays": { "from": "booking_date", "to": "arrival_date" },
              "buckets": [ { "min": 0, "max": 8, "label": "0-7 d" }, { "min": 8, "label": "8+ d" } ] }
          ],
          "report": {
            "attributes": [ "booking_id", "arrival_date", "departure_date", "booking_date", "room_revenue" ],
            "reporters": [ { "type": "csv", "path": "out.csv" } ]
          }
        }
        """;

        LoadedConfig<WorkflowConfig> wf = ConfigLoader.LoadWorkflow("hotel-bookings.json", null, JsonNode.Parse(json)!.AsObject());
        IReadOnlyList<ConfigIssue> issues = ConfigValidator.ValidateWorkflow(wf);
        Assert.DoesNotContain(issues, i => i.Severity == IssueSeverity.Error);
    }
}
