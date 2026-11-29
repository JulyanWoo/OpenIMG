# Contributing

## Prerequisites

- Windows x64
- Rust and a Windows linker
- Microsoft Edge WebView2 Runtime for manual desktop/provider checks

## Verify changes

Run the deterministic suite from the repository root:

```powershell
cargo test --locked --manifest-path rust/Cargo.toml
```

The default suite includes the saved Barrier 3 reference cases. For the native OpenCV test, set `OPENIMG_OPENCV_DLL` to the pinned library and append `-- --include-ignored` to the test command. Provision the DLLs using the [Windows packaging instructions](rust/README.md#paquete-local-para-windows-x64).

For browser automation changes, run the packaged executable with `--draft-fixture` and run it again without arguments to exercise download and recovery. These checks use local pages, synthetic images and isolated profiles.

## Data and privacy boundaries

- Use synthetic or explicitly redistributable test fixtures; never add personal/customer photographs to a change.
- Do not submit `settings.json`, SQLite databases, logs, WebView2 profiles, provider telemetry, downloads, or generated images.
- Keep provider automation behind the provider boundary and keep local deterministic validation independent from provider availability.
- Preserve originals and keep automated decisions separate from human review and explicit export.
- Do not change Barrier 3 thresholds or enable Barrier 4 as part of an unrelated change.

Please describe which build and deterministic tests you ran. Do not run authenticated GPT or historical calibration commands as a routine contribution check.
