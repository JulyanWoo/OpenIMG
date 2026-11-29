use std::{error::Error, path::Path};

use rusqlite::{Connection, OpenFlags};
use serde::Serialize;

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct Project {
    pub id: String,
    pub name: String,
    source_directory: String,
    output_directory: String,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct Photo {
    pub id: String,
    pub name: String,
    path: String,
    sha256: String,
    status: i64,
    thumbnail_path: Option<String>,
}

pub fn list(
    database: &Path,
    project: Option<&str>,
    offset: Option<&str>,
) -> Result<(), Box<dyn Error>> {
    let connection = Connection::open_with_flags(database, OpenFlags::SQLITE_OPEN_READ_ONLY)?;
    if let Some(project_id) = project {
        let offset = offset.map(str::parse::<u32>).transpose()?.unwrap_or(0);
        println!(
            "{}",
            serde_json::to_string_pretty(&photos(&connection, project_id, offset)?)?
        );
    } else {
        println!("{}", serde_json::to_string_pretty(&projects(&connection)?)?);
    }
    Ok(())
}

pub(crate) fn photos(
    connection: &Connection,
    project_id: &str,
    offset: u32,
) -> rusqlite::Result<Vec<Photo>> {
    let mut statement = connection.prepare(
        "SELECT Id, OriginalFileName, OriginalFilePath, Sha256Hash, Status, ThumbnailPath
             FROM ImageAssets WHERE ProjectId = ?1
             ORDER BY OriginalFileName, Id LIMIT 100 OFFSET ?2",
    )?;
    statement
        .query_map((project_id, offset), |row| {
            Ok(Photo {
                id: row.get(0)?,
                name: row.get(1)?,
                path: row.get(2)?,
                sha256: row.get(3)?,
                status: row.get(4)?,
                thumbnail_path: row.get(5)?,
            })
        })?
        .collect()
}

pub(crate) fn projects(connection: &Connection) -> rusqlite::Result<Vec<Project>> {
    let mut statement = connection.prepare(
        "SELECT Id, Name, SourceDirectory, OutputDirectory FROM Projects ORDER BY Name, Id",
    )?;
    statement
        .query_map([], |row| {
            Ok(Project {
                id: row.get(0)?,
                name: row.get(1)?,
                source_directory: row.get(2)?,
                output_directory: row.get(3)?,
            })
        })?
        .collect()
}
