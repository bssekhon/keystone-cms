#!/usr/bin/env bash
# Builds and tests everything that needs no NuGet packages (no SQL Server store, built-in test runner).
set -euo pipefail
cd "$(dirname "$0")"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
args=(-p:KeystoneOffline=true -p:RestoreConfigFile="$PWD/nuget.offline.config" -v q -nologo)
for p in src/Keystone.Core src/Keystone.Cm src/Keystone.Cd tests/Keystone.Tests; do dotnet build "$p" "${args[@]}"; done
dotnet tests/Keystone.Tests/bin/Debug/net10.0/Keystone.Tests.dll
