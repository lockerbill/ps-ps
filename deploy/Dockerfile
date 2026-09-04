# syntax=docker/dockerfile:1
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props Directory.Build.targets Directory.Packages.props psps.sln ./
COPY src/ src/
RUN dotnet restore src/Psps.Cli/Psps.Cli.csproj
RUN dotnet publish src/Psps.Cli/Psps.Cli.csproj -c Release -o /out --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
RUN apt-get update && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/* \
    && groupadd -r psps && useradd -r -g psps -d /data psps \
    && mkdir -p /data && chown psps:psps /data
WORKDIR /app
COPY --from=build /out/ ./
USER psps
VOLUME ["/data"]
EXPOSE 8080
ENV PSPS_DATADIR=/data DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=0
HEALTHCHECK --interval=30s --timeout=5s --start-period=20s CMD curl -f http://localhost:8080/healthz || exit 1
ENTRYPOINT ["dotnet", "psps.dll"]
# The listen address comes from server.listen (default http://0.0.0.0:8080); override with PSPS_SERVER__LISTEN.
CMD ["serve", "--data-dir", "/data"]
