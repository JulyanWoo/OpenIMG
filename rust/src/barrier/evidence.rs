use std::{error::Error, fmt};

use serde::{Deserialize, Serialize};
use serde_json::{Value, json};

use super::{COMPONENT, CRITICAL, INSUFFICIENT, PROTECTED_REGION, STRUCTURAL, WARNING, distinct};

const INFO: u8 = 0;
const COLOR: u8 = 1;
const GEOMETRY: u8 = 2;
const SILHOUETTE: u8 = 3;
const REGISTRATION: u8 = 4;
const DIAGNOSTIC: u8 = 8;
const AFFINE: u8 = 3;
const HOMOGRAPHY: u8 = 4;
const CLEANUP_INCOMPLETE: u8 = 2;

#[derive(Deserialize, Default)]
#[serde(default, rename_all = "camelCase")]
struct Report {
    registration_model: u8,
    registration_confidence: f64,
    structural_similarity: f64,
    edge_similarity: f64,
    edge_precision: f64,
    edge_recall: f64,
    coarse_edge_f1: f64,
    silhouette_similarity: f64,
    normalized_color_distribution_difference: f64,
    changed_area_percentage: f64,
    largest_changed_region_percentage: f64,
    protected_area_changed_percentage: f64,
    aspect_ratio_difference: f64,
    unexpected_edge_ratio: f64,
    missing_edge_pixel_count: u32,
    unexpected_edge_cluster_count: u32,
    largest_unexpected_edge_cluster_pixels: u32,
    largest_unexpected_edge_cluster_ratio: f64,
    furniture_ssim: f64,
    furniture_edge_similarity: f64,
    furniture_edge_precision: f64,
    furniture_edge_recall: f64,
    furniture_changed_area_percentage: f64,
    scene_cleanup_area_percentage: f64,
    scene_cleanup_intrusion_percentage: f64,
    boundary_continuity_score: f64,
    hardware_preserved: bool,
    furniture_structural_region_color_difference: f64,
    material_sensitive_color_difference: f64,
    accent_color_region_preservation: f64,
    expanded_canvas_percentage: f64,
    furniture_aspect_consistency: f64,
    furniture_perspective_consistency: f64,
    boundary_expansion_occurred: bool,
    is_zoom_out_accepted: bool,
    exposure_shift: f64,
    sharpness_gain: f64,
    contrast_gain: f64,
    haze_reduction: f64,
    photographic_improvement: u8,
    permanent_scene_color_identity_preserved: bool,
    protected_edge_aligned_area_changed_percentage: f64,
    photographic_edge_enhancement_detected: bool,
    has_material_color_identity_violation: bool,
    component_results: Vec<ComponentResult>,
    evidences: Vec<Value>,
    cleanup_completion_status: u8,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ComponentResult {
    component_id: String,
    component_type: Option<String>,
    missing_edge_ratio: f64,
    changed_area_percentage: f64,
    interior_changed_area_ratio: f64,
    interior_changed_pixels: u32,
    normalized_color_difference: f64,
}

#[derive(Deserialize, Serialize, Clone)]
#[serde(default, rename_all = "camelCase")]
pub struct Thresholds {
    min_image_registration_confidence: f64,
    max_aspect_ratio_difference: f64,
    min_structural_similarity: f64,
    min_edge_similarity: f64,
    max_allowed_unexpected_edge_ratio: f64,
    max_allowed_unexpected_cluster_ratio: f64,
    min_silhouette_similarity: f64,
    max_allowed_normalized_color_distribution_difference: f64,
    max_allowed_furniture_structural_color_difference: f64,
    max_allowed_material_sensitive_color_difference: f64,
    min_accent_color_region_preservation: f64,
    max_allowed_changed_area_percentage: f64,
    max_allowed_scene_cleanup_intrusion_percentage: f64,
    min_boundary_continuity_score: f64,
    min_furniture_aspect_consistency: f64,
    min_furniture_perspective_consistency: f64,
    max_allowed_largest_changed_region_percentage: f64,
    max_allowed_protected_area_changed_percentage: f64,
    scene_cleanup_authorized: bool,
    reframing_authorized: bool,
    restoration_profile: String,
}

impl Default for Thresholds {
    fn default() -> Self {
        let profile = std::env::var("OPENIMG_RESTORATION_PROFILE")
            .unwrap_or_else(|_| "Conservative".to_string());
        Self {
            min_image_registration_confidence: 0.50,
            max_aspect_ratio_difference: 0.05,
            min_structural_similarity: 0.70,
            min_edge_similarity: 0.65,
            max_allowed_unexpected_edge_ratio: 0.25,
            max_allowed_unexpected_cluster_ratio: 0.05,
            min_silhouette_similarity: 0.75,
            max_allowed_normalized_color_distribution_difference: 0.30,
            max_allowed_furniture_structural_color_difference: 0.25,
            max_allowed_material_sensitive_color_difference: 0.20,
            min_accent_color_region_preservation: 0.90,
            max_allowed_changed_area_percentage: 0.20,
            max_allowed_scene_cleanup_intrusion_percentage: 0.03,
            min_boundary_continuity_score: 0.85,
            min_furniture_aspect_consistency: 0.92,
            min_furniture_perspective_consistency: 0.90,
            max_allowed_largest_changed_region_percentage: 0.08,
            max_allowed_protected_area_changed_percentage: 0.05,
            scene_cleanup_authorized: true,
            reframing_authorized: false,
            restoration_profile: profile,
        }
    }
}

pub fn default_thresholds() -> Value {
    serde_json::to_value(Thresholds::default()).unwrap()
}

fn item(
    category: u8,
    kind: &str,
    score: f64,
    threshold: f64,
    severity: u8,
    passed: bool,
    message: impl Into<String>,
) -> Value {
    json!({"category": category, "type": kind, "score": score, "threshold": threshold,
        "severity": severity, "passed": passed, "message": message.into(), "region": null})
}

struct Percent(f64);

impl fmt::Display for Percent {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        // Round the ratio before shifting the decimal point, as .NET P1 does.
        // Multiplying the f64 first can round a value onto a midpoint.
        let number = format!("{:.3}", self.0.abs());
        let (whole, fraction) = number.split_once('.').ok_or(fmt::Error)?;
        let (percent_digits, decimal) = fraction.split_at(2);
        let percent = format!("{whole}{percent_digits}");
        let digits = percent.trim_start_matches('0');
        let digits = if digits.is_empty() { "0" } else { digits };
        if self.0.is_sign_negative() {
            write!(f, "-")?;
        }
        for (index, digit) in digits.bytes().enumerate() {
            if index > 0 && (digits.len() - index).is_multiple_of(3) {
                write!(f, ",")?;
            }
            write!(f, "{}", char::from(digit))?;
        }
        write!(f, ".{decimal} %")
    }
}

fn p(value: f64) -> Percent {
    Percent(value)
}

#[cfg(test)]
#[test]
fn formats_percentages_like_dotnet_p1() {
    assert_eq!(p(-0.0375).to_string(), "-3.7 %");
    assert_eq!(p(0.9995).to_string(), "100.0 %");
    assert_eq!(p(12.345).to_string(), "1,234.5 %");
}

fn severity(passed: bool, on_failure: u8) -> u8 {
    if passed { INFO } else { on_failure }
}
fn prefer(local: f64, global: f64) -> f64 {
    if local > 0.0 { local } else { global }
}

pub(super) fn collect(response: &mut Value) -> Result<(), Box<dyn Error>> {
    let report = Report::deserialize(&response["report"])?;
    if response.get("thresholds").is_none() || response["thresholds"].is_null() {
        response["thresholds"] = default_thresholds();
    }
    let thresholds = Thresholds::deserialize(&response["thresholds"])?;
    let mut evidence = Vec::new();
    let mut notes = Vec::new();
    let registration_review = registration(&report, &thresholds, &mut evidence)?;
    if registration_review.is_none() {
        let recall = prefer(report.furniture_edge_recall, report.edge_recall);
        let edge = prefer(report.furniture_edge_similarity, report.edge_similarity);
        structure(&report, &thresholds, recall, edge, &mut evidence);
        colors(&report, &thresholds, &mut evidence);
        geometry(&report, &thresholds, recall, &mut evidence);
        changes(&report, &thresholds, &mut evidence);
        components(&report, &mut evidence);
        evidence.extend(report.evidences);
        if report.cleanup_completion_status == CLEANUP_INCOMPLETE
            && !evidence
                .iter()
                .any(|entry| entry["type"] == "CleanupIncomplete")
        {
            evidence.push(item(DIAGNOSTIC, "CleanupIncomplete", 0.5, 1.0, WARNING, false,
                "Scene cleanup incomplete: temporary non-structural background clutter was not removed, but furniture structural fidelity is preserved."));
        }
        if report.sharpness_gain >= 1.5 {
            notes.push(format!(
                "Sharpening enhancement (gain: +{})",
                p(report.sharpness_gain)
            ));
        }
        if report.contrast_gain != 0.0 {
            notes.push(format!(
                "Contrast recovery (gain: {})",
                p(report.contrast_gain)
            ));
        }
        if report.haze_reduction >= 5.0 {
            notes.push(format!(
                "Dehazing / optical recovery ({:.1} haze metric drop)",
                report.haze_reduction
            ));
        }
        if report.photographic_edge_enhancement_detected {
            notes.push("Edge-aligned photometric enhancement along existing boundaries".into());
        }
        if recall >= 0.95 && edge < thresholds.min_edge_similarity {
            notes.push("Low global edge similarity consistent with strong photographic gradient recovery while original edge recall is preserved".into());
        }
        if report.permanent_scene_color_identity_preserved
            && report.material_sensitive_color_difference == 0.0
        {
            notes.push("Color identity and material textures preserved (zero recoloring)".into());
        }
    }
    let response = response
        .as_object_mut()
        .ok_or("Expected a measured report object")?;
    response.insert("evidence".into(), json!(evidence));
    response.insert("photographicNotes".into(), json!(notes));
    response.insert("registrationReview".into(), json!(registration_review));
    Ok(())
}

fn registration(
    r: &Report,
    t: &Thresholds,
    evidence: &mut Vec<Value>,
) -> Result<Option<Value>, Box<dyn Error>> {
    let threshold = t.min_image_registration_confidence;
    if r.registration_model == 0 || r.registration_confidence < threshold {
        evidence.extend(
            r.evidences
                .iter()
                .filter(|entry| entry["passed"] == false && entry["severity"] == CRITICAL)
                .cloned(),
        );
        let warning = format!(
            "Registration failed or confidence too low ({} < {}).",
            p(r.registration_confidence),
            p(threshold)
        );
        let reasons = if evidence.is_empty() {
            evidence.push(item(
                REGISTRATION,
                "ImageRegistration",
                r.registration_confidence,
                threshold,
                WARNING,
                false,
                &warning,
            ));
            vec!["None (Registration uncertainty requires review)".to_owned()]
        } else {
            distinct(
                evidence
                    .iter()
                    .filter_map(|entry| entry["message"].as_str().map(str::to_owned)),
            )
        };
        return Ok(Some(
            json!({"primaryDecisionReasons": reasons, "supportingWarnings": [warning], "nonBlockingPhotographicDifferences": []}),
        ));
    }
    if r.registration_model == HOMOGRAPHY {
        evidence.push(item(REGISTRATION, "RegistrationModel", f64::from(HOMOGRAPHY), f64::from(AFFINE), WARNING, false,
            "Registration required aggressive Homography fallback. Potential geometric warping detected; automatic acceptance forbidden."));
    } else {
        let model = match r.registration_model {
            1 => "Translation",
            2 => "Similarity",
            AFFINE => "Affine",
            _ => return Err("Unknown image registration model".into()),
        };
        evidence.push(item(
            REGISTRATION,
            "ImageRegistration",
            r.registration_confidence,
            threshold,
            INFO,
            true,
            format!(
                "Registration successful using {model} transform ({}).",
                p(r.registration_confidence)
            ),
        ));
    }
    Ok(None)
}

fn structure(r: &Report, t: &Thresholds, recall: f64, edge: f64, evidence: &mut Vec<Value>) {
    let reframed = r.boundary_expansion_occurred && r.is_zoom_out_accepted;
    let aspect = r.aspect_ratio_difference;
    let aspect_limit = t.max_aspect_ratio_difference;
    let aspect_passed = r.boundary_expansion_occurred || aspect <= aspect_limit;
    let message = if reframed {
        format!(
            "Canvas aspect ratio changed due to accepted reframing ({}); evaluated via furniture overlap aspect consistency.",
            p(aspect)
        )
    } else if aspect_passed {
        format!(
            "Aspect ratio difference {} is within threshold or accounted for by reframing.",
            p(aspect)
        )
    } else {
        format!(
            "Aspect ratio changed significantly ({} > {}).",
            p(aspect),
            p(aspect_limit)
        )
    };
    evidence.push(item(
        GEOMETRY,
        "AspectRatioConsistency",
        aspect,
        aspect_limit,
        severity(aspect_passed, CRITICAL),
        aspect_passed,
        message,
    ));

    let ssim = prefer(r.furniture_ssim, r.structural_similarity);
    let ssim_min = t.min_structural_similarity;
    let ssim_passed = ssim >= ssim_min;
    let ssim_status = if ssim_passed { "meets" } else { "fell below" };
    evidence.push(item(
        STRUCTURAL,
        "StructuralSimilarity",
        ssim,
        ssim_min,
        severity(ssim_passed, WARNING),
        ssim_passed,
        format!("Furniture SSIM {ssim:.3} {ssim_status} threshold ({ssim_min:.3})."),
    ));

    let edge_min = t.min_edge_similarity;
    let edge_passed = edge >= edge_min;
    let message = if edge_passed {
        format!(
            "Furniture edge similarity {} meets threshold ({}).",
            p(edge),
            p(edge_min)
        )
    } else {
        format!(
            "Furniture edge similarity {} fell below threshold ({}). Low-level edge overlap difference.",
            p(edge),
            p(edge_min)
        )
    };
    evidence.push(item(
        STRUCTURAL,
        "EdgeSimilarity",
        edge,
        edge_min,
        severity(edge_passed, WARNING),
        edge_passed,
        message,
    ));

    if recall > 0.0 && recall < edge_min {
        let severe = recall < 0.60 && r.missing_edge_pixel_count > 300;
        let message = if severe {
            format!(
                "Original structural edges missing from restored image ({} < {}, {} missing px). Critical physical boundary loss.",
                p(recall),
                p(edge_min),
                r.missing_edge_pixel_count
            )
        } else {
            format!(
                "Original structural edges partially displaced or softened ({} < {}).",
                p(recall),
                p(edge_min)
            )
        };
        evidence.push(item(
            STRUCTURAL,
            "EdgeRecall",
            recall,
            edge_min,
            if severe { CRITICAL } else { WARNING },
            false,
            message,
        ));
    }
    let precision = prefer(r.furniture_edge_precision, r.edge_precision);
    if precision > 0.0 && precision < edge_min {
        evidence.push(item(STRUCTURAL, "EdgePrecision", precision, edge_min, WARNING, false,
            format!("Unexpected fine edges detected in restored image ({} < {}). Possible added structure or micro-edge sharpening.", p(precision), p(edge_min))));
    }
    if r.coarse_edge_f1 > 0.0 && r.coarse_edge_f1 < 0.35 && recall < 0.85 {
        evidence.push(item(STRUCTURAL, "CoarseEdgeStructureDisagreement", r.coarse_edge_f1, 0.35, WARNING, false,
            format!("Major structural coarse edges exhibit substantial deviation ({} < 35.0%) with missing original boundaries.", p(r.coarse_edge_f1))));
    }
    if r.unexpected_edge_ratio > t.max_allowed_unexpected_edge_ratio {
        evidence.push(item(STRUCTURAL, "UnexpectedEdgeRatio", r.unexpected_edge_ratio, t.max_allowed_unexpected_edge_ratio, WARNING, false,
            format!("Unexpected structural edges detected in restored image ({} > {}). Possible added structure.", p(r.unexpected_edge_ratio), p(t.max_allowed_unexpected_edge_ratio))));
    }
    if r.unexpected_edge_cluster_count > 0
        && r.largest_unexpected_edge_cluster_ratio > t.max_allowed_unexpected_cluster_ratio
    {
        evidence.push(item(STRUCTURAL, "UnexpectedEdgeCluster", r.largest_unexpected_edge_cluster_ratio, t.max_allowed_unexpected_cluster_ratio, WARNING, false,
            format!("Unexpected localized structural cluster detected ({} px, {} of edges). Structural inconsistency.", r.largest_unexpected_edge_cluster_pixels, p(r.largest_unexpected_edge_cluster_ratio))));
    }
    let similarity = r.silhouette_similarity;
    let minimum = t.min_silhouette_similarity;
    let passed = similarity >= minimum;
    let message = if passed {
        format!(
            "Silhouette similarity {} meets threshold ({}).",
            p(similarity),
            p(minimum)
        )
    } else {
        format!(
            "Furniture exterior silhouette altered ({} < {}).",
            p(similarity),
            p(minimum)
        )
    };
    evidence.push(item(
        SILHOUETTE,
        "SilhouetteSimilarity",
        similarity,
        minimum,
        severity(passed, CRITICAL),
        passed,
        message,
    ));
}

fn colors(r: &Report, t: &Thresholds, evidence: &mut Vec<Value>) {
    let distribution = r.normalized_color_distribution_difference;
    let distribution_max = t.max_allowed_normalized_color_distribution_difference;
    let structural = r.furniture_structural_region_color_difference;
    let structural_max = t.max_allowed_furniture_structural_color_difference;
    let material = r.material_sensitive_color_difference;
    let material_max = t.max_allowed_material_sensitive_color_difference;
    let passed = distribution <= distribution_max
        || (structural <= structural_max && material <= material_max);
    let message = if passed {
        format!(
            "Normalized color distribution difference {} acceptable (furniture structural color preserved).",
            p(distribution)
        )
    } else {
        format!(
            "Color distribution altered significantly ({} > {}).",
            p(distribution),
            p(distribution_max)
        )
    };
    evidence.push(item(
        COLOR,
        "NormalizedColorDistribution",
        distribution,
        distribution_max,
        severity(passed, CRITICAL),
        passed,
        message,
    ));
    if structural > structural_max {
        evidence.push(item(COLOR, "FurnitureStructuralColor", structural, structural_max, CRITICAL, false,
            format!("Furniture structural color difference exceeded ({} > {}). Potential furniture recoloring.", p(structural), p(structural_max))));
    }
    if material > material_max || r.has_material_color_identity_violation {
        let kind = if r.has_material_color_identity_violation {
            "MaterialColorIdentityViolation"
        } else {
            "MaterialSensitiveColor"
        };
        evidence.push(item(COLOR, kind, material, material_max, CRITICAL, false,
            format!("Material-sensitive color shift detected ({} > {}). Material identity altered (e.g. wood or marble changed).", p(material), p(material_max))));
    }
    if r.accent_color_region_preservation < t.min_accent_color_region_preservation {
        evidence.push(item(COLOR, "AccentColorPreservation", r.accent_color_region_preservation, t.min_accent_color_region_preservation, CRITICAL, false,
            format!("Accent color expansion detected ({} < {}). Accent colors spread into structural panels.", p(r.accent_color_region_preservation), p(t.min_accent_color_region_preservation))));
    }
}

fn geometry(r: &Report, t: &Thresholds, recall: f64, evidence: &mut Vec<Value>) {
    let cleanup = r.scene_cleanup_area_percentage;
    let area = if cleanup > 0.0 && r.furniture_changed_area_percentage >= 0.0 {
        r.furniture_changed_area_percentage
    } else {
        r.changed_area_percentage
    };
    let limit = t.max_allowed_changed_area_percentage;
    let passed = area <= limit;
    let message = if passed {
        format!("Difference map changed area {} within bounds.", p(area))
    } else {
        format!(
            "Large changed area detected in difference map ({} > {}).",
            p(area),
            p(limit)
        )
    };
    evidence.push(item(
        GEOMETRY,
        "ChangedAreaPercentage",
        area,
        limit,
        severity(passed, WARNING),
        passed,
        message,
    ));
    if cleanup > 0.0 {
        let (kind, message) = if t.scene_cleanup_authorized {
            (
                "SceneCleanupArea",
                format!(
                    "Scene cleanup verified: non-furniture clutter removed ({} of non-furniture area). Authorized by active profile.",
                    p(cleanup)
                ),
            )
        } else {
            (
                "UnauthorizedSceneModification",
                format!(
                    "Scene modification detected ({} of non-furniture area), but scene cleanup is disabled by the active cleanup policy. Identified as deviation from requested strict restoration; reported separately from furniture fidelity.",
                    p(cleanup)
                ),
            )
        };
        evidence.push(item(
            DIAGNOSTIC,
            kind,
            cleanup,
            1.0,
            INFO,
            t.scene_cleanup_authorized,
            message,
        ));
    }
    let intrusion = r.scene_cleanup_intrusion_percentage;
    let max_intrusion = t.max_allowed_scene_cleanup_intrusion_percentage;
    if intrusion > max_intrusion {
        evidence.push(item(STRUCTURAL, "SceneCleanupBoundaryIntrusion", intrusion, max_intrusion, WARNING, false,
            format!("Scene cleanup intruded into furniture boundary zone ({} > {}). Potential boundary erosion.", p(intrusion), p(max_intrusion))));
    }
    let continuity = r.boundary_continuity_score;
    let min_continuity = t.min_boundary_continuity_score;
    if continuity < min_continuity {
        evidence.push(item(
            STRUCTURAL,
            "BoundaryContinuity",
            continuity,
            min_continuity,
            WARNING,
            false,
            format!(
                "Furniture boundary continuity compromised ({} < {}).",
                p(continuity),
                p(min_continuity)
            ),
        ));
    }
    let sharpening = (r.photographic_edge_enhancement_detected
        || r.photographic_improvement != INSUFFICIENT
        || r.sharpness_gain >= 0.50
        || r.haze_reduction >= 10.0)
        && recall >= 0.90
        && (r.silhouette_similarity >= t.min_silhouette_similarity || r.furniture_ssim >= 0.70)
        && r.hardware_preserved;
    if !sharpening
        && r.unexpected_edge_ratio > t.max_allowed_unexpected_edge_ratio
        && r.largest_unexpected_edge_cluster_ratio > t.max_allowed_unexpected_cluster_ratio
        && r.furniture_edge_precision > 0.0
        && r.furniture_edge_precision < t.min_edge_similarity
    {
        evidence.push(item(STRUCTURAL, "SevereStructuralDeviation", r.unexpected_edge_ratio.max(r.largest_unexpected_edge_cluster_ratio), 0.0, CRITICAL, false,
            "Corroborating unexpected-edge, coherent-cluster, and poor precision signals indicate a physical structural addition; automatic acceptance is forbidden."));
    }
    if r.boundary_expansion_occurred {
        reframing(r, t, evidence);
    }
}

fn reframing(r: &Report, t: &Thresholds, evidence: &mut Vec<Value>) {
    if !t.reframing_authorized {
        evidence.push(item(DIAGNOSTIC, "UnauthorizedReframingModification", r.expanded_canvas_percentage, 0.0, INFO, false,
            format!("Reframing / zoom-out detected ({}) but zoom-out was NOT authorized by active profile '{}'. Identified as deviation from requested strict restoration; reported separately from furniture fidelity.", p(r.expanded_canvas_percentage), t.restoration_profile)));
    }
    if !r.is_zoom_out_accepted {
        evidence.push(item(GEOMETRY, "SpeculativeReframing", 0.0, 1.0, WARNING, false,
            "Automatic acceptance forbidden: furniture structure was cut off and reconstructed speculatively. Reframing requires human review."));
    }
    if r.furniture_aspect_consistency < t.min_furniture_aspect_consistency {
        evidence.push(item(
            GEOMETRY,
            "ReframingAspectDistortion",
            r.furniture_aspect_consistency,
            t.min_furniture_aspect_consistency,
            CRITICAL,
            false,
            format!(
                "Furniture aspect ratio distorted during reframing ({} < {}).",
                p(r.furniture_aspect_consistency),
                p(t.min_furniture_aspect_consistency)
            ),
        ));
    }
    if r.furniture_perspective_consistency < t.min_furniture_perspective_consistency {
        evidence.push(item(
            GEOMETRY,
            "ReframingPerspectiveDistortion",
            r.furniture_perspective_consistency,
            t.min_furniture_perspective_consistency,
            WARNING,
            false,
            format!(
                "Furniture perspective consistency low during reframing ({} < {}).",
                p(r.furniture_perspective_consistency),
                p(t.min_furniture_perspective_consistency)
            ),
        ));
    }
    if r.is_zoom_out_accepted
        && r.furniture_aspect_consistency >= t.min_furniture_aspect_consistency
    {
        evidence.push(item(GEOMETRY, "SafeZoomOut", r.furniture_aspect_consistency, t.min_furniture_aspect_consistency, INFO, true,
            format!("Safe conservative zoom-out validated with preserved furniture proportions ({} aspect consistency).", p(r.furniture_aspect_consistency))));
    }
}

fn changes(r: &Report, t: &Thresholds, evidence: &mut Vec<Value>) {
    let color_preserved = r.furniture_structural_region_color_difference
        <= t.max_allowed_furniture_structural_color_difference;
    let tonal_shift = (r.photographic_edge_enhancement_detected
        || r.sharpness_gain >= 1.5
        || r.haze_reduction >= 10.0
        || r.exposure_shift.abs() > 5.0)
        && r.silhouette_similarity >= t.min_silhouette_similarity
        && color_preserved;
    let largest = r.largest_changed_region_percentage;
    let max_largest = t.max_allowed_largest_changed_region_percentage;
    let passed = largest <= max_largest || tonal_shift;
    let message = if tonal_shift {
        format!(
            "Contiguous changed region {} corresponds to photographic tonal/contrast recovery across panels.",
            p(largest)
        )
    } else if passed {
        format!(
            "Largest contiguous changed region {} within bounds.",
            p(largest)
        )
    } else {
        format!(
            "Large localized alteration block detected ({} > {}). Likely panel/door alteration.",
            p(largest),
            p(max_largest)
        )
    };
    evidence.push(item(
        STRUCTURAL,
        "LargestChangedRegion",
        largest,
        max_largest,
        severity(passed, CRITICAL),
        passed,
        message,
    ));

    let interior = r.protected_area_changed_percentage;
    let aligned = r.protected_edge_aligned_area_changed_percentage;
    let max_area = t.max_allowed_protected_area_changed_percentage;
    let photometric_shift =
        (r.photographic_edge_enhancement_detected || aligned > 0.0) && color_preserved;
    let passed = interior <= max_area || photometric_shift;
    let message = if photometric_shift {
        format!(
            "Protected regions exhibited photometric enhancement ({} interior, {} edge-aligned); color identity preserved.",
            p(interior),
            p(aligned)
        )
    } else if passed {
        format!(
            "Protected regions interior change {} within bounds.",
            p(interior)
        )
    } else {
        format!(
            "Protected furniture component interior modification detected ({} > {}).",
            p(interior),
            p(max_area)
        )
    };
    evidence.push(item(
        PROTECTED_REGION,
        "ProtectedAreaChangedPercentage",
        interior,
        max_area,
        severity(passed, CRITICAL),
        passed,
        message,
    ));
    if aligned > max_area {
        evidence.push(item(PROTECTED_REGION, "EdgeAlignedPhotometricChange", aligned, max_area, INFO, true,
            format!("Protected regions exhibited edge-aligned photographic enhancement ({}); interior area preserved ({} <= {}).", p(aligned), p(interior), p(max_area))));
    }
}

fn components(r: &Report, evidence: &mut Vec<Value>) {
    for component in &r.component_results {
        let id = component.component_id.as_str();
        let id_lower = id.to_ascii_lowercase();
        let kind = component
            .component_type
            .as_deref()
            .unwrap_or_default()
            .to_ascii_lowercase();
        let hardware = ["handle", "hinge", "strut", "rail"]
            .iter()
            .any(|part| kind.contains(part))
            || id_lower.contains("handle")
            || id_lower.contains("hinge");
        let missing = component.missing_edge_ratio;
        let interior = prefer(
            component.interior_changed_area_ratio,
            component.changed_area_percentage,
        );
        let mut push = |mut value: Value| {
            value["region"] = id.into();
            evidence.push(value);
        };
        if hardware
            && (missing > 0.40 || (interior > 0.15 && component.interior_changed_pixels >= 20))
        {
            push(item(
                COMPONENT,
                "CriticalHardwareRemoved",
                if missing > 0.40 { missing } else { interior },
                0.40,
                CRITICAL,
                false,
                format!(
                    "Critical furniture hardware element '{id}' was removed or altered ({} missing edges, {} interior change).",
                    p(missing),
                    p(interior)
                ),
            ));
        }
        if kind.contains("glass") || id_lower.contains("glass") {
            if missing > 0.45 {
                push(item(
                    COMPONENT,
                    "GlassFrameAltered",
                    missing,
                    0.45,
                    CRITICAL,
                    false,
                    format!("Glass frame or boundary geometry altered in component '{id}'."),
                ));
            } else if component.normalized_color_difference > 0.10 {
                push(item(
                    COMPONENT,
                    "GlassReflectionRemoved",
                    component.normalized_color_difference,
                    0.10,
                    INFO,
                    true,
                    format!("Incidental reflection removed from glass component '{id}' safely."),
                ));
            }
        }
    }
}
