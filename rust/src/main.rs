use std::{
    borrow::Cow,
    error::Error,
    fs,
    path::{Path, PathBuf},
    process::Command,
    time::{Duration, Instant},
};

use tao::{
    event::{Event, WindowEvent},
    event_loop::{ControlFlow, EventLoopBuilder},
    platform::run_return::EventLoopExtRunReturn,
    window::WindowBuilder,
};
use wry::{NewWindowResponse, PageLoadEvent, WebContext, WebViewBuilder, http::Response};

mod barrier;
mod capture;
mod cardinality;
mod corrective;
mod desktop;
mod detection;
mod draft;
mod gpt;
mod gpt_panel;
mod history;
mod library;
mod metrics;
mod negative_space;
mod scene_color_validation;
mod visual_artifacts;
mod opencv;
mod prompt;
mod queue;
mod registration_estimation;
mod restoration;
mod source_estimation;
mod source_preparation;
mod review;

const PAGE_URL: &str = "http://openimg-test.localhost/";
const DOWNLOAD_ORIGIN: &str = "blob:http://openimg-test.localhost/";
const PAGE: &str = include_str!("fixture.html");
const IMAGE: &[u8] = include_bytes!("candidate.png");
const CHECKPOINT: &[u8] = b"openimg-webview-probe/v1:download-expected\n";

enum ProbeEvent {
    Ready,
    DownloadCompleted {
        path: Option<PathBuf>,
        success: bool,
    },
}

fn main() -> Result<(), Box<dyn Error>> {
    let mut args = std::env::args_os().skip(1);
    if let Some(mode) = args.next() {
        if mode == "--barrier-report" {
            let path = args.next().ok_or("Missing measured report JSON path")?;
            if args.next().is_some() {
                return Err("Unexpected arguments".into());
            }
            let mut report = serde_json::from_slice(&fs::read(path)?)?;
            barrier::apply(&mut report)?;
            println!("{}", serde_json::to_string_pretty(&report)?);
            return Ok(());
        }
        if mode == "--desktop" && args.next().is_none() {
            return desktop::open();
        }
        if mode == "--prompt" {
            let kind = args
                .next()
                .and_then(|value| value.into_string().ok())
                .ok_or("Expected prompt kind")?;
            let argument = args.next();
            if args.next().is_some() {
                return Err("Unexpected arguments".into());
            }
            print!("{}", prompt::tool(&kind, argument.as_deref())?);
            return Ok(());
        }
        if mode == "--draft-fixture" && args.next().is_none() {
            return draft::fixture(IMAGE);
        }
        if mode == "--history" {
            return history::run(&args.collect::<Vec<_>>());
        }
        if mode == "--queue" {
            return queue::run(&args.collect::<Vec<_>>());
        }
        if mode == "--library" {
            let database = args.next().ok_or("Missing OpenIMG database path")?;
            let project = args.next().map(|value| value.into_string());
            let offset = args.next().map(|value| value.into_string());
            if args.next().is_some() {
                return Err("Unexpected arguments".into());
            }
            let project = project.transpose().map_err(|_| "Invalid project ID")?;
            let offset = offset.transpose().map_err(|_| "Invalid library offset")?;
            return library::list(Path::new(&database), project.as_deref(), offset.as_deref());
        }
        if mode == "--prepare" || mode == "--validate" {
            let original = args.next().ok_or("Missing original image path")?;
            let models = args.next().ok_or("Missing detector model directory")?;
            let runtime = args.next().ok_or("Missing ONNX Runtime DLL path")?;
            let candidate = if mode == "--validate" {
                Some(args.next().ok_or("Missing candidate image path")?)
            } else {
                None
            };
            if args.next().is_some() {
                return Err("Unexpected arguments".into());
            }
            let candidate_ref = candidate.as_deref().map(Path::new);
            return restoration::run(
                Path::new(&original),
                Path::new(&models),
                Path::new(&runtime),
                candidate_ref,
            );
        }
        if mode == "--detect" {
            let image = args.next().ok_or("Missing original image path")?;
            let models = args.next().ok_or("Missing detector model directory")?;
            let runtime = args.next().ok_or("Missing ONNX Runtime DLL path")?;
            if args.next().is_some() {
                return Err("Unexpected arguments".into());
            }
            let objects =
                detection::detect(Path::new(&image), Path::new(&models), Path::new(&runtime))?;
            println!("{}", serde_json::to_string_pretty(&objects.detections)?);
            return Ok(());
        }
        if mode == "--gpt-diagnose" {
            let conversation = args.next().map(|value| value.into_string().map_err(|_| "Invalid conversation URL")).transpose()?;
            if args.next().is_some() {
                return Err("Unexpected arguments".into());
            }
            return gpt::diagnose(conversation.as_deref());
        }
        if mode == "--gpt" || mode == "--gpt-new" {
            if args.next().is_some() {
                return Err("Unexpected arguments".into());
            }
            return gpt::open(mode == "--gpt-new", None);
        }
        let directory = args.next().ok_or("Missing probe directory")?;
        if args.next().is_some() {
            return Err("Unexpected arguments".into());
        }
        return match mode.to_str() {
            Some("--download") => download(Path::new(&directory)),
            Some("--recover") => recover(Path::new(&directory)),
            _ => Err("Unknown probe mode".into()),
        };
    }

    let temporary = tempfile::Builder::new()
        .prefix("openimg-webview-")
        .tempdir()?;
    let executable = std::env::current_exe()?;
    for mode in ["--download", "--recover", "--recover"] {
        let status = Command::new(&executable)
            .arg(mode)
            .arg(temporary.path())
            .status()?;
        if !status.success() {
            return Err(format!("Probe phase {mode} failed: {status}").into());
        }
    }
    Ok(())
}

fn recover(directory: &Path) -> Result<(), Box<dyn Error>> {
    if fs::read(directory.join("download.checkpoint"))? != CHECKPOINT {
        return Err("Unrecognized download checkpoint".into());
    }
    let candidate = directory.join("download").join("candidate.png");
    if fs::read(candidate)? != IMAGE {
        return Err("Downloaded bytes differ from the fixture".into());
    }
    println!("Recovered and verified the PNG from disk without starting WebView2.");
    Ok(())
}

fn download(directory: &Path) -> Result<(), Box<dyn Error>> {
    let download_directory = directory.join("download");
    fs::create_dir(&download_directory)?;
    let destination = download_directory.join("candidate.png");
    let mut event_loop = EventLoopBuilder::<ProbeEvent>::with_user_event().build();
    let window = WindowBuilder::new()
        .with_title("OpenIMG · WebView2 migration probe")
        .with_visible(false)
        .build(&event_loop)?;
    let mut context = WebContext::new(Some(download_directory.join("profile")));

    let page_events = event_loop.create_proxy();
    let download_events = event_loop.create_proxy();
    let download_path = destination.clone();
    let mut download_started = false;
    let webview = WebViewBuilder::new_with_web_context(&mut context)
        .with_custom_protocol("openimg-test".into(), |_, request| {
            let (status, content_type, body) = match request.uri().path() {
                "/" => (200, "text/html; charset=utf-8", PAGE.as_bytes()),
                "/candidate.png" => (200, "image/png", IMAGE),
                _ => (404, "text/plain", &b"Not found"[..]),
            };
            Response::builder()
                .status(status)
                .header("Content-Type", content_type)
                .header("Content-Security-Policy", "default-src 'self'; script-src 'unsafe-inline'; object-src 'none'; base-uri 'none'")
                .body(Cow::Borrowed(body))
                .expect("static HTTP response")
        })
        .with_url(PAGE_URL)
        .with_navigation_handler(|url| url == PAGE_URL)
        .with_new_window_req_handler(|_, _| NewWindowResponse::Deny)
        .with_on_page_load_handler(move |stage, url| {
            if matches!(stage, PageLoadEvent::Finished) && url == PAGE_URL {
                let _ = page_events.send_event(ProbeEvent::Ready);
            }
        })
        .with_download_started_handler(move |url, path| {
            if download_started || !url.starts_with(DOWNLOAD_ORIGIN) {
                return false;
            }
            download_started = true;
            path.clone_from(&download_path);
            true
        })
        .with_download_completed_handler(move |url, path, success| {
            if url.starts_with(DOWNLOAD_ORIGIN) {
                let _ = download_events.send_event(ProbeEvent::DownloadCompleted { path, success });
            }
        })
        .build(&window)?;

    let deadline = Instant::now() + Duration::from_secs(30);
    let mut script_started = false;
    let mut result = Err("WebView2 closed before completing the fixture".to_owned());
    event_loop.run_return(|event, _, flow| {
        *flow = ControlFlow::WaitUntil(deadline);
        if Instant::now() >= deadline {
            result = Err("Timed out waiting for the WebView2 fixture".into());
            *flow = ControlFlow::Exit;
            return;
        }
        match event {
            Event::UserEvent(ProbeEvent::Ready) if !script_started => {
                script_started = true;
                let start = || -> Result<(), Box<dyn Error>> {
                    use std::io::Write;

                    let mut checkpoint = tempfile::NamedTempFile::new_in(directory)?;
                    checkpoint.write_all(CHECKPOINT)?;
                    checkpoint.as_file().sync_all()?;
                    checkpoint.persist_noclobber(directory.join("download.checkpoint"))?;
                    webview.evaluate_script("attachAndDownloadCandidate()")?;
                    Ok(())
                };
                if let Err(error) = start() {
                    result = Err(error.to_string());
                    *flow = ControlFlow::Exit;
                }
            }
            Event::UserEvent(ProbeEvent::DownloadCompleted { path, success }) => {
                result = if success && path.as_ref() == Some(&destination) {
                    Ok(())
                } else {
                    Err("WebView2 did not complete the download at the expected destination".into())
                };
                *flow = ControlFlow::Exit;
            }
            Event::WindowEvent {
                event: WindowEvent::CloseRequested,
                ..
            } => {
                *flow = ControlFlow::Exit;
            }
            _ => {}
        }
    });

    result?;
    println!("WebView2 completed the native download. Verification will run after restart.");
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn recovery_requires_a_recognized_checkpoint_and_matching_candidate()
    -> Result<(), Box<dyn Error>> {
        let temporary = tempfile::tempdir()?;
        let directory = temporary.path();
        let downloads = directory.join("download");
        fs::create_dir(&downloads)?;
        let candidate = downloads.join("candidate.png");
        let checkpoint = directory.join("download.checkpoint");

        fs::write(&candidate, IMAGE)?;
        assert!(recover(directory).is_err());
        fs::write(&checkpoint, b"unrecognized version")?;
        assert!(recover(directory).is_err());
        fs::write(&checkpoint, CHECKPOINT)?;
        fs::write(&candidate, b"partial download")?;
        assert!(recover(directory).is_err());
        fs::remove_file(&candidate)?;
        assert!(recover(directory).is_err());
        fs::write(&candidate, IMAGE)?;
        recover(directory)?;
        recover(directory)?;
        Ok(())
    }
}
