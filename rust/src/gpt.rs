use std::{
    cell::{Cell, RefCell},
    error::Error,
    fs,
    io::{self, Write},
    path::Path,
    rc::Rc,
    time::{Duration, Instant},
};

use tao::{
    dpi::{LogicalSize, PhysicalPosition, PhysicalSize},
    event::{Event, WindowEvent},
    event_loop::{ControlFlow, EventLoopBuilder},
    platform::run_return::EventLoopExtRunReturn,
    platform::windows::{EventLoopBuilderExtWindows, WindowBuilderExtWindows, WindowExtWindows},
    window::WindowBuilder,
};
use windows::Win32::{
    Foundation::HWND,
    UI::WindowsAndMessaging::{KillTimer, MSG, SetTimer, WM_TIMER},
};
use wry::{WebContext, WebView, WebViewBuilder, http::Uri};

const GPT_HOME: &str = "https://chatgpt.com/";
const CURSOR_FILE: &str = "last-conversation.txt";
type LinkConversation = Box<dyn FnOnce(&str) -> Result<(), Box<dyn Error>>>;
pub type ReserveSubmission = Box<dyn FnOnce() -> Result<(), Box<dyn Error>>>;

#[derive(Clone, Copy, PartialEq, Eq)]
pub enum StopAfter {
    Close,
    Linking,
    Capture,
    Diagnose,
}

pub fn data_directory() -> Result<std::path::PathBuf, Box<dyn Error>> {
    let local_data = std::env::var_os("LOCALAPPDATA").ok_or("LOCALAPPDATA is unavailable")?;
    let directory = Path::new(&local_data).join("OpenIMG-Rust");
    fs::create_dir_all(&directory)?;
    Ok(directory)
}

pub fn open(start_fresh: bool, linked_conversation: Option<&str>) -> Result<(), Box<dyn Error>> {
    open_window(
        start_fresh,
        linked_conversation,
        None,
        None,
        None,
        None,
        StopAfter::Close,
        None,
    )
}

pub fn diagnose(conversation: Option<&str>) -> Result<(), Box<dyn Error>> {
    open_window(
        true,
        conversation,
        None,
        None,
        None,
        None,
        StopAfter::Diagnose,
        None,
    )
}

pub fn diagnose_draft(previous_prompt: Option<String>) -> Result<(), Box<dyn Error>> {
    open_window(
        true,
        None,
        None,
        None,
        None,
        None,
        StopAfter::Diagnose,
        previous_prompt,
    )
}

pub fn confirm_existing(
    url: &str,
    prompt: String,
    link: LinkConversation,
) -> Result<(), Box<dyn Error>> {
    open_window(
        false,
        Some(url),
        None,
        Some(link),
        None,
        None,
        StopAfter::Linking,
        Some(prompt),
    )
}

pub fn compose(
    draft: crate::draft::Draft,
    link: LinkConversation,
    reserve: Option<ReserveSubmission>,
    stop_after: StopAfter,
) -> Result<(), Box<dyn Error>> {
    open_window(
        true,
        None,
        Some(draft),
        Some(link),
        None,
        reserve,
        stop_after,
        None,
    )
}

pub fn capture(
    configuration: crate::capture::Capture,
    stop_after: StopAfter,
) -> Result<(), Box<dyn Error>> {
    let url = configuration.conversation.clone();
    open_window(
        false,
        Some(&url),
        None,
        None,
        Some(configuration),
        None,
        stop_after,
        None,
    )
}

fn open_window(
    start_fresh: bool,
    linked_conversation: Option<&str>,
    mut draft: Option<crate::draft::Draft>,
    mut link: Option<LinkConversation>,
    capture: Option<crate::capture::Capture>,
    mut reserve: Option<ReserveSubmission>,
    stop_after: StopAfter,
    expected_prompt: Option<String>,
) -> Result<(), Box<dyn Error>> {
    let directory = data_directory()?;
    let profile_lock = fs::OpenOptions::new()
        .read(true)
        .write(true)
        .create(true)
        .truncate(false)
        .open(directory.join("gpt-window.lock"))?;
    profile_lock
        .try_lock()
        .map_err(|error| format!("Close the other OpenIMG Rust GPT window first: {error}"))?;
    let mut last_conversation = read_conversation(&directory)?;
    let start_url = if let Some(url) = linked_conversation {
        conversation_url(url).ok_or("Invalid linked ChatGPT conversation")?
    } else if start_fresh {
        GPT_HOME.to_owned()
    } else {
        last_conversation.as_deref().unwrap_or(GPT_HOME).to_owned()
    };

    type Tick = Box<dyn FnMut() -> bool>;
    let tick_slot = Rc::new(RefCell::new(None::<Tick>));
    let timer_id = Rc::new(Cell::new(0));
    let hook_tick = Rc::clone(&tick_slot);
    let hook_timer_id = Rc::clone(&timer_id);
    let mut event_loop = EventLoopBuilder::<()>::with_user_event()
        .with_msg_hook(move |message| {
            // COM waits can pump window messages. Run them before Tao dispatches
            // the timer so that no Tao event handler is borrowed during the wait.
            let message = unsafe { &*message.cast::<MSG>() };
            if message.message == WM_TIMER
                && message.hwnd.0.is_null()
                && message.wParam.0 == hook_timer_id.get()
            {
                if let Some(tick) = hook_tick.borrow_mut().as_mut() {
                    if tick() {
                        let _ = unsafe { KillTimer(None, hook_timer_id.get()) };
                    }
                }
                true
            } else {
                false
            }
        })
        .build();
    let loop_exit = event_loop.create_proxy();
    let title = if capture.is_some() {
        "OpenIMG Rust · Descargar candidato del trabajo"
    } else {
        "OpenIMG Rust · Restaurar con ChatGPT"
    };
    let parent = crate::gpt_panel::Parent::from_environment()?;
    let mut window = WindowBuilder::new()
        .with_title(title)
        .with_focused(stop_after != StopAfter::Diagnose)
        .with_inner_size(LogicalSize::new(1120.0, 790.0));
    let mut panel_size = None;
    if let Some(parent) = &parent {
        let (width, height) = parent.size().ok_or("Se cerró el panel de ChatGPT.")?;
        panel_size = Some((width, height));
        window = window
            .with_parent_window(parent.window.0 as isize)
            .with_decorations(false)
            .with_resizable(false)
            .with_position(PhysicalPosition::new(0, 0))
            .with_inner_size(PhysicalSize::new(width, height));
    }
    let window = window.build(&event_loop)?;
    let browser_window = HWND(window.hwnd() as *mut std::ffi::c_void);
    if let Some((width, height)) = panel_size {
        crate::gpt_panel::position_window(browser_window, 0, 0, width as i32, height as i32)?;
    }
    let mut context = WebContext::new(Some(directory.join("WebView2Profile-GPT")));
    let mut builder = WebViewBuilder::new_with_web_context(&mut context).with_url(start_url);
    if parent.is_some() {
        let amethyst = fs::read(directory.join("desktop-settings.json"))
            .ok()
            .and_then(|bytes| serde_json::from_slice::<serde_json::Value>(&bytes).ok())
            .is_some_and(|settings| settings["theme"] == "amethyst");
        if amethyst {
            builder = builder
                .with_background_color((33, 26, 43, 255))
                .with_initialization_script_for_main_only(
                    r#"(() => {
                        if (location.origin !== "https://chatgpt.com") return;
                        const style = document.createElement("style");
                        style.textContent = `
                            html, body, #thread {
                                background-color: #211a2b !important;
                            }
                            html :is(body, .dark) {
                                --main-surface-primary: #211a2b !important;
                                --main-surface-secondary: #2b2139 !important;
                                --sidebar-surface-primary: #211a2b !important;
                            }
                        `;
                        const apply = () => (document.head || document.documentElement).append(style);
                        if (document.head) apply();
                        else document.addEventListener("DOMContentLoaded", apply, { once: true });
                    })();"#,
                    true,
                );
        } else {
            builder = builder.with_background_color((0, 0, 0, 255));
        }
    }
    let capture_progress = capture.as_ref().map(|config| Rc::clone(&config.progress));
    let mut automatic_capture = capture.as_ref().and_then(|config| {
        config.automatic_prompt.as_ref().map(|prompt| {
            (
                config.conversation.clone(),
                prompt.clone(),
                Rc::clone(&config.progress),
                Instant::now() + Duration::from_secs(480),
            )
        })
    });
    let (builder, connect_capture) = if let Some(config) = capture {
        let (builder, connect) = crate::capture::install(builder, config);
        (builder, Some(connect))
    } else {
        (builder, None)
    };
    let webview = Rc::new(builder.build(&window)?);
    if let Some(connect) = connect_capture {
        connect(&webview);
    }

    let result = Rc::new(RefCell::new(Ok(())));
    let tick_result = Rc::clone(&result);
    let mut submitted_prompt = expected_prompt;
    let mut send_ready = None;
    let mut capture_trace = None;
    let mut confirmation_deadline = submitted_prompt
        .as_ref()
        .map(|_| Instant::now() + Duration::from_secs(35));
    let draft_deadline = Instant::now() + Duration::from_secs(180);
    let diagnosis_deadline = Instant::now() + Duration::from_secs(12);
    let mut diagnosis = None;
    let capture_deadline = automatic_capture
        .as_ref()
        .map(|(_, _, _, deadline)| *deadline);
    tick_slot.replace(Some(Box::new(move || {
        let exit = || {
            let _ = loop_exit.send_event(());
            true
        };
        let stop = |message: &str| {
            *tick_result.borrow_mut() = Err(message.to_owned().into());
            exit()
        };
        if stop_after == StopAfter::Diagnose {
            if webview.url().as_deref().is_ok_and(|url| new_chat_url(url) || conversation_url(url).is_some()) {
                match crate::draft::diagnose(&webview, submitted_prompt.as_deref()) {
                    Ok(Some(value)) if value.get("ready").and_then(serde_json::Value::as_bool) == Some(true) => {
                        diagnosis = Some(value);
                    }
                    Ok(_) => {}
                    Err(error) => return stop(&format!("Falló la inspección de WebView2: {error}")),
                }
            }
            if Instant::now() >= diagnosis_deadline {
                if let Some(value) = diagnosis.take() {
                    println!("{value}");
                    return exit();
                }
                return stop("ChatGPT no cargó la página solicitada en el perfil de OpenIMG.");
            }
            return false;
        }
        if let Some(parent) = &parent {
            let Some((width, height)) = parent.size() else {
                return exit();
            };
            if panel_size != Some((width, height)) {
                if let Err(error) = crate::gpt_panel::position_window(
                    browser_window, 0, 0, width as i32, height as i32,
                ) {
                    return stop(&format!("No se pudo ajustar el panel de ChatGPT: {error}"));
                }
                panel_size = Some((width, height));
            }
        }
            if stop_after == StopAfter::Capture
                && capture_progress.as_ref().is_some_and(|progress| progress.get() == crate::capture::Progress::Saved)
            {
                return exit();
            }
            if stop_after == StopAfter::Capture
                && capture_progress.as_ref().is_some_and(|progress| progress.get() == crate::capture::Progress::Failed)
            {
                return stop("La descarga del candidato falló. Revisa el resultado en la conversación antes de continuar.");
            }
            if let Err(error) = remember_conversation(&webview, &directory, &mut last_conversation)
            {
                *tick_result.borrow_mut() = Err(error);
                return exit();
            }
            if stop_after == StopAfter::Linking && draft.is_some() && Instant::now() >= draft_deadline {
                return stop("ChatGPT no mostró un compositor con un control de adjuntos reconocible. Comprueba si pide iniciar sesión o muestra un aviso, y reanuda la cola.");
            }
            if stop_after == StopAfter::Linking && confirmation_deadline.is_some_and(|deadline| Instant::now() >= deadline) {
                return stop("No se pudo confirmar el envío. Abre ChatGPT y vincula la conversación si el mensaje ya aparece allí.");
            }
            if stop_after == StopAfter::Capture && capture_deadline.is_some_and(|deadline| Instant::now() >= deadline) {
                return stop("Se agotó la espera del candidato. Abre la conversación para comprobar la generación o descargar el resultado.");
            }
            if let Some(pending) = draft.as_ref() && webview.url().as_deref().is_ok_and(new_chat_url) {
                match crate::draft::prepare(&webview, pending, crate::draft::GPT_ORIGIN) {
                    Ok(crate::draft::Outcome::Waiting) => {}
                    Ok(crate::draft::Outcome::SignInRequired) => {
                        return stop("ChatGPT requiere iniciar sesión para adjuntar fotos. Pulsa Abrir ChatGPT, inicia sesión dentro del panel, ciérralo y pulsa Restaurar con GPT para reanudar la cola.");
                    }
                    Ok(crate::draft::Outcome::Prepared(attachment)) => {
                        if reserve.is_some() {
                            window.set_title("OpenIMG Rust · Esperando adjunto listo para enviar");
                            send_ready = Some((attachment, Instant::now() + Duration::from_secs(60)));
                        } else {
                            println!("Foto y prompt preparados. Revisa el borrador antes de enviarlo.");
                            window.set_title("OpenIMG Rust · Borrador listo para revisar");
                        }
                        submitted_prompt = Some(pending.prompt.clone());
                        draft = None;
                    }
                    Err(error) => {
                        if stop_after == StopAfter::Linking {
                            if std::env::var_os("OPENIMG_GPT_DIAGNOSTICS").is_some()
                                && let Some(name) = pending.original.file_name().and_then(|name| name.to_str())
                                && let Ok(metadata) = fs::metadata(&pending.original)
                            {
                                let attachment = crate::draft::PreparedAttachment { name: name.to_owned(), size: metadata.len(), sha256: pending.sha256.clone() };
                                if let Ok(details) = crate::draft::diagnose_submission(&webview, &pending.prompt, &attachment) {
                                    eprintln!("Estado del compositor: {details}");
                                }
                            }
                            return stop(&format!("No se pudo adjuntar la foto o colocar el prompt: {error}"));
                        }
                        eprintln!("No se pudo preparar el borrador: {error}. Revisa el compositor antes de reintentar.");
                        draft = None;
                    }
                }
            }
            if let (Some((attachment, deadline)), Some(prompt)) = (send_ready.as_ref(), submitted_prompt.as_deref()) {
                if Instant::now() >= *deadline || !webview.url().as_deref().is_ok_and(new_chat_url) {
                    if stop_after == StopAfter::Linking {
                        if std::env::var_os("OPENIMG_GPT_DIAGNOSTICS").is_some()
                            && webview.url().as_deref().is_ok_and(new_chat_url)
                        {
                            match crate::draft::diagnose_submission(&webview, prompt, attachment) {
                                Ok(details) => eprintln!("Estado del compositor: {details}"),
                                Err(error) => eprintln!("No se pudo inspeccionar el compositor: {error}"),
                            }
                        }
                        return stop("ChatGPT no habilitó el envío con la foto y el prompt verificados. Revisa el compositor y vuelve a intentarlo.");
                    }
                    send_ready = None;
                    reserve = None;
                    println!("Envío automático detenido antes de confirmar una solicitud nueva. Revisa la ventana.");
                } else {
                    match crate::draft::send_check(&webview, crate::draft::GPT_ORIGIN, prompt, attachment, false) {
                        Ok(false) => {}
                        Ok(true) => {
                            let reserve = reserve.take().expect("automatic submission requires a reservation");
                            let attempt = reserve().and_then(|()| crate::draft::send_check(&webview, crate::draft::GPT_ORIGIN, prompt, attachment, true));
                            match attempt {
                                Ok(true) => {
                                    confirmation_deadline = Some(Instant::now() + Duration::from_secs(90));
                                    window.set_title("OpenIMG Rust · Esperando confirmación del envío");
                                }
                                Ok(false) | Err(_) if stop_after == StopAfter::Linking => return stop("El envío quedó sin confirmar. Abre ChatGPT y comprueba si el mensaje se envió antes de vincularlo."),
                                Ok(false) => eprintln!("El compositor cambió. Revisa el chat antes de vincularlo; el trabajo conserva la reserva de envío."),
                                Err(error) => eprintln!("No se confirmó el envío: {error}. Revisa el chat antes de continuar."),
                            }
                            send_ready = None;
                        }
                        Err(error) => {
                            if stop_after == StopAfter::Linking {
                                return stop(&format!("No se pudo verificar el compositor de ChatGPT: {error}"));
                            }
                            eprintln!("No se pudo verificar el compositor: {error}");
                            send_ready = None;
                            reserve = None;
                        }
                    }
                }
            }
            if let (Some(prompt), Some(url)) = (submitted_prompt.as_deref(), last_conversation.as_deref())
                && link.is_some()
                && webview.url().ok().and_then(|current| conversation_url(&current)).as_deref() == Some(url)
            {
                match crate::draft::matches_submitted_prompt(&webview, url, prompt) {
                    Ok(false) => {}
                    Ok(true) => {
                        let callback = link.take().expect("conversation link callback checked");
                        match callback(url) {
                            Ok(()) => {
                                window.set_title("OpenIMG Rust · Conversación vinculada");
                                println!("La conversación quedó vinculada al trabajo.");
                                if stop_after == StopAfter::Linking {
                                    return exit();
                                }
                            }
                            Err(error) if stop_after == StopAfter::Linking => return stop(&format!("No se pudo vincular la conversación: {error}")),
                            Err(error) => eprintln!("No se pudo vincular la conversación: {error}"),
                        }
                    }
                    Err(error) => {
                        if stop_after == StopAfter::Linking {
                            return stop(&format!("No se pudo verificar el mensaje enviado: {error}"));
                        }
                        eprintln!("No se pudo verificar el prompt enviado. Vincula el chat manualmente: {error}");
                        link = None;
                    }
                }
            }
            if let Some((url, prompt, progress, deadline)) = automatic_capture.as_ref() {
                use crate::capture::{Action, Progress, Selection};

                if progress.get() != Progress::Waiting {
                    automatic_capture = None;
                } else if Instant::now() >= *deadline {
                    println!("Se agotó la espera automática. La descarga manual sigue disponible.");
                    automatic_capture = None;
                } else if webview.url().ok().and_then(|current| conversation_url(&current)).as_ref() == Some(url)
                    && let Some(path) = url.strip_prefix(crate::draft::GPT_ORIGIN)
                {
                    match crate::capture::select(&webview, Selection { origin: crate::draft::GPT_ORIGIN, path, prompt }) {
                        Ok(Action::Waiting | Action::ViewerOpened) => {
                            if std::env::var_os("OPENIMG_GPT_DIAGNOSTICS").is_some()
                                && let Ok(trace) = crate::draft::evaluate(&webview, "window.__openimgSelectionTrace", true)
                                && let Some(trace) = trace.pointer("/result/value").and_then(serde_json::Value::as_str)
                                && capture_trace.as_deref() != Some(trace)
                            {
                                eprintln!("Captura: {trace}");
                                capture_trace = Some(trace.to_owned());
                            }
                        }
                        Ok(Action::ResponseChosen) => println!("Se eligió la primera respuesta. Esperando su imagen."),
                        Ok(Action::DownloadClicked) => {
                            println!("Se solicitó la descarga del candidato. Esperando a WebView2.");
                            automatic_capture = None;
                        }
                        Ok(Action::Ambiguous) => {
                            if stop_after == StopAfter::Capture {
                                return stop("Hay más de una imagen posible para este prompt. Abre la conversación y descarga el resultado correcto.");
                            }
                            println!("No se pudo identificar una única imagen para este prompt. Elige y descarga el resultado manualmente.");
                            automatic_capture = None;
                        }
                        Err(error) => {
                            if stop_after == StopAfter::Capture {
                                return stop(&format!("No se pudo localizar la imagen de GPT: {error}"));
                            }
                            eprintln!("Selección automática detenida: {error}. Puedes descargar la imagen manualmente.");
                            automatic_capture = None;
                        }
                    }
                }
            }
        false
    })));
    let timer = unsafe { SetTimer(None, 0, 750, None) };
    if timer == 0 {
        return Err("No se pudo iniciar el seguimiento de ChatGPT.".into());
    }
    timer_id.set(timer);
    event_loop.run_return(|event, _, flow| {
        *flow = match event {
            Event::UserEvent(())
            | Event::WindowEvent {
                event: WindowEvent::CloseRequested,
                ..
            } => ControlFlow::Exit,
            _ => ControlFlow::Wait,
        };
    });
    let _ = unsafe { KillTimer(None, timer) };
    tick_slot.replace(None);
    result.replace(Ok(()))
}

fn remember_conversation(
    webview: &WebView,
    directory: &Path,
    last_conversation: &mut Option<String>,
) -> Result<(), Box<dyn Error>> {
    if let Some(url) = conversation_url(&webview.url()?)
        && last_conversation.as_deref() != Some(&url)
    {
        save_conversation(directory, &url)?;
        *last_conversation = Some(url);
    }
    Ok(())
}

fn read_conversation(directory: &Path) -> io::Result<Option<String>> {
    match fs::read_to_string(directory.join(CURSOR_FILE)) {
        Ok(contents) => Ok(conversation_url(contents.trim())),
        Err(error) if error.kind() == io::ErrorKind::NotFound => Ok(None),
        Err(error) => Err(error),
    }
}

fn save_conversation(directory: &Path, url: &str) -> io::Result<()> {
    let mut file = tempfile::NamedTempFile::new_in(directory)?;
    writeln!(file, "{url}")?;
    file.as_file().sync_all()?;
    file.persist(directory.join(CURSOR_FILE))?;
    Ok(())
}

fn new_chat_url(raw: &str) -> bool {
    raw.parse::<Uri>().is_ok_and(|uri| {
        uri.scheme_str() == Some("https")
            && uri
                .authority()
                .is_some_and(|host| host.as_str() == "chatgpt.com")
            && uri.path() == "/"
    })
}

pub(crate) fn conversation_url(raw: &str) -> Option<String> {
    let uri = raw.parse::<Uri>().ok()?;
    if uri.scheme_str() != Some("https") || uri.authority()?.as_str() != "chatgpt.com" {
        return None;
    }
    let id = uri.path().strip_prefix("/c/")?;
    if id.len() != 36
        || !id.bytes().enumerate().all(|(index, byte)| {
            if matches!(index, 8 | 13 | 18 | 23) {
                byte == b'-'
            } else {
                byte.is_ascii_hexdigit()
            }
        })
    {
        return None;
    }
    Some(format!("{GPT_HOME}c/{id}"))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn accepts_new_chat_queries_without_allowing_other_routes() {
        assert!(new_chat_url("https://chatgpt.com/?model=auto"));
        assert!(!new_chat_url("https://chatgpt.com/auth/login"));
        assert!(!new_chat_url("https://chatgpt.com.evil.invalid/"));
    }

    #[test]
    fn resumes_only_a_saved_chatgpt_conversation() -> io::Result<()> {
        let temporary = tempfile::tempdir()?;
        let directory = temporary.path();
        let first = "https://chatgpt.com/c/01234567-89ab-cdef-0123-456789abcdef";
        let second = "https://chatgpt.com/c/abcdef01-2345-6789-abcd-ef0123456789";
        assert_eq!(read_conversation(directory)?, None);
        save_conversation(directory, first)?;
        assert_eq!(read_conversation(directory)?.as_deref(), Some(first));
        save_conversation(directory, second)?;
        assert_eq!(read_conversation(directory)?.as_deref(), Some(second));
        assert_eq!(
            conversation_url(&format!("{first}?example=1")).as_deref(),
            Some(first)
        );
        for url in [
            GPT_HOME,
            "https://chatgpt.com/auth/login",
            "https://chatgpt.com.evil.invalid/c/01234567-89ab-cdef-0123-456789abcdef",
        ] {
            assert_eq!(conversation_url(url), None);
        }
        fs::write(directory.join(CURSOR_FILE), "https://example.invalid/")?;
        assert_eq!(read_conversation(directory)?, None);
        Ok(())
    }
}
