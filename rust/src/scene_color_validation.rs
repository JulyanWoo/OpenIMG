use std::error::Error;

use serde_json::{Value, json};

use crate::{
    metrics::scene_color,
    opencv::{COLOR_BGR2LAB, Mat, OpenCv},
    source_preparation::NormalizedRectangle,
};

pub struct Assessment {
    pub delta_e: f64,
    pub hue_shift: f64,
    pub chroma_ratio: f64,
    pub bias_delta: f64,
    pub lightness_change: f64,
    pub evidence: Vec<Value>,
}

pub fn assess(
    opencv: &OpenCv,
    original: &Mat,
    candidate: &Mat,
    contract: &Value,
) -> Result<Assessment, Box<dyn Error>> {
    let mut assessment = Assessment {
        delta_e: 0.0,
        hue_shift: 0.0,
        chroma_ratio: 1.0,
        bias_delta: 0.0,
        lightness_change: 0.0,
        evidence: Vec::new(),
    };
    for reference in contract["sceneColorReferences"]
        .as_array()
        .into_iter()
        .flatten()
        .filter(|reference| {
            reference["protected"] == true
                && reference["confidence"].as_f64().unwrap_or_default() >= 0.65
        })
    {
        let region: NormalizedRectangle = serde_json::from_value(reference["region"].clone())?;
        let original = crop(original, region)?;
        if original.width() < 5 || original.height() < 5 {
            continue;
        }
        let candidate = crop(candidate, region)?;
        let (original_l, original_a, original_b) =
            trimmed_lab(&opencv.cvt_color(&original, COLOR_BGR2LAB)?)?;
        let (candidate_l, candidate_a, candidate_b) =
            trimmed_lab(&opencv.cvt_color(&candidate, COLOR_BGR2LAB)?)?;
        let sample = serde_json::from_value(json!({
            "originalL": original_l, "originalA": original_a, "originalB": original_b,
            "restoredL": candidate_l, "restoredA": candidate_a, "restoredB": candidate_b,
            "protectWarmColor": reference["warmCoolBias"] == "Warm" && reference["prohibitNeutralization"] == true,
        }))?;
        let result = scene_color::assess(sample);
        let number = |key: &str| result[key].as_f64().unwrap_or_default();
        let (hue, ratio) = (number("hueShift"), number("chromaRatio"));
        assessment.delta_e = assessment.delta_e.max(number("deltaE"));
        assessment.hue_shift = assessment.hue_shift.max(hue);
        assessment.chroma_ratio = assessment.chroma_ratio.min(ratio);
        assessment.bias_delta = assessment.bias_delta.max(number("warmCoolBiasDelta").abs());
        assessment.lightness_change = number("lightnessChange");
        if result["colorIdentityPreserved"] != true {
            let id = reference["regionId"].as_str().unwrap_or_default();
            let role = reference["role"].as_str().unwrap_or_default();
            let family = reference["hueFamily"].as_str().unwrap_or_default();
            let reason = if result["neutralized"] == true {
                format!(
                    "bleached/neutralized from warm {family} (b*={original_b:.1}, Chroma={:.1}) to flat grey/white (b*={candidate_b:.1}, Chroma={:.1}, ChromaRatio={:.0} %)",
                    number("originalChroma"),
                    number("restoredChroma"),
                    ratio * 100.0
                )
            } else {
                format!("shifted hue family radically ({hue:.1}° shift from original {family})")
            };
            assessment.evidence.push(json!({
                "category": 8, "type": "PermanentSceneColorIdentityChanged",
                "region": id, "score": ratio, "threshold": 0.45, "severity": 2, "passed": false,
                "message": format!("Permanent scene surface '{id}' ({role}) color identity changed: {reason}. Scene color fidelity violated."),
            }));
        }
    }
    Ok(assessment)
}

fn crop(source: &Mat, region: NormalizedRectangle) -> Result<Mat, Box<dyn Error>> {
    let (width, height) = (source.width(), source.height());
    let x = ((region.x * f64::from(width)) as i32).clamp(0, width - 1);
    let y = ((region.y * f64::from(height)) as i32).clamp(0, height - 1);
    let w = ((region.width * f64::from(width)) as i32).clamp(1, width - x);
    let h = ((region.height * f64::from(height)) as i32).clamp(1, height - y);
    source.sub_mat(x, y, w, h)
}

fn trimmed_lab(lab: &Mat) -> Result<(f64, f64, f64), Box<dyn Error>> {
    let bytes = lab.to_bytes()?;
    let mut points: Vec<_> = bytes
        .chunks_exact(lab.width() as usize * 3)
        .step_by(2)
        .flat_map(|row| {
            row.chunks_exact(3)
                .step_by(2)
                .map(|pixel| [pixel[0], pixel[1], pixel[2]])
        })
        .collect();
    if !points.is_empty() {
        let depth = 2 * (points.len().ilog2() + 1);
        sort_luminance(&mut points, depth);
    }
    let trim = points.len() / 10;
    let points = &points[trim..points.len() - trim];
    let count = points.len() as f64;
    let sums = points.iter().fold([0.0; 3], |mut sum, [l, a, b]| {
        sum[0] += f64::from(*l) * 100.0 / 255.0;
        sum[1] += f64::from(*a) - 128.0;
        sum[2] += f64::from(*b) - 128.0;
        sum
    });
    Ok((sums[0] / count, sums[1] / count, sums[2] / count))
}

// Match the reference List.Sort ordering when equal-luminance samples straddle
// a trim boundary. Those samples can have different a* and b* values.
fn sort_luminance(mut points: &mut [[u8; 3]], mut depth: u32) {
    while points.len() > 1 {
        if points.len() <= 16 {
            for index in 1..points.len() {
                let sample = points[index];
                let mut position = index;
                while position > 0 && points[position - 1][0] > sample[0] {
                    points[position] = points[position - 1];
                    position -= 1;
                }
                points[position] = sample;
            }
            return;
        }
        if depth == 0 {
            for root in (0..points.len() / 2).rev() {
                sift_luminance(points, root);
            }
            for end in (1..points.len()).rev() {
                points.swap(0, end);
                sift_luminance(&mut points[..end], 0);
            }
            return;
        }
        depth -= 1;
        let last = points.len() - 1;
        let middle = last / 2;
        for (left, right) in [(0, middle), (0, last), (middle, last)] {
            if points[left][0] > points[right][0] {
                points.swap(left, right);
            }
        }
        let pivot = points[middle][0];
        points.swap(middle, last - 1);
        let mut left = 0;
        let mut right = last - 1;
        while left < right {
            left += 1;
            while points[left][0] < pivot {
                left += 1;
            }
            right -= 1;
            while points[right][0] > pivot {
                right -= 1;
            }
            if left >= right {
                break;
            }
            points.swap(left, right);
        }
        points.swap(left, last - 1);
        let (lower, upper) = points.split_at_mut(left);
        sort_luminance(&mut upper[1..], depth);
        points = lower;
    }
}

fn sift_luminance(points: &mut [[u8; 3]], mut root: usize) {
    let sample = points[root];
    while root < points.len() / 2 {
        let mut child = root * 2 + 1;
        if child + 1 < points.len() && points[child][0] < points[child + 1][0] {
            child += 1;
        }
        if sample[0] >= points[child][0] {
            break;
        }
        points[root] = points[child];
        root = child;
    }
    points[root] = sample;
}
