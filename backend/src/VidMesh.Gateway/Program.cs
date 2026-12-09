using Scalar.AspNetCore;
using VidMesh.Shared;

var builder = WebApplication.CreateBuilder(args);
builder.AddVidMeshDefaults();

var app = builder.Build();
app.UseVidMeshDefaults();
app.MapScalarApiReference();

// Endpoints are mapped here in later phases.

app.Run();
