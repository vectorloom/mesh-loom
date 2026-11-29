#!/usr/bin/env bash
# Builds and tests every services/*/*.slnx (there's no single root solution), then prints a
# per-solution pass/fail/skip summary with totals. Exits non-zero if anything failed.
#
#   ./build-all.sh                  build + every test outside the E2E category
#   MESHLOOM_E2E=1 ./build-all.sh   also the E2E tests, against the running compose stack
#
# Hang protection (Milestone 5 part 0): every dotnet test runs with --blame-hang-timeout and a
# mini dump, and each solution's test step runs under an overall timeout, so a stalled test fails
# its solution (with the dump path printed) instead of hanging the script.
#   MESHLOOM_TEST_HANG_TIMEOUT       per-test hang timeout, default 10m (dotnet test syntax)
#   MESHLOOM_TEST_SOLUTION_TIMEOUT   per-solution, per-pass timeout, default 20m (timeout(1) syntax)
#
# Results land in TestResults/<solution>/<pass>/ (the dotnet test log, .trx files, any hang dump),
# and the summary in TestResults/summary.txt too, which CI shows and uploads
# (.github/workflows/build.yml). Without MESHLOOM_E2E=1 each solution that has E2E tests reports
# its e2e step as SKIP.
set -uo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
hang_timeout="${MESHLOOM_TEST_HANG_TIMEOUT:-10m}"
solution_timeout="${MESHLOOM_TEST_SOLUTION_TIMEOUT:-20m}"
results_root="$repo_root/TestResults"

shopt -s nullglob
solutions=("$repo_root"/services/*/*.sln "$repo_root"/services/*/*.slnx)

summary=()
total_passed=0 total_failed=0 total_skipped=0
steps_failed=0

# record <solution> <pass> <status> <passed> <failed> <skipped> [note]
record() {
  summary+=("$(printf '%-24s %-6s %-5s %7s %7s %7s  %s' "$1" "$2" "$3" "$4" "$5" "$6" "${7:-}")")
  [[ "$3" == "FAIL" ]] && steps_failed=$((steps_failed + 1))
  [[ "$4" =~ ^[0-9]+$ ]] && total_passed=$((total_passed + $4))
  [[ "$5" =~ ^[0-9]+$ ]] && total_failed=$((total_failed + $5))
  [[ "$6" =~ ^[0-9]+$ ]] && total_skipped=$((total_skipped + $6))
  return 0
}

# run_tests <solution path> <name> <pass label> <filter>
run_tests() {
  local sln="$1" name="$2" pass="$3" filter="$4"
  local results="$results_root/$name/$pass"
  local log="$results/dotnet-test.log"
  rm -rf "$results"
  mkdir -p "$results"

  echo "==> Testing ${sln} (${pass})"
  timeout --kill-after=60s "$solution_timeout" \
    dotnet test "$sln" --no-build --nologo --filter "$filter" \
      --blame-hang-timeout "$hang_timeout" --blame-hang-dump-type mini \
      --logger trx --results-directory "$results" 2>&1 | tee "$log"
  local status=${PIPESTATUS[0]}

  # One "Passed!/Failed!  - Failed: n, Passed: n, Skipped: n, Total: n" line per test assembly.
  local passed=0 failed=0 skipped=0 line
  while IFS= read -r line; do
    [[ "$line" =~ Failed:\ +([0-9]+),\ +Passed:\ +([0-9]+),\ +Skipped:\ +([0-9]+) ]] || continue
    failed=$((failed + BASH_REMATCH[1]))
    passed=$((passed + BASH_REMATCH[2]))
    skipped=$((skipped + BASH_REMATCH[3]))
  done < <(grep -E '^(Passed|Failed)!' "$log")

  local note=""
  if [[ $status -eq 124 || $status -eq 137 ]]; then
    note="timed out after $solution_timeout"
  elif grep -q 'The active test run was aborted' "$log"; then
    note="test run aborted (hang or crash)"
  fi

  local dumps
  dumps=$(find "$results" -name '*.dmp' 2>/dev/null)
  if [[ -n "$dumps" ]]; then
    note="${note:+$note; }dump: $(echo "$dumps" | tr '\n' ' ')"
  fi

  if [[ $status -eq 0 ]]; then
    record "$name" "$pass" "PASS" "$passed" "$failed" "$skipped" "$note"
  else
    record "$name" "$pass" "FAIL" "$passed" "$failed" "$skipped" "${note:-exit code $status; log: $log}"
  fi
}

built=()
for sln in "${solutions[@]}"; do
  name="$(basename "${sln%.*}")"
  echo "==> Building ${sln}"
  if dotnet build "$sln" --nologo; then
    built+=("$sln")
  else
    record "$name" "build" "FAIL" "-" "-" "-" "build failed; its tests were not run"
  fi
done

# Per docs/coding-standards.md ("Automated testing"): every solution's tests, without the end-to-end
# ones (Category=E2E), which need the running docker-compose stack.
for sln in "${built[@]}"; do
  run_tests "$sln" "$(basename "${sln%.*}")" "unit" "Category!=E2E"
done

# Opt-in (Milestone 4): with MESHLOOM_E2E=1 and the compose stack up, run the end-to-end tests too,
# against it (docs/architecture.md section 10). Every E2E suite takes the cross-process lock
# tmp/e2e.lock, so two runs never overlap (EndToEndSupport.cs).
# Without it (CI, and the default local run) the E2E suites are reported as skipped, never failed.
for sln in "${built[@]}"; do
  name="$(basename "${sln%.*}")"
  if ! grep -rlq --include='*.cs' 'Trait("Category", "E2E")' "$(dirname "$sln")"; then
    [[ "${MESHLOOM_E2E:-}" == "1" ]] && record "$name" "e2e" "SKIP" "-" "-" "-" "no E2E tests"
  elif [[ "${MESHLOOM_E2E:-}" == "1" ]]; then
    run_tests "$sln" "$name" "e2e" "Category=E2E"
  else
    record "$name" "e2e" "SKIP" "-" "-" "-" "MESHLOOM_E2E not set (needs the compose stack)"
  fi
done

print_summary() {
  printf '%-24s %-6s %-5s %7s %7s %7s  %s\n' "SOLUTION" "STEP" "RESULT" "PASSED" "FAILED" "SKIPPED" "NOTE"
  printf '%s\n' "${summary[@]}"
  printf '%-24s %-6s %-5s %7s %7s %7s\n' "TOTAL" "" "" "$total_passed" "$total_failed" "$total_skipped"
  echo "Failed steps: $steps_failed"
}

echo
echo "==> Summary"
mkdir -p "$results_root"
print_summary | tee "$results_root/summary.txt"

[[ $steps_failed -eq 0 ]]
