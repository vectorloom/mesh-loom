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
# first test project exists, which it now does for every solution above. End-to-end tests
# (Category=E2E) need the running docker-compose stack, so they're left out of this pass.
for sln in "${solutions[@]}"; do
  echo "==> Testing ${sln}"
  dotnet test "$sln" --no-build --nologo --filter "Category!=E2E"
done

# Opt-in (Milestone 4): with MESHLOOM_E2E=1 and the compose stack up, run the end-to-end tests
# too, against it (docs/architecture.md section 10).
if [[ "${MESHLOOM_E2E:-}" == "1" ]]; then
  for sln in "${solutions[@]}"; do
    if grep -rlq --include='*.cs' 'Trait("Category", "E2E")' "$(dirname "$sln")"; then
      echo "==> End-to-end testing ${sln} against the compose stack"
      dotnet test "$sln" --no-build --nologo --filter "Category=E2E"
    fi
  done
fi
