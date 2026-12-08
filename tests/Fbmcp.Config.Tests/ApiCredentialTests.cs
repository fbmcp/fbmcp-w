// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Fbmcp.Config.Loading;
using Fbmcp.Config.Model;

namespace Fbmcp.Config.Tests;

/// <summary>fbmcp-w attaches its own credential to reporters that send to fbmcp-c, so configs never name the token.</summary>
public sealed class ApiCredentialTests
{
    private static readonly ApiCredential Bearer = new(new Uri("https://api.example.test"), RemoteAuthType.Bearer, "X-Api-Key", "secret");

    private static JsonObject Http(string url, JsonObject? auth = null) => new()
    {
        ["type"] = "http",
        ["url"] = url,
        ["auth"] = auth,
    };

    [Fact]
    public void Reporters_to_the_api_get_the_credential_and_others_do_not()
    {
        var workflow = new WorkflowConfig
        {
            Report = new JsonObject { ["reporters"] = new JsonArray(Http("https://api.example.test/ingest/rows"), Http("https://siem.example.test/in")) },
            Summary = new SummaryConfig { Reporters = [Http("https://API.example.test:443/ingest/summaries")] },
            Categories = new CategoriesConfig { Reporters = [Http("https://api.example.test:8443/ingest/categories")] },
            Rules = new RulesConfig { RowReporters = [Http("http://api.example.test/ingest/rules")] },
        };

        WorkflowConfig attached = Bearer.Attach(workflow);

        Assert.Equal("secret", (string?)attached.Report["reporters"]![0]!["auth"]!["token"]);
        Assert.Null(attached.Report["reporters"]![1]!["auth"]);
        Assert.Equal("secret", (string?)attached.Summary.Reporters[0]!["auth"]!["token"]);
        Assert.Null(attached.Categories.Reporters[0]!["auth"]); // another port
        Assert.Null(attached.Rules!.RowReporters[0]!["auth"]); // another scheme
        Assert.Null(workflow.Report["reporters"]![0]!["auth"]); // the original is not changed
    }

    [Fact]
    public void Auth_a_config_names_itself_is_replaced()
    {
        var workflow = new WorkflowConfig
        {
            Summary = new SummaryConfig
            {
                Reporters = [Http("https://api.example.test/ingest/summaries", new JsonObject { ["type"] = "basic", ["username"] = "x", ["password"] = "y" })],
            },
        };
        JsonNode auth = Bearer.Attach(workflow).Summary.Reporters[0]!["auth"]!;
        Assert.Equal("bearer", (string?)auth["type"]);
        Assert.Equal("secret", (string?)auth["token"]);
        Assert.Null(auth["password"]);
    }

    [Fact]
    public void Api_keys_go_in_their_header()
    {
        var key = Bearer with { Type = RemoteAuthType.ApiKey };
        var workflow = new WorkflowConfig { Summary = new SummaryConfig { Reporters = [Http("https://api.example.test/ingest/summaries")] } };
        JsonNode reporter = key.Attach(workflow).Summary.Reporters[0]!;
        Assert.Null(reporter["auth"]);
        Assert.Equal("secret", (string?)reporter["headers"]!["X-Api-Key"]);
    }
}
