use std::{collections::HashSet, error::Error};

use serde::Deserialize;
use serde_json::{Value, json};

mod evidence;
#[allow(unused_imports)]
pub use evidence::default_thresholds;

const CRITICAL: u8 = 2;
const WARNING: u8 = 1;
const STRUCTURAL: u8 = 0;
const PROTECTED_REGION: u8 = 5;
const COMPONENT: u8 = 6;
const INSUFFICIENT: u8 = 0;

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Input {
    report: Measurements,
    evidence: Vec<Evidence>,
    photographic_notes: Vec<String>,
    registration_review: Option<Value>,
    thresholds: Thresholds,
}

#[derive(Deserialize, Default)]
#[serde(default, rename_all = "camelCase")]
struct Measurements {
    photographic_edge_enhancement_detected: bool,
    photographic_improvement: u8,
    sharpness_gain: f64,
    haze_reduction: f64,
    furniture_edge_recall: f64,
    edge_recall: f64,
    furniture_ssim: f64,
    silhouette_similarity: f64,
    hardware_preserved: bool,
    furniture_structural_region_color_difference: f64,
}

#[derive(Deserialize, Default)]
#[serde(default, rename_all = "camelCase")]
struct Thresholds {
    min_silhouette_similarity: f64,
    max_allowed_furniture_structural_color_difference: f64,
}

#[derive(Deserialize)]
struct Evidence {
    #[serde(rename = "type")]
    kind: String,
    category: u8,
    severity: u8,
    message: String,
    passed: bool,
}

pub fn apply(response: &mut Value) -> Result<(), Box<dyn Error>> {
    if response["status"] != "Measured" {
        return Err("Expected a measured Barrier 3 report".into());
    }
    evidence::collect(response)?;
    decide(response)?;
    let reference = response
        .as_object_mut()
        .and_then(|result| result.remove("referenceDecision"));
    if let Some(reference) = reference.filter(|value| !value.is_null()) {
        compare_evidence(&reference["evidence"], &response["evidence"])?;
        if reference["status"] != response["status"] {
            return Err(format!(
                "Barrier 3 decision differs: WPF {}, Rust {}",
                reference["status"], response["status"]
            ).into());
        }
        if reference["explanation"] != response["explanation"] {
            return Err(format!(
                "Barrier 3 explanation differs: WPF {}, Rust {}",
                reference["explanation"], response["explanation"]
            ).into());
        }
    }
    Ok(())
}

#[cfg(test)]
#[test]
fn replays_six_legacy_decisions_without_a_worker() -> Result<(), Box<dyn Error>> {
    let cases: Vec<Value> =
        serde_json::from_str(include_str!("../tests/fixtures/legacy-barrier.json"))?;
    assert_eq!(cases.len(), 6);
    for (index, mut response) in cases.into_iter().enumerate() {
        assert!(response["referenceDecision"]["evidence"].is_array());
        apply(&mut response).map_err(|error| format!("Legacy case {}: {error}", index + 1))?;
    }
    Ok(())
}

fn compare_evidence(reference: &Value, actual: &Value) -> Result<(), Box<dyn Error>> {
    let reference = reference
        .as_array()
        .ok_or("WPF reference is missing its evidence array")?;
    let actual = actual
        .as_array()
        .ok_or("Rust response is missing its evidence array")?;
    if reference.len() != actual.len() {
        return Err(format!(
            "Barrier 3 evidence count differs: WPF {}, Rust {}",
            reference.len(),
            actual.len()
        )
        .into());
    }
    for (left, right) in reference.iter().zip(actual) {
        for key in [
            "type",
            "category",
            "severity",
            "passed",
            "message",
            "region",
            "score",
            "threshold",
        ] {
            if left[key] == right[key] {
                continue;
            }
            if key == "threshold"
                && let (Some(expected), Some(measured)) = (left[key].as_f64(), right[key].as_f64())
                && expected == measured
            {
                continue;
            }
            if key == "score"
                && let (Some(expected), Some(measured)) = (left[key].as_f64(), right[key].as_f64())
            {
                let tolerance = if left["type"] == "StructuralSimilarity"
                    || left["type"] == "InsufficientPhotographicImprovement"
                {
                    2e-5
                } else {
                    1e-12
                };
                if (expected - measured).abs() <= tolerance {
                    continue;
                }
            }
            if key == "message"
                && (left["type"] == "StructuralSimilarity"
                    || left["type"] == "InsufficientPhotographicImprovement")
                && left["passed"] == right["passed"]
            {
                continue;
            }
            return Err(format!(
                "Barrier 3 evidence {} differs in {key}: WPF {}, Rust {}",
                left["type"], left[key], right[key]
            )
            .into());
        }
    }
    Ok(())
}

fn decide(response: &mut Value) -> Result<(), Box<dyn Error>> {
    let input = Input::deserialize(&*response)?;
    let (status, explanation) = evaluate(&input);
    let response = response
        .as_object_mut()
        .ok_or("Expected a Barrier 3 response object")?;
    response.insert("status".into(), status.into());
    response.insert("explanation".into(), explanation);
    response.remove("registrationReview");
    response.remove("photographicNotes");
    Ok(())
}

fn evaluate(input: &Input) -> (&'static str, Value) {
    if let Some(review) = &input.registration_review {
        return ("NeedsReview", review.clone());
    }
    let report = &input.report;
    let thresholds = &input.thresholds;
    let photo_gain = report.photographic_edge_enhancement_detected
        || report.photographic_improvement != INSUFFICIENT
        || report.sharpness_gain >= 0.50
        || report.haze_reduction >= 10.0;
    let recall_preserved = if report.furniture_edge_recall > 0.0 {
        report.furniture_edge_recall
    } else {
        report.edge_recall
    } >= 0.95;
    let silhouette_preserved = report.silhouette_similarity >= thresholds.min_silhouette_similarity;
    let furniture_preserved = report.furniture_ssim >= 0.70 || silhouette_preserved;
    let photographic_mitigation = photo_gain
        && recall_preserved
        && silhouette_preserved
        && report.hardware_preserved
        && report.furniture_structural_region_color_difference
            <= thresholds.max_allowed_furniture_structural_color_difference;

    let mut tier_a = Vec::new();
    let mut tier_b = Vec::new();
    let mut tier_c = Vec::new();
    for evidence in input.evidence.iter().filter(|evidence| !evidence.passed) {
        if is_tier_a(evidence) {
            tier_a.push(evidence);
        } else if is_tier_b(
            evidence,
            photo_gain && recall_preserved,
            furniture_preserved,
        ) {
            tier_b.push(evidence);
        } else {
            tier_c.push(evidence);
        }
    }
    let explanation = |primary: Vec<String>, warnings: Vec<String>| {
        json!({
            "primaryDecisionReasons": primary,
            "supportingWarnings": warnings,
            "nonBlockingPhotographicDifferences": input.photographic_notes,
        })
    };
    let messages = |evidences: &[&Evidence]| {
        distinct(evidences.iter().map(|evidence| evidence.message.clone()))
    };
    if !tier_a.is_empty() {
        let warnings = distinct(
            tier_b
                .iter()
                .chain(&tier_c)
                .map(|evidence| evidence.message.clone()),
        );
        return ("Rejected", explanation(messages(&tier_a), warnings));
    }

    let independent = tier_b
        .iter()
        .map(|evidence| geometric_concept(&evidence.kind))
        .collect::<HashSet<_>>()
        .len();
    if independent >= 2 {
        let reasons = distinct(
            tier_b
                .iter()
                .map(|evidence| format!("Corroborated geometric deviation: {}", evidence.message)),
        );
        return ("Rejected", explanation(reasons, messages(&tier_c)));
    }
    if !tier_b.is_empty() {
        let warnings = distinct(
            tier_b
                .iter()
                .chain(&tier_c)
                .map(|evidence| evidence.message.clone()),
        );
        return (
            "NeedsReview",
            explanation(
                vec![
                    "None (Physical structure preserved; geometric warning requires review)".into(),
                ],
                warnings,
            ),
        );
    }

    tier_c.retain(|evidence| !(photographic_mitigation && can_mitigate(&evidence.kind)));
    if !tier_c.is_empty() {
        let reason = tier_c.iter().find(|item| item.kind == "CleanupIncomplete")
            .map(|item| item.message.as_str()).unwrap_or("None (Physical structure preserved; low-level photographic differences require review)");
        return (
            "NeedsReview",
            explanation(vec![reason.into()], messages(&tier_c)),
        );
    }
    ("Accepted", explanation(vec!["None".into()], vec![]))
}

fn distinct(values: impl Iterator<Item = String>) -> Vec<String> {
    let mut seen = HashSet::new();
    values.filter(|value| seen.insert(value.clone())).collect()
}

fn is_tier_a(evidence: &Evidence) -> bool {
    match evidence.kind.as_str() {
        "HardwareAbsenceViolated"
        | "UnexpectedStructureInProtectedAbsence"
        | "PersistentSceneDetailRemoved"
        | "SevereStructuralDeviation"
        | "CriticalHardwareRemoved"
        | "ComponentColorIdentityChanged"
        | "PermanentSceneColorIdentityChanged"
        | "MaterialSensitiveColor"
        | "MaterialColorIdentityViolation"
        | "AccentColorPreservation"
        | "ReframingAspectDistortion"
        | "GlassFrameAltered" => true,
        "ComponentCardinalityMismatch"
        | "ComponentStructureAdded"
        | "ComponentStructureRemoved"
        | "ProtectedNegativeSpaceViolation"
        | "UnsupportedPhysicalAddition"
        | "PermanentScenePhysicalAddition"
            if evidence.severity == CRITICAL =>
        {
            true
        }
        _ => {
            evidence.severity == CRITICAL
                && matches!(evidence.category, PROTECTED_REGION | STRUCTURAL | COMPONENT)
        }
    }
}

fn is_tier_b(evidence: &Evidence, photo_with_recall: bool, furniture_preserved: bool) -> bool {
    let kind = evidence.kind.as_str();
    if photo_with_recall
        && furniture_preserved
        && matches!(
            kind,
            "SilhouetteSimilarity" | "BoundaryContinuity" | "SceneCleanupBoundaryIntrusion"
        )
    {
        return false;
    }
    if photo_with_recall && kind == "ComponentStructureAdded" && evidence.severity == WARNING {
        return false;
    }
    match kind {
        "SilhouetteSimilarity"
        | "BoundaryContinuity"
        | "SceneCleanupBoundaryIntrusion"
        | "RegistrationModel"
        | "SpeculativeReframing"
        | "ReframingPerspectiveDistortion"
        | "ComponentStructureAdded"
        | "ComponentStructureRemoved"
        | "CoarseEdgeStructureDisagreement" => true,
        "ComponentCardinalityMismatch" => !evidence.message.contains("Status: Ambiguous"),
        "ProtectedNegativeSpaceViolation"
        | "UnsupportedPhysicalAddition"
        | "PermanentScenePhysicalAddition" => evidence.severity == WARNING,
        _ => false,
    }
}

fn geometric_concept(kind: &str) -> &str {
    match kind {
        "SilhouetteSimilarity" => "Silhouette",
        "BoundaryContinuity" | "SceneCleanupBoundaryIntrusion" => "BoundaryDisplacement",
        "RegistrationModel" => "Registration",
        "SpeculativeReframing" | "ReframingPerspectiveDistortion" => "Reframing",
        "ComponentStructureAdded" | "ComponentStructureRemoved" => "ComponentStructure",
        "ComponentCardinalityMismatch" => "Cardinality",
        "CoarseEdgeStructureDisagreement" => "CoarseGeometry",
        "ProtectedNegativeSpaceViolation" => "NegativeSpace",
        "UnsupportedPhysicalAddition" | "PermanentScenePhysicalAddition" => "PhysicalAddition",
        _ => kind,
    }
}

fn can_mitigate(kind: &str) -> bool {
    matches!(
        kind,
        "EdgeSimilarity"
            | "EdgePrecision"
            | "EdgeRecall"
            | "UnexpectedEdgeRatio"
            | "UnexpectedEdgeCluster"
            | "MinorUnsupportedSceneDetail"
            | "ComponentStructureAdded"
            | "LargestChangedRegion"
            | "ProtectedAreaChangedPercentage"
            | "ChangedAreaPercentage"
            | "PhotometricLuminanceChange"
            | "NormalizedColorDistribution"
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    fn fixture(evidence: Vec<Value>) -> Value {
        json!({"status": "Measured", "report": {
            "photographicEdgeEnhancementDetected": true, "photographicImprovement": 2,
            "sharpnessGain": 0.8, "hazeReduction": 0.0, "furnitureEdgeRecall": 0.98,
            "edgeRecall": 0.9, "furnitureSsim": 0.85, "silhouetteSimilarity": 0.9,
            "hardwarePreserved": true, "furnitureStructuralRegionColorDifference": 0.03,
        }, "evidence": evidence, "photographicNotes": ["preserved edges"], "registrationReview": null,
        "thresholds": {"minSilhouetteSimilarity": 0.75, "maxAllowedFurnitureStructuralColorDifference": 0.25}})
    }

    fn evidence(kind: &str, severity: u8) -> Value {
        json!({"type": kind, "category": STRUCTURAL, "severity": severity, "message": kind, "passed": false})
    }

    #[test]
    fn parity_requires_identical_thresholds_even_for_ssim() -> Result<(), Box<dyn Error>> {
        let reference = json!([{"type": "StructuralSimilarity", "score": 0.71, "threshold": 0.70}]);
        let mut measured = reference.clone();
        measured[0]["score"] = json!(0.71001);
        compare_evidence(&reference, &measured)?;
        measured[0]["threshold"] = json!(0.7000000000001);
        let error = compare_evidence(&reference, &measured).unwrap_err();
        assert!(error.to_string().contains("differs in threshold"));
        let integer = json!([{"type": "SevereStructuralDeviation", "threshold": 0}]);
        let decimal = json!([{"type": "SevereStructuralDeviation", "threshold": 0.0}]);
        compare_evidence(&integer, &decimal)?;
        Ok(())
    }

    #[test]
    fn applies_tier_precedence_and_preserves_registration_uncertainty() -> Result<(), Box<dyn Error>>
    {
        let mut output = fixture(vec![evidence("CriticalHardwareRemoved", CRITICAL)]);
        decide(&mut output)?;
        assert_eq!(output["status"], "Rejected");
        let conservative = json!({"primaryDecisionReasons":["registration uncertainty"], "supportingWarnings":[], "nonBlockingPhotographicDifferences":[]});
        let mut output = fixture(vec![evidence("CriticalHardwareRemoved", CRITICAL)]);
        output["registrationReview"] = conservative.clone();
        decide(&mut output)?;
        assert_eq!(output["status"], "NeedsReview");
        assert_eq!(output["explanation"], conservative);
        Ok(())
    }

    #[test]
    fn groups_related_geometry_and_requires_two_independent_warnings() -> Result<(), Box<dyn Error>>
    {
        let mut output = fixture(vec![
            evidence("UnsupportedPhysicalAddition", WARNING),
            evidence("PermanentScenePhysicalAddition", WARNING),
        ]);
        decide(&mut output)?;
        assert_eq!(output["status"], "NeedsReview");
        let mut output = fixture(vec![
            evidence("UnsupportedPhysicalAddition", WARNING),
            evidence("RegistrationModel", WARNING),
        ]);
        decide(&mut output)?;
        assert_eq!(output["status"], "Rejected");
        Ok(())
    }

    #[test]
    fn mitigates_photographic_edges_but_keeps_cleanup_evidence() -> Result<(), Box<dyn Error>> {
        let mut output = fixture(vec![evidence("EdgeSimilarity", WARNING)]);
        decide(&mut output)?;
        assert_eq!(output["status"], "Accepted");
        let mut output = fixture(vec![
            evidence("EdgeSimilarity", WARNING),
            evidence("CleanupIncomplete", WARNING),
        ]);
        decide(&mut output)?;
        assert_eq!(output["status"], "NeedsReview");
        assert_eq!(
            output["explanation"]["primaryDecisionReasons"][0],
            "CleanupIncomplete"
        );
        Ok(())
    }
}
