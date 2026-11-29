use std::{
    cell::RefCell,
    error::Error,
    fs, io,
    os::windows::fs::OpenOptionsExt,
    rc::Rc,
    time::{Duration, Instant},
};

use serde_json::{Value, json};
use sha2::{Digest, Sha256};
use tao::{
    event::{Event, WindowEvent},
    event_loop::{ControlFlow, EventLoop},
    platform::run_return::EventLoopExtRunReturn,
    window::WindowBuilder,
};
use webview2_com::{CallDevToolsProtocolMethodCompletedHandler, CoTaskMemPWSTR};
use wry::{WebContext, WebView, WebViewBuilder, WebViewExtWindows, http::Response};

const ADAPTER: &str = include_str!("draft.js");
pub(crate) const CONVERSATION_READER: &str = include_str!("conversation.js");
pub const GPT_ORIGIN: &str = "https://chatgpt.com";
const FIXTURE_ORIGIN: &str = "http://openimg-draft.localhost";
const FIXTURE_URL: &str = "http://openimg-draft.localhost/";

pub struct Draft {
    pub original: std::path::PathBuf,
    pub sha256: String,
    pub prompt: String,
    pub previous_prompt: Option<String>,
}

pub enum Outcome {
    Waiting,
    SignInRequired,
    Prepared(PreparedAttachment),
}

pub struct PreparedAttachment {
    pub name: String,
    pub size: u64,
    pub sha256: String,
}

pub(crate) fn diagnose(
    webview: &WebView,
    previous_prompt: Option<&str>,
) -> Result<Option<Value>, Box<dyn Error>> {
    let expression = format!(
        "({ADAPTER})({}).diagnostic({})",
        serde_json::to_string(GPT_ORIGIN)?,
        serde_json::to_string(&previous_prompt)?
    );
    let response = evaluate(webview, &expression, true)?;
    Ok(response
        .pointer("/result/value")
        .filter(|value| value.is_object())
        .cloned())
}

pub(crate) fn diagnose_submission(
    webview: &WebView,
    prompt: &str,
    attachment: &PreparedAttachment,
) -> Result<Value, Box<dyn Error>> {
    let adapter = format!("({ADAPTER})({})", serde_json::to_string(GPT_ORIGIN)?);
    let prompt = serde_json::to_string(prompt)?;
    let name = serde_json::to_string(&attachment.name)?;
    let sha256 = serde_json::to_string(&attachment.sha256)?;
    let response = evaluate_with_flags(
        webview,
        &format!(
            "({adapter}).submissionDiagnostic({prompt}, {name}, {}, {sha256})",
            attachment.size
        ),
        true,
        true,
    )?;
    Ok(response
        .pointer("/result/value")
        .cloned()
        .unwrap_or(Value::Null))
}

pub fn send_check(
    webview: &WebView,
    origin: &str,
    prompt: &str,
    attachment: &PreparedAttachment,
    click: bool,
) -> Result<bool, Box<dyn Error>> {
    let adapter = format!("({ADAPTER})({})", serde_json::to_string(origin)?);
    let action = if click { "sendOnce" } else { "readyToSend" };
    let prompt = serde_json::to_string(prompt)?;
    let name = serde_json::to_string(&attachment.name)?;
    let size = attachment.size;
    let sha256 = serde_json::to_string(&attachment.sha256)?;
    let result = evaluate_with_flags(
        webview,
        &format!("({adapter}).{action}({prompt}, {name}, {size}, {sha256})"),
        true,
        true,
    )?;
    Ok(result.pointer("/result/value").and_then(Value::as_bool) == Some(true))
}

pub fn matches_submitted_prompt(
    webview: &WebView,
    url: &str,
    prompt: &str,
) -> Result<bool, Box<dyn Error>> {
    let route = url
        .strip_prefix(GPT_ORIGIN)
        .ok_or("Unexpected conversation URL")?;
    let arguments = json!({"origin": GPT_ORIGIN, "path": route, "prompt": prompt});
    let result = evaluate(
        webview,
        &format!("Boolean(({CONVERSATION_READER})({arguments}).user)"),
        true,
    )?;
    Ok(result.pointer("/result/value").and_then(Value::as_bool) == Some(true))
}

pub fn prepare(webview: &WebView, draft: &Draft, origin: &str) -> Result<Outcome, Box<dyn Error>> {
    let adapter = format!("({ADAPTER})({})", serde_json::to_string(origin)?);
    let prompt = serde_json::to_string(&draft.prompt)?;
    let previous = serde_json::to_string(&draft.previous_prompt)?;
    let state = evaluate(
        webview,
        &format!("({adapter}).inspect({prompt}, {previous})"),
        true,
    )?;
    match state.pointer("/result/value").and_then(Value::as_str) {
        Some("waiting" | "cleared") => return Ok(Outcome::Waiting),
        Some("sign-in") => return Ok(Outcome::SignInRequired),
        Some("ready") => {}
        Some("occupied") => return Err("El editor contiene un borrador o adjunto que OpenIMG no pudo identificar. Revísalo en Abrir ChatGPT antes de reanudar la cola.".into()),
        _ => return Err("The composer adapter returned an invalid state".into()),
    }

    let file = draft.original.canonicalize()?;
    // Restrict sharing to readers until WebView2 has accepted the attachment.
    let mut original = fs::OpenOptions::new()
        .read(true)
        .share_mode(1)
        .open(&file)?;
    let mut digest = Sha256::new();
    io::copy(&mut original, &mut digest)?;
    if format!("{:x}", digest.finalize()) != draft.sha256 {
        return Err("The original changed since the prompt was prepared".into());
    }
    let source = dunce::simplified(&file)
        .to_str()
        .ok_or("Original path must be valid Unicode")?;
    let input = evaluate(
        webview,
        &format!("({adapter}).armAttachment({prompt})"),
        false,
    )?;
    let object = input
        .pointer("/result/objectId")
        .and_then(Value::as_str)
        .ok_or("Could not identify one attachment input")?;
    let attached = cdp(
        webview,
        "DOM.setFileInputFiles",
        json!({"files": [source], "objectId": object}),
    );
    let released = cdp(
        webview,
        "Runtime.releaseObject",
        json!({"objectId": object}),
    );
    attached?;
    released?;

    let filename = file
        .file_name()
        .and_then(|name| name.to_str())
        .ok_or("Original must have a filename")?;
    let encoded_filename = serde_json::to_string(filename)?;
    let size = original.metadata()?.len();
    let result = evaluate(
        webview,
        &format!("({adapter}).insertPrompt({prompt}, {encoded_filename}, {size})"),
        true,
    )?;
    match result.pointer("/result/value").and_then(Value::as_str) {
        Some("sign-in") => Ok(Outcome::SignInRequired),
        Some("prepared") => Ok(Outcome::Prepared(PreparedAttachment {
            name: filename.to_owned(),
            size,
            sha256: draft.sha256.clone(),
        })),
        Some(reason) => Err(format!("Composer preparation stopped: {reason}").into()),
        None => Err("Composer preparation did not return a result".into()),
    }
}

pub(crate) fn evaluate(
    webview: &WebView,
    expression: &str,
    by_value: bool,
) -> Result<Value, Box<dyn Error>> {
    evaluate_with_flags(webview, expression, by_value, false)
}

fn evaluate_with_flags(
    webview: &WebView,
    expression: &str,
    by_value: bool,
    await_promise: bool,
) -> Result<Value, Box<dyn Error>> {
    let response = cdp(
        webview,
        "Runtime.evaluate",
        json!({
            "expression": expression, "returnByValue": by_value, "awaitPromise": await_promise,
        }),
    )?;
    if response.get("exceptionDetails").is_some() {
        return Err("The composer adapter failed in WebView2".into());
    }
    Ok(response)
}

fn cdp(webview: &WebView, method: &str, params: Value) -> Result<Value, Box<dyn Error>> {
    // Wry owns the controller. All calls run on the window's STA thread.
    let core = unsafe { webview.controller().CoreWebView2()? };
    let method = CoTaskMemPWSTR::from(method);
    let params_text = params.to_string();
    let params = CoTaskMemPWSTR::from(params_text.as_str());
    let response = Rc::new(RefCell::new(None));
    let completed = Rc::clone(&response);
    CallDevToolsProtocolMethodCompletedHandler::wait_for_async_operation(
        Box::new(move |handler| unsafe {
            core.CallDevToolsProtocolMethod(
                *method.as_ref().as_pcwstr(),
                *params.as_ref().as_pcwstr(),
                &handler,
            )
            .map_err(Into::into)
        }),
        Box::new(move |result, data| {
            result?;
            completed.replace(Some(data));
            Ok(())
        }),
    )?;
    let response = response
        .take()
        .ok_or("Missing WebView2 DevTools response")?;
    Ok(serde_json::from_str(&response)?)
}

pub fn fixture(image: &[u8]) -> Result<(), Box<dyn Error>> {
    let temp = tempfile::tempdir()?;
    let original = temp.path().join("source.png");
    fs::write(&original, image)?;
    let draft = Draft {
        sha256: crate::restoration::hash(&original)?,
        original,
        prompt: "Preserve the original.\nKeep the handles and colors.".into(),
        previous_prompt: Some("Previous confirmed fixture prompt.".into()),
    };
    let mut event_loop = EventLoop::new();
    let window = WindowBuilder::new()
        .with_visible(false)
        .build(&event_loop)?;
    let mut context = WebContext::new(Some(temp.path().join("profile")));
    let webview = WebViewBuilder::new_with_web_context(&mut context)
        .with_custom_protocol("openimg-draft".into(), |_, _| {
            Response::builder().header("Content-Type", "text/html; charset=utf-8")
                .body(std::borrow::Cow::Borrowed(&br#"<!doctype html>
<form id="desktop-fixture">
  <div id="prompt-textarea" contenteditable="true"></div>
  <button type="button" data-testid="composer-plus-btn" aria-haspopup="menu" onclick="
    this.setAttribute('aria-expanded', 'true');
    const input = document.createElement('input');
    input.type = 'file';
    input.accept = 'image/png';
    this.form.append(input);
  ">Attach</button>
  <button type="button" data-testid="send-button" onclick="window.fixtureSends = (window.fixtureSends || 0) + 1">Send</button>
</form>
<form id="compact-fixture" hidden>
  <textarea id="mobile-composer-prompt" data-mobile-composer-prompt></textarea>
  <input type="file" id="octane-mobile-composer-photos-input" accept="image/*" hidden onchange="window.fixtureInput=this.id">
  <input type="file" id="octane-mobile-composer-files-input" hidden>
  <input type="file" id="octane-mobile-composer-camera-input" accept="image/*" capture="environment" hidden>
  <button type="button" data-no-auth-bidi-composer-entrypoint hidden>Sign in</button>
  <button type="submit" data-composer-submit onclick="event.preventDefault(); window.fixtureSends = (window.fixtureSends || 0) + 1">Send</button>
</form>
<form id="markdown-fixture" hidden>
  <div contenteditable="true" role="textbox" data-composer-markdown>Previous confirmed fixture prompt.</div>
  <input type="file" id="fixture-camera" accept="image/*" capture="environment" hidden>
  <input type="file" id="fixture-media" accept="image/*,video/*" hidden>
  <input type="file" id="fixture-photo" accept="image/*" hidden onchange="
    window.fixtureInput=this.id;
    const preview=document.createElement('img');
    window.fixturePreviewReady=new Promise((resolve,reject)=>{
      const reader=new FileReader();
      reader.onload=()=>{preview.src=reader.result; resolve();};
      reader.onerror=reject;
      reader.readAsDataURL(this.files[0]);
    });
    preview.width=40;
    preview.height=40;
    this.form.append(preview);
    this.value='';
  ">
  <input type="file" id="fixture-files" hidden>
  <button type="submit" data-composer-submit onclick="event.preventDefault(); window.fixtureSends = (window.fixtureSends || 0) + 1">Send</button>
</form>"#[..]))
                .expect("static local response")
        })
        .with_url(FIXTURE_URL)
        .with_navigation_handler(|url| url == FIXTURE_URL)
        .build(&window)?;
    let deadline = Instant::now() + Duration::from_secs(20);
    let mut next_poll = Instant::now();
    let mut result = Err("Timed out waiting for the local composer".into());
    let mut variant = 0;
    let mut checked_sign_in = false;
    event_loop.run_return(|event, _, flow| {
        *flow = ControlFlow::WaitUntil(next_poll);
        if Instant::now() >= deadline
            || matches!(
                event,
                Event::WindowEvent {
                    event: WindowEvent::CloseRequested,
                    ..
                }
            )
        {
            *flow = ControlFlow::Exit;
        } else if Instant::now() >= next_poll {
            next_poll = Instant::now() + Duration::from_millis(250);
            *flow = ControlFlow::WaitUntil(next_poll);
            match prepare(&webview, &draft, FIXTURE_ORIGIN) {
                Ok(Outcome::Waiting) => {}
                Ok(Outcome::SignInRequired) if variant == 1 && !checked_sign_in => {
                    result = evaluate(
                        &webview,
                        "document.querySelector('[data-no-auth-bidi-composer-entrypoint]').remove()",
                        true,
                    ).map(|_| ());
                    if result.is_err() {
                        *flow = ControlFlow::Exit;
                    }
                    checked_sign_in = true;
                    if result.is_ok() {
                        result = Err("Timed out waiting for the compact composer".into());
                    }
                }
                Ok(Outcome::SignInRequired) => {
                    result = Err("The local fixture unexpectedly requires sign-in".into());
                    *flow = ControlFlow::Exit;
                }
                Ok(Outcome::Prepared(attachment)) => {
                    result = (|| -> Result<(), Box<dyn Error>> {
                        if variant == 2 {
                            evaluate_with_flags(&webview, "window.fixturePreviewReady", true, true)?;
                        }
                        if send_check(
                            &webview,
                            FIXTURE_ORIGIN,
                            "Unexpected prompt",
                            &attachment,
                            true,
                        )? || !send_check(
                            &webview,
                            FIXTURE_ORIGIN,
                            &draft.prompt,
                            &attachment,
                            false,
                        )? || !send_check(
                            &webview,
                            FIXTURE_ORIGIN,
                            &draft.prompt,
                            &attachment,
                            true,
                        )? || send_check(
                            &webview,
                            FIXTURE_ORIGIN,
                            &draft.prompt,
                            &attachment,
                            true,
                        )? {
                            return Err("Unexpected composer submission result".into());
                        }
                        let calls = evaluate(&webview, "window.fixtureSends", true)?;
                        if calls.pointer("/result/value").and_then(Value::as_u64) != Some(1) {
                            return Err("Expected exactly one fixture send click".into());
                        }
                        if variant > 0 {
                            let selected = evaluate(&webview, "window.fixtureInput", true)?;
                            let expected = if variant == 1 { "octane-mobile-composer-photos-input" } else { "fixture-photo" };
                            if !checked_sign_in || selected.pointer("/result/value").and_then(Value::as_str)
                                != Some(expected)
                            {
                                return Err("Expected the dedicated photos input".into());
                            }
                        }
                        if variant == 2 {
                            let arguments = json!({"origin": FIXTURE_ORIGIN, "path": "/", "prompt": draft.prompt});
                            let conversation = format!(
                                "(() => {{ const bubble = document.createElement('div'); bubble.setAttribute('data-user-message-bubble', ''); bubble.setAttribute('data-user-message-has-prompt', ''); const text = document.createElement('div'); text.setAttribute('data-search-result-target', ''); text.textContent = 'Preserve'; const more = document.createElement('button'); more.textContent = 'Mostrar más'; const args = {arguments}; more.onclick = () => {{ text.textContent = args.prompt; more.remove(); }}; bubble.append(text, more); document.body.append(bubble); const read = ({CONVERSATION_READER}); return !read(args).user && Boolean(read(args).user) && !read({{ ...args, prompt: 'Wrong prompt' }}).user; }})()"
                            );
                            let checked = evaluate(&webview, &conversation, true)?;
                            if checked.pointer("/result/value").and_then(Value::as_bool) != Some(true) {
                                return Err("The compact conversation did not verify the expanded exact prompt".into());
                            }
                        }
                        Ok(())
                    })();
                    if result.is_ok() && variant < 2 {
                        let (previous, next) = if variant == 0 {
                            ("desktop-fixture", "compact-fixture")
                        } else {
                            ("compact-fixture", "markdown-fixture")
                        };
                        result = evaluate(
                            &webview,
                            &format!("document.getElementById('{previous}').remove(); document.getElementById('{next}').hidden=false; delete window.fixtureSends; delete window.fixtureInput; delete window.__openimgRustSendDispatched;"),
                            true,
                        ).map(|_| ());
                        variant += 1;
                        if result.is_ok() {
                            result = Err("Timed out waiting for the compact composer".into());
                            return;
                        }
                    }
                    *flow = ControlFlow::Exit;
                }
                Err(error) => {
                    result = Err(error);
                    *flow = ControlFlow::Exit;
                }
            }
        }
    });
    result?;
    println!(
        "WebView2 validated three composers, the sign-in gate, the native attachment and one local send per draft."
    );
    Ok(())
}
