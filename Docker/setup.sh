#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail

main() {
  local script_dir install_dir unit_dir env_file compose_environment data_dir status=0
  script_dir=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
  install_dir="${HOME}/.config/home-energy/docker-preview"
  unit_dir="${XDG_CONFIG_HOME:-${HOME}/.config}/systemd/user"

  for env_file in domains.env entra.env; do
    if [[ ! -r "${install_dir}/${env_file}" ]]; then
      printf 'Configure %s before running setup.\n' "${install_dir}/${env_file}" >&2
      exit 1
    fi
  done

  install -d -m 0700 "${install_dir}" "${unit_dir}"
  compose_environment=$(docker compose --project-directory "${install_dir}" \
    --file "${script_dir}/compose.yaml" --env-file "${install_dir}/entra.env" \
    --env-file "${install_dir}/domains.env" \
    config --environment)
  data_dir=$(sed -n 's/^PREVIEW_BRANCH_DATA_DIR=//p' <<< "${compose_environment}")
  if [[ -n "${data_dir}" ]]; then
    if [[ "${data_dir}" != /* || "${data_dir}" == *:* || "${data_dir}" == *$'\n'* ]]; then
      printf '%s\n' 'PREVIEW_BRANCH_DATA_DIR must be an absolute host directory path.' >&2
      exit 1
    fi
    if [[ ! -d "${data_dir}" ]] && ! sudo -n install -d -m 0700 -o 1654 -g 1654 -- "${data_dir}"; then
      printf 'Create %s with owner 1654:1654, or run sudo -v before rerunning setup.\n' "${data_dir}" >&2
      exit 1
    fi
  fi
  install -m 0600 "${script_dir}/compose.yaml" "${install_dir}/compose.yaml"
  install -m 0700 "${script_dir}/reconcile.sh" "${install_dir}/reconcile.sh"
  install -m 0644 "${script_dir}/home-energy-preview.service" \
    "${script_dir}/home-energy-preview.timer" "${unit_dir}/"

  systemctl --user daemon-reload
  if ! systemctl --user start home-energy-preview.service; then
    journalctl --user -u home-energy-preview.service -n 30 --no-pager >&2
    status=1
  fi
  systemctl --user enable --now home-energy-preview.timer
  return "${status}"
}

main "$@"
