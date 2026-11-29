use std::{
    error::Error,
    ffi::OsString,
    path::Path,
    thread,
    time::{Duration, Instant},
};

use rusqlite::{
    Connection, OpenFlags, Params, Statement,
    backup::{Backup, StepResult},
    types::ValueRef,
};
use serde::Deserialize;
use serde_json::{Map, Value};
use sha2::{Digest, Sha256};

use crate::{gpt, library, review};

const SNAPSHOT: &str = "legacy-history.sqlite3";

pub(crate) struct AttemptSummary {
    pub id: String,
    pub number: i64,
    pub decision: Option<i64>,
    pub has_image: bool,
}

pub(crate) fn database_path() -> Result<std::path::PathBuf, Box<dyn Error>> {
    Ok(gpt::data_directory()?.join(SNAPSHOT))
}

pub(crate) fn projects() -> Result<Vec<library::Project>, Box<dyn Error>> {
    let path = database_path()?;
    if !path.is_file() {
        return Ok(Vec::new());
    }
    Ok(library::projects(&read_only(&path)?)?)
}

pub(crate) fn photos(project: &str, offset: u32) -> Result<Vec<library::Photo>, Box<dyn Error>> {
    Ok(library::photos(
        &read_only(&database_path()?)?,
        project,
        offset,
    )?)
}

pub(crate) fn photo_attempts(photo: &str) -> Result<Vec<AttemptSummary>, Box<dyn Error>> {
    let connection = read_only(&database_path()?)?;
    let mut statement = connection.prepare(
        "SELECT a.Id, a.AttemptNumber, a.FinalDecision, a.GeneratedImagePath, a.GeneratedSha256
         FROM RestorationAttempts a JOIN ProcessingJobs j ON j.Id = a.ProcessingJobId
         WHERE j.ImageAssetId = ?1 ORDER BY a.CreatedAt DESC, a.Id DESC",
    )?;
    Ok(statement
        .query_map([photo], |row| {
            let candidate: Option<String> = row.get(3)?;
            let sha256: Option<String> = row.get(4)?;
            Ok(AttemptSummary {
                id: row.get(0)?,
                number: row.get(1)?,
                decision: row.get(2)?,
                has_image: candidate.is_some_and(|path| !path.is_empty())
                    && sha256.is_some_and(|hash| !hash.is_empty()),
            })
        })?
        .collect::<rusqlite::Result<_>>()?)
}

pub fn run(args: &[OsString]) -> Result<(), Box<dyn Error>> {
    let database = database_path()?;
    let command = args.first().and_then(|value| value.to_str());
    let arguments = args.get(1..).unwrap_or_default();
    match (command, arguments) {
        (Some("import"), [source]) => {
            import(Path::new(source), &database)?;
            print(&serde_json::json!({"archive": database}))
        }
        (Some("projects"), []) => library::list(&database, None, None),
        (Some("photos"), [project]) => library::list(&database, Some(text(project)?), None),
        (Some("photos"), [project, offset]) => library::list(&database, Some(text(project)?), Some(text(offset)?)),
        (Some("jobs"), [photo]) => {
            let connection = read_only(&database)?;
            let mut query = connection.prepare(
                "SELECT * FROM ProcessingJobs WHERE ImageAssetId = ?1 ORDER BY CreatedAt, Id",
            )?;
            print(&rows(&mut query, [text(photo)?])?)
        }
        (Some("attempts"), [job]) => {
            let connection = read_only(&database)?;
            let mut query = connection.prepare(
                "SELECT Id, AttemptNumber, PromptVersion, GeneratedImagePath, GeneratedSha256,
                 FinalDecision, ManualApproval, CreatedAt, CompletedAt
                 FROM RestorationAttempts WHERE ProcessingJobId = ?1 ORDER BY AttemptNumber, Id",
            )?;
            print(&rows(&mut query, [text(job)?])?)
        }
        (Some("attempt" | "open" | "review"), [attempt]) => {
            let connection = read_only(&database)?;
            let attempt = load_attempt(&connection, text(attempt)?)?;
            match command {
                Some("open") => gpt::open(false, Some(&conversation(&attempt)?)),
                Some("review") => {
                    let decision = match attempt.get("FinalDecision").and_then(Value::as_i64) {
                        Some(0) => "Accepted",
                        Some(1) => "Rejected",
                        Some(2) => "NeedsReview",
                        _ => return Err("The archived attempt has no Barrier 3 decision".into()),
                    };
                    review::show(
                        Path::new(field(&attempt, "SourcePath")?), field(&attempt, "SourceSha256")?,
                        Path::new(field(&attempt, "GeneratedImagePath")?), field(&attempt, "GeneratedSha256")?,
                        decision,
                    )
                }
                _ => print(&attempt),
            }
        }
        _ => Err("Usage: --history import <legacy-db> | projects | photos <project-id> [offset] | jobs <photo-id> | attempts <job-id> | attempt <attempt-id> | open <attempt-id> | review <attempt-id>".into()),
    }
}

fn import(source: &Path, archive: &Path) -> Result<(), Box<dyn Error>> {
    if archive.exists() {
        return Err("The history archive already exists".into());
    }
    let source = read_only(source)?;
    let directory = archive
        .parent()
        .ok_or("Missing history archive directory")?;
    let temporary = tempfile::NamedTempFile::new_in(directory)?;
    {
        let mut destination = Connection::open(temporary.path())?;
        let backup = Backup::new(&source, &mut destination)?;
        let deadline = Instant::now() + Duration::from_secs(30);
        loop {
            match backup.step(256)? {
                StepResult::Done => break,
                StepResult::Busy | StepResult::Locked => thread::sleep(Duration::from_millis(100)),
                _ => {}
            }
            if Instant::now() >= deadline {
                return Err("Could not finish the SQLite backup within 30 seconds".into());
            }
        }
        drop(backup);
        let journal: String =
            destination.query_row("PRAGMA journal_mode=DELETE", [], |row| row.get(0))?;
        if journal != "delete" {
            return Err("Could not make the archived database self-contained".into());
        }
        let integrity: String =
            destination.query_row("PRAGMA quick_check", [], |row| row.get(0))?;
        if integrity != "ok" {
            return Err("SQLite integrity check failed on the imported database".into());
        }
        destination.prepare(
            "SELECT a.Id, a.GeneratedImagePath, j.Id, i.Id, p.Id
            FROM RestorationAttempts a JOIN ProcessingJobs j ON a.ProcessingJobId = j.Id
            JOIN ImageAssets i ON j.ImageAssetId = i.Id JOIN Projects p ON i.ProjectId = p.Id",
        )?;
        destination.close().map_err(|(_, error)| error)?;
    }
    temporary.as_file().sync_all()?;
    temporary.persist_noclobber(archive)?;
    Ok(())
}

fn read_only(path: &Path) -> rusqlite::Result<Connection> {
    let connection = Connection::open_with_flags(path, OpenFlags::SQLITE_OPEN_READ_ONLY)?;
    connection.busy_timeout(Duration::from_secs(2))?;
    Ok(connection)
}

fn load_attempt(connection: &Connection, id: &str) -> Result<Map<String, Value>, Box<dyn Error>> {
    let mut query = connection.prepare(
        "SELECT a.*, i.Id AS SourceAssetId, i.OriginalFilePath AS SourcePath, i.Sha256Hash AS SourceSha256
         FROM RestorationAttempts a JOIN ProcessingJobs j ON a.ProcessingJobId = j.Id
         JOIN ImageAssets i ON j.ImageAssetId = i.Id WHERE a.Id = ?1",
    )?;
    rows(&mut query, [id])?
        .pop()
        .ok_or_else(|| "Unknown archived attempt".into())
}

fn rows(
    query: &mut Statement<'_>,
    params: impl Params,
) -> Result<Vec<Map<String, Value>>, Box<dyn Error>> {
    let names: Vec<_> = query.column_names().map(str::to_owned).collect();
    let mut cursor = query.query(params)?;
    let mut result = Vec::new();
    while let Some(row) = cursor.next()? {
        let mut values = Map::new();
        for (index, name) in names.iter().enumerate() {
            let value = match row.get_ref(index)? {
                ValueRef::Null => Value::Null,
                ValueRef::Integer(value) => value.into(),
                ValueRef::Real(value) => value.into(),
                ValueRef::Text(value) => std::str::from_utf8(value)?.into(),
                ValueRef::Blob(_) => {
                    return Err("Unexpected SQLite blob in legacy OpenIMG rows".into());
                }
            };
            values.insert(name.clone(), value);
        }
        result.push(values);
    }
    Ok(result)
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
struct Checkpoint {
    format: String,
    operation_id: String,
    asset_id: String,
    source_sha256: String,
    prompt_sha256: String,
    conversation_path: String,
}

fn conversation(attempt: &Map<String, Value>) -> Result<String, Box<dyn Error>> {
    let checkpoint: Checkpoint = serde_json::from_str(field(attempt, "RawResponse")?)?;
    let prompt_hash = format!(
        "{:x}",
        Sha256::digest(field(attempt, "RestorationPrompt")?.as_bytes())
    );
    if checkpoint.format != "OpenIMG.GptRecovery.v1"
        || checkpoint.operation_id != field(attempt, "ProviderOperationId")?
        || !checkpoint
            .asset_id
            .eq_ignore_ascii_case(field(attempt, "SourceAssetId")?)
        || !checkpoint
            .source_sha256
            .eq_ignore_ascii_case(field(attempt, "SourceSha256")?)
        || !checkpoint.prompt_sha256.eq_ignore_ascii_case(&prompt_hash)
        || !checkpoint.conversation_path.starts_with("/c/")
    {
        return Err("Archived conversation checkpoint does not match its attempt".into());
    }
    gpt::conversation_url(&format!(
        "https://chatgpt.com{}",
        checkpoint.conversation_path
    ))
    .ok_or_else(|| "The archive has no durable ChatGPT conversation URL".into())
}

fn field<'a>(row: &'a Map<String, Value>, key: &str) -> Result<&'a str, Box<dyn Error>> {
    row.get(key)
        .and_then(Value::as_str)
        .filter(|value| !value.is_empty())
        .ok_or_else(|| format!("Missing archived field {key}").into())
}

fn text(value: &OsString) -> Result<&str, Box<dyn Error>> {
    value
        .to_str()
        .ok_or_else(|| "Invalid Unicode argument".into())
}

fn print(value: &impl serde::Serialize) -> Result<(), Box<dyn Error>> {
    println!("{}", serde_json::to_string_pretty(value)?);
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn archives_committed_history_from_an_open_wal_database() -> Result<(), Box<dyn Error>> {
        let temp = tempfile::tempdir()?;
        let original = temp.path().join("openimg.db");
        let archive = temp.path().join(SNAPSHOT);
        let live = Connection::open(&original)?;
        live.execute_batch(
            "PRAGMA journal_mode=WAL;
             PRAGMA wal_autocheckpoint=0;
             CREATE TABLE Projects (Id TEXT PRIMARY KEY);
             CREATE TABLE ImageAssets (Id TEXT PRIMARY KEY, ProjectId TEXT, OriginalFilePath TEXT, Sha256Hash TEXT);
             CREATE TABLE ProcessingJobs (Id TEXT PRIMARY KEY, ImageAssetId TEXT);
             CREATE TABLE RestorationAttempts (Id TEXT PRIMARY KEY, ProcessingJobId TEXT, GeneratedImagePath TEXT, RestorationPrompt TEXT);
             INSERT INTO Projects VALUES ('project-1');
             INSERT INTO ImageAssets VALUES ('photo-1', 'project-1', 'source.png', 'abc');
             INSERT INTO ProcessingJobs VALUES ('job-1', 'photo-1');
             INSERT INTO RestorationAttempts VALUES ('attempt-1', 'job-1', 'result.png', 'keep the details');",
        )?;
        import(&original, &archive)?;
        live.execute(
            "UPDATE RestorationAttempts SET RestorationPrompt = 'newer edit'",
            [],
        )?;
        let copied = read_only(&archive)?;
        let attempt = load_attempt(&copied, "attempt-1")?;
        assert_eq!(field(&attempt, "SourceAssetId")?, "photo-1");
        assert_eq!(field(&attempt, "RestorationPrompt")?, "keep the details");
        assert!(import(&original, &archive).is_err());
        assert!(
            copied
                .execute("DELETE FROM RestorationAttempts", [])
                .is_err()
        );
        Ok(())
    }

    #[test]
    fn conversation_requires_checkpoint_identity_and_prompt_to_match() -> Result<(), Box<dyn Error>>
    {
        let prompt = "preserve visible furniture";
        let prompt_hash = format!("{:X}", Sha256::digest(prompt.as_bytes()));
        let conversation_path = "/c/01234567-89ab-cdef-0123-456789abcdef";
        let checkpoint = serde_json::json!({
            "Format": "OpenIMG.GptRecovery.v1", "OperationId": "operation-1", "AssetId": "photo-1",
            "SourceSha256": "ABC", "PromptSha256": prompt_hash, "ConversationPath": conversation_path,
        });
        let mut attempt = serde_json::json!({
            "ProviderOperationId": "operation-1", "SourceAssetId": "photo-1", "SourceSha256": "abc",
            "RestorationPrompt": prompt, "RawResponse": checkpoint.to_string(),
        })
        .as_object()
        .expect("test attempt object")
        .clone();
        assert_eq!(
            conversation(&attempt)?,
            format!("https://chatgpt.com{conversation_path}")
        );
        attempt.insert("RestorationPrompt".into(), "different prompt".into());
        assert!(conversation(&attempt).is_err());
        Ok(())
    }
}
