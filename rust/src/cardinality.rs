use std::{error::Error, path::Path};

use serde_json::{Value, json};

use crate::{
    opencv::{CHAIN_APPROX_SIMPLE, Mat, OpenCv, Point, Rect},
    source_preparation::NormalizedRectangle,
};

const RETR_CCOMP: i32 = 2;

struct Contour {
    bounds: Rect,
    area: f64,
    points: Vec<Point>,
}

struct Instance {
    bounds: Rect,
    centroid: (f64, f64),
    aspect: f64,
    compactness: f64,
    stability: f64,
}

pub fn evaluate(
    opencv: &OpenCv,
    original: &Path,
    candidate: &Path,
    contract: &Value,
) -> Result<Vec<Value>, Box<dyn Error>> {
    let mut constraints = contract["componentCardinalityConstraints"]
        .as_array()
        .into_iter()
        .flatten()
        .filter(|constraint| constraint["strict"] == true)
        .peekable();
    if constraints.peek().is_none() {
        return Ok(Vec::new());
    }
    let original = opencv.imread(original, 0)?;
    let candidate = opencv.imread(candidate, 0)?;
    if original.is_empty() || candidate.is_empty() {
        return Ok(Vec::new());
    }

    let mut evidence = Vec::new();
    for constraint in constraints {
        let region = serde_json::from_value(constraint["region"].clone())?;
        let original = crop(&original, region)?;
        let candidate = crop(&candidate, region)?;
        let templates = deduplicate(extract(opencv, &original)?);
        let mut instances = extract(opencv, &candidate)?;
        let smooth = opencv.gaussian_blur(&candidate, 3, 3, 1.2, 1.2)?;
        let edges = opencv.canny(&smooth, 40.0, 100.0, 3)?;
        let smooth_bounds: Vec<_> = opencv
            .find_contours(&edges, RETR_CCOMP, CHAIN_APPROX_SIMPLE)?
            .iter()
            .map(|contour| opencv.bounding_rect(contour))
            .collect();
        for instance in &mut instances {
            if !smooth_bounds.iter().any(|&smooth| {
                let overlap = intersection(instance.bounds, smooth);
                if overlap > 0.0 {
                    overlap / (area(instance.bounds) + area(smooth) - overlap) >= 0.15
                } else {
                    let (x, y) = center(smooth);
                    (instance.centroid.0 - x).hypot(instance.centroid.1 - y) <= 12.0
                }
            }) {
                instance.stability = 0.50;
            }
        }
        let confidence: Vec<_> = deduplicate(instances)
            .iter()
            .map(|instance| {
                let geometry =
                    compatibility(instance, &templates, candidate.width(), candidate.height());
                ((0.4 * instance.compactness + 0.6) * geometry * instance.stability).clamp(0.1, 1.0)
            })
            .collect();
        let expected = constraint["deduplicatedCount"].as_u64().unwrap_or_default() as usize;
        let strong = confidence.iter().filter(|&&value| value >= 0.58).count();
        let average = confidence.iter().sum::<f64>() / confidence.len().max(1) as f64;
        let reliable = (confidence.is_empty() && expected == 0)
            || (strong > 0 && average >= 0.75 && confidence.iter().all(|&value| value >= 0.55));
        let detected = if strong > 0 { strong } else { confidence.len() };
        if detected != expected {
            let status = if reliable { "Reliable" } else { "Ambiguous" };
            let category = constraint["category"].as_str().unwrap_or_default();
            let ids: Vec<_> = constraint["sourceRegionIds"]
                .as_array()
                .into_iter()
                .flatten()
                .filter_map(Value::as_str)
                .collect();
            let critical =
                reliable && constraint["confidence"].as_f64().unwrap_or_default() >= 0.80;
            evidence.push(json!({
                "category": 6, "type": "ComponentCardinalityMismatch", "region": constraint["constraintId"],
                "score": detected.abs_diff(expected), "threshold": 0, "severity": 1 + u8::from(critical), "passed": false,
                "message": format!("{category}: observed {expected}, restored physical candidates {detected} (Status: {status}); source IDs: {}.", ids.join(",")),
            }));
        }
    }
    Ok(evidence)
}

fn crop(image: &Mat, region: NormalizedRectangle) -> Result<Mat, Box<dyn Error>> {
    let (width, height) = (f64::from(image.width()), f64::from(image.height()));
    let (w_margin, h_margin) = (
        (region.width * width * 0.05) as i32,
        (region.height * height * 0.05) as i32,
    );
    let x = ((region.x * width) as i32 - w_margin).clamp(0, image.width() - 1);
    let y = ((region.y * height) as i32 - h_margin).clamp(0, image.height() - 1);
    let w = ((region.width * width) as i32 + 2 * w_margin).clamp(1, image.width() - x);
    let h = ((region.height * height) as i32 + 2 * h_margin).clamp(1, image.height() - y);
    image.sub_mat(x, y, w, h)
}

fn extract(opencv: &OpenCv, image: &Mat) -> Result<Vec<Instance>, Box<dyn Error>> {
    let blur = opencv.gaussian_blur(image, 3, 3, 0.8, 0.8)?;
    let edges = opencv.canny(&blur, 60.0, 140.0, 3)?;
    let (width, height) = (f64::from(image.width()), f64::from(image.height()));
    let mut contours = Vec::new();
    for points in opencv.find_contours(&edges, RETR_CCOMP, CHAIN_APPROX_SIMPLE)? {
        if points.len() < 3 {
            continue;
        }
        let bounds = opencv.bounding_rect(&points);
        let contour_area = opencv.contour_area(&points);
        let (w, h) = (f64::from(bounds.width), f64::from(bounds.height));
        if w < 4.0
            || h < 4.0
            || (w * h < 60.0 && contour_area < 30.0)
            || (width >= 100.0 && w >= 0.35 * width && h <= 0.12 * height)
            || (height >= 100.0 && h >= 0.35 * height && w <= 0.12 * width)
            || w * h >= 0.20 * width * height
            || (aspect(bounds) > 7.0 && w.min(h) <= 10.0)
            || aspect(bounds) > 12.0
            || (height >= 100.0
                && (bounds.x <= 2 || right(bounds) >= image.width() - 2)
                && h > 0.25 * height)
            || (width >= 100.0
                && (bounds.y <= 2 || bottom(bounds) >= image.height() - 2)
                && w > 0.25 * width)
        {
            continue;
        }
        let perimeter: f64 = adjacent(&points)
            .map(|(a, b)| {
                let dx = (a.x - b.x) as f32;
                let dy = (a.y - b.y) as f32;
                f64::from((dx * dx + dy * dy).sqrt())
            })
            .sum();
        if perimeter > 60.0 && contour_area / (w * h) < 0.03 && aspect(bounds) < 3.5 {
            continue;
        }
        contours.push(Contour {
            bounds,
            area: contour_area,
            points,
        });
    }

    let mut parent: Vec<_> = (0..contours.len()).collect();
    let root = |parent: &[usize], mut i: usize| {
        while parent[i] != i {
            i = parent[i];
        }
        i
    };
    for (i, first) in contours.iter().enumerate() {
        for (j, second) in contours.iter().enumerate().skip(i + 1) {
            if group(first.bounds, second.bounds) {
                let a = root(&parent, i);
                let b = root(&parent, j);
                parent[a] = b;
            }
        }
    }
    let mut group_index = vec![None; contours.len()];
    let mut groups: Vec<Vec<Contour>> = Vec::new();
    for (index, contour) in contours.into_iter().enumerate() {
        let key = root(&parent, index);
        let target = *group_index[key].get_or_insert_with(|| {
            groups.push(Vec::new());
            groups.len() - 1
        });
        groups[target].push(contour);
    }
    let mut instances = Vec::new();
    for group in groups {
        let bounds = group
            .iter()
            .map(|contour| contour.bounds)
            .reduce(union)
            .expect("nonempty contour group");
        let size = area(bounds);
        if size >= 0.25 * width * height
            || (width >= 100.0
                && f64::from(bounds.width) >= 0.60 * width
                && f64::from(bounds.height) <= 0.15 * height)
            || (width >= 100.0 && size < 75.0)
        {
            continue;
        }
        let compact = group
            .iter()
            .map(|contour| contour.area.max(area(contour.bounds) * 0.25))
            .sum::<f64>();
        let points: Vec<_> = group
            .into_iter()
            .flat_map(|contour| contour.points)
            .collect();
        let (mut twice_area, mut x, mut y) = (0.0, 0.0, 0.0);
        for (a, b) in adjacent(&points) {
            let cross = f64::from(a.x) * f64::from(b.y) - f64::from(b.x) * f64::from(a.y);
            twice_area += cross;
            x += f64::from(a.x + b.x) * cross;
            y += f64::from(a.y + b.y) * cross;
        }
        let centroid = if twice_area != 0.0 {
            (x / (3.0 * twice_area), y / (3.0 * twice_area))
        } else {
            center(bounds)
        };
        instances.push(Instance {
            bounds,
            centroid,
            aspect: aspect(bounds),
            compactness: (compact / size).clamp(0.05, 1.0),
            stability: 1.0,
        });
    }
    Ok(instances)
}

fn adjacent(points: &[Point]) -> impl Iterator<Item = (&Point, &Point)> {
    points.iter().zip(points.iter().cycle().skip(1))
}

fn right(r: Rect) -> i32 {
    r.x + r.width
}
fn bottom(r: Rect) -> i32 {
    r.y + r.height
}
fn area(r: Rect) -> f64 {
    f64::from(r.width) * f64::from(r.height)
}
fn aspect(r: Rect) -> f64 {
    f64::from(r.width.max(r.height)) / f64::from(r.width.min(r.height))
}
fn center(r: Rect) -> (f64, f64) {
    (
        f64::from(r.x) + f64::from(r.width) * 0.5,
        f64::from(r.y) + f64::from(r.height) * 0.5,
    )
}
fn intersection(a: Rect, b: Rect) -> f64 {
    f64::from((right(a).min(right(b)) - a.x.max(b.x)).max(0))
        * f64::from((bottom(a).min(bottom(b)) - a.y.max(b.y)).max(0))
}
fn union(a: Rect, b: Rect) -> Rect {
    let (x, y) = (a.x.min(b.x), a.y.min(b.y));
    Rect {
        x,
        y,
        width: right(a).max(right(b)) - x,
        height: bottom(a).max(bottom(b)) - y,
    }
}
fn contains(a: Rect, b: Rect) -> bool {
    a.x <= b.x && a.y <= b.y && right(a) >= right(b) && bottom(a) >= bottom(b)
}

fn group(a: Rect, b: Rect) -> bool {
    if intersection(a, b) / area(a).min(area(b)) >= 0.25 {
        return true;
    }
    let overlap_x = (right(a).min(right(b)) - a.x.max(b.x)).max(0);
    let overlap_y = (bottom(a).min(bottom(b)) - a.y.max(b.y)).max(0);
    let gap_x = (a.x.max(b.x) - right(a).min(right(b))).max(0);
    let gap_y = (a.y.max(b.y) - bottom(a).min(bottom(b))).max(0);
    if a.width >= a.height
        && b.width >= b.height
        && f64::from(overlap_x) / f64::from(a.width.min(b.width)) >= 0.50
        && gap_y <= 12.max(a.height.min(b.height) * 2)
    {
        return true;
    }
    if a.width < a.height
        && b.width < b.height
        && f64::from(overlap_y) / f64::from(a.height.min(b.height)) >= 0.50
        && gap_x <= 12.max(a.width.min(b.width) * 2)
    {
        return true;
    }
    contains(
        Rect {
            x: a.x - 2,
            y: a.y - 2,
            width: a.width + 4,
            height: a.height + 4,
        },
        b,
    ) || contains(b, a)
}

fn deduplicate(mut instances: Vec<Instance>) -> Vec<Instance> {
    instances.sort_by(|a, b| area(b.bounds).total_cmp(&area(a.bounds)));
    loop {
        let duplicate = instances.iter().enumerate().find_map(|(i, first)| {
            instances
                .iter()
                .enumerate()
                .skip(i + 1)
                .find_map(|(j, second)| {
                    let overlap = intersection(first.bounds, second.bounds);
                    let (a, b) = (area(first.bounds), area(second.bounds));
                    (overlap / (a + b - overlap) >= 0.35 || overlap / a.min(b) >= 0.70)
                        .then_some((i, j))
                })
        });
        let Some((i, j)) = duplicate else {
            return instances;
        };
        let other = instances.remove(j);
        let first = &mut instances[i];
        first.bounds = union(first.bounds, other.bounds);
        first.stability = first.stability.max(other.stability);
        first.compactness = (first.compactness + other.compactness) * 0.5;
    }
}

fn compatibility(instance: &Instance, templates: &[Instance], width: i32, height: i32) -> f64 {
    if templates.is_empty() {
        return if instance.aspect >= 2.0 { 0.85 } else { 0.65 };
    }
    let similarity = |a: f64, b: f64| a.min(b) / a.max(b);
    templates
        .iter()
        .map(|template| {
            let shape = similarity(instance.aspect, template.aspect);
            let size = similarity(area(instance.bounds), area(template.bounds));
            let size = if size < 0.12 {
                0.0
            } else {
                (size * 1.6).min(1.0)
            };
            let oriented = (instance.bounds.width >= instance.bounds.height)
                == (template.bounds.width >= template.bounds.height);
            let orientation = if oriented { 1.0 } else { 0.20 };
            let compact = similarity(instance.compactness, template.compactness);
            let dx = (instance.centroid.0 - template.centroid.0).abs() / f64::from(width.max(1));
            let dy = (instance.centroid.1 - template.centroid.1).abs() / f64::from(height.max(1));
            let position = (1.0 - 1.5 * (dx * dx + dy * dy).sqrt()).max(0.0);
            let score =
                0.30 * shape + 0.25 * orientation + 0.25 * size + 0.10 * compact + 0.10 * position;
            if size == 0.0 { score * 0.45 } else { score }
        })
        .fold(0.0, f64::max)
        .clamp(0.1, 1.0)
}

#[cfg(test)]
mod tests {
    use super::*;
    use image::{GrayImage, Luma};

    #[test]
    #[ignore = "requires the pinned native OpenCV DLL"]
    fn counts_added_and_existing_elongated_hardware() -> Result<(), Box<dyn Error>> {
        let opencv = OpenCv::load()?;
        let workspace = tempfile::tempdir()?;
        let before = workspace.path().join("before.png");
        let after = workspace.path().join("after.png");
        let write = |path: &Path, count| -> Result<(), Box<dyn Error>> {
            let mut image = GrayImage::new(200, 200);
            for index in 0..count {
                for y in 80..86 {
                    for x in 15 + 35 * index..39 + 35 * index {
                        image.put_pixel(x, y, Luma([255]));
                    }
                }
            }
            image.save(path)?;
            Ok(())
        };
        for (expected, detected) in [(1, 1), (1, 2), (4, 4), (4, 5)] {
            write(&before, expected)?;
            write(&after, detected)?;
            let contract = json!({
                "componentCardinalityConstraints": [{
                    "strict": true, "category": "hardware", "confidence": 0.9,
                    "constraintId": "fixture", "deduplicatedCount": expected,
                    "region": { "x": 0, "y": 0, "width": 1, "height": 1 },
                }]
            });
            let evidence = evaluate(&opencv, &before, &after, &contract)?;
            assert_eq!(evidence.len(), usize::from(expected != detected));
            if let Some(mismatch) = evidence.first() {
                assert_eq!(mismatch["type"], "ComponentCardinalityMismatch");
                assert_eq!(mismatch["severity"], 2);
            }
        }
        Ok(())
    }
}
