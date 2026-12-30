# Releasing

This repository uses [Changesets](https://github.com/changesets/changesets) for version management and an automated GitHub Actions workflow for NuGet releases.

## Packages

This repo publishes three NuGet packages independently:

| NuGet package | Changeset package | Version source | Project file |
| --- | --- | --- | --- |
| `PostHog` | `PostHog` | `src/PostHog/package.json` | `src/PostHog/PostHog.csproj` |
| `PostHog.AspNetCore` | `PostHog.AspNetCore` | `src/PostHog.AspNetCore/package.json` | `src/PostHog.AspNetCore/PostHog.AspNetCore.csproj` |
| `PostHog.AI` | `PostHog.AI` | `src/PostHog.AI/package.json` | `src/PostHog.AI/PostHog.AI.csproj` |

The package-specific `package.json` files are Changesets metadata only. They intentionally do not declare internal package dependencies, so Changesets releases only the packages selected by changesets. The actual NuGet package dependencies come from the `.csproj` project references when packages are built.

## How to release

### 1. Add a changeset

When making a releasable change, run:

```bash
pnpm changeset
```

Select every package that needs a release:

- Core SDK change: select `PostHog`
- ASP.NET Core integration change: select `PostHog.AspNetCore`
- AI Observability change: select `PostHog.AI`

Changesets does not infer dependent-package releases from the `.csproj` project references. Select a dependent package when its next release must require the new `PostHog` version. For example, select both `PostHog` and `PostHog.AspNetCore` when users must receive a core fix by updating `PostHog.AspNetCore`. Apply the same rule to `PostHog.AI`. When a `PostHog` change affects the behavior users get through a dependent package, also add a changeset for that package. For example, a local feature flag evaluation change in `PostHog` also changes the `PostHog.AspNetCore` feature manager, so it needs a `PostHog.AspNetCore` changeset as well. Do not select all dependent packages for every core change. The packages release independently by design.

Then choose the bump type:

- `patch`: bug fixes, documentation updates, dependency-only updates, and internal changes
- `minor`: backwards-compatible features
- `major`: breaking changes

Commit the generated `.changeset/*.md` file with your PR.

Example changeset for an AI-only patch release:

```md
---
"PostHog.AI": patch
---

Fix OpenAI tracing metadata.
```

### 2. Merge the PR

After review, merge the PR to `main`. A push to `main` that includes `.changeset/*.md` changes automatically starts the release workflow. The workflow then:

1. Checks for pending changesets.
2. Without any release credentials, runs `pnpm changeset version` to update the selected package `package.json` versions and changelogs, syncs those versions into the matching `.csproj` files, and builds and tests the solution. The result is uploaded as a `release-patch-<attempt>` artifact, and the `Prepare release` job summary shows the version and changelog changes.
3. Notifies the client libraries team in Slack for approval.
4. Waits for approval of the `Release packages` job via the GitHub `Release` environment.
5. In that one approved job, applies the approved patch and commits the version bump to `main`.
6. Publishes only the packages whose package versions changed.
7. Creates package-specific GitHub releases and tags, for example `PostHog-v2.6.1` or `PostHog.AI-v0.1.1`.

Review the `Prepare release` job summary before approving. Each release needs one approval.

If the release fails after approval, re-run the failed jobs. If `main` already contains the version bump, the rerun skips the commit and publishes the missing packages from that commit. If the patch no longer applies to `main`, the rerun fails; use the latest release run for `main` instead.

NuGet trusted publishing for the three packages should require the `Release` environment, so only the approved job can publish.

### Manual trigger

You can manually trigger the release workflow from the Actions tab with `workflow_dispatch`. Manual runs still require pending changesets.

## Important notes

- Do not edit `.csproj` package versions manually for a release. Edit the relevant package's `package.json` only if doing a one-off correction; normal releases should use `pnpm changeset`.
- The root `package.json` is tooling-only and is not released.
- The workflow publishes packages sequentially with `PostHog` first, because the other packages depend on it.
- If only `PostHog.AI` changes, only `PostHog.AI` is versioned and published.
- If a changeset selects only `PostHog`, only `PostHog` is versioned and published, including for major releases.
- Do not add internal `dependencies` entries to the package-specific `package.json` files unless you intentionally want Changesets to couple those packages' releases.

## Troubleshooting

### No changesets found

If the release workflow reports that no changesets were found, make sure your PR includes at least one releasable `.changeset/*.md` file.

### A package did not publish

Check whether that package's `package.json` version changed in the version-bump commit. The `Release packages` job intentionally skips packages whose versions did not change.

### Unfinished releases

The version bump is committed to `main` before the packages are published. If a later step fails, `main` holds a version that never fully shipped. Until every package version on `main` has a tag, every new `Release` run fails at `Check for an unfinished release`, even with no pending changesets, so the next release can't bump past it.

1. Open the `Release` run that failed and use **Re-run failed jobs**, not **Re-run all jobs**. After approval, it publishes from the version bump commit that is already on `main`, and skips whatever is already done.
2. Re-run the blocked `Release` run, if there is one.

If the run can't be re-run, for example because it is more than 30 days old, check NuGet. If the version is there, create the missing tag, for example `PostHog-vX.Y.Z`, on the version bump commit by hand, then its GitHub Release. `node scripts/release-state.cjs notes --package <name> --version <version>` prints the notes.

As a last resort, abandon a version that was never published. Merge a changeset for each package named in the error, then run `Release` from the Actions tab with `allow_untagged` selected. The run fails before approval if an abandoned version would stay on `main`. The next GitHub Release includes the abandoned version's changelog entry.

### Failed or cancelled release

The independent [release failure notification workflow](.github/workflows/release-failure-notification.yml) checks every completed main-branch release attempt and alerts if a job failed, timed out, or was cancelled. This includes runner startup failures and cancellations with job records. It also alerts when the run failed but the `Release packages` job never ran, which happens when GitHub Actions stops mid-run. Once the `Release packages` job succeeds, alerts describe follow-up problems rather than claiming the release failed, and the workflow still alerts if the released Slack notification was skipped. It only acts on runs that a push or a manual dispatch started in this repository.

Cancelled runs with no jobs are ignored, including superseded queued runs and manual cancellations before any job is created. A `Release packages` failure before any steps ran is also ignored when the rejection-reply step confirms an explicit rejection in the same attempt and no other job failed.

Job inspection retries transient GitHub API failures up to three times. If inspection still fails, it logs the HTTP status or error type and message, then posts a fallback alert with the overall run status and logs link so the release can be checked manually. Error diagnostics stay in the run log, not in the Slack message.

Alerts reply to the approval thread in the release approvals Slack channel. The release workflow preserves the thread timestamp in a run artifact for 30 days, independently of release approval. Failed-job reruns reuse the latest available thread from the same or an earlier attempt. If the timestamp is missing, invalid, or unavailable, the alert falls back to a new channel message, so it does not depend on the approval notification succeeding. The completion workflow must be present on the default branch to run.
