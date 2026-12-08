# syntax=docker/dockerfile:1.7
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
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
RUN addgroup --system --gid 10001 stemcode && adduser --system --uid 10001 --ingroup stemcode stemcode \
    && mkdir -p /data /workspaces && chown -R stemcode:stemcode /app /data /workspaces
COPY --from=build --chown=stemcode:stemcode /app/publish .
USER stemcode
ENV ASPNETCORE_URLS=http://+:8080 \
    STEMCODE_WEB_DATA=/data \
    STEMCODE_WORKSPACE_ROOTS=/workspaces \
    DOTNET_EnableDiagnostics=0
EXPOSE 8080
VOLUME ["/data", "/workspaces"]
HEALTHCHECK --interval=30s --timeout=5s --start-period=20s --retries=3 CMD ["dotnet", "StemCode.Web.dll", "--health-check"]
ENTRYPOINT ["dotnet", "StemCode.Web.dll"]
