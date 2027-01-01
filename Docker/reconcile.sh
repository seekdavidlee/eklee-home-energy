#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail

main() {
  local script_dir
  script_dir=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
  local -a compose=(docker compose --project-name home-energy-preview
    --file "${script_dir}/compose.yaml" --env-file "${script_dir}/preview.env")

  "${compose[@]}" config --quiet
  if ! "${compose[@]}" pull branch; then
    printf 'Preview image pull failed; leaving the existing container unchanged.\n' >&2
    exit 1
  fi
  "${compose[@]}" up --detach --pull never --wait --wait-timeout 90 branch
}

main "$@"
