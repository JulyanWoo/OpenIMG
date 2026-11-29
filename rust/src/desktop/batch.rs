use std::{
    path::{Path, PathBuf},
    process::Command,
    sync::{
        Arc,
        atomic::{AtomicBool, Ordering},
        mpsc,
    },
    thread,
};

use crate::queue::{self, Job};

pub(super) struct Batch {
    pub(super) updates: mpsc::Receiver<Progress>,
    cancelled: Arc<AtomicBool>,
}

pub(super) struct Progress {
    pub(super) id: i64,
    pub(super) position: usize,
    pub(super) total: usize,
}

pub(super) fn eligible(job: &Job) -> bool {
    !job.completed() && !job.postponed && job.state != "SourceNeedsReview"
}

pub(super) fn start(
    executable: PathBuf,
    ids: Vec<i64>,
    models: String,
    runtime: String,
    panel: String,
    destination: Option<PathBuf>,
) -> (Batch, mpsc::Receiver<Result<String, String>>) {
    let (progress, updates) = mpsc::channel();
    let (result, receiver) = mpsc::channel();
    let cancelled = Arc::new(AtomicBool::new(false));
    let stop = Arc::clone(&cancelled);
    thread::spawn(move || {
        let run = || -> Result<String, String> {
            let mut completed = 0;
            let mut review = 0;
            let mut copy_errors = 0;
            let summary = |completed, review, copy_errors| {
                format!(
                    "{completed} recibidas · {review} originales por revisar · {copy_errors} errores de copia."
                )
            };
            for (index, &id) in ids.iter().enumerate() {
                if stop.load(Ordering::Acquire) {
                    break;
                }
                if progress
                    .send(Progress {
                        id,
                        position: index + 1,
                        total: ids.len(),
                    })
                    .is_err()
                {
                    return Err("Se cerró la ventana de restauración.".into());
                }
                let output = Command::new(&executable)
                    .args(["--queue", "run", &id.to_string(), &models, &runtime])
                    .env(crate::gpt_panel::HOST_ENV, &panel)
                    .output()
                    .map_err(|error| error.to_string())?;
                let job = queue::job(id).map_err(|error| error.to_string())?;
                match job.state.as_str() {
                    "Validated" => {
                        completed += 1;
                        if let Some(directory) = destination.as_deref()
                            && queue::save_result_copy(id, directory).is_err()
                        {
                            copy_errors += 1;
                        }
                    }
                    "SourceNeedsReview" => review += 1,
                    _ if stop.load(Ordering::Acquire) => break,
                    _ => {
                        let name = Path::new(&job.original)
                            .file_name()
                            .and_then(|name| name.to_str())
                            .unwrap_or("Foto");
                        let details = String::from_utf8_lossy(&output.stderr);
                        let details = details.trim();
                        return Err(format!(
                            "Cola pausada en la foto {}/{} ({name}). {}\n{}",
                            index + 1,
                            ids.len(),
                            summary(completed, review, copy_errors),
                            if details.is_empty() {
                                "La foto quedó pendiente. Revisa el chat y vuelve a pulsar Restaurar."
                            } else {
                                details
                            }
                        ));
                    }
                }
            }
            let label = if stop.load(Ordering::Acquire) {
                "Cola pausada."
            } else {
                "Cola terminada."
            };
            Ok(format!(
                "{label} {}",
                summary(completed, review, copy_errors)
            ))
        };
        let _ = result.send(run());
    });
    (Batch { updates, cancelled }, receiver)
}

impl Batch {
    pub(super) fn cancel(&self) {
        self.cancelled.store(true, Ordering::Release);
    }
}
