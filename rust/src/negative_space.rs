use std::error::Error;

use serde_json::{Value, json};

use crate::{
    metrics::{clusters::connected_bounds, edges::calculate_tolerant_edge_agreement},
    opencv::{Mat, OpenCv},
    source_preparation::NormalizedRectangle as Region,
};

#[derive(Clone, Copy)]
struct Crop {
    x: usize,
    y: usize,
    width: usize,
    height: usize,
}

impl Crop {
    fn new(region: Region, image_width: usize, image_height: usize) -> Self {
        let project = |fraction: f64, size| (fraction * size as f64).round_ties_even() as usize;
        let x = project(region.x, image_width).min(image_width - 1);
        let y = project(region.y, image_height).min(image_height - 1);
        Self {
            x,
            y,
            width: project(region.width, image_width).clamp(1, image_width - x),
            height: project(region.height, image_height).clamp(1, image_height - y),
        }
    }

    fn plane(self, source: &[u8], stride: usize) -> Vec<u8> {
        source
            .chunks_exact(stride)
            .skip(self.y)
            .take(self.height)
            .flat_map(|row| row[self.x..self.x + self.width].iter().copied())
            .collect()
    }

    fn density(self, source: &[u8], stride: usize) -> f64 {
        self.count(source, stride) as f64 / self.area() as f64
    }

    fn count(self, source: &[u8], stride: usize) -> usize {
        source
            .chunks_exact(stride)
            .skip(self.y)
            .take(self.height)
            .map(|row| {
                row[self.x..self.x + self.width]
                    .iter()
                    .filter(|&&pixel| pixel != 0)
                    .count()
            })
            .sum()
    }

    fn area(self) -> usize {
        self.width * self.height
    }

    fn padded(self, padding: usize, width: usize, height: usize) -> Self {
        let x = self.x.saturating_sub(padding);
        let y = self.y.saturating_sub(padding);
        Self {
            x,
            y,
            width: (self.x + self.width + padding).min(width) - x,
            height: (self.y + self.height + padding).min(height) - y,
        }
    }

    fn truncated(region: Region, image_width: usize, image_height: usize) -> Self {
        let x = ((region.x * image_width as f64) as usize).min(image_width - 1);
        let y = ((region.y * image_height as f64) as usize).min(image_height - 1);
        Self {
            x,
            y,
            width: ((region.width * image_width as f64) as usize).clamp(1, image_width - x),
            height: ((region.height * image_height as f64) as usize).clamp(1, image_height - y),
        }
    }

    fn image(self, source: &Mat) -> Result<Mat, Box<dyn Error>> {
        source.sub_mat(
            self.x as i32,
            self.y as i32,
            self.width as i32,
            self.height as i32,
        )
    }
}

pub struct Evaluation {
    pub regions: Vec<Value>,
    pub violations: Vec<Value>,
    pub additions: Vec<Value>,
    pub cleanup_targets: Vec<Value>,
    pub cleanup_status: u8,
    pub evidence: Vec<Value>,
}

fn rectangle(value: &Value) -> Option<Region> {
    serde_json::from_value(value.clone()).ok()
}

pub fn structural_safety(
    opencv: &OpenCv,
    original: &Mat,
    candidate: &Mat,
    contract: &Value,
) -> Result<Vec<Value>, Box<dyn Error>> {
    let width = original.width() as usize;
    let height = original.height() as usize;
    let mut evidence = Vec::new();
    for (field, kind) in [
        (
            "protectedAbsenceRegions",
            "UnexpectedStructureInProtectedAbsence",
        ),
        ("persistentSceneDetails", "PersistentSceneDetailRemoved"),
    ] {
        for item in contract[field]
            .as_array()
            .into_iter()
            .flatten()
            .filter(|item| {
                item["strict"] == true && item["confidence"].as_f64().unwrap_or_default() >= 0.80
            })
        {
            let region = serde_json::from_value(item["region"].clone())?;
            let crop = Crop::truncated(region, width, height);
            let before = crop.image(original)?;
            let after = crop.image(candidate)?;
            let original_edges = opencv.canny(&before, 60.0, 140.0, 3)?.to_bytes()?;
            let candidate_edges = opencv.canny(&after, 60.0, 140.0, 3)?.to_bytes()?;
            if field == "persistentSceneDetails" {
                let total = original_edges.iter().filter(|&&pixel| pixel != 0).count();
                let missing = original_edges
                    .iter()
                    .zip(&candidate_edges)
                    .filter(|(original, candidate)| original > candidate)
                    .count();
                if total > 20 && missing as f64 / total as f64 > 0.70 {
                    let id = item["candidateId"].as_str().unwrap_or_default();
                    evidence.push(json!({
                        "category": 8, "type": kind, "region": id, "score": missing as f64 / total as f64,
                        "threshold": 0.70, "severity": 2, "passed": false,
                        "message": format!("Persistent scene detail '{id}' lost its defining geometry."),
                    }));
                }
                continue;
            }
            let changed = before
                .to_bytes()?
                .iter()
                .zip(after.to_bytes()?)
                .filter(|(before, after)| before.abs_diff(*after) > 28)
                .count() as f64
                / crop.area() as f64;
            let unexpected: Vec<_> = candidate_edges
                .iter()
                .zip(original_edges)
                .map(|(after, before)| after.saturating_sub(before))
                .collect();
            let restored_count = candidate_edges
                .iter()
                .filter(|&&pixel| pixel != 0)
                .count()
                .max(1);
            let edge_ratio = unexpected.iter().filter(|&&pixel| pixel != 0).count() as f64
                / restored_count as f64;
            if changed > 0.12 && edge_ratio > 0.22 {
                let largest = connected_bounds(&unexpected, crop.width, crop.height)
                    .iter()
                    .map(|cluster| cluster.area)
                    .max()
                    .unwrap_or_default();
                if largest > 80.max(crop.area() / 100) {
                    let id = item["constraintId"].as_str().unwrap_or_default();
                    evidence.push(json!({
                        "category": 0, "type": kind, "region": id, "score": changed,
                        "threshold": 0.12, "severity": 2, "passed": false,
                        "message": format!("Coherent structure intrudes into protected absence '{id}' (changed={:.1} %, unexpected edges={:.1} %, largest cluster={largest}px).", changed * 100.0, edge_ratio * 100.0),
                    }));
                }
            }
        }
    }
    Ok(evidence)
}

fn evaluate_cleanup(
    evaluation: &mut Evaluation,
    contract: &Value,
    image_size: (usize, usize),
    coarse_edges: (&[u8], &[u8]),
) {
    let (width, height) = image_size;
    let mut any_remains = false;
    for object in contract["sceneObjects"]
        .as_array()
        .into_iter()
        .flatten()
        .filter(|object| object["precedence"] == 9)
    {
        let region = rectangle(&object["region"]).unwrap_or_default();
        let crop = Crop::new(region, width, height);
        let before = crop.count(coarse_edges.0, width);
        let after = crop.count(coarse_edges.1, width);
        let remains = after >= 15.max((before as f64 * 0.40) as usize);
        any_remains |= remains;
        let id = object["id"].as_str().unwrap_or_default();
        let description = object["description"].as_str().unwrap_or_default();
        let details = if remains {
            format!(
                "Temporary object '{id}' ({description}) remains in candidate ({after} coarse edges)."
            )
        } else {
            format!("Temporary object '{id}' was safely removed.")
        };
        evaluation.cleanup_targets.push(json!({
            "cleanupTargetId": format!("clutter_{id}"), "region": region,
            "authority": 3, "expectedRemoval": true, "observedAfterRestoration": remains,
            "cleanupStatus": if remains { 2 } else { 1 },
            "remainingPixelsRatio": if before > 0 { after as f64 / before as f64 } else { 0.0 },
            "details": details,
        }));
    }
    if !evaluation.cleanup_targets.is_empty() {
        evaluation.cleanup_status = if any_remains { 2 } else { 1 };
        let (kind, message, score, severity) = if any_remains {
            (
                "CleanupIncomplete",
                "Scene cleanup incomplete: temporary non-structural background clutter was not removed, but furniture structural fidelity is preserved.",
                0.5,
                1,
            )
        } else {
            (
                "CleanupComplete",
                "Scene cleanup complete: temporary non-structural objects were cleanly removed without structural distortion.",
                1.0,
                0,
            )
        };
        evaluation.evidence.push(json!({
            "category": 8, "type": kind, "message": message, "score": score,
            "threshold": 1.0, "severity": severity, "passed": !any_remains, "region": null,
        }));
    }
}

struct Addition {
    id: String,
    scale: u8,
    category: u8,
    confidence: f64,
    violation: bool,
    severity: u8,
    support: String,
    description: String,
    evidence: Option<(u8, &'static str, usize)>,
}

fn detect_additions(
    image_size: (usize, usize),
    original_edges: (&[u8], &[u8]),
    unexpected: &[u8],
    contract: &Value,
    registration_confidence: Option<f64>,
    photographic_enhancement: bool,
    evaluation: &mut Evaluation,
) {
    let (width, height) = image_size;
    let (coarse, fine) = original_edges;
    let components: Vec<_> = contract["components"]
        .as_array()
        .into_iter()
        .flatten()
        .filter_map(|component| {
            Some((
                rectangle(&component["region"])?,
                component["confidence"].as_f64().unwrap_or_default(),
            ))
        })
        .collect();
    let protected: Vec<_> = contract["protectedRegions"]
        .as_array()
        .into_iter()
        .flatten()
        .filter(|entry| entry["regionType"] != "negative_space")
        .filter_map(rectangle)
        .collect();
    let scene: Vec<_> = contract["sceneObjects"]
        .as_array()
        .into_iter()
        .flatten()
        .filter_map(|entry| rectangle(&entry["region"]))
        .collect();
    let severity = |minimum| {
        u8::from(registration_confidence.is_some_and(|confidence| confidence >= minimum)) + 1
    };

    for (index, cluster) in connected_bounds(unexpected, width, height)
        .into_iter()
        .enumerate()
    {
        let id = index + 1;
        let (x, y, w, h, area) = (
            cluster.left,
            cluster.top,
            cluster.width,
            cluster.height,
            cluster.area,
        );
        let region = Region::new(
            x as f64 / width as f64,
            y as f64 / height as f64,
            w as f64 / width as f64,
            h as f64 / height as f64,
        );
        let crop = Crop {
            x,
            y,
            width: w,
            height: h,
        };
        let fill = area as f64 / crop.area() as f64;
        let border = (x <= 2
            || y <= 2
            || x + w >= width.saturating_sub(2)
            || y + h >= height.saturating_sub(2))
            && (w <= 6 || h <= 6 || area < 60);
        let vertical_border = region.x <= 0.015 || region.right() >= 0.985;
        let horizontal_border = region.y <= 0.015 || region.bottom() >= 0.985;
        if border
            || (region.width >= 0.70 && region.height >= 0.50 && fill < 0.05)
            || (vertical_border && (w <= 25 || region.width <= 0.030))
            || (horizontal_border && (h <= 25 || region.height <= 0.030))
            || ((vertical_border || horizontal_border) && (w <= 8 || h <= 8 || area < 50))
            || scene.iter().any(|&other| {
                region.calculate_iou(&other) > 0.10 || region.intersection_over_self(&other) > 0.40
            })
        {
            continue;
        }

        let aspect = w.max(h) as f64 / w.min(h) as f64;
        let elongated = aspect >= 1.8;
        let broad = (w >= 50 && h >= 30) || (region.area() >= 0.020 && w.min(h) >= 20);
        let padded = crop.padded(8, width, height);
        let cc = crop.count(coarse, width);
        let fc = crop.count(fine, width);
        let pc = padded.count(coarse, width);
        let pf = padded.count(fine, width);
        let cd = cc as f64 / crop.area() as f64;
        let fd = fc as f64 / crop.area() as f64;
        let pcd = pc as f64 / padded.area() as f64;
        let pfd = pf as f64 / padded.area() as f64;
        let visual =
            (cc >= 8 && cd >= 0.008) || (pfd >= 0.040 && pf >= 20) || (fd >= 0.040 && fc >= 20);
        let existing = components.iter().any(|&(other, confidence)| {
            let iou = region.calculate_iou(&other);
            other.area() <= 0.15
                && ((confidence >= 0.70 && (cc >= 5 || pf >= 200) && iou > 0.20)
                    || (visual
                        && cc >= 4
                        && (iou > 0.25 || region.intersection_over_self(&other) > 0.70)))
        });
        let supported_coarse = (cd >= 0.020 && cc >= 6)
            || (pc >= 10 && pcd >= 0.008 && cc >= 4)
            || (pc >= 5 && fc >= 50)
            || (photographic_enhancement
                && pc >= 20
                && cc >= 4
                && (pcd >= 0.005 || pc as f64 / crop.area() as f64 >= 0.010));
        let supported_fine = pfd >= 0.050
            || fd >= 0.050
            || pf >= 180
            || fc >= 140
            || (photographic_enhancement && fd >= 0.030 && fc >= 15 && (cc >= 1 || !elongated));
        let thin_boundary = (w <= 14 || h <= 14)
            && fill < 0.18
            && area <= 100
            && components
                .iter()
                .any(|&(other, _)| region.intersection_over_self(&other) > 0.0);
        if existing || supported_coarse || supported_fine || thin_boundary {
            continue;
        }

        let furniture = (components.is_empty() && protected.is_empty())
            || components.iter().any(|&(other, _)| {
                region.calculate_iou(&other) > 0.05 || region.intersection_over_self(&other) > 0.20
            })
            || protected
                .iter()
                .any(|&other| region.intersection_over_self(&other) > 0.20);
        let position = format!("[{:.2},{:.2}]", region.x, region.y);
        let location = format!(
            "[{:.2},{:.2},{:.2},{:.2}]",
            region.x, region.y, region.width, region.height
        );
        let addition = if !furniture {
            if area < 70 {
                Addition {
                    id: format!("scene_detail_{id}"),
                    scale: 0,
                    category: 2,
                    confidence: 0.70,
                    violation: false,
                    severity: 1,
                    support: format!(
                        "Minor scene detail ({area}px) outside furniture at {location}."
                    ),
                    description: format!(
                        "Minor unsupported scene detail (hardware-like speck/mark) detected outside furniture at {position} ({area} edge pixels)."
                    ),
                    evidence: Some((8, "MinorUnsupportedSceneDetail", 70)),
                }
            } else if region.width > 0.40 || region.height > 0.40 || region.area() > 0.10 {
                continue;
            } else if area >= 100 {
                Addition {
                    id: format!("scene_fixture_{id}"),
                    scale: u8::from(broad),
                    category: 1,
                    confidence: 0.95,
                    violation: true,
                    severity: severity(0.50),
                    support: format!(
                        "Coherent permanent scene fixture ({area}px) on wall/background at {location} with zero source support."
                    ),
                    description: format!(
                        "Unsupported permanent scene physical addition (wall/architectural fixture) detected at {location} ({area} edge pixels)."
                    ),
                    evidence: Some((0, "PermanentScenePhysicalAddition", 100)),
                }
            } else {
                Addition {
                    id: format!("scene_addition_{id}"),
                    scale: 0,
                    category: 1,
                    confidence: 0.75,
                    violation: false,
                    severity: 1,
                    support: format!("Ambiguous scene cluster ({area}px) outside furniture."),
                    description: format!(
                        "Ambiguous scene cluster detected outside furniture at {position} ({area} edge pixels)."
                    ),
                    evidence: None,
                }
            }
        } else if broad && area >= 140 && region.area() <= 0.60 {
            Addition {
                id: format!("addition_large_{id}"),
                scale: 1,
                category: 0,
                confidence: 0.95,
                violation: true,
                severity: severity(0.50),
                support: format!(
                    "Large coherent cluster of {area}px in {location} with zero source support (source coarse count={pc}, fine count={pf})."
                ),
                description: format!(
                    "Large unsupported physical structure detected at {location} ({area} connected edge pixels, source coarse density {pcd:.3})."
                ),
                evidence: Some((0, "UnsupportedPhysicalAddition", 140)),
            }
        } else if elongated
            && (80..=1200).contains(&area)
            && region.width.min(region.height) <= 0.08
            && region.area() <= 0.035
        {
            Addition {
                id: format!("addition_small_{id}"),
                scale: 0,
                category: 0,
                confidence: 0.90,
                violation: true,
                severity: severity(0.65),
                support: format!(
                    "Rigid elongated candidate structure ({area}px, aspect={aspect:.1}) at {location} with zero source support (source coarse count={pc}, fine count={pf}, paddedDens={pfd:.4}, unpaddedDens={fd:.4})."
                ),
                description: format!(
                    "Unsupported physical structure (small/rigid component candidate) detected at {location} ({area} edge pixels, aspect {aspect:.1})."
                ),
                evidence: Some((6, "UnsupportedPhysicalAddition", 80)),
            }
        } else if (30..80).contains(&area) {
            Addition {
                id: format!("addition_small_{id}"),
                scale: 0,
                category: 0,
                confidence: 0.60,
                violation: false,
                severity: 1,
                support: format!("Uncertain fine cluster ({area}px) inside furniture envelope."),
                description: format!(
                    "Uncertain fine structure detected at {location} ({area} edge pixels)."
                ),
                evidence: None,
            }
        } else {
            continue;
        };
        evaluation.additions.push(json!({
            "additionId": addition.id, "region": region, "scale": addition.scale, "category": addition.category,
            "confidence": addition.confidence, "coherentEdgePixels": area, "coherentClusterRatio": fill,
            "structuralEdgeDensityGain": area as f64 / padded.area() as f64 - pcd,
            "sourceSupportStatus": if addition.violation { 1 } else { 2 },
            "sourceSupportEvidence": addition.support, "severity": addition.severity,
            "isViolation": addition.violation, "description": addition.description,
        }));
        if let Some((category, kind, threshold)) = addition.evidence {
            evaluation.evidence.push(json!({
                "category": category, "type": kind, "score": area, "threshold": threshold,
                "severity": addition.severity, "passed": false, "region": addition.id, "message": addition.description,
            }));
        }
    }
}

fn bounds(contract: &Value) -> Region {
    let mut regions = contract["components"]
        .as_array()
        .into_iter()
        .flatten()
        .filter_map(|component| rectangle(&component["region"]));
    let Some(first) = regions.next() else {
        return Region::new(0.08, 0.08, 0.84, 0.84);
    };
    regions
        .fold(first, |bounds, region| {
            let x = bounds.x.min(region.x);
            let y = bounds.y.min(region.y);
            Region::new(
                x,
                y,
                bounds.right().max(region.right()) - x,
                bounds.bottom().max(region.bottom()) - y,
            )
        })
        .clamp()
}

fn derive(opencv: &OpenCv, gray: &Mat, contract: &Value) -> Result<Vec<Value>, Box<dyn Error>> {
    let (width, height) = (gray.width() as usize, gray.height() as usize);
    let edges = opencv.canny(gray, 50.0, 150.0, 3)?.to_bytes()?;
    if let Some(regions) = contract["negativeSpaceRegions"]
        .as_array()
        .filter(|regions| !regions.is_empty())
    {
        return regions
            .iter()
            .cloned()
            .map(|mut entry| {
                let region = serde_json::from_value(entry["region"].clone())?;
                entry["structuralEdgeDensity"] =
                    json!(Crop::new(region, width, height).density(&edges, width));
                Ok(entry)
            })
            .collect();
    }

    let bounds = bounds(contract);
    let mut candidates = Vec::new();
    if bounds.y > 0.12 {
        candidates.push((
            "neg_space_top_wall".to_owned(),
            Region::new(0.04, 0.02, 0.92, (bounds.y - 0.04).max(0.06)),
            1,
            false,
        ));
    }
    if bounds.bottom() < 0.88 {
        let y = bounds.bottom() + 0.04;
        let region = Region::new(0.04, y, 0.92, (0.98 - y).max(0.06)).clamp();
        let kind = if region.y + region.height / 2.0 > 0.70 {
            2
        } else {
            1
        };
        candidates.push(("neg_space_bottom_surface".to_owned(), region, kind, false));
    }
    if bounds.x > 0.15 {
        candidates.push((
            "neg_space_left_flank".to_owned(),
            Region::new(0.02, 0.05, (bounds.x - 0.04).max(0.06), 0.90),
            1,
            false,
        ));
    }
    if bounds.right() < 0.85 {
        let x = bounds.right() + 0.04;
        candidates.push((
            "neg_space_right_flank".to_owned(),
            Region::new(x, 0.05, (0.98 - x).max(0.06), 0.90),
            1,
            false,
        ));
    }
    for item in contract["protectedAbsenceRegions"]
        .as_array()
        .into_iter()
        .flatten()
    {
        if let Some(region) = rectangle(&item["region"]) {
            let id = item["constraintId"].as_str().unwrap_or_default();
            candidates.push((
                format!("neg_space_absence_{id}"),
                region,
                3,
                item["strict"] == true,
            ));
        }
    }

    let mut regions = Vec::new();
    for (id, region, kind, strict) in candidates {
        let region = region.clamp();
        if region.width < 0.08 || region.height < 0.06 || region.area() < 0.015 {
            continue;
        }
        let overlaps = |value| {
            rectangle(value).is_some_and(|candidate| region.calculate_iou(&candidate) > 0.10)
        };
        if !strict
            && contract["components"]
                .as_array()
                .into_iter()
                .flatten()
                .any(|item| {
                    item["region"]["importance"].as_f64().unwrap_or_default() >= 0.8
                        && overlaps(&item["region"])
                })
        {
            continue;
        }
        let clutter = contract["sceneObjects"]
            .as_array()
            .into_iter()
            .flatten()
            .any(|item| {
                item["precedence"] == 9
                    && rectangle(&item["region"])
                        .is_some_and(|candidate| region.calculate_iou(&candidate) > 0.05)
            });
        let crop = Crop::new(region, width, height);
        let roi = gray.sub_mat(
            crop.x as i32,
            crop.y as i32,
            crop.width as i32,
            crop.height as i32,
        )?;
        let (_, deviation) = opencv.mean_std_dev(&roi)?;
        let texture = deviation.v0;
        let density = crop.density(&edges, width);
        let (authority, confidence) = if strict {
            (0, 0.95)
        } else if clutter {
            (1, 0.65)
        } else if density > 0.06 || texture > 45.0 {
            (2, 0.40)
        } else {
            (0, 0.88)
        };
        let clutter_label = if clutter { "True" } else { "False" };
        regions.push(json!({
            "regionId": id,
            "region": region,
            "confidence": confidence,
            "spaceType": kind,
            "structuralEdgeDensity": density,
            "textureConsistency": texture,
            "boundaryConfidence": 0.90,
            "protectionLevel": authority,
            "sourceEvidence": format!("Source edge density={density:.3}, texture stddev={texture:.1}, clutterOverlap={clutter_label}"),
        }));
    }
    Ok(regions)
}

pub fn evaluate(
    opencv: &OpenCv,
    gray: &Mat,
    contract: &Value,
    coarse_edges: (&[u8], &[u8]),
    original_fine_edges: &[u8],
    tolerance: f64,
    registration_confidence: Option<f64>,
    photographic_enhancement: bool,
) -> Result<Evaluation, Box<dyn Error>> {
    let regions = derive(opencv, gray, contract)?;
    let mut violations = Vec::new();
    let mut evidence = Vec::new();
    let (width, height) = (gray.width() as usize, gray.height() as usize);
    let agreement = calculate_tolerant_edge_agreement(
        coarse_edges.0,
        coarse_edges.1,
        width,
        height,
        tolerance,
    )?;
    let reliable_registration =
        registration_confidence.is_some_and(|confidence| confidence >= 0.50);
    {
        for item in regions.iter().filter(|item| item["protectionLevel"] == 0) {
            let crop = Crop::new(
                serde_json::from_value(item["region"].clone())?,
                width,
                height,
            );
            let unexpected = crop.plane(&agreement.unexpected_edge_map, width);
            let count = unexpected.iter().filter(|&&pixel| pixel != 0).count();
            let density = count as f64 / (crop.width * crop.height) as f64;
            let largest = connected_bounds(&unexpected, crop.width, crop.height)
                .iter()
                .map(|component| component.area)
                .max()
                .unwrap_or_default();
            let source_density = item["structuralEdgeDensity"].as_f64().unwrap_or_default();
            if !(density >= 0.02 || (count >= 60 && largest >= 35))
                || crop.density(coarse_edges.1, width) <= source_density + 0.025
            {
                continue;
            }
            let id = item["regionId"].as_str().unwrap_or_default();
            let kind = match item["spaceType"].as_u64() {
                Some(0) => "OpenAir",
                Some(1) => "WallSurface",
                Some(2) => "FloorSurface",
                Some(3) => "OpenFurnitureVoid",
                Some(4) => "OpenInteriorVoid",
                _ => "UnknownNonFurniture",
            };
            let description = format!(
                "Protected negative space '{id}' ({kind}) violated by coherent physical structure (Coarse edges: {count}, Largest cluster: {largest}px, Density: {:.1} %).",
                density * 100.0
            );
            violations.push(json!({
                "violationId": format!("viol_{id}"), "negativeSpaceRegionId": id,
                "region": item["region"], "confidence": 0.95, "occupancyRatio": density,
                "unexpectedEdgePixels": count, "isViolation": true, "description": description,
                "protectionLevel": 0,
            }));
            evidence.push(json!({
                "category": 5, "type": "ProtectedNegativeSpaceViolation", "score": density,
                "threshold": 0.02, "severity": if reliable_registration { 2 } else { 1 },
                "passed": false, "region": id, "message": description,
            }));
        }
    }
    let mut evaluation = Evaluation {
        regions,
        violations,
        additions: Vec::new(),
        cleanup_targets: Vec::new(),
        cleanup_status: 0,
        evidence,
    };
    detect_additions(
        (width, height),
        (coarse_edges.0, original_fine_edges),
        &agreement.unexpected_edge_map,
        contract,
        registration_confidence,
        photographic_enhancement,
        &mut evaluation,
    );
    evaluate_cleanup(&mut evaluation, contract, (width, height), coarse_edges);
    Ok(evaluation)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn coherent_line_without_source_support_is_a_structural_addition() {
        let size = (200, 120);
        let base = vec![0; size.0 * size.1];
        let mut unexpected = base.clone();
        unexpected[40 * size.0 + 30..40 * size.0 + 130].fill(255);
        let mut result = Evaluation {
            regions: Vec::new(),
            violations: Vec::new(),
            additions: Vec::new(),
            cleanup_targets: Vec::new(),
            cleanup_status: 0,
            evidence: Vec::new(),
        };
        detect_additions(
            size,
            (&base, &base),
            &unexpected,
            &json!({}),
            Some(0.9),
            false,
            &mut result,
        );
        assert_eq!(result.additions.len(), 1);
        assert_eq!(result.additions[0]["isViolation"], true);
        assert_eq!(result.evidence[0]["type"], "UnsupportedPhysicalAddition");
        assert_eq!(result.evidence[0]["severity"], 2);

        result.additions.clear();
        result.evidence.clear();
        detect_additions(
            size,
            (&unexpected, &unexpected),
            &unexpected,
            &json!({}),
            Some(0.9),
            false,
            &mut result,
        );
        assert!(result.additions.is_empty());
    }
}
