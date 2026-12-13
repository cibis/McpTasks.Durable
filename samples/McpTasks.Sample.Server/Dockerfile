# The sample server image. Build from the repository root:
#   docker build -f samples/McpTasks.Sample.Server/Dockerfile -t mcptasks-sample-server .
#
# /app/mcp-server           serves
# /app/mcp-server migrate   applies the schema (the migrate job)
# /app/mcp-server prestop   starts the drain of the running server (preStop hook)

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /repo

# Restore on the project files alone, so that a source change does not restore again.
COPY global.json Directory.Build.props Directory.Packages.props .editorconfig ./
COPY src/Directory.Build.props src/
COPY src/McpTasks.Durable/McpTasks.Durable.csproj src/McpTasks.Durable/
COPY src/McpTasks.Durable.PostgreSql/McpTasks.Durable.PostgreSql.csproj src/McpTasks.Durable.PostgreSql/
COPY src/McpTasks.Durable.SqlServer/McpTasks.Durable.SqlServer.csproj src/McpTasks.Durable.SqlServer/
COPY src/McpTasks.Durable.AzureServiceBus/McpTasks.Durable.AzureServiceBus.csproj src/McpTasks.Durable.AzureServiceBus/
COPY samples/McpTasks.Sample.Server/McpTasks.Sample.Server.csproj samples/McpTasks.Sample.Server/
RUN dotnet restore samples/McpTasks.Sample.Server/McpTasks.Sample.Server.csproj

# README.md is packed into the library packages' metadata.
COPY README.md ./
COPY samples/ samples/
COPY src/ src/
RUN dotnet publish samples/McpTasks.Sample.Server/McpTasks.Sample.Server.csproj \
    --configuration Release --no-restore --output /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out ./
# The unprivileged user of the base image. prestop must run as the same user as the server.
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["/app/mcp-server"]
