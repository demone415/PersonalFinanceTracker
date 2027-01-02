using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace FinanceTracker.Api.Common;

public sealed class ProjectExamplesTransformer : IOpenApiOperationTransformer
{
    public static void Configure(IServiceCollection services) =>
        services.AddOpenApi("v1", options => options.AddOperationTransformer<ProjectExamplesTransformer>());

    public Task TransformAsync(OpenApiOperation operation, OpenApiOperationTransformerContext context, CancellationToken cancellationToken)
    {
        if (context.Description.ActionDescriptor is not ControllerActionDescriptor action ||
            operation.RequestBody?.Content is not { } content || !content.TryGetValue("application/json", out var json))
            return Task.CompletedTask;

        var examples = (action.ControllerName, action.ActionName) switch
        {
            ("Projects", "Create") => new Dictionary<string, IOpenApiExample>
            {
                ["trip"] = Example("Create a project", """{"name":"Japan 2027","description":"Trip expenses","defaultCurrency":"JPY","defaultExchangeRate":0.6}""")
            },
            ("Accruals", "SetProject") => new Dictionary<string, IOpenApiExample>
            {
                ["assign"] = Example("Assign or move", """{"projectId":"018f0000-0000-7000-8000-000000000001"}"""),
                ["detach"] = Example("Detach", """{"projectId":null}""")
            },
            ("Accruals", "SetProjects") => new Dictionary<string, IOpenApiExample>
            {
                ["assign"] = Example("Assign several accruals", """{"accrualIds":["018f0000-0000-7000-8000-000000000002"],"projectId":"018f0000-0000-7000-8000-000000000001"}"""),
                ["detach"] = Example("Detach several accruals", """{"accrualIds":["018f0000-0000-7000-8000-000000000002"],"projectId":null}""")
            },
            _ => null
        };
        if (examples is not null && json is OpenApiMediaType media) media.Examples = examples;
        return Task.CompletedTask;
    }

    private static OpenApiExample Example(string summary, string value) => new() { Summary = summary, Value = JsonNode.Parse(value) };
}
