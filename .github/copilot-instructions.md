# Home Energy

- Read the [README](../README.md) before making changes. This repository is
  `seekdavidlee/eklee-home-energy`, not HomeApp or Home Maintenance.
- Keep the .NET 10 service in `Eklee.HomeEnergy` and strict TypeScript/React
  client in `Eklee.HomeEnergy.UI`. Use same-origin `/api` paths. Never put
  provider credentials or integration keys in client code or build arguments.
- Home Energy serves the health endpoint and connectivity page and supports
  Entra sign-in, integration settings, and integration-key management. It does
  not collect energy readings or calculate bills. Do not treat planned
  integrations as live or populate empty screens with simulated readings.
  Distinguish missing data from zero usage, and estimates from billed costs.
- Use the [issue branch](skills/create-issue-branch/SKILL.md) and
  [PR](skills/create-pull-request/SKILL.md) skills for release-aware routing.
  Use [commit and push](skills/commit-and-push/SKILL.md) for reviewed changes.
- Keep `VERSION.txt`, the UI package and lockfile synchronized using the
  [release skill](skills/create-release/SKILL.md).
- After CI passes, issue branches may publish preview images to Home Energy's
  GitHub Container Registry (GHCR) package using non-release tags. Publish
  stable version tags only after a release PR merges into `main`.
- Run the relevant [checks](../README.md#validation). Keep the Docker build
  context in sync when adding source directories. Document behavior changes.
