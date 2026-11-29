use std::error::Error;

use serde_json::{Value, json};

use crate::opencv::{
    CHAIN_APPROX_SIMPLE, CV_8UC1, MORPH_CLOSE, MORPH_RECT, Mat, OpenCv, RETR_EXTERNAL,
    THRESH_BINARY,
};

pub fn detect(
    opencv: &OpenCv,
    original: &Mat,
    aligned: &Mat,
) -> Result<Vec<Value>, Box<dyn Error>> {
    let (width, height) = (original.width(), original.height());
    let change: Vec<_> = original
        .to_bytes()?
        .iter()
        .zip(aligned.to_bytes()?)
        .map(|(before, after)| before.abs_diff(after))
        .collect();
    let change_image = opencv.new_mat_from_bytes(height, width, CV_8UC1, &change)?;
    let expectation = opencv
        .gaussian_blur(&change_image, 61, 61, 0.0, 0.0)?
        .to_bytes()?;
    let residual: Vec<_> = change
        .iter()
        .zip(expectation)
        .map(|(actual, expected)| actual.abs_diff(expected))
        .collect();
    let residual = opencv.new_mat_from_bytes(height, width, CV_8UC1, &residual)?;
    let residual = opencv.gaussian_blur(&residual, 5, 5, 0.0, 0.0)?;
    let (mean, deviation) = opencv.mean_std_dev(&residual)?;
    let binary = opencv.threshold(
        &residual,
        (mean.v0 + 1.75 * deviation.v0).max(6.0),
        255.0,
        THRESH_BINARY,
    )?;
    let kernel = opencv.get_structuring_element(MORPH_RECT, (5, 5))?;
    let closed = opencv.morphology_ex(&binary, MORPH_CLOSE, &kernel)?;
    let contours = opencv.find_contours(&closed, RETR_EXTERNAL, CHAIN_APPROX_SIMPLE)?;
    let pixels = f64::from(width) * f64::from(height);
    let mut evidence = Vec::new();
    for contour in contours {
        let area = opencv.contour_area(&contour);
        if area < (pixels * 0.0015).max(250.0) {
            continue;
        }
        let bounds = opencv.bounding_rect(&contour);
        let (x, y, w, h) = (bounds.x, bounds.y, bounds.width, bounds.height);
        if w < 16 || h < 16 {
            continue;
        }
        let coverage = area / f64::from(w * h);
        if coverage < 0.68 {
            continue;
        }
        let residual_crop = residual.sub_mat(x, y, w, h)?;
        let retained = closed.sub_mat(x, y, w, h)?;
        let residual_mean = opencv.mean(&residual_crop, Some(&retained))?.v0;
        if residual_mean < (mean.v0 * 1.5).max(5.0) {
            continue;
        }
        let margin = (w.min(h) / 8).max(8);
        let (left, top) = ((x - margin).max(0), (y - margin).max(0));
        let (right, bottom) = ((x + w + margin).min(width), (y + h + margin).min(height));
        let inside = opencv.mean(&change_image.sub_mat(x, y, w, h)?, None)?.v0;
        let mut ring_total = 0u64;
        let mut ring_pixels = 0u64;
        for row in top..bottom {
            for column in left..right {
                if row < y || row >= y + h || column < x || column >= x + w {
                    ring_total += u64::from(change[(row * width + column) as usize]);
                    ring_pixels += 1;
                }
            }
        }
        let surround = ring_total as f64 / ring_pixels.max(1) as f64;
        if surround < 4.0 || inside > surround * 0.55 {
            continue;
        }
        evidence.push(json!({
            "category": 7, "type": "ArtificialRectangularArtifact", "score": area / pixels,
            "threshold": 0.0, "severity": 2, "passed": false, "region": format!("{x},{y},{w},{h}"),
            "message": format!("New coherent rectangular photographic artifact detected (area {area:.0}px, rectangularity {coverage:.2}, residual {residual_mean:.1}). Automatic acceptance is forbidden."),
        }));
    }
    Ok(evidence)
}
