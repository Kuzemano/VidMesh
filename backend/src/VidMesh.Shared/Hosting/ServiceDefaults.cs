using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace VidMesh.Shared;

/// <summary>
/// Setup shared by Coordinator, Gateway and StorageNode, so each Program.cs stays short
/// and the three services can't drift apart.
/// (Scalar's UI is mapped in each service: it's a package only the web projects reference.)
/// </summary>
public static class ServiceDefaults
{
    public const string AllowedOriginsKey = "Cors:AllowedOrigins";

    /// <summary>Registers services. Call before <c>builder.Build()</c>.</summary>
    public static WebApplicationBuilder AddVidMeshDefaults(this WebApplicationBuilder builder)
    {
        // Enums travel as "Ready", not 1 (the frontend contract promises strings).
        builder.Services.ConfigureHttpJsonOptions(o =>
            o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

        // The shared secret and the outgoing-request handler (Task 1.5).
        builder.Services.Configure<ClusterOptions>(builder.Configuration.GetSection(ClusterOptions.SectionName));
        builder.Services.AddTransient<ClusterKeyHandler>();

        builder.Services.AddOpenApi();

        // Browser access for the frontend. No configured origins = no browser is allowed.
        var origins = builder.Configuration.GetSection(AllowedOriginsKey).Get<string[]>() ?? [];
        builder.Services.AddCors(o => o.AddDefaultPolicy(p => p
            .WithOrigins(origins)
            .AllowAnyHeader()
            .AllowAnyMethod()
            .WithExposedHeaders("X-Served-By")));

        return builder;
    }

    /// <summary>Configures the pipeline. Call right after <c>builder.Build()</c>, before mapping endpoints.</summary>
    public static WebApplication UseVidMeshDefaults(this WebApplication app)
    {
        // Every unhandled exception becomes a logged error + { "error": "..." }, never a stack trace.
        app.UseExceptionHandler(errors => errors.Run(async context =>
        {
            var exception = context.Features.Get<IExceptionHandlerFeature>()?.Error;

            // Bad input the framework rejected itself (malformed body, upload over the size limit)
            // is the caller's mistake, not a server failure: keep its 4xx status.
            if (exception is BadHttpRequestException bad)
            {
                context.Response.StatusCode = bad.StatusCode;
                await context.Response.WriteAsJsonAsync(new ErrorResponse(bad.Message));
                return;
            }

            context.RequestServices.GetRequiredService<ILoggerFactory>()
                .CreateLogger("VidMesh.UnhandledException")
                .LogError(exception, "Unhandled exception on {Method} {Path}", context.Request.Method, context.Request.Path);

            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            await context.Response.WriteAsJsonAsync(new ErrorResponse("internal error"));
        }));

        // Errors the framework produces itself (unknown route -> 404, wrong content type -> 415, ...) have an empty body.
        // Give them the same { "error": "..." } shape as every error we write by hand. Responses that already have a body
        // (all of ours) are left alone.
        app.UseStatusCodePages(async context =>
        {
            var response = context.HttpContext.Response;
            var reason = ReasonPhrases.GetReasonPhrase(response.StatusCode).ToLowerInvariant();
            await response.WriteAsJsonAsync(new ErrorResponse(string.IsNullOrEmpty(reason) ? "error" : reason));
        });

        // Must come before the endpoints are mapped, or CORS headers are not added.
        app.UseCors();

        app.MapOpenApi();

        return app;
    }
}
