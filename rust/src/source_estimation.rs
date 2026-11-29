use serde::{Deserialize, Serialize};
use serde_json::{Value, json};

use crate::metrics::quality::round_to_even;

#[derive(Clone, Copy, Deserialize, Serialize)]
struct Region {
    x: f64,
    y: f64,
    width: f64,
    height: f64,
}

impl Region {
    fn clamped(self) -> Self {
        let x = self.x.clamp(0.0, 1.0);
        let y = self.y.clamp(0.0, 1.0);
        Self {
            x,
            y,
            width: self.width.clamp(0.0, 1.0 - x),
            height: self.height.clamp(0.0, 1.0 - y),
        }
    }

    fn right(self) -> f64 {
        self.x + self.width
    }
    fn bottom(self) -> f64 {
        self.y + self.height
    }
    fn area(self) -> f64 {
        self.width.max(0.0) * self.height.max(0.0)
    }

    fn intersection_over_self(self, other: Self) -> f64 {
        let width = (self.right().min(other.right()) - self.x.max(other.x)).max(0.0);
        let height = (self.bottom().min(other.bottom()) - self.y.max(other.y)).max(0.0);
        width * height / self.area()
    }
}

fn deserialize_region_type<'de, D>(deserializer: D) -> Result<u8, D::Error>
where
    D: serde::Deserializer<'de>,
{
    struct RegionTypeVisitor;

    impl<'de> serde::de::Visitor<'de> for RegionTypeVisitor {
        type Value = u8;

        fn expecting(&self, formatter: &mut std::fmt::Formatter) -> std::fmt::Result {
            formatter.write_str("a u8 integer or a structural region type string")
        }

        fn visit_u64<E>(self, value: u64) -> Result<u8, E>
        where
            E: serde::de::Error,
        {
            Ok(value as u8)
        }

        fn visit_i64<E>(self, value: i64) -> Result<u8, E>
        where
            E: serde::de::Error,
        {
            Ok(value as u8)
        }

        fn visit_str<E>(self, value: &str) -> Result<u8, E>
        where
            E: serde::de::Error,
        {
            match value {
                "StructuralPanelCandidate" => Ok(0),
                "HorizontalDivision" => Ok(1),
                "VerticalDivision" => Ok(2),
                "RectangularComponentCandidate" => Ok(3),
                "ShelfCandidate" => Ok(4),
                "DoorLikeRegion" => Ok(5),
                "DrawerLikeRegion" => Ok(6),
                "LargeFurnitureRegion" => Ok(7),
                _ => Ok(8),
            }
        }
    }

    deserializer.deserialize_any(RegionTypeVisitor)
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct StructuralRegion {
    region: Region,
    #[serde(deserialize_with = "deserialize_region_type")]
    region_type: u8,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ColorRegion {
    region: Region,
    area_percentage: f64,
    confidence: f64,
    is_dominant: bool,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Inputs {
    structural_regions: Vec<StructuralRegion>,
    color_regions: Vec<ColorRegion>,
    detected_count: usize,
    hardware_count: usize,
    status: u8,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct Candidate {
    region: Region,
    confidence: f64,
    low_coverage: bool,
    authority: u8,
    evidence: String,
}

fn candidates(inputs: &Inputs) -> Vec<Candidate> {
    let regions = &inputs.structural_regions;
    let mut result = Vec::with_capacity(2);
    if !regions.is_empty() {
        let min_x = regions
            .iter()
            .map(|r| r.region.x)
            .fold(f64::INFINITY, f64::min);
        let min_y = regions
            .iter()
            .map(|r| r.region.y)
            .fold(f64::INFINITY, f64::min);
        let max_x = regions
            .iter()
            .map(|r| r.region.right())
            .fold(f64::NEG_INFINITY, f64::max);
        let max_y = regions
            .iter()
            .map(|r| r.region.bottom())
            .fold(f64::NEG_INFINITY, f64::max);
        let region = Region {
            x: min_x,
            y: min_y,
            width: max_x - min_x,
            height: max_y - min_y,
        }
        .clamped();
        if region.area() > 0.08 {
            let count = regions
                .iter()
                .filter(|r| region.intersection_over_self(r.region) > 0.6)
                .count();
            let confidence = (0.45 + count as f64 * 0.05).min(0.85);
            let low_coverage = region.width < 0.35 || region.area() < 0.22;
            result.push(Candidate {
                region,
                confidence: if low_coverage { confidence.min(0.45) } else { confidence },
                low_coverage,
                authority: if low_coverage { 2 } else { 0 },
                evidence: if low_coverage {
                    format!("Low-coverage structural enclosure ({count} regions, Width={:.2}). Downgraded authority.", region.width)
                } else {
                    format!("Enclosure of {count} structural geometric regions.")
                },
            });
        }
    }
    if let Some(color) = inputs
        .color_regions
        .iter()
        .find(|r| r.is_dominant && r.region.area() > 0.15)
    {
        let low_coverage = color.region.width < 0.35 || color.region.area() < 0.22;
        result.push(Candidate {
            region: color.region,
            confidence: color.confidence.min(0.70),
            low_coverage,
            authority: if low_coverage { 2 } else { 1 },
            evidence: format!(
                "Dominant coherent color surface covering {:.1}% of frame.",
                color.area_percentage * 100.0
            ),
        });
    }
    result
}

fn material_hints(inputs: &Inputs, gray: &[u8], width: usize, height: usize) -> Vec<Value> {
    if width <= 10 || height <= 10 {
        return Vec::new();
    }
    let mut regions: Vec<_> = inputs
        .structural_regions
        .iter()
        .map(|entry| entry.region)
        .filter(|region| region.area() > 0.04)
        .collect();
    regions.sort_by(|a, b| b.area().total_cmp(&a.area()));
    regions.truncate(4);
    if regions.is_empty() {
        regions.extend(
            inputs
                .color_regions
                .iter()
                .filter(|region| region.is_dominant)
                .map(|region| region.region)
                .take(2),
        );
    }
    regions
        .into_iter()
        .filter_map(|region| hint(gray, width, height, region.clamped()))
        .collect()
}

fn hint(gray: &[u8], width: usize, height: usize, region: Region) -> Option<Value> {
    let left = (region.x * width as f64) as usize;
    let top = (region.y * height as f64) as usize;
    let roi_width = ((region.width * width as f64) as usize)
        .max(5)
        .min(width - left);
    let roi_height = ((region.height * height as f64) as usize)
        .max(5)
        .min(height - top);
    if roi_width <= 5 || roi_height <= 5 {
        return None;
    }
    let (mut sum, mut square_sum, mut lap_sum, mut lap_square_sum) = (0.0, 0.0, 0.0, 0.0);
    for y in top..top + roi_height {
        let above = if y == 0 { 1 } else { y - 1 };
        let below = if y + 1 == height { y - 1 } else { y + 1 };
        for x in left..left + roi_width {
            let west = if x == 0 { 1 } else { x - 1 };
            let east = if x + 1 == width { x - 1 } else { x + 1 };
            let center = f64::from(gray[y * width + x]);
            let lap = f64::from(gray[above * width + x])
                + f64::from(gray[below * width + x])
                + f64::from(gray[y * width + west])
                + f64::from(gray[y * width + east])
                - 4.0 * center;
            sum += center;
            square_sum += center * center;
            lap_sum += lap;
            lap_square_sum += lap * lap;
        }
    }
    let scale = 1.0 / (roi_width * roi_height) as f64;
    let mean = sum * scale;
    let stddev = (square_sum * scale - mean * mean).max(0.0).sqrt();
    let lap_mean = lap_sum * scale;
    let lap_stddev = (lap_square_sum * scale - lap_mean * lap_mean)
        .max(0.0)
        .sqrt();
    let lap_variance = lap_stddev * lap_stddev;
    let (material, confidence, rationale) = if lap_variance > 300.0 && stddev > 25.0 {
        (
            0,
            0.38,
            format!(
                "High textural edge variance (LapVar={lap_variance:.1}, StdDev={stddev:.1}) indicative of woodgrain or patterned surface."
            ),
        )
    } else if lap_variance < 60.0 && stddev < 18.0 {
        (
            1,
            0.45,
            format!(
                "Low surface variance and high uniform planar reflectance (LapVar={lap_variance:.1}, StdDev={stddev:.1}) indicative of painted or melamine surface."
            ),
        )
    } else if mean > 220.0 && lap_variance > 120.0 {
        (
            2,
            0.30,
            format!("High brightness with specular reflection boundary cues (Mean={mean:.1})."),
        )
    } else {
        (
            4,
            0.20,
            "Inconclusive classical texture signature.".to_owned(),
        )
    };
    Some(
        json!({"region": region, "material": material, "confidence": confidence, "rationale": rationale}),
    )
}

pub fn estimate(inputs: Inputs, gray: &[u8], width: usize, height: usize) -> Value {
    let candidates = candidates(&inputs);
    let best = candidates.iter().reduce(|best, next| {
        if next.confidence > best.confidence {
            next
        } else {
            best
        }
    });
    let bounds = best.map(|candidate| candidate.region);
    let furniture_confidence = best.map_or(0.20, |candidate| candidate.confidence);
    let structural_count = inputs.structural_regions.len();
    let color_count = inputs.color_regions.len();
    let complexity = inputs.detected_count as f64 * 0.08
        + structural_count as f64 * 0.04
        + inputs.hardware_count as f64 * 0.03
        + color_count as f64 * 0.05;
    let (objects, structure, consistency, color, furniture, hardware) =
        if matches!(inputs.status, 2 | 3) {
            (
                0.0,
                if structural_count > 0 { 0.4 } else { 0.0 },
                0.3,
                if color_count > 0 { 0.5 } else { 0.0 },
                furniture_confidence,
                if inputs.hardware_count > 0 { 0.4 } else { 0.0 },
            )
        } else {
            let objects = match inputs.detected_count {
                0 => 0.75,
                1..=3 => 0.85,
                4..=7 => 0.70,
                _ => 0.55,
            };
            let structure = match structural_count {
                0 => 0.15,
                1 => 0.40,
                2..=4 => 0.65,
                5..=10 => 0.82,
                _ => 0.75,
            };
            let mut consistency: f64 = 0.60;
            if inputs
                .structural_regions
                .iter()
                .any(|r| matches!(r.region_type, 1 | 2))
            {
                consistency += 0.20;
            }
            if bounds.is_some() {
                consistency += 0.10;
            }
            let color = inputs
                .color_regions
                .iter()
                .find(|r| r.is_dominant)
                .filter(|r| r.area_percentage >= 0.25)
                .map_or(0.50, |r| (0.60 + r.confidence * 0.3).min(0.90));
            let furniture = if bounds.is_some() {
                furniture_confidence
            } else {
                0.10
            };
            let hardware = match inputs.hardware_count {
                0 => 0.45,
                1..=4 => 0.75,
                5..=8 => 0.80,
                _ => 0.50,
            };
            (
                objects,
                structure,
                round_to_even(consistency.clamp(0.0, 1.0), 3),
                round_to_even(color, 3),
                round_to_even(furniture, 3),
                hardware,
            )
        };
    let composite = furniture * 0.30
        + structure * 0.25
        + consistency * 0.15
        + color * 0.15
        + objects * 0.10
        + hardware * 0.05;
    json!({
        "candidates": candidates, "bounds": bounds, "furnitureConfidence": furniture_confidence,
        "sceneComplexity": round_to_even(complexity.clamp(0.1, 1.0), 3),
        "confidenceBreakdown": {
            "objectDetectionConfidence": objects, "structuralCoverageConfidence": structure,
            "regionConsistencyConfidence": consistency, "colorSegmentationConfidence": color,
            "furnitureLocalizationConfidence": furniture, "hardwareDetectionConfidence": hardware,
        },
        "localConfidence": round_to_even(composite.clamp(0.0, 1.0), 4),
        "materialHints": material_hints(&inputs, gray, width, height),
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn estimates_empty_source_without_inventing_furniture_bounds() {
        let input = serde_json::from_value(json!({
            "structuralRegions": [], "colorRegions": [], "detectedCount": 0,
            "hardwareCount": 0, "status": 0
        }))
        .unwrap();
        let estimate = estimate(input, &[0], 1, 1);
        assert!(estimate["bounds"].is_null());
        assert_eq!(estimate["sceneComplexity"], 0.1);
        assert_eq!(estimate["localConfidence"], 0.33);
    }

    #[test]
    fn samples_parent_pixels_when_classifying_material_regions() {
        let width = 16;
        let mut gray = [100; 256];
        let region = Region {
            x: 0.25,
            y: 0.25,
            width: 0.5,
            height: 0.5,
        };
        assert_eq!(hint(&gray, width, width, region).unwrap()["material"], 1);
        for y in 4..12 {
            gray[y * width + 3] = 255;
        }
        assert_eq!(hint(&gray, width, width, region).unwrap()["material"], 4);
    }
}
