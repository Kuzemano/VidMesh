# syntax=docker/dockerfile:1
# Build context is the backend/ folder (so VidMesh.Shared and global.json are available):
#   docker build -f src/VidMesh.StorageNode/Dockerfile backend/

# ---- build stage: the full SDK ----
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Restore first, from the project files only: code changes then don't re-download NuGet packages on every build.
COPY global.json ./
COPY src/VidMesh.Shared/VidMesh.Shared.csproj src/VidMesh.Shared/
COPY src/VidMesh.StorageNode/VidMesh.StorageNode.csproj src/VidMesh.StorageNode/
RUN dotnet restore src/VidMesh.StorageNode/VidMesh.StorageNode.csproj

COPY src/VidMesh.Shared/ src/VidMesh.Shared/
COPY src/VidMesh.StorageNode/ src/VidMesh.StorageNode/
RUN dotnet publish src/VidMesh.StorageNode/VidMesh.StorageNode.csproj -c Release -o /app --no-restore

# ---- runtime stage: Ubuntu 24.04 + the ASP.NET runtime only ----
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
USER root
# /data/chunks is where this node keeps its chunks (mounted as a volume: the "disk" of the node).
RUN mkdir -p /data/chunks && chown -R $APP_UID /data
WORKDIR /app
COPY --from=build /app .
# The image's default user is non-root ("app"). A named volume copies the owner of its folder from the image
# when it is first created, so the folders above are created and handed to that user here.
USER $APP_UID
ENTRYPOINT ["dotnet", "VidMesh.StorageNode.dll"]
