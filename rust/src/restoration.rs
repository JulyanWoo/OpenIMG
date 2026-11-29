use std::{
    error::Error,
    fs::File,
    io,
    path::Path,
};

use serde::Deserialize;
use serde_json::{Value, json};
use sha2::{Digest, Sha256};

use crate::detection;
use crate::metrics::{hardware_absence, masks, orb_matching, warp};

pub fn run(
    original: &Path,
    models: &Path,
    runtime: &Path,
    candidate: Option<&Path>,
) -> Result<(), Box<dyn Error>> {
    let source_sha256 = hash(original)?;
    let prepared = analyze_source(
        original,
        models,
        runtime,
        source_sha256.clone(),
        candidate.is_none(),
    )?;
    let response = match candidate {
        Some(candidate) if prepared["status"] == "Prepared" => {
            let candidate_sha256 = hash(candidate)?;
            validate_prepared(
                original,
                candidate,
                source_sha256,
                &candidate_sha256,
                &prepared["contract"],
            )?
        }
        _ => prepared,
    };
    println!("{}", serde_json::to_string_pretty(&response)?);
    Ok(())
}

pub fn hash(path: &Path) -> Result<String, Box<dyn Error>> {
    let mut digest = Sha256::new();
    io::copy(&mut File::open(path)?, &mut digest)?;
    Ok(format!("{:x}", digest.finalize()))
}

pub fn prepare(
    original: &Path,
    models: &Path,
    runtime: &Path,
    source_sha256: String,
) -> Result<Value, Box<dyn Error>> {
    analyze_source(original, models, runtime, source_sha256, true)
}

fn analyze_source(
    original: &Path,
    models: &Path,
    runtime: &Path,
    source_sha256: String,
    render_prompt: bool,
) -> Result<Value, Box<dyn Error>> {
    let detection = detection::detect(original, models, runtime)?;
    let opencv = crate::opencv::OpenCv::load()?;
    let response = crate::source_preparation::analyze(&opencv, original, &source_sha256, &detection)?;
    if hash(original)? != source_sha256 {
        return Err("Original changed during analysis".into());
    }
    prepare_source(response, render_prompt)
}

pub fn validate_prepared(
    original: &Path,
    candidate: &Path,
    source_sha256: String,
    candidate_sha256: &str,
    contract: &Value,
) -> Result<Value, Box<dyn Error>> {
    if hash(original)? != source_sha256 || hash(candidate)? != candidate_sha256 {
        return Err("Original or candidate changed before validation".into());
    }
    let result = validate_prepared_native(original, candidate, contract)?;
    if hash(original)? != source_sha256 || hash(candidate)? != candidate_sha256 {
        return Err("Original or candidate changed during validation".into());
    }
    Ok(result)
}

fn crop_plane(plane: &[u8], width: usize, x: usize, y: usize, w: usize, h: usize) -> Vec<u8> {
    let mut sub = Vec::with_capacity(w * h);
    for row in 0..h {
        let start = (y + row) * width + x;
        sub.extend_from_slice(&plane[start..start + w]);
    }
    sub
}

fn is_protected_or_hardware_component(comp: &Value) -> bool {
    if let Some(importance) = comp.get("importance").and_then(|v| v.as_str()) {
        if importance.eq_ignore_ascii_case("protected") {
            return true;
        }
    }
    let c_type = comp.get("type").and_then(|v| v.as_str()).unwrap_or("").to_ascii_lowercase();
    let c_id = comp.get("id").and_then(|v| v.as_str()).unwrap_or("").to_ascii_lowercase();
    let keywords = [
        "hinge", "strut", "handle", "door", "drawer", "rail", "glass", "panel", "shelf",
    ];
    keywords.iter().any(|&k| c_type.contains(k))
        || ["hinge", "strut", "handle", "door", "drawer"].iter().any(|&k| c_id.contains(k))
}

fn evaluate_component_level(
    width: usize,
    height: usize,
    orig_gray_bytes: &[u8],
    aligned_gray_bytes: &[u8],
    orig_coarse_edges_bytes: &[u8],
    rest_coarse_edges_bytes: &[u8],
    not_edge_dilated: &[u8],
    orig_lab_l: &[u8],
    orig_lab_a: &[u8],
    orig_lab_b: &[u8],
    aligned_lab_l: &[u8],
    aligned_lab_a: &[u8],
    aligned_lab_b: &[u8],
    diff_binary: &[u8],
    edge_aligned_changes: &[u8],
    interior_changes: &[u8],
    contract: &Value,
    effective_tolerance: f64,
    min_cluster_pixels: usize,
    photo_edge: bool,
    evidences: &mut Vec<Value>,
    max_interior_change: &mut f64,
) -> Result<Vec<Value>, Box<dyn Error>> {
    let mut components_list = Vec::new();
    if let Some(comps) = contract.get("components").and_then(|v| v.as_array()) {
        if !comps.is_empty() {
            components_list = comps.clone();
        }
    }
    if components_list.is_empty() {
        if let Some(struct_regs) = contract.get("structuralRegions").and_then(|v| v.as_array()) {
            for s in struct_regs {
                let r_type = s.get("regionType").and_then(|v| v.as_str()).unwrap_or("");
                let id = s.get("id").and_then(|v| v.as_str()).unwrap_or("");
                let reg = s.get("region").cloned().unwrap_or(Value::Null);
                if !reg.is_null() {
                    components_list.push(json!({
                        "id": id,
                        "region": reg,
                        "type": r_type,
                        "color": "observed neutral structural tone",
                        "material": "observed finish",
                        "isStructural": true,
                        "preserveGeometry": true,
                        "description": s.get("notes"),
                        "notes": s.get("notes"),
                    }));
                }
            }
        }
        if let Some(hardware) = contract.get("hardware").and_then(|v| v.as_array()) {
            for h in hardware {
                let id = h.get("id").and_then(|v| v.as_str()).unwrap_or("");
                let reg = h.get("region").cloned().unwrap_or(Value::Null);
                let g_type = h.get("geometryType").and_then(|v| v.as_str()).unwrap_or("hardware_candidate");
                if !reg.is_null() {
                    components_list.push(json!({
                        "id": id,
                        "region": reg,
                        "type": g_type,
                        "color": "observed hardware tone",
                        "material": "metallic finish",
                        "isStructural": false,
                        "preserveGeometry": true,
                        "description": "Candidate localized hardware feature.",
                        "notes": "Candidate localized hardware feature.",
                    }));
                }
            }
        }
    }

    let mut component_results = Vec::new();
    for comp in &components_list {
        let reg = match comp.get("region") {
            Some(r) if !r.is_null() => r,
            _ => continue,
        };
        let rx = reg.get("x").and_then(|v| v.as_f64()).unwrap_or(-1.0);
        let ry = reg.get("y").and_then(|v| v.as_f64()).unwrap_or(-1.0);
        let rw = reg.get("width").and_then(|v| v.as_f64()).unwrap_or(-1.0);
        let rh = reg.get("height").and_then(|v| v.as_f64()).unwrap_or(-1.0);
        if rw <= 0.0 || rh <= 0.0 || rx < 0.0 || ry < 0.0 || rx >= 1.0 || ry >= 1.0 {
            continue;
        }
        let x = ((rx * width as f64) as usize).min(width - 1);
        let y = ((ry * height as f64) as usize).min(height - 1);
        let w = (((rw * width as f64) as usize).max(1)).min(width - x);
        let h = (((rh * height as f64) as usize).max(1)).min(height - y);
        if w < 6 || h < 6 {
            continue;
        }

        let sub_orig_gray = crop_plane(orig_gray_bytes, width, x, y, w, h);
        let sub_aligned_gray = crop_plane(aligned_gray_bytes, width, x, y, w, h);
        let sub_orig_edges = crop_plane(orig_coarse_edges_bytes, width, x, y, w, h);
        let sub_rest_edges = crop_plane(rest_coarse_edges_bytes, width, x, y, w, h);
        let sub_not_edge_dilated = crop_plane(not_edge_dilated, width, x, y, w, h);
        let sub_orig_lab_l = crop_plane(orig_lab_l, width, x, y, w, h);
        let sub_orig_lab_a = crop_plane(orig_lab_a, width, x, y, w, h);
        let sub_orig_lab_b = crop_plane(orig_lab_b, width, x, y, w, h);
        let sub_aligned_lab_l = crop_plane(aligned_lab_l, width, x, y, w, h);
        let sub_aligned_lab_a = crop_plane(aligned_lab_a, width, x, y, w, h);
        let sub_aligned_lab_b = crop_plane(aligned_lab_b, width, x, y, w, h);
        let sub_diff = crop_plane(diff_binary, width, x, y, w, h);
        let sub_edge_aligned = crop_plane(edge_aligned_changes, width, x, y, w, h);
        let sub_interior = crop_plane(interior_changes, width, x, y, w, h);

        let mut sub_planes = Vec::with_capacity(w * h * 11);
        sub_planes.extend_from_slice(&sub_orig_gray);
        sub_planes.extend_from_slice(&sub_aligned_gray);
        sub_planes.extend_from_slice(&sub_orig_edges);
        sub_planes.extend_from_slice(&sub_rest_edges);
        sub_planes.extend_from_slice(&sub_not_edge_dilated);
        sub_planes.extend_from_slice(&sub_orig_lab_l);
        sub_planes.extend_from_slice(&sub_orig_lab_a);
        sub_planes.extend_from_slice(&sub_orig_lab_b);
        sub_planes.extend_from_slice(&sub_aligned_lab_l);
        sub_planes.extend_from_slice(&sub_aligned_lab_a);
        sub_planes.extend_from_slice(&sub_aligned_lab_b);

        let comp_min_cluster = 10.max(min_cluster_pixels);
        let m = crate::metrics::component::measure(w, h, &sub_planes, effective_tolerance, comp_min_cluster)?;

        let comp_ssim = m["structuralSimilarity"].as_f64().unwrap_or(1.0);
        let edge_precision = m["edgePrecision"].as_f64().unwrap_or(1.0);
        let edge_recall = m["edgeRecall"].as_f64().unwrap_or(1.0);
        let edge_f1 = m["edgeF1"].as_f64().unwrap_or(1.0);
        let unexpected_edge_ratio = m["unexpectedEdgeRatio"].as_f64().unwrap_or(0.0);
        let missing_edge_ratio = m["missingEdgeRatio"].as_f64().unwrap_or(0.0);
        let mean_edge_distance = m["meanEdgeDistance"].as_f64().unwrap_or(0.0);
        let cluster_count = m["clusterCount"].as_u64().unwrap_or(0) as usize;
        let largest_pixels = m["largestClusterPixels"].as_u64().unwrap_or(0) as usize;
        let largest_ratio = m["largestClusterRatio"].as_f64().unwrap_or(0.0);
        let norm_color_diff = m["normalizedColorDifference"].as_f64().unwrap_or(0.0);
        let lum_delta = m["luminanceDelta"].as_f64().unwrap_or(0.0);
        let chroma_delta = m["chromaDelta"].as_f64().unwrap_or(0.0);
        let chromatic_dist = m["chromaticDistance"].as_f64().unwrap_or(0.0);

        let total_sub_pixels = w * h;
        let total_changed_pixels = sub_diff.iter().filter(|&&p| p != 0).count();
        let total_changed_ratio = total_changed_pixels as f64 / total_sub_pixels as f64;
        let edge_aligned_pixels = sub_edge_aligned.iter().filter(|&&p| p != 0).count();
        let edge_aligned_ratio = edge_aligned_pixels as f64 / total_sub_pixels as f64;
        let interior_pixels = sub_interior.iter().filter(|&&p| p != 0).count();
        let interior_ratio = interior_pixels as f64 / total_sub_pixels as f64;
        let sub_orig_edge_count = sub_orig_edges.iter().filter(|&&p| p != 0).count();

        let is_protected = is_protected_or_hardware_component(comp);
        let importance = comp.get("importance").and_then(|v| v.as_str()).unwrap_or(if is_protected { "high" } else { "normal" });
        let comp_id = comp.get("id").and_then(|v| v.as_str()).unwrap_or("");
        let comp_type = comp.get("type").and_then(|v| v.as_str()).unwrap_or("");
        let is_structural = comp.get("isStructural").and_then(|v| v.as_bool()).unwrap_or(false);
        let comp_mat = comp.get("material").and_then(|v| v.as_str()).unwrap_or("");

        let is_glass = comp_type.to_ascii_lowercase().contains("glass") || comp_mat.to_ascii_lowercase().contains("glass");
        let comp_changed_area_threshold = if is_glass { 0.35 } else { 0.05 };

        let min_interior_pixels = 20.min(5.max((total_sub_pixels as f64 * 0.15) as usize));
        let is_significant_interior = interior_ratio > comp_changed_area_threshold && interior_pixels >= min_interior_pixels;

        let is_photographic_luminance_shift = chromatic_dist <= 8.0;
        let is_photo_edge_gain = photo_edge
            || evidences.iter().any(|e| e["type"] == "EdgeAlignedPhotometricChange" && e["passed"] == true);
        let is_photographic_enhancement = is_photo_edge_gain
            && is_photographic_luminance_shift
            && (edge_recall >= 0.85 || sub_orig_edge_count <= 15);

        let has_new_structure = cluster_count > 0 && largest_pixels >= comp_min_cluster && largest_ratio >= 0.05 && interior_pixels >= min_interior_pixels;
        let has_missing_structure = missing_edge_ratio > 0.40 && sub_orig_edge_count > 15;

        let is_corroborated_physical_addition = !is_photographic_enhancement
            && (largest_pixels >= 60
                || interior_pixels >= 80
                || (edge_recall < 0.85 && sub_orig_edge_count > 15)
                || (interior_ratio > edge_aligned_ratio && total_sub_pixels >= 3000));

        if is_protected && !is_glass && ((chromatic_dist > 8.0 && interior_ratio > comp_changed_area_threshold) || (has_new_structure && is_corroborated_physical_addition) || has_missing_structure) {
            if interior_ratio > *max_interior_change {
                *max_interior_change = interior_ratio;
            }
        }
        let mut comp_evidences = Vec::new();
        let mut decision_hint = "Pass";
        let cat = if is_structural { 0u8 } else { 6u8 }; // Structural or Component

        if has_new_structure {
            let severity = if is_protected && is_corroborated_physical_addition { 2u8 } else { 1u8 };
            decision_hint = "NeedsReview";
            let msg = if is_protected {
                if severity == 2 {
                    format!("Added structure detected inside protected component: {} ({} px cluster, {:.1} % of component edges).", comp_id, largest_pixels, largest_ratio * 100.0)
                } else {
                    format!("Possible added detail detected inside protected component: {} ({} px cluster, {:.1} % of component edges). Requires human review.", comp_id, largest_pixels, largest_ratio * 100.0)
                }
            } else {
                format!("Unexpected localized structural cluster detected in component: {} ({} px cluster).", comp_id, largest_pixels)
            };
            let ev = json!({
                "category": cat,
                "type": "ComponentStructureAdded",
                "score": largest_ratio,
                "threshold": 0.05,
                "severity": severity,
                "passed": false,
                "region": comp_id,
                "message": msg
            });
            comp_evidences.push(ev.clone());
            evidences.push(ev);
        }

        if has_missing_structure {
            let severity = if is_protected { 2u8 } else { 1u8 };
            if decision_hint == "Pass" {
                decision_hint = "NeedsReview";
            }
            let ev = json!({
                "category": cat,
                "type": "ComponentStructureRemoved",
                "score": missing_edge_ratio,
                "threshold": 0.40,
                "severity": severity,
                "passed": false,
                "region": comp_id,
                "message": format!("Original structural edges missing from component: {} ({:.1} % missing).", comp_id, missing_edge_ratio * 100.0)
            });
            comp_evidences.push(ev.clone());
            evidences.push(ev);
        }

        if is_significant_interior {
            if decision_hint == "Pass" {
                decision_hint = "NeedsReview";
            }
            if chromatic_dist > 8.0 {
                let severity = if is_protected { 2u8 } else { 1u8 };
                let ev = json!({
                    "category": 6u8, // Component
                    "type": "ComponentColorIdentityChanged",
                    "score": chromatic_dist,
                    "threshold": 8.0,
                    "severity": severity,
                    "passed": false,
                    "region": comp_id,
                    "message": format!("Component '{}' exhibited chromatic color shift (Delta C = {:.1} > 8.0, interior changed {:.1} %). Possible recoloring.", comp_id, chromatic_dist, interior_ratio * 100.0)
                });
                comp_evidences.push(ev.clone());
                evidences.push(ev);
            } else if !has_new_structure {
                let ev = json!({
                    "category": cat,
                    "type": "PhotometricLuminanceChange",
                    "score": interior_ratio,
                    "threshold": comp_changed_area_threshold,
                    "severity": 1u8, // WARNING
                    "passed": false,
                    "region": comp_id,
                    "message": format!("Component '{}' interior luminance changed ({:.1} % > {:.1} %, {} interior px, chromatic Delta C = {:.1} <= 8.0).", comp_id, interior_ratio * 100.0, comp_changed_area_threshold * 100.0, interior_pixels, chromatic_dist)
                });
                comp_evidences.push(ev.clone());
                evidences.push(ev);
            }
        } else if total_changed_ratio > comp_changed_area_threshold && !has_new_structure && !has_missing_structure && edge_recall >= 0.85 {
            let ev = json!({
                "category": 6u8, // Component
                "type": "EdgeAlignedPhotometricChange",
                "score": edge_aligned_ratio,
                "threshold": comp_changed_area_threshold,
                "severity": 0u8, // INFO
                "passed": true,
                "region": comp_id,
                "message": format!("Component '{}' exhibited photographic edge enhancement ({:.1} % edge-aligned, {:.1} % interior). Physical geometry preserved.", comp_id, edge_aligned_ratio * 100.0, interior_ratio * 100.0)
            });
            comp_evidences.push(ev.clone());
            evidences.push(ev);
        }

        let comp_result = json!({
            "componentId": comp_id,
            "componentType": comp_type,
            "region": comp["region"],
            "isStructural": is_structural,
            "importance": importance,
            "structuralSimilarity": comp_ssim,
            "edgePrecision": edge_precision,
            "edgeRecall": edge_recall,
            "edgeF1": edge_f1,
            "unexpectedEdgeRatio": unexpected_edge_ratio,
            "missingEdgeRatio": missing_edge_ratio,
            "unexpectedEdgeClusterCount": cluster_count,
            "largestUnexpectedEdgeClusterPixels": largest_pixels,
            "largestUnexpectedEdgeClusterRatio": largest_ratio,
            "normalizedColorDifference": norm_color_diff,
            "changedAreaPercentage": total_changed_ratio,
            "decisionHint": decision_hint,
            "evidences": comp_evidences,
            "totalChangedAreaRatio": total_changed_ratio,
            "edgeAlignedChangedAreaRatio": edge_aligned_ratio,
            "interiorChangedAreaRatio": interior_ratio,
            "totalPixels": total_sub_pixels,
            "totalChangedPixels": total_changed_pixels,
            "edgeAlignedChangedPixels": edge_aligned_pixels,
            "interiorChangedPixels": interior_pixels,
            "colorIdentityDelta": chromatic_dist,
            "luminanceDelta": lum_delta,
            "chromaDelta": chroma_delta,
            "structuralBoundaryShift": mean_edge_distance
        });
        component_results.push(comp_result);
    }

    Ok(component_results)
}

fn assess_hardware_absence(
    opencv: &crate::opencv::OpenCv,
    original: &crate::opencv::Mat,
    candidate: &crate::opencv::Mat,
    contract: &Value,
) -> Result<Vec<Value>, Box<dyn Error>> {
    let mut evidence = Vec::new();
    for constraint in contract["hardwareAbsenceConstraints"].as_array().into_iter().flatten() {
        if constraint["strict"] != true || constraint["confidence"].as_f64().unwrap_or(0.0) < 0.70 {
            continue;
        }
        let region: crate::source_preparation::NormalizedRectangle =
            serde_json::from_value(constraint["region"].clone())?;
        let image_width = original.width();
        let image_height = original.height();
        let x = ((region.x * f64::from(image_width)) as i32).clamp(0, image_width - 1);
        let y = ((region.y * f64::from(image_height)) as i32).clamp(0, image_height - 1);
        let width = ((region.width * f64::from(image_width)) as i32).clamp(1, image_width - x);
        let height = ((region.height * f64::from(image_height)) as i32).clamp(1, image_height - y);
        let original_crop = original.sub_mat(x, y, width, height)?;
        let candidate_crop = candidate.sub_mat(x, y, width, height)?;
        let mut edges = opencv.canny(&original_crop, 50.0, 130.0, 3)?.to_bytes()?;
        edges.extend(opencv.canny(&candidate_crop, 50.0, 130.0, 3)?.to_bytes()?);
        let result = hardware_absence::measure(width as usize, height as usize, &edges);
        if result["violated"] == true {
            let id = constraint["constraintId"].as_str().unwrap_or_default();
            let side = constraint["side"].as_str().unwrap_or_default();
            let ratio = result["edgeRatio"].as_f64().unwrap_or(0.0);
            let cluster = result["largestCluster"].as_u64().unwrap_or(0);
            evidence.push(json!({
                "category": 0, // Structural
                "type": "HardwareAbsenceViolated",
                "score": ratio,
                "threshold": 0.25,
                "severity": 2,
                "passed": false,
                "region": id,
                "message": format!("Unexpected hardware mechanism detected in protected hardware absence region '{id}' on the {side} side (unexpected edges={:.1} %, largest cluster={cluster}px, elongated=True). Bilateral asymmetry violated.", ratio * 100.0),
            }));
        }
    }
    Ok(evidence)
}

fn validate_prepared_native(
    original: &Path,
    candidate: &Path,
    contract: &Value,
) -> Result<Value, Box<dyn Error>> {
    let opencv = crate::opencv::OpenCv::load()?;
    let orig_mat_raw = opencv.imread(original, 1)?;
    let cand_mat_raw = opencv.imread(candidate, 1)?;
    if orig_mat_raw.is_empty() || cand_mat_raw.is_empty() {
        return Ok(json!({
            "status": "Rejected",
            "contract": contract,
            "sourceUsable": false,
            "report": {
                "passed": false,
                "notes": "Failed to load image files into OpenCV.",
                "failureReasons": ["One or both image files could not be decoded."]
            }
        }));
    }

    let orig_aspect = orig_mat_raw.width() as f64 / orig_mat_raw.height() as f64;
    let cand_aspect = cand_mat_raw.width() as f64 / cand_mat_raw.height() as f64;
    let aspect_diff = ((orig_aspect - cand_aspect) / orig_aspect).abs();

    let max_dim = 1024;
    let orig_max = orig_mat_raw.width().max(orig_mat_raw.height());
    let orig_mat = if orig_max > max_dim {
        let scale = max_dim as f64 / orig_max as f64;
        let nw = ((orig_mat_raw.width() as f64 * scale) as i32).max(1);
        let nh = ((orig_mat_raw.height() as f64 * scale) as i32).max(1);
        opencv.resize(&orig_mat_raw, nw, nh, crate::opencv::INTER_AREA)?
    } else {
        orig_mat_raw.sub_mat(0, 0, orig_mat_raw.width(), orig_mat_raw.height())?
    };

    let has_dim_change = orig_mat_raw.width() != cand_mat_raw.width() || orig_mat_raw.height() != cand_mat_raw.height();
    let cand_max = cand_mat_raw.width().max(cand_mat_raw.height());
    let rest_mat = if has_dim_change {
        if cand_max > max_dim {
            let scale = max_dim as f64 / cand_max as f64;
            let nw = ((cand_mat_raw.width() as f64 * scale) as i32).max(1);
            let nh = ((cand_mat_raw.height() as f64 * scale) as i32).max(1);
            opencv.resize(&cand_mat_raw, nw, nh, crate::opencv::INTER_AREA)?
        } else {
            cand_mat_raw.sub_mat(0, 0, cand_mat_raw.width(), cand_mat_raw.height())?
        }
    } else {
        opencv.resize(&cand_mat_raw, orig_mat.width(), orig_mat.height(), crate::opencv::INTER_AREA)?
    };

    let (orig_kpts, orig_desc) = opencv.detect_orb(&orig_mat, 2000)?;
    let (cand_kpts, cand_desc) = opencv.detect_orb(&rest_mat, 2000)?;
    let mut matches = orb_matching::cross_checked(&orig_desc, &cand_desc);
    matches.sort_by(|a, b| a.distance.cmp(&b.distance));
    matches.truncate(200);
    let mut orig_points = Vec::new();
    let mut cand_points = Vec::new();
    for m in &matches {
        if let (Some(kp_o), Some(kp_c)) = (orig_kpts.get(m.query_idx), cand_kpts.get(m.train_idx)) {
            orig_points.push([kp_o.pt.x, kp_o.pt.y]);
            cand_points.push([kp_c.pt.x, kp_c.pt.y]);
        }
    }

    let reg_est = if orig_points.len() >= 10 {
        crate::registration_estimation::estimate(crate::registration_estimation::Correspondences {
            original: orig_points,
            candidate: cand_points,
        })?
    } else {
        crate::registration_estimation::Estimate {
            model: 0,
            matrix: Vec::new(),
            confidence: 0.0,
            scale: 1.0,
            aspect_consistency: 1.0,
        }
    };

    let aligned_mat = if reg_est.model != 0 && !reg_est.matrix.is_empty() {
        let rest_bytes = rest_mat.to_bytes()?;
        let inverse;
        let coefficients = if reg_est.model == 4 {
            inverse = opencv.invert_homography(&reg_est.matrix)?;
            &inverse
        } else {
            &reg_est.matrix
        };
        let aligned_bytes = warp::linear_bgr(
            &rest_bytes,
            (rest_mat.width() as usize, rest_mat.height() as usize),
            (orig_mat.width() as usize, orig_mat.height() as usize),
            coefficients,
        )?;
        opencv.new_mat_from_bytes(orig_mat.height(), orig_mat.width(), crate::opencv::CV_8UC3, &aligned_bytes)?
    } else {
        opencv.resize(&rest_mat, orig_mat.width(), orig_mat.height(), crate::opencv::INTER_AREA)?
    };

    let orig_gray = opencv.cvt_color(&orig_mat, crate::opencv::COLOR_BGR2GRAY)?;
    let aligned_gray = opencv.cvt_color(&aligned_mat, crate::opencv::COLOR_BGR2GRAY)?;
    let rest_gray = opencv.cvt_color(&rest_mat, crate::opencv::COLOR_BGR2GRAY)?;
    let orig_gray_bytes = orig_gray.to_bytes()?;
    let aligned_gray_bytes = aligned_gray.to_bytes()?;
    let rest_gray_bytes = rest_gray.to_bytes()?;

    let mask_regions = extract_mask_regions(contract);
    let width = orig_mat.width() as usize;
    let height = orig_mat.height() as usize;
    let pixels = width * height;
    let [furniture_mask, scene_mask, removable_scene_mask, uncertain_mask, boundary_mask] =
        masks::build(width, height, &orig_gray_bytes, mask_regions);
    let furniture_mask_pixels = furniture_mask.iter().filter(|&&p| p != 0).count();
    let scene_mask_pixels = scene_mask.iter().filter(|&&p| p != 0).count();
    let boundary_mask_pixels = boundary_mask.iter().filter(|&&p| p != 0).count();
    let uncertain_mask_pixels = uncertain_mask.iter().filter(|&&p| p != 0).count();

    let max_side = (orig_mat.width().max(orig_mat.height())) as f64;
    let effective_tolerance = 1.0f64.max(3.0 * (max_side / 1024.0));
    let orig_coarse_blur = opencv.gaussian_blur(&orig_gray, 7, 7, 2.0, 2.0)?;
    let rest_coarse_blur = opencv.gaussian_blur(&aligned_gray, 7, 7, 2.0, 2.0)?;
    let orig_coarse_edges = opencv.canny(&orig_coarse_blur, 70.0, 160.0, 3)?;
    let rest_coarse_edges = opencv.canny(&rest_coarse_blur, 70.0, 160.0, 3)?;

    let orig_med_blur = opencv.gaussian_blur(&orig_gray, 3, 3, 1.0, 1.0)?;
    let rest_med_blur = opencv.gaussian_blur(&aligned_gray, 3, 3, 1.0, 1.0)?;
    let orig_med_edges = opencv.canny(&orig_med_blur, 40.0, 120.0, 3)?;
    let rest_med_edges = opencv.canny(&rest_med_blur, 40.0, 120.0, 3)?;

    let orig_coarse_edges_bytes = orig_coarse_edges.to_bytes()?;
    let rest_coarse_edges_bytes = rest_coarse_edges.to_bytes()?;
    let orig_med_edges_bytes = orig_med_edges.to_bytes()?;
    let rest_med_edges_bytes = rest_med_edges.to_bytes()?;

    let orig_lab = opencv.cvt_color(&orig_mat, crate::opencv::COLOR_BGR2LAB)?;
    let aligned_lab = opencv.cvt_color(&aligned_mat, crate::opencv::COLOR_BGR2LAB)?;
    let rest_lab = opencv.cvt_color(&rest_mat, crate::opencv::COLOR_BGR2LAB)?;
    let orig_lab_bytes = orig_lab.to_bytes()?;
    let aligned_lab_bytes = aligned_lab.to_bytes()?;
    let rest_lab_bytes = rest_lab.to_bytes()?;

    let (orig_lab_l, orig_lab_a, orig_lab_b) = split_lab_channels(&orig_lab_bytes);
    let (aligned_lab_l, aligned_lab_a, aligned_lab_b) = split_lab_channels(&aligned_lab_bytes);
    let (rest_lab_l, rest_lab_a, rest_lab_b) = split_lab_channels(&rest_lab_bytes);

    let edge_radius = 2.max(effective_tolerance.round() as usize);
    let mut change_planes = Vec::with_capacity(pixels * 8);
    change_planes.extend_from_slice(&orig_mat.to_bytes()?);
    change_planes.extend_from_slice(&aligned_mat.to_bytes()?);
    change_planes.extend_from_slice(&orig_coarse_edges_bytes);
    change_planes.extend_from_slice(&orig_med_edges_bytes);

    let [diff_binary, edge_aligned_changes, interior_changes, not_edge_dilated] =
        masks::build_changes(width, height, &change_planes, edge_radius);

    let mut scene_changes = vec![0u8; pixels];
    let mut furniture_changes = vec![0u8; pixels];
    let mut boundary_changes = vec![0u8; pixels];
    for i in 0..pixels {
        scene_changes[i] = diff_binary[i] & scene_mask[i];
        furniture_changes[i] = diff_binary[i] & furniture_mask[i];
        boundary_changes[i] = diff_binary[i] & boundary_mask[i];
    }

    let orig_bgr = orig_mat.to_bytes()?;
    let rest_bgr = rest_mat.to_bytes()?;
    let orig_dark: Vec<u8> = orig_bgr.chunks_exact(3).map(|c| c[0].min(c[1]).min(c[2])).collect();
    let rest_dark: Vec<u8> = rest_bgr.chunks_exact(3).map(|c| c[0].min(c[1]).min(c[2])).collect();

    let mut v3_stream = Vec::with_capacity(56 + 19 * pixels + 5 * (rest_mat.width() as usize * rest_mat.height() as usize));
    v3_stream.extend_from_slice(b"OIMGMSK3");
    v3_stream.extend_from_slice(&(width as u32).to_le_bytes());
    v3_stream.extend_from_slice(&(height as u32).to_le_bytes());
    v3_stream.extend_from_slice(&(furniture_mask_pixels as u32).to_le_bytes());
    v3_stream.extend_from_slice(&(scene_mask_pixels as u32).to_le_bytes());
    v3_stream.extend_from_slice(&(boundary_mask_pixels as u32).to_le_bytes());
    let removable_scene_pixels = removable_scene_mask.iter().filter(|&&p| p != 0).count();
    v3_stream.extend_from_slice(&(removable_scene_pixels as u32).to_le_bytes());
    v3_stream.extend_from_slice(&effective_tolerance.to_le_bytes());
    const MINIMUM_UNEXPECTED_EDGE_CLUSTER_PIXELS: u32 = 20;
    v3_stream.extend_from_slice(&MINIMUM_UNEXPECTED_EDGE_CLUSTER_PIXELS.to_le_bytes());
    v3_stream.extend_from_slice(&(24u32).to_le_bytes()); // plane_count
    v3_stream.extend_from_slice(&(rest_mat.width() as u32).to_le_bytes());
    v3_stream.extend_from_slice(&(rest_mat.height() as u32).to_le_bytes());

    v3_stream.extend_from_slice(&diff_binary);
    v3_stream.extend_from_slice(&furniture_changes);
    v3_stream.extend_from_slice(&scene_changes);
    v3_stream.extend_from_slice(&boundary_changes);
    v3_stream.extend_from_slice(&orig_gray_bytes);
    v3_stream.extend_from_slice(&aligned_gray_bytes);
    v3_stream.extend_from_slice(&furniture_mask);
    v3_stream.extend_from_slice(&orig_coarse_edges_bytes);
    v3_stream.extend_from_slice(&rest_coarse_edges_bytes);
    v3_stream.extend_from_slice(&orig_med_edges_bytes);
    v3_stream.extend_from_slice(&rest_med_edges_bytes);
    v3_stream.extend_from_slice(&removable_scene_mask);
    v3_stream.extend_from_slice(&orig_lab_l);
    v3_stream.extend_from_slice(&orig_lab_a);
    v3_stream.extend_from_slice(&orig_lab_b);
    v3_stream.extend_from_slice(&aligned_lab_l);
    v3_stream.extend_from_slice(&aligned_lab_a);
    v3_stream.extend_from_slice(&aligned_lab_b);

    v3_stream.extend_from_slice(&rest_gray_bytes);
    v3_stream.extend_from_slice(&rest_lab_l);
    v3_stream.extend_from_slice(&rest_lab_a);
    v3_stream.extend_from_slice(&rest_lab_b);
    v3_stream.extend_from_slice(&orig_dark);
    v3_stream.extend_from_slice(&rest_dark);

    let measured = crate::metrics::measure_with_native(&v3_stream, None)?;

    let mut reg_color_planes = Vec::with_capacity(pixels * 7);
    reg_color_planes.extend_from_slice(&orig_lab_l);
    reg_color_planes.extend_from_slice(&orig_lab_a);
    reg_color_planes.extend_from_slice(&orig_lab_b);
    reg_color_planes.extend_from_slice(&aligned_lab_l);
    reg_color_planes.extend_from_slice(&aligned_lab_a);
    reg_color_planes.extend_from_slice(&aligned_lab_b);
    reg_color_planes.extend_from_slice(&furniture_mask);

    let reg_color_req = serde_json::from_value(json!({
        "components": contract["components"].as_array().cloned().unwrap_or_default(),
        "hasAccents": contract["accentColors"].as_array().is_some_and(|a| !a.is_empty()),
    }))?;
    let reg_color = crate::metrics::regional_color::measure(width, height, &reg_color_planes, reg_color_req);

    let hardware_absence_evidence =
        assess_hardware_absence(&opencv, &orig_gray, &aligned_gray, contract)?;

    let scene_color = crate::scene_color_validation::assess(&opencv, &orig_mat, &rest_mat, contract)?;

    let perspective_detected = reg_est.model == 3 || reg_est.model == 4;
    let rotation_deg = if perspective_detected {
        ((1.0 - reg_est.aspect_consistency).abs() * 10.0 * 100.0).round() / 100.0
    } else {
        0.0
    };
    let perspective_mag = if perspective_detected {
        ((1.0 - reg_est.scale).abs() * 10000.0).round() / 10000.0
    } else {
        0.0
    };

    let mut report_obj = serde_json::Map::new();
    report_obj.insert("passed".to_string(), json!(true));
    report_obj.insert("decision".to_owned(), json!(2)); // Raw report before Barrier 3
    report_obj.insert("notes".to_owned(), Value::Null);
    report_obj.insert("diagnosticImagePaths".to_owned(), json!({}));
    report_obj.insert("primaryDecisionReasons".to_owned(), json!([]));
    report_obj.insert("supportingWarnings".to_owned(), json!([]));
    report_obj.insert("nonBlockingPhotographicDifferences".to_owned(), json!([]));
    report_obj.insert("registrationModel".to_string(), json!(reg_est.model));
    report_obj.insert("registrationConfidence".to_string(), json!(reg_est.confidence));
    // The reference exposes raw aspect changes through BoundaryExpansionOccurred.
    report_obj.insert("aspectRatioDifference".to_owned(), json!(0.0));
    report_obj.insert("perspectiveCorrectionDetected".to_string(), json!(perspective_detected));
    report_obj.insert("rotationCorrectionDegrees".to_string(), json!(rotation_deg));
    report_obj.insert("perspectiveTransformMagnitude".to_string(), json!(perspective_mag));

    report_obj.insert("furnitureScaleWithinOverlap".to_string(), json!(reg_est.scale));
    report_obj.insert("furnitureAspectConsistency".to_string(), json!(reg_est.aspect_consistency));
    report_obj.insert("furnitureRelativeDimensionConsistency".to_string(), json!(reg_est.scale.clamp(0.0, 1.0)));
    report_obj.insert("furniturePerspectiveConsistency".to_string(), json!(if reg_est.confidence > 0.0 { reg_est.confidence } else { 1.0 }));
    let dimensions = |image: &crate::opencv::Mat| (f64::from(image.width()), f64::from(image.height()));
    let (original_width, original_height) = dimensions(&orig_mat_raw);
    let (candidate_width, candidate_height) = dimensions(&cand_mat_raw);
    let coverage = (original_width * original_height / (candidate_width * candidate_height)).clamp(0.1, 1.0);
    let expansion = candidate_width > original_width * 1.01 || candidate_height > original_height * 1.01 || aspect_diff > 0.01;
    let framing = &contract["framing"];
    let severity = match framing["cropSeverity"].as_u64() {
        Some(1) => "Minor", Some(2) => "Moderate", Some(3) => "Severe", Some(4) => "Uncertain", _ => "None",
    };
    let allowed = !expansion || (framing["safeZoomOutRecommended"] == true
        && framing["isFurnitureCropped"] == true
        && framing["missingContextType"] != 2
        && !matches!(severity, "Severe" | "Uncertain"));
    report_obj.insert("originalFrameCoverage".to_string(), json!(coverage));
    report_obj.insert("expandedCanvasPercentage".to_string(), json!(1.0 - coverage));
    report_obj.insert("outpaintAreaPercentage".to_string(), json!(if expansion { 1.0 - coverage } else { 0.0 }));
    report_obj.insert("boundaryExpansionOccurred".to_string(), json!(expansion));
    report_obj.insert("reframingSeverity".to_string(), json!(severity));
    report_obj.insert("isZoomOutAccepted".to_string(), json!(allowed));
    report_obj.insert("cropPercentageAfterCorrection".to_string(), json!(crate::metrics::quality::round_to_even((1.0 - coverage) * 100.0, 2)));

    // Regional color
    let furn_color = reg_color.get("furniture").and_then(|v| v.as_f64()).unwrap_or(0.0);
    let mat_color = reg_color.get("material").and_then(|v| v.as_f64()).unwrap_or(0.0);
    let acc_pres = reg_color.get("accent").and_then(|v| v.as_f64()).unwrap_or(1.0);
    let mat_viol = reg_color.get("hasMaterialViolation").and_then(|v| v.as_bool()).unwrap_or(false);

    report_obj.insert("furnitureStructuralRegionColorDifference".to_string(), json!(furn_color));
    report_obj.insert("furnitureColorDifference".to_owned(), json!(furn_color));
    report_obj.insert("materialSensitiveColorDifference".to_string(), json!(mat_color));
    report_obj.insert("accentColorRegionPreservation".to_string(), json!(acc_pres));
    report_obj.insert("hasMaterialColorIdentityViolation".to_string(), json!(mat_viol));
    // Hardware absence
    report_obj.insert("hardwarePreserved".to_string(), json!(true));
    report_obj.insert("glassBoundariesPreserved".to_owned(), json!(true));
    report_obj.insert("hardwareAbsencePreserved".to_string(), json!(hardware_absence_evidence.is_empty()));

    let rounded = |value: f64, scale: f64| (value * scale).round_ties_even() / scale;
    report_obj.insert("permanentSceneColorDeltaE".to_owned(), json!(rounded(scene_color.delta_e, 100.0)));
    report_obj.insert("permanentSceneHueShift".to_owned(), json!(rounded(scene_color.hue_shift, 100.0)));
    report_obj.insert("permanentSceneChromaRatio".to_owned(), json!(rounded(scene_color.chroma_ratio, 1000.0)));
    report_obj.insert("permanentSceneWarmCoolBiasDelta".to_owned(), json!(rounded(scene_color.bias_delta, 100.0)));
    report_obj.insert("permanentSceneLightnessChange".to_owned(), json!(rounded(scene_color.lightness_change, 100.0)));
    report_obj.insert("permanentSceneColorIdentityPreserved".to_owned(), json!(scene_color.evidence.is_empty()));

    let mut evidences = Vec::new();
    let mut max_interior_change = 0.0f64;
    let mut max_edge_aligned_change = 0.0f64;

    let sharpness_gain = measured.floats.iter().find(|(k, _)| *k == "sharpnessGain").map(|(_, v)| *v).unwrap_or(0.0);
    let haze_reduction = measured.floats.iter().find(|(k, _)| *k == "hazeReduction").map(|(_, v)| *v).unwrap_or(0.0);
    let photo_edge = sharpness_gain >= 1.5 || haze_reduction >= 10.0;

    if let Some(protected_regs) = contract.get("protectedRegions").and_then(|v| v.as_array()) {
        for reg in protected_regs {
            let rx = reg.get("x").and_then(|v| v.as_f64()).unwrap_or(-1.0);
            let ry = reg.get("y").and_then(|v| v.as_f64()).unwrap_or(-1.0);
            let rw = reg.get("width").and_then(|v| v.as_f64()).unwrap_or(-1.0);
            let rh = reg.get("height").and_then(|v| v.as_f64()).unwrap_or(-1.0);
            if rw <= 0.0 || rh <= 0.0 || rx < 0.0 || ry < 0.0 || rx >= 1.0 || ry >= 1.0 {
                continue;
            }
            let x = ((rx * width as f64) as usize).min(width - 1);
            let y = ((ry * height as f64) as usize).min(height - 1);
            let w = (((rw * width as f64) as usize).max(1)).min(width - x);
            let h = (((rh * height as f64) as usize).max(1)).min(height - y);
            let sub_diff = crop_plane(&diff_binary, width, x, y, w, h);
            let sub_edge_aligned = crop_plane(&edge_aligned_changes, width, x, y, w, h);
            let sub_interior = crop_plane(&interior_changes, width, x, y, w, h);
            let sub_orig_lab_a = crop_plane(&orig_lab_a, width, x, y, w, h);
            let sub_orig_lab_b = crop_plane(&orig_lab_b, width, x, y, w, h);
            let sub_aligned_lab_a = crop_plane(&aligned_lab_a, width, x, y, w, h);
            let sub_aligned_lab_b = crop_plane(&aligned_lab_b, width, x, y, w, h);

            let sub_pixels = w * h;
            let sub_total_changed = sub_diff.iter().filter(|&&p| p != 0).count();
            let sub_edge_changed = sub_edge_aligned.iter().filter(|&&p| p != 0).count();
            let sub_interior_changed = sub_interior.iter().filter(|&&p| p != 0).count();
            let total_ratio = sub_total_changed as f64 / sub_pixels as f64;
            let edge_ratio = sub_edge_changed as f64 / sub_pixels as f64;
            let interior_ratio = sub_interior_changed as f64 / sub_pixels as f64;

            let scale = 1.0 / sub_pixels as f64;
            let mean_orig_a: f64 = sub_orig_lab_a.iter().map(|&p| p as f64).sum::<f64>() * scale;
            let mean_orig_b: f64 = sub_orig_lab_b.iter().map(|&p| p as f64).sum::<f64>() * scale;
            let mean_aligned_a: f64 = sub_aligned_lab_a.iter().map(|&p| p as f64).sum::<f64>() * scale;
            let mean_aligned_b: f64 = sub_aligned_lab_b.iter().map(|&p| p as f64).sum::<f64>() * scale;
            let da = mean_aligned_a - mean_orig_a;
            let db = mean_aligned_b - mean_orig_b;
            let chromatic_dist = (da * da + db * db).sqrt();

            let threshold = 0.05;
            let min_interior_pixels = 20.min(5.max((sub_pixels as f64 * 0.15) as usize));
            let is_significant_interior = interior_ratio > threshold && sub_interior_changed >= min_interior_pixels;

            if edge_ratio > max_edge_aligned_change {
                max_edge_aligned_change = edge_ratio;
            }

            let reg_type = reg.get("regionType").and_then(|v| v.as_str()).unwrap_or("ProtectedRegion");
            if is_significant_interior {
                if chromatic_dist > 8.0 {
                    if interior_ratio > max_interior_change {
                        max_interior_change = interior_ratio;
                    }
                    evidences.push(json!({
                        "category": 5u8, // ProtectedRegion
                        "type": "ComponentColorIdentityChanged",
                        "score": chromatic_dist,
                        "threshold": 8.0,
                        "severity": 2u8, // CRITICAL
                        "passed": false,
                        "region": reg_type,
                        "message": format!("Protected region '{}' exhibited chromatic recoloring ({:.1} % > {:.1} %, chromatic Delta C = {:.1} > 8.0).", reg_type, interior_ratio * 100.0, threshold * 100.0, chromatic_dist)
                    }));
                } else {
                    evidences.push(json!({
                        "category": 5u8, // ProtectedRegion
                        "type": "PhotometricLuminanceChange",
                        "score": interior_ratio,
                        "threshold": threshold,
                        "severity": 1u8, // WARNING
                        "passed": false,
                        "region": reg_type,
                        "message": format!("Protected region '{}' exhibited interior luminance shift ({:.1} % > {:.1} %, {} interior px, chromatic Delta C = {:.1} <= 8.0).", reg_type, interior_ratio * 100.0, threshold * 100.0, sub_interior_changed, chromatic_dist)
                    }));
                }
            } else if total_ratio > threshold {
                evidences.push(json!({
                        "category": 5u8, // ProtectedRegion
                        "type": "EdgeAlignedPhotometricChange",
                        "score": edge_ratio,
                        "threshold": threshold,
                        "severity": 0u8, // INFO
                        "passed": true,
                        "region": reg_type,
                        "message": format!("Protected region '{}' exhibited edge-aligned photographic enhancement ({:.1} % edge-aligned, {:.1} % interior). Physical geometry preserved.", reg_type, edge_ratio * 100.0, interior_ratio * 100.0)
                }));
            }
        }
    }

    if uncertain_mask_pixels > 0 {
        let changed = uncertain_mask.iter().zip(&diff_binary)
            .filter(|(mask, change)| **mask & **change != 0).count();
        let ratio = changed as f64 / uncertain_mask_pixels as f64;
        if ratio > 0.05 {
            evidences.push(json!({
                "category": 5, "type": "UncertainRegionIntrusion", "score": ratio,
                "threshold": 0.05, "severity": 1, "passed": false, "region": null,
                "message": format!("Modifications detected inside uncertain or overlapping region ({:.1} %). Requires human review.", ratio * 100.0),
            }));
        }
    }
    let component_results = evaluate_component_level(
        width,
        height,
        &orig_gray_bytes,
        &aligned_gray_bytes,
        &orig_coarse_edges_bytes,
        &rest_coarse_edges_bytes,
        &not_edge_dilated,
        &orig_lab_l,
        &orig_lab_a,
        &orig_lab_b,
        &aligned_lab_l,
        &aligned_lab_a,
        &aligned_lab_b,
        &diff_binary,
        &edge_aligned_changes,
        &interior_changes,
        contract,
        effective_tolerance,
        MINIMUM_UNEXPECTED_EDGE_CLUSTER_PIXELS as usize,
        photo_edge,
        &mut evidences,
        &mut max_interior_change,
    )?;

    if mat_viol {
        evidences.push(json!({
            "category": 6, "type": "MaterialColorIdentityViolation",
            "score": mat_color, "threshold": 0.20, "severity": 2, "passed": false, "region": null,
            "message": reg_color["materialViolationReason"],
        }));
    }
    evidences.extend(crate::visual_artifacts::detect(&opencv, &orig_gray, &aligned_gray)?);
    let negative_space = crate::negative_space::evaluate(
        &opencv,
        &orig_gray,
        contract,
        (&orig_coarse_edges_bytes, &rest_coarse_edges_bytes),
        &orig_med_edges_bytes,
        effective_tolerance,
        (reg_est.model != 0).then_some(reg_est.confidence),
        photo_edge,
    )?;
    report_obj.insert("negativeSpaceRegions".to_owned(), json!(negative_space.regions));
    report_obj.insert("negativeSpaceViolations".to_owned(), json!(negative_space.violations));
    report_obj.insert("unsupportedAdditions".to_owned(), json!(negative_space.additions));
    report_obj.insert("cleanupTargets".to_owned(), json!(negative_space.cleanup_targets));
    report_obj.insert("cleanupCompletionStatus".to_owned(), json!(negative_space.cleanup_status));
    let critical_additions = negative_space.additions.iter()
        .filter(|entry| entry["severity"] == 2 && entry["isViolation"] == true).count();
    let permanent_additions = negative_space.additions.iter()
        .filter(|entry| entry["category"] == 1 && entry["isViolation"] == true).count();
    let minor_additions = negative_space.additions.iter().filter(|entry| entry["category"] == 2).count();
    report_obj.insert("criticalUnsupportedPhysicalAdditionCount".to_owned(), json!(critical_additions));
    report_obj.insert("permanentSceneAdditionCount".to_owned(), json!(permanent_additions));
    report_obj.insert("minorSceneDetailCount".to_owned(), json!(minor_additions));
    report_obj.insert("hasUnsupportedPhysicalAddition".to_owned(), json!(critical_additions > 0));
    report_obj.insert("hasUnsupportedPhysicalAdditions".to_owned(), json!(critical_additions > 0));
    report_obj.insert("hasProtectedNegativeSpaceViolation".to_owned(), json!(!negative_space.violations.is_empty()));
    report_obj.insert("hasProtectedNegativeSpaceViolations".to_owned(), json!(!negative_space.violations.is_empty()));
    report_obj.insert("hasCleanupIncomplete".to_owned(), json!(negative_space.cleanup_status == 2));
    report_obj.insert("isCleanupIncomplete".to_owned(), json!(negative_space.cleanup_status == 2));
    evidences.extend(negative_space.evidence);
    evidences.extend(crate::negative_space::structural_safety(&opencv, &orig_gray, &aligned_gray, contract)?);
    evidences.extend(hardware_absence_evidence);
    evidences.extend(crate::cardinality::evaluate(&opencv, original, candidate, contract)?);

    evidences.extend(scene_color.evidence);

    report_obj.insert("protectedAreaChangedPercentage".to_string(), json!(max_interior_change));
    report_obj.insert("protectedEdgeAlignedAreaChangedPercentage".to_string(), json!(max_edge_aligned_change));
    report_obj.insert("protectedInteriorAreaChangedPercentage".to_string(), json!(max_interior_change));

    report_obj.insert("componentResults".to_string(), json!(component_results));
    report_obj.insert("evidences".to_string(), json!(evidences));
    report_obj.insert("failureReasons".to_string(), json!([]));

    for (k, v) in measured.floats {
        if matches!(k, "unexpectedEdgePixelCount" | "missingEdgePixelCount" | "unexpectedEdgeClusterCount" | "largestUnexpectedEdgeClusterPixels") {
            report_obj.insert(k.to_string(), json!(v.round() as u64));
        } else {
            report_obj.insert(k.to_string(), json!(v));
        }
    }
    for (k, v) in measured.bools {
        report_obj.insert(k.to_string(), json!(v));
    }
    report_obj.insert("furnitureMaskSsim".to_owned(), report_obj["furnitureSsim"].clone());
    if photo_edge && boundary_mask_pixels > 0 {
        let changed = boundary_mask.iter().zip(&interior_changes)
            .filter(|(mask, interior)| **mask & **interior != 0).count();
        let intrusion = changed as f64 / boundary_mask_pixels as f64;
        report_obj.insert("sceneCleanupIntrusionPercentage".to_owned(), json!(intrusion));
        report_obj.insert("boundaryContinuityScore".to_owned(), json!(1.0 - (intrusion * 2.5).clamp(0.0, 1.0)));
    }

    let mut report_val = Value::Object(report_obj);

    let ssim = report_val["structuralSimilarity"].as_f64().unwrap_or(0.0);
    let furn_ssim = report_val["furnitureSsim"].as_f64().unwrap_or(0.0);
    let aspect = report_val["furnitureAspectConsistency"].as_f64().unwrap_or(1.0);
    let geometry_preserved = aspect > 0.85 && furn_ssim > 0.40;
    report_val["furnitureGeometryPreservedAfterRectification"] = json!(geometry_preserved);

    let sharpness_gain = report_val["sharpnessGain"].as_f64().unwrap_or(0.0);
    let haze_reduction = report_val["hazeReduction"].as_f64().unwrap_or(0.0);
    let photo_edge = sharpness_gain >= 1.5 || haze_reduction >= 10.0;
    report_val["photographicEdgeEnhancementDetected"] = json!(photo_edge);

    let contrast_gain = report_val["contrastGain"].as_f64().unwrap_or(0.0);
    let dynamic_range_gain = report_val["dynamicRangeGain"].as_f64().unwrap_or(0.0);
    let color_cast_reduction = report_val["colorCastReduction"].as_f64().unwrap_or(0.0);
    let noise_before = report_val["noiseEstimateBefore"].as_f64().unwrap_or(0.0);
    let noise_after = report_val["noiseEstimateAfter"].as_f64().unwrap_or(0.0);
    let source_has_defects = report_val["sourceHasMeasurableDefects"].as_bool().unwrap_or(false);
    let color_cast_detected = report_val["sourceColorCastDetected"].as_bool().unwrap_or(false);
    let haze_severe = report_val["sourceHazeRegressedPossible"].as_bool().unwrap_or(false);

    let improvement = crate::metrics::assess_photographic_improvement(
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
    let profile = std::env::var("OPENIMG_RESTORATION_PROFILE").unwrap_or_default();
    let enable_quality_gain = !profile.is_empty()
        && !profile.eq_ignore_ascii_case("Conservative")
        && !profile.eq_ignore_ascii_case("Permissive");
    if let Some(report) = report_val.as_object_mut() {
        report.insert("enableQualityGainEvaluation".to_owned(), json!(enable_quality_gain));
        crate::metrics::apply_photographic_assessment(report, improvement, ssim, enable_quality_gain);
    }

    let mut result = json!({
        "status": "Measured",
        "contract": contract,
        "sourceUsable": true,
        "report": report_val,
    });

    crate::barrier::apply(&mut result)?;
    Ok(result)
}

fn extract_mask_regions(contract: &Value) -> masks::MaskRegions {
    let mut furniture: Vec<Value> = Vec::new();
    if let Some(components) = contract["components"].as_array() {
        for c in components {
            if !c["region"].is_null() {
                furniture.push(c["region"].clone());
            }
        }
    }
    if let Some(protected_regions) = contract["protectedRegions"].as_array() {
        furniture.extend(protected_regions.iter().filter(|region| region.is_object()).cloned());
    }
    if furniture.is_empty() {
        if let Some(struct_regs) = contract["structuralRegions"].as_array() {
            for s in struct_regs {
                if !s["region"].is_null() {
                    furniture.push(s["region"].clone());
                }
            }
        }
    }
    if furniture.is_empty() {
        if let Some(b) = contract["furnitureBounds"].as_object() {
            furniture.push(Value::Object(b.clone()));
        }
    }

    let mut scene: Vec<Value> = Vec::new();
    if let Some(scene_objs) = contract["sceneObjects"].as_array() {
        for s in scene_objs {
            if !s["region"].is_null() {
                let id = s["id"].as_str().map(|s| s.to_string());
                let description = s["description"].as_str().or_else(|| s["className"].as_str()).map(|s| s.to_string());
                let confidence = s["confidence"].as_f64().unwrap_or_default();
                let classification = s["classification"].as_u64();
                let precedence = s["precedence"].as_u64();
                let occlusion = s["occlusion"].as_u64();
                scene.push(json!({
                    "region": s["region"].clone(),
                    "id": id,
                    "description": description,
                    "confidence": confidence,
                    "overlapsFurniture": s["overlapsFurniture"] == true,
                    "reflectionOnGlass": classification == Some(3) && occlusion == Some(0),
                    "occludesFurniture": matches!(occlusion, Some(1..=3)),
                    "unclearOwnership": classification.is_none() || classification == Some(0) || precedence == Some(7),
                    "removable": precedence == Some(9) && (s["isRemovable"] == true || matches!(classification, Some(1..=3))),
                    "permanent": classification == Some(4) || precedence == Some(8),
                }));
            }
        }
    }

    serde_json::from_value(json!({
        "furniture": furniture,
        "scene": scene,
    })).unwrap_or_else(|_| serde_json::from_value(json!({"furniture": [], "scene": []})).unwrap())
}

fn split_lab_channels(bytes: &[u8]) -> (Vec<u8>, Vec<u8>, Vec<u8>) {
    let pixels = bytes.len() / 3;
    let mut l = Vec::with_capacity(pixels);
    let mut a = Vec::with_capacity(pixels);
    let mut b = Vec::with_capacity(pixels);
    for chunk in bytes.chunks_exact(3) {
        l.push(chunk[0]);
        a.push(chunk[1]);
        b.push(chunk[2]);
    }
    (l, a, b)
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct SourceEligibility {
    status: u8,
    furniture_bounds: Value,
    structural_regions: Vec<serde::de::IgnoredAny>,
    furniture_envelope_authority: u8,
    local_confidence: f64,
}

fn prepare_source(response: Value, render_prompt: bool) -> Result<Value, Box<dyn Error>> {
    if response["status"] != "Analyzed" {
        return Err("Unexpected source analysis result".into());
    }
    let source = SourceEligibility::deserialize(&response["local"])?;
    let threshold = response["localAnalysisConfidenceThreshold"]
        .as_f64()
        .ok_or("Missing source confidence threshold")?;
    let usable = matches!(source.status, 0 | 1)
        && source.furniture_bounds.is_object()
        && !source.structural_regions.is_empty()
        && source.furniture_envelope_authority != 2
        && source.local_confidence >= threshold;
    if !usable {
        return Ok(serde_json::json!({"status": "NeedsReview", "local": response["local"]}));
    }
    if !render_prompt {
        return Ok(serde_json::json!({"status": "Prepared", "contract": response["contract"]}));
    }
    if response["promptVersion"] != "restoration-v4" {
        return Err("Unsupported prompt version for Rust restoration".into());
    }
    let prompt = crate::prompt::render(&response["promptInput"])?;
    Ok(
        serde_json::json!({"status": "Prepared", "prompt": prompt, "promptVersion": response["promptVersion"], "contract": response["contract"]}),
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn test_evaluate_component_level_populates_results_and_detects_additions() {
        let width = 100;
        let height = 100;
        let pixels = width * height;

        let orig_gray = vec![128u8; pixels];
        let aligned_gray = vec![128u8; pixels];
        let orig_coarse = vec![0u8; pixels];
        let mut rest_coarse = vec![0u8; pixels];
        let not_edge_dilated = vec![255u8; pixels];
        let orig_lab_l = vec![128u8; pixels];
        let orig_lab_a = vec![128u8; pixels];
        let orig_lab_b = vec![128u8; pixels];
        let aligned_lab_l = vec![128u8; pixels];
        let aligned_lab_a = vec![128u8; pixels];
        let aligned_lab_b = vec![128u8; pixels];
        let mut diff_binary = vec![0u8; pixels];
        let edge_aligned = vec![0u8; pixels];
        let mut interior_changes = vec![0u8; pixels];

        // Draw structural addition inside [10..50, 10..50]
        for y in 20..40 {
            for x in 20..40 {
                let idx = y * width + x;
                rest_coarse[idx] = 255;
                diff_binary[idx] = 255;
                interior_changes[idx] = 255;
            }
        }

        let contract = json!({
            "components": [
                {
                    "id": "door_left",
                    "type": "door",
                    "importance": "high",
                    "isStructural": true,
                    "region": {
                        "x": 0.1,
                        "y": 0.1,
                        "width": 0.4,
                        "height": 0.4
                    }
                }
            ]
        });

        let mut evidences = Vec::new();
        let mut max_interior = 0.0f64;

        let results = evaluate_component_level(
            width,
            height,
            &orig_gray,
            &aligned_gray,
            &orig_coarse,
            &rest_coarse,
            &not_edge_dilated,
            &orig_lab_l,
            &orig_lab_a,
            &orig_lab_b,
            &aligned_lab_l,
            &aligned_lab_a,
            &aligned_lab_b,
            &diff_binary,
            &edge_aligned,
            &interior_changes,
            &contract,
            1.0,
            10,
            false,
            &mut evidences,
            &mut max_interior,
        )
        .unwrap();

        assert!(!results.is_empty(), "Component results must not be empty when contract has components");
        assert_eq!(results[0]["componentId"], "door_left");
        assert!(evidences.iter().any(|e| e["type"] == "ComponentStructureAdded"), "Should detect ComponentStructureAdded");

        // Verify it affects Barrier 3
        let report = json!({
            "passed": true,
            "registrationModel": 2,
            "registrationConfidence": 0.95,
            "structuralSimilarity": 0.90,
            "furnitureSsim": 0.90,
            "aspectRatioDifference": 0.0,
            "furnitureAspectConsistency": 1.0,
            "furniturePerspectiveConsistency": 1.0,
            "furnitureScaleWithinOverlap": 1.0,
            "edgeSimilarity": 0.90,
            "edgePrecision": 0.90,
            "edgeRecall": 0.95,
            "edgeF1": 0.92,
            "coarseEdgeF1": 0.92,
            "mediumEdgeF1": 0.92,
            "meanEdgeDistance": 0.5,
            "silhouetteSimilarity": 0.95,
            "rawColorDifference": 0.0,
            "normalizedColorDistributionDifference": 0.0,
            "changedAreaPercentage": 0.04,
            "largestChangedRegionPercentage": 0.04,
            "protectedAreaChangedPercentage": max_interior,
            "protectedEdgeAlignedAreaChangedPercentage": 0.0,
            "protectedInteriorAreaChangedPercentage": max_interior,
            "hardwarePreserved": true,
            "furnitureStructuralRegionColorDifference": 0.0,
            "materialSensitiveColorDifference": 0.0,
            "accentColorRegionPreservation": 1.0,
            "hasMaterialColorIdentityViolation": false,
            "componentResults": results,
            "evidences": evidences,
            "photographicImprovement": 1,
            "permanentSceneColorIdentityPreserved": true,
            "photographicEdgeEnhancementDetected": false,
            "cleanupCompletionStatus": 0,
        });
        let mut payload = json!({
            "status": "Measured",
            "contract": contract,
            "sourceUsable": true,
            "report": report
        });
        crate::barrier::apply(&mut payload).unwrap();
        assert_eq!(payload["status"], "Rejected", "Corroborated component addition to protected structure must reject candidate");
    }

    #[test]
    fn test_component_structural_removal_emits_evidence() {
        let width = 100;
        let height = 100;
        let pixels = width * height;

        let orig_gray = vec![128u8; pixels];
        let aligned_gray = vec![128u8; pixels];
        let mut orig_coarse = vec![0u8; pixels];
        let rest_coarse = vec![0u8; pixels];
        let not_edge_dilated = vec![255u8; pixels];
        let orig_lab_l = vec![128u8; pixels];
        let orig_lab_a = vec![128u8; pixels];
        let orig_lab_b = vec![128u8; pixels];
        let aligned_lab_l = vec![128u8; pixels];
        let aligned_lab_a = vec![128u8; pixels];
        let aligned_lab_b = vec![128u8; pixels];
        let mut diff_binary = vec![0u8; pixels];
        let edge_aligned = vec![0u8; pixels];
        let mut interior_changes = vec![0u8; pixels];

        // Draw original edges inside component [10..50, 10..50] that disappear in restored image
        for y in 20..40 {
            for x in 20..40 {
                let idx = y * width + x;
                orig_coarse[idx] = 255;
                diff_binary[idx] = 255;
                interior_changes[idx] = 255;
            }
        }

        let contract = json!({
            "components": [
                {
                    "id": "hinge_top",
                    "type": "hinge",
                    "importance": "high",
                    "isStructural": true,
                    "region": {
                        "x": 0.1,
                        "y": 0.1,
                        "width": 0.4,
                        "height": 0.4
                    }
                }
            ]
        });

        let mut evidences = Vec::new();
        let mut max_interior = 0.0f64;

        let results = evaluate_component_level(
            width,
            height,
            &orig_gray,
            &aligned_gray,
            &orig_coarse,
            &rest_coarse,
            &not_edge_dilated,
            &orig_lab_l,
            &orig_lab_a,
            &orig_lab_b,
            &aligned_lab_l,
            &aligned_lab_a,
            &aligned_lab_b,
            &diff_binary,
            &edge_aligned,
            &interior_changes,
            &contract,
            1.0,
            10,
            false,
            &mut evidences,
            &mut max_interior,
        )
        .unwrap();

        assert!(!results.is_empty(), "Component results must not be empty");
        assert!(evidences.iter().any(|e| e["type"] == "ComponentStructureRemoved"), "Should detect ComponentStructureRemoved");
    }
}
