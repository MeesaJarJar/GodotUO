#!/usr/bin/env bash
# Pipeline step 06 (optional): bakes every static sprite through the local DLSS5 network into offline PNG overrides.
#   06_dlss5_bake.sh count              count stored static sprites
#   06_dlss5_bake.sh bake [--limit N]   bake (resumable)
#   06_dlss5_bake.sh verify             prove size + alpha per sprite
#   06_dlss5_bake.sh report             A/B contact sheet
# See docs/dlss5_bake.md and tools/dlss5_bake/README.md.
set -euo pipefail
. "$(dirname "$0")/../_shared/common.sh" || exit 1
exec "$UO_PYTHON" "$UO_TOOLS/dlss5_bake/run.py" "$@"
