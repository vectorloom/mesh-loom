#!/usr/bin/env bash
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

shopt -s nullglob
solutions=("$repo_root"/services/*/*.sln "$repo_root"/services/*/*.slnx)

for sln in "${solutions[@]}"; do
  echo "==> Building ${sln}"
  dotnet build "$sln" --nologo
done

# Per docs/coding-standards.md ("Automated testing"): grows alongside dotnet build once the
# first test project exists, which it now does for every solution above.
for sln in "${solutions[@]}"; do
  echo "==> Testing ${sln}"
  dotnet test "$sln" --no-build --nologo
done
