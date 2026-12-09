# syntax=docker/dockerfile:1
# Build context is the backend/ folder (so VidMesh.Shared and global.json are available):
#   docker build -f src/VidMesh.Coordinator/Dockerfile backend/

# ---- build stage: the full SDK ----
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Restore first, from the project files only: code changes then don't re-download NuGet packages on every build.
COPY global.json ./
COPY src/VidMesh.Shared/VidMesh.Shared.csproj src/VidMesh.Shared/
COPY src/VidMesh.Coordinator/VidMesh.Coordinator.csproj src/VidMesh.Coordinator/
RUN dotnet restore src/VidMesh.Coordinator/VidMesh.Coordinator.csproj

COPY src/VidMesh.Shared/ src/VidMesh.Shared/
COPY src/VidMesh.Coordinator/ src/VidMesh.Coordinator/
RUN dotnet publish src/VidMesh.Coordinator/VidMesh.Coordinator.csproj -c Release -o /app --no-restore

# ---- runtime stage: Ubuntu 24.04 + the ASP.NET runtime only ----
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
USER root
# ffmpeg cuts the uploaded videos; /data holds the SQLite database; /tmp/vidmesh holds uploads while they are processed.
RUN apt-get update \
 && apt-get install -y --no-install-recommends ffmpeg \
 && rm -rf /var/lib/apt/lists/* \
 && mkdir -p /data /tmp/vidmesh \
 && chown -R $APP_UID /data /tmp/vidmesh
WORKDIR /app
COPY --from=build /app .
# The image's default user is non-root ("app"). A named volume copies the owner of its folder from the image
# when it is first created, so the folders above are created and handed to that user here.
USER $APP_UID
ENTRYPOINT ["dotnet", "VidMesh.Coordinator.dll"]
