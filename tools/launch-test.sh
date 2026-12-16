#!/bin/sh
# launch-test.sh [test words]: run basefoundation-dev (under KSPShipyard's 7000 MB GPU guard, never raised), wait for
# the dev driver's RESULT line, then close only that KSP. Test words default to "anchor" (see devdriver/DevTest.cs).
# LIMIT = time limit in seconds, QUIET = stall seconds; FULLMODS=1 / FAR=1 see tools/prepare-instance.sh.
# Thin wrapper over the shared harness (../kspharness). Run tools/deploy.sh first.
H="$(dirname "$0")/../../kspharness/kspt"
set -- ${LIMIT:+--timeout "$LIMIT"} ${QUIET:+--quiet "$QUIET"} --test "${*:-anchor}"
exec "$H" -m "$(dirname "$0")/.." launch basefoundation-dev "$@"
