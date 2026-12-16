#!/bin/sh
# Build Release, then fill deploy/GameData (mapped by the test instance): the mod and the test-only dev driver.
# Refuses while the test instance's KSP is running. Thin wrapper over the shared harness (../kspharness).
exec "$(dirname "$0")/../../kspharness/kspt" -m "$(dirname "$0")/.." deploy "$@"
