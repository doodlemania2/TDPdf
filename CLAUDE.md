# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What this is

TDPdf is a Windows-only WPF PDF editor shipped as a single self-contained `TDPdf.exe`. It is a GPLv3 fork of [SteveTheKiller/KillerPDF](https://github.com/SteveTheKiller/KillerPDF); see `NOTICE`. Target is `net10.0-windows` / `win-x64`.

## Build / publish / release

- Dev build (Windows): `dotnet build -c Release`
- Cross-compiling from macOS/Linux (where this repo often lives): add `-p:EnableWindowsTargeting=true`. The app itself only runs on Windows (WPF + native `pdfium.dll` P/Invoke).
- Publish single-EXE: `dotnet publish -c Release -r win-x64 -p:PublishSingleFile=true -p:SelfContained=true` → `bin/Release/net10.0-windows/win-x64/publish/TDPdf.exe`. Publish also runs the `BundleSource` MSBuild target (`build/bundle-source.ps1`) producing the GPLv3 corresponding-source zip; it uses `git ls-files`, so untracked files are silently excluded.
- Local build: `./release.ps1` (Windows) is an **unsigned** local build only (no Certum, no signtool). Signed releases come only from pushing a tag, which runs `.forgejo/workflows/release.yml`.
- **Tests: `tests/PdfCore`** is a macOS/Linux/Windows-runnable console harness (about 4,300 checks) covering the pure logic in `Services/` and the PDF round-trips. Run `dotnet run --project tests/PdfCore/PdfCore.Tests.csproj -c Release`; it must print **ALL PASS**. It gates `release.yml` (nothing is signed unless it passes). Add tests for any pure logic you add or move in `Services/`: compile the service file into the test project with a `<Compile Include>` in `tests/PdfCore/PdfCore.Tests.csproj` and register the suite in `tests/PdfCore/Program.cs`. There is no linter; `dotnet build` warnings are the lint signal — do not introduce new warnings. Nullable reference types are enabled project-wide; don't silence `CS8602` etc. with `!` unless the invariant is genuinely guaranteed.
- **Bundled native libraries.** Besides PDFium and the OCR natives, the exe embeds DjVuLibre (`third_party/djvulibre/`, GPL-2.0-or-later, with its runtime DLLs) and Little CMS (`third_party/lcms2/`, MIT), all taken from MSYS2 UCRT64 packages whose signatures were checked, and each pinned by a `SHA256SUMS` file: the build fails on an unpinned or changed file, and DjVu refuses any `.exe`. `SOURCES.md` in each folder names the exact package, its recipe and its source. Replace them only from the same channel, update the pins and regenerate `THIRD-PARTY-NOTICES.md` in the same PR.
- Single-file publish uses SDK properties in `TDPdf.csproj` (`IncludeNativeLibrariesForSelfExtract`, compression); do not reintroduce Costura/Fody bundling. `PublishTrimmed` and Native AOT are intentionally off — WPF and the PDF libraries are not trim-safe.
- **Always check warnings with `--no-incremental`.** An incremental build skips `CoreCompile` and can report a false clean that hides every `CS*` warning you just introduced. The baseline is **0 warnings, 0 errors** (it was 4 before 2.2.1.0 cleared the `MSB3243` and `CS8602` ones); keep it there.

### CI quality gates (Forgejo, `.forgejo/workflows/`)

TDPdf is canonical on Forgejo and follows the fleet quality standard (`tdp-agent-skills` `standards/quality.md`). Every job runs on `tdp-linux`, never on m4 and never on `pull_request` or Dependabot branches; a push to `main` is the trigger, so push once. Locally, run only what you changed: the build, the harness and the gate scripts below are fine on m4, Stryker and the full security scans are not.

- **`ci.yml`** (push to `main`, manual): `build` runs `dotnet build TDPdf.csproj --no-incremental -warnaserror`, so any warning fails (baseline 0). `test` builds and runs the `tests/PdfCore` harness under `coverlet.console` (cobertura; `--include-test-assembly` is required because the real `Services/*.cs` files are compiled into the harness assembly), asserts `ALL PASS` and at least 3,000 `PASS` lines (a run that matched nothing fails), then runs the gates in `scripts/ci/coverage_gate.py`: totals against `coverage/floors.json`, and **changed-line coverage of 85% line and 80% branch** for the lines a push adds, diffed against `github.event.before`. A manual run or a new branch has no usable `before`, so the gates diff against `git merge-base origin/main HEAD` instead of skipping. A **new** file the harness does not compile in fails that gate unless it is listed (with a reason) in `coverage/unmeasured-allow.txt`; modified ones are only listed. `format` is the whitespace ratchet below. `ci-ok` is a summary job that always reports on the push; there is no `pull_request` trigger, so it is not a required PR check.
- **`coverage/floors.json`**: floor = floor(measured) - 2, measured 2026-12-23 on macOS: line 89.18, branch 76.96, method 93.45, so floors 87 / 74 / 91. **Floors only rise.** The gate fails when a push lowers one; lowering needs Derek's explicit yes. Raise them by editing the file in a real change (never a PR of its own) when `ci.yml` prints that a metric beats its floor. Linux can measure a little differently from macOS (Windows-only and macOS-only branches), which is what the 2 points are for. The target is 85 on every metric; the milestones in the file reach it by 2027-04-30.
- **`coverage/format-baseline.json`**: the tree is **not** format-clean (`dotnet format whitespace` reports 2,483 findings, measured with SDK 10.0.401) and reformatting it would bury real diffs and churn fork syncs. `scripts/ci/format_gate.py` compares the count exactly: above the baseline fails (naming a differing SDK feature band when there is one), and the baseline only falls. The formatter's own exit code is kept: 0 clean, 2 findings with a report, anything else fails. `global.json` pins the SDK to 10.0.100 with `rollForward: latestFeature`. Format the lines you touch with `dotnet format whitespace TDPdf.csproj --include <file>`.
- **`security.yml`** (push to `main`, Monday 07:43 UTC, manual): gitleaks (version and SHA-256 pinned, config `.gitleaks.toml`, a push scans only its own commits and the weekly run the whole history), `dotnet list package --vulnerable --include-transitive` on all three projects (any hit, or a feed that did not answer, fails), and OSV-Scanner over lockfiles generated on the runner (never committed). To accept a finding, add it to `osv-scanner.toml` with a reason and an expiry; never widen the `.gitleaks.toml` allowlist to get a change through.
- **`mutation.yml`** (**Friday 01:17 UTC**, manual; the fleet slot in `quality-adoption.md`): Stryker.NET 5.2.0 through `stryker-config.json` on 2 pure-logic `Services` files (WindowFitMath, SplitLayout), `coverage-analysis` off. Measured 2026-12-14 (run 70): 91 mutants, 69 killed, 75.82 percent, about 17 min of prep plus 52 min of mutation (0.57 min per mutant), so the 180 minute cap fits about 250 mutants. The run is **sharded, one job per file** (a `matrix` in the workflow; the command-line `--mutate` replaces the config's list), 13 jobs on 12 files. Each shard's `--break-at` is its score minus 5 and only rises: probe 70, MergePlan 78, SpreadRows 78, MarkArrange 80, MenuLayouts 74, WindowPlacementMath 62, ZoomAnchorMath 73, PageRangeSpec 86, FilePathPolicy 46, FlattenResolution 70 (run 83, 2026-12-21; a shard takes 9 to 43 min after Stryker starts). ContextMenuModel (424 mutants) did not fit the cap, so it is three line-range shards at break 0 until measured (`lines` in the matrix; `scripts/ci/stryker_span.py` converts them, because Stryker's `{a..b}` counts characters). Keep `thresholds.low` in `stryker-config.json` at or above every shard's break: Stryker refuses to start otherwise (four shards of run 90). The report (html and json) is uploaded as an artifact, and the run fails when there is no report or no mutant was tested or killed. Stryker needs a test framework, so `tests/PdfCoreStryker` wraps the harness as one xunit test that runs it **in the test host** (Stryker sets the active mutant by reflection there; a child process never sees it, which made runs 57 and 63 kill nothing) with the DjVu checks skipped through `PDFCORE_SKIP_DJVU=1`. Never run it on m4.
- **`release-signals.yml`**: the fleet template (`tdp-agent-skills` `templates/release-signals`), property `tdpdf`, site repo `doodlemania2/tdpdf-site`. A feature turning `ready` in `presence/features.json` drafts a social post; a new major tag opens the `socials:` and `release-sync:` issues. It needs `SOCIALS_TOKEN` (K3s sets it). `presence.yml` is separate: it tells the site to rebuild.
- **SBOM**: `release.yml` generates a CycloneDX 1.6 SBOM with the pinned `CycloneDX` dotnet tool 6.3.2 and ships it as the release asset `TDPdf-<tag>-sbom.cdx.json`, staged before `SHA256SUMS.txt` is computed so the checksum file covers it. It lists the NuGet graph; the native libraries are in `THIRD-PARTY-NOTICES.md`.
- The gate scripts are tested by `python3 -I scripts/ci/coverage_gate.py --self-test` and `python3 -I scripts/ci/format_gate.py --self-test` (CI runs both first, so a gate that cannot go red fails the run).

### Release checklist

Bumping the version touches **three** files (plus the licence check below when it applies). They must all land in the **same PR**, because `main` is push-protected and a follow-up fix needs a whole second PR:

1. `TDPdf.csproj` — `<Version>`, `<AssemblyVersion>`, `<FileVersion>`, all three together.
2. `CHANGELOG.md` — a `## [x.y.z.w] - YYYY-MM-DD` section (Keep a Changelog / SemVer) **and** the compare links at the bottom.
3. `.github/release-notes/v<x.y.z.w>.md` — the human-facing notes. **Required before the tag exists.** `release.yml` uses `.github/release-notes/$TAG.md` as the text of both releases, so a missing file fails the tagged build outright; historically that single omission is the only reason release runs have failed.
   The notes are also the source of tdpdf.com's `/changelog/`, so write them for the people who use TDPdf, under the fleet copy rules: no issue numbers, commit hashes, internal system names, money figures, TODOs or hype words, no em dashes, and only what the product does today. Every file from v2.0.1.0 on follows this; older ones don't, and should not be used as a template.

4. **Microsoft Store** — nothing to edit, but know it fires. `release.yml` copies the signed exe to `https://tdpdfreleases.blob.core.windows.net/releases/<tag>/TDPdf-<tag>-win-x64.exe` (with every other release file beside it) and repoints the Store listing there — **not** at a release asset, because Partner Center rejects any installer URL that redirects and GitHub assets always do. TDPdf is listed as an **"EXE or MSI app"**, not MSIX: the Store holds a URL to our own installer rather than a package, which is what lets the single-file exe, the self-installer, the Linux runner and the Intune channel all stay as they are. The Store does **not** re-sign our binary, so the step is skipped for an unsigned build — submitting one would be rejected at certification. Gated on `MSSTORE_CLIENT_ID`, `MSSTORE_PRODUCT_ID` **and the repo variable `MSSTORE_ENABLED=true`**, which stays unset until the first submission is published (so a release never touches a submission that is in certification); the workflow only updates an existing submission — the first one is made by hand in Partner Center; `workflow_dispatch` accepts `skip_store: true`. The submission itself is `build/store/publish-store.py` (Store submission API for EXE/MSI apps, called directly; the msstore CLI is not on NuGet). To send an **already-published** release to the Store without rebuilding it, run `.forgejo/workflows/store.yml` (workflow_dispatch, input `tag`): it downloads the Forgejo release, verifies it against `SHA256SUMS.txt`, copies every file to storage and submits. The Store does not push updates to people who already installed; it only serves the newest version to new installs.

Then, to actually cut a release:

- Merging to `main` releases **nothing** (it runs the quality gates above). A release starts with a tag.
- **CI runs on Forgejo (since 2026-12-09), and Forgejo is the release home.** The canonical repo is `doodlemania2/TDPdf` on Forgejo (private) and CI is `.forgejo/workflows/` (`release`, `store`, `presence`, `screenshots`, `esign-smoke`, `public-release-alarm`). `github.com/The-Doodle-Project/TDPdf` is only a public push mirror of `main` and the tags; the one thing that runs there is `.github/workflows/public-release.yml` (Forgejo ignores that folder because `.forgejo/workflows` exists). Linux jobs run on `tdp-linux`. Jobs on `tdp-windows*` labels (`vm100-tdpdf`, pve VM 100: `tdp-windows-capture` for screenshots, `tdp-windows-build` for `esign-smoke.yml` and the clean-install shots) must start only from push, `workflow_dispatch` or an API dispatch, never `pull_request` or `pull_request_target`, and must carry `if: github.actor == github.repository_owner`. Azure sign-in (signing, the blob copy, the Store API) has no client secret: the job sets `enable-openid-connect: true` and `build/ci/azure-oidc-token.sh` trades the Forgejo OIDC token for an Entra token through the fleet's oidc-mint bridge, whose allowlist is exactly `repo:doodlemania2/TDPdf:ref:refs/heads/main`, so only runs on `main` can sign. Each Forgejo token is single-use, so mint one per exchange. Forgejo has only v3 artifacts (`upload-artifact` v3.2.1, `download-artifact` v3.0.2) and an unreliable `workflow_run`, so `release.yml` starts `screenshots.yml` itself through the API. Variables: `SIGN_CLIENT_ID`, `SIGN_TENANT_ID`, `MSSTORE_*`; secrets: `FLEET_DISPATCH_TOKEN` (a Forgejo token), `RELEASE_DISPATCH_TOKEN`, `NTFY_URL`, and optionally `TDPDF_RELEASES_WRITE` / `TDPDF_RELEASES_READ` (below). CodeQL, Pages and Dependabot were dropped in the move.
- A binary is produced only by `.forgejo/workflows/release.yml`, in two stages because tag refs cannot be federated to Azure. **Pushing a tag** (`push: tags: [v*]`) runs only the small `dispatch` job, which refuses a tag whose Forgejo release is already published (a failed run's draft does not count) and then asks the Forgejo API to start `release.yml` on `main` with `{tag}`. **That `workflow_dispatch` run** (inputs `tag`, `skip_store`, `skip_intune`, `dry_run`) checks out `refs/tags/<tag>` and does the build, signing and publishing. If the job token cannot dispatch, set the repo secret `RELEASE_DISPATCH_TOKEN`. Tag style is annotated: `git tag -a v1.21.0.0 -m "TDPdf 1.21.0.0"`.
- **`release.yml` gates** (all run before anything is signed or published): the tag must match `vN.N.N.N` and equal the csproj `<AssemblyVersion>`; the tagged commit must be reachable from `origin/main`; on a tag push it refuses to overwrite a published Forgejo release (a `workflow_dispatch` re-release of a tag still works, which is the documented way to redo one in place); the `tests/PdfCore` harness must print ALL PASS; and it warns (does not fail) when the ImageSharp licence is within 60 days of expiry.
- **Pushing the tag now does the whole thing.** `release.yml` signs the exe, creates the Forgejo release, copies every file to public storage, tells `doodlemania2/tdpdf-fleet` to deploy to Intune and updates the Store; GitHub then publishes the public release from the mirrored tag — see *Automated release pipeline* below. `./release.ps1` is only an unsigned local build.

#### Automated release pipeline

The release runner is **Linux** (`tdp-linux`), so the workflow signs with **Jsign** against Azure Artifact Signing (whose own tooling is a Windows-only signtool dlib). Do not "fix" it back to `signtool` unless the runner becomes Windows.

The stages, in order (`build/ci/forgejo_release.py` does 1 and 2; `--self-test` covers it against a local fake server):

1. **Forgejo release**, what tdpdf-fleet and tdpdf.com read: the exe, `TDPdf-<version>-src.zip`, `THIRD-PARTY-NOTICES.md`, the SBOM and `SHA256SUMS.txt`. It is filled as a **draft** (every file uploaded, downloaded again and compared, `SHA256SUMS.txt` last), and published only after stage 2 has run. A failed fill deletes the draft, because Forgejo publishes a leftover draft when its tag is pushed again. A re-release of a published tag removes the checksum list first and uploads it last, so meanwhile consumers refuse the release rather than mix old and new files.
2. **Storage**: the same files at `https://tdpdfreleases.blob.core.windows.net/releases/<tag>/<file>`, each read back, `SHA256SUMS.txt` last (it being there means the set is complete). For every signed non-dry run, also with `skip_store`. A failure turns the run red but does not stop the publishing or Intune: run `store.yml` for the tag, which copies the same files (pass `skip_store=true` if the failed run had it or `MSSTORE_ENABLED` is not `true`: `store.yml` does not check that itself). If storage is filled but the Forgejo publish failed, run `store.yml` with `finish_draft=true`, which publishes that same draft; the fleet then deploys it on its own schedule. Do not re-run `release.yml` for that; it would sign and publish different bytes under the same version. A re-release of a published tag whose Forgejo publish step failed is the exception: re-run `release.yml` until it is green.
3. **Intune** (needs 1) and **Store** (needs 1 and 2).
4. **Public release**, on GitHub: `public-release.yml` runs on the mirrored tag with GitHub's own token (no secrets, no third-party actions), requires the tag's commit on `main`, waits up to 3 hours for the storage `SHA256SUMS.txt`, and publishes only if every hash matches, the exe is Authenticode-signed by The Doodle Project (Microsoft's 2020 identity root, pinned in `build/ci/public_release.py`) with the tag's file version, the notices are the tag's file and the source zip holds only the tag's files. It never changes a published release, so after re-releasing a tag that is already public, delete the GitHub release by hand (not the tag) and redo it: until then GitHub offers the old files while the site and storage have the new ones. Redo one with `workflow_dispatch` on GitHub (input `tag`).
5. **Alarm**: `public-release-alarm.yml` looks hourly and posts to ntfy once if the newest release is not on GitHub four hours after it was published.

`dry_run` creates nothing on Forgejo or in storage; it builds, signs, checks that the token can write releases and download their files, and says what it would do.

| Secret or variable | Enables | If absent |
|---|---|---|
| variables `SIGN_TENANT_ID`, `SIGN_CLIENT_ID` (no secret: OIDC bridge) | Azure Artifact Signing — the publicly-trusted signature the Store, the fleet and the public release require | **unsigned exe**: only a dry run can finish, a real run stops before creating anything |
| variables `MSSTORE_*` (no secret: OIDC bridge) | Store listing repointed at the new exe | Store step skipped |
| `FLEET_DISPATCH_TOKEN` (a Forgejo token) | starts `deploy.yml` on `doodlemania2/tdpdf-fleet` (Forgejo API `workflow_dispatch`, input `tag`), so Intune updates at once | the fleet's scheduled check deploys it eventually |
| `TDPDF_RELEASES_WRITE`, else `RELEASE_DISPATCH_TOKEN`, else the job token | creating the Forgejo release and downloading its files (release and alarm) | the run fails before creating anything |
| `TDPDF_RELEASES_READ`, else `RELEASE_DISPATCH_TOKEN`, else the job token | downloading the release in `store.yml` and `screenshots.yml` | those runs fail |

Release files are served from Forgejo's web routes, where a job token may see nothing on a private repository, hence the token secrets.

**Intune lives in the private repo `doodlemania2/tdpdf-fleet`** (#178), not here: the deploy script, the detection and telemetry-policy scripts, the tenant ids and the Graph credentials. On the dispatch above (or its fallback schedule) its workflow compares the highest published Forgejo release with the version Intune reports. It downloads the exe from that release (with its own read token), refuses it unless the SHA-256, the Authenticode signature (`CN=The Doodle Project`) and the file version all match the tag, stamps the detection rule's minimum version from the tag, and adds a content version to the existing Intune app (assignments untouched). The fleet's cron says every 15 minutes, but GitHub ran it only every 3-5 hours (2026-11-07), so don't rely on a schedule. `workflow_dispatch` here accepts `skip_intune: true`; the fleet's own Actions tab redeploys any tag. Nothing about Intune goes back into this public repo. `docs/intune-distribution.md` stays public as the general admin guide (switches, scopes, detection, policy keys) for anyone deploying TDPdf.

- Signing is **Azure Artifact Signing** (account `tdp`, profile `TDPCertProfile`, endpoint `https://eus.codesigning.azure.net`), reached with Jsign 7.5 pinned by SHA-256. The private key lives in Microsoft's HSMs and never touches the runner. Its certificates last **three days**, so the service timestamps every signature itself — do not add a `--tsaurl`. The old private-PFX fallback was retired after v2.0.0.0 shipped through Artifact Signing.
- The public site is **tdpdf.com**, built from the private repo `doodlemania2/tdpdf-site` (moved out of `build/site/` on 2026-10-31). That repo checks this one out and reads `PRIVACY.md`, `THIRD-PARTY-NOTICES.md` and `Resources/splash-logo.png` from it, so those three stay here and the privacy policy still changes in the same PR as the app change. It reads the releases from Forgejo and refuses one that GitHub does not serve yet, since its download buttons point there. It rebuilds on a 15-minute fingerprint check (latest release plus those files) and on a push there. Its `/version.json` is what TDPdf's update check reads (`Services/UpdateCheck.cs`). It deploys to the edge registry and a doodlessd runner; the container publishes only on `127.0.0.1:18106` and the shared Cloudflare tunnel `public-fleet` (K3s repo, `services/edge/public-fleet/config.yml`) is the only way in. Nothing to run by hand after a release. Do not reintroduce a CMS (Ghost was retired 2026-10-23). The screenshot demo PDFs live in `build/screenshots/demo/` (used by `screenshots.yml` and the TextSearch test).

## Architecture

Single-window WPF app with no DI and no view-model layer beyond `ZoomViewModel`. Most UI behavior lives on the `MainWindow` class, which is **split across one `partial class` per feature area** — `MainWindow.xaml.cs` (about 8,500 lines) plus the files below. `MainWindow.xaml.cs` is still the largest by far and still holds everything that has not been extracted: window chrome, menus, settings, view modes, link overlays, tools (crop, redaction, shapes, form-field authoring), selection, annotation management and rendering, measure, dirty tracking, zoom, drag/drop, MRU, print, themes, install/uninstall. New UI features go in the partial that owns the area, or in `MainWindow.xaml.cs` when no partial fits.

| File | Holds |
|---|---|
| `MainWindow.Files.cs` | File operations (open/save/save-as/flatten/merge/split) + the file toolbar handlers |
| `MainWindow.Canvas.cs` | Canvas interaction — pointer/mouse handling, panning, tool gestures, annotation hit-testing, drag/resize |
| `MainWindow.TextEditing.cs` | Inline text editing (double-click) + text box handling |
| `MainWindow.Forms.cs` | Interactive AcroForm field overlays (form filling) |
| `MainWindow.Signatures.cs` | Signatures: draw/import/place, `signatures.json` store |
| `MainWindow.ContinuousView.cs` | Continuous (vertical-strip) view |
| `MainWindow.Sidebar.cs` | The page sidebar (PageList) / page viewer and multi-document tab switching |
| `MainWindow.Bookmarks.cs` | Bookmark editing (#133): add / rename / child / reorder / retarget / delete |
| `MainWindow.Undo.cs` | Snapshot-based undo helpers |
| `MainWindow.Placement.cs` | Remembers the main window's position, size and maximized state; opens a torn-off tab's window beside its source (rules in `Services/WindowPlacementMath.cs`) |
| `MainWindow.ThumbOverlay.cs` | Unsaved annotations drawn on the Pages sidebar's thumbnails |
| `MainWindow.HighlightComposite.cs` | Highlights as a multiply blend on screen, matching how they are saved and printed |
| `MainWindow.Session.cs` | Offering the last session back at launch (the save/merge side and `RestoreSessionAsync` live in `MainWindow.xaml.cs`) |
| `MainWindow.WhatsNew.cs` | "What's new": the release notes of every version since the last one seen, shown once after an update |
| `MainWindow.MultiSelect.cs` | The mark selection set (Shift/Ctrl click, drag box, move/nudge/delete together, restyle together) and grouping |
| `MainWindow.MarkClipboard.cs` | Copy / cut / paste of marks, pictures and text (private clipboard format, JSON) |
| `MainWindow.MarkArrange.cs` | Align, space evenly and match size of selected marks (geometry in `Services/MarkArrange.cs`) |
| `MainWindow.ContextMenus.cs` | Every right-click menu, built for what is under the pointer from `Services/ContextMenuModel.cs` (quick-action row, colour/opacity/width rows, the user's order from `Services/MenuLayouts.cs`, "Edit Menu…" in `TdpDialog.EditMenu.cs`) |
| `MainWindow.Search.cs` | Search bar (Ctrl+F) and match navigation |
| `MainWindow.Keyboard.cs` | Keyboard shortcut dispatch |
| `MainWindow.KeyboardMapOverlay.cs` | Visual keyboard for the F1 / Ctrl+? shortcuts overlay |
| `MainWindow.ToolSettings.cs` | Tool settings bars (draw, crop, text, shape) and the colour palette / picker |
| `MainWindow.TabDrag.cs` | Cross-window tab drag (uses `Services/WindowTransfer.cs`) |
| `MainWindow.AnnotationBake.cs` | Baking annotations into the saved PDF |
| `MainWindow.TextSelection.cs` | Flowing text selection and line-hugging markup |
| `MainWindow.Ocr.cs` | OCR (Tesseract): recognize text on a page/region, searchable-PDF export |
| `MainWindow.Transform.cs` | Transform tool (fine-angle rotate, scale, flip, straighten) |
| `MainWindow.DocInvert.cs` | Invert document colours / night mode |
| `MainWindow.ExportImages.cs` | Export pages as PNG/JPEG |
| `MainWindow.AppScale.cs` | App-wide UI chrome scale |
| `MainWindow.BatchMode.cs` | Headless `--batch-resave` CLI mode |
| `MainWindow.Cli.cs` | Dispatcher for every headless CLI command |
| `MainWindow.ESignature.cs` | Electronic Signature (Documenso): File menu handlers, settings section, connect-on-demand |
| `MainWindow.ESignatureFields.cs` | Electronic Signature: field placement mode on the canvas |
| `MainWindow.ESignatureRequests.cs` | Electronic Signature: Signature Requests, downloads, signed-document state |
| `MainWindow.ESignatureSelfSign.cs` | Electronic Signature: Sign This Document |
| `MainWindow.ESignatureVerify.cs` | Electronic Signature: Verify Signatures and Document Info digital signatures |
| `MainWindow.ESignatureWeb.cs` | Electronic Signature: the signing service's pages inside TDPdf (WebView2) |
| `MainWindow.CanvasTools.cs` | Per-tool mouse handlers that `Canvas_MouseLeftButtonDown/Up` dispatch to |
| `MainWindow.Stamps.cs` | Stamp tool (standard, text and picture stamps, saved as real /Stamp annotations; `Services/StampWriter.cs`) |
| `MainWindow.Watermark.cs` | Watermark and Remove Watermark (marked-content artifacts; `Services/WatermarkWriter.cs`) |
| `MainWindow.PageImages.cs` | Pictures in the page content: select, move, resize, delete, copy, replace, save (PDFium page objects; `Services/PdfImageObjects.cs`) |
| `MainWindow.PictureExtract.cs` | Extract Image: a box or colour area of a picture into a transparent picture mark |
| `MainWindow.Paragraphs.cs` | Edit Paragraph: find, edit and reflow a whole paragraph (`Services/Paragraph*.cs`, `Services/PdfParagraphEdit.cs`) |
| `MainWindow.RasterizeRegion.cs` | Rasterize Region: a box becomes a picture and the content under it leaves the page |
| `MainWindow.MergeDialog.cs` | Merge Files dialog with page arrangement (`Services/MergePlan.cs`, `Services/PdfMerger.cs`) |
| `MainWindow.Attachments.cs` | List and save file attachments (`Services/PdfAttachments.cs`, `Services/AttachmentNames.cs`) |
| `MainWindow.FlattenOptions.cs` | Save Flattened resolution step |
| `MainWindow.Compare.cs` | Compare PDFs entry point (`Services/CompareWindow.cs`, `Services/PdfCompare*.cs`) |
| `MainWindow.Accessibility.cs` | Check Accessibility panel and fixes (`Services/PdfUa*.cs`) |
| `MainWindow.ExportEpub.cs` | Export as EPUB (`Services/EpubExport*.cs`) |
| `MainWindow.Books.cs` | Open EPUB and DjVu books by converting them to a temp PDF (`Services/Epub*.cs`, `Services/Djvu*.cs`; DjVu decodes in the `--djvu-worker` child process) |
| `MainWindow.SignatureEditor.cs` | Signature editor: ink colour, pen width, threshold and feather for imported signatures, PNG export |
| `MainWindow.MonitorColor.cs` | Monitor colour matching (`Services/Color*.cs`, `Services/LcmsNative.cs`) |
| `MainWindow.SideBySide.cs` | Split view as two snapped windows, and the read-only second view (`Services/ReadOnlyGate.cs`) |
| `MainWindow.PairedSidebar.cs` | Two-column thumbnail sidebar (`Controls/PairedThumbnailPanel.cs`) |

`TdpDialog` is **not** a `MainWindow` partial — it is the standalone themed `MessageBox` replacement, a `static partial class` split across `TdpDialog.cs` and `TdpDialog.PageRange.cs` (the page-range prompt). Alongside `Services/`, `ViewModels/` and `Diagnostics/`, `Models/` holds `Annotations.cs` and `PageThumbItem.cs`, and `Controls/` holds the small reusable WPF controls and layout helpers (`SafeCanvas`, `SafeWrapPanel`, `GridLengthAnimation`, `RadioGroupKeyboard`, `LayoutRace`).

These files were produced by a pure move-only split; the banner comments (`// ====`) inside them are the original region markers, so a region's members are still in their original order. Private nested types (`DocumentContext`, `UndoEntry`, `RenderedPage`, `LinkInfo`, `FormFieldInfo`, …) may be declared in any partial — most remain in `MainWindow.xaml.cs`.

- There is no `MainWindowViewModel` (the never-instantiated stub was deleted in 2.2.1.0). `ViewModels/` holds only `ZoomViewModel`. `Services/` holds the extracted, UI-independent logic (mostly pure and covered by `tests/PdfCore`): PDF read/write helpers (`PdfItems`, `PdfNamedDestinations`, `PdfSaveNormalizer`, `PdfFormText`, `PageRaster`), `TempFiles`, `ZipLimits`, `OcrModelCatalog`, the Documenso client, printing, and so on. `Diagnostics/PrivilegedPathGuard` guards privileged file paths.
- `Models/Annotations.cs` holds the entire annotation data model: `PageAnnotation` subclasses (`TextAnnotation`, `InkAnnotation`, `HighlightAnnotation`, `TextEditAnnotation`, `ImageEditAnnotation`, `CropAnnotation`, `SignatureAnnotation`) plus `SavedSignature` for JSON persistence.

**Three PDF libraries, each used for what it's best at — don't swap them:**

| Library | Role |
|---|---|
| Docnet.Core (PDFium) | Page rasterization for on-screen rendering and the 150 DPI "Save Flattened" export. Docnet provides the managed wrapper only; `bblanchon.PDFium.Win32` supplies the native `pdfium.dll`. |
| PdfSharpCore | Page geometry, merge/split, writing annotations into the saved PDF. |
| PdfPig (aliased `PdfPigDoc`) | Text extraction: search, drag-select copy, font matching for inline text edits. |

**Annotation flow:** `_annotations` is a `Dictionary<int pageIndex, List<PageAnnotation>>`. On-screen annotations live on a transient WPF `AnnotationCanvas` overlay; on save they're baked into the PDF via PdfSharpCore. "Save Flattened" instead rasterizes every page through PDFium so nothing remains editable.

**Other load-bearing behaviors:**
- Window frame: the native frame is the default (`UseNativeWindowFrame`, `Properties/Settings.cs`, applied at startup in `ApplyInitialWindowChromeSettings`, so changing it needs a restart). The custom chrome is the opt-out: `WindowStyle=None` + `AllowsTransparency=True`. The custom frame's `WM_GETMINMAXINFO` hook in `MainWindow_SourceInitialized` keeps maximize from covering the taskbar — preserve it if touching window sizing. All dialogs are custom dark-themed windows; never use `MessageBox.Show` or default file-dialog chrome for new UI.
- Self-installer: launching from outside the install path runs portable with a status-bar "Install TDPdf..." button (`MainWindow.Install_Click`); if TDPdf is already installed per-user it shows the installed version and offers Upgrade / Reinstall / Uninstall into the DETECTED scope (decision in `Services/PortableInstallPolicy.cs`), and a machine-wide (Intune) install is only explained, never overwritten or removed. A fresh install installs per-user to `%LOCALAPPDATA%\Programs\TDPdf\` (no UAC), registers ProgID `TDPdf.pdf`, uninstalls via deferred batch file. `TDPdf.exe "file.pdf"` opens directly.
- Password-protected PDFs: prompt for password, write a decrypted copy to a temp file, work against that for the session.
- Signatures persist to `signatures.json` in `%LOCALAPPDATA%\TDPdf` (a copy left next to the EXE by older versions is migrated on first read, never overwriting). Drawn (`Strokes`) and imported-image (`ImageData` base64 PNG) variants share `SavedSignature`; `ImageData != null` is the discriminator.
- **`PRIVACY.md` is the published privacy policy** (tdpdf.com/privacy, Help ▸ Privacy Policy). Any change to what `Diagnostics/` collects or what Electronic Signature sends updates it in the same PR. Keep it written for users: no maintainer notes or version history in it.
- Telemetry (`Diagnostics/`) is opt-in and a no-op by default — gated on an OTLP collector provisioned by Intune policy under `HKLM\SOFTWARE\Policies\TDPdf\Telemetry` (`OtlpEndpoint` + `OtlpToken`), which exports to self-hosted SigNoz. Never expose a raw `TrackException`; crash reporting goes through `Sanitizer` to scrub paths. Application Insights, the build-time-embedded key and `%ProgramData%\TDPdf\telemetry.dat` were all removed in 1.24.0.0 — do not reintroduce a compiled-in destination.

## Conventions

- XAML-named controls the codegen can't resolve are re-fetched in the constructor via `FindName(...)!` into `_camelCase` fields (see the `// Manual element refs` block). Follow that pattern for new named XAML elements.
- UI palette is centralized in `MainWindow.xaml` resources (`BgDark`, `BgPanel`, `AccentGreen`, `DangerRed`, …) and theme dictionaries under `Themes/` (Dark, Light, HighContrast). Use those brushes; don't hardcode hex colors. Toolbar glyphs are `Segoe MDL2 Assets`.
- Call `MarkDirty()` on any change that mutates the document (it sets `_isDirty` and recolours the Save button), and route open/close paths through the existing dirty-check prompts.
- **App icon.** `Resources/tdpdf-icon.ico` is generated by `build/generate-app-icon.py` (needs Pillow, build-time only — the checked-in `.ico` is what the build consumes). It lifts the gold mark out of `Resources/splash-logo.png` at generation time, so changing the brand logo and re-running keeps them in sync. Three artworks, not one scaled down: 48px and up carry ruled lines, 32px drops them, 24px and below give the mark most of the page — a thin-stroked glyph goes sub-pixel at 16px otherwise. The ICO container is hand-written for that reason; Pillow's writer rescales one source and cannot take per-size artwork.
- **Third-party notices.** TDPdf ships as one self-contained exe, so MIT/BSD/Apache notices must travel inside the binary. `THIRD-PARTY-NOTICES.md` is generated by `build/generate-third-party-notices.ps1`, embedded via `EmbeddedResource`, shown under Help > Third-Party Licenses, and attached to each release. **Regenerate it whenever a `PackageReference` changes in `TDPdf.csproj` or `third_party/PdfSharpCore/PdfSharpCore.csproj`** — nothing fails if you forget, the notices just go stale. The native payloads (PDFium's 1,300-line aggregate, Leptonica, the Tesseract engine) are invisible to licence scanners and are curated by hand in that script.
- **ImageSharp licence.** SixLabors.ImageSharp 4.x (via `third_party/PdfSharpCore`) fails a **Release** build without a Six Labors licence. `third_party/PdfSharpCore/sixlabors.lic` is TDPdf's free community licence, scoped to the assemblies `TDPdf`, `PdfSharpCore` and `PdfCore.Tests`, and expires **2028-01-14**: renew it at licensing.sixlabors.com before then (`release.yml` warns when a release is cut within 60 days of expiry). Six Labors allows committing it publicly. Don't delete it, and don't drop back to ImageSharp 2.x/3.x, which carry unfixed advisories.
- Versioning: see the **Release checklist** under Build / publish / release. Three files move together, and `main` is push-protected, so they must all be in the same PR — there is no fixing one up afterwards without a second PR.
- **Feature list.** `presence/features.json` lists every user-facing feature for tdpdf.com and its docs, checked against `schemas/features.schema.json` in the private `doodlemania2/fleet-presence` repo. Add an entry (`status: building`) when a new feature starts, flip it to `ready` in the PR that ships it (that flip drafts a social post), and keep each feature's `sources` globs pointing at the files that implement it, because they decide which screenshots a push re-captures. Summaries follow the release-notes copy rules.
- GPLv3 compliance: keep `LICENSE` and `NOTICE` intact, preserve upstream copyright headers, never reintroduce upstream personal branding. New dialog titles / product strings must say "TDPdf".

<!-- BEGIN derek-task-inbox — shared block, identical in every CLAUDE.md under /Volumes/Data/repos. Edit all copies together. Canonical source: the Outline "Protocol" page linked below. -->

## Handing work back to Derek — a Paperclip task

Derek runs many agents at once, so a task mentioned only in a chat reply is lost. **Anything
that requires Derek personally must be filed as a Paperclip task in the same turn you discover
it**, and then also mentioned in your reply. The Outline Task Inbox closed on 2026-10-01; its
page is read-only history, so do not append to it.

- Board: company **TDP** at `https://paperclip.tail890bc.ts.net:8443` (Paperclip API or the
  `create_task` tool), in the project that owns the work
- Full spec: [Protocol — how agents file tasks](https://outline.thedoodleproject.net/doc/protocol-how-agents-file-tasks-lLeYcUvbS4) — canonical if it disagrees with this block

**Which direction is which.** A Paperclip task is work *for Derek*: approvals, decisions,
merging to `main`, entering a credential, vendor-UI clicks (CCB, Stripe, Power Platform, Azure
Portal, Exchange), phone calls, hand-verifying prod. Work *for agents* — bugs, features,
refactors, investigations — is a **GitHub issue** in the owning repo. If an agent could do it,
do it. Status and findings belong in your reply.

**Filing a task.** Search the board first; if it is already filed, comment on that task instead
of filing a second copy. The description carries **Why**, **Do (Derek)**, **Done when** and
**Context**, and must stand alone: Derek opens it cold days later and finishes it without asking
a question. That means real GUIDs and record IDs, the Dataverse org name (`stfoafrisco-prod` vs
`stfoafrisco-staging`), the PR/issue link, and copy-pasteable commands. Never put a secret value
in a task; name the Key Vault secret instead. Set priority `high` (an agent or a parishioner is
stuck), `medium` or `low`, and status `blocked` with an unblock action naming what Derek does.
A decision also gets an `ask_user_questions` card with the real options. Give the task
identifier in your reply. There is nothing to tick or sweep; closing the task is the whole of it.

If your session cannot reach the board (no `create_task` tool and no Paperclip credentials —
the usual case for a local Claude Code session), say so explicitly and put the fully-formatted
task inline in your reply rather than dropping it.

<!-- END derek-task-inbox -->

## Worktrees

Follow the shared convention in `/Volumes/Data/repos/CLAUDE.md`:

- Create: `/Volumes/Data/repos/_tools/wt new TDPdf <issue#>-<slug> [branch]`. It freshens the primary and cuts `/Volumes/Data/repos/TDPdf.worktrees/<issue#>-<slug>` from `origin/main`.
- Reclaim: `/Volumes/Data/repos/_tools/wt done TDPdf <issue#>-<slug>` once the branch has landed on `main`.
- Leave the primary checkout on `main` and clean. Do not use `git stash`, because all worktrees share one stash stack.
