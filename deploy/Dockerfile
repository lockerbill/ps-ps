# syntax=docker/dockerfile:1

# --platform=$BUILDPLATFORM pins the SDK stage to the machine actually running the build, never emulated: the
# publish below cross-compiles for TARGETARCH instead of running the whole SDK under QEMU, which is what makes
# an arm64 image buildable on an amd64 CI runner (and vice versa) in reasonable time (M11.8; FS §19 "one Docker
# image (linux/amd64, linux/arm64)"). Buildx sets both platform args; TARGETARCH is one of Docker's own
# ("amd64"/"arm64"), and `dotnet publish -a` has accepted those spellings directly since .NET 6 (verified
# against this image's own SDK: `-a amd64` resolves to `linux-x64`, `-a arm64` to `linux-arm64`).
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
ARG VERSION=0.0.0-dev
WORKDIR /src
COPY global.json Directory.Build.props Directory.Build.targets Directory.Packages.props psps.sln ./
COPY src/ src/
RUN dotnet restore src/Psps.Cli/Psps.Cli.csproj -a $TARGETARCH
# IncludeSourceRevisionInInformationalVersion=false: this build context never has .git (dockerignore keeps it
# out), so the SDK's own +<sourcerevisionid> suffix is already absent here — set explicitly anyway (fix round
# 1, fold-in a) so a release image's version string is never accidentally suffixed by a future context change,
# and so every release-shaped publish (this, the CLI matrix, VersionTests.cs's Release fact) states the same
# guarantee instead of leaving it to fall out of the current .dockerignore by accident.
RUN dotnet publish src/Psps.Cli/Psps.Cli.csproj -c Release -o /out --no-restore \
    -a $TARGETARCH -p:Version=$VERSION -p:InformationalVersion=$VERSION \
    -p:IncludeSourceRevisionInInformationalVersion=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
ARG VERSION=0.0.0-dev
ARG REVISION=
ARG SOURCE=https://github.com/lockerbill/ps-ps
LABEL org.opencontainers.image.source=$SOURCE \
      org.opencontainers.image.version=$VERSION \
      org.opencontainers.image.revision=$REVISION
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
