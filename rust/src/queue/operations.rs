use std::{error::Error, fs, path::Path};

use rusqlite::{Connection, OptionalExtension, params};

use super::{gpt, open, restoration};

pub(super) fn initialize(db: &Connection) -> rusqlite::Result<()> {
    db.execute_batch(
        "CREATE TABLE IF NOT EXISTS postponed_jobs (
             job_id INTEGER PRIMARY KEY REFERENCES restoration_jobs(id)
         );
         CREATE TABLE IF NOT EXISTS result_copies (
             job_id INTEGER PRIMARY KEY REFERENCES restoration_jobs(id),
             destination TEXT,
             last_error TEXT
         );
         CREATE TABLE IF NOT EXISTS job_stage_log (
             id INTEGER PRIMARY KEY,
             job_id INTEGER NOT NULL REFERENCES restoration_jobs(id),
             timestamp TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
             stage TEXT NOT NULL,
             outcome TEXT NOT NULL
         );
         CREATE INDEX IF NOT EXISTS job_stage_log_job ON job_stage_log(job_id, id);",
    )
}

fn database() -> Result<Connection, Box<dyn Error>> {
    Ok(open(
        &gpt::data_directory()?.join("restoration-queue.sqlite3"),
    )?)
}

pub(crate) fn postpone(id: i64, value: bool) -> Result<(), Box<dyn Error>> {
    let db = database()?;
    if value {
        db.execute("INSERT OR IGNORE INTO postponed_jobs VALUES (?1)", [id])?;
    } else {
        db.execute("DELETE FROM postponed_jobs WHERE job_id = ?1", [id])?;
    }
    Ok(())
}

pub(super) fn record_copy(db: &Connection, id: i64, path: &Path) -> Result<(), Box<dyn Error>> {
    let path = path.canonicalize()?;
    let path = path.to_str().ok_or("Ruta de salida incompatible")?;
    db.execute(
        "INSERT INTO result_copies VALUES (?1, ?2, NULL)
         ON CONFLICT(job_id) DO UPDATE SET destination=excluded.destination,last_error=NULL",
        params![id, path],
    )?;
    Ok(())
}

pub(super) fn record_copy_failure(db: &Connection, id: i64, reason: &str) -> rusqlite::Result<()> {
    db.execute(
        "INSERT INTO result_copies VALUES (?1, NULL, ?2)
         ON CONFLICT(job_id) DO UPDATE SET last_error=excluded.last_error",
        params![id, reason],
    )?;
    Ok(())
}

pub(super) fn record_stage(
    db: &Connection,
    id: i64,
    stage: &str,
    outcome: &str,
) -> rusqlite::Result<()> {
    db.execute(
        "INSERT INTO job_stage_log(job_id, stage, outcome) VALUES (?1, ?2, ?3)",
        params![id, stage, outcome],
    )?;
    db.execute(
        "DELETE FROM job_stage_log WHERE id <= (SELECT max(id)-1000 FROM job_stage_log)",
        [],
    )?;
    Ok(())
}

pub(crate) fn recent_stages(id: i64) -> Result<Vec<String>, Box<dyn Error>> {
    let db = database()?;
    let mut statement = db.prepare(
        "SELECT timestamp, stage, outcome FROM job_stage_log WHERE job_id=?1 ORDER BY id DESC LIMIT 12",
    )?;
    Ok(statement
        .query_map([id], |row| {
            Ok(format!(
                "{} UTC · {} · {}",
                row.get::<_, String>(0)?,
                row.get::<_, String>(1)?,
                row.get::<_, String>(2)?
            ))
        })?
        .collect::<rusqlite::Result<_>>()?)
}

pub(crate) fn inventory() -> Result<(usize, u64), Box<dyn Error>> {
    let directory = gpt::data_directory()?.join("candidates");
    if !directory.is_dir() {
        return Ok((0, 0));
    }
    let mut count = 0;
    let mut bytes = 0;
    for child in fs::read_dir(directory)? {
        let child = child?;
        if child.file_type()?.is_dir() {
            for file in fs::read_dir(child.path())? {
                let file = file?;
                if file.file_type()?.is_file() {
                    count += 1;
                    bytes += file.metadata()?.len();
                }
            }
        }
    }
    Ok((count, bytes))
}

pub(crate) fn release_internal_copy(id: i64) -> Result<(), Box<dyn Error>> {
    let root = gpt::data_directory()?;
    let mut db = database()?;
    let result: Option<(String, String, String)> = db
        .query_row(
            "SELECT j.candidate, j.candidate_sha256, c.destination
         FROM restoration_jobs j JOIN result_copies c ON c.job_id = j.id
         WHERE j.id=?1 AND j.state='Validated' AND c.destination IS NOT NULL",
            [id],
            |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?)),
        )
        .optional()?;
    let (candidate, hash, backup) =
        result.ok_or("Guarda una copia del resultado antes de liberar espacio")?;
    let cached = Path::new(&candidate).canonicalize()?;
    let backup_path = Path::new(&backup).canonicalize()?;
    let data = root.canonicalize()?;
    let managed = root.join("candidates").canonicalize()?;
    let relative = cached.strip_prefix(&managed)?;
    if !managed.starts_with(&data)
        || relative.components().count() != 2
        || !matches!(
            cached.file_name().and_then(|name| name.to_str()),
            Some("candidate.png" | "candidate.jpg" | "candidate.webp")
        )
        || backup_path.starts_with(&data)
        || cached == backup_path
    {
        return Err("El resultado y su respaldo deben estar en ubicaciones independientes".into());
    }
    if restoration::hash(&cached)? != hash || restoration::hash(&backup_path)? != hash {
        return Err("La copia de respaldo tiene que coincidir con el resultado".into());
    }
    let transaction = db.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
    let shared: bool = transaction.query_row(
        "SELECT EXISTS(SELECT 1 FROM restoration_jobs WHERE original IN (?1, ?3) OR (id<>?2 AND candidate IN (?1, ?3)))
         OR EXISTS(SELECT 1 FROM restoration_captures WHERE job_id<>?2 AND path IN (?1, ?3))",
        params![candidate, id, cached.to_str()], |row| row.get(0),
    )?;
    if shared {
        return Err("Otro trabajo utiliza el archivo interno".into());
    }
    let updated = transaction.execute(
        "UPDATE restoration_jobs SET candidate=?2 WHERE id=?1 AND candidate=?3 AND candidate_sha256=?4",
        params![id, backup, candidate, hash],
    )?;
    super::ensure_updated(updated)?;
    transaction.execute(
        "UPDATE restoration_captures SET path=?2 WHERE job_id=?1 AND path=?3 AND sha256=?4",
        params![id, backup, candidate, hash],
    )?;
    transaction.commit()?;
    fs::remove_file(cached)?;
    Ok(())
}
