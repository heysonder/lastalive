#!/bin/sh
# Builds publish/Flick.exe (single file, no .NET install needed on the PC). Works from macOS.
set -e
export PATH="$HOME/.dotnet:$PATH" DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
cd "$(dirname "$0")"
dotnet run --project tests/Flick.Tests
rm -rf publish
dotnet publish src/Flick -c Release -r win-x64 --self-contained \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:EnableCompressionInSingleFile=true -p:DebugType=none -o publish
rm -f publish/*.xml
ls -lh publish/Flick.exe
