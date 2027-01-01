#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail

main() {
  local script_dir install_dir unit_dir
  script_dir=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
  install_dir="${HOME}/.config/home-energy/docker-preview"
  unit_dir="${XDG_CONFIG_HOME:-${HOME}/.config}/systemd/user"

  if [[ ! -r "${install_dir}/preview.env" ]]; then
    printf 'Configure %s before running setup.\n' "${install_dir}/preview.env" >&2
    exit 1
  fi

  install -d -m 0700 "${install_dir}" "${unit_dir}"
  install -m 0600 "${script_dir}/compose.yaml" "${install_dir}/compose.yaml"
  install -m 0700 "${script_dir}/reconcile.sh" "${install_dir}/reconcile.sh"
  install -m 0644 "${script_dir}/home-energy-preview.service" \
    "${script_dir}/home-energy-preview.timer" "${unit_dir}/"

  systemctl --user daemon-reload
  if ! systemctl --user start home-energy-preview.service; then
    journalctl --user -u home-energy-preview.service -n 30 --no-pager >&2
    exit 1
  fi
  systemctl --user enable --now home-energy-preview.timer
}

main "$@"
