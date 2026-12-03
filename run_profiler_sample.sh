#!/usr/bin/env bash
set -euo pipefail

root_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

exec sudo env \
  DOTNET_TieredPGO=0 \
  DOTNET_PerfMapEnabled=3 \
  DOTNET_PerfMapStubGranularity=3 \
  DOTNET_JitFramed=1 \
  DOTNET_EnableWriteXorExecute=0 \
  "$(command -v dotnet)" run -c Release \
  --project "$root_dir/src/Picollo.Runner/Picollo.Runner.csproj"
