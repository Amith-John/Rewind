#!/usr/bin/env bash
# Builds once, then runs every test project at the same time. Extra arguments go to "dotnet test".
cd "$(dirname "$0")/.." && export PATH="/c/Program Files/dotnet:$PATH" DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
out=$(dotnet build Rewind.sln -v q -clp:NoSummary 2>&1) || { echo "$out" | grep -E "error" | sort -u | head -${ERRORS:-15}; echo "BUILD FAILED"; exit 1; }
pids=()
for p in tests/*/; do dotnet test "$p" --no-build -v q "$@" & pids+=($!); done
rc=0; for p in "${pids[@]}"; do wait "$p" || rc=1; done
exit $rc
