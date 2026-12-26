using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace TicketWeave.Server.Infrastructure;

public static class OpenApiSetup
{
    public static void Configure(OpenApiOptions options)
    {
        options.AddDocumentTransformer((document, _, _) =>
        {
            document.Info = new OpenApiInfo
            {
                Title = "TicketWeave API", Version = "v1",
                Description = $"Lab prototype. Writes also need the {Auth.CsrfHeader} header with the token from GET /api/v1/session.",
            };
            document.Servers = [];
            document.Components ??= new OpenApiComponents();
            document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
            document.Components.SecuritySchemes["session"] = new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.ApiKey, In = ParameterLocation.Cookie, Name = "ticketweave-session",
                Description = "Set by POST /api/v1/session. Over HTTPS the name starts with __Host-.",
            };
            document.Components.SecuritySchemes["connection"] = new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.Http, Scheme = "bearer",
                Description = "The key of a connection, shown once by POST /api/v1/connections. For events only.",
            };
            return Task.CompletedTask;
        });
        // .NET describes only its own converters, and the names of choices are read by one of ours.
        options.AddSchemaTransformer((schema, context, _) =>
        {
            var type = context.JsonTypeInfo.Type;
            if (type.IsEnum) schema.Enum = [.. Enum.GetValues(type).Cast<object>().Select(v => (JsonNode)Json.Name(v))];
            else if (Nullable.GetUnderlyingType(type) is { IsEnum: true } choice)
                schema.OneOf = [new OpenApiSchema { Type = JsonSchemaType.Null }, new OpenApiSchemaReference(choice.Name, context.Document)];
            else if (context.JsonTypeInfo.ElementType is { IsEnum: true } item) schema.Items = new OpenApiSchemaReference(item.Name, context.Document);
            return Task.CompletedTask;
        });
        options.AddOperationTransformer((operation, context, _) =>
        {
            var metadata = context.Description.ActionDescriptor.EndpointMetadata;
            var policy = metadata.OfType<IAuthorizeData>().LastOrDefault()?.Policy;
            if (policy is null || metadata.OfType<IAllowAnonymous>().Any()) return Task.CompletedTask;
            operation.Security = [new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference(policy == Policies.Events ? "connection" : "session", context.Document)] = [] }];
            operation.Description = policy switch
            {
                Policies.Admin => "Administrators only.",
                Policies.Staff => "Agents and administrators.",
                Policies.Events => "Another product, with the key of its connection. No cookie and no CSRF token.",
                _ => "Any signed-in user. Requesters reach only their own tickets.",
            };
            return Task.CompletedTask;
        });
    }
}
