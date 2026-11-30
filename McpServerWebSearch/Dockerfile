# syntax=docker/dockerfile:1

# Stage 1: Restore dependencies
FROM base-sdk:latest AS dependencies
COPY ["McpServerWebSearch/McpServerWebSearch.csproj", "McpServerWebSearch/"]
RUN dotnet restore "McpServerWebSearch/McpServerWebSearch.csproj"

# Stage 2: Publish
FROM dependencies AS publish
ARG BUILD_CONFIGURATION=Release
COPY ["McpServerWebSearch/", "McpServerWebSearch/"]
WORKDIR "/src/McpServerWebSearch"
RUN dotnet publish "./McpServerWebSearch.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false /p:BuildProjectReferences=false --no-restore

# Stage 3: Final runtime image (browser runs in Camoufox sidecar)
FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS final
WORKDIR /app
# The Node that Playwright's .NET client starts (its driver) needs libatomic, which this image lacks.
RUN apt-get update \
 && apt-get install -y --no-install-recommends libatomic1 \
 && rm -rf /var/lib/apt/lists/*
COPY --from=publish /app/publish .
# Run once here: a driver that cannot start can hang every browse, so it fails the build instead.
RUN chmod -R +x .playwright/ \
 && .playwright/node/*/node .playwright/package/cli.js --version
# The server names both its listeners itself (Listeners in appsettings.json); the image's default
# port would only be overridden, with a warning on every start.
ENV ASPNETCORE_HTTP_PORTS=
USER $APP_UID
ENTRYPOINT ["dotnet", "McpServerWebSearch.dll"]
