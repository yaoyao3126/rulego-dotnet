#!/usr/bin/env bash
# Runs both test suites with coverage, then prints every function at CRAP >= 10 (tools/crap.cs).
# Extra arguments go to crap.cs, e.g. tools/metrics.sh --gate, or --all for every function.
# Reports go to $RULEGO_METRICS (default ~/rulego-metrics); set RULEGO_ARTIFACTS as for any build.
set -euo pipefail
cd "$(dirname "$0")/.."
out="${RULEGO_METRICS:-$HOME/rulego-metrics}"
bin="${RULEGO_ARTIFACTS:-artifacts}/bin"
mkdir -p "$out"
dotnet build RuleGo.slnx -v q -nologo
for t in RuleGo.Tests RuleGo.Server.Tests; do
  dotnet "$bin/$t/debug/$t.dll" --coverage --coverage-output-format cobertura \
    --coverage-output "$t.cobertura.xml" --results-directory "$out" >"$out/$t.log" 2>&1 \
    || { tail -40 "$out/$t.log"; exit 1; }
  grep -A4 'Test run summary' "$out/$t.log"
done
dotnet run tools/crap.cs -- "$@" src -- "$out/RuleGo.Tests.cobertura.xml" "$out/RuleGo.Server.Tests.cobertura.xml"
