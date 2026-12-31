#!/usr/bin/env bash
set -euo pipefail

url=${1:?Supply the base URL or local image name}
if [[ $url != http://* ]]; then
  container=$(docker run --detach --publish 127.0.0.1::8080 "$url")
  cleanup() {
    if (( $? != 0 )); then docker logs "$container"; fi
    docker rm --force --volumes "$container" >/dev/null
  }
  trap cleanup EXIT
  url="http://$(docker port "$container" 8080/tcp)"
fi
curl -fsS --retry 8 --retry-all-errors --retry-delay 1 --max-time 5 "$url/api/health" |
  jq -e '.status == "ok"'
curl -fsS --max-time 5 "$url/" | grep -F '<title>Home Energy</title>'
