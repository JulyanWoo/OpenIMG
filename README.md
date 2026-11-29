<p align="center">
  <strong style="font-size: 2.2em;">OpenIMG</strong><br>
  <em>Conservative furniture photo restoration for Windows</em>
</p>

<p align="center">
  <img src="https://img.shields.io/badge/Windows-x64-0078D4?style=for-the-badge&logo=windows&logoColor=white" alt="Windows x64" />
  <img src="https://img.shields.io/badge/Rust-2024-93450A?style=for-the-badge&logo=rust&logoColor=white" alt="Rust 2024" />
  <img src="https://img.shields.io/badge/Distribution-Source_build-475569?style=for-the-badge" alt="Build from source" />
</p>

OpenIMG is a Rust desktop application for improving furniture photographs while preserving the physical structure shown in the original image. It combines local analysis, GPT-assisted restoration, and a side-by-side comparison.

The Windows build ships as a portable application. The restoration flow registers each received image and can save a copy to a configured output folder.

## Workflow

```text
Import photo
        ↓
Verify the original and analyze locally
        ↓
Restore with GPT
        ↓
Receive and save the result
        ↓
Compare with the original and retry if desired
```

## Key features

- **GPT restoration:** uses the GPT web interface in WebView2 with a session authenticated by the user.
- **Local analysis:** prepares image and furniture evidence for the restoration workflow.
- **Diagnostics:** Barrier 3 remains available through `--validate` for engineering and calibration.
- **Comparison:** see the original and the result together, and start a separate attempt when needed.
- **Output:** save results manually or automatically to a chosen folder. OpenIMG preserves the original.
- **Local data:** the database, settings, and authenticated browser profile are stored in the user's data directory.

## Build and run

Build on Windows x64 with Rust and a Windows linker. OpenIMG uses Microsoft Edge WebView2 Runtime for its browser workflow. Follow the [Windows packaging instructions](rust/README.md#paquete-local-para-windows-x64) to provision the pinned native DLLs and package the detector. Launch the packaged executable with `OpenIMG.exe --desktop`.

Run the deterministic Rust tests from the repository root.

```powershell
cargo test --locked --manifest-path rust/Cargo.toml
```

For offline browser checks, run the packaged executable with `--draft-fixture`. To include the native OpenCV cardinality test, set `OPENIMG_OPENCV_DLL` to the pinned library and add `-- --include-ignored` to the test command. See [contributing](CONTRIBUTING.md).

The [application review and integration plan](docs/REVISION_APLICACION_E_INTEGRACIONES.md) records the operational gaps and the entry points for Metadata Cleaner and Furniture Sorter.

## Data and privacy

By default, OpenIMG stores settings, the database, logs, operations, and the WebView2 profile under `%LocalAppData%\OpenIMG-Rust`. Do not add personal or customer photographs, databases, logs, browser profiles, credentials, provider telemetry, or generated results to the repository.

The GPT account is authenticated inside WebView2. The session is local to the user and must not be copied or shared. Before sending an image to GPT, make sure you are authorized to process it with an external service.

## Repository structure

| Path | Contents |
|---|---|
| `rust/src` | Desktop application, restoration pipeline, WebView2 automation and persistence |
| `rust/tests` | Image metric regressions and saved reference decisions |
| `rust/package-windows.ps1` | Portable Windows packaging |
| `models/detection` | Detector manifest and labels |
| `docs` | Project documentation and historical workflow notes |


## License and distribution

OpenIMG-authored code is licensed under the MIT License; see [LICENSE](LICENSE). Dependencies remain under their own licenses and notices, described in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md). The YOLO model and local icon are excluded from this snapshot and must not be added to a public package until their licensing and provenance have been resolved separately. See [LICENSING.md](LICENSING.md) for the scope of the project license.

## Notice

Image restoration can alter visual details and should not be treated as evidence of an object's actual state. Preserve the original and review every candidate before using or sharing it.
