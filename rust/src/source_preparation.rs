use std::{
    collections::{HashMap, HashSet},
    error::Error,
    f64::consts::PI,
    path::Path,
};

use serde::{Deserialize, Serialize};
use serde_json::{Value, json};

use crate::detection::{Detection, DetectionResult};
use crate::opencv::{
    CHAIN_APPROX_SIMPLE, COLOR_BGR2GRAY, COLOR_BGR2LAB, COLOR_LAB2BGR, INTER_AREA, MORPH_BLACKHAT,
    MORPH_CLOSE, MORPH_RECT, MORPH_TOPHAT, Mat, OpenCv, RETR_EXTERNAL, RETR_TREE, THRESH_BINARY,
};

#[derive(Clone, Copy, Debug, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct NormalizedRectangle {
    pub x: f64,
    pub y: f64,
    pub width: f64,
    pub height: f64,
}

impl NormalizedRectangle {
    pub fn new(x: f64, y: f64, width: f64, height: f64) -> Self {
        Self { x, y, width, height }
    }

    pub fn area(&self) -> f64 {
        self.width * self.height
    }

    pub fn right(&self) -> f64 {
        self.x + self.width
    }

    pub fn bottom(&self) -> f64 {
        self.y + self.height
    }

    pub fn clamp(&self) -> Self {
        let x = self.x.clamp(0.0, 1.0);
        let y = self.y.clamp(0.0, 1.0);
        let width = self.width.clamp(0.0, 1.0 - x);
        let height = self.height.clamp(0.0, 1.0 - y);
        Self { x, y, width, height }
    }

    pub fn calculate_iou(&self, other: &NormalizedRectangle) -> f64 {
        let x1 = self.x.max(other.x);
        let y1 = self.y.max(other.y);
        let x2 = self.right().min(other.right());
        let y2 = self.bottom().min(other.bottom());

        let inter_w = (x2 - x1).max(0.0);
        let inter_h = (y2 - y1).max(0.0);
        let inter_area = inter_w * inter_h;

        let total_area = self.area() + other.area() - inter_area;
        if total_area <= 0.0 {
            0.0
        } else {
            inter_area / total_area
        }
    }

    pub fn intersection_over_self(&self, other: &Self) -> f64 {
        let width = (self.right().min(other.right()) - self.x.max(other.x)).max(0.0);
        let height = (self.bottom().min(other.bottom()) - self.y.max(other.y)).max(0.0);
        if self.area() > 0.0 { width * height / self.area() } else { 0.0 }
    }
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LabColor {
    pub l: f64,
    pub a: f64,
    pub b: f64,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LocalStructuralRegion {
    pub id: String,
    pub region: NormalizedRectangle,
    pub region_type: String,
    pub confidence: f64,
    pub orientation: String,
    pub aspect_ratio: f64,
    pub notes: String,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LocalColorRegion {
    pub region: NormalizedRectangle,
    pub dominant_lab: LabColor,
    pub representative_rgb: String,
    pub area_percentage: f64,
    pub is_dominant: bool,
    pub is_accent_candidate: bool,
    pub confidence: f64,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HardwareCandidate {
    pub id: String,
    pub region: NormalizedRectangle,
    pub geometry_type: String,
    pub confidence: f64,
    pub orientation: String,
    pub contrast_score: f64,
    pub repeat_group_id: Option<String>,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ProtectedRegion {
    pub x: f64,
    pub y: f64,
    pub width: f64,
    pub height: f64,
    pub region_type: String,
    pub description: String,
    pub importance: f64,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ProtectedAbsenceRegion {
    pub constraint_id: String,
    pub region: ProtectedRegion,
    pub absence_type: String,
    pub confidence: f64,
    pub adjacent_furniture_ids: Vec<String>,
    pub source_evidence: String,
    pub strict: bool,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SceneDetailCandidate {
    pub candidate_id: String,
    pub region: ProtectedRegion,
    pub confidence: f64,
    pub contrast_score: f64,
    pub boundary_strength: f64,
    pub shape_descriptor: String,
    pub attachment_context: String,
    pub source_evidence: String,
    pub strict: bool,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SceneColorReference {
    pub region_id: String,
    pub region: ProtectedRegion,
    pub role: String,
    pub reference_lab: LabColor,
    pub reference_rgb: String,
    pub hue_family: String,
    pub warm_cool_bias: String,
    pub chroma: f64,
    pub hue_degrees: f64,
    pub region_variance: f64,
    pub confidence: f64,
    pub authority: u8,
    pub color_conflict_detected: bool,
    pub protected: bool,
    pub allowed_luminance_adjustment: bool,
    pub prohibit_neutralization: bool,
    pub source_evidence: String,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ContractAuthorityRecord {
    pub constraint_id: String,
    #[serde(rename = "type")]
    pub kind: String,
    pub confidence: f64,
    pub authority: u8,
    pub source_evidence: String,
    pub reason: String,
    pub conflict_detected: bool,
    pub conflict_reason: Option<String>,
    pub prompt_statement: String,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ContractConflict {
    pub conflict_id: String,
    pub conflict_type: String,
    pub description: String,
    pub affected_constraint_ids: Vec<String>,
    pub resolution_applied: String,
}

pub fn analyze(
    opencv: &OpenCv,
    original_path: &Path,
    source_sha256: &str,
    detection_res: &DetectionResult,
) -> Result<Value, Box<dyn Error>> {
    let full_image = opencv.imread(original_path, 1 /* Color */)?;
    let img_w = full_image.width();
    let img_h = full_image.height();
    // Match the default LocalAnalysisMaxDimension used by the reference analyzer.
    let max_dim = 1280;
    let current_max = img_w.max(img_h);

    let working_image = if current_max > max_dim {
        let scale = max_dim as f64 / current_max as f64;
        let new_w = (img_w as f64 * scale).round_ties_even() as i32;
        let new_h = (img_h as f64 * scale).round_ties_even() as i32;
        opencv.resize(&full_image, new_w, new_h, INTER_AREA)?
    } else {
        full_image
    };

    let structural_regions = detect_structural_regions(opencv, &working_image)?;

    let preliminary_bounds = if !structural_regions.is_empty() {
        let min_x = structural_regions.iter().map(|r| r.region.x).fold(1.0, f64::min);
        let min_y = structural_regions.iter().map(|r| r.region.y).fold(1.0, f64::min);
        let max_x = structural_regions.iter().map(|r| r.region.right()).fold(0.0, f64::max);
        let max_y = structural_regions.iter().map(|r| r.region.bottom()).fold(0.0, f64::max);
        Some(NormalizedRectangle::new(min_x, min_y, max_x - min_x, max_y - min_y).clamp())
    } else {
        None
    };

    let color_regions = analyze_color_regions(opencv, &working_image, preliminary_bounds.as_ref())?;
    let hardware_candidates = detect_hardware_candidates(opencv, &working_image, preliminary_bounds.as_ref())?;

    let gray = opencv.cvt_color(&working_image, COLOR_BGR2GRAY)?;
    let gray_bytes = gray.to_bytes()?;
    let gray_w = gray.width() as usize;
    let gray_h = gray.height() as usize;

    let estimate_req = json!({
        "structuralRegions": structural_regions.iter().map(|item| json!({
            "region": item.region,
            "regionType": item.region_type,
        })).collect::<Vec<_>>(),
        "colorRegions": color_regions.iter().map(|item| json!({
            "region": item.region,
            "areaPercentage": item.area_percentage,
            "confidence": item.confidence,
            "isDominant": item.is_dominant,
        })).collect::<Vec<_>>(),
        "detectedCount": detection_res.detections.len(),
        "hardwareCount": hardware_candidates.len(),
        "status": 0,
    });

    let inputs: crate::source_estimation::Inputs = serde_json::from_value(estimate_req)?;
    let estimate = crate::source_estimation::estimate(inputs, &gray_bytes, gray_w, gray_h);

    let candidates = estimate["candidates"].as_array().cloned().unwrap_or_default();
    let bounds_val = &estimate["bounds"];
    let furniture_bounds: Option<NormalizedRectangle> = if bounds_val.is_object() {
        serde_json::from_value(bounds_val.clone()).ok()
    } else {
        None
    };
    let furniture_confidence = estimate["furnitureConfidence"].as_f64().unwrap_or(0.0);
    let scene_complexity = estimate["sceneComplexity"].as_f64().unwrap_or(0.0);
    let confidence_breakdown = estimate["confidenceBreakdown"].clone();
    let local_confidence = estimate["localConfidence"].as_f64().unwrap_or(0.0);
    let material_hints = estimate["materialHints"].clone();

    let mut warnings = Vec::new();
    if furniture_bounds.is_none() {
        warnings.push("Furniture region could not be isolated reliably.".to_string());
    } else {
        let best_low_coverage = candidates.iter().any(|c| {
            c["lowCoverage"].as_bool().unwrap_or(false)
                && serde_json::from_value::<NormalizedRectangle>(c["region"].clone()).ok() == furniture_bounds
        });
        if best_low_coverage {
            warnings.push("Low coverage furniture envelope detected: downgraded to Uncertain.".to_string());
        }
    }

    let file_name = original_path.file_name().and_then(|n| n.to_str()).unwrap_or("original.jpg").to_string();

    let scene_objects: Vec<_> = detection_res.detections
        .iter()
        .filter(|o| o.source.eq_ignore_ascii_case("OnnxDetector"))
        .cloned()
        .collect();

    let absence = detect_protected_absence(opencv, original_path, furniture_bounds.as_ref(), furniture_confidence, &structural_regions)?;
    let details = detect_persistent_scene_details(opencv, original_path, furniture_bounds.as_ref())?;
    let scene_colors = extract_scene_color_references(opencv, &working_image, preliminary_bounds.as_ref())?;

    let conflict_report = detect_and_resolve_conflicts(
        furniture_bounds.as_ref(),
        furniture_confidence,
        &structural_regions,
        &scene_colors,
        &detection_res.detections,
        &scene_objects,
        &details,
        &hardware_candidates,
    );

    let final_envelope_authority = conflict_report.envelope_authority;
    let resolved_scene_colors = conflict_report.resolved_scene_colors;
    let authority_records = conflict_report.authority_records;
    let conflicts = conflict_report.conflicts;

    let local_contract = json!({
        "sourceFileName": file_name,
        "sourceSha256": source_sha256,
        "status": 0, // Success
        "detectedObjects": detection_res.detections,
        "structuralRegions": structural_regions,
        "hardwareCandidates": hardware_candidates,
        "colorRegions": color_regions,
        "materialHints": material_hints,
        "sceneObjects": scene_objects,
        "furnitureRegionCandidates": candidates,
        "furnitureBounds": furniture_bounds,
        "furnitureConfidence": furniture_confidence,
        "furnitureEnvelopeAuthority": final_envelope_authority,
        "sceneComplexity": scene_complexity,
        "localConfidence": local_confidence,
        "confidenceBreakdown": confidence_breakdown,
        "warnings": warnings,
        "modelInfo": detection_res.model_info,
        "analysisDuration": "00:00:00.5000000",
        "protectedAbsenceRegions": absence,
        "persistentSceneDetails": details,
        "sceneColorReferences": resolved_scene_colors,
        "authorityPolicyVersion": "contract-authority-v2",
        "authorityRecords": authority_records,
        "conflicts": conflicts,
    });

    let mut canonical = adapt_canonical_contract(&local_contract, &file_name, source_sha256);
    let legacy_analysis = adapt_legacy_analysis(&canonical);
    for field in [
        "components", "protectedRegions", "mainMaterials", "mainColors", "accentColors",
        "colorLocations", "protectedFeatures", "uncertainFeatures",
        "componentCardinalityConstraints", "hardwareAbsenceConstraints",
        "doors", "drawers", "shelves", "handles", "glassAreas", "panels", "decorativeElements",
        "structuralElements", "removableClutter", "photoDefects",
    ] {
        canonical[field] = legacy_analysis[field].clone();
    }
    canonical["framing"] = Value::Null;
    canonical["qualityObservations"] = Value::Null;
    complete_contract_regions(&mut canonical);

    let color_locations = legacy_analysis["colorLocations"].clone();
    let mut color_locations_array = Vec::new();
    if let Some(map) = color_locations.as_object() {
        for (k, v) in map {
            if let Some(s) = v.as_str() {
                color_locations_array.push(json!({
                    "key": k,
                    "value": s,
                }));
            }
        }
    }
    let prompt_input = json!({
        "analysis": legacy_analysis,
        "local": {
            "furnitureBounds": furniture_bounds,
            "furnitureEnvelopeAuthority": final_envelope_authority,
            "structuralRegions": structural_regions,
            "hardwareCandidates": hardware_candidates,
        },
        "colorLocations": color_locations_array,
        "maxCharacters": 32000,
    });

    let response = json!({
        "status": "Analyzed",
        "local": local_contract,
        "localAnalysisConfidenceThreshold": 0.65,
        "promptInput": prompt_input,
        "promptVersion": "restoration-v4",
        "contract": canonical,
    });

    Ok(response)
}

fn detect_structural_regions(opencv: &OpenCv, image: &Mat) -> Result<Vec<LocalStructuralRegion>, Box<dyn Error>> {
    let mut regions = Vec::new();
    if image.is_empty() || image.width() < 50 || image.height() < 50 {
        return Ok(regions);
    }

    let img_w = image.width();
    let img_h = image.height();
    let total_area = (img_w * img_h) as f64;

    let gray = opencv.cvt_color(image, COLOR_BGR2GRAY)?;
    let equalized = opencv.clahe(&gray, 2.5, 8, 8)?;
    let blurred = opencv.gaussian_blur(&equalized, 3, 3, 0.0, 0.0)?;
    let edges = opencv.canny(&blurred, 40.0, 120.0, 3)?;

    let min_line_len = 25.max((img_w.min(img_h) as f64 * 0.035) as i32);
    let lines = opencv.hough_lines_p(&edges, 1.0, PI / 180.0, 45, min_line_len as f64, 14.0)?;

    let mut horizontal_lines = Vec::new();
    let mut vertical_lines = Vec::new();

    for l in lines {
        let dx = (l[2] - l[0]).abs();
        let dy = (l[3] - l[1]).abs();

        if dx > 0 && (dy as f64 / dx as f64) < 0.20 {
            horizontal_lines.push(l);
        } else if dy > 0 && (dx as f64 / dy as f64) < 0.20 {
            vertical_lines.push(l);
        }
    }

    let h_groups = group_collinear_lines(&horizontal_lines, true, img_w, img_h);
    for h in h_groups {
        let aspect = h.region.width / 0.001f64.max(h.region.height);
        let region_type = if aspect > 4.0 { "ShelfCandidate" } else { "HorizontalDivision" };
        let conf = 0.75f64.min(0.40 + (h.count as f64 * 0.08));

        regions.push(LocalStructuralRegion {
            id: format!("struct_h_{}", regions.len() + 1),
            region: h.region,
            region_type: region_type.to_string(),
            confidence: (conf * 1000.0).round() / 1000.0,
            orientation: "Horizontal".to_string(),
            aspect_ratio: (aspect * 100.0).round() / 100.0,
            notes: format!("Horizontal division hypothesis from {} aligned segment(s).", h.count),
        });
    }

    let v_groups = group_collinear_lines(&vertical_lines, false, img_w, img_h);
    for v in v_groups {
        let aspect = v.region.width / 0.001f64.max(v.region.height);
        let conf = 0.70f64.min(0.38 + (v.count as f64 * 0.08));

        regions.push(LocalStructuralRegion {
            id: format!("struct_v_{}", regions.len() + 1),
            region: v.region,
            region_type: "VerticalDivision".to_string(),
            confidence: (conf * 1000.0).round() / 1000.0,
            orientation: "Vertical".to_string(),
            aspect_ratio: (aspect * 100.0).round() / 100.0,
            notes: format!("Vertical division hypothesis from {} aligned segment(s).", v.count),
        });
    }

    let kernel = opencv.get_structuring_element(MORPH_RECT, (5, 5))?;
    let morphed = opencv.morphology_ex(&edges, MORPH_CLOSE, &kernel)?;

    let contours = opencv.find_contours(&morphed, RETR_TREE, CHAIN_APPROX_SIMPLE)?;

    for c in contours {
        let area = opencv.contour_area(&c);
        let area_ratio = area / total_area;
        if area_ratio < 0.008 || area_ratio > 0.92 {
            continue;
        }

        let bbox = opencv.bounding_rect(&c);
        let norm_x = bbox.x as f64 / img_w as f64;
        let norm_y = bbox.y as f64 / img_h as f64;
        let norm_w = bbox.width as f64 / img_w as f64;
        let norm_h = bbox.height as f64 / img_h as f64;
        let norm_box = NormalizedRectangle::new(norm_x, norm_y, norm_w, norm_h).clamp();

        let rect_area = (bbox.width * bbox.height) as f64;
        let rectangularity = if rect_area > 0.0 { area / rect_area } else { 0.0 };
        if rectangularity < 0.40 {
            continue;
        }

        let aspect = norm_box.width / 0.001f64.max(norm_box.height);
        let (region_type, confidence, orientation, notes): (&str, f64, &str, String) = if norm_box.area() > 0.45 {
            (
                "LargeFurnitureRegion",
                0.72,
                if aspect > 1.2 { "Horizontal" } else if aspect < 0.8 { "Vertical" } else { "Neutral" },
                format!("Dominant large structural region candidate (Area={:.1}%).", norm_box.area() * 100.0),
            )
        } else if aspect > 2.0 && norm_box.height < 0.28 {
            (
                "DrawerLikeRegion",
                0.55,
                "Horizontal",
                "Elongated horizontal rectangular region resembling drawer or horizontal bay.".to_string(),
            )
        } else if aspect < 0.80 && norm_box.height > 0.22 {
            (
                "DoorLikeRegion",
                0.58,
                "Vertical",
                "Vertical rectangular region resembling cabinet door panel.".to_string(),
            )
        } else if rectangularity > 0.75 {
            (
                "StructuralPanelCandidate",
                0.65,
                if aspect > 1.1 { "Horizontal" } else if aspect < 0.9 { "Vertical" } else { "Neutral" },
                format!("High rectangularity planar panel candidate (Rectangularity={:.2}).", rectangularity),
            )
        } else {
            (
                "RectangularComponentCandidate",
                0.50,
                "Neutral",
                "General rectangular component proposal.".to_string(),
            )
        };

        regions.push(LocalStructuralRegion {
            id: format!("struct_rect_{}", regions.len() + 1),
            region: norm_box,
            region_type: region_type.to_string(),
            confidence: (confidence * 1000.0).round() / 1000.0,
            orientation: orientation.to_string(),
            aspect_ratio: (aspect * 100.0).round() / 100.0,
            notes,
        });
    }

    Ok(deduplicate_structural_regions(regions))
}

struct LineGroup {
    region: NormalizedRectangle,
    count: usize,
}

fn group_collinear_lines(lines: &[[i32; 4]], is_horizontal: bool, img_w: i32, img_h: i32) -> Vec<LineGroup> {
    let mut groups = Vec::new();
    if lines.is_empty() {
        return groups;
    }

    let spatial_tol = 6.max((img_w.min(img_h) as f64 * 0.015) as i32);
    let mut remaining = lines.to_vec();

    while !remaining.is_empty() {
        let seed = remaining.remove(0);
        let mut cluster = vec![seed];

        let axis = usize::from(is_horizontal);
        let seed_min = seed[axis].min(seed[axis + 2]);
        let seed_max = seed[axis].max(seed[axis + 2]);
        for index in (0..remaining.len()).rev() {
            let candidate = remaining[index];
            let start = candidate[axis].min(candidate[axis + 2]);
            let end = candidate[axis].max(candidate[axis + 2]);
            if (start - seed_min).abs() <= spatial_tol || (end - seed_max).abs() <= spatial_tol {
                cluster.push(remaining.remove(index));
            }
        }

        let min_x = cluster.iter().map(|l| l[0].min(l[2])).min().unwrap_or(0);
        let max_x = cluster.iter().map(|l| l[0].max(l[2])).max().unwrap_or(0);
        let min_y = cluster.iter().map(|l| l[1].min(l[3])).min().unwrap_or(0);
        let max_y = cluster.iter().map(|l| l[1].max(l[3])).max().unwrap_or(0);

        let width = (max_x - min_x).max(if is_horizontal { 20 } else { 6 });
        let height = (max_y - min_y).max(if is_horizontal { 6 } else { 20 });
        let span = if is_horizontal { width } else { height };
        let minimum_span = 26.max((img_w.min(img_h) as f64 * 0.035) as i32);
        if cluster.len() < 2 && span < minimum_span {
            continue;
        }
        let region = NormalizedRectangle::new(
            min_x as f64 / img_w as f64,
            min_y as f64 / img_h as f64,
            width as f64 / img_w as f64,
            height as f64 / img_h as f64,
        ).clamp();
        if region.area() > 0.0002 && (region.width >= 0.025 || region.height >= 0.025) {
            groups.push(LineGroup { region, count: cluster.len() });
        }
    }

    groups
}

fn deduplicate_structural_regions(mut regions: Vec<LocalStructuralRegion>) -> Vec<LocalStructuralRegion> {
    regions.sort_by(|a, b| {
        b.confidence
            .partial_cmp(&a.confidence)
            .unwrap_or(std::cmp::Ordering::Equal)
            .then_with(|| {
                b.region
                    .area()
                    .partial_cmp(&a.region.area())
                    .unwrap_or(std::cmp::Ordering::Equal)
            })
    });
    let mut kept = Vec::new();

    for r in regions {
        let is_dup = kept.iter().any(|k: &LocalStructuralRegion| {
            k.region_type == r.region_type && k.region.calculate_iou(&r.region) > 0.80
        });
        if !is_dup {
            kept.push(r);
        }
    }

    kept.truncate(35);
    kept
}

fn analyze_color_regions(
    opencv: &OpenCv,
    image: &Mat,
    furniture_bounds: Option<&NormalizedRectangle>,
) -> Result<Vec<LocalColorRegion>, Box<dyn Error>> {
    let mut result = Vec::new();
    if image.is_empty() || image.width() < 20 || image.height() < 20 {
        return Ok(result);
    }

    let img_w = image.width();
    let img_h = image.height();
    let mut offset_x = 0.0;
    let mut offset_y = 0.0;
    let mut scale_x = 1.0;
    let mut scale_y = 1.0;

    let roi_source = if let Some(b) = furniture_bounds.filter(|b| b.area() > 0.05) {
        let clamped = b.clamp();
        let rx = (clamped.x * img_w as f64) as i32;
        let ry = (clamped.y * img_h as f64) as i32;
        let mut rw = 10.max((clamped.width * img_w as f64) as i32);
        let mut rh = 10.max((clamped.height * img_h as f64) as i32);

        if rx + rw > img_w { rw = img_w - rx; }
        if ry + rh > img_h { rh = img_h - ry; }

        if rw >= 20 && rh >= 20 {
            offset_x = rx as f64 / img_w as f64;
            offset_y = ry as f64 / img_h as f64;
            scale_x = rw as f64 / img_w as f64;
            scale_y = rh as f64 / img_h as f64;
            image.sub_mat(rx, ry, rw, rh)?
        } else {
            image.sub_mat(0, 0, img_w, img_h)?
        }
    } else {
        image.sub_mat(0, 0, img_w, img_h)?
    };

    let sample_size = 160.0;
    let sample_scale = (sample_size / roi_source.width() as f64).min(sample_size / roi_source.height() as f64);
    let sw = 16.max((roi_source.width() as f64 * sample_scale) as i32);
    let sh = 16.max((roi_source.height() as f64 * sample_scale) as i32);

    let sampled = opencv.resize(&roi_source, sw, sh, INTER_AREA)?;
    let lab = opencv.cvt_color(&sampled, COLOR_BGR2LAB)?;

    let total_pixels = (sw * sh) as usize;
    let mut points = vec![[0.0f32; 3]; total_pixels];

    for y in 0..sh {
        let row_ptr = lab.ptr_1d(y)?;
        for x in 0..sw {
            let px = unsafe { row_ptr.add((x * 3) as usize) };
            let idx = (y * sw + x) as usize;
            unsafe {
                points[idx][0] = *px as f32;
                points[idx][1] = *px.add(1) as f32;
                points[idx][2] = *px.add(2) as f32;
            }
        }
    }

    let k = 4;
    let (labels, centers) = opencv.kmeans(&points, k, 10, 1.0, 3)?;

    let mut cluster_counts = vec![0usize; k as usize];
    let mut min_x = vec![sw; k as usize];
    let mut min_y = vec![sh; k as usize];
    let mut max_x = vec![0; k as usize];
    let mut max_y = vec![0; k as usize];

    for y in 0..sh {
        for x in 0..sw {
            let label = labels[(y * sw + x) as usize] as usize;
            cluster_counts[label] += 1;
            if x < min_x[label] { min_x[label] = x; }
            if y < min_y[label] { min_y[label] = y; }
            if x > max_x[label] { max_x[label] = x; }
            if y > max_y[label] { max_y[label] = y; }
        }
    }

    let dominant_idx = cluster_counts
        .iter()
        .enumerate()
        .max_by_key(|&(_, count)| count)
        .map(|(idx, _)| idx)
        .unwrap_or(0);

    for i in 0..k as usize {
        let count = cluster_counts[i];
        let area_percentage = ((count as f64 / total_pixels as f64) * 1000.0).round() / 1000.0;
        if area_percentage < 0.02 {
            continue;
        }

        let l_val = centers[i][0] as f64;
        let a_val = centers[i][1] as f64;
        let b_val = centers[i][2] as f64;

        let std_l = ((l_val * 100.0 / 255.0) * 100.0).round() / 100.0;
        let std_a = ((a_val - 128.0) * 100.0).round() / 100.0;
        let std_b = ((b_val - 128.0) * 100.0).round() / 100.0;

        let rgb_hex = lab_to_rgb_hex(opencv, l_val.clamp(0.0, 255.0) as u8, a_val.clamp(0.0, 255.0) as u8, b_val.clamp(0.0, 255.0) as u8)?;

        let is_dominant = (i == dominant_idx) || (area_percentage >= 0.30);
        let chroma = (std_a * std_a + std_b * std_b).sqrt();
        let is_accent = !is_dominant
            && (area_percentage >= 0.03 && area_percentage <= 0.20)
            && (chroma > 15.0 || (std_l - 50.0).abs() > 35.0);

        let local_norm_x = min_x[i] as f64 / sw as f64;
        let local_norm_y = min_y[i] as f64 / sh as f64;
        let local_norm_w = 0.05f64.max((max_x[i] - min_x[i]) as f64 / sw as f64);
        let local_norm_h = 0.05f64.max((max_y[i] - min_y[i]) as f64 / sh as f64);

        let whole_x = offset_x + (local_norm_x * scale_x);
        let whole_y = offset_y + (local_norm_y * scale_y);
        let whole_w = local_norm_w * scale_x;
        let whole_h = local_norm_h * scale_y;
        let final_region = NormalizedRectangle::new(whole_x, whole_y, whole_w, whole_h).clamp();

        let conf = if is_dominant { 0.90 } else if is_accent { 0.78 } else { 0.65 };

        result.push(LocalColorRegion {
            region: final_region,
            dominant_lab: LabColor { l: std_l, a: std_a, b: std_b },
            representative_rgb: rgb_hex,
            area_percentage,
            is_dominant,
            is_accent_candidate: is_accent,
            confidence: conf,
        });
    }

    result.sort_by(|a, b| b.area_percentage.partial_cmp(&a.area_percentage).unwrap_or(std::cmp::Ordering::Equal));
    Ok(result)
}

fn lab_to_rgb_hex(opencv: &OpenCv, l: u8, a: u8, b: u8) -> Result<String, Box<dyn Error>> {
    let single_lab = opencv.new_mat_size(1, 1, 16 /* CV_8UC3 */)?;
    let row = single_lab.ptr_1d(0)?;
    unsafe {
        *row = l;
        *row.add(1) = a;
        *row.add(2) = b;
    }
    let single_bgr = opencv.cvt_color(&single_lab, COLOR_LAB2BGR)?;
    let bgr_ptr = single_bgr.ptr_1d(0)?;
    let blue = unsafe { *bgr_ptr };
    let green = unsafe { *bgr_ptr.add(1) };
    let red = unsafe { *bgr_ptr.add(2) };
    Ok(format!("#{red:02X}{green:02X}{blue:02X}"))
}

fn detect_hardware_candidates(
    opencv: &OpenCv,
    image: &Mat,
    furniture_bounds: Option<&NormalizedRectangle>,
) -> Result<Vec<HardwareCandidate>, Box<dyn Error>> {
    let mut candidates = Vec::new();
    if image.is_empty() || image.width() < 50 || image.height() < 50 {
        return Ok(candidates);
    }

    let img_w = image.width();
    let img_h = image.height();
    let total_area = (img_w * img_h) as f64;

    let gray = opencv.cvt_color(image, COLOR_BGR2GRAY)?;
    let kernel = opencv.get_structuring_element(MORPH_RECT, (25, 25))?;
    let top_hat = opencv.morphology_ex(&gray, MORPH_TOPHAT, &kernel)?;
    let black_hat = opencv.morphology_ex(&gray, MORPH_BLACKHAT, &kernel)?;

    let high_contrast = opencv.add(&top_hat, &black_hat)?;
    let thresh = opencv.threshold(&high_contrast, 25.0, 255.0, THRESH_BINARY)?;

    let contours = opencv.find_contours(&thresh, RETR_EXTERNAL, CHAIN_APPROX_SIMPLE)?;
    let mut boxes = Vec::new();

    for c in contours {
        let area = opencv.contour_area(&c);
        let area_ratio = area / total_area;
        if area_ratio < 0.0001 || area_ratio > 0.04 {
            continue;
        }

        let bbox = opencv.bounding_rect(&c);
        if bbox.width < 3 || bbox.height < 3 {
            continue;
        }

        let norm_x = bbox.x as f64 / img_w as f64;
        let norm_y = bbox.y as f64 / img_h as f64;
        let norm_w = bbox.width as f64 / img_w as f64;
        let norm_h = bbox.height as f64 / img_h as f64;
        let norm_box = NormalizedRectangle::new(norm_x, norm_y, norm_w, norm_h).clamp();

        if let Some(b) = furniture_bounds.filter(|b| b.area() > 0.10) {
            let margin = 0.08;
            if norm_box.right() < b.x - margin
                || norm_box.x > b.right() + margin
                || norm_box.bottom() < b.y - margin
                || norm_box.y > b.bottom() + margin
            {
                continue;
            }
        }

        let roi = high_contrast.sub_mat(bbox.x, bbox.y, bbox.width, bbox.height)?;
        let mean_c = opencv.mean(&roi, None)?;
        let contrast_score = ((mean_c.v0 / 255.0 * 2.0).clamp(0.1, 1.0) * 1000.0).round_ties_even() / 1000.0;

        let aspect = norm_box.width / 0.001f64.max(norm_box.height);
        let (orientation, geom_type) = if aspect > 2.5 {
            ("horizontal", "small_elongated_segment")
        } else if aspect < 0.4 {
            ("vertical", "small_elongated_segment")
        } else if contrast_score > 0.5 {
            ("point", "metallic_highlight")
        } else {
            ("neutral", "hardware_candidate")
        };

        boxes.push((norm_box, contrast_score, orientation, geom_type));
    }

    let repeat_groups = identify_repeat_groups(&boxes);
    let mut indexed: Vec<(usize, (NormalizedRectangle, f64, &'static str, &'static str))> =
        boxes.into_iter().enumerate().collect();
    indexed.sort_by(|a, b| b.1.1.partial_cmp(&a.1.1).unwrap_or(std::cmp::Ordering::Equal));

    let mut cand_id = 1;
    for (orig_idx, (box_rect, contrast, orientation, geom_type)) in indexed.into_iter().take(12) {
        let conf = 0.80f64.min(0.40 + (contrast * 0.35));
        let repeat_id = repeat_groups.get(&orig_idx).cloned();

        candidates.push(HardwareCandidate {
            id: format!("hw_{}", cand_id),
            region: box_rect,
            geometry_type: geom_type.to_string(),
            confidence: (conf * 1000.0).round_ties_even() / 1000.0,
            orientation: orientation.to_string(),
            contrast_score: contrast,
            repeat_group_id: repeat_id,
        });
        cand_id += 1;
    }

    Ok(candidates)
}

fn identify_repeat_groups(
    items: &[(NormalizedRectangle, f64, &'static str, &'static str)],
) -> HashMap<usize, String> {
    let mut result = HashMap::new();
    let mut group_id = 1;

    for i in 0..items.len() {
        let a = items[i].0;
        let mut members = vec![i];

        for j in i + 1..items.len() {
            let b = items[j].0;
            let w_ratio = a.width / 0.001f64.max(b.width);
            let h_ratio = a.height / 0.001f64.max(b.height);

            if w_ratio > 0.65 && w_ratio < 1.5 && h_ratio > 0.65 && h_ratio < 1.5 {
                let x_diff = (a.x - b.x).abs();
                let y_diff = (a.y - b.y).abs();
                if x_diff < 0.05 || y_diff < 0.05 {
                    members.push(j);
                }
            }
        }

        if members.len() >= 2 {
            let name = format!("hw_group_{}", group_id);
            group_id += 1;
            for m in members {
                result.entry(m).or_insert_with(|| name.clone());
            }
        }
    }

    result
}

fn detect_protected_absence(
    opencv: &OpenCv,
    path: &Path,
    bounds: Option<&NormalizedRectangle>,
    conf: f64,
    structural_regions: &[LocalStructuralRegion],
) -> Result<Vec<ProtectedAbsenceRegion>, Box<dyn Error>> {
    let b = match bounds {
        Some(b) if conf >= 0.70 && b.bottom() < 0.90 => *b,
        _ => return Ok(Vec::new()),
    };

    let im = opencv.imread(path, 0 /* Grayscale */)?;
    let img_w = im.width();
    let img_h = im.height();

    let bottom = b.bottom();
    let r_height = 0.30f64.min(1.0 - bottom);
    let r = ProtectedRegion {
        x: b.x,
        y: bottom,
        width: b.width,
        height: r_height,
        region_type: "open_scene".to_string(),
        description: "Contiguous low-structure region below furniture envelope".to_string(),
        importance: 1.0,
    };

    let rx = (r.x * img_w as f64) as i32;
    let ry = (r.y * img_h as f64) as i32;
    let rw = 1.max((r.width * img_w as f64) as i32);
    let rh = 1.max((r.height * img_h as f64) as i32);

    let roi = im.sub_mat(rx, ry, rw, rh)?;
    let edges = opencv.canny(&roi, 60.0, 140.0, 3)?;
    let edge_bytes = edges.to_bytes()?;
    let non_zero = edge_bytes.iter().filter(|&&p| p > 0).count();
    let density = non_zero as f64 / (rw * rh) as f64;

    if density > 0.08 {
        return Ok(Vec::new());
    }

    Ok(vec![ProtectedAbsenceRegion {
        constraint_id: "absence_below_furniture_envelope".to_string(),
        region: r,
        absence_type: "NoFurnitureVolume".to_string(),
        confidence: 0.85,
        adjacent_furniture_ids: structural_regions.iter().map(|s| s.id.clone()).collect(),
        source_evidence: "High-confidence furniture envelope terminates above a contiguous low-structure scene region.".to_string(),
        strict: true,
    }])
}

fn detect_persistent_scene_details(
    opencv: &OpenCv,
    path: &Path,
    bounds: Option<&NormalizedRectangle>,
) -> Result<Vec<SceneDetailCandidate>, Box<dyn Error>> {
    let b = match bounds {
        Some(b) => *b,
        None => return Ok(Vec::new()),
    };

    let im = opencv.imread(path, 0 /* Grayscale */)?;
    let img_w = im.width();
    let img_h = im.height();
    let total_area = (img_w * img_h) as f64;

    let edges = opencv.canny(&im, 70.0, 160.0, 3)?;
    let contours = opencv.find_contours(&edges, RETR_EXTERNAL, CHAIN_APPROX_SIMPLE)?;
    let mut outp = Vec::new();

    for q in contours {
        let r = opencv.bounding_rect(&q);
        let a = (r.width * r.height) as f64;
        if a < 80.0 || a > total_area * 0.01 {
            continue;
        }

        let nx = r.x as f64 / img_w as f64;
        let ny = r.y as f64 / img_h as f64;
        let nw = r.width as f64 / img_w as f64;
        let nh = r.height as f64 / img_h as f64;

        let near = (nx - b.right()).abs() < 0.15 || (ny - b.bottom()).abs() < 0.15;
        if !near || nw / nh > 3.0 || nh / nw > 3.0 {
            continue;
        }

        outp.push(SceneDetailCandidate {
            candidate_id: format!("persistent_scene_detail_{}", outp.len() + 1),
            region: ProtectedRegion {
                x: nx,
                y: ny,
                width: nw,
                height: nh,
                region_type: "persistent_scene_detail".to_string(),
                description: "Compact high-contrast scene detail".to_string(),
                importance: 0.9,
            },
            confidence: 0.82,
            contrast_score: 0.8,
            boundary_strength: 0.8,
            shape_descriptor: "compact_contour".to_string(),
            attachment_context: "adjacent_to_furniture".to_string(),
            source_evidence: "Compact contour adjacent to high-confidence furniture envelope.".to_string(),
            strict: true,
        });
        if outp.len() >= 8 {
            break;
        }
    }

    Ok(outp)
}

fn extract_scene_color_references(
    opencv: &OpenCv,
    image: &Mat,
    bounds: Option<&NormalizedRectangle>,
) -> Result<Vec<SceneColorReference>, Box<dyn Error>> {
    let mut references = Vec::new();
    if image.is_empty() {
        return Ok(references);
    }

    let default_bounds = NormalizedRectangle::new(0.1, 0.15, 0.8, 0.6);
    let b = bounds.unwrap_or(&default_bounds);

    let lower_y1 = 0.95f64.min(b.y + b.height + 0.04);
    let lower_h = 0.20f64.min(0.98 - lower_y1);

    if lower_h >= 0.08 {
        let wall_box = NormalizedRectangle::new(0.25, lower_y1, 0.50, lower_h);
        if let Some(r) = analyze_candidate_region(opencv, image, wall_box, "scene_wall_lower", "Wall")? {
            references.push(r);
        }
    } else {
        let side_box = if b.x >= 0.15 {
            Some(NormalizedRectangle::new(0.02, 0.25, 0.18f64.min(b.x - 0.03), 0.50))
        } else if b.right() <= 0.85 {
            Some(NormalizedRectangle::new(b.right() + 0.03, 0.25, 0.18f64.min(0.98 - b.right() - 0.03), 0.50))
        } else {
            None
        };

        if let Some(sb) = side_box.filter(|s| s.area() >= 0.03 && b.calculate_iou(s) <= 0.05) {
            if let Some(r) = analyze_candidate_region(opencv, image, sb, "scene_wall_flank", "Wall")? {
                references.push(r);
            }
        }
    }

    if b.y >= 0.12 {
        let upper_h = 0.12f64.min(b.y - 0.02);
        let upper_box = NormalizedRectangle::new(0.25, 0.02, 0.50, upper_h);
        if let Some(r) = analyze_candidate_region(opencv, image, upper_box, "scene_wall_upper", "Wall")? {
            references.push(r);
        }
    } else {
        let probe_box = NormalizedRectangle::new(0.25, 0.02, 0.50, 0.10);
        if let Some(r) = analyze_candidate_region(opencv, image, probe_box, "scene_wall_upper", "Wall")? {
            references.push(r);
        }
    }

    Ok(references)
}

fn analyze_candidate_region(
    opencv: &OpenCv,
    image: &Mat,
    norm_box: NormalizedRectangle,
    region_id: &str,
    role: &str,
) -> Result<Option<SceneColorReference>, Box<dyn Error>> {
    let img_w = image.width();
    let img_h = image.height();

    let x = ((norm_box.x * img_w as f64) as i32).clamp(0, img_w - 1);
    let y = ((norm_box.y * img_h as f64) as i32).clamp(0, img_h - 1);
    let w = ((norm_box.width * img_w as f64) as i32).clamp(1, img_w - x);
    let h = ((norm_box.height * img_h as f64) as i32).clamp(1, img_h - y);

    if w < 10 || h < 10 {
        return Ok(None);
    }

    let crop = image.sub_mat(x, y, w, h)?;
    let lab = opencv.cvt_color(&crop, COLOR_BGR2LAB)?;

    let mut points = Vec::new();
    let rows = lab.rows();
    let cols = lab.cols();

    for py in (0..rows).step_by(3) {
        let row_ptr = lab.ptr_1d(py)?;
        for px in (0..cols).step_by(3) {
            let ptr = unsafe { row_ptr.add((px * 3) as usize) };
            let l_raw = unsafe { *ptr } as f64;
            let a_raw = unsafe { *ptr.add(1) } as f64;
            let b_raw = unsafe { *ptr.add(2) } as f64;

            let l_val = l_raw * 100.0 / 255.0;
            let a_val = a_raw - 128.0;
            let b_val = b_raw - 128.0;

            if l_val >= 25.0 && l_val <= 245.0 {
                points.push((l_val, a_val, b_val));
            }
        }
    }

    if points.len() < 50 {
        return Ok(None);
    }

    points.sort_by(|p1, p2| p1.0.partial_cmp(&p2.0).unwrap_or(std::cmp::Ordering::Equal));
    let trim_count = (points.len() as f64 * 0.10) as usize;
    let trimmed = if points.len() > 2 * trim_count {
        &points[trim_count..points.len() - trim_count]
    } else {
        &points[..]
    };

    let avg_l = ((trimmed.iter().map(|p| p.0).sum::<f64>() / trimmed.len() as f64) * 100.0).round() / 100.0;
    let avg_a = ((trimmed.iter().map(|p| p.1).sum::<f64>() / trimmed.len() as f64) * 100.0).round() / 100.0;
    let avg_b = ((trimmed.iter().map(|p| p.2).sum::<f64>() / trimmed.len() as f64) * 100.0).round() / 100.0;

    let var_sum: f64 = trimmed.iter().map(|p| (p.0 - avg_l).powi(2) + (p.2 - avg_b).powi(2)).sum();
    let variance = (((var_sum / trimmed.len() as f64).sqrt()) * 100.0).round() / 100.0;
    if variance > 25.0 {
        return Ok(None);
    }

    let chroma = (((avg_a * avg_a + avg_b * avg_b).sqrt()) * 100.0).round() / 100.0;
    let hue_deg = ((((avg_b.atan2(avg_a) * 180.0 / PI) + 360.0) % 360.0) * 10.0).round() / 10.0;

    let (warm_cool_bias, hue_family, authority, conflict_detected) =
        if avg_a < -1.8 || (hue_deg >= 105.0 && hue_deg <= 175.0 && avg_a < 0.0) {
            let auth = if chroma >= 5.0 && variance <= 12.0 { 0 } else { 1 };
            ("Cool", "green_tone", auth, false)
        } else if avg_b <= -2.5 || (hue_deg > 200.0 && hue_deg < 300.0) {
            ("Cool", "cool_grey", 1, false)
        } else if avg_b >= 1.2 && avg_a >= -0.8 && (hue_deg <= 100.0 || hue_deg >= 330.0) {
            let fam = if avg_l >= 50.0 && avg_b <= 25.0 { "warm_beige_taupe" } else { "warm_amber_wood" };
            let auth = if variance <= 12.0 && chroma >= 5.0 { 0 } else { 1 };
            ("Warm", fam, auth, false)
        } else if chroma < 2.0 {
            ("Neutral", "neutral_grey_white", 1, false)
        } else {
            ("Neutral", "observed_surface_tone", 2, true)
        };

    let raw_l = (avg_l * 255.0 / 100.0).clamp(0.0, 255.0) as u8;
    let raw_a = (avg_a + 128.0).clamp(0.0, 255.0) as u8;
    let raw_b = (avg_b + 128.0).clamp(0.0, 255.0) as u8;
    let rgb_hex = lab_to_rgb_hex(opencv, raw_l, raw_a, raw_b)?;

    let conf = if authority == 0 { 0.88 } else if authority == 1 { 0.65 } else { 0.35 };

    Ok(Some(SceneColorReference {
        region_id: region_id.to_string(),
        region: ProtectedRegion {
            x: norm_box.x,
            y: norm_box.y,
            width: norm_box.width,
            height: norm_box.height,
            region_type: "permanent_scene_surface".to_string(),
            description: format!("{role} permanent surface ({hue_family})"),
            importance: 0.95,
        },
        role: role.to_string(),
        reference_lab: LabColor { l: avg_l, a: avg_a, b: avg_b },
        reference_rgb: rgb_hex,
        hue_family: hue_family.to_string(),
        warm_cool_bias: warm_cool_bias.to_string(),
        chroma,
        hue_degrees: hue_deg,
        region_variance: variance,
        confidence: conf,
        authority,
        color_conflict_detected: conflict_detected,
        protected: true,
        allowed_luminance_adjustment: true,
        prohibit_neutralization: warm_cool_bias == "Warm",
        source_evidence: format!(
            "Uniform permanent surface detected in open scene area (L*={:.2}, a*={:.2}, b*={:.2}, Chroma={:.2}, Hue={:.1}°, variance={:.2}).",
            avg_l, avg_a, avg_b, chroma, hue_deg, variance
        ),
    }))
}

struct ConflictResult {
    conflicts: Vec<ContractConflict>,
    authority_records: Vec<ContractAuthorityRecord>,
    resolved_scene_colors: Vec<SceneColorReference>,
    envelope_authority: u8,
}

fn detect_and_resolve_conflicts(
    bounds: Option<&NormalizedRectangle>,
    furniture_confidence: f64,
    structural_regions: &[LocalStructuralRegion],
    scene_colors: &[SceneColorReference],
    detected_objects: &[Detection],
    scene_objects: &[Detection],
    persistent_details: &[SceneDetailCandidate],
    hardware_candidates: &[HardwareCandidate],
) -> ConflictResult {
    let mut conflicts = Vec::new();
    let mut authority_records = Vec::new();
    let mut resolved_scene_colors = Vec::new();

    let envelope_authority: u8;

    if bounds.is_none() {
        envelope_authority = 2; // Uncertain
        authority_records.push(ContractAuthorityRecord {
            constraint_id: "furniture_envelope".to_string(),
            kind: "FurnitureEnvelope".to_string(),
            confidence: 0.20,
            authority: 2,
            source_evidence: "No distinct furniture boundary could be isolated.".to_string(),
            reason: "Furniture boundary absent or unresolvable.".to_string(),
            conflict_detected: false,
            conflict_reason: None,
            prompt_statement: "Do not infer furniture outside clearly observed structural regions; use the entire original photograph as visual truth.".to_string(),
        });
    } else {
        let b = bounds.unwrap();
        let total_span_x = if !structural_regions.is_empty() {
            let min_x = structural_regions.iter().map(|r| r.region.x).fold(1.0, f64::min);
            let max_x = structural_regions.iter().map(|r| r.region.right()).fold(0.0, f64::max);
            max_x - min_x
        } else {
            0.0
        };

        let is_low_coverage = b.width < 0.35
            || b.area() < 0.22
            || (b.x > 0.65 && b.width < 0.35)
            || (b.right() < 0.35 && b.width < 0.35)
            || (total_span_x > 0.60 && b.width < total_span_x * 0.60)
            || furniture_confidence < 0.60;

        if is_low_coverage {
            envelope_authority = 2;
            let conflict_desc = format!(
                "Proposed furniture envelope [{:.2}, {:.2}, {:.2}, {:.2}] captures suspiciously small fraction of scene (Width={:.2}, Area={:.2}, Conf={:.2}).",
                b.x, b.y, b.width, b.height, b.width, b.area(), furniture_confidence
            );
            conflicts.push(ContractConflict {
                conflict_id: "conflict_envelope_low_coverage".to_string(),
                conflict_type: "LowCoverageFurnitureEnvelope".to_string(),
                description: conflict_desc.clone(),
                affected_constraint_ids: vec!["furniture_envelope".to_string()],
                resolution_applied: "Downgraded envelope authority to Uncertain. Forbidden strict envelope assertion. Gemini must use the entire source image as visual truth.".to_string(),
            });

            authority_records.push(ContractAuthorityRecord {
                constraint_id: "furniture_envelope".to_string(),
                kind: "FurnitureEnvelope".to_string(),
                confidence: furniture_confidence,
                authority: 2,
                source_evidence: format!("Low coverage detection: Bounds=[{:.2}, {:.2}, {:.2}, {:.2}], Conf={:.2}", b.x, b.y, b.width, b.height, furniture_confidence),
                reason: "Low coverage envelope cannot become Strict.".to_string(),
                conflict_detected: true,
                conflict_reason: Some(conflict_desc),
                prompt_statement: "Do not infer furniture outside clearly observed structural regions; use the entire original photograph as visual truth.".to_string(),
            });
        } else {
            let conf_auth = if furniture_confidence >= 0.75 { 0 } else { 1 };
            // The coverage check sets envelope authority independently of the evidence record.
            envelope_authority = 0;
            authority_records.push(ContractAuthorityRecord {
                constraint_id: "furniture_envelope".to_string(),
                kind: "FurnitureEnvelope".to_string(),
                confidence: furniture_confidence,
                authority: conf_auth,
                source_evidence: format!("Verified coherent envelope [{:.2}, {:.2}, {:.2}, {:.2}] with confidence {:.2}.", b.x, b.y, b.width, b.height, furniture_confidence),
                reason: if conf_auth == 0 { "High-confidence structural bounding.".to_string() } else { "Moderate-confidence structural bounding.".to_string() },
                conflict_detected: false,
                conflict_reason: None,
                prompt_statement: format!("Preserve detected furniture outer boundary at [{:.2}, {:.2}, {:.2}, {:.2}].", b.x, b.y, b.width, b.height),
            });
        }
    }

    for sc in scene_colors {
        let is_green_measured = sc.reference_lab.a < -1.8 || (sc.hue_degrees >= 105.0 && sc.hue_degrees <= 175.0 && sc.reference_lab.a <= 0.0);
        let is_very_low_chroma = sc.chroma < 4.5;
        let is_high_variance = sc.region_variance > 18.0;

        let sc_rect = NormalizedRectangle::new(sc.region.x, sc.region.y, sc.region.width, sc.region.height);
        let overlaps_furniture = bounds.map(|b| b.calculate_iou(&sc_rect) > 0.10).unwrap_or(false);

        let hf_lower = sc.hue_family.to_lowercase();
        let is_semantic_warm = hf_lower.contains("warm") || hf_lower.contains("beige") || hf_lower.contains("amber");

        let localization_uncertain = envelope_authority == 2;
        let is_color_contradiction = (is_semantic_warm && is_green_measured)
            || (is_semantic_warm && is_very_low_chroma)
            || overlaps_furniture
            || is_high_variance;

        if is_color_contradiction || localization_uncertain {
            let reason = if is_semantic_warm && is_green_measured {
                format!("Semantic label '{}' conflicts with measured green spectrum (a*={:.1}, Hue={:.1}°).", sc.hue_family, sc.reference_lab.a, sc.hue_degrees)
            } else if overlaps_furniture {
                format!("Sample region [{:.2},{:.2},{:.2},{:.2}] overlaps furniture body.", sc.region.x, sc.region.y, sc.region.width, sc.region.height)
            } else if is_very_low_chroma {
                format!("Chroma ({:.1}) is too low to support a strict semantic warm hue label.", sc.chroma)
            } else if is_high_variance {
                format!("Surface variance ({:.1}) is too high for strict color constraint.", sc.region_variance)
            } else {
                "Furniture envelope localization is uncertain, so a scene-color sample derived relative to that envelope cannot become strict.".to_string()
            };

            let conflict_type = if is_color_contradiction { "SemanticColorConflict" } else { "UncertainSceneColorLocalization" };
            conflicts.push(ContractConflict {
                conflict_id: format!("conflict_color_{}", sc.region_id),
                conflict_type: conflict_type.to_string(),
                description: reason.clone(),
                affected_constraint_ids: vec![sc.region_id.clone()],
                resolution_applied: "Downgraded color authority to Uncertain. Suppressed semantic color naming. Prompt emits source-preservation instruction.".to_string(),
            });

            authority_records.push(ContractAuthorityRecord {
                constraint_id: sc.region_id.clone(),
                kind: "SceneColorReference".to_string(),
                confidence: sc.confidence.min(0.40),
                authority: 2, // Uncertain
                source_evidence: format!("Measured Lab=[{:.1}, {:.1}, {:.1}], Chroma={:.1}, Hue={:.1}°", sc.reference_lab.l, sc.reference_lab.a, sc.reference_lab.b, sc.chroma, sc.hue_degrees),
                reason: reason.clone(),
                conflict_detected: true,
                conflict_reason: Some(reason),
                prompt_statement: "The wall color could not be determined reliably. Preserve the original observed wall color identity; do not recolor it.".to_string(),
            });

            let mut resolved = sc.clone();
            resolved.hue_family = "observed_surface_tone".to_string();
            resolved.warm_cool_bias = "Neutral".to_string();
            resolved.authority = 2;
            resolved.color_conflict_detected = true;
            resolved.prohibit_neutralization = false;
            resolved_scene_colors.push(resolved);
        } else {
            let auth = if sc.confidence >= 0.80 { 0 } else { 1 };
            authority_records.push(ContractAuthorityRecord {
                constraint_id: sc.region_id.clone(),
                kind: "SceneColorReference".to_string(),
                confidence: sc.confidence,
                authority: auth,
                source_evidence: format!("Measured Lab=[{:.1}, {:.1}, {:.1}], Chroma={:.1}, Hue={:.1}°", sc.reference_lab.l, sc.reference_lab.a, sc.reference_lab.b, sc.chroma, sc.hue_degrees),
                reason: "Measured CIELAB and hue family are consistent with observed scene surface.".to_string(),
                conflict_detected: false,
                conflict_reason: None,
                prompt_statement: format!("Preserve permanent {} surface color ({}, {} tone).", sc.role, sc.hue_family, sc.warm_cool_bias),
            });
            let mut resolved = sc.clone();
            resolved.authority = auth;
            resolved.color_conflict_detected = false;
            resolved_scene_colors.push(resolved);
        }
    }

    let permanent_fixture_classes: HashSet<&str> = [
        "switch", "outlet", "plug", "countertop", "counter", "sink", "faucet", "tap",
        "handle", "hinge", "knob", "pull", "cabinet", "drawer", "door", "shelf",
        "wall", "floor", "ceiling", "window", "mirror", "backsplash", "cooktop", "stove"
    ].into_iter().collect();

    let removable_clutter_classes: HashSet<&str> = [
        "bottle", "cup", "wine glass", "bowl", "plate", "bag", "handbag", "backpack",
        "suitcase", "stool", "sack", "box", "package", "packaging", "container",
        "rag", "cloth", "towel", "tool", "sponge", "debris", "can", "pan", "pot"
    ].into_iter().collect();

    let mut seen_ids = HashSet::new();
    let all_objects: Vec<_> = detected_objects
        .iter()
        .chain(scene_objects.iter())
        .filter(|o| seen_ids.insert(o.id.clone()))
        .collect();

    for obj in all_objects {
        let class_lower = obj.class_name.to_lowercase();
        let is_fixture = permanent_fixture_classes.contains(class_lower.as_str());
        let is_clutter_class = removable_clutter_classes.contains(class_lower.as_str());

        let obj_rect = NormalizedRectangle::new(obj.region.x as f64, obj.region.y as f64, obj.region.width as f64, obj.region.height as f64);
        let overlaps_persistent = persistent_details.iter().any(|d| {
            NormalizedRectangle::new(d.region.x, d.region.y, d.region.width, d.region.height).calculate_iou(&obj_rect) > 0.10
        });
        let overlaps_furniture = bounds.map(|b| b.calculate_iou(&obj_rect) > 0.15).unwrap_or(false);

        if is_fixture || overlaps_persistent {
            authority_records.push(ContractAuthorityRecord {
                constraint_id: obj.id.clone(),
                kind: "PermanentSceneElement".to_string(),
                confidence: 0.85f64.max(obj.confidence as f64),
                authority: 0, // Strict
                source_evidence: format!("Class={}, Region=[{:.2},{:.2},{:.2},{:.2}]", obj.class_name, obj.region.x, obj.region.y, obj.region.width, obj.region.height),
                reason: if is_fixture { "Object is a permanent architectural/furniture fixture.".to_string() } else { "Object overlaps verified persistent scene detail.".to_string() },
                conflict_detected: false,
                conflict_reason: None,
                prompt_statement: format!("Preserve permanent element '{}' at [{:.2},{:.2},{:.2},{:.2}]. Do not remove.", obj.class_name, obj.region.x, obj.region.y, obj.region.width, obj.region.height),
            });
        } else if overlaps_furniture && is_clutter_class {
            let conflict_desc = format!("Object '{}' was detected as clutter but overlaps furniture bounds with IoU > 0.15.", obj.class_name);
            conflicts.push(ContractConflict {
                conflict_id: format!("conflict_clutter_overlap_{}", obj.id),
                conflict_type: "RemovableClutterFurnitureOverlap".to_string(),
                description: conflict_desc.clone(),
                affected_constraint_ids: vec![obj.id.clone()],
                resolution_applied: "Downgraded from StrictCleanup to AdvisoryCleanupAllowed or Uncertain to protect furniture continuity.".to_string(),
            });

            let auth = if obj.confidence >= 0.70 { 4 } else { 2 }; // AdvisoryCleanupAllowed = 4, Uncertain = 2
            authority_records.push(ContractAuthorityRecord {
                constraint_id: obj.id.clone(),
                kind: "SceneObjectClutter".to_string(),
                confidence: obj.confidence as f64,
                authority: auth,
                source_evidence: format!("Class={}, Conf={:.2}, OverlapIoU={:.2}", obj.class_name, obj.confidence, bounds.map(|b| b.calculate_iou(&obj_rect)).unwrap_or(0.0)),
                reason: "Object overlaps furniture body; strict removal prohibited to prevent geometric destruction.".to_string(),
                conflict_detected: true,
                conflict_reason: Some(conflict_desc),
                prompt_statement: "Remove only if clearly temporary and removal does not require reconstructing furniture.".to_string(),
            });
        } else if is_clutter_class {
            let auth = if obj.confidence >= 0.65 { 3 } else { 4 }; // StrictCleanupAllowed = 3, AdvisoryCleanupAllowed = 4
            authority_records.push(ContractAuthorityRecord {
                constraint_id: obj.id.clone(),
                kind: "SceneObjectClutter".to_string(),
                confidence: obj.confidence as f64,
                authority: auth,
                source_evidence: format!("Class={}, Conf={:.2}, Region=[{:.2},{:.2},{:.2},{:.2}]", obj.class_name, obj.confidence, obj.region.x, obj.region.y, obj.region.width, obj.region.height),
                reason: if auth == 3 { "Generic temporary object unattached to furniture with high confidence.".to_string() } else { "Candidate temporary object with moderate confidence.".to_string() },
                conflict_detected: false,
                conflict_reason: None,
                prompt_statement: if auth == 3 { format!("Safely remove temporary non-structural clutter: {}.", obj.class_name) } else { format!("Remove candidate temporary {} only if clearly non-structural.", obj.class_name) },
            });
        }
    }

    for hw in hardware_candidates {
        let auth = if hw.confidence >= 0.70 { 0 } else { 1 };
        authority_records.push(ContractAuthorityRecord {
            constraint_id: hw.id.clone(),
            kind: "HardwareCandidate".to_string(),
            confidence: hw.confidence,
            authority: auth,
            source_evidence: format!("Hardware detection at [{:.2},{:.2},{:.2},{:.2}], Conf={:.2}", hw.region.x, hw.region.y, hw.region.width, hw.region.height, hw.confidence),
            reason: if auth == 0 { "High-confidence localized hardware candidate.".to_string() } else { "Medium-confidence hardware candidate.".to_string() },
            conflict_detected: false,
            conflict_reason: None,
            prompt_statement: format!("Preserve hardware candidate {} at [{:.2},{:.2},{:.2},{:.2}].", hw.id, hw.region.x, hw.region.y, hw.region.width, hw.region.height),
        });
    }

    ConflictResult {
        conflicts,
        authority_records,
        resolved_scene_colors,
        envelope_authority,
    }
}

fn complete_contract_regions(contract: &mut Value) {
    fn add_geometry(value: &mut Value) {
        if let Ok(region) = serde_json::from_value::<NormalizedRectangle>(value.clone()) {
            value["right"] = json!(region.right());
            value["bottom"] = json!(region.bottom());
            value["area"] = json!(region.area());
        }
    }
    add_geometry(&mut contract["furnitureBounds"]);
    for name in ["furnitureRegions", "structuralRegions", "hardware", "colorRegions", "materialHints", "cleanupTargets"] {
        for item in contract[name].as_array_mut().into_iter().flatten() {
            add_geometry(&mut item["region"]);
            if name == "structuralRegions" {
                let tag = match item["regionType"].as_str() {
                    Some("StructuralPanelCandidate") => 0,
                    Some("HorizontalDivision") => 1,
                    Some("VerticalDivision") => 2,
                    Some("RectangularComponentCandidate") => 3,
                    Some("ShelfCandidate") => 4,
                    Some("DoorLikeRegion") => 5,
                    Some("DrawerLikeRegion") => 6,
                    Some("LargeFurnitureRegion") => 7,
                    _ => 8,
                };
                item["regionType"] = json!(tag);
            }
        }
    }
}

fn adapt_canonical_contract(local: &Value, file_name: &str, source_sha256: &str) -> Value {
    let auth_records = local["authorityRecords"].as_array().cloned().unwrap_or_default();
    let strict_cleanup_ids: HashSet<String> = auth_records
        .iter()
        .filter(|r| r["authority"] == 3) // StrictCleanupAllowed = 3
        .filter_map(|r| r["constraintId"].as_str().map(|s| s.to_string()))
        .collect();

    let scene_objects = project_scene_objects(local);
    let cleanup_targets: Vec<_> = scene_objects
        .iter()
        .filter(|o| {
            let id = o["id"].as_str().unwrap_or("");
            o["isRemovable"] == true && strict_cleanup_ids.contains(id)
        })
        .map(|o| json!({
            "cleanupTargetId": o["id"],
            "region": o["region"],
            "authority": 3,
            "expectedRemoval": true,
            "observedAfterRestoration": false,
            "cleanupStatus": 1,
            "remainingPixelsRatio": 0.0,
            "details": o["description"],
        }))
        .collect();

    let structural = local["structuralRegions"].as_array().cloned().unwrap_or_default();
    let hardware = local["hardwareCandidates"].as_array().cloned().unwrap_or_default();
    let color_regions = local["colorRegions"].as_array().cloned().unwrap_or_default();
    let material_hints = local["materialHints"].as_array().cloned().unwrap_or_default();

    let avg = |arr: &[Value]| -> f64 {
        if arr.is_empty() { 0.0 } else {
            let sum: f64 = arr.iter().filter_map(|v| v["confidence"].as_f64()).sum();
            sum / arr.len() as f64
        }
    };

    let status_num = local["status"].as_i64().unwrap_or(0);
    let status = ["Success", "Partial", "Failed", "ModelUnavailable"]
        .get(status_num as usize).unwrap_or(&"Failed");
    let policy_ver = local["authorityPolicyVersion"].as_str().unwrap_or("contract-authority-v2");
    let bounds = serde_json::from_value::<NormalizedRectangle>(local["furnitureBounds"].clone())
        .unwrap_or_else(|_| NormalizedRectangle::new(0.05, 0.05, 0.90, 0.90));
    let geometry = format!(
        "Locally observed furniture structural boundary at [{:.2}, {:.2}, {:.2}, {:.2}] with {} structural regions and {} candidate hardware elements.",
        bounds.x, bounds.y, bounds.width, bounds.height, structural.len(), hardware.len(),
    );

    json!({
        "contractVersion": "product-baseline-v1",
        "sourceIdentity": {
            "fileName": file_name,
            "sha256": source_sha256.to_ascii_uppercase(),
            "authority": 0, // Strict
        },
        "analysisSource": 0, // Local
        "furnitureType": "furniture assembly (locally detected candidate)",
        "geometryDescription": geometry,
        "confidence": local["localConfidence"],
        "furnitureBounds": local["furnitureBounds"],
        "furnitureEnvelopeAuthority": local["furnitureEnvelopeAuthority"],
        "furnitureRegions": local["furnitureRegionCandidates"],
        "structuralRegions": structural,
        "hardware": hardware,
        "materialHints": material_hints,
        "colorRegions": color_regions,
        "sceneObjects": scene_objects,
        "cleanupTargets": cleanup_targets,
        "protectedAbsenceRegions": local["protectedAbsenceRegions"],
        "negativeSpaceRegions": local["negativeSpaceRegions"].as_array().cloned().unwrap_or_default(),
        "persistentSceneDetails": local["persistentSceneDetails"],
        "sceneColorReferences": local["sceneColorReferences"],
        "componentCardinalityConstraints": [],
        "hardwareAbsenceConstraints": [],
        "authorityRecords": local["authorityRecords"],
        "conflicts": local["conflicts"],
        "confidenceMetadata": {
            "overall": local["localConfidence"],
            "furniture": local["furnitureConfidence"],
            "structure": avg(&structural),
            "components": avg(&hardware),
            "scene": avg(&scene_objects),
            "materials": avg(&material_hints),
            "colors": avg(&color_regions),
            "evidenceSummary": format!("Local analysis status: {status}; authority policy: {policy_ver}."),
        }
    })
}

fn project_scene_objects(local: &Value) -> Vec<Value> {
    let bounds = serde_json::from_value::<NormalizedRectangle>(local["furnitureBounds"].clone())
        .unwrap_or_else(|_| NormalizedRectangle::new(0.05, 0.05, 0.90, 0.90));
    let mut ids = HashSet::new();
    let mut projected = Vec::new();
    for object in local["sceneObjects"].as_array().into_iter().flatten() {
        let id = object["id"].as_str().unwrap_or_default();
        if !ids.insert(id) {
            continue;
        }
        let class_name = object["className"].as_str().unwrap_or_default();
        let class = class_name.to_ascii_lowercase();
        let Ok(region) = serde_json::from_value::<NormalizedRectangle>(object["region"].clone()) else {
            continue;
        };
        let permanent_fixture = matches!(class.as_str(), "switch" | "outlet" | "plug" | "countertop" | "counter"
            | "sink" | "faucet" | "tap" | "handle" | "hinge" | "knob" | "pull" | "cabinet"
            | "drawer" | "door" | "shelf" | "wall" | "floor" | "ceiling" | "window" | "mirror"
            | "backsplash" | "cooktop" | "stove");
        let persistent = local["persistentSceneDetails"].as_array().into_iter().flatten()
            .filter_map(|detail| serde_json::from_value::<NormalizedRectangle>(detail["region"].clone()).ok())
            .any(|detail| detail.calculate_iou(&region) > 0.10);
        let authority = local["authorityRecords"].as_array().into_iter().flatten()
            .find(|record| record["constraintId"] == id).and_then(|record| record["authority"].as_u64());
        let explicitly_removable = object["isRemovableClutter"] == true || matches!(class.as_str(),
            "bottle" | "cup" | "wine glass" | "bowl" | "plate" | "bag" | "handbag" | "backpack"
            | "suitcase" | "stool" | "sack" | "box" | "package" | "packaging" | "container"
            | "rag" | "cloth" | "towel" | "tool" | "sponge" | "debris" | "can" | "pan" | "pot");
        let confidence = object["confidence"].as_f64().unwrap_or_default();
        let removable = !permanent_fixture && !persistent && bounds.calculate_iou(&region) <= 0.15
            && !id.to_ascii_lowercase().starts_with("weak-") && confidence >= 0.32 && region.area() <= 0.20
            && authority != Some(2) && (explicitly_removable || matches!(authority, None | Some(1 | 3 | 4)));
        projected.push(json!({
            "id": id, "description": format!("Observed scene object: {class_name}"),
            "classification": if removable { 1 } else { 4 },
            "precedence": if removable { 9 } else { 8 },
            "occlusion": 0, "overlapsFurniture": false, "isRemovable": removable, "confidence": confidence,
            "region": { "x": region.x, "y": region.y, "width": region.width, "height": region.height,
                "regionType": "scene_object", "description": class_name, "importance": if removable { 0.2 } else { 0.7 } },
        }));
    }
    projected
}

fn project_hardware_constraints(canonical: &Value, hardware: &[Value]) -> (Vec<Value>, Vec<Value>) {
    #[derive(Clone, Copy)]
    struct Candidate<'a> {
        id: &'a str,
        region: NormalizedRectangle,
        confidence: f64,
        vertical: bool,
        repeated: bool,
    }
    let mut candidates: Vec<_> = hardware.iter().filter_map(|entry| {
        let confidence = entry["confidence"].as_f64()?;
        (confidence >= 0.45).then_some(Candidate {
            id: entry["id"].as_str()?,
            region: serde_json::from_value(entry["region"].clone()).ok()?,
            confidence,
            vertical: entry["orientation"] == "vertical",
            repeated: entry["repeatGroupId"].as_str().is_some_and(|group| !group.is_empty()),
        })
    }).collect();
    candidates.sort_by(|left, right| right.confidence.total_cmp(&left.confidence));
    let mut unique: Vec<Candidate> = Vec::new();
    for candidate in candidates {
        if unique.iter().all(|other| other.region.calculate_iou(&candidate.region) < 0.60) {
            unique.push(candidate);
        }
    }
    let bounds = serde_json::from_value::<NormalizedRectangle>(canonical["furnitureBounds"].clone())
        .unwrap_or_else(|_| NormalizedRectangle::new(0.1, 0.15, 0.8, 0.7));
    let middle = bounds.x + bounds.width / 2.0;
    let on_right = |region: NormalizedRectangle| region.x > middle && region.right() > bounds.right() - 0.22;
    let on_left = |region: NormalizedRectangle| region.right() < middle && region.x < bounds.x + 0.22;
    let protected = |region: NormalizedRectangle, kind: &str, description: String, importance: f64| json!({
        "x": region.x, "y": region.y, "width": region.width, "height": region.height,
        "regionType": kind, "description": description, "importance": importance,
    });
    let mut cardinality = Vec::new();
    let mut absence = canonical["hardwareAbsenceConstraints"].as_array().cloned().unwrap_or_default();
    let mut remaining = Vec::new();

    for hw in &unique {
        let region = hw.region;
        let right = on_right(region);
        let left = on_left(region);
        let eligible = !hw.repeated && region.x > 0.02 && region.right() < 0.98
            && region.height >= 0.12 && (hw.vertical || region.height > region.width * 1.3);
        let opposite_exists = unique.iter().any(|other| other.id != hw.id
            && (other.region.y - region.y).abs() < 0.15
            && ((right && on_left(other.region)) || (left && on_right(other.region)))
            && other.vertical && other.region.height >= region.height * 0.55
            && other.region.width >= region.width * 0.40);
        if !eligible || !(right || left) || opposite_exists {
            remaining.push(hw);
            continue;
        }
        let (side, opposite) = if right { ("Right", "Left") } else { ("Left", "Right") };
        let id = format!("hardware_singleton_{}_{}", hw.id, side.to_ascii_lowercase());
        let absence_id = format!("hardware_absence_{}_for_{}", opposite.to_ascii_lowercase(), hw.id);
        cardinality.push(json!({
            "constraintId": id, "category": "elongated hardware mechanism candidate",
            "rawCandidateCount": 1, "deduplicatedCount": 1, "minimumAllowedCount": 1, "maximumAllowedCount": 1,
            "region": protected(region, "hardware_singleton", format!("Singleton elongated hardware mechanism on {side} flank"), 1.0),
            "confidence": hw.confidence, "sourceRegionIds": [hw.id], "strict": true,
            "side": side, "relativePosition": format!("{side}Flank"), "isSingletonMechanism": true,
            "oppositeAbsenceConstraintId": absence_id, "compactedPromptStatement": null,
        }));
        if !absence.iter().any(|entry| entry["constraintId"] == absence_id) {
            let center = bounds.x + bounds.right() - (region.x + region.width / 2.0);
            let width = (region.width * 1.8).clamp(0.10, 0.25);
            let height = (region.height * 1.4).clamp(0.18, 0.40);
            let round = |value: f64| (value * 1000.0).round_ties_even() / 1000.0;
            let mirrored = NormalizedRectangle::new(
                round((center - width / 2.0).clamp(0.0, 1.0 - width)),
                round((region.y - 0.02).clamp(0.0, 1.0 - height)), round(width), round(height),
            );
            absence.push(json!({
                "constraintId": absence_id,
                "region": protected(mirrored, "hardware_absence", format!("Protected hardware absence on {opposite} flank (no matching {side} mechanism observed)"), 1.0),
                "hardwareFamily": "elongated_hardware_mechanism", "observedCount": 0,
                "confidence": (hw.confidence + 0.30).clamp(0.40, 0.85),
                "adjacentConstraintId": id, "strict": true, "side": opposite,
                "sourceEvidence": format!("Visual confirmation: exactly 1 elongated hardware mechanism candidate observed on {side} flank; opposite {opposite} flank confirmed empty."),
            }));
        }
    }
    if let Some(first) = remaining.first() {
        let region = remaining.iter().skip(1).fold(first.region, |current, candidate| {
            let x = current.x.min(candidate.region.x);
            let y = current.y.min(candidate.region.y);
            NormalizedRectangle::new(x, y, current.right().max(candidate.region.right()) - x,
                current.bottom().max(candidate.region.bottom()) - y)
        });
        let count = remaining.len();
        let confidence = remaining.iter().map(|hw| hw.confidence).sum::<f64>() / count as f64;
        cardinality.push(json!({
            "constraintId": "hardware_candidates_remaining_count", "category": "observed hardware candidate",
            "rawCandidateCount": count, "deduplicatedCount": count, "minimumAllowedCount": count, "maximumAllowedCount": count,
            "region": protected(region, "hardware_cardinality", "Remaining observed hardware count".to_owned(), 0.8),
            "confidence": confidence, "sourceRegionIds": remaining.iter().map(|hw| hw.id).collect::<Vec<_>>(),
            "strict": false, "side": "General", "relativePosition": "General", "isSingletonMechanism": false,
            "oppositeAbsenceConstraintId": null, "compactedPromptStatement": null,
        }));
    }
    (cardinality, absence)
}

fn adapt_legacy_analysis(canonical: &Value) -> Value {
    let structural = canonical["structuralRegions"].as_array().cloned().unwrap_or_default();
    let hardware = canonical["hardware"].as_array().cloned().unwrap_or_default();
    let (cardinality, hardware_absence) = project_hardware_constraints(canonical, &hardware);
    let color_regions = canonical["colorRegions"].as_array().cloned().unwrap_or_default();
    let material_hints = canonical["materialHints"].as_array().map(Vec::as_slice).unwrap_or_default();
    let mut main_materials = Vec::new();
    for hint in material_hints {
        let description = match hint["material"].as_u64() {
            Some(0) => "wood-textured surface (low-confidence hint)",
            Some(2) => "glass-like reflective surface (low-confidence hint)",
            Some(3) => "metallic surface (low-confidence hint)",
            _ => continue,
        };
        if !main_materials.contains(&description) {
            main_materials.push(description);
        }
    }
    if main_materials.is_empty() {
        main_materials.push("observed structural finish");
    }
    let mut uncertain_features = vec![
        "Exact semantic classification of panels and door/drawer divisions is candidate-based and subject to uncertainty.",
        "Hardware sub-type (knob vs pull vs hinge) is unverified candidate; original appearance must be preserved.",
    ];
    if material_hints.iter().any(|hint| hint["material"] == 2) {
        uncertain_features.push("Glass-like reflective area detected with low confidence; preserve original reflection and surface properties.");
    }

    let mut main_colors = Vec::new();
    let mut accent_colors = Vec::new();
    for c in &color_regions {
        let name = get_color_name(c);
        if c["isDominant"].as_bool().unwrap_or(false) && !main_colors.contains(&name) {
            main_colors.push(name.clone());
        }
        if c["isAccentCandidate"].as_bool().unwrap_or(false) && !accent_colors.contains(&name) {
            accent_colors.push(name);
        }
    }
    if main_colors.is_empty() {
        main_colors.push("observed neutral structural tone".to_string());
    }

    let mut color_locations = json!({});
    if canonical["furnitureEnvelopeAuthority"] == 0 {
        if let Some(obj) = color_locations.as_object_mut() {
            for mc in &main_colors {
                obj.insert(mc.clone(), json!("main observed furniture body and structural regions"));
            }
            for ac in &accent_colors {
                obj.insert(ac.clone(), json!("strictly restricted to localized observed coordinates; do not spread or bleed"));
            }
        }
    }

    let mut components = Vec::new();
    let mut protected_regions = Vec::new();
    if let Some(bounds) = canonical["furnitureBounds"].as_object() {
        let mut envelope = bounds.clone();
        envelope.insert("regionType".into(), json!("furniture_silhouette"));
        envelope.insert("description".into(), json!("Locally detected furniture structural envelope"));
        envelope.insert("importance".into(), json!(1.0));
        protected_regions.push(Value::Object(envelope));
    }
    let candidate_names = |region_type, label| {
        let count = structural.iter().filter(|item| item["regionType"] == region_type).count();
        if count == 0 { Vec::new() } else {
            vec![format!("{count} candidate {label} structural regions with uncertainty")]
        }
    };
    let doors = candidate_names("DoorLikeRegion", "door-like");
    let drawers = candidate_names("DrawerLikeRegion", "drawer-like");
    let handles = if hardware.is_empty() { Vec::new() } else {
        vec![format!("{} candidate hardware elements", hardware.len())]
    };

    for s in &structural {
        let r_type = s["regionType"].as_str().unwrap_or("");
        let id = s["id"].as_str().unwrap_or("");
        let reg = s["region"].clone();
        let (component_type, description) = match r_type {
            "DoorLikeRegion" => ("door_like_candidate", "Door-like structural candidate with uncertainty"),
            "DrawerLikeRegion" => ("drawer_like_candidate", "Drawer-like structural candidate with uncertainty"),
            "StructuralPanelCandidate" => ("structural_panel", "Generic structural panel candidate"),
            "HorizontalDivision" => ("horizontal_division", "Horizontal structural boundary division"),
            "VerticalDivision" => ("vertical_division", "Vertical structural boundary division"),
            "ShelfCandidate" => ("shelf_candidate", "Horizontal shelf division candidate"),
            "RectangularComponentCandidate" => ("rectangular_component", "Rectangular structural component candidate with uncertainty"),
            "LargeFurnitureRegion" => ("structural_envelope", "Overall furniture structural body envelope"),
            _ => ("structural_candidate", "Generic structural region candidate with uncertainty"),
        };
        let protected = json!({
            "x": reg["x"], "y": reg["y"], "width": reg["width"], "height": reg["height"],
            "regionType": component_type, "description": description, "importance": 1.0,
        });

        let bounds: NormalizedRectangle = serde_json::from_value(reg.clone()).unwrap_or_default();
        let comp_color = color_regions.iter().find(|entry| {
            serde_json::from_value::<NormalizedRectangle>(entry["region"].clone()).ok()
                .is_some_and(|region| region.calculate_iou(&bounds) > 0.08)
        }).map(get_color_name).unwrap_or_else(|| main_colors[0].clone());
        let material = material_hints.iter().find(|entry| {
            serde_json::from_value::<NormalizedRectangle>(entry["region"].clone()).ok()
                .is_some_and(|region| region.calculate_iou(&bounds) > 0.05 || region.intersection_over_self(&bounds) > 0.15)
        }).and_then(|entry| ["WoodLikeTexture", "UniformMelamineLike", "GlassLikeReflective", "MetalLikeHighlight", "Unknown"]
            .get(entry["material"].as_u64()? as usize))
            .map_or_else(|| "observed structural finish".to_owned(), |material| format!("{material} (low confidence)"));
        let comp = json!({
            "id": id,
            "region": protected,
            "type": component_type,
            "color": comp_color,
            "material": material,
            "isStructural": true,
            "importance": "critical",
            "confidence": s["confidence"],
            "description": description,
            "parentComponentId": null,
        });
        components.push(comp);
        protected_regions.push(protected);

    }

    for h in &hardware {
        let id = h["id"].as_str().unwrap_or("");
        let reg = h["region"].clone();
        let protected = json!({
            "x": reg["x"], "y": reg["y"], "width": reg["width"], "height": reg["height"],
            "regionType": "hardware_candidate", "description": "Hardware candidate", "importance": 0.9,
        });

        components.push(json!({
            "id": id,
            "region": protected,
            "type": "hardware_candidate",
            "color": "observed hardware tone",
            "material": "metallic/hardware candidate",
            "isStructural": false,
            "importance": "high",
            "confidence": h["confidence"],
            "description": "Unidentified hardware candidate (preserve exact position and form)",
            "parentComponentId": null,
        }));
        protected_regions.push(protected);

    }

    json!({
        "furnitureType": canonical["furnitureType"],
        "geometryDescription": canonical["geometryDescription"],
        "confidence": canonical["confidence"],
        "components": components,
        "protectedRegions": protected_regions,
        "mainMaterials": main_materials,
        "mainColors": main_colors,
        "accentColors": accent_colors,
        "colorLocations": color_locations,
        "doors": doors,
        "drawers": drawers,
        "shelves": [],
        "handles": handles,
        "glassAreas": [if material_hints.iter().any(|hint| hint["material"] == 2) {
            "candidate glass-like reflective surface (preserve original appearance)"
        } else { "none detected" }],
        "panels": ["structural carcase panels"],
        "decorativeElements": [],
        "structuralElements": ["furniture carcase", "structural panel candidates"],
        "protectedFeatures": [
            "Preserve detected furniture outer boundary and aspect ratio exactly.",
            "Preserve observed structural divisions, panels, doors, and drawers without adding or removing components.",
            "Confine localized accent colors strictly to observed regions.",
            "Preserve all candidate hardware elements in their exact localized positions.",
        ],
        "componentCardinalityConstraints": cardinality,
        "hardwareAbsenceConstraints": hardware_absence,
        "sceneColorReferences": canonical["sceneColorReferences"],
        "protectedAbsenceRegions": canonical["protectedAbsenceRegions"],
        "persistentSceneDetails": canonical["persistentSceneDetails"],
        "negativeSpaceRegions": canonical["negativeSpaceRegions"].clone(),
        "uncertainFeatures": uncertain_features,
        "photoDefects": [],
        "framingAnalysis": null,
        "sceneObjects": canonical["sceneObjects"],
        "removableClutter": [],
        "furnitureEnvelopeAuthority": canonical["furnitureEnvelopeAuthority"],
        "authorityRecords": canonical["authorityRecords"],
        "conflicts": canonical["conflicts"],
    })
}

fn get_color_name(region: &Value) -> String {
    let lab = &region["dominantLab"];
    let l = lab["l"].as_f64().unwrap_or(0.0);
    let a = lab["a"].as_f64().unwrap_or(0.0);
    let b = lab["b"].as_f64().unwrap_or(0.0);
    let chroma = (a * a + b * b).sqrt();
    let name = if l > 80.0 && chroma < 18.0 {
        "white"
    } else if l < 25.0 {
        "black"
    } else if chroma < 12.0 {
        "grey"
    } else if b > 15.0 && a > -5.0 {
        "wood/brown tone"
    } else if b < -10.0 {
        "blue tone"
    } else if a < -10.0 {
        "green tone"
    } else if a > 15.0 {
        "red/warm tone"
    } else {
        region["representativeRgb"].as_str().unwrap_or_default()
    };
    name.to_owned()
}
