# ChatGPT UI compatibility — 2026-11-12

Target: existing OpenIMG V1.2 installation, update `1.0.3-hotfix.1`.

## Evidence and reproduction

The supplied screenshot shows `AttachmentUI` before the next Send: no unique connected, enabled image input was accepted. It also shows the green image-saved/share notice. The exact input markup and multiple-result live DOM were not captured; the upload input's accept filter and count remain unverified against that PC.

The production WebView2 client, running intercepted local pages with native browser downloads, reproduced four failures before the production changes:

| Case | Before | After |
| --- | --- | --- |
| Image-saved alert | ProviderWarning, 1 Send, 0 downloads | FileVerified, 1 Send, 1 download |
| Generic file input without chooser event | AttachmentUI, 0 Send | FileVerified, 1 Send, 1 download |
| Three alternatives with local preference | Bounded failure, 1 Send, 0 downloads | FileVerified, 1 Send, 1 download of option 1 |
| Viewer repeating its source as thumbnail | Bounded failure, 1 Send, 0 downloads | FileVerified, 1 Send, 1 download |

An additional red/green check proved that an actual warning during active generation previously waited until timeout. It now reports ProviderWarning immediately, without downloading or resending.

Reproduction/results: `artifacts/chatgpt-november/red-*.json`, `green-*.json`, and `final-*.json`. Runtime fixtures and their profiles remain outside Git.

## Narrow production changes

- `GptDomAdapter.cs`: recognize only the explicit image-saved notice as informational, retaining unknown alerts and explicit error/limit language as blockers. Snapshot stable input tokens, composer scope and directory status.
- `GptWebClient.cs`: accept generic file inputs after a confirmed upload action; select only a unique eligible input, uniquely introduced input or unique composer-scoped input. Revalidate its token, live node, type, accept filter and directory/disabled flags through CDP before assigning the source. The existing uploaded-preview requirement remains mandatory.
- `GptDomAdapter.Operation.cs`: select the first candidate through its own preference control for multiple alternatives; do not react to unrelated page preferences. Distinguish the full-size owned viewer image from repeated thumbnails. Keep one native download and the existing conversation/candidate checks. Actual warnings precede generation waiting.
- `IGptWebClient.cs`: additive diagnostic fields only; no persistent schema change.

No prompt, restoration policy, review decision, SQLite schema, retry policy or completed-job reset was changed. Recovery does not Send again.

## Verification

- Existing deterministic suite: 281/281 before adding the updater integration checks.
- Existing production WebView2 fixture matrix: 24/24.
- New compatibility script `scripts/test-gpt-update.ps1`: 10 individual cases plus 2 sequences of 3 operations on the same browser. Both sequences verify 3 Sends, 3 native downloads and a durable output hash/path before starting the next operation. They cover persistent success notices and three alternatives. Unknown alerts, active warnings, limits, wrong conversation/prompt, ambiguous input and directory inputs remain blocked.
- `UpdateDataPreservationTests`: a real isolated SQLite library with Pending, Failed, Accepted and NeedsReview records survives the shipped updater byte-for-byte. Custom DB location, settings, installed model and saved output hashes are unchanged; a corrupt payload is rejected before application mutation. Backups contain the original DB and settings. The script is invoked using Windows PowerShell, matching the double-click launcher.
- Release publish: complete self-contained Windows x64 application with matching assembly versions and hash manifest. No user DB/settings, GPT profile or model is in the update payload. Existing installed models remain in place.

The remote desktop was observed, but Computer Use was stopped with physical Escape during the app-opening attempt. No further desktop input was issued. The update was not applied remotely, and no authenticated live GPT acceptance was performed. Local fixture success is not a claim of live ChatGPT certification.

## Data-preserving delivery

`scripts/Build-OpenImgUpdate.ps1` produces the ZIP, full application payload, build manifest, per-file SHA-256 manifest, instructions and updater. `Actualizar-OpenIMG.cmd` opens the folder picker. The updater requires OpenIMG closed, validates the complete payload before copying, backs up application binaries plus user settings/SQLite (custom DB path and WAL/SHM included), and overwrites only manifested application files. It does not reset statuses, delete data, alter models or copy browser credentials. Existing renamed apphosts are refreshed to preserve shortcuts. No production installation or active user database was modified while preparing the package.
