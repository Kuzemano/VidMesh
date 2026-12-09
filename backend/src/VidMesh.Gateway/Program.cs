using Microsoft.Extensions.DependencyInjection.Extensions;
using Scalar.AspNetCore;
using VidMesh.Gateway;
using VidMesh.Shared;

var builder = WebApplication.CreateBuilder(args);
builder.AddVidMeshDefaults();

builder.Services.Configure<GatewayOptions>(builder.Configuration.GetSection(GatewayOptions.SectionName));
builder.Services.AddCoordinatorClient();
builder.Services.AddSingleton<ManifestCache>();
builder.Services.AddSingleton<ChunkCache>();
builder.Services.AddSingleton<ChunkFetcher>();
builder.Services.TryAddSingleton(TimeProvider.System);

var app = builder.Build();
app.UseVidMeshDefaults();
app.MapScalarApiReference();

app.MapWatchEndpoints();
app.MapChunkEndpoints();

app.Run();
