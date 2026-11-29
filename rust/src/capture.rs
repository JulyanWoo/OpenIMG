use std::{
    cell::{Cell, RefCell},
    error::Error,
    fs,
    io::Cursor,
    path::{Path, PathBuf},
    rc::{Rc, Weak},
};

use image::{ImageFormat, ImageReader};
use serde::{Deserialize, Serialize};
use serde_json::Value;
use sha2::{Digest, Sha256};
use wry::{WebView, WebViewBuilder, http::Uri};

pub(crate) const MAX_BYTES: u64 = 64 * 1024 * 1024;

pub type Record = Box<dyn Fn(&Path, &str) -> Result<(), Box<dyn Error>>>;

pub struct Capture {
    pub conversation: String,
    pub directory: tempfile::TempDir,
    pub record: Record,
    pub automatic_prompt: Option<String>,
    pub progress: Rc<Cell<Progress>>,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Progress {
    Waiting,
    Downloading,
    Saved,
    Failed,
}

#[derive(Debug, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub enum Action {
    Waiting,
    Ambiguous,
    ResponseChosen,
    ViewerOpened,
    DownloadClicked,
}

#[derive(Serialize)]
pub struct Selection<'a> {
    pub origin: &'a str,
    pub path: &'a str,
    pub prompt: &'a str,
}

pub fn select(view: &WebView, selection: Selection<'_>) -> Result<Action, Box<dyn Error>> {
    const SCRIPT: &str = include_str!("candidate.js");
    let arguments = serde_json::to_string(&selection)?;
    let reader = crate::draft::CONVERSATION_READER;
    let response =
        crate::draft::evaluate(view, &format!("({SCRIPT})({arguments}, ({reader}))"), true)?;
    let result = response
        .pointer("/result/value")
        .and_then(Value::as_str)
        .ok_or("Missing candidate selection result")?;
    Ok(serde_json::from_value(Value::String(result.into()))?)
}

#[derive(Default)]
struct Session {
    view: Weak<WebView>,
    pending: Option<String>,
    done: bool,
    configuration: Option<Capture>,
}

pub fn install<'a>(
    builder: WebViewBuilder<'a>,
    configuration: Capture,
) -> (WebViewBuilder<'a>, impl FnOnce(&Rc<WebView>)) {
    install_for_site(builder, configuration, allowed_download, |url, expected| {
        crate::gpt::conversation_url(url).as_deref() == Some(expected)
    })
}

fn install_for_site<'a>(
    builder: WebViewBuilder<'a>,
    configuration: Capture,
    accepts_download: fn(&str) -> bool,
    matches_conversation: fn(&str, &str) -> bool,
) -> (WebViewBuilder<'a>, impl FnOnce(&Rc<WebView>)) {
    let state = Rc::new(RefCell::new(Session {
        configuration: Some(configuration),
        ..Session::default()
    }));
    let start = Rc::clone(&state);
    let finish = Rc::clone(&state);
    let builder = builder.with_download_started_handler(move |url, path| {
        let mut session = start.borrow_mut();
        let Some(config) = &session.configuration else { return false };
        if session.done || session.pending.is_some() || !accepts_download(&url)
            || !session.view.upgrade().and_then(|view| view.url().ok())
                .is_some_and(|url| matches_conversation(&url, &config.conversation))
        {
            return false;
        }
        let destination = config.directory.path().join("incoming");
        if destination.exists() {
            return false;
        }
        *path = destination;
        session.pending = Some(url);
        if let Some(config) = &session.configuration {
            config.progress.set(Progress::Downloading);
        }
        true
    }).with_download_completed_handler(move |url, path, success| {
        let mut session = finish.borrow_mut();
        if session.pending.as_deref() != Some(&url) {
            return;
        }
        session.pending = None;
        let Some(config) = session.configuration.take() else { return };
        let incoming = config.directory.path().join("incoming");
        if !success || path.as_deref().map(dunce::simplified) != Some(dunce::simplified(&incoming)) {
            config.progress.set(Progress::Failed);
            eprintln!("La descarga de GPT no terminó en el destino del trabajo. Vuelve a abrir capture para reintentar.");
            return;
        }
        match finish_capture(&config, &incoming) {
            Ok(candidate) => {
                session.done = true;
                config.progress.set(Progress::Saved);
                let _saved_directory = config.directory.keep();
                println!("Candidato guardado para el trabajo: {}", candidate.display());
            }
            Err(error) => {
                config.progress.set(Progress::Failed);
                eprintln!("No se pudo guardar el candidato: {error}. Vuelve a abrir capture para reintentar.");
            }
        }
    });
    (builder, move |view| {
        state.borrow_mut().view = Rc::downgrade(view)
    })
}

fn allowed_download(url: &str) -> bool {
    if url.starts_with("blob:https://chatgpt.com/") {
        return true;
    }
    let Ok(uri) = url.parse::<Uri>() else {
        return false;
    };
    if uri.scheme_str() != Some("https") {
        return false;
    }
    let Some(authority) = uri.authority() else {
        return false;
    };
    let authority = authority.as_str();
    authority == "chatgpt.com"
        || authority == "oaiusercontent.com"
        || authority.ends_with(".oaiusercontent.com") && !authority.contains('@')
}

fn finish_capture(config: &Capture, incoming: &Path) -> Result<PathBuf, Box<dyn Error>> {
    let (sha256, extension) = verify_image(incoming)?;
    let candidate = config.directory.path().join(format!("candidate.{extension}"));
    fs::rename(incoming, &candidate)?;
    (config.record)(&candidate, &sha256)?;
    Ok(candidate)
}

pub(crate) fn verify_image(incoming: &Path) -> Result<(String, &'static str), Box<dyn Error>> {
    if fs::metadata(incoming)?.len() > MAX_BYTES {
        return Err("The downloaded image exceeds 64 MiB".into());
    }
    let bytes = fs::read(incoming)?;
    let sha256 = format!("{:x}", Sha256::digest(&bytes));
    let mut reader = ImageReader::new(Cursor::new(bytes)).with_guessed_format()?;
    let extension = match reader.format() {
        Some(ImageFormat::Png) => "png",
        Some(ImageFormat::Jpeg) => "jpg",
        Some(ImageFormat::WebP) => "webp",
        _ => return Err("Expected a PNG, JPEG or WebP candidate".into()),
    };
    let mut limits = image::Limits::default();
    limits.max_image_width = Some(16000);
    limits.max_image_height = Some(16000);
    reader.limits(limits);
    reader.decode()?;
    fs::OpenOptions::new()
        .write(true)
        .open(incoming)?
        .sync_all()?;
    Ok((sha256, extension))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn collects_the_matching_response_through_a_native_webview2_download()
    -> Result<(), Box<dyn Error>> {
        collect_fixture("preferences")
    }

    #[test]
    fn selects_response_one_even_if_response_two_appears_first()
    -> Result<(), Box<dyn Error>> {
        collect_fixture("numbered")
    }

    #[test]
    fn confirms_first_option_in_two_step_picker() -> Result<(), Box<dyn Error>> {
        collect_fixture("two-step")
    }

    #[test]
    fn downloads_first_option_when_confirmation_stays_disabled() -> Result<(), Box<dyn Error>> {
        collect_fixture("disabled")
    }

    fn collect_fixture(layout: &str) -> Result<(), Box<dyn Error>> {
        use std::{
            borrow::Cow,
            time::{Duration, Instant},
        };
        use tao::{
            event_loop::{ControlFlow, EventLoopBuilder},
            platform::{run_return::EventLoopExtRunReturn, windows::EventLoopBuilderExtWindows},
            window::WindowBuilder,
        };
        use wry::{WebContext, http::Response};

        let workspace = tempfile::tempdir()?;
        let mut png = Cursor::new(Vec::new());
        image::DynamicImage::new_rgb8(160, 160).write_to(&mut png, ImageFormat::Png)?;
        let image = png.into_inner();
        let served_image = image.clone();
        let mut other = Cursor::new(Vec::new());
        image::DynamicImage::new_rgb8(161, 161).write_to(&mut other, ImageFormat::Png)?;
        let different_image = other.into_inner();
        let html = include_str!("candidate_fixture.html");
        let html = if layout == "numbered" {
            html.replace("choose(1)\">Prefiero esta respuesta", "choose(1)\">Respuesta 1")
                .replace("choose(2)\">Prefiero esta respuesta", "choose(2)\">Respuesta 2")
                .replace("<script>", "<script>document.getElementById('first').before(document.getElementById('second'));")
        } else if matches!(layout, "two-step" | "disabled") {
            let picker = html.replace("class=\"choice\"", "class=\"choice\" hidden").replace("</main>", r#"</main>
<section id="picker" role="dialog">
  <h2>¿Qué opción prefieres?</h2>
  <button role="tab" aria-selected="false" onclick="activate(1)">Opción 1</button>
  <button role="tab" aria-selected="true" onclick="activate(2)">Opción 2</button>
  <button id="confirm" onclick="const selected = document.querySelector('#picker [aria-selected=true]'); document.getElementById('picker').remove(); choose(selected.textContent.endsWith('1') ? 1 : 2)">Prefiero esta opción</button>
  <button onclick="window.selectedAnswer = 0">Omitir</button>
</section>
<script>
 function activate(number) {
   const buttons = [...document.querySelectorAll('#picker [role=tab]')];
   const confirm = document.getElementById('confirm');
   confirm.disabled = true;
   setTimeout(() => {
     buttons.forEach((button, index) => button.setAttribute('aria-selected', String(index + 1 === number)));
     confirm.disabled = false;
   }, 350);
 }
</script>"#);
            if layout == "disabled" {
                picker.replace("confirm.disabled = false;", "document.getElementById('picker').querySelector('img').src = number === 1 ? '/candidate.png' : '/other.png';")
                    .replace("role=\"tab\" aria-selected", "role=\"radio\" aria-checked")
                    .replace("[role=tab]", "[role=radio]")
                    .replace("setAttribute('aria-selected'", "setAttribute('aria-checked'")
                    .replace("onclick=\"activate(1)\"", "aria-controls=\"option-one-preview\" onclick=\"activate(1)\"")
                    .replace("<button id=\"confirm\"", "<div id=\"option-one-preview\"><div data-web-image-tile><img width=\"160\" height=\"160\"><button aria-label=\"Guardar\" onclick=\"window.selectedImage=this.parentElement.querySelector('img').src; download()\">↓</button></div></div><button id=\"confirm\"")
            } else {
                picker
            }
        } else {
            html.to_owned()
        };
        let recorded = Rc::new(RefCell::new(None));
        let result = Rc::clone(&recorded);
        let configuration = Capture {
            conversation: crate::PAGE_URL.into(),
            directory: tempfile::tempdir_in(workspace.path())?,
            automatic_prompt: None,
            progress: Rc::new(Cell::new(Progress::Waiting)),
            record: Box::new(move |path, hash| {
                *result.borrow_mut() = Some((path.to_owned(), hash.to_owned()));
                Ok(())
            }),
        };
        let mut event_loop = EventLoopBuilder::new().with_any_thread(true).build();
        let window = WindowBuilder::new()
            .with_visible(false)
            .build(&event_loop)?;
        let mut context = WebContext::new(Some(workspace.path().join("profile")));
        let builder = WebViewBuilder::new_with_web_context(&mut context)
            .with_custom_protocol("openimg-test".into(), move |_, request| {
                let (content_type, body) = match request.uri().path() {
                    "/original.png" => ("image/png", Cow::Borrowed(crate::IMAGE)),
                    "/candidate.png" => ("image/png", Cow::Owned(served_image.clone())),
                    "/other.png" => ("image/png", Cow::Owned(different_image.clone())),
                    _ => (
                        "text/html; charset=utf-8",
                        Cow::Owned(html.as_bytes().to_vec()),
                    ),
                };
                Response::builder()
                    .header("Content-Type", content_type)
                    .body(body)
                    .expect("static fixture response")
            })
            .with_url(crate::PAGE_URL);
        let (builder, connect) = install_for_site(
            builder,
            configuration,
            |url| url.starts_with(crate::DOWNLOAD_ORIGIN),
            |url, expected| url == expected,
        );
        let webview = Rc::new(builder.build(&window)?);
        connect(&webview);
        let deadline = Instant::now() + Duration::from_secs(20);
        let mut next_poll = Instant::now();
        let mut selection_result = Ok(());
        let mut wrong_prompt_checked = false;
        let mut clicked = false;
        let mut viewer_opened = false;
        let mut response_chosen = false;
        event_loop.run_return(|_, _, flow| {
            let now = Instant::now();
            if now >= deadline || recorded.borrow().is_some() || selection_result.is_err() {
                *flow = ControlFlow::Exit;
                return;
            }
            if now >= next_poll
                && !clicked
                && matches!(webview.url().as_deref(), Ok(crate::PAGE_URL))
            {
                next_poll = now + Duration::from_millis(200);
                let prompt = if wrong_prompt_checked {
                    "Restore this fixture."
                } else {
                    "A different prompt."
                };
                match select(
                    &webview,
                    Selection {
                        origin: "http://openimg-test.localhost",
                        path: "/",
                        prompt,
                    },
                ) {
                    Ok(Action::Ambiguous) if !wrong_prompt_checked => wrong_prompt_checked = true,
                    Ok(Action::Waiting) => {}
                    Ok(Action::ViewerOpened) => viewer_opened = true,
                    Ok(Action::ResponseChosen) if wrong_prompt_checked && !response_chosen => {
                        response_chosen = true;
                        match crate::draft::evaluate(&webview, "window.selectedAnswer", true) {
                            Ok(result) if result.pointer("/result/value").and_then(Value::as_u64) == Some(1) => {}
                            Ok(_) => selection_result = Err("Selected the wrong response".into()),
                            Err(error) => selection_result = Err(error),
                        }
                    }
                    Ok(Action::DownloadClicked) if wrong_prompt_checked => clicked = true,
                    Ok(other) => {
                        selection_result =
                            Err(format!("Unexpected selection result: {other:?}").into())
                    }
                    Err(error) => selection_result = Err(error),
                }
            }
            if now >= next_poll {
                next_poll = now + Duration::from_millis(200);
            }
            *flow = ControlFlow::WaitUntil(next_poll);
        });
        selection_result?;
        let (path, hash) = recorded.take().ok_or_else(|| format!(
            "WebView2 did not record a candidate: wrong prompt rejected={wrong_prompt_checked}, viewer opened={viewer_opened}, download clicked={clicked}"
        ))?;
        assert!(wrong_prompt_checked && clicked);
        assert_eq!(response_chosen, layout != "disabled");
        assert_eq!(fs::read(&path)?, image);
        assert_eq!(crate::restoration::hash(&path)?, hash);
        Ok(())
    }

    #[test]
    fn restricts_remote_download_origins() {
        assert!(allowed_download("blob:https://chatgpt.com/candidate"));
        assert!(allowed_download(
            "https://files.oaiusercontent.com/candidate"
        ));
        assert!(!allowed_download("https://chatgpt.com.invalid/candidate"));
        assert!(!allowed_download(
            "https://bad@example.oaiusercontent.com/candidate"
        ));
        assert!(!allowed_download(
            "http://files.oaiusercontent.com/candidate"
        ));
    }

    #[test]
    fn records_only_verified_image_bytes() -> Result<(), Box<dyn Error>> {
        let recorded = Rc::new(RefCell::new(None));
        let result = Rc::clone(&recorded);
        let config = Capture {
            conversation: String::new(),
            directory: tempfile::tempdir()?,
            automatic_prompt: None,
            progress: Rc::new(Cell::new(Progress::Waiting)),
            record: Box::new(move |path, hash| {
                *result.borrow_mut() = Some((path.to_owned(), hash.to_owned()));
                Ok(())
            }),
        };
        let incoming = config.directory.path().join("incoming");
        fs::write(&incoming, b"invalid image")?;
        assert!(finish_capture(&config, &incoming).is_err());
        assert!(recorded.borrow().is_none());
        fs::write(&incoming, include_bytes!("candidate.png"))?;
        let candidate = finish_capture(&config, &incoming)?;
        let (recorded_path, recorded_hash) = recorded.take().ok_or("Missing result")?;
        assert_eq!(recorded_path, candidate);
        assert_eq!(recorded_hash, crate::restoration::hash(&candidate)?);
        assert!(!incoming.exists());
        Ok(())
    }
}
