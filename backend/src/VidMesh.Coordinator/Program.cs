using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Scalar.AspNetCore;
using VidMesh.Coordinator;
using VidMesh.Shared;

var builder = WebApplication.CreateBuilder(args);
builder.AddVidMeshDefaults();

var connectionString = builder.Configuration.GetConnectionString("Coordinator");
if (string.IsNullOrWhiteSpace(connectionString))
    throw new InvalidOperationException("ConnectionStrings:Coordinator is not configured (expected e.g. \"Data Source=./data/coordinator.db\").");

builder.Services.AddDbContext<CoordinatorDb>(options => options.UseSqlite(connectionString));

builder.Services.Configure<CoordinatorOptions>(builder.Configuration.GetSection(CoordinatorOptions.SectionName));
builder.Services.TryAddSingleton(TimeProvider.System);
builder.Services.AddSingleton<NodeRegistry>();
builder.Services.AddSingleton<ProcessingQueue>();
builder.Services.AddSingleton<FfmpegSegmenter>();
builder.Services.AddSingleton<PlacementService>();
builder.Services.AddNodeClient();
builder.Services.AddHostedService<NodeMonitor>();
builder.Services.AddHostedService<VideoProcessingWorker>();
builder.Services.AddHostedService<RepairService>();

var app = builder.Build();
app.InitializeDatabase();
app.UseVidMeshDefaults();
app.MapScalarApiReference();

app.MapNodeEndpoints();
app.MapVideoEndpoints();
app.MapChunkEndpoints();

app.Run();
