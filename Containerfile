# syntax=docker/dockerfile:1@sha256:572cebbc2b15e6f84c077742952674889cb63cd5e9b80abdffcbe587b6f19183
#
# Multi-stage build, run by CI as `docker buildx build -f Containerfile .` for linux/amd64 and
# linux/arm64, each on its own kind of machine. Both base images are pinned by digest; Renovate moves tag
# and digest together. The SDK must equal the one of mise.toml and global.json (`mise run lint` checks it).

# Of the machine that builds: the SDK does not support emulation, and what it makes runs on both architectures.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0.405-resolute@sha256:2f692499d06717e99ff5015fa81fb7b62850abcff58bb3934f453d1c3c300995 AS build
WORKDIR /src
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
# A layer of its own, kept until the dependencies change. packages.lock.json has their checksums.
COPY .editorconfig Directory.*.props global.json nuget.config ./
COPY Service/Service.csproj Service/packages.lock.json ./Service/
RUN dotnet restore Service --locked-mode
# Only what the build needs; add a COPY here (and to .dockerignore) for files the app reads.
COPY Service ./Service
RUN --network=none dotnet publish Service --no-restore --configuration Release --output /out -maxcpucount:2 -p:UseAppHost=false

# chiseled Ubuntu: .NET without its SDK, no shell, no package manager; CA certificates, but no ICU and no time zones.
FROM mcr.microsoft.com/dotnet/aspnet:10.0.16-resolute-chiseled@sha256:46ef8465d7570b0068477c94d96184cd7eab8c2413050aa7ea1f9f92e7018c9a
WORKDIR /app
# The texts that the licences of the packages ask for. That of .NET is in its image.
COPY licenses /licenses
COPY --from=build /out ./
USER 65532:65532
ENTRYPOINT ["/usr/bin/dotnet", "/app/app.dll"]
