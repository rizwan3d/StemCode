# syntax=docker/dockerfile:1.7
# Pinned to the SDK in global.json: the packages.lock.json files record SDK-implicit
# packages (e.g. Microsoft.NET.ILLink.Tasks) whose versions follow the SDK, so a
# floating tag breaks both SDK resolution and --locked-mode restore.
FROM mcr.microsoft.com/dotnet/sdk:10.0.103 AS build
WORKDIR /src

COPY Directory.Build.props global.json StemCode.slnx ./
COPY StemCode/StemCode.csproj StemCode/packages.lock.json StemCode/
COPY StemCode.Web/StemCode.Web.csproj StemCode.Web/packages.lock.json StemCode.Web/
RUN dotnet restore StemCode.Web/StemCode.Web.csproj --locked-mode

COPY StemCode/ StemCode/
COPY StemCode.Web/ StemCode.Web/
RUN dotnet publish StemCode.Web/StemCode.Web.csproj -c Release --no-restore -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
# The agent's tools shell out to git (status, diffs, worktrees, auto-commit) and
# use ripgrep for fast search when it is available.
RUN apt-get update \
    && apt-get install -y --no-install-recommends git ripgrep openssh-client procps ca-certificates \
    && rm -rf /var/lib/apt/lists/* \
    # Mounted repositories are usually owned by a host user; let git operate on them.
    && git config --system --add safe.directory '*'
RUN addgroup --system --gid 10001 stemcode && adduser --system --uid 10001 --ingroup stemcode --home /data/home stemcode \
    && mkdir -p /data/home /workspaces && chown -R stemcode:stemcode /app /data /workspaces
COPY --from=build --chown=stemcode:stemcode /app/publish .
USER stemcode
# HOME lives on the data volume so StemCode's own sessions (used to resume a task
# after a restart), user-level agent-profile.json (MCP servers, tools), logs, and
# git/ssh configuration persist with the web data.
ENV ASPNETCORE_URLS=http://+:8080 \
    STEMCODE_WEB_DATA=/data \
    STEMCODE_WORKSPACE_ROOTS=/workspaces \
    HOME=/data/home \
    DOTNET_EnableDiagnostics=0
EXPOSE 8080
VOLUME ["/data", "/workspaces"]
HEALTHCHECK --interval=30s --timeout=5s --start-period=20s --retries=3 CMD ["dotnet", "StemCode.Web.dll", "--health-check"]
ENTRYPOINT ["dotnet", "StemCode.Web.dll"]
