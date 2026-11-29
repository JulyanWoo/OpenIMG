use std::{
    collections::BTreeMap,
    error::Error,
    ffi::{OsStr, OsString},
    fs::File,
    io::{self, Read},
    path::Path,
    process::{Command, Stdio},
    time::Duration,
};

use rusqlite::{Connection, OptionalExtension, params};
use serde::Serialize;
use serde_json::Value;

use crate::{gpt, restoration};
pub(crate) mod operations;

const JOB_COLUMNS: &str =
    "id, original, source_sha256, state, conversation, candidate, candidate_sha256,
     (SELECT reserved_at FROM restoration_submissions WHERE job_id = restoration_jobs.id),
     (SELECT path FROM restoration_captures WHERE job_id = restoration_jobs.id),
     (SELECT sha256 FROM restoration_captures WHERE job_id = restoration_jobs.id),
     EXISTS (SELECT 1 FROM postponed_jobs WHERE job_id = restoration_jobs.id),
     (SELECT last_error FROM result_copies WHERE job_id = restoration_jobs.id)";

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct Job {
    pub id: i64,
    pub original: String,
    pub source_sha256: String,
    pub state: String,
    pub conversation: Option<String>,
    pub candidate: Option<String>,
    pub candidate_sha256: Option<String>,
    pub submission_reserved_at: Option<String>,
    #[serde(skip)]
    pub captured_path: Option<String>,
    #[serde(skip)]
    pub captured_sha256: Option<String>,
    pub postponed: bool,
    pub copy_error: Option<String>,
}

impl Job {
    pub(crate) fn completed(&self) -> bool {
        self.state == "Validated"
    }
}

pub(crate) fn retry(id: i64) -> Result<i64, Box<dyn Error>> {
    let connection = open(&gpt::data_directory()?.join("restoration-queue.sqlite3"))?;
    Ok(retry_job(&connection, id)?)
}

fn retry_job(connection: &Connection, id: i64) -> rusqlite::Result<i64> {
    connection.query_row(
        "INSERT INTO restoration_jobs(original, source_sha256)
         SELECT original, source_sha256 FROM restoration_jobs
         WHERE id = ?1 AND state = 'Validated'
         RETURNING id",
        [id], |row| row.get(0),
    )
}

pub(crate) fn jobs() -> Result<Vec<Job>, Box<dyn Error>> {
    let connection = open(&gpt::data_directory()?.join("restoration-queue.sqlite3"))?;
    Ok(list(&connection)?)
}

pub(crate) fn job(id: i64) -> Result<Job, Box<dyn Error>> {
    let connection = open(&gpt::data_directory()?.join("restoration-queue.sqlite3"))?;
    Ok(load(&connection, id)?)
}

pub(crate) fn import_photos(paths: Vec<std::path::PathBuf>) -> Result<String, Box<dyn Error>> {
    let mut connection = open(&gpt::data_directory()?.join("restoration-queue.sqlite3"))?;
    let mut added = 0;
    let mut skipped = 0;
    let mut failed = 0;
    let mut formats = BTreeMap::new();
    let mut last_error = None;
    for path in paths {
        let result = (|| -> Result<(bool, image::ImageFormat), Box<dyn Error>> {
            let path = path.canonicalize()?;
            let reader = image::ImageReader::open(&path)?.with_guessed_format()?;
            let format = reader.format().ok_or("Formato de imagen desconocido")?;
            reader.into_dimensions()?;
            let hash = restoration::hash(&path)?;
            let original = path.to_str().ok_or("Ruta de imagen no válida")?;
            let transaction =
                connection.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
            let inserted = transaction.execute(
                "INSERT INTO restoration_jobs(original, source_sha256)
                 SELECT ?1, ?2 WHERE NOT EXISTS (
                     SELECT 1 FROM restoration_jobs WHERE original = ?1 AND source_sha256 = ?2
                 )",
                params![original, hash],
            )?;
            transaction.commit()?;
            Ok((inserted > 0, format))
        })();
        match result {
            Ok((true, format)) => {
                added += 1;
                *formats.entry(format.extensions_str().first().copied().unwrap_or("imagen")).or_insert(0) += 1;
            }
            Ok((false, _)) => skipped += 1,
            Err(error) => {
                failed += 1;
                last_error = Some(error.to_string());
            }
        }
    }
    let mut summary = format!("{added} añadidas · {skipped} ya estaban en cola");
    if !formats.is_empty() {
        let labels: Vec<_> = formats.into_iter().map(|(format, count)| format!("{count} {}", format.to_uppercase())).collect();
        summary.push_str(&format!(" · {}", labels.join(", ")));
    }
    match last_error {
        Some(error) => Err(format!("{summary} · {failed} sin importar. Último error: {error}").into()),
        None => Ok(summary),
    }
}

pub(crate) fn save_result_copy(id: i64, directory: &Path) -> Result<bool, Box<dyn Error>> {
    let connection = open(&gpt::data_directory()?.join("restoration-queue.sqlite3"))?;
    let job = load(&connection, id)?;
    if !job.completed() {
        return Ok(false);
    }
    let result = save_result_copy_to(&connection, &job, directory);
    if let Err(error) = &result {
        operations::record_copy_failure(&connection, id, &error.to_string())?;
    }
    result
}

fn save_result_copy_to(connection: &Connection, job: &Job, directory: &Path) -> Result<bool, Box<dyn Error>> {
    if !directory.is_absolute() || !directory.is_dir() {
        return Err("La carpeta de salida configurada no está disponible".into());
    }
    let (candidate, hash) = job_candidate(job)?;
    let name = Path::new(&job.original).file_stem().and_then(OsStr::to_str).unwrap_or("foto");
    let extension = candidate.extension().and_then(OsStr::to_str).unwrap_or("png");
    let destination = directory.join(format!("{name}-restaurada-{}.{extension}", job.id));
    match export_candidate(candidate, hash, &destination) {
        Ok(()) => {}
        Err(_) if destination.is_file() && restoration::hash(&destination)? == hash => {}
        Err(error) => return Err(error),
    }
    operations::record_copy(connection, job.id, &destination)?;
    Ok(true)
}

fn list(connection: &Connection) -> rusqlite::Result<Vec<Job>> {
    let mut statement = connection.prepare(&format!(
        "SELECT {JOB_COLUMNS} FROM restoration_jobs ORDER BY id"
    ))?;
    statement.query_map([], read_row)?.collect()
}

pub fn run(args: &[OsString]) -> Result<(), Box<dyn Error>> {
    let command = args
        .first()
        .and_then(|value| value.to_str())
        .unwrap_or_default();
    let arguments = args.get(1..).unwrap_or_default();
    let connection = open(&gpt::data_directory()?.join("restoration-queue.sqlite3"))?;
    match (command, arguments) {
        ("run", [id, models, runtime]) => run_restoration(&connection, job_id(id)?, models, runtime),
        ("release-internal", [id]) => operations::release_internal_copy(job_id(id)?),
        ("postpone" | "resume", [id]) => operations::postpone(job_id(id)?, command == "postpone"),
        ("stages", [id]) => print(&operations::recent_stages(job_id(id)?)?),
        ("retry-copy", [id, directory]) => {
            if !save_result_copy(job_id(id)?, Path::new(directory))? {
                return Err("El trabajo todavía no tiene un resultado.".into());
            }
            Ok(())
        }
        ("add", [original]) => {
            let original = Path::new(original).canonicalize()?;
            let source_sha256 = restoration::hash(&original)?;
            let path = original.to_str().ok_or("Original path must be valid Unicode")?;
            let id = connection.query_row(
                "INSERT INTO restoration_jobs(original, source_sha256) VALUES (?1, ?2) RETURNING id",
                params![path, source_sha256], |row| row.get::<_, i64>(0),
            )?;
            print(&load(&connection, id)?)
        }
        ("list", []) => {
            print(&list(&connection)?)
        }
        ("show", [id]) => {
            let job = load(&connection, job_id(id)?)?;
            let preparation = stored_result(&connection, job.id, "preparation")?;
            let validation = stored_result(&connection, job.id, "validation")?;
            let capture = captured_candidate(&connection, job.id)?;
            print(&serde_json::json!({"job": job, "preparation": preparation, "validation": validation, "capture": capture}))
        }
        ("prepare", [id, models, runtime]) => {
            let job = load(&connection, job_id(id)?)?;
            if let Some(preparation) = stored_result(&connection, job.id, "preparation")? {
                return print(&preparation);
            }
            let original = Path::new(&job.original);
            if restoration::hash(original)? != job.source_sha256 {
                return Err("Original has changed since it entered the queue".into());
            }
            let result = restoration::prepare(original, Path::new(models), Path::new(runtime), job.source_sha256)?;
            let state = match result.get("status").and_then(Value::as_str) {
                Some("Prepared") if result.get("prompt").and_then(Value::as_str).is_some_and(|prompt| !prompt.is_empty())
                    && result.get("contract").is_some_and(Value::is_object) => "Prepared",
                Some("NeedsReview") => "SourceNeedsReview",
                _ => return Err("Unexpected preparation result".into()),
            };
            ensure_updated(connection.execute(
                "UPDATE restoration_jobs SET state = ?2, preparation = ?3 WHERE id = ?1 AND state = 'Pending'",
                params![job.id, state, serde_json::to_string(&result)?],
            )?)?;
            print(&result)
        }
        ("link", [id, url]) => {
            let id = job_id(id)?;
            let url = url.to_str().and_then(gpt::conversation_url).ok_or("Expected a ChatGPT conversation URL")?;
            link_conversation(&connection, id, &url)?;
            print(&load(&connection, id)?)
        }
        ("confirm-link", [id, url]) => {
            let id = job_id(id)?;
            let job = load(&connection, id)?;
            if job.state != "Prepared" || job.submission_reserved_at.is_none() || job.conversation.is_some() {
                return Err("Only a prepared job with an unconfirmed submission can verify an existing conversation".into());
            }
            let url = url.to_str().and_then(gpt::conversation_url).ok_or("Expected a ChatGPT conversation URL")?;
            let preparation = stored_result(&connection, id, "preparation")?.ok_or("Missing saved preparation")?;
            let prompt = preparation.get("prompt").and_then(Value::as_str).filter(|prompt| !prompt.is_empty())
                .ok_or("Missing prompt for this job")?.to_owned();
            gpt::confirm_existing(&url, prompt, Box::new(move |verified| link_conversation(&connection, id, verified)))
        }
        ("inspect-draft", [id]) => {
            gpt::diagnose_draft(previous_submitted_prompt(&connection, job_id(id)?)?)
        }
        ("compose" | "submit" | "submit-stage", [id]) => {
            let job = load(&connection, job_id(id)?)?;
            if job.state != "Prepared" {
                return Err("Only an unlinked prepared job can start a draft; use queue open for linked jobs".into());
            }
            if job.submission_reserved_at.is_some() {
                return Err("A previous submission may exist. Open the job and verify the conversation before linking it".into());
            }
            let preparation = stored_result(&connection, job.id, "preparation")?.ok_or("Missing saved preparation")?;
            let prompt = preparation.get("prompt").and_then(Value::as_str).filter(|value| !value.is_empty())
                .ok_or("Missing prompt for this job")?;
            let draft = crate::draft::Draft {
                original: job.original.into(),
                sha256: job.source_sha256,
                prompt: prompt.to_owned(),
                previous_prompt: previous_submitted_prompt(&connection, job.id)?,
            };
            let connection = std::rc::Rc::new(connection);
            let send_db = std::rc::Rc::clone(&connection);
            let reserve: Option<gpt::ReserveSubmission> = if command != "compose" {
                Some(Box::new(move || reserve_submission(&send_db, job.id)))
            } else {
                None
            };
            let stop_after = if command == "submit-stage" { gpt::StopAfter::Linking } else { gpt::StopAfter::Close };
            gpt::compose(draft, Box::new(move |url| link_conversation(&connection, job.id, url)), reserve, stop_after)
        }
        ("open", [id]) => {
            let job = load(&connection, job_id(id)?)?;
            drop(connection);
            if let Some(url) = job.conversation {
                gpt::open(false, Some(&url))
            } else if job.submission_reserved_at.is_some() {
                println!("Revisa los chats recientes y confirma el original y el prompt. Usa link solo si identificas la conversación de este trabajo.");
                gpt::open(false, None)
            } else {
                Err("This job has no linked ChatGPT conversation".into())
            }
        }
        ("capture" | "capture-stage" | "collect" | "collect-stage", [id]) => {
            let job = load(&connection, job_id(id)?)?;
            if job.state != "AwaitingCandidate" {
                return Err("This job is not awaiting a ChatGPT candidate".into());
            }
            if captured_candidate(&connection, job.id)?.is_some() {
                return Err("This job already has a captured candidate; use finish-captured".into());
            }
            let conversation = job.conversation.ok_or("Missing linked conversation")?;
            let automatic_prompt = if !matches!(command, "capture" | "capture-stage") {
                let preparation = stored_result(&connection, job.id, "preparation")?.ok_or("Missing saved preparation")?;
                Some(preparation.get("prompt").and_then(Value::as_str).filter(|prompt| !prompt.is_empty()).ok_or("Missing saved prompt")?.to_owned())
            } else {
                None
            };
            let storage = gpt::data_directory()?.join("candidates");
            std::fs::create_dir_all(&storage)?;
            let directory = tempfile::Builder::new().prefix(&format!("job-{}-", job.id)).tempdir_in(storage)?;
            if automatic_prompt.is_some() {
                println!("Esperando una imagen verificable en la conversación vinculada.");
            } else {
                println!("Usa la descarga de la imagen restaurada en la conversación vinculada.");
            }
            let expected_conversation = conversation.clone();
            let stop_after = if matches!(command, "collect-stage" | "capture-stage") { gpt::StopAfter::Capture } else { gpt::StopAfter::Close };
            gpt::capture(crate::capture::Capture {
                conversation, directory,
                automatic_prompt,
                progress: std::rc::Rc::new(std::cell::Cell::new(crate::capture::Progress::Waiting)),
                record: Box::new(move |path, sha256| {
                    let path = path.to_str().ok_or("Candidate path must be valid Unicode")?;
                    ensure_updated(connection.execute(
                        "INSERT INTO restoration_captures (job_id, path, sha256)
                         SELECT id, ?2, ?3 FROM restoration_jobs
                         WHERE id = ?1 AND state = 'AwaitingCandidate' AND conversation = ?4",
                        params![job.id, path, sha256, expected_conversation],
                    )?)
                }),
            }, stop_after)
        }
        ("attach-result" | "finish-captured", [id, rest @ ..]) => {
            let job = load(&connection, job_id(id)?)?;
            if job.state != "AwaitingCandidate" {
                return Err("El trabajo debe estar esperando un resultado".into());
            }
            match (command, rest) {
                ("attach-result", [candidate]) => {
                    let storage = gpt::data_directory()?.join("candidates");
                    std::fs::create_dir_all(&storage)?;
                    store_manual_result(&connection, &job, Path::new(candidate), &storage)?;
                }
                ("finish-captured", []) => {
                    let captured = captured_candidate(&connection, job.id)?.ok_or("Falta el resultado descargado")?;
                    let path = Path::new(&captured.path).canonicalize()?;
                    finish_result(&connection, &job, &path, Some(&captured.sha256))?;
                }
                _ => return Err("Expected attach-result <id> <image> or finish-captured <id>".into()),
            }
            print(&load(&connection, job.id)?)
        }
        ("export", [id, destination]) => {
            let job = load(&connection, job_id(id)?)?;
            let (candidate, sha256) = job_candidate(&job)?;
            let destination = Path::new(destination);
            if let Err(error) = export_candidate(candidate, sha256, destination) {
                operations::record_copy_failure(&connection, job.id, &error.to_string())?;
                return Err(error);
            }
            operations::record_copy(&connection, job.id, destination)?;
            print(&serde_json::json!({"jobId": job.id, "destination": destination, "sha256": sha256}))
        }
        _ => Err("Usage: --queue add <original> | list | show <id> | run <id> <models> <onnx-dll> | prepare <id> <models> <onnx-dll> | compose <id> | submit <id> | link <id> <url> | open <id> | capture <id> | collect <id> | finish-captured <id> | attach-result <id> <image> | export <id> <destination>".into()),
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Stage {
    Prepare,
    Submit,
    InspectSubmission,
    Collect,
    FinishResult,
    InspectSource,
    Finished,
}

impl Stage {
    fn label(self) -> &'static str {
        match self {
            Self::Prepare => "Preparación",
            Self::Submit => "Envío",
            Self::Collect => "Descarga",
            Self::FinishResult => "Registro del resultado",
            Self::InspectSubmission => "Confirmación del envío",
            Self::InspectSource => "Preparación del original",
            Self::Finished => "Resultado recibido",
        }
    }
}

fn previous_submitted_prompt(connection: &Connection, id: i64) -> rusqlite::Result<Option<String>> {
    connection.query_row(
        "SELECT json_extract(job.preparation, '$.prompt')
         FROM restoration_submissions AS submission
         JOIN restoration_jobs AS job ON job.id = submission.job_id
         WHERE job.id <> ?1 AND job.conversation IS NOT NULL
         ORDER BY submission.reserved_at DESC, job.id DESC LIMIT 1",
        [id],
        |row| row.get::<_, Option<String>>(0),
    ).optional().map(Option::flatten)
}

fn next_stage(connection: &Connection, id: i64) -> Result<Stage, Box<dyn Error>> {
    let job = load(connection, id)?;
    Ok(match job.state.as_str() {
        "Pending" => Stage::Prepare,
        "Prepared" if job.submission_reserved_at.is_some() => Stage::InspectSubmission,
        "Prepared" => Stage::Submit,
        "SourceNeedsReview" => Stage::InspectSource,
        "AwaitingCandidate" if captured_candidate(connection, id)?.is_some() => Stage::FinishResult,
        "AwaitingCandidate" => Stage::Collect,
        "Validated" => Stage::Finished,
        _ => return Err("Unexpected restoration job state".into()),
    })
}

fn run_restoration(
    connection: &Connection,
    id: i64,
    models: &OsStr,
    runtime: &OsStr,
) -> Result<(), Box<dyn Error>> {
    let id_argument = id.to_string();
    let id_arg = OsStr::new(&id_argument);
    let executable = std::env::current_exe()?;
    loop {
        let stage = next_stage(connection, id)?;
        let prep_args = [id_arg, models, runtime];
        let val_args = [id_arg];
        let (command, arguments, quiet): (&str, &[&OsStr], bool) = match stage {
            Stage::Prepare => ("prepare", &prep_args, true),
            Stage::Submit => ("submit-stage", &[id_arg], false),
            Stage::Collect => ("collect-stage", &[id_arg], false),
            Stage::FinishResult => ("finish-captured", &val_args, true),
            Stage::InspectSubmission => {
                operations::record_stage(connection, id, stage.label(), "requiere confirmación")?;
                return Err(format!("Trabajo {id}: abre ChatGPT y usa Verificar y recuperar chat con la URL del envío anterior.").into());
            }
            Stage::InspectSource => {
                operations::record_stage(connection, id, stage.label(), "requiere revisión")?;
                return Err(format!("Trabajo {id}: el análisis de la foto requiere revisión. Consulta --queue show {id}.").into());
            }
            Stage::Finished => {
                return print(&serde_json::json!({"jobId": id, "state": "Completed"}));
            }
        };
        let mut process = Command::new(&executable);
        process.arg("--queue").arg(command).args(arguments);
        if quiet {
            process.stdout(Stdio::null());
        }
        operations::record_stage(connection, id, stage.label(), "inicio")?;
        let status = match process.status() {
            Ok(status) => status,
            Err(error) => {
                operations::record_stage(connection, id, stage.label(), "fallo")?;
                return Err(error.into());
            }
        };
        if !status.success() {
            operations::record_stage(connection, id, stage.label(), "fallo")?;
            return Err(format!("Trabajo {id}: la etapa {stage:?} terminó con {status}.").into());
        }
        if next_stage(connection, id)? == stage {
            operations::record_stage(connection, id, stage.label(), "pendiente")?;
            eprintln!(
                "Trabajo {id}: la etapa {stage:?} quedó pendiente. Puedes volver a ejecutar el comando cuando estés listo."
            );
            return Ok(());
        }
        operations::record_stage(connection, id, stage.label(), "fin")?;
    }
}

fn reserve_submission(connection: &Connection, id: i64) -> Result<(), Box<dyn Error>> {
    let inserted = connection.execute(
        "INSERT INTO restoration_submissions(job_id)
         SELECT id FROM restoration_jobs WHERE id = ?1 AND state = 'Prepared'
         ON CONFLICT(job_id) DO NOTHING",
        [id],
    )?;
    if inserted != 1 {
        return Err("The job can no longer send a new ChatGPT request".into());
    }
    Ok(())
}

fn link_conversation(connection: &Connection, id: i64, url: &str) -> Result<(), Box<dyn Error>> {
    ensure_updated(connection.execute(
        "UPDATE restoration_jobs SET state = 'AwaitingCandidate', conversation = ?2
         WHERE id = ?1 AND (state = 'Prepared' OR (state = 'AwaitingCandidate' AND conversation = ?2))",
        params![id, url],
    )?)
}

fn open(path: &Path) -> rusqlite::Result<Connection> {
    let connection = Connection::open(path)?;
    connection.busy_timeout(Duration::from_secs(5))?;
    connection.pragma_update(None, "foreign_keys", true)?;
    connection.execute_batch(
        "CREATE TABLE IF NOT EXISTS restoration_jobs (
            id INTEGER PRIMARY KEY,
            original TEXT NOT NULL,
            source_sha256 TEXT NOT NULL,
            state TEXT NOT NULL DEFAULT 'Pending'
              CHECK(state IN ('Pending', 'Prepared', 'SourceNeedsReview', 'AwaitingCandidate', 'Validated')),
            preparation TEXT,
            conversation TEXT UNIQUE,
            candidate TEXT,
            candidate_sha256 TEXT,
            validation TEXT
        );
        CREATE TABLE IF NOT EXISTS restoration_captures (
            job_id INTEGER PRIMARY KEY REFERENCES restoration_jobs(id),
            path TEXT NOT NULL,
            sha256 TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS restoration_submissions (
            job_id INTEGER PRIMARY KEY REFERENCES restoration_jobs(id),
            reserved_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
        );
        CREATE INDEX IF NOT EXISTS restoration_jobs_source ON restoration_jobs(original, source_sha256);",
    )?;
    operations::initialize(&connection)?;
    Ok(connection)
}

#[derive(Serialize)]
struct CapturedCandidate {
    path: String,
    sha256: String,
}

fn captured_candidate(
    connection: &Connection,
    id: i64,
) -> rusqlite::Result<Option<CapturedCandidate>> {
    connection
        .query_row(
            "SELECT path, sha256 FROM restoration_captures WHERE job_id = ?1",
            [id],
            |row| {
                Ok(CapturedCandidate {
                    path: row.get(0)?,
                    sha256: row.get(1)?,
                })
            },
        )
        .optional()
}

fn finish_result(connection: &Connection, job: &Job, path: &Path, expected_hash: Option<&str>) -> Result<(), Box<dyn Error>> {
    let (sha256, _) = crate::capture::verify_image(path)?;
    if expected_hash.is_some_and(|expected| expected != sha256) {
        return Err("El archivo cambió después de la descarga".into());
    }
    register_result(connection, job, path, &sha256)
}

fn store_manual_result(
    connection: &Connection,
    job: &Job,
    source: &Path,
    storage: &Path,
) -> Result<(), Box<dyn Error>> {
    let file = File::open(source)?;
    if !file.metadata()?.is_file() {
        return Err("Selecciona un archivo de imagen".into());
    }
    let directory = tempfile::tempdir_in(storage)?;
    let incoming = directory.path().join("incoming");
    let mut output = File::create_new(&incoming)?;
    io::copy(&mut file.take(crate::capture::MAX_BYTES + 1), &mut output)?;
    output.sync_all()?;
    drop(output);
    let (hash, extension) = crate::capture::verify_image(&incoming)?;
    let path = directory.path().join(format!("candidate.{extension}"));
    std::fs::rename(incoming, &path)?;
    register_result(connection, job, &path, &hash)?;
    let _ = directory.keep();
    Ok(())
}

fn register_result(connection: &Connection, job: &Job, path: &Path, sha256: &str) -> Result<(), Box<dyn Error>> {
    let path = path.to_str().ok_or("Ruta de imagen no válida")?;
    ensure_updated(connection.execute(
        "UPDATE restoration_jobs SET state = 'Validated', candidate = ?2, candidate_sha256 = ?3
         WHERE id = ?1 AND state = 'AwaitingCandidate'",
        params![job.id, path, sha256],
    )?)?;
    Ok(())
}

fn job_candidate(job: &Job) -> Result<(&Path, &str), Box<dyn Error>> {
    match (
        job.state.as_str(),
        job.candidate.as_deref(),
        job.candidate_sha256.as_deref(),
    ) {
        ("Validated", Some(path), Some(sha256)) => Ok((Path::new(path), sha256)),
        _ => Err("El trabajo todavía no tiene un resultado".into()),
    }
}

fn export_candidate(
    candidate: &Path,
    sha256: &str,
    destination: &Path,
) -> Result<(), Box<dyn Error>> {
    let parent = destination
        .parent()
        .filter(|path| !path.as_os_str().is_empty())
        .unwrap_or(Path::new("."));
    if destination.file_name().is_none() {
        return Err("Expected a destination filename".into());
    }
    let mut output = tempfile::NamedTempFile::new_in(parent)?;
    io::copy(&mut File::open(candidate)?, output.as_file_mut())?;
    output.as_file().sync_all()?;
    if restoration::hash(output.path())? != sha256 {
        return Err("El resultado cambió desde que fue registrado".into());
    }
    output.persist_noclobber(destination)?;
    Ok(())
}

fn job_id(value: &OsString) -> Result<i64, Box<dyn Error>> {
    Ok(value.to_str().ok_or("Invalid job ID")?.parse()?)
}

fn load(connection: &Connection, id: i64) -> rusqlite::Result<Job> {
    connection.query_row(
        &format!("SELECT {JOB_COLUMNS} FROM restoration_jobs WHERE id = ?1"),
        [id],
        read_row,
    )
}

fn read_row(row: &rusqlite::Row<'_>) -> rusqlite::Result<Job> {
    Ok(Job {
        id: row.get(0)?,
        original: row.get(1)?,
        source_sha256: row.get(2)?,
        state: row.get(3)?,
        conversation: row.get(4)?,
        candidate: row.get(5)?,
        candidate_sha256: row.get(6)?,
        submission_reserved_at: row.get(7)?,
        captured_path: row.get(8)?,
        captured_sha256: row.get(9)?,
        postponed: row.get(10)?,
        copy_error: row.get(11)?,
    })
}

fn stored_result(
    connection: &Connection,
    id: i64,
    result: &str,
) -> Result<Option<Value>, Box<dyn Error>> {
    let query = match result {
        "preparation" => "SELECT preparation FROM restoration_jobs WHERE id = ?1",
        _ => "SELECT validation FROM restoration_jobs WHERE id = ?1",
    };
    let stored = connection
        .query_row(query, [id], |row| row.get::<_, Option<String>>(0))
        .optional()?
        .flatten();
    Ok(stored.map(|json| serde_json::from_str(&json)).transpose()?)
}

fn ensure_updated(count: usize) -> Result<(), Box<dyn Error>> {
    if count == 1 {
        Ok(())
    } else {
        Err("The job is missing or is no longer in the expected state".into())
    }
}

fn print(value: &impl Serialize) -> Result<(), Box<dyn Error>> {
    println!("{}", serde_json::to_string_pretty(value)?);
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_received_image_can_be_saved_and_retried_without_approval() -> Result<(), Box<dyn Error>> {
        let directory = tempfile::tempdir()?;
        let connection = open(&directory.path().join("queue.sqlite3"))?;
        let incoming = directory.path().join("download.jpg");
        std::fs::write(&incoming, crate::IMAGE)?;
        let source_hash = restoration::hash(&incoming)?;
        connection.execute(
            "INSERT INTO restoration_jobs (id, original, source_sha256, state)
             VALUES (1, 'original.png', ?1, 'AwaitingCandidate')",
            [&source_hash],
        )?;
        let pending = load(&connection, 1)?;
        assert!(finish_result(&connection, &pending, &incoming, Some("wrong hash")).is_err());
        assert!(job_candidate(&pending).is_err());
        store_manual_result(&connection, &pending, &incoming, directory.path())?;
        std::fs::remove_file(incoming)?;
        let received = load(&connection, 1)?;
        assert!(received.completed());
        let (path, hash) = job_candidate(&received)?;
        assert_eq!(path.extension().and_then(OsStr::to_str), Some("png"));
        let destination = directory.path().join("export.png");
        export_candidate(path, hash, &destination)?;
        assert_eq!(std::fs::read(&destination)?, crate::IMAGE);
        assert!(export_candidate(path, hash, &destination).is_err());
        let next = load(&connection, retry_job(&connection, 1)?)?;
        assert_eq!(next.original, received.original);
        assert_eq!(next.source_sha256, received.source_sha256);
        assert_eq!(next.state, "Pending");
        assert!(next.conversation.is_none() && next.candidate.is_none());
        assert!(load(&connection, 1)?.completed());
        Ok(())
    }

    #[test]
    fn a_reserved_submission_cannot_be_reserved_after_restart() -> Result<(), Box<dyn Error>> {
        let temporary = tempfile::tempdir()?;
        let database = temporary.path().join("queue.sqlite3");
        let first = open(&database)?;
        first.execute(
            "INSERT INTO restoration_jobs(id, original, source_sha256) VALUES (1, 'original.png', 'hash')",
            [],
        )?;
        assert_eq!(next_stage(&first, 1)?, Stage::Prepare);
        assert!(reserve_submission(&first, 1).is_err());
        first.execute(
            "UPDATE restoration_jobs SET state = 'Prepared' WHERE id = 1",
            [],
        )?;
        assert_eq!(next_stage(&first, 1)?, Stage::Submit);
        reserve_submission(&first, 1)?;
        drop(first);
        let reopened = open(&database)?;
        let job = load(&reopened, 1)?;
        assert!(job.submission_reserved_at.is_some());
        assert_eq!(next_stage(&reopened, 1)?, Stage::InspectSubmission);
        assert!(reserve_submission(&reopened, 1).is_err());
        let url = "https://chatgpt.com/c/01234567-89ab-cdef-0123-456789abcdef";
        link_conversation(&reopened, 1, url)?;
        assert_eq!(load(&reopened, 1)?.conversation.as_deref(), Some(url));
        assert!(reserve_submission(&reopened, 1).is_err());
        assert_eq!(next_stage(&reopened, 1)?, Stage::Collect);
        reopened.execute("INSERT INTO restoration_captures(job_id, path, sha256) VALUES (1, 'candidate.png', 'captured')", [])?;
        assert_eq!(next_stage(&reopened, 1)?, Stage::FinishResult);
        reopened.execute(
            "UPDATE restoration_jobs SET state = 'Validated' WHERE id = 1",
            [],
        )?;
        assert_eq!(next_stage(&reopened, 1)?, Stage::Finished);
        Ok(())
    }
}
