use std::error::Error;
#[cfg(test)]
use std::{fs::File, io::Read, path::Path};

use serde_json::{Value, json};

#[path = "metrics/ssim.rs"]
pub mod ssim;
#[path = "metrics/silhouette.rs"]
mod silhouette;
#[path = "metrics/edges.rs"]
pub mod edges;
#[path = "metrics/clusters.rs"]
pub mod clusters;
#[path = "metrics/color.rs"]
pub mod color;
#[path = "metrics/component.rs"]
pub mod component;
#[path = "metrics/masks.rs"]
pub mod masks;
#[path = "metrics/orb_matching.rs"]
pub mod orb_matching;
#[path = "metrics/warp.rs"]
pub mod warp;
#[path = "metrics/regional_color.rs"]
pub mod regional_color;
#[path = "metrics/hardware_absence.rs"]
pub mod hardware_absence;
#[path = "metrics/scene_color.rs"]
pub mod scene_color;
#[path = "metrics/quality.rs"]
pub mod quality;

const SIGNATURE_V1: &[u8; 8] = b"OIMGMASK";
const SIGNATURE_V2: &[u8; 8] = b"OIMGMSK2";
const SIGNATURE_V3: &[u8; 8] = b"OIMGMSK3";
const HEADER_SIZE_V1: usize = 28;
const HEADER_SIZE_V2: usize = 48;
const HEADER_SIZE_V3: usize = 56;
const MAX_SIDE: usize = 1024;
const MAX_BYTES: usize = HEADER_SIZE_V3 + 24 * MAX_SIDE * MAX_SIDE;

#[derive(Default)]
pub struct NativeMetrics {
    pub ssim: Option<ssim::SsimResult>,
    pub edges: Vec<edges::TolerantEdgeResult>,
}

#[derive(Debug, Default)]
pub struct MeasuredMetrics {
    pub floats: Vec<(&'static str, f64)>,
    pub bools: Vec<(&'static str, bool)>,
}

impl std::ops::Deref for MeasuredMetrics {
    type Target = [(&'static str, f64)];
    fn deref(&self) -> &Self::Target {
        &self.floats
    }
}

impl IntoIterator for MeasuredMetrics {
    type Item = (&'static str, f64);
    type IntoIter = std::vec::IntoIter<(&'static str, f64)>;
    fn into_iter(self) -> Self::IntoIter {
        self.floats.into_iter()
    }
}

#[cfg(test)]
fn apply_change_metrics(
    response: &mut Value,
    path: &Path,
    native: Option<&NativeMetrics>,
) -> Result<(), Box<dyn Error>> {
    let available = response
        .as_object_mut()
        .and_then(|fields| fields.remove("changeMasksAvailable"))
        .and_then(|available| available.as_bool())
        .ok_or("Missing saved change mask status")?;
    if !available {
        return Ok(());
    }
    let mut bytes = Vec::new();
    File::open(path)?
        .take((MAX_BYTES + 1) as u64)
        .read_to_end(&mut bytes)?;
    let metrics = measure_with_native(&bytes, native)?;
    let compare_reference = !response["referenceDecision"].is_null();
    let report = response["report"]
        .as_object_mut()
        .ok_or("Missing OpenCV measurement report")?;
    for (metric, value) in metrics.floats {
        if compare_reference {
            let tolerance = match metric {
                "unexpectedEdgePixelCount"
                | "missingEdgePixelCount"
                | "unexpectedEdgeClusterCount"
                | "largestUnexpectedEdgeClusterPixels" => 0.0,
                "structuralSimilarity" | "furnitureSsim" => 5e-6,
                "sharpnessGain" | "contrastGain" => 1e-4,
                "dynamicRangeGain"
                | "exposureShift"
                | "hazeReduction"
                | "colorCastReduction"
                | "whiteBalanceShift"
                | "sharpnessBefore"
                | "sharpnessAfter"
                | "noiseEstimateBefore"
                | "noiseEstimateAfter"
                | "localContrastBefore"
                | "localContrastAfter"
                | "globalContrastBefore"
                | "globalContrastAfter"
                | "dynamicRangeBefore"
                | "dynamicRangeAfter"
                | "exposureBefore"
                | "exposureAfter"
                | "hazeMetricBefore"
                | "hazeMetricAfter"
                | "colorCastMetricBefore"
                | "colorCastMetricAfter" => 2e-5,
                "edgeSimilarity"
                | "edgePrecision"
                | "edgeRecall"
                | "edgeF1"
                | "coarseEdgeF1"
                | "mediumEdgeF1"
                | "meanEdgeDistance"
                | "unexpectedEdgeRatio"
                | "missingEdgeRatio"
                | "coarseUnexpectedEdgeRatio"
                | "mediumUnexpectedEdgeRatio"
                | "furnitureEdgePrecision"
                | "furnitureEdgeRecall"
                | "furnitureEdgeSimilarity"
                | "largestUnexpectedEdgeClusterRatio"
                | "rawColorDifference"
                | "normalizedColorDistributionDifference"
                | "globalLightingNormalizedColorDifference" => 2e-5,
                _ => 1e-12,
            };
            if report
                .get(metric)
                .and_then(Value::as_f64)
                .is_none_or(|old| (old - value).abs() > tolerance)
            {
                let old_val = report.get(metric).and_then(Value::as_f64);
                return Err(format!(
                    "Change metric {metric} differs from the OpenCV reference (ref: {old_val:?}, rust: {value})"
                )
                .into());
            }
        }
        if matches!(
            metric,
            "unexpectedEdgePixelCount"
                | "missingEdgePixelCount"
                | "unexpectedEdgeClusterCount"
                | "largestUnexpectedEdgeClusterPixels"
        ) {
            report.insert(metric.to_owned(), json!(value.round() as u64));
        } else {
            report.insert(metric.to_owned(), json!(value));
        }
    }

    for (metric, value) in metrics.bools {
        if compare_reference {
            if report
                .get(metric)
                .and_then(Value::as_bool)
                .is_none_or(|old| old != value)
            {
                let old_val = report.get(metric).and_then(Value::as_bool);
                return Err(format!(
                    "Change metric {metric} differs from the OpenCV reference (ref: {old_val:?}, rust: {value})"
                )
                .into());
            }
        }
        report.insert(metric.to_owned(), json!(value));
    }

    let sharpness_gain = report
        .get("sharpnessGain")
        .and_then(Value::as_f64)
        .unwrap_or(0.0);
    let haze_reduction = report
        .get("hazeReduction")
        .and_then(Value::as_f64)
        .unwrap_or(0.0);
    if let Some(photo_edge) = report
        .get("photographicEdgeEnhancementDetected")
        .and_then(Value::as_bool)
    {
        let updated = photo_edge || sharpness_gain >= 1.5 || haze_reduction >= 10.0;
        report.insert(
            "photographicEdgeEnhancementDetected".to_owned(),
            json!(updated),
        );
    }

    if let (Some(aspect), Some(furn_ssim)) = (
        report.get("furnitureAspectConsistency").and_then(Value::as_f64),
        report.get("furnitureSsim").and_then(Value::as_f64),
    ) {
        let geometry_preserved = aspect > 0.85 && furn_ssim > 0.40;
        report.insert(
            "furnitureGeometryPreservedAfterRectification".to_owned(),
            json!(geometry_preserved),
        );
    }

    // Re-evaluate photographic improvement using Rust's global SSIM
    if let Some(source_has_defects) = report
        .get("sourceHasMeasurableDefects")
        .and_then(Value::as_bool)
    {
        let ssim = report
            .get("structuralSimilarity")
            .and_then(Value::as_f64)
            .unwrap_or(0.0);
        let sharpness_gain = report
            .get("sharpnessGain")
            .and_then(Value::as_f64)
            .unwrap_or(0.0);
        let contrast_gain = report
            .get("contrastGain")
            .and_then(Value::as_f64)
            .unwrap_or(0.0);
        let dynamic_range_gain = report
            .get("dynamicRangeGain")
            .and_then(Value::as_f64)
            .unwrap_or(0.0);
        let haze_reduction = report
            .get("hazeReduction")
            .and_then(Value::as_f64)
            .unwrap_or(0.0);
        let color_cast_reduction = report
            .get("colorCastReduction")
            .and_then(Value::as_f64)
            .unwrap_or(0.0);
        let noise_before = report
            .get("noiseEstimateBefore")
            .and_then(Value::as_f64)
            .unwrap_or(0.0);
        let noise_after = report
            .get("noiseEstimateAfter")
            .and_then(Value::as_f64)
            .unwrap_or(0.0);
        let color_cast_detected = report
            .get("sourceColorCastDetected")
            .and_then(Value::as_bool)
            .unwrap_or(false);
        let haze_severe = report
            .get("sourceHazeRegressedPossible")
            .and_then(Value::as_bool)
            .unwrap_or(false);
        let enable_quality_gain_eval = report
            .get("enableQualityGainEvaluation")
            .and_then(Value::as_bool)
            .unwrap_or(false);

        let assessment = assess_photographic_improvement(
            ssim,
            sharpness_gain,
            contrast_gain,
            dynamic_range_gain,
            haze_reduction,
            color_cast_reduction,
            noise_before,
            noise_after,
            source_has_defects,
            color_cast_detected,
            haze_severe,
        );
        apply_photographic_assessment(report, assessment, ssim, enable_quality_gain_eval);
    }
    Ok(())
}

pub(crate) fn apply_photographic_assessment(
    report: &mut serde_json::Map<String, Value>,
    assessment: u8,
    ssim: f64,
    enable_quality_gain_eval: bool,
) {
    report.insert("photographicImprovement".to_owned(), json!(assessment));
    if let Some(evidences) = report.get_mut("evidences").and_then(Value::as_array_mut) {
        let should_have_insufficient_evidence = enable_quality_gain_eval && assessment == 0;
        let existing_index = evidences
            .iter()
            .position(|e| e.get("type").and_then(Value::as_str) == Some("InsufficientPhotographicImprovement"));

        if should_have_insufficient_evidence {
            if let Some(idx) = existing_index {
                evidences[idx]["score"] = json!(ssim);
            } else {
                evidences.push(json!({
                    "category": 7, // ImageQuality
                    "type": "InsufficientPhotographicImprovement",
                    "score": ssim,
                    "threshold": 0.995,
                    "severity": 1, // Warning
                    "passed": false,
                    "message": "Source photograph exhibits clear optical/photographic defects, but candidate output remains nearly unchanged across quality dimensions. Restoration is photographically insufficient; automatic acceptance forbidden.",
                    "region": null
                }));
            }
        } else if let Some(idx) = existing_index {
            evidences.remove(idx);
        }
    }
}

pub fn assess_photographic_improvement(
    ssim: f64,
    sharpness_gain: f64,
    contrast_gain: f64,
    dynamic_range_gain: f64,
    haze_reduction: f64,
    color_cast_reduction: f64,
    noise_before: f64,
    noise_after: f64,
    has_measurable_defects: bool,
    color_cast_detected: bool,
    haze_severe: bool,
) -> u8 {
    if has_measurable_defects {
        let near_identical = ssim >= 0.995
            && sharpness_gain.abs() < 0.15
            && contrast_gain.abs() < 0.05
            && dynamic_range_gain < 5.0
            && haze_reduction < 5.0;

        if near_identical {
            return 0; // Insufficient
        }

        let sharpness_improved = sharpness_gain >= 0.25
            && (noise_before <= 0.0 || noise_after <= noise_before * 1.15);
        let contrast_improved = contrast_gain >= 0.10;
        let range_improved = dynamic_range_gain >= 10.0;
        let haze_improved = haze_reduction >= 5.0;
        let color_improved = color_cast_detected && color_cast_reduction >= 2.0;

        let meaningful_gains = [
            sharpness_improved,
            contrast_improved,
            range_improved,
            haze_improved,
            color_improved,
        ]
        .iter()
        .filter(|&&x| x)
        .count();

        let haze_regressed = haze_severe && haze_reduction < -2.0;
        let color_regressed = color_cast_detected && color_cast_reduction < -1.0;
        let noise_regressed = noise_before > 0.0 && noise_after > noise_before * 1.15;

        if haze_regressed || color_regressed || (meaningful_gains == 0 && noise_regressed) {
            return 0; // Insufficient
        }

        if meaningful_gains >= 2 {
            return 2; // Strong
        }

        if meaningful_gains == 1 {
            1 // Moderate
        } else {
            0 // Insufficient
        }
    } else if sharpness_gain >= 0.25 || contrast_gain >= 0.15 {
        2 // Strong
    } else {
        1 // Moderate
    }
}

fn compute_18_plane_metrics(
    width: usize,
    height: usize,
    furniture_pixels: usize,
    scene_pixels: usize,
    boundary_pixels: usize,
    removable_scene_pixels: usize,
    effective_tolerance: f64,
    min_cluster_pixels: usize,
    full: &[u8],
    furniture: &[u8],
    scene: &[u8],
    boundary: &[u8],
    orig_gray: &[u8],
    aligned_gray: &[u8],
    furniture_mask: &[u8],
    orig_coarse_edges: &[u8],
    rest_coarse_edges: &[u8],
    orig_med_edges: &[u8],
    rest_med_edges: &[u8],
    removable_scene_mask: &[u8],
    orig_lab_l: &[u8],
    orig_lab_a: &[u8],
    orig_lab_b: &[u8],
    aligned_lab_l: &[u8],
    aligned_lab_a: &[u8],
    aligned_lab_b: &[u8],
    native: Option<&NativeMetrics>,
) -> Result<Vec<(&'static str, f64)>, Box<dyn Error>> {
    let pixels = width * height;
    let ratio = |plane: &[u8], denominator: usize| -> Result<f64, Box<dyn Error>> {
        let changed = plane.iter().filter(|&&value| value != 0).count();
        if changed > denominator {
            return Err("Change mask contains more changed pixels than its region".into());
        }
        Ok(if denominator > 0 {
            changed as f64 / denominator as f64
        } else {
            0.0
        })
    };

    let full_ratio = ratio(full, pixels)?;
    let furniture_ratio = ratio(furniture, furniture_pixels)?;
    let scene_ratio = ratio(scene, scene_pixels)?;
    let intrusion = ratio(boundary, boundary_pixels)?;
    let (region, region_size) = if furniture_pixels > 0 {
        (furniture, furniture_pixels)
    } else {
        (full, pixels)
    };

    let mut results = vec![
        ("changedAreaPercentage", full_ratio),
        (
            "furnitureChangedAreaPercentage",
            if furniture_pixels > 0 {
                furniture_ratio
            } else {
                full_ratio
            },
        ),
        ("sceneCleanupAreaPercentage", scene_ratio),
        ("sceneCleanupIntrusionPercentage", intrusion),
        (
            "boundaryContinuityScore",
            1.0 - (intrusion * 2.5).clamp(0.0, 1.0),
        ),
        (
            "largestChangedRegionPercentage",
            largest_eight_connected(region, width, height) as f64 / region_size as f64,
        ),
    ];

    // SSIM & Silhouette
    let ssim_res = match native.and_then(|metrics| metrics.ssim) {
        Some(result) => result,
        None => ssim::calculate_ssim_pair(orig_gray, aligned_gray, width, height, Some(furniture_mask))?,
    };
    results.push(("structuralSimilarity", ssim_res.global));
    results.push(("furnitureSsim", ssim_res.masked));
    results.push((
        "silhouetteSimilarity",
        silhouette::similarity(orig_gray, aligned_gray, furniture_mask),
    ));

    // Edge agreement
    let reference_edges;
    let (coarse_result, med_result) = if let Some(metrics) = native {
        let [coarse, medium] = metrics.edges.as_slice() else {
            return Err("Missing native coarse or medium edge measurement".into());
        };
        (coarse, medium)
    } else {
        reference_edges = (
            edges::calculate_tolerant_edge_agreement(orig_coarse_edges, rest_coarse_edges, width, height, effective_tolerance)?,
            edges::calculate_tolerant_edge_agreement(orig_med_edges, rest_med_edges, width, height, effective_tolerance)?,
        );
        (&reference_edges.0, &reference_edges.1)
    };

    let mut furn_orig_edges = vec![0u8; pixels];
    let mut furn_rest_edges = vec![0u8; pixels];
    for i in 0..pixels {
        if furniture_mask[i] != 0 {
            furn_orig_edges[i] = orig_coarse_edges[i];
            furn_rest_edges[i] = rest_coarse_edges[i];
        }
    }
    let furn_edge_res = edges::calculate_tolerant_edge_agreement(
        &furn_orig_edges,
        &furn_rest_edges,
        width,
        height,
        effective_tolerance,
    )?;

    let coarse_prec = coarse_result.precision;
    let coarse_rec = coarse_result.recall;
    let coarse_f1 = coarse_result.f1;
    let coarse_dist = coarse_result.mean_dist;
    let coarse_unexp_ratio = coarse_result.unexpected_edge_ratio;
    let coarse_miss_ratio = coarse_result.missing_edge_ratio;

    let med_prec = med_result.precision;
    let med_rec = med_result.recall;
    let med_f1 = med_result.f1;
    let med_dist = med_result.mean_dist;
    let med_unexp_ratio = med_result.unexpected_edge_ratio;
    let med_miss_ratio = med_result.missing_edge_ratio;

    let edge_precision = (coarse_prec * 0.6) + (med_prec * 0.4);
    let edge_recall = (coarse_rec * 0.6) + (med_rec * 0.4);
    let edge_f1 = (coarse_f1 * 0.6) + (med_f1 * 0.4);
    let mean_edge_distance = (coarse_dist * 0.6) + (med_dist * 0.4);
    let edge_similarity = edge_f1;

    let unexpected_edge_ratio = (coarse_unexp_ratio * 0.6) + (med_unexp_ratio * 0.4);
    let missing_edge_ratio = (coarse_miss_ratio * 0.6) + (med_miss_ratio * 0.4);
    let unexpected_pixel_count = coarse_result.unexpected_edge_pixel_count;
    let missing_pixel_count = coarse_result.missing_edge_pixel_count;

    let furniture_edge_precision = furn_edge_res.precision;
    let furniture_edge_recall = furn_edge_res.recall;
    let furniture_edge_similarity = furn_edge_res.f1;

    results.push(("edgeSimilarity", edge_similarity));
    results.push(("edgePrecision", edge_precision));
    results.push(("edgeRecall", edge_recall));
    results.push(("edgeF1", edge_f1));
    results.push(("coarseEdgeF1", coarse_f1));
    results.push(("mediumEdgeF1", med_f1));
    results.push(("meanEdgeDistance", mean_edge_distance));
    results.push(("unexpectedEdgeRatio", unexpected_edge_ratio));
    results.push(("missingEdgeRatio", missing_edge_ratio));
    results.push(("unexpectedEdgePixelCount", unexpected_pixel_count as f64));
    results.push(("missingEdgePixelCount", missing_pixel_count as f64));
    results.push(("coarseUnexpectedEdgeRatio", coarse_unexp_ratio));
    results.push(("mediumUnexpectedEdgeRatio", med_unexp_ratio));
    results.push(("furnitureEdgePrecision", furniture_edge_precision));
    results.push(("furnitureEdgeRecall", furniture_edge_recall));
    results.push(("furnitureEdgeSimilarity", furniture_edge_similarity));

    // Unexpected edge clusters
    let total_restored_edges = rest_coarse_edges.iter().filter(|&&p| p != 0).count();
    let cluster_res = clusters::analyze_unexpected_edge_clusters(
        &coarse_result.unexpected_edge_map,
        if removable_scene_pixels > 0 {
            Some(removable_scene_mask)
        } else {
            None
        },
        total_restored_edges,
        min_cluster_pixels,
        width,
        height,
    )?;
    results.push(("unexpectedEdgeClusterCount", cluster_res.cluster_count as f64));
    results.push(("largestUnexpectedEdgeClusterPixels", cluster_res.largest_pixels as f64));
    results.push(("largestUnexpectedEdgeClusterRatio", cluster_res.largest_ratio));

    // Global color metrics
    let color_res = color::calculate_color_metrics(
        orig_lab_l,
        orig_lab_a,
        orig_lab_b,
        aligned_lab_l,
        aligned_lab_a,
        aligned_lab_b,
    )?;
    results.push(("rawColorDifference", color_res.raw_color_difference));
    results.push((
        "normalizedColorDistributionDifference",
        color_res.normalized_color_distribution_difference,
    ));
    results.push((
        "globalLightingNormalizedColorDifference",
        color_res.normalized_color_distribution_difference,
    ));

    Ok(results)
}

#[cfg(test)]
fn measure(bytes: &[u8]) -> Result<MeasuredMetrics, Box<dyn Error>> {
    measure_with_native(bytes, None)
}

pub fn measure_with_native(bytes: &[u8], native: Option<&NativeMetrics>) -> Result<MeasuredMetrics, Box<dyn Error>> {
    let number = |offset| {
        u32::from_le_bytes(
            bytes[offset..offset + 4]
                .try_into()
                .expect("fixed size header"),
        ) as usize
    };

    if bytes.starts_with(SIGNATURE_V3) {
        if bytes.len() < HEADER_SIZE_V3 || bytes.len() > MAX_BYTES {
            return Err("Invalid change mask stream length for V3".into());
        }
        let width = number(8);
        let height = number(12);
        let furniture_pixels = number(16);
        let scene_pixels = number(20);
        let boundary_pixels = number(24);
        let removable_scene_pixels = number(28);
        let effective_tolerance = f64::from_le_bytes(
            bytes[32..40]
                .try_into()
                .expect("fixed size 8 bytes for f64"),
        );
        let min_cluster_pixels = number(40);
        let plane_count = number(44);
        let rest_width = number(48);
        let rest_height = number(52);

        if !(1..=MAX_SIDE).contains(&width)
            || !(1..=MAX_SIDE).contains(&height)
            || !(1..=MAX_SIDE).contains(&rest_width)
            || !(1..=MAX_SIDE).contains(&rest_height)
        {
            return Err("Invalid change mask dimensions".into());
        }
        let pixels = width * height;
        let rest_pixels = rest_width * rest_height;
        let expected_len = HEADER_SIZE_V3 + 19 * pixels + 5 * rest_pixels;

        if plane_count != 24
            || bytes.len() != expected_len
            || [furniture_pixels, scene_pixels, boundary_pixels, removable_scene_pixels]
                .iter()
                .any(|&count| count > pixels)
        {
            return Err("Invalid V3 change mask stream, plane count, or dimensions".into());
        }

        let orig_chunk_size = 18 * pixels;
        let mut planes = bytes[HEADER_SIZE_V3..HEADER_SIZE_V3 + orig_chunk_size].chunks_exact(pixels);
        let full = planes.next().expect("full plane");
        let furniture = planes.next().expect("furniture plane");
        let scene = planes.next().expect("scene plane");
        let boundary = planes.next().expect("boundary plane");
        let orig_gray = planes.next().expect("orig_gray plane");
        let aligned_gray = planes.next().expect("aligned_gray plane");
        let furniture_mask = planes.next().expect("furniture_mask plane");
        let orig_coarse_edges = planes.next().expect("orig_coarse_edges plane");
        let rest_coarse_edges = planes.next().expect("rest_coarse_edges plane");
        let orig_med_edges = planes.next().expect("orig_med_edges plane");
        let rest_med_edges = planes.next().expect("rest_med_edges plane");
        let removable_scene_mask = planes.next().expect("removable_scene_mask plane");
        let orig_lab_l = planes.next().expect("orig_lab_l plane");
        let orig_lab_a = planes.next().expect("orig_lab_a plane");
        let orig_lab_b = planes.next().expect("orig_lab_b plane");
        let aligned_lab_l = planes.next().expect("aligned_lab_l plane");
        let aligned_lab_a = planes.next().expect("aligned_lab_a plane");
        let aligned_lab_b = planes.next().expect("aligned_lab_b plane");

        let mut results = compute_18_plane_metrics(
            width,
            height,
            furniture_pixels,
            scene_pixels,
            boundary_pixels,
            removable_scene_pixels,
            effective_tolerance,
            min_cluster_pixels,
            full,
            furniture,
            scene,
            boundary,
            orig_gray,
            aligned_gray,
            furniture_mask,
            orig_coarse_edges,
            rest_coarse_edges,
            orig_med_edges,
            rest_med_edges,
            removable_scene_mask,
            orig_lab_l,
            orig_lab_a,
            orig_lab_b,
            aligned_lab_l,
            aligned_lab_a,
            aligned_lab_b,
            None,
        )?;

        let rest_offset = HEADER_SIZE_V3 + orig_chunk_size;
        let rest_gray = &bytes[rest_offset..rest_offset + rest_pixels];
        let _rest_lab_l = &bytes[rest_offset + rest_pixels..rest_offset + 2 * rest_pixels];
        let rest_lab_a = &bytes[rest_offset + 2 * rest_pixels..rest_offset + 3 * rest_pixels];
        let rest_lab_b = &bytes[rest_offset + 3 * rest_pixels..rest_offset + 4 * rest_pixels];
        let orig_dark_offset = rest_offset + 4 * rest_pixels;
        let orig_dark_ch = &bytes[orig_dark_offset..orig_dark_offset + pixels];
        let rest_dark_offset = orig_dark_offset + pixels;
        let rest_dark_ch = &bytes[rest_dark_offset..rest_dark_offset + rest_pixels];

        let orig_quality = quality::analyze_quality(
            orig_gray,
            Some(orig_lab_a),
            Some(orig_lab_b),
            Some(orig_dark_ch),
            width,
            height,
        )?;

        let rest_quality = quality::analyze_quality(
            rest_gray,
            Some(rest_lab_a),
            Some(rest_lab_b),
            Some(rest_dark_ch),
            rest_width,
            rest_height,
        )?;

        let sharpness_before = orig_quality.sharpness_score;
        let sharpness_after = rest_quality.sharpness_score;
        let sharpness_gain = quality::calculate_sharpness_gain(sharpness_before, sharpness_after);

        let noise_before = orig_quality.noise_score;
        let noise_after = rest_quality.noise_score;

        let local_contrast_before = orig_quality.contrast_score;
        let local_contrast_after = rest_quality.contrast_score;
        let contrast_gain = quality::calculate_contrast_gain(local_contrast_before, local_contrast_after);

        let global_contrast_before = orig_quality.contrast_score;
        let global_contrast_after = rest_quality.contrast_score;

        let dynamic_range_before = orig_quality.dynamic_range_span;
        let dynamic_range_after = rest_quality.dynamic_range_span;
        let dynamic_range_gain = quality::calculate_dynamic_range_gain(dynamic_range_before, dynamic_range_after);

        let exposure_before = orig_quality.exposure_mean;
        let exposure_after = rest_quality.exposure_mean;
        let exposure_shift = quality::calculate_exposure_shift(exposure_before, exposure_after);

        let haze_before = orig_quality.haze_score;
        let haze_after = rest_quality.haze_score;
        let haze_reduction = quality::calculate_haze_reduction(haze_before, haze_after);

        let color_cast_before = orig_quality.color_cast_delta;
        let color_cast_after = rest_quality.color_cast_delta;
        let color_cast_reduction = quality::calculate_color_cast_reduction(color_cast_before, color_cast_after);

        let white_balance_shift = quality::calculate_white_balance_shift(orig_lab_a, orig_lab_b, rest_lab_a, rest_lab_b);

        results.push(("sharpnessBefore", sharpness_before));
        results.push(("sharpnessAfter", sharpness_after));
        results.push(("sharpnessGain", sharpness_gain));
        results.push(("noiseEstimateBefore", noise_before));
        results.push(("noiseEstimateAfter", noise_after));
        results.push(("localContrastBefore", local_contrast_before));
        results.push(("localContrastAfter", local_contrast_after));
        results.push(("globalContrastBefore", global_contrast_before));
        results.push(("globalContrastAfter", global_contrast_after));
        results.push(("contrastGain", contrast_gain));
        results.push(("dynamicRangeBefore", dynamic_range_before));
        results.push(("dynamicRangeAfter", dynamic_range_after));
        results.push(("dynamicRangeGain", dynamic_range_gain));
        results.push(("exposureBefore", exposure_before));
        results.push(("exposureAfter", exposure_after));
        results.push(("exposureShift", exposure_shift));
        results.push(("hazeMetricBefore", haze_before));
        results.push(("hazeMetricAfter", haze_after));
        results.push(("hazeReduction", haze_reduction));
        results.push(("colorCastMetricBefore", color_cast_before));
        results.push(("colorCastMetricAfter", color_cast_after));
        results.push(("colorCastReduction", color_cast_reduction));
        results.push(("whiteBalanceShift", white_balance_shift));

        let bools = vec![
            ("sourceHasMeasurableDefects", orig_quality.has_measurable_defects()),
            ("sourceColorCastDetected", orig_quality.color_cast_detected),
            ("sourceHazeRegressedPossible", matches!(orig_quality.haze_level, "Moderate" | "High")),
        ];

        return Ok(MeasuredMetrics { floats: results, bools });
    }

    if bytes.starts_with(SIGNATURE_V2) {
        if bytes.len() < HEADER_SIZE_V2 || bytes.len() > MAX_BYTES {
            return Err("Invalid change mask stream length for V2".into());
        }
        let width = number(8);
        let height = number(12);
        if !(1..=MAX_SIDE).contains(&width) || !(1..=MAX_SIDE).contains(&height) {
            return Err("Invalid change mask dimensions".into());
        }
        let pixels = width * height;
        let furniture_pixels = number(16);
        let scene_pixels = number(20);
        let boundary_pixels = number(24);
        let removable_scene_pixels = number(28);
        let effective_tolerance = f64::from_le_bytes(
            bytes[32..40]
                .try_into()
                .expect("fixed size 8 bytes for f64"),
        );
        let min_cluster_pixels = number(40);
        let plane_count = number(44);

        if plane_count != 18
            || bytes.len() != HEADER_SIZE_V2 + 18 * pixels
            || [furniture_pixels, scene_pixels, boundary_pixels, removable_scene_pixels]
                .iter()
                .any(|&count| count > pixels)
        {
            return Err("Invalid V2 change mask stream, plane count, or dimensions".into());
        }

        let mut planes = bytes[HEADER_SIZE_V2..].chunks_exact(pixels);
        let full = planes.next().expect("full plane");
        let furniture = planes.next().expect("furniture plane");
        let scene = planes.next().expect("scene plane");
        let boundary = planes.next().expect("boundary plane");
        let orig_gray = planes.next().expect("orig_gray plane");
        let aligned_gray = planes.next().expect("aligned_gray plane");
        let furniture_mask = planes.next().expect("furniture_mask plane");
        let orig_coarse_edges = planes.next().expect("orig_coarse_edges plane");
        let rest_coarse_edges = planes.next().expect("rest_coarse_edges plane");
        let orig_med_edges = planes.next().expect("orig_med_edges plane");
        let rest_med_edges = planes.next().expect("rest_med_edges plane");
        let removable_scene_mask = planes.next().expect("removable_scene_mask plane");
        let orig_lab_l = planes.next().expect("orig_lab_l plane");
        let orig_lab_a = planes.next().expect("orig_lab_a plane");
        let orig_lab_b = planes.next().expect("orig_lab_b plane");
        let aligned_lab_l = planes.next().expect("aligned_lab_l plane");
        let aligned_lab_a = planes.next().expect("aligned_lab_a plane");
        let aligned_lab_b = planes.next().expect("aligned_lab_b plane");

        let results = compute_18_plane_metrics(
            width,
            height,
            furniture_pixels,
            scene_pixels,
            boundary_pixels,
            removable_scene_pixels,
            effective_tolerance,
            min_cluster_pixels,
            full,
            furniture,
            scene,
            boundary,
            orig_gray,
            aligned_gray,
            furniture_mask,
            orig_coarse_edges,
            rest_coarse_edges,
            orig_med_edges,
            rest_med_edges,
            removable_scene_mask,
            orig_lab_l,
            orig_lab_a,
            orig_lab_b,
            aligned_lab_l,
            aligned_lab_a,
            aligned_lab_b,
            native,
        )?;

        return Ok(MeasuredMetrics { floats: results, bools: Vec::new() });
    }

    if bytes.starts_with(SIGNATURE_V1) {
        if bytes.len() < HEADER_SIZE_V1 || bytes.len() > MAX_BYTES {
            return Err("Invalid change mask stream length for V1".into());
        }
        let width = number(8);
        let height = number(12);
        if !(1..=MAX_SIDE).contains(&width) || !(1..=MAX_SIDE).contains(&height) {
            return Err("Invalid change mask dimensions".into());
        }
        let pixels = width * height;
        let denominators = [pixels, number(16), number(20), number(24)];
        let plane_count = (bytes.len() - HEADER_SIZE_V1) / pixels;
        if (bytes.len() != HEADER_SIZE_V1 + 4 * pixels && bytes.len() != HEADER_SIZE_V1 + 7 * pixels)
            || denominators.iter().any(|&count| count > pixels)
        {
            return Err("Change mask length or pixel counts do not match its dimensions".into());
        }
        let mut planes = bytes[HEADER_SIZE_V1..].chunks_exact(pixels);
        let full = planes.next().expect("mask length checked");
        let furniture = planes.next().expect("mask length checked");
        let scene = planes.next().expect("mask length checked");
        let boundary = planes.next().expect("mask length checked");
        let ratio = |plane: &[u8], denominator: usize| -> Result<f64, Box<dyn Error>> {
            let changed = plane.iter().filter(|&&value| value != 0).count();
            if changed > denominator {
                return Err("Change mask contains more changed pixels than its region".into());
            }
            Ok(if denominator > 0 {
                changed as f64 / denominator as f64
            } else {
                0.0
            })
        };
        let full_ratio = ratio(full, denominators[0])?;
        let furniture_ratio = ratio(furniture, denominators[1])?;
        let scene_ratio = ratio(scene, denominators[2])?;
        let intrusion = ratio(boundary, denominators[3])?;
        let (region, region_size) = if denominators[1] > 0 {
            (furniture, denominators[1])
        } else {
            (full, pixels)
        };
        let mut results = vec![
            ("changedAreaPercentage", full_ratio),
            (
                "furnitureChangedAreaPercentage",
                if denominators[1] > 0 {
                    furniture_ratio
                } else {
                    full_ratio
                },
            ),
            ("sceneCleanupAreaPercentage", scene_ratio),
            ("sceneCleanupIntrusionPercentage", intrusion),
            (
                "boundaryContinuityScore",
                1.0 - (intrusion * 2.5).clamp(0.0, 1.0),
            ),
            (
                "largestChangedRegionPercentage",
                largest_eight_connected(region, width, height) as f64 / region_size as f64,
            ),
        ];

        if plane_count == 7 {
            let orig_gray = planes.next().expect("orig_gray checked");
            let aligned_gray = planes.next().expect("aligned_gray checked");
            let furniture_mask = planes.next().expect("furniture_mask checked");
            let ssim_res = ssim::calculate_ssim_pair(
                orig_gray,
                aligned_gray,
                width,
                height,
                Some(furniture_mask),
            )?;
            results.push(("structuralSimilarity", ssim_res.global));
            results.push(("furnitureSsim", ssim_res.masked));
            results.push((
                "silhouetteSimilarity",
                silhouette::similarity(orig_gray, aligned_gray, furniture_mask),
            ));
        }

        return Ok(MeasuredMetrics {
            floats: results,
            bools: Vec::new(),
        });
    }

    Err("Invalid change mask stream signature".into())
}

fn largest_eight_connected(plane: &[u8], width: usize, height: usize) -> usize {
    let mut unvisited = plane.to_vec();
    let mut stack = Vec::new();
    let mut largest = 0;
    for start in 0..unvisited.len() {
        if unvisited[start] == 0 {
            continue;
        }
        unvisited[start] = 0;
        stack.push(start);
        let mut size = 0;
        while let Some(index) = stack.pop() {
            size += 1;
            let x = index % width;
            let y = index / width;
            for row in y.saturating_sub(1)..=(y + 1).min(height - 1) {
                for column in x.saturating_sub(1)..=(x + 1).min(width - 1) {
                    let neighbor = row * width + column;
                    if unvisited[neighbor] != 0 {
                        unvisited[neighbor] = 0;
                        stack.push(neighbor);
                    }
                }
            }
        }
        largest = largest.max(size);
    }
    largest
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn diagonal_changes_are_connected_without_wrapping_at_row_edges() {
        assert_eq!(
            largest_eight_connected(&[255, 0, 0, 0, 255, 0, 0, 0, 255], 3, 3),
            3
        );
        assert_eq!(largest_eight_connected(&[0, 0, 255, 255, 0, 0], 3, 2), 1);
    }

    #[test]
    fn uses_full_image_when_the_furniture_mask_is_empty() -> Result<(), Box<dyn Error>> {
        let mut bytes = SIGNATURE_V1.to_vec();
        for number in [2_u32, 2, 0, 1, 1] {
            bytes.extend(number.to_le_bytes());
        }
        bytes.extend([255, 0, 0, 255, 0, 0, 0, 0, 255, 0, 0, 0, 0, 0, 0, 255]);
        let results = measure(&bytes)?;
        assert_eq!(
            results.iter().map(|(_, value)| *value).collect::<Vec<_>>(),
            vec![0.5, 0.5, 1.0, 1.0, 0.0, 0.5]
        );
        bytes.pop();
        assert!(measure(&bytes).is_err());
        Ok(())
    }

    #[test]
    fn measures_seven_planes_including_ssim() -> Result<(), Box<dyn Error>> {
        let mut bytes = SIGNATURE_V1.to_vec();
        for number in [2_u32, 2, 0, 1, 1] {
            bytes.extend(number.to_le_bytes());
        }
        // 4 change mask planes (4 x 4 = 16 bytes)
        bytes.extend([255, 0, 0, 255, 0, 0, 0, 0, 255, 0, 0, 0, 0, 0, 0, 255]);
        // 3 ssim planes: orig_gray, aligned_gray, furniture_mask (3 x 4 = 12 bytes)
        // Identical orig and aligned gray (all 128) -> SSIM = 1.0
        bytes.extend([128, 128, 128, 128]); // orig
        bytes.extend([128, 128, 128, 128]); // aligned
        bytes.extend([255, 255, 255, 255]); // mask
        let results = measure(&bytes)?;
        assert_eq!(results.len(), 9);
        assert_eq!(results[6].0, "structuralSimilarity");
        assert_eq!(results[6].1, 1.0);
        assert_eq!(results[7].0, "furnitureSsim");
        assert_eq!(results[7].1, 1.0);
        assert_eq!(results[8], ("silhouetteSimilarity", 1.0));
        Ok(())
    }

    #[test]
    fn measures_eighteen_planes_v2() -> Result<(), Box<dyn Error>> {
        let mut bytes = SIGNATURE_V2.to_vec();
        // width = 2, height = 2
        bytes.extend(2_u32.to_le_bytes());
        bytes.extend(2_u32.to_le_bytes());
        // furniture_pixels = 4, scene_pixels = 4, boundary_pixels = 4, removable_scene_pixels = 0
        bytes.extend(4_u32.to_le_bytes());
        bytes.extend(4_u32.to_le_bytes());
        bytes.extend(4_u32.to_le_bytes());
        bytes.extend(0_u32.to_le_bytes());
        // effective_tolerance = 2.0 (f64, 8 bytes)
        bytes.extend(2.0_f64.to_le_bytes());
        // min_cluster_pixels = 2, plane_count = 18
        bytes.extend(2_u32.to_le_bytes());
        bytes.extend(18_u32.to_le_bytes());

        assert_eq!(bytes.len(), HEADER_SIZE_V2);

        // 18 planes of 4 bytes each (total 72 bytes)
        // 0: full
        bytes.extend([0, 0, 0, 0]);
        // 1: furniture
        bytes.extend([0, 0, 0, 0]);
        // 2: scene
        bytes.extend([0, 0, 0, 0]);
        // 3: boundary
        bytes.extend([0, 0, 0, 0]);
        // 4: orig_gray
        bytes.extend([128, 128, 128, 128]);
        // 5: aligned_gray
        bytes.extend([128, 128, 128, 128]);
        // 6: furniture_mask
        bytes.extend([255, 255, 255, 255]);
        // 7: orig_coarse_edges
        bytes.extend([255, 0, 0, 255]);
        // 8: rest_coarse_edges
        bytes.extend([255, 0, 0, 255]);
        // 9: orig_med_edges
        bytes.extend([255, 0, 0, 255]);
        // 10: rest_med_edges
        bytes.extend([255, 0, 0, 255]);
        // 11: removable_scene_mask
        bytes.extend([0, 0, 0, 0]);
        // 12..14: orig_lab (L, a, b)
        bytes.extend([100, 100, 100, 100]);
        bytes.extend([128, 128, 128, 128]);
        bytes.extend([128, 128, 128, 128]);
        // 15..17: aligned_lab (L, a, b)
        bytes.extend([100, 100, 100, 100]);
        bytes.extend([128, 128, 128, 128]);
        bytes.extend([128, 128, 128, 128]);

        let results = measure(&bytes)?;
        assert_eq!(results.len(), 31);

        let map: std::collections::HashMap<_, _> = results.into_iter().collect();
        assert_eq!(*map.get("structuralSimilarity").unwrap(), 1.0);
        assert_eq!(*map.get("furnitureSsim").unwrap(), 1.0);
        assert_eq!(*map.get("silhouetteSimilarity").unwrap(), 1.0);
        assert_eq!(*map.get("edgeSimilarity").unwrap(), 1.0);
        assert_eq!(*map.get("edgePrecision").unwrap(), 1.0);
        assert_eq!(*map.get("edgeRecall").unwrap(), 1.0);
        assert_eq!(*map.get("rawColorDifference").unwrap(), 0.0);
        assert_eq!(*map.get("normalizedColorDistributionDifference").unwrap(), 0.0);
        assert_eq!(*map.get("unexpectedEdgeClusterCount").unwrap(), 0.0);
        assert_eq!(*map.get("unexpectedEdgeRatio").unwrap(), 0.0);
        assert_eq!(*map.get("missingEdgeRatio").unwrap(), 0.0);
        Ok(())
    }

    #[test]
    fn v2_rejects_incompatible_plane_count_or_length() {
        let mut bytes = SIGNATURE_V2.to_vec();
        bytes.extend(2_u32.to_le_bytes());
        bytes.extend(2_u32.to_le_bytes());
        bytes.extend(4_u32.to_le_bytes());
        bytes.extend(4_u32.to_le_bytes());
        bytes.extend(4_u32.to_le_bytes());
        bytes.extend(0_u32.to_le_bytes());
        bytes.extend(2.0_f64.to_le_bytes());
        bytes.extend(2_u32.to_le_bytes());
        // Say plane count is 17 instead of 18
        bytes.extend(17_u32.to_le_bytes());
        bytes.extend(vec![0u8; 17 * 4]);
        assert!(measure(&bytes).is_err());
    }

    #[test]
    fn rejects_invalid_signature() {
        let mut bytes = b"INVALID!".to_vec();
        bytes.extend(vec![0u8; 100]);
        assert!(measure(&bytes).is_err());
    }

    #[test]
    fn photographic_improvement_near_identical_threshold() {
        // When source has defects and candidate is near-identical (SSIM >= 0.995)
        let ssim_high = 0.995002;
        let ssim_low = 0.994998;

        let res_high = assess_photographic_improvement(
            ssim_high, 0.05, 0.02, 2.0, 1.0, 0.0, 10.0, 10.0, true, false, false,
        );
        assert_eq!(res_high, 0); // Insufficient

        let res_low = assess_photographic_improvement(
            ssim_low, 0.05, 0.02, 2.0, 1.0, 0.0, 10.0, 10.0, true, false, false,
        );
        // Gains are 0, so meaningfulGains == 0 -> Insufficient
        assert_eq!(res_low, 0);

        // With meaningful gains (sharpness + contrast):
        let res_high_gains = assess_photographic_improvement(
            ssim_high, 0.30, 0.15, 12.0, 6.0, 0.0, 10.0, 10.0, true, false, false,
        );
        // Because sharpness >= 0.15, nearIdentical is false, meaningfulGains >= 2 -> Strong
        assert_eq!(res_high_gains, 2);

        // Near-identical boundary flip: gains are small, so SSIM >= 0.995 triggers near-identical
        let report = json!({
            "structuralSimilarity": 0.990,
            "sharpnessGain": 0.05,
            "contrastGain": 0.02,
            "dynamicRangeGain": 2.0,
            "hazeReduction": 1.0,
            "colorCastReduction": 0.0,
            "noiseEstimateBefore": 10.0,
            "noiseEstimateAfter": 10.0,
            "sourceHasMeasurableDefects": true,
            "sourceColorCastDetected": false,
            "sourceHazeRegressedPossible": false,
            "enableQualityGainEvaluation": true,
            "photographicImprovement": 1,
            "evidences": []
        });

        // Test applying change metrics with planes
        let mut response = json!({
            "changeMasksAvailable": true,
            "report": report
        });

        // Write a temp change mask file with 7 planes (all 128 -> SSIM = 1.0 >= 0.995)
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("planes.bin");
        let mut bytes = SIGNATURE_V1.to_vec();
        for number in [2_u32, 2, 0, 1, 1] {
            bytes.extend(number.to_le_bytes());
        }
        bytes.extend([255, 0, 0, 255, 0, 0, 0, 0, 255, 0, 0, 0, 0, 0, 0, 255]);
        bytes.extend([128, 128, 128, 128]); // orig
        bytes.extend([128, 128, 128, 128]); // aligned
        bytes.extend([255, 255, 255, 255]); // mask
        std::fs::write(&path, bytes).unwrap();

        apply_change_metrics(&mut response, &path, None).unwrap();

        let updated_report = &response["report"];
        assert_eq!(updated_report["structuralSimilarity"], 1.0);
        assert_eq!(updated_report["photographicImprovement"], 0); // Insufficient
        let evidences = updated_report["evidences"].as_array().unwrap();
        assert!(evidences.iter().any(|e| e["type"] == "InsufficientPhotographicImprovement"));
    }

    #[test]
    fn measures_twenty_four_planes_v3() -> Result<(), Box<dyn Error>> {
        let mut bytes = SIGNATURE_V3.to_vec();
        // width = 2, height = 2
        bytes.extend(2_u32.to_le_bytes());
        bytes.extend(2_u32.to_le_bytes());
        // furniture_pixels = 4, scene_pixels = 4, boundary_pixels = 4, removable_scene_pixels = 0
        bytes.extend(4_u32.to_le_bytes());
        bytes.extend(4_u32.to_le_bytes());
        bytes.extend(4_u32.to_le_bytes());
        bytes.extend(0_u32.to_le_bytes());
        // effective_tolerance = 2.0 (f64, 8 bytes)
        bytes.extend(2.0_f64.to_le_bytes());
        // min_cluster_pixels = 2, plane_count = 24
        bytes.extend(2_u32.to_le_bytes());
        bytes.extend(24_u32.to_le_bytes());
        // rest_width = 2, rest_height = 2
        bytes.extend(2_u32.to_le_bytes());
        bytes.extend(2_u32.to_le_bytes());

        assert_eq!(bytes.len(), HEADER_SIZE_V3);

        // 18 orig-sized planes of 4 bytes each (72 bytes)
        bytes.extend([0, 0, 0, 0]); // 0: full
        bytes.extend([0, 0, 0, 0]); // 1: furniture
        bytes.extend([0, 0, 0, 0]); // 2: scene
        bytes.extend([0, 0, 0, 0]); // 3: boundary
        bytes.extend([128, 128, 128, 128]); // 4: orig_gray
        bytes.extend([128, 128, 128, 128]); // 5: aligned_gray
        bytes.extend([255, 255, 255, 255]); // 6: furniture_mask
        bytes.extend([255, 0, 0, 255]); // 7: orig_coarse_edges
        bytes.extend([255, 0, 0, 255]); // 8: rest_coarse_edges
        bytes.extend([255, 0, 0, 255]); // 9: orig_med_edges
        bytes.extend([255, 0, 0, 255]); // 10: rest_med_edges
        bytes.extend([0, 0, 0, 0]); // 11: removable_scene_mask
        bytes.extend([100, 100, 100, 100]); // 12: orig_lab_l
        bytes.extend([128, 128, 128, 128]); // 13: orig_lab_a
        bytes.extend([128, 128, 128, 128]); // 14: orig_lab_b
        bytes.extend([100, 100, 100, 100]); // 15: aligned_lab_l
        bytes.extend([128, 128, 128, 128]); // 16: aligned_lab_a
        bytes.extend([128, 128, 128, 128]); // 17: aligned_lab_b

        // 6 quality analysis planes:
        bytes.extend([128, 128, 128, 128]); // 18: rest_gray
        bytes.extend([100, 100, 100, 100]); // 19: rest_lab_l
        bytes.extend([128, 128, 128, 128]); // 20: rest_lab_a
        bytes.extend([128, 128, 128, 128]); // 21: rest_lab_b
        bytes.extend([50, 50, 50, 50]); // 22: orig_dark_ch
        bytes.extend([50, 50, 50, 50]); // 23: rest_dark_ch

        let results = measure(&bytes)?;
        assert_eq!(results.len(), 54);
        assert_eq!(results.bools.len(), 3);

        let map: std::collections::HashMap<_, _> = results.into_iter().collect();
        assert_eq!(*map.get("structuralSimilarity").unwrap(), 1.0);
        assert_eq!(*map.get("furnitureSsim").unwrap(), 1.0);
        assert_eq!(*map.get("sharpnessBefore").unwrap(), 0.0);
        assert_eq!(*map.get("sharpnessAfter").unwrap(), 0.0);
        assert_eq!(*map.get("sharpnessGain").unwrap(), 0.0);
        assert_eq!(*map.get("exposureBefore").unwrap(), 128.0);
        assert_eq!(*map.get("exposureAfter").unwrap(), 128.0);
        assert_eq!(*map.get("exposureShift").unwrap(), 0.0);
        assert_eq!(*map.get("hazeMetricBefore").unwrap(), 50.0);
        assert_eq!(*map.get("hazeMetricAfter").unwrap(), 50.0);
        assert_eq!(*map.get("hazeReduction").unwrap(), 0.0);
        assert_eq!(*map.get("colorCastMetricBefore").unwrap(), 0.0);
        assert_eq!(*map.get("colorCastMetricAfter").unwrap(), 0.0);
        assert_eq!(*map.get("colorCastReduction").unwrap(), 0.0);
        assert_eq!(*map.get("whiteBalanceShift").unwrap(), 0.0);
        Ok(())
    }

    #[test]
    fn v3_rejects_incompatible_plane_count_or_length() {
        let mut bytes = SIGNATURE_V3.to_vec();
        bytes.extend(2_u32.to_le_bytes());
        bytes.extend(2_u32.to_le_bytes());
        bytes.extend(4_u32.to_le_bytes());
        bytes.extend(4_u32.to_le_bytes());
        bytes.extend(4_u32.to_le_bytes());
        bytes.extend(0_u32.to_le_bytes());
        bytes.extend(2.0_f64.to_le_bytes());
        bytes.extend(2_u32.to_le_bytes());
        // Say plane count is 23 instead of 24
        bytes.extend(23_u32.to_le_bytes());
        bytes.extend(2_u32.to_le_bytes());
        bytes.extend(2_u32.to_le_bytes());
        bytes.extend(vec![0u8; 23 * 4]);
        assert!(measure(&bytes).is_err());
    }
}
