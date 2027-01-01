#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail

generate_protection() (
  local protection_dir="$1" volumes temp_dir
  if [[ -e "${protection_dir}" || -L "${protection_dir}" ]]; then
    if [[ ! -d "${protection_dir}" || -L "${protection_dir}" \
      || ! -f "${protection_dir}/protection.pfx" \
      || ! -f "${protection_dir}/protection-password" \
      || ! -s "${protection_dir}/protection.pfx" \
      || ! -s "${protection_dir}/protection-password" ]]; then
      printf 'Incomplete protection files in %s; restore the original pair.\n' \
        "${protection_dir}" >&2
      exit 1
    fi
    return
  fi

  volumes=$(docker volume ls --filter 'name=^home-energy-preview_preview-data$' \
    --format '{{.Name}}')
  if [[ "${volumes}" == 'home-energy-preview_preview-data' ]]; then
    printf 'Preview data already exists. Restore its original protection files to %s.\n' \
      "${protection_dir}" >&2
    exit 1
  fi
  if ! command -v openssl >/dev/null; then
    printf '%s\n' 'Install OpenSSL before generating preview protection files.' >&2
    exit 1
  fi

  umask 077
  temp_dir=$(mktemp -d -- "${protection_dir}.XXXXXX")
  trap 'if [[ -d "${temp_dir}" ]]; then
    rm -f -- "${temp_dir}/key.pem" "${temp_dir}/cert.pem" \
      "${temp_dir}/protection.pfx" "${temp_dir}/protection-password"
    rmdir -- "${temp_dir}"
  fi' EXIT
  local password="${temp_dir}/protection-password"
  local pfx="${temp_dir}/protection.pfx"
  openssl rand -base64 32 > "${password}"
  openssl req -x509 -newkey rsa:3072 -sha256 -days 3650 \
    -subj '/CN=Home Energy Preview Data Protection/' \
    -passout "file:${password}" -keyout "${temp_dir}/key.pem" \
    -out "${temp_dir}/cert.pem"
  openssl pkcs12 -export -inkey "${temp_dir}/key.pem" -in "${temp_dir}/cert.pem" \
    -passin stdin -passout "file:${password}" -out "${pfx}" < "${password}"
  rm -- "${temp_dir}/key.pem" "${temp_dir}/cert.pem"
  if ! sudo -n chgrp 1654 -- "${temp_dir}" "${pfx}" "${password}"; then
    printf '%s\n' 'Run sudo -v, then rerun setup so the container can read the protection files.' >&2
    exit 1
  fi
  chmod 0640 "${pfx}" "${password}"
  chmod 0750 "${temp_dir}"
  mv -T -n -- "${temp_dir}" "${protection_dir}"
  if [[ -d "${temp_dir}" ]]; then
    printf 'Protection directory appeared during setup: %s. Rerun setup to reuse it.\n' \
      "${protection_dir}" >&2
    exit 1
  fi
)

main() {
  local script_dir install_dir unit_dir env_file compose_environment data_dir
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
  generate_protection "${install_dir}/protection"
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
