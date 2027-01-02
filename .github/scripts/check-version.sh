#!/usr/bin/env bash
set -euo pipefail

version=$(<VERSION.txt)
if [[ ! $version =~ ^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$ ]] ||
   ! printf '%s\n' "$version" | cmp -s - VERSION.txt; then
  echo 'Expected a bare MAJOR.MINOR.PATCH and a newline in VERSION.txt.' >&2
  exit 1
fi
if [[ ${1:-} == release/* && $1 != "release/$version" ]]; then
  echo "Branch $1 does not match VERSION.txt ($version)." >&2
  exit 1
fi
jq -e --arg version "$version" '.version == $version' Eklee.HomeEnergy.UI/package.json
jq -e --arg version "$version" '.version == $version and .packages[""].version == $version' Eklee.HomeEnergy.UI/package-lock.json
