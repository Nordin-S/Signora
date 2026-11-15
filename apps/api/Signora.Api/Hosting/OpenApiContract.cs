using System.Reflection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.OpenApi;

namespace Signora.Api.Hosting;

/// <summary>
/// The committed OpenAPI contract, <c>packages/contracts/openapi.json</c> (api-spec.md §1, D22).
/// Code-first: <c>dotnet build</c> starts the app under the GetDocument tool, which reads the
/// document from the endpoints and writes it. Nothing serves it at runtime.
/// </summary>
internal static class OpenApiContract
{
    /// <summary>True while the build generates the document rather than a host running the API.</summary>
    public static bool IsGenerating { get; } = Assembly.GetEntryAssembly()?.GetName().Name == "GetDocument.Insider";

    /// <summary>
    /// Builder options. While generating, the app starts as Development (no secret files, no
    /// production host names), and no first-start bootstrap runs. The tool never starts a server
    /// and never touches the database, so the build needs neither.
    /// </summary>
    public static WebApplicationOptions BuilderOptions(string[] args) =>
        IsGenerating
            ? new WebApplicationOptions { Args = args, EnvironmentName = Environments.Development }
            : new WebApplicationOptions { Args = args };

    public static WebApplicationBuilder AddOpenApiContract(this WebApplicationBuilder builder)
    {
        if (IsGenerating)
        {
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Bootstrap:OrganizationName"] = null,
                ["Bootstrap:OwnerEmail"] = null,
            });
        }

        builder.Services.AddOpenApi(options =>
        {
            options.AddDocumentTransformer((document, _, _) =>
            {
                document.Info.Title = "Signora API";
                document.Info.Version = "v1";
                // Clients call their own origin; the generating host's address means nothing.
                document.Servers = [];
                return Task.CompletedTask;
            });
            options.AddSchemaTransformer((schema, context, _) =>
            {
                if (context.JsonTypeInfo.Type.IsAssignableTo(typeof(ProblemDetails)))
                {
                    AddProblemExtensions(schema);
                }

                return Task.CompletedTask;
            });
        });
        return builder;
    }

    /// <summary>
    /// The members <see cref="Errors.Problems"/> adds to every problem, validation problems
    /// included (api-spec.md §5).
    /// </summary>
    private static void AddProblemExtensions(OpenApiSchema schema)
    {
        schema.Properties ??= new Dictionary<string, IOpenApiSchema>();
        schema.Properties["code"] = new OpenApiSchema { Type = JsonSchemaType.String, Description = "Stable error code, such as not_found." };
        schema.Properties["traceId"] = new OpenApiSchema { Type = JsonSchemaType.String, Description = "Trace ID, as in the JSON logs." };
        schema.Required ??= new HashSet<string>();
        schema.Required.Add("code");
        schema.Required.Add("traceId");
    }
}
