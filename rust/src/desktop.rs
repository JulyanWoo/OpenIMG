use std::{
    error::Error,
    ffi::OsString,
    fs,
    io::Write,
    path::{Path, PathBuf},
    process::Command,
    sync::mpsc::{self, Receiver, TryRecvError},
    thread,
    time::Duration,
};

use eframe::egui::{self, RichText};
use serde::{Deserialize, Serialize};

mod batch;
mod comparison;
mod navigation;
mod theme;
use navigation::Page;
use theme::Theme;

use crate::{
    history, library,
    queue::{self, Job},
};

const PHOTO_EXTENSIONS: &[&str] = &["png", "jpg", "jpeg", "webp", "bmp", "tif", "tiff"];

#[derive(Default, Deserialize, Serialize)]
#[serde(default)]
struct Settings {
    models: String,
    runtime: String,
    output_directory: PathBuf,
    automatic_copy: bool,
    theme: Theme,
}

impl Settings {
    fn from_checkout() -> Self {
        let checkout = std::env::current_dir().unwrap_or_default();
        let executable = std::env::current_exe().ok();
        let packaged = executable.as_deref().and_then(Path::parent);
        let packaged_runtime = packaged
            .map(|root| root.join("onnxruntime.dll"))
            .filter(|path| path.is_file());
        let runtime = std::env::var_os("ORT_DYLIB_PATH")
            .map(PathBuf::from)
            .filter(|path| path.is_file())
            .or(packaged_runtime);
        Self {
            models: existing_path(
                packaged
                    .map(|root| root.join("models/detection"))
                    .filter(|path| path.is_dir())
                    .unwrap_or_else(|| checkout.join("models/detection")),
            ),
            runtime: runtime.map(existing_path).unwrap_or_default(),
            ..Self::default()
        }
    }

    fn recover_missing_assets(&mut self, defaults: Self) {
        if !Path::new(&self.models).is_dir() {
            self.models = defaults.models;
        }
        if !Path::new(&self.runtime).is_file() {
            self.runtime = defaults.runtime;
        }
    }

    fn ready(&self) -> bool {
        Path::new(&self.models).is_dir() && Path::new(&self.runtime).is_file()
    }
}

fn existing_path(path: PathBuf) -> String {
    if path.exists() {
        path.to_string_lossy().into_owned()
    } else {
        String::new()
    }
}

#[derive(Default)]
struct HistoryView {
    projects: Vec<library::Project>,
    project: Option<String>,
    photos: Vec<library::Photo>,
    photo: Option<String>,
    attempts: Vec<history::AttemptSummary>,
    offset: u32,
}

struct Desktop {
    page: Page,
    rail_expanded: bool,
    queue_visible: bool,
    icons: bool,
    jobs: Vec<Job>,
    selected: Option<i64>,
    conversation_url: String,
    history: HistoryView,
    settings: Settings,
    settings_path: PathBuf,
    executable: PathBuf,
    comparison: comparison::Comparison,
    panel: Option<crate::gpt_panel::Host>,
    panel_job: Option<i64>,
    panel_refresh: Option<std::time::Instant>,
    panel_visible: bool,
    batch: Option<batch::Batch>,
    batch_progress: Option<batch::Progress>,
    pending: Option<Receiver<Result<String, String>>>,
    message: Option<(bool, String)>,
    search: String,
    filter: &'static str,
    pause_status: Option<&'static str>,
    diagnostic: Option<(i64, Vec<String>)>,
    confirm_release: Option<i64>,
}

pub fn open() -> Result<(), Box<dyn Error>> {
    let settings_path = crate::gpt::data_directory()?.join("desktop-settings.json");
    let (settings, message) = match fs::read(&settings_path) {
        Ok(bytes) => match serde_json::from_slice(&bytes) {
            Ok(mut settings) => {
                Settings::recover_missing_assets(&mut settings, Settings::from_checkout());
                (settings, None)
            }
            Err(error) => (
                Settings::from_checkout(),
                Some((false, format!("No se pudieron leer los ajustes: {error}"))),
            ),
        },
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => {
            (Settings::from_checkout(), None)
        }
        Err(error) => return Err(error.into()),
    };
    let mut app = Desktop {
        page: Page::Restore,
        rail_expanded: false,
        queue_visible: true,
        icons: false,
        jobs: Vec::new(),
        selected: None,
        conversation_url: String::new(),
        history: HistoryView::default(),
        settings,
        settings_path,
        executable: std::env::current_exe()?,
        comparison: comparison::Comparison::default(),
        panel: None,
        panel_job: None,
        panel_refresh: None,
        panel_visible: false,
        batch: None,
        batch_progress: None,
        pending: None,
        message,
        search: String::new(),
        filter: "Todas",
        pause_status: None,
        diagnostic: None,
        confirm_release: None,
    };
    app.refresh();
    let options = eframe::NativeOptions {
        viewport: egui::ViewportBuilder::default()
            .with_inner_size([1110.0, 720.0])
            .with_min_inner_size([780.0, 510.0]),
        ..Default::default()
    };
    eframe::run_native(
        "OpenIMG · Restaurar",
        options,
        Box::new(move |creation| {
            app.settings.theme.apply(&creation.egui_ctx);
            app.icons = navigation::install_icons(&creation.egui_ctx);
            for mode in [egui::Theme::Dark, egui::Theme::Light] {
                creation.egui_ctx.style_mut_of(mode, |style| {
                    style.spacing.item_spacing = egui::vec2(10.0, 8.0);
                    style.spacing.interact_size.y = 30.0;
                    style.spacing.button_padding = egui::vec2(10.0, 5.0);
                    style
                        .text_styles
                        .insert(egui::TextStyle::Body, egui::FontId::proportional(14.0));
                    style
                        .text_styles
                        .insert(egui::TextStyle::Button, egui::FontId::proportional(14.0));
                });
            }
            Ok(Box::new(app))
        }),
    )
    .map_err(|error| format!("No se pudo abrir OpenIMG: {error}").into())
}

impl Desktop {
    fn refresh_job(&mut self, id: i64) {
        if let Ok(job) = queue::job(id)
            && let Ok(index) = self.jobs.binary_search_by_key(&id, |job| job.id)
        {
            self.jobs[index] = job;
        }
    }
    fn refresh(&mut self) {
        match queue::jobs() {
            Ok(jobs) => {
                if !jobs.iter().any(|job| Some(job.id) == self.selected) {
                    self.selected = jobs.first().map(|job| job.id);
                    self.conversation_url.clear();
                }
                self.jobs = jobs;
            }
            Err(error) => {
                self.message = Some((false, format!("No se pudo abrir la cola: {error}")))
            }
        }
    }

    fn restore_queue(&mut self) {
        let ids: Vec<_> = self
            .jobs
            .iter()
            .filter(|job| batch::eligible(job))
            .map(|job| job.id)
            .collect();
        self.start_jobs(ids);
    }

    fn start_jobs(&mut self, ids: Vec<i64>) {
        let Some(panel) = &self.panel else {
            self.message = Some((false, "El panel de ChatGPT no está disponible.".into()));
            return;
        };
        self.panel_job = ids.first().copied();
        self.panel_visible = true;
        self.panel_refresh = Some(std::time::Instant::now());
        self.message = None;
        let destination = self
            .settings
            .automatic_copy
            .then(|| self.settings.output_directory.clone());
        let (batch, result) = batch::start(
            self.executable.clone(),
            ids,
            self.settings.models.clone(),
            self.settings.runtime.clone(),
            panel.ticket(),
            destination,
        );
        self.batch = Some(batch);
        self.pending = Some(result);
    }

    fn launch(&mut self, commands: Vec<Vec<OsString>>, success: &str) {
        let (sender, receiver) = mpsc::channel();
        let executable = self.executable.clone();
        let success = success.to_owned();
        let open_chat_home = commands
            .first()
            .and_then(|command| command.first())
            .is_some_and(|mode| mode == "--gpt-new");
        let panel_job = commands.first().and_then(|command| {
            let scope = command.first()?.to_str()?;
            let verb = command.get(1)?.to_str()?;
            if scope != "--queue"
                || !matches!(verb, "run" | "open" | "capture-stage" | "confirm-link")
            {
                return None;
            }
            command.get(2)?.to_str()?.parse::<i64>().ok()
        });
        let panel_ticket = if open_chat_home || panel_job.is_some() {
            let Some(panel) = &self.panel else {
                self.message = Some((false, "El panel de ChatGPT no está disponible.".into()));
                return;
            };
            self.panel_job = panel_job;
            self.panel_visible = true;
            self.panel_refresh = Some(std::time::Instant::now());
            Some(panel.ticket())
        } else {
            None
        };
        let automatic_copy = if self.settings.automatic_copy {
            commands.first().and_then(|command| {
                if command.first()?.to_str()? != "--queue"
                    || !matches!(
                        command.get(1)?.to_str()?,
                        "run" | "attach-result" | "finish-captured" | "capture-stage"
                    )
                {
                    return None;
                }
                Some((
                    command.get(2)?.to_str()?.parse().ok()?,
                    self.settings.output_directory.clone(),
                ))
            })
        } else {
            None
        };
        self.pending = Some(receiver);
        self.message = None;
        thread::spawn(move || {
            let result = (|| {
                for arguments in commands {
                    let mut process = Command::new(&executable);
                    process
                        .args(arguments)
                        .env_remove(crate::gpt_panel::HOST_ENV);
                    if let Some(ticket) = &panel_ticket {
                        process.env(crate::gpt_panel::HOST_ENV, ticket);
                    }
                    let output = process.output().map_err(|error| error.to_string())?;
                    if !output.status.success() {
                        let stderr = String::from_utf8_lossy(&output.stderr);
                        return Err(if stderr.trim().is_empty() {
                            format!("OpenIMG terminó con {}.", output.status)
                        } else {
                            stderr.trim().to_owned()
                        });
                    }
                }
                if let Some((id, directory)) = automatic_copy {
                    match queue::save_result_copy(id, &directory) {
                        Ok(true) => {
                            return Ok(format!(
                                "{success} Resultado guardado en la carpeta de salida."
                            ));
                        }
                        Ok(false) => {}
                        Err(error) => {
                            return Err(format!(
                                "{success} La copia automática no se pudo guardar: {error}"
                            ));
                        }
                    }
                }
                Ok(success)
            })();
            let _ = sender.send(result);
        });
    }

    fn import(&mut self, files: Vec<PathBuf>, folder: Option<PathBuf>) {
        let (send, receive) = mpsc::channel();
        self.pending = Some(receive);
        self.message = None;
        thread::spawn(move || {
            let result = (|| -> Result<String, Box<dyn Error>> {
                let Some(folder) = folder else {
                    return queue::import_photos(files);
                };
                let mut paths = Vec::new();
                let mut excluded = 0;
                let mut unreadable = 0;
                for entry in fs::read_dir(folder)? {
                    let Ok(entry) = entry else {
                        unreadable += 1;
                        continue;
                    };
                    let Ok(kind) = entry.file_type() else {
                        unreadable += 1;
                        continue;
                    };
                    let path = entry.path();
                    if kind.is_file()
                        && path
                            .extension()
                            .and_then(|ext| ext.to_str())
                            .is_some_and(|ext| {
                                PHOTO_EXTENSIONS
                                    .iter()
                                    .any(|supported| ext.eq_ignore_ascii_case(supported))
                            })
                    {
                        paths.push(path);
                    } else {
                        excluded += 1;
                    }
                }
                paths.sort();
                let details = format!("{excluded} excluidas · {unreadable} entradas ilegibles");
                queue::import_photos(paths)
                    .map(|message| format!("{message} · {details}"))
                    .map_err(|error| format!("{error} · {details}").into())
            })()
            .map_err(|error| error.to_string());
            let _ = send.send(result);
        });
    }

    fn output_controls(&mut self, ui: &mut egui::Ui) {
        ui.horizontal_wrapped(|ui| {
            let busy = self.pending.is_some();
            let auto = ui.add_enabled(
                !busy,
                egui::Checkbox::new(&mut self.settings.automatic_copy, "Guardar automáticamente"),
            );
            let changed = if auto.changed()
                && self.settings.automatic_copy
                && !self.settings.output_directory.is_dir()
            {
                match rfd::FileDialog::new()
                    .set_title("Carpeta de salida")
                    .pick_folder()
                {
                    Some(folder) => {
                        self.settings.output_directory = folder;
                        true
                    }
                    None => {
                        self.settings.automatic_copy = false;
                        false
                    }
                }
            } else {
                auto.changed()
            };
            let mut folder_changed = false;
            if ui
                .add_enabled(!busy, egui::Button::new("Elegir carpeta de salida"))
                .clicked()
            {
                let mut dialog = rfd::FileDialog::new().set_title("Carpeta de salida");
                if self.settings.output_directory.is_dir() {
                    dialog = dialog.set_directory(&self.settings.output_directory);
                }
                if let Some(folder) = dialog.pick_folder() {
                    self.settings.output_directory = folder;
                    folder_changed = true;
                }
            }
            if changed || folder_changed {
                if let Err(error) = save_settings(&self.settings_path, &self.settings) {
                    self.message = Some((
                        false,
                        format!("No se pudieron guardar las preferencias: {error}"),
                    ));
                }
            }
        });
        if !self.settings.output_directory.as_os_str().is_empty() {
            ui.label(self.settings.output_directory.display().to_string());
        }
        if self.settings.automatic_copy {
            ui.small("Guarda el resultado en la carpeta de salida al recibirlo.");
        }
    }

    fn poll(&mut self, ctx: &egui::Context) {
        if let Some(batch) = &self.batch
            && let Some(progress) = batch.updates.try_iter().last()
        {
            if let Some(previous) = self.panel_job {
                self.refresh_job(previous);
            }
            self.refresh_job(progress.id);
            self.panel_job = Some(progress.id);
            self.selected = Some(progress.id);
            self.conversation_url.clear();
            self.batch_progress = Some(progress);
        }
        let Some(pending) = &self.pending else { return };
        self.message = match pending.try_recv() {
            Ok(Ok(message)) => Some((true, message)),
            Ok(Err(error)) => Some((false, error)),
            Err(TryRecvError::Disconnected) => {
                Some((false, "La operación terminó sin respuesta.".into()))
            }
            Err(TryRecvError::Empty) => {
                ctx.request_repaint_after(Duration::from_millis(200));
                return;
            }
        };
        self.pending = None;
        self.pause_status = None;
        self.batch = None;
        self.batch_progress = None;
        self.panel_job = None;
        self.panel_refresh = None;
        self.panel_visible = false;
        self.refresh();
        if self.page == Page::History {
            self.refresh_history();
        }
    }

    fn queue_sidebar(&mut self, ui: &mut egui::Ui, compact: bool) {
        ui.horizontal(|ui| {
            ui.heading("Cola");
            ui.weak(self.jobs.len().to_string());
            if ui.button("Actualizar").clicked() {
                self.refresh();
            }
        });
        ui.separator();
        if self.jobs.is_empty() {
            ui.label("Añade fotos para empezar.");
        }
        ui.horizontal_wrapped(|ui| {
            ui.add(egui::TextEdit::singleline(&mut self.search).hint_text("Buscar por nombre"));
            egui::ComboBox::from_id_salt("queue-filter")
                .selected_text(self.filter)
                .show_ui(ui, |ui| {
                    for label in [
                        "Todas",
                        "Pendientes",
                        "Recibidas",
                        "Pospuestas",
                        "Copias fallidas",
                        "Envío por confirmar",
                    ] {
                        ui.selectable_value(&mut self.filter, label, label);
                    }
                });
        });
        let needle = self.search.trim().to_lowercase();
        let filtered: Vec<_> = self
            .jobs
            .iter()
            .filter(|job| {
                let matches_filter = match self.filter {
                    "Pendientes" => batch::eligible(job),
                    "Recibidas" => job.completed(),
                    "Pospuestas" => job.postponed,
                    "Copias fallidas" => job.copy_error.is_some(),
                    "Envío por confirmar" => {
                        job.state == "Prepared" && job.submission_reserved_at.is_some()
                    }
                    _ => true,
                };
                matches_filter
                    && (needle.is_empty()
                        || Path::new(&job.original).file_name().is_some_and(|name| {
                            name.to_string_lossy().to_lowercase().contains(&needle)
                        }))
            })
            .collect();
        if filtered.is_empty() && !self.jobs.is_empty() {
            ui.label("Sin coincidencias.");
        }
        let row_height = ui.spacing().interact_size.y;
        egui::ScrollArea::vertical()
            .id_salt("queue")
            .max_height(if compact {
                190.0
            } else {
                ui.available_height()
            })
            .show_rows(ui, row_height, filtered.len(), |ui, range| {
                for job in &filtered[range] {
                    let label = Path::new(&job.original)
                        .file_name()
                        .and_then(|name| name.to_str())
                        .unwrap_or(&job.original);
                    if ui
                        .add_sized(
                            [ui.available_width(), row_height],
                            egui::Button::selectable(self.selected == Some(job.id), label)
                                .right_text(RichText::new(job_label(job)).size(11.0).weak())
                                .truncate(),
                        )
                        .on_hover_text(&job.original)
                        .clicked()
                        && self.selected != Some(job.id)
                    {
                        self.conversation_url.clear();
                        self.selected = Some(job.id);
                    }
                }
            });
    }

    fn restore(&mut self, ui: &mut egui::Ui, inline_queue: bool) {
        ui.horizontal_wrapped(|ui| {
            ui.label(RichText::new("Restaurar imágenes").size(23.0).strong());
            if self.pending.is_some() {
                ui.spinner();
                ui.label(self.pause_status.unwrap_or("Operación en curso"));
            }
        });
        ui.add_space(12.0);
        ui.horizontal_wrapped(|ui| {
            if ui
                .button(if self.queue_visible {
                    "Ocultar cola"
                } else {
                    "Mostrar cola"
                })
                .clicked()
            {
                self.queue_visible = !self.queue_visible;
            }
            let available = self.jobs.iter().filter(|job| batch::eligible(job)).count();
            if ui
                .add_enabled(
                    self.pending.is_none() && self.settings.ready() && available > 0,
                    egui::Button::new(
                        RichText::new(format!("Restaurar con GPT · {available}"))
                            .color(self.settings.theme.palette().on_selection),
                    )
                    .fill(self.settings.theme.palette().selection),
                )
                .clicked()
            {
                self.restore_queue();
            }
            if ui
                .add_enabled(self.pending.is_none(), egui::Button::new("Abrir ChatGPT"))
                .clicked()
            {
                let commands = self
                    .jobs
                    .iter()
                    .find(|job| Some(job.id) == self.selected)
                    .filter(|job| {
                        job.conversation.is_some() || job.submission_reserved_at.is_some()
                    })
                    .map_or_else(
                        || vec![vec!["--gpt-new".into()]],
                        |job| {
                            vec![vec![
                                "--queue".into(),
                                "open".into(),
                                job.id.to_string().into(),
                            ]]
                        },
                    );
                self.launch(commands, "Panel de ChatGPT cerrado.");
            }
            if let Some(progress) = &self.batch_progress {
                ui.label(format!("Foto {} de {}", progress.position, progress.total));
            }
            ui.add_enabled_ui(self.pending.is_none(), |ui| {
                ui.menu_button("Añadir fotos", |ui| {
                    if ui.button("Desde una carpeta…").clicked() {
                        ui.close();
                        if let Some(folder) = rfd::FileDialog::new()
                            .set_title("Selecciona la carpeta de fotos")
                            .pick_folder()
                        {
                            self.import(Vec::new(), Some(folder));
                        }
                    }
                    if ui.button("Seleccionar archivos…").clicked() {
                        ui.close();
                        if let Some(files) = rfd::FileDialog::new()
                            .add_filter("Imágenes", PHOTO_EXTENSIONS)
                            .pick_files()
                        {
                            self.import(files, None);
                        }
                    }
                });
            });
            ui.menu_button("Guardado", |ui| self.output_controls(ui));
        });
        if !self.settings.ready() {
            ui.label("Configura los archivos del motor para iniciar una restauración.");
        }
        ui.add_space(12.0);
        if self.queue_visible && inline_queue {
            egui::CollapsingHeader::new("Cola de fotos")
                .default_open(false)
                .show(ui, |ui| self.queue_sidebar(ui, true));
        }
        ui.separator();
        let selected = self.jobs.iter().find(|job| Some(job.id) == self.selected);
        if let Some(job) = selected {
            let name = Path::new(&job.original)
                .file_name()
                .unwrap_or_default()
                .to_string_lossy();
            ui.horizontal_wrapped(|ui| {
                ui.strong(name);
                ui.weak(job_label(job));
            });
        }
        self.comparison
            .show(ui, selected, self.settings.theme.palette());
        let Some(job) = self.jobs.iter().find(|job| Some(job.id) == self.selected) else {
            return;
        };
        let id = job.id.to_string();
        let command = |verb: &str, args: Vec<OsString>| {
            let mut command = vec!["--queue".into(), verb.into(), id.clone().into()];
            command.extend(args);
            vec![command]
        };
        let postponed = job.postponed;
        let can_postpone = !job.completed() && job.state != "SourceNeedsReview";
        let reserved = job.submission_reserved_at.is_some();
        let copy_error = job.copy_error.clone();
        let can_link = job.state == "Prepared" && job.conversation.is_none();
        let awaiting_candidate = job.state == "AwaitingCandidate";
        let completed = job.completed();
        let has_capture = job.captured_path.is_some();
        let job_id = job.id;
        let extension = job
            .candidate
            .as_ref()
            .and_then(|path| Path::new(path).extension())
            .and_then(|extension| extension.to_str())
            .unwrap_or("png")
            .to_owned();
        ui.horizontal_wrapped(|ui| {
            ui.add_enabled_ui(self.pending.is_none(), |ui| {
                if awaiting_candidate
                    && !has_capture
                    && ui.button("Capturar descarga manual").clicked()
                {
                    let mut commands = command("capture-stage", vec![]);
                    commands.extend(command("finish-captured", vec![]));
                    self.launch(commands, "Resultado recibido.");
                }
                if awaiting_candidate
                    && ui.button("Cargar resultado desde archivo").clicked()
                    && let Some(path) = rfd::FileDialog::new()
                        .add_filter("Imágenes", &["png", "jpg", "jpeg", "webp"])
                        .pick_file()
                {
                    let val_args = vec![path.into_os_string()];
                    self.launch(command("attach-result", val_args), "Resultado recibido.");
                }
                if awaiting_candidate && has_capture && ui.button("Registrar descarga").clicked() {
                    self.launch(command("finish-captured", vec![]), "Resultado recibido.");
                }
                if completed && self.settings.ready() && ui.button("Restaurar de nuevo").clicked() {
                    match queue::retry(job_id) {
                        Ok(id) => {
                            self.refresh();
                            self.start_jobs(vec![id]);
                        }
                        Err(error) => {
                            self.message =
                                Some((false, format!("No se pudo iniciar otro intento: {error}")))
                        }
                    }
                }
                if completed
                    && ui.button("Guardar copia").clicked()
                    && let Some(path) = rfd::FileDialog::new()
                        .set_directory(&self.settings.output_directory)
                        .set_file_name(format!("restaurada-{id}.{extension}"))
                        .add_filter("Imagen", &[extension.as_str()])
                        .save_file()
                {
                    self.launch(
                        command("export", vec![path.into_os_string()]),
                        "Copia exportada.",
                    );
                }
            });
        });
        ui.collapsing("Opciones de la foto", |ui| {
            ui.horizontal_wrapped(|ui| {
                if ui
                    .add_enabled(
                        self.pending.is_none() && can_postpone,
                        egui::Button::new(if postponed {
                            "Devolver a la cola"
                        } else {
                            "Posponer foto"
                        }),
                    )
                    .clicked()
                {
                    match queue::operations::postpone(job_id, !postponed) {
                        Ok(()) => self.refresh_job(job_id),
                        Err(error) => self.message = Some((false, error.to_string())),
                    }
                }
                if ui
                    .add_enabled(
                        self.pending.is_none() && completed && copy_error.is_some(),
                        egui::Button::new("Reintentar copia"),
                    )
                    .clicked()
                {
                    self.launch(
                        command(
                            "retry-copy",
                            vec![self.settings.output_directory.clone().into_os_string()],
                        ),
                        "Copia recuperada.",
                    );
                }
                if ui.button("Registro de etapas").clicked() {
                    match queue::operations::recent_stages(job_id) {
                        Ok(entries) => self.diagnostic = Some((job_id, entries)),
                        Err(error) => self.message = Some((false, error.to_string())),
                    }
                }
                if ui
                    .add_enabled(
                        self.pending.is_none() && completed,
                        egui::Button::new("Liberar copia interna…"),
                    )
                    .clicked()
                {
                    self.confirm_release = Some(job_id);
                }
            })
        });
        if let Some(reason) = copy_error {
            ui.label(format!("Copia pendiente · {reason}"));
        }
        if self.confirm_release == Some(job_id) {
            ui.label("OpenIMG conservará el resultado en su copia de salida verificada. El acceso dependerá de que esa carpeta siga disponible.");
            ui.horizontal(|ui| {
                if ui
                    .add_enabled(
                        self.pending.is_none(),
                        egui::Button::new("Liberar copia interna"),
                    )
                    .clicked()
                {
                    self.confirm_release = None;
                    self.launch(
                        command("release-internal", vec![]),
                        "Copia interna liberada.",
                    );
                }
                if ui.button("Cancelar").clicked() {
                    self.confirm_release = None;
                }
            });
        }
        if let Some((id, entries)) = &self.diagnostic
            && *id == job_id
        {
            if entries.is_empty() {
                ui.small("Aún no hay etapas registradas.");
            }
            for entry in entries {
                ui.small(entry);
            }
        }
        if can_link {
            ui.add_space(12.0);
            ui.label("Conversación existente");
            ui.horizontal_wrapped(|ui| {
                ui.add(
                    egui::TextEdit::singleline(&mut self.conversation_url)
                        .desired_width(340.0)
                        .hint_text("https://chatgpt.com/c/…"),
                );
                if ui
                    .add_enabled(
                        self.pending.is_none()
                            && crate::gpt::conversation_url(self.conversation_url.trim()).is_some(),
                        egui::Button::new(if reserved {
                            "Verificar y recuperar chat"
                        } else {
                            "Vincular chat"
                        }),
                    )
                    .clicked()
                {
                    self.launch(
                        command(
                            if reserved { "confirm-link" } else { "link" },
                            vec![self.conversation_url.trim().into()],
                        ),
                        "Conversación vinculada.",
                    );
                }
            });
        }
    }

    fn settings(&mut self, ui: &mut egui::Ui) {
        ui.heading("Apariencia");
        ui.horizontal_wrapped(|ui| {
            for &theme in Theme::OPTIONS {
                let colors = theme.palette();
                let swatch_id = egui::IdSalt::new("theme-swatch");
                let preview = egui::Button::selectable(self.settings.theme == theme, theme.label())
                    .left_text(egui::Atom::custom(swatch_id, egui::vec2(10.0, 10.0)))
                    .atom_ui(ui);
                if let Some(rect) = preview.rect(swatch_id) {
                    ui.painter().circle_filled(rect.center(), 4.5, colors.accent);
                }
                if preview.clicked() && self.settings.theme != theme {
                    self.settings.theme = theme;
                    theme.apply(ui.ctx());
                    let persisted = (|| -> Result<(), Box<dyn Error>> {
                        let mut saved = match fs::read(&self.settings_path) {
                            Ok(bytes) => serde_json::from_slice::<Settings>(&bytes)?,
                            Err(error) if error.kind() == std::io::ErrorKind::NotFound => {
                                Settings::from_checkout()
                            }
                            Err(error) => return Err(error.into()),
                        };
                        saved.theme = theme;
                        save_settings(&self.settings_path, &saved)
                    })();
                    if let Err(error) = persisted {
                        self.message =
                            Some((false, format!("No se pudo guardar el tema: {error}")));
                    }
                }
            }
        });
        ui.add_space(14.0);
        ui.separator();
        ui.heading("Ajustes del motor");
        ui.add_space(12.0);
        path_field(
            ui,
            "Carpeta del modelo YOLO",
            &mut self.settings.models,
            true,
        );
        path_field(
            ui,
            "ONNX Runtime (onnxruntime.dll)",
            &mut self.settings.runtime,
            false,
        );
        if ui.button("Inventario de resultados internos").clicked() {
            self.message = Some(match queue::operations::inventory() {
                Ok((count, bytes)) => (
                    true,
                    format!(
                        "{count} archivos internos · {:.1} MiB",
                        bytes as f64 / 1048576.0
                    ),
                ),
                Err(error) => (false, error.to_string()),
            });
        }
        if ui.button("Guardar ajustes").clicked() {
            self.message = Some(match save_settings(&self.settings_path, &self.settings) {
                Ok(()) => (true, "Ajustes guardados.".into()),
                Err(error) => (
                    false,
                    format!("No se pudieron guardar los ajustes: {error}"),
                ),
            });
        }
    }

    fn refresh_history(&mut self) {
        let result = (|| -> Result<(), Box<dyn Error>> {
            self.history.projects = history::projects()?;
            if !self
                .history
                .projects
                .iter()
                .any(|project| self.history.project.as_deref() == Some(&project.id))
            {
                self.history.project = self
                    .history
                    .projects
                    .first()
                    .map(|project| project.id.clone());
                self.history.offset = 0;
                self.history.photo = None;
            }
            self.history.photos = match &self.history.project {
                Some(project) => history::photos(project, self.history.offset)?,
                None => Vec::new(),
            };
            self.history.attempts = match &self.history.photo {
                Some(photo) => history::photo_attempts(photo)?,
                None => Vec::new(),
            };
            Ok(())
        })();
        if let Err(error) = result {
            self.message = Some((false, format!("No se pudo abrir el historial: {error}")));
        }
    }

    fn history(&mut self, ui: &mut egui::Ui) {
        ui.heading("Historial de WPF");
        ui.add_space(12.0);
        if self.history.projects.is_empty() {
            ui.label("No hay proyectos en el historial importado.");
            if ui
                .add_enabled(
                    self.pending.is_none(),
                    egui::Button::new("Importar base de WPF"),
                )
                .clicked()
                && let Some(path) = rfd::FileDialog::new()
                    .add_filter("SQLite", &["db", "sqlite", "sqlite3"])
                    .pick_file()
            {
                self.launch(
                    vec![vec![
                        "--history".into(),
                        "import".into(),
                        path.into_os_string(),
                    ]],
                    "Historial importado.",
                );
            }
            return;
        }
        let project_before = self.history.project.clone();
        let project_label = self
            .history
            .projects
            .iter()
            .find(|project| self.history.project.as_deref() == Some(&project.id))
            .map_or("Selecciona un proyecto", |project| project.name.as_str());
        egui::ComboBox::from_label("Proyecto")
            .selected_text(project_label)
            .show_ui(ui, |ui| {
                for project in &self.history.projects {
                    ui.selectable_value(
                        &mut self.history.project,
                        Some(project.id.clone()),
                        &project.name,
                    );
                }
            });
        if project_before != self.history.project {
            self.history.offset = 0;
            self.history.photo = None;
            self.refresh_history();
        }
        ui.horizontal(|ui| {
            let previous = ui
                .add_enabled(
                    self.history.offset > 0,
                    egui::Button::new("Página anterior"),
                )
                .clicked();
            let next = ui
                .add_enabled(
                    self.history.photos.len() == 100,
                    egui::Button::new("Página siguiente"),
                )
                .clicked();
            if previous || next {
                self.history.offset = if previous {
                    self.history.offset.saturating_sub(100)
                } else {
                    self.history.offset.saturating_add(100)
                };
                self.history.photo = None;
                self.refresh_history();
            }
        });
        let photo_before = self.history.photo.clone();
        egui::ScrollArea::vertical()
            .id_salt("historyPhotos")
            .max_height(210.0)
            .show(ui, |ui| {
                for photo in &self.history.photos {
                    ui.selectable_value(
                        &mut self.history.photo,
                        Some(photo.id.clone()),
                        &photo.name,
                    );
                }
            });
        if photo_before != self.history.photo {
            self.refresh_history();
        }
        if self.history.photo.is_none() {
            return;
        }
        ui.separator();
        if self.history.attempts.is_empty() {
            ui.label("Esta foto no tiene intentos guardados.");
        }
        let mut action = None;
        for attempt in &self.history.attempts {
            ui.horizontal_wrapped(|ui| {
                ui.label(format!("Intento {}", attempt.number));
                if ui
                    .add_enabled(
                        self.pending.is_none() && attempt.has_image && attempt.decision.is_some(),
                        egui::Button::new("Comparar"),
                    )
                    .clicked()
                {
                    action = Some(("review", attempt.id.clone()));
                }
                if ui
                    .add_enabled(self.pending.is_none(), egui::Button::new("Abrir chat"))
                    .clicked()
                {
                    action = Some(("open", attempt.id.clone()));
                }
            });
        }
        if let Some((verb, id)) = action {
            self.launch(
                vec![vec!["--history".into(), verb.into(), id.into()]],
                "Ventana del historial cerrada.",
            );
        }
    }
}

impl eframe::App for Desktop {
    fn ui(&mut self, ui: &mut egui::Ui, frame: &mut eframe::Frame) {
        if self.panel.is_none() {
            match crate::gpt_panel::Host::new(frame) {
                Ok(panel) => self.panel = Some(panel),
                Err(error) => {
                    self.message = Some((false, format!("No se pudo crear el panel: {error}")))
                }
            }
        }
        self.poll(ui.ctx());
        if self
            .panel_refresh
            .is_some_and(|next| std::time::Instant::now() >= next)
        {
            if let Some(id) = self.panel_job {
                self.refresh_job(id);
            }
            self.panel_refresh = Some(std::time::Instant::now() + Duration::from_secs(1));
        }
        let colors = self.settings.theme.palette();
        let page_before = self.page;
        navigation::show(
            ui,
            &mut self.page,
            &mut self.rail_expanded,
            self.icons,
            colors,
        );
        if page_before != self.page && self.page == Page::History {
            self.refresh_history();
        }
        let mut browser_rect = None;
        if self.page == Page::Restore && self.panel_refresh.is_some() {
            if self.panel_visible {
                let max_width = (ui.available_width() * 0.52).max(290.0);
                egui::Panel::right("chatgpt-panel")
                    .default_size(max_width.min(520.0))
                    .size_range(275.0..=max_width)
                    .show_separator_line(false)
                    .frame(egui::Frame::new().fill(colors.surface).inner_margin(12))
                    .show(ui, |ui| {
                        ui.heading("ChatGPT");
                        ui.add_space(6.0);
                        ui.horizontal_wrapped(|ui| {
                            if let Some(batch) = &self.batch
                                && ui
                                    .add_enabled(
                                        self.pause_status.is_none(),
                                        egui::Button::new("Pausar al terminar esta foto"),
                                    )
                                    .clicked()
                            {
                                batch.cancel();
                                self.pause_status =
                                    Some("La cola se pausará al terminar esta foto");
                            }
                            if ui.button("Ocultar").clicked() {
                                self.panel_visible = false;
                            }
                            if ui
                                .button(if self.batch.is_some() {
                                    "Pausar ahora"
                                } else {
                                    "Cerrar chat"
                                })
                                .clicked()
                            {
                                if let Some(batch) = &self.batch {
                                    batch.cancel();
                                    self.pause_status =
                                        Some("Deteniendo la cola y cerrando ChatGPT");
                                }
                                self.panel = None;
                                self.panel_visible = false;
                            }
                        });
                        if let Some(job) =
                            self.jobs.iter().find(|job| Some(job.id) == self.panel_job)
                        {
                            let status = match job.state.as_str() {
                                "Pending" => "Analizando la foto y preparando el prompt",
                                "Prepared" if job.submission_reserved_at.is_none() => {
                                    "Preparando el adjunto y el envío en ChatGPT"
                                }
                                "AwaitingCandidate" if job.captured_path.is_some() => {
                                    "Registrando la imagen descargada"
                                }
                                _ => job_label(job),
                            };
                            ui.small(status);
                        }
                        if self.panel_visible {
                            ui.add_space(8.0);
                            let (rect, _) =
                                ui.allocate_exact_size(ui.available_size(), egui::Sense::hover());
                            ui.painter().text(
                                rect.center(),
                                egui::Align2::CENTER_CENTER,
                                "Abriendo ChatGPT…",
                                egui::FontId::proportional(14.0),
                                colors.accent,
                            );
                            browser_rect = Some((rect, ui.ctx().pixels_per_point()));
                        }
                    });
            } else {
                egui::Panel::top("chatgpt-collapsed").show(ui, |ui| {
                    if ui.button("Mostrar ChatGPT").clicked() {
                        self.panel_visible = true;
                    }
                });
            }
        }
        let inline_queue = ui.available_width() < 640.0;
        if self.page == Page::Restore && self.queue_visible && ui.available_width() >= 640.0 {
            egui::Panel::left("restore-queue-sidebar")
                .default_size(256.0)
                .size_range(210.0..=(ui.available_width() - 410.0).clamp(230.0, 340.0))
                .frame(egui::Frame::new().fill(colors.surface).inner_margin(12))
                .show(ui, |ui| self.queue_sidebar(ui, false));
        }
        if let Some(panel) = &self.panel {
            panel.layout(browser_rect, colors.surface);
        }
        egui::CentralPanel::default()
            .frame(egui::Frame::new().fill(colors.background).inner_margin(20))
            .show(ui, |ui| {
                egui::ScrollArea::vertical().show(ui, |ui| {
                    if let Some((success, message)) = &self.message {
                        ui.label(RichText::new(message).color(if *success {
                            colors.accent
                        } else {
                            colors.error
                        }));
                        ui.add_space(8.0);
                    }
                    match self.page {
                        Page::Restore => self.restore(ui, inline_queue),
                        Page::History => self.history(ui),
                        Page::Settings => self.settings(ui),
                    }
                });
            });
    }
}

fn job_label(job: &Job) -> &'static str {
    if job.postponed {
        return "Pospuesta";
    }
    match job.state.as_str() {
        "Pending" => "Pendiente",
        "Prepared" if job.submission_reserved_at.is_some() => "Envío por confirmar",
        "Prepared" => "Preparado",
        "AwaitingCandidate" => "Esperando resultado",
        "SourceNeedsReview" => "Original por revisar",
        "Validated" => "Resultado recibido",
        _ => "Estado desconocido",
    }
}

fn path_field(ui: &mut egui::Ui, label: &str, value: &mut String, folder: bool) {
    ui.label(label);
    ui.horizontal(|ui| {
        ui.add(
            egui::TextEdit::singleline(value)
                .desired_width((ui.available_width() - 100.0).max(120.0)),
        );
        if ui.button("Examinar").clicked() {
            let dialog = rfd::FileDialog::new().set_title(label);
            let path = if folder {
                dialog.pick_folder()
            } else {
                dialog.add_filter("Biblioteca", &["dll"]).pick_file()
            };
            if let Some(path) = path {
                *value = path.to_string_lossy().into_owned();
            }
        }
    });
    ui.add_space(8.0);
}

fn save_settings(path: &Path, settings: &Settings) -> Result<(), Box<dyn Error>> {
    let directory = path.parent().ok_or("No hay una carpeta para los ajustes")?;
    let mut file = tempfile::NamedTempFile::new_in(directory)?;
    file.write_all(&serde_json::to_vec_pretty(settings)?)?;
    file.as_file().sync_all()?;
    file.persist(path)?;
    Ok(())
}
