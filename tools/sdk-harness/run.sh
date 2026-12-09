#!/usr/bin/env bash
# Runs every scenario against sdk-luau/CombatTelemetry.lua on the real Luau VM.
# Outputs land in tools/sdk-harness/out/*.json (batches are then checked by the .NET decoder test).
set -euo pipefail
cd "$(dirname "$0")"
cargo build --release --quiet
mkdir -p out
fail=0
for scenario in scenarios/*.luau; do
  name=$(basename "$scenario" .luau)
  if ./target/release/sdk-harness prelude.luau ../../sdk-luau/CombatTelemetry.lua "$scenario" "out/$name.json" 2> "out/$name.err"; then
    echo "PASS $name"
  else
    echo "FAIL $name"; sed 's/^/    /' "out/$name.err"; fail=1
  fi
done
exit $fail
