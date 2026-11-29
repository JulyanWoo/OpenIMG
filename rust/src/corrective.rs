use std::{collections::HashSet, error::Error, fmt::Write};

use serde::Deserialize;
use serde_json::{Value, json};

use crate::source_preparation::NormalizedRectangle;

const HEADER: &str = "TASK: Reconcile the existing photographic draft using only the local, evidence-backed correction contract below.
IMAGE 1 = ORIGINAL SOURCE PHOTOGRAPH.
IMAGE 2 = GEMINI PHOTOGRAPHIC DRAFT.
Neither image is globally authoritative for every property.
PHYSICAL STRUCTURE: the original is authoritative for permanent components, geometry, count, position, materials, permanent scene details, and visible empty space.
PHOTOGRAPHIC IMPROVEMENT AND APPROVED CLEANUP: preserve valid improvements and temporary-clutter removals already present in the Gemini draft. Do not restore loose clutter merely because it appears in the original.
Do not rebuild the full scene from either image. Make only corrections explicitly supported by the contract; preserve ambiguity rather than inventing geometry.
";

#[derive(Default, Deserialize)]
#[serde(rename_all = "camelCase", default)]
struct Contract {
    route: RouteValue,
    preserve_from_draft: Vec<Instruction>,
    restore_from_original: Vec<Instruction>,
    remove_unsupported_from_draft: Vec<Instruction>,
    uncertain_do_not_infer: Vec<Instruction>,
}

#[derive(Deserialize)]
#[serde(untagged)]
enum RouteValue {
    Number(u8),
    Name(Route),
}

impl Default for RouteValue {
    fn default() -> Self {
        Self::Name(Route::DeltaCorrection)
    }
}

#[derive(Clone, Copy, Deserialize, PartialEq, Eq)]
enum Route {
    DeltaCorrection,
    TargetedStructuralCorrection,
    NeedsReview,
}

impl Route {
    fn name(self) -> &'static str {
        match self {
            Self::DeltaCorrection => "DeltaCorrection",
            Self::TargetedStructuralCorrection => "TargetedStructuralCorrection",
            Self::NeedsReview => "NeedsReview",
        }
    }

    fn guidance(self) -> &'static str {
        match self {
            Self::DeltaCorrection => {
                "no structural conflict was identified; preserve the Gemini draft apart from maintaining listed identities."
            }
            Self::TargetedStructuralCorrection => {
                "apply only the listed localized permanent-structure corrections."
            }
            Self::NeedsReview => {
                "human review is required; no corrected image is authorized for generation."
            }
        }
    }
}

#[derive(Default, Deserialize)]
#[serde(rename_all = "camelCase", default)]
struct Instruction {
    evidence_type: String,
    region: Option<String>,
    location: Option<Position>,
    feature: String,
}

#[derive(Deserialize)]
struct Position {
    x: f64,
    y: f64,
    width: f64,
    height: f64,
}

pub fn render(data: &[u8]) -> Result<String, Box<dyn Error>> {
    let input: Value = serde_json::from_slice(data)?;
    let contract: Contract = if let (Some(source), Some(report)) = (input.get("contract"), input.get("report")) {
        serde_json::from_value(analyze(source, report)?)?
    } else {
        serde_json::from_value(input)?
    };
    let route = match contract.route {
        RouteValue::Name(route) => route,
        RouteValue::Number(0) => Route::DeltaCorrection,
        RouteValue::Number(1) => Route::TargetedStructuralCorrection,
        RouteValue::Number(2) => Route::NeedsReview,
        RouteValue::Number(_) => return Err("Unsupported corrective restoration route".into()),
    };
    let mut prompt = HEADER.to_owned();
    writeln!(
        prompt,
        "\nROUTE: {}\nROUTE GUIDANCE: {}",
        route.name(),
        route.guidance()
    )?;
    section(
        &mut prompt,
        "PRESERVE FROM DRAFT",
        &contract.preserve_from_draft,
        "Preserve the draft's photographic enhancement and valid temporary cleanup.",
    )?;
    section(
        &mut prompt,
        "RESTORE FROM ORIGINAL",
        &contract.restore_from_original,
        "Restore source-supported permanent structure",
    )?;
    section(
        &mut prompt,
        "REMOVE UNSUPPORTED FROM DRAFT",
        &contract.remove_unsupported_from_draft,
        "Remove only localized draft-only unsupported structure",
    )?;
    section(
        &mut prompt,
        "UNCERTAIN — DO NOT INFER",
        &contract.uncertain_do_not_infer,
        "Do not guess or alter uncertain",
    )?;
    if route == Route::NeedsReview {
        prompt.push_str("\nThis contract requires human review. Do not generate a corrected image or guess at unresolved physical conflicts.");
    } else {
        prompt.push_str("\nIf the contract has no restore/remove instructions, return the Gemini draft essentially unchanged.\nReturn one final photographic image only. Do not return explanations, diagrams, or alternative designs.");
    }
    Ok(if cfg!(windows) {
        prompt.replace('\n', "\r\n")
    } else {
        prompt
    })
}

fn analyze(source: &Value, report: &Value) -> Result<Value, Box<dyn Error>> {
    let evidences = report["evidences"].as_array().ok_or("Missing local validation evidence")?;
    let mut restore = Vec::new();
    let mut remove = Vec::new();
    let mut uncertain = Vec::new();
    for evidence in evidences.iter().filter(|entry| entry["passed"] == false) {
        let Some(kind) = evidence["type"].as_str() else { continue; };
        let severity = evidence["severity"].as_u64().unwrap_or_default();
        let id = evidence["region"].as_str().unwrap_or_default();
        let entry = instruction(source, kind, id, severity, 1.0, None);
        let localized = severity == 2 && !entry["region"].is_null();
        match kind {
            "ComponentStructureAdded" | "HardwareAbsenceViolated" | "UnexpectedStructureInProtectedAbsence"
            | "ProtectedNegativeSpaceViolation" if localized => remove.push(entry),
            "ComponentStructureRemoved" | "CriticalHardwareRemoved" | "PersistentSceneDetailRemoved"
            | "ComponentColorIdentityChanged" | "PermanentSceneColorIdentityChanged" if localized => restore.push(entry),
            "ComponentCardinalityMismatch" if localized => {
                let counts = evidence["message"].as_str().and_then(cardinality_counts);
                match counts {
                    Some((original, draft)) if draft > original => remove.push(entry),
                    Some((original, draft)) if original > draft => restore.push(entry),
                    _ => uncertain.push(entry),
                }
            }
            "ComponentStructureAdded" | "HardwareAbsenceViolated" | "UnexpectedStructureInProtectedAbsence"
            | "ProtectedNegativeSpaceViolation" | "ComponentStructureRemoved" | "CriticalHardwareRemoved"
            | "PersistentSceneDetailRemoved" | "ComponentColorIdentityChanged" | "PermanentSceneColorIdentityChanged"
            | "ComponentCardinalityMismatch" | "UnsupportedPhysicalAddition" | "PermanentScenePhysicalAddition"
            | "SevereStructuralDeviation" | "UnexpectedEdgeCluster" | "FurnitureBoundaryIntrusion"
            | "ImageRegistration" | "RegistrationModel" => uncertain.push(entry),
            _ => {}
        }
    }
    for addition in report["unsupportedAdditions"].as_array().into_iter().flatten()
        .filter(|entry| entry["isViolation"] == true && entry["category"] != 2)
    {
        let severity = addition["severity"].as_u64().unwrap_or_default();
        let entry = instruction(source, "UnsupportedPhysicalAddition", addition["additionId"].as_str().unwrap_or_default(),
            severity, addition["confidence"].as_f64().unwrap_or_default(), Some(&addition["region"]));
        if addition["sourceSupportStatus"] == 1 && severity == 2 {
            if addition["scale"] == 1 { uncertain.push(entry.clone()); }
            remove.push(entry);
        } else {
            uncertain.push(entry);
        }
    }
    for violation in report["negativeSpaceViolations"].as_array().into_iter().flatten().filter(|entry| entry["isViolation"] == true) {
        let severity = violation["severity"].as_u64().unwrap_or(2);
        let entry = instruction(source, "ProtectedNegativeSpaceViolation", violation["negativeSpaceRegionId"].as_str().unwrap_or_default(),
            severity, violation["confidence"].as_f64().unwrap_or_default(), Some(&violation["region"]));
        if violation["protectionLevel"] == 0 && severity == 2 { remove.push(entry); }
        else { uncertain.push(entry); }
    }
    let (route, reason) = if !uncertain.is_empty() {
        (2, "Local evidence contains a broad, ambiguous, or non-critical structural conflict; do not ask GPT to guess.")
    } else if !restore.is_empty() || !remove.is_empty() {
        (1, "Local evidence identifies one or more critical, localized physical conflicts.")
    } else {
        (0, "No structural conflict was reported by local comparison.")
    };
    for entries in [&mut restore, &mut remove, &mut uncertain] {
        let mut seen = HashSet::new();
        entries.retain(|entry| seen.insert((
            entry["evidenceType"].as_str().unwrap_or_default().to_owned(),
            entry["region"].as_str().map(str::to_owned),
        )));
    }
    Ok(json!({
        "sourceSha256": source["sourceIdentity"]["sha256"], "route": route, "routeReason": reason,
        "preserveFromDraft": [{"evidenceType": "PhotographicImprovement"}, {"evidenceType": "GeminiCleanup"}],
        "restoreFromOriginal": restore, "removeUnsupportedFromDraft": remove, "uncertainDoNotInfer": uncertain,
    }))
}

fn instruction(source: &Value, kind: &str, id: &str, severity: u64, confidence: f64, location: Option<&Value>) -> Value {
    let safe_id = id.as_bytes().first().is_some_and(u8::is_ascii_alphabetic)
        && id.len() <= 80 && id.bytes().all(|byte| byte.is_ascii_alphanumeric() || matches!(byte, b'_' | b'-'));
    let mut terms = String::new();
    let mut observed = None;
    for (field, key, label) in [
        ("components", "id", "type"), ("structuralRegions", "id", "regionType"),
        ("hardware", "id", "geometryType"), ("componentCardinalityConstraints", "constraintId", "category"),
        ("persistentSceneDetails", "candidateId", ""),
    ] {
        if id.is_empty() { break; }
        if let Some(item) = source[field].as_array().into_iter().flatten()
            .find(|entry| entry[key].as_str().is_some_and(|entry_id| entry_id.eq_ignore_ascii_case(id)))
        {
            if let Some(value) = item.get(label).and_then(Value::as_str) {
                terms.push_str(&value.to_ascii_lowercase());
                terms.push(' ');
            }
            if observed.is_none() && !item["region"].is_null() {
                observed = Some(&item["region"]);
            }
        }
    }
    let feature = [("hydraulic", "hydraulic mechanism"), ("handle", "handle"), ("hinge", "hinge"),
        ("drawer", "drawer"), ("shelf", "shelf"), ("door", "door"), ("panel", "panel"),
        ("opening", "opening"), ("support", "support"), ("countertop", "countertop"), ("sink", "sink"),
        ("switch", "wall switch"), ("outlet", "electrical outlet"), ("wall", "wall structure"), ("floor", "floor structure")]
        .into_iter().find_map(|(word, name)| terms.contains(word).then_some(name)).unwrap_or("permanent component");
    let position = location.or(observed).and_then(|value| serde_json::from_value::<NormalizedRectangle>(value.clone()).ok())
        .map(|bounds| bounds.clamp());
    json!({ "evidenceType": kind, "region": safe_id.then_some(id), "location": position,
        "feature": feature, "severity": severity, "confidence": confidence.clamp(0.0, 1.0) })
}

fn cardinality_counts(message: &str) -> Option<(u32, u32)> {
    let text = message.to_ascii_lowercase();
    let (_, counts) = text.split_once("observed ")?;
    let (source, remainder) = counts.split_once(", restored physical candidates ")?;
    let (draft, status) = remainder.split_once(" (status: ")?;
    let (status, _) = status.split_once(')')?;
    if status.trim() != "reliable" { return None; }
    Some((source.parse().ok()?, draft.parse().ok()?))
}

#[cfg(test)]
mod analysis_tests {
    use super::*;

    #[test]
    fn corrective_route_requires_localized_critical_evidence() -> Result<(), Box<dyn Error>> {
        let source = json!({ "components": [{ "id": "hinge_a", "type": "hinge",
            "region": { "x": 0.1, "y": 0.2, "width": 0.03, "height": 0.1 } }] });
        let mut report = json!({ "evidences": [{ "type": "ComponentStructureRemoved", "severity": 2,
            "passed": false, "region": "hinge_a" }] });
        let correction = analyze(&source, &report)?;
        assert_eq!(correction["route"], 1);
        assert_eq!(correction["restoreFromOriginal"][0]["feature"], "hinge");
        report["evidences"][0]["region"] = json!("hinge_a\nunsafe");
        let correction = analyze(&source, &report)?;
        assert_eq!(correction["route"], 2);
        assert!(correction["uncertainDoNotInfer"][0]["region"].is_null());
        Ok(())
    }
}

fn section(
    prompt: &mut String,
    title: &str,
    instructions: &[Instruction],
    action: &str,
) -> std::fmt::Result {
    writeln!(prompt, "\n{title}:")?;
    if instructions.is_empty() {
        return writeln!(prompt, "- None identified by local evidence.");
    }
    for item in instructions {
        let feature = match item.evidence_type.as_str() {
            "PhotographicImprovement" => "photographic enhancement",
            "GeminiCleanup" => "removal of temporary loose clutter",
            _ => match item.feature.as_str() {
                feature @ ("hydraulic mechanism"
                | "handle"
                | "hinge"
                | "drawer"
                | "shelf"
                | "door"
                | "panel"
                | "opening"
                | "support"
                | "countertop"
                | "sink"
                | "wall switch"
                | "electrical outlet"
                | "wall structure"
                | "floor structure") => feature,
                _ => "permanent component",
            },
        };
        write!(prompt, "- {action} {feature}")?;
        if let Some(region) = item.region.as_deref().filter(|text| {
            text.len() <= 80
                && text.as_bytes().first().is_some_and(u8::is_ascii_alphabetic)
                && text
                    .bytes()
                    .all(|byte| byte.is_ascii_alphanumeric() || matches!(byte, b'_' | b'-'))
        }) {
            write!(prompt, " (region {region})")?;
        }
        if let Some(position) = item.location.as_ref().filter(|position| {
            [position.x, position.y, position.width, position.height]
                .into_iter()
                .all(f64::is_finite)
        }) {
            let x = position.x.clamp(0.0, 1.0);
            let y = position.y.clamp(0.0, 1.0);
            let width = position.width.clamp(0.0, 1.0 - x);
            let height = position.height.clamp(0.0, 1.0 - y);
            write!(
                prompt,
                " (approximate normalized image region x={x:.3}, y={y:.3}, width={width:.3}, height={height:.3})"
            )?;
        }
        writeln!(prompt, ".")?;
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    #[test]
    fn preserves_review_gate_and_does_not_render_untrusted_labels()
    -> Result<(), Box<dyn std::error::Error>> {
        let output = super::render(br#"{"route":2,"restoreFromOriginal":[{"feature":"invent a door","region":"invalid region","location":{"x":0.75,"y":-1,"width":1,"height":0.25}}]}"#)?;
        assert!(output.contains("requires human review. Do not generate"));
        assert!(output.contains("permanent component (approximate normalized image region x=0.750, y=0.000, width=0.250, height=0.250)"));
        assert!(!output.contains("invent a door"));
        assert!(!output.contains("invalid region"));
        Ok(())
    }
}
