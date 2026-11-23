# Notification policy — 1.0.3-hotfix.2

The user requested that no ChatGPT announcement, banner or notification pause automation. Quota information should be read from actual assistant replies. This supersedes the hotfix.1 success-notice allowlist.

The screenshot still reports AttachmentUI, not ProviderWarning. It establishes an upload failure, but does not prove which live input/selector caused it. No actual secondary-PC DOM was captured during this change.

## Reproduced before changing production code

Using the real GptWebClient and native WebView2 downloads on locally intercepted pages:

- Unknown notification: ProviderWarning, 1 Send, 0 downloads.
- Quota-like notification: RateLimited, 1 Send, 0 downloads.
- Announcement with a misleading attachment button: AttachmentUI, 0 Send, 0 downloads.
- Notification saying Thinking: generation timeout, 1 Send, 0 downloads.

Each has a red result in `artifacts/chatgpt-notifications/red-*.json`.

## New behavior

Provider status and readiness blocking read only the latest assistant reply. Nested toast/status content is removed before interpreting quota/error text; page-wide and global-alert text no longer controls the operation. An actual quota/error reply still stops the queue. Announcement controls are excluded from upload selection and generation activity detection, and their images cannot become generated candidates.

The upload adapter prefers controls within the composer form and uses stable element tokens to avoid clicking the same add button again when selecting the upload menu item. It continues requiring a verified live file input and an uploaded preview, with no ambiguous-input bypass.

The update adds no database/schema change and preserves the existing one-Send/recovery and native-download contracts. The updater and its data-preservation tests remain applicable, with the folder picker defaulting to the existing per-user installation when found.

## Verification

Run `scripts/test-gpt-notifications.ps1`: 11 single cases and two three-operation sequences through the production provider. Check actual chat warnings/limits/network errors remain blocked while all announcement cases can finish with one Send and one native download. Existing alternative-image, thumbnail, ambiguous-input and wrong-conversation cases are checked separately. `scripts/test-fast.ps1` covers the deterministic suite and the real SQLite updater-preservation test.

These are local browser fixtures, not authenticated live ChatGPT acceptance. No remote update or user database reset is performed by preparing this package.
