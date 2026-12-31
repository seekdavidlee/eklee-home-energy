# Home Energy

Standalone energy service for the home dashboard. The first build serves a
React connection status page and `GET /api/health` (`{"status":"ok"}`) from
one ASP.NET Core process. The page checks the API on load. There is no
authentication, thermostat polling, energy storage or billing logic yet.
Keep the service local. HomeApp remains responsible for existing readings.

## Development

Use .NET 10 and Node.js 24 (24.2 or later). From the repository root:

```sh
dotnet run --project Eklee.HomeEnergy --urls http://127.0.0.1:5080
```

In a second terminal:

```sh
cd Eklee.HomeEnergy.UI
npm ci --ignore-scripts
npm run dev
```

Open the URL printed by Vite. Its development server proxies `/api` to port
5080. In the production image ASP.NET Core serves the compiled UI directly.

## Validation

Run from the repository root with PowerShell 7.4+, Git, Bash, curl and jq:

```sh
dotnet build Eklee.HomeEnergy -c Release
(cd Eklee.HomeEnergy.UI && npm ci --ignore-scripts && npm run build)
bash .github/scripts/check-version.sh "$(git branch --show-current)"
pwsh -NoProfile -File .github/skills/tests/Test-CommitAndPush.ps1
pwsh -NoProfile -File .github/skills/tests/Test-ReleaseVersion.ps1
docker build -t home-energy:local .
bash .github/scripts/smoke-test.sh home-energy:local
```

The smoke test starts a temporary container, verifies the API and page, then
removes the container. To browse the image at `http://127.0.0.1:8080`:

```sh
docker run --rm -p 127.0.0.1:8080:8080 home-energy:local
```

## Branches and releases

1. Use [create-release](.github/skills/create-release/SKILL.md) to prepare
   `release/MAJOR.MINOR.PATCH` from `origin/main`. The version in `VERSION.txt`
   must match the branch, frontend package and lockfile.
2. Branch issue work from the selected release tip, for example
   `feature/1-energy-history`. Keep names under 50 characters. Include
   a standalone `Refs #1` in issue commits and the issue PR body. Squash merge
   into the release branch. Automatic routing skips published stable releases.
3. Open a same-repository release PR into `main`. The
   [PR skill](.github/skills/create-pull-request/SKILL.md) generates verified
   `Closes #1` links for the release merge. Approve the final preview and
   Balanced Copilot review together, or opt out of review. Review the CI, CodeQL and
   promotion checks before merging. The validation workflow reports invalid
   PR sources; it is not a required branch check unless configured in GitHub.
4. After the release PR is merged, promotion validates the merge commit,
   tags it with the bare version, and publishes
   `ghcr.io/seekdavidlee/eklee-home-energy:MAJOR.MINOR.PATCH`. The GitHub
   Release includes a deployment manifest with the immutable image digest.
   Actions needs package and contents write access for publication. Check
   package visibility before pulling from another host.
