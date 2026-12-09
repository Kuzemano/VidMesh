using Scalar.AspNetCore;
using VidMesh.Shared;
using VidMesh.StorageNode;

var builder = WebApplication.CreateBuilder(args);
builder.AddVidMeshDefaults();

builder.Services.Configure<NodeOptions>(builder.Configuration.GetSection(NodeOptions.SectionName));
builder.Services.AddSingleton<ChunkStore>();
builder.Services.AddCoordinatorClient();
builder.Services.AddPeerClient();
builder.Services.AddHostedService<HeartbeatService>();
builder.Services.AddHostedService<DiskScrubber>();

var app = builder.Build();
app.UseVidMeshDefaults();

// Create the store now (not on first request) so a bad DataPath fails at startup and old .tmp files are cleaned.
app.Services.GetRequiredService<ChunkStore>();

app.MapScalarApiReference();

app.MapChunkEndpoints();
app.MapReplicationEndpoints();

app.Run();
