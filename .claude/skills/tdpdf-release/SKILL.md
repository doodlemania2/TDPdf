---
name: tdpdf-release
description: >-
  Ship a TDPdf version end to end: the version-bump PR, the tag, signing, the Forgejo release, the public
  GitHub release, the Microsoft Store submission, the Intune rollout through tdpdf-fleet, tdpdf.com's download and changelog pages, the
  fleet-presence dispatches and the post-release screenshots, and how to prove each one landed. Use when Derek
  says "merge and deploy", "cut a release", "ship 2.x", "send to the fleet and Microsoft", "push it to Intune"
  or "update the Store", or when a release run failed and needs redoing.
---

# Releasing TDPdf

General rules (one PR, push once, "done" means landed, what needs Derek's yes) are in the `tdp-house-rules`
skill. Load it first. This skill covers only the TDPdf release. `CLAUDE.md` in this repo is the source of truth
and wins if the two disagree.

## What a release is

One tag push does everything. `.forgejo/workflows/release.yml` (Forgejo; the tag push dispatches the real run on `main`, because Azure sign-in via the OIDC bridge trusts only `refs/heads/main`) runs on the Linux runner `tdp-linux` and:

1. checks the tag, the version and that the commit is on `origin/main`;
2. runs the `tests/PdfCore` harness (must print ALL PASS);
3. publishes the single-file exe and signs it with Azure Artifact Signing (Jsign, not signtool);
4. creates the release on Forgejo, the release home (draft until every file is read back);
5. copies every release file to public blob storage, `SHA256SUMS.txt` last;
6. starts `deploy.yml` on `doodlemania2/tdpdf-fleet`, which deploys to Intune;
7. submits the exe's storage URL to the Store.

GitHub (a public mirror) publishes the public release from the mirrored tag and the storage files
(`.github/workflows/public-release.yml`). The site follows by itself. Nothing runs by hand after the tag.

There is **no MSIX build** and no VM 100 build step. TDPdf is listed in the Store as an "EXE or MSI app", so the
Store gets a URL to our own signed exe. Do not add MSIX packaging or move the release onto `tdp-windows-build`.

Tagging is a public release, so do it only on Derek's explicit go ("merge and deploy" counts).

## 1. The version-bump PR

All of these land in one PR.

- `TDPdf.csproj`: `<Version>`, `<AssemblyVersion>` and `<FileVersion>`, all the same `x.y.z.w`.
- `CHANGELOG.md`: rename `## [Unreleased]` content into `## [x.y.z.w] - YYYY-MM-DD`, leave an empty
  `## [Unreleased]` above it, and update the compare links at the bottom
  (`[Unreleased]: .../compare/vx.y.z.w...HEAD` plus a new `[x.y.z.w]: .../compare/v<previous>...vx.y.z.w`).
- `.github/release-notes/vx.y.z.w.md`: **required**. A missing file fails the tagged run, and it is the
  historic cause of failed releases. It becomes tdpdf.com/changelog/, so write it for users: no issue
  numbers, commit hashes, internal system names, money figures, TODOs, hype words or em dashes, and only
  what the product does today. Copy the shape of a recent file (v2.0.1.0 or later), never an older one.
- `presence/features.json`: flip any feature this release ships from `building` to `ready`. That flip is
  what sends `feature-shipped` (step 9), and it fires when this PR merges to `main`.

Check before pushing:

```sh
dotnet build TDPdf.csproj -c Release --no-incremental -p:EnableWindowsTargeting=true   # 0 warnings, 0 errors
dotnet run --project tests/PdfCore/PdfCore.Tests.csproj -c Release                     # ALL PASS
```

Open the PR on Forgejo (`fj pr create TDPdf <branch> "<title>" < body.md`, never on GitHub, which is only a
mirror). Merge it once Derek has said go (`fj pr merge TDPdf <n>`).

## 2. Tag

From the primary checkout, after the merge:

```sh
git -C /Volumes/Data/repos/TDPdf fetch origin
git -C /Volumes/Data/repos/TDPdf tag -a vx.y.z.w -m "TDPdf x.y.z.w" origin/main
git -C /Volumes/Data/repos/TDPdf push origin vx.y.z.w
```

The tag must equal `<AssemblyVersion>` exactly (four parts, `v` prefix). `origin` is Forgejo; never push to
the `github` remote. A tag push refuses to overwrite a published release.

To **redo** a release in place (new files, for example after a bad build), do not re-tag. Run
`fj run dispatch TDPdf release.yml main tag=vx.y.z.w`; it also accepts `skip_store=true`, `skip_intune=true`
and `dry_run=true` (creates nothing; proves the token and the signing).

## 3. Watch the run

```sh
fj run list TDPdf
```

The run summary has a table: **Signed** must say `yes`, **Forgejo release** `published`, **Storage** `all
files copied`, **Intune** `dispatched to tdpdf-fleet`, **Store** `submitted`. A failed run also posts to ntfy.
A red run with a published Forgejo release means storage failed: run `store.yml` for the tag, which copies the
same files (pass `skip_store=true` if the failed run had it or `MSSTORE_ENABLED` is not `true`). In storage but still a draft on Forgejo: run `store.yml`
with `finish_draft=true`. Do not re-run `release.yml` for that: it signs and publishes different ones. A re-release of a published tag whose Forgejo publish step failed is the exception: re-run `release.yml` until it is green. Until storage is complete GitHub publishes nothing.

## 4. Signing

- Azure Artifact Signing, account `tdp`, profile `TDPCertProfile`, via Jsign. Secrets `SIGN_TENANT_ID`,
  `SIGN_CLIENT_ID` are variables; the Azure sign-in is OIDC with no client secret.
- Without them the exe is **unsigned** and only a dry run can finish; a real run stops before it creates a
  release. Fix the variables and redo the run.
- Do not add `--tsaurl`; the service timestamps the signature itself.

Verify: the summary says `Signed | yes`, and the release has the exe, source zip, notices, SBOM and
`SHA256SUMS.txt`:

```sh
fj api GET /repos/doodlemania2/TDPdf/releases/tags/vx.y.z.w | jq -r '.assets[].name'
```

## 5. Microsoft Store

- Product page: https://apps.microsoft.com/detail/XPDLZDWVQV3W5W
- Gated on the `MSSTORE_*` variables **and** the repo variable `MSSTORE_ENABLED=true` (set since 2026-10-19).
- The Store refuses an installer URL that redirects ("Provide a download URL without redirection"), and
  GitHub release assets always redirect. So the run uses the storage copy,
  `https://tdpdfreleases.blob.core.windows.net/releases/vx.y.z.w/TDPdf-vx.y.z.w-win-x64.exe`, which is
  checked to answer 200 with the same bytes. Never point the Store at a GitHub asset URL.
- The submission is `build/store/publish-store.py` (Store submission API, called directly; the msstore CLI
  is not on NuGet). It repoints the installer URL, commits, waits and submits.
- The Store step is `continue-on-error`, so a Store failure never blocks Intune. Read the summary row, not
  the run's colour.
- A 404 "No Product Found" means the product has no published submission yet. The first submission is made
  by hand in Partner Center.
- To send an **already published** release to the Store without rebuilding it:
  `fj run dispatch TDPdf store.yml main tag=vx.y.z.w`. It checks every file against `SHA256SUMS.txt` first
  and copies them all to storage.

Verify the blob URL (it must be 200, not 302):

```sh
curl -sI https://tdpdfreleases.blob.core.windows.net/releases/vx.y.z.w/TDPdf-vx.y.z.w-win-x64.exe | head -1
```

Certification then takes Microsoft hours to days. Its status is visible only in Partner Center, so that check
is Derek's. The Store only serves the new version to new installs; it does not update existing ones.

## 6. Intune, through tdpdf-fleet

- Lives in the private repo `doodlemania2/tdpdf-fleet`, workflow `deploy.yml`, owned by the M365 Administrator agent
  in Paperclip. Nothing about Intune goes into this public repo.
- Started by the release run through the Forgejo API (needs `FLEET_DISPATCH_TOKEN`, a Forgejo token). Its own
  schedule is only a fallback.
- It reads the Forgejo release, refuses it unless every file and checksum is there, and the SHA-256, the
  Authenticode signer (`CN=The Doodle Project`) and the file version of the exe match the tag, then stamps the
  detection rule and adds a content version to the existing Intune app (assignments untouched).
- If the dispatch is refused, the release is already published; fixing the token is Derek's call.

Verify, and redeploy by hand if needed:

```sh
fj run list tdpdf-fleet
fj run dispatch tdpdf-fleet deploy.yml main tag=vx.y.z.w           # add dry_run=true to rehearse
```

The fleet run's summary says `TDPdf vx.y.z.w → Intune`, `Mode | deploy`, `Result | success`. Devices pick
up the new content on their next Intune check-in, so device-side proof comes later.

## Public release on GitHub

`public-release.yml` starts on the mirrored tag, waits up to 3 hours for the storage `SHA256SUMS.txt`,
verifies hashes, signature, version, notices and source zip, then publishes. `public-release-alarm.yml`
posts to ntfy if it is still missing four hours after the Forgejo release.
After re-releasing a tag that is already public, the GitHub release has to be deleted by hand (not the tag)
before the redo, because a published release is never overwritten. Ask Derek first.

```sh
gh release view vx.y.z.w --repo The-Doodle-Project/TDPdf --json isDraft,assets --jq '.isDraft, .assets[].name'
gh run list --repo The-Doodle-Project/TDPdf --workflow public-release.yml --limit 1
gh workflow run public-release.yml --repo The-Doodle-Project/TDPdf --ref main -f tag=vx.y.z.w   # redo
```

## 7. tdpdf.com and docs.tdpdf.com

Private repo `doodlemania2/tdpdf-site`, deployed to doodlessd. No action needed.

- `site.yml` (tdpdf.com, including /download/, /changelog/ and `/version.json`, which the app's update check
  reads) rebuilds on `app-changed` and on a 15-minute fingerprint check of the latest release and
  `.github/release-notes/`. It reads Forgejo and refuses a release whose files are not in storage
  (from 3.1.0.0 on; older ones on GitHub).
- `docs.yml` (docs.tdpdf.com) rebuilds on `app-changed` and nightly.

Verify (allow up to about 20 minutes after the release is published):

```sh
curl -s https://tdpdf.com/download/  | grep -oE 'v?[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+' | sort -u
curl -s https://tdpdf.com/changelog/ | grep -oE '[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+' | head -1
curl -s https://tdpdf.com/version.json
fj run list tdpdf-site
```

Both must show the new version. If they don't after half an hour, the site is the tdpdf-site agent's to fix;
hand it over (see `fleet-agent-handoff`).

## 8. Fleet-presence dispatches

`.forgejo/workflows/presence.yml` calls the shared
`doodlemania2/fleet-presence-dispatch/.github/workflows/presence-dispatch.yml@<pinned sha>` on **every push to
`main`**, not on the tag:

- `app-changed` goes to `doodlemania2/tdpdf-site` when the push touched any feature's `sources` globs in
  `presence/features.json`;
- `feature-shipped` goes to `doodlemania2/TDPPublic` (social posts) when a feature flipped to `ready`.

So the dispatches fire when the version-bump PR merges. Verify:

```sh
fj run list TDPdf
```

Open that run: the `Send app-changed` job should be green, and `Send feature-shipped` runs only if something
became `ready`. Without the token it warns and exits green, so read the log, not just the status.

## 9. Screenshots

`screenshots.yml` is started by the release run through the Forgejo API. A Linux job downloads the exe from the
Forgejo release; the Windows capture runner (`vars.CAPTURE_RUNNER = tdp-windows-capture`, VM 100) captures it
and publishes one
`screenshots` artifact that tdpdf-site fetches. Owner-only; never trigger it from a pull request.

```sh
fj run list TDPdf
```

Its `fetch`, `capture`, `install-clean` and `publish` jobs should all succeed. A failure here does not affect the release.

## Done means

The release is done when all of these are true, and you report each one:

- the Forgejo release exists, signed (`Signed | yes`), with exe, source zip, notices, SBOM and `SHA256SUMS.txt`;
- the public release is on GitHub with the same files;
- the Store row says `submitted`, and the storage URL answers 200 (certification is Derek's to watch);
- the tdpdf-fleet deploy run for the tag succeeded in `deploy` mode;
- tdpdf.com/download/ and /changelog/ show the new version;
- the presence run for the merge commit sent `app-changed`.

Anything only Derek can do (Partner Center, a token reset, a rejected certification) goes on the Paperclip
board as a task, per `tdp-house-rules`.
