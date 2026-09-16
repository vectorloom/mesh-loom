#!/usr/bin/env bash
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

shopt -s nullglob
solutions=("$repo_root"/services/*/*.sln "$repo_root"/services/*/*.slnx)

for sln in "${solutions[@]}"; do
  echo "==> Building ${sln}"
  dotnet build "$sln" --nologo
done
