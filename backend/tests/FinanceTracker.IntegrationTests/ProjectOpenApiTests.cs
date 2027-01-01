using System.Text.Json.Nodes;
using FinanceTracker.Api.Common;
using FinanceTracker.Api.Controllers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace FinanceTracker.IntegrationTests;

public sealed class ProjectOpenApiTests
{
    [Fact]
    public async Task GeneratedDocument_ContainsProjectRequestExamples()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddControllers().AddApplicationPart(typeof(ProjectsController).Assembly);
        ProjectExamplesTransformer.Configure(builder.Services);
        await using var app = builder.Build();
        app.MapControllers();
        app.MapOpenApi();
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var client = new HttpClient { BaseAddress = new Uri(address) };
        var document = JsonNode.Parse(await client.GetStringAsync("/openapi/v1.json"))!;
        var paths = document["paths"]!;
        var create = paths["/api/v1/projects"]!["post"]!["requestBody"]!["content"]!["application/json"]!["examples"]!["trip"]!["value"]!;
        Assert.Equal("Japan 2027", (string?)create["name"]);
        Assert.Equal(0.6m, (decimal?)create["defaultExchangeRate"]);
        var examples = paths["/api/v1/accruals/{id}/project"]!["put"]!["requestBody"]!["content"]!["application/json"]!["examples"]!;
        Assert.True(Guid.TryParse((string?)examples["assign"]!["value"]!["projectId"], out _));
        var detach = examples["detach"]!["value"]!.AsObject();
        Assert.True(detach.ContainsKey("projectId"));
        Assert.Null(detach["projectId"]);
    }
}
