#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail

reconcile_channel() {
  local channel="$1" proxy_network="$2" container attached
  shift 2
  if ! "$@" pull "${channel}"; then
    printf 'Preview image pull failed for %s; leaving its container unchanged.\n' \
      "${channel}" >&2
    return 1
  fi
  "$@" up --detach --pull never --wait --wait-timeout 90 "${channel}" || return
  if [[ -n "${proxy_network}" ]]; then
    container=$("$@" ps --quiet "${channel}") || return
    attached=$(docker container inspect \
      --format "{{if index .NetworkSettings.Networks \"${proxy_network}\"}}yes{{end}}" \
      -- "${container}") || return
    if [[ "${attached}" != yes ]]; then
      docker network connect --alias "home-energy-preview-${channel}" \
        -- "${proxy_network}" "${container}" || return
    fi
  fi
}

main() {
  local script_dir compose_environment proxy_network data_dir channel status=0
  script_dir=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
  local -a compose=(docker compose --project-name home-energy-preview
    --file "${script_dir}/compose.yaml" --env-file "${script_dir}/entra.env"
    --env-file "${script_dir}/domains.env")

  "${compose[@]}" config --quiet
  compose_environment=$("${compose[@]}" config --environment)
  data_dir=$(sed -n 's/^PREVIEW_BRANCH_DATA_DIR=//p' <<< "${compose_environment}")
  if [[ -n "${data_dir}" && ( "${data_dir}" != /* || "${data_dir}" == *:* || ! -d "${data_dir}" ) ]]; then
    printf '%s\n' 'PREVIEW_BRANCH_DATA_DIR must be an existing absolute host directory. Rerun setup after changing it.' >&2
    exit 1
  fi
  proxy_network=$(sed -n 's/^PREVIEW_PROXY_NETWORK=//p' <<< "${compose_environment}")
  if [[ -n "${proxy_network}" ]]; then
    if [[ ! "${proxy_network}" =~ ^[a-zA-Z0-9][a-zA-Z0-9_.-]*$ ||
          "${proxy_network}" == bridge || "${proxy_network}" == host || "${proxy_network}" == none ]] ||
       ! docker network inspect --format '{{.Name}}' -- "${proxy_network}" >/dev/null; then
      printf 'PREVIEW_PROXY_NETWORK must name an existing user-defined Docker network: %s\n' "${proxy_network}" >&2
      exit 1
    fi
  fi
  for channel in branch release dev; do
    if ! reconcile_channel "${channel}" "${proxy_network}" "${compose[@]}"; then
      printf 'Could not reconcile the %s preview.\n' "${channel}" >&2
      status=1
    fi
  done
  return "${status}"
}

main "$@"
