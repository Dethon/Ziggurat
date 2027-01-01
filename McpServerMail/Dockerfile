# syntax=docker/dockerfile:1
FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS base
USER $APP_UID
WORKDIR /app

FROM base-sdk:latest AS dependencies
COPY ["Mcp.Tables/Mcp.Tables.csproj", "Mcp.Tables/"]
COPY ["McpServerMail/McpServerMail.csproj", "McpServerMail/"]
RUN dotnet restore "McpServerMail/McpServerMail.csproj"

FROM dependencies AS publish
ARG BUILD_CONFIGURATION=Release
# Not among the projects base-sdk builds, so it is built here, before a publish that builds no reference.
COPY ["Mcp.Tables/", "Mcp.Tables/"]
RUN dotnet build "Mcp.Tables/Mcp.Tables.csproj" -c $BUILD_CONFIGURATION --no-restore /p:BuildProjectReferences=false
COPY ["McpServerMail/", "McpServerMail/"]
WORKDIR "/src/McpServerMail"
# DuckDB (the index's queries) ships a native library per platform, a few hundred MB together; a
# Linux container loads only a Linux one.
RUN dotnet publish "./McpServerMail.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false /p:BuildProjectReferences=false --no-restore \
 && rm -rf /app/publish/runtimes/osx* /app/publish/runtimes/win*

FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .
ENTRYPOINT ["dotnet", "McpServerMail.dll"]
