use std::{borrow::Cow, error::Error, fs, io::Cursor, path::Path};

use image::{DynamicImage, ImageDecoder, ImageFormat, ImageReader};
use sha2::{Digest, Sha256};
use tao::{
    dpi::LogicalSize,
    event::{Event, WindowEvent},
    event_loop::{ControlFlow, EventLoop},
    platform::run_return::EventLoopExtRunReturn,
    window::WindowBuilder,
};
use wry::{NewWindowResponse, WebContext, WebViewBuilder, http::Response};

const PAGE: &str = "http://openimg-review.localhost/";
const HTML: &str = include_str!("review.html");

pub fn show(
    original: &Path,
    original_sha256: &str,
    candidate: &Path,
    candidate_sha256: &str,
    decision: &str,
) -> Result<(), Box<dyn Error>> {
    let original = preview(original, original_sha256)?;
    let candidate = preview(candidate, candidate_sha256)?;
    let decision = match decision {
        "Accepted" => "Aceptado por Barrier 3",
        "Rejected" => "Rechazado por Barrier 3",
        "NeedsReview" => "Barrier 3 requiere revisión",
        _ => return Err("Unexpected Barrier 3 decision".into()),
    };
    let html = HTML.replace("{{decision}}", decision).into_bytes();
    let temporary = tempfile::Builder::new()
        .prefix("openimg-review-")
        .tempdir()?;
    let mut event_loop = EventLoop::new();
    let window = WindowBuilder::new()
        .with_title("OpenIMG Rust · Comparar restauración")
        .with_inner_size(LogicalSize::new(1180.0, 760.0))
        .build(&event_loop)?;
    let mut context = WebContext::new(Some(temporary.path().join("profile")));
    let _webview = WebViewBuilder::new_with_web_context(&mut context)
        .with_custom_protocol("openimg-review".into(), move |_, request| {
            let (status, content_type, body) = match request.uri().path() {
                "/" => (200, "text/html; charset=utf-8", html.clone()),
                "/original.png" => (200, "image/png", original.clone()),
                "/candidate.png" => (200, "image/png", candidate.clone()),
                _ => (404, "text/plain", Vec::new()),
            };
            Response::builder()
                .status(status)
                .header("Content-Type", content_type)
                .header("Content-Security-Policy", "default-src 'none'; img-src 'self'; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'")
                .body(Cow::Owned(body))
                .expect("static review response")
        })
        .with_url(PAGE)
        .with_navigation_handler(|url| url == PAGE)
        .with_new_window_req_handler(|_, _| NewWindowResponse::Deny)
        .build(&window)?;
    event_loop.run_return(|event, _, flow| {
        *flow = match event {
            Event::WindowEvent {
                event: WindowEvent::CloseRequested,
                ..
            } => ControlFlow::Exit,
            _ => ControlFlow::Wait,
        };
    });
    Ok(())
}

fn preview(path: &Path, expected_sha256: &str) -> Result<Vec<u8>, Box<dyn Error>> {
    let image = thumbnail(path, expected_sha256)?;
    let mut output = Cursor::new(Vec::new());
    image.write_to(&mut output, ImageFormat::Png)?;
    Ok(output.into_inner())
}

pub(crate) fn thumbnail(path: &Path, expected_sha256: &str) -> Result<DynamicImage, Box<dyn Error>> {
    let bytes = fs::read(path)?;
    if !format!("{:x}", Sha256::digest(&bytes)).eq_ignore_ascii_case(expected_sha256) {
        return Err("Image has changed since it was registered or validated".into());
    }
    let mut decoder = ImageReader::new(Cursor::new(bytes))
        .with_guessed_format()?
        .into_decoder()?;
    let orientation = decoder.orientation()?;
    let mut image = DynamicImage::from_decoder(decoder)?;
    image.apply_orientation(orientation);
    Ok(image.thumbnail(1440, 1440))
}
