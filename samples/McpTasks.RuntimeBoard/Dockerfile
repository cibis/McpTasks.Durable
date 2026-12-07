# The runtime board image (REF-014). Build from the repository root:
#   docker build -f samples/McpTasks.RuntimeBoard/Dockerfile -t mcptasks-runtime-board .

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /repo
COPY global.json Directory.Build.props Directory.Packages.props .editorconfig ./
COPY samples/.editorconfig samples/
COPY samples/McpTasks.RuntimeBoard/ samples/McpTasks.RuntimeBoard/
RUN dotnet publish samples/McpTasks.RuntimeBoard/McpTasks.RuntimeBoard.csproj \
    --configuration Release --output /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out ./
USER $APP_UID
EXPOSE 8090
ENTRYPOINT ["/app/runtime-board"]
