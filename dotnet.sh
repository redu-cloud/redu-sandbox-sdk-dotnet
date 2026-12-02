#!/bin/sh
# Runs dotnet in the pinned .NET 8 SDK image, as the calling user, with the NuGet cache kept on the host.
# Usage: ./dotnet.sh test, ./dotnet.sh pack src/Redu.Sandbox.Sdk -c Release, ...
# REDU_NUGET_CACHE overrides where the NuGet packages are kept (default: ~/.cache/redu-sandbox-sdk-dotnet/nuget).
set -eu
IMAGE=mcr.microsoft.com/dotnet/sdk:8.0.410
HERE=$(cd "$(dirname "$0")" && pwd)
CACHE=${REDU_NUGET_CACHE:-$HOME/.cache/redu-sandbox-sdk-dotnet/nuget}
mkdir -p "$CACHE"
# HOME is a tmpfs owned by the user (docker would make it root's to hold the cache mount); the cache sits inside it.
exec docker run --rm --memory 2g \
  --user "$(id -u):$(id -g)" \
  --tmpfs "/tmp/home:rw,exec,uid=$(id -u),gid=$(id -g),mode=0755" \
  --tmpfs "/tmp/home/.nuget:rw,uid=$(id -u),gid=$(id -g),mode=0755" \
  -e HOME=/tmp/home \
  -e DOTNET_CLI_TELEMETRY_OPTOUT=1 \
  -e DOTNET_NOLOGO=1 \
  -e DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 \
  -v "$CACHE:/tmp/home/.nuget/packages" \
  -v "$HERE:/work" -w /work \
  "$IMAGE" dotnet "$@"
