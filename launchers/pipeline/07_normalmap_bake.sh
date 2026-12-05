#!/usr/bin/env bash
# Pipeline step 07 (optional): bakes a tangent-space normal map for every static sprite into offline PNG overrides.
#   07_normalmap_bake.sh count              count stored static sprites
#   07_normalmap_bake.sh bake [--limit N]   bake (resumable)
#   07_normalmap_bake.sh verify             prove size + alpha per sprite
# See tools/normalmap_bake/README.md.
set -euo pipefail
. "$(dirname "$0")/../_shared/common.sh" || exit 1
exec "$UO_PYTHON" "$UO_TOOLS/normalmap_bake/run.py" "$@"
