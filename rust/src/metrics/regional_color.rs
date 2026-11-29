use serde::Deserialize;
use serde_json::{Value, json};

use super::masks::Region;

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Input {
    components: Vec<Component>,
    has_accents: bool,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Component {
    region: Region,
    is_structural: bool,
    material: Option<String>,
    #[serde(rename = "type")]
    component_type: Option<String>,
}

impl Component {
    fn is_material_sensitive(&self) -> bool {
        let material = self.material.as_deref().unwrap_or_default().to_lowercase();
        let kind = self
            .component_type
            .as_deref()
            .unwrap_or_default()
            .to_lowercase();
        self.is_structural
            || [
                "wood", "walnut", "mahogany", "oak", "marble", "stone", "granite", "quartz",
            ]
            .iter()
            .any(|name| material.contains(name))
            || ["shelf", "panel", "division", "door", "countertop"]
                .iter()
                .any(|name| kind.contains(name))
    }
}

#[derive(Default)]
struct ColorSums {
    count: usize,
    original: [u64; 3],
    aligned: [u64; 3],
    difference: [u64; 3],
}

impl ColorSums {
    fn add(&mut self, planes: &[&[u8]], index: usize) {
        self.count += 1;
        for channel in 0..3 {
            let before = planes[channel][index];
            let after = planes[channel + 3][index];
            self.original[channel] += u64::from(before);
            self.aligned[channel] += u64::from(after);
            self.difference[channel] += u64::from(before.abs_diff(after));
        }
    }

    fn means(&self) -> ([f64; 3], [f64; 3], [f64; 3]) {
        let scale = 1.0 / self.count.max(1) as f64;
        let means = |sum: [u64; 3]| sum.map(|value| value as f64 * scale);
        (
            means(self.original),
            means(self.aligned),
            means(self.difference),
        )
    }
}

fn color_distance(original: [f64; 3], aligned: [f64; 3]) -> f64 {
    let [l, a, b] = std::array::from_fn(|i| (original[i] - aligned[i]) / 255.0);
    (l * l + a * a + b * b).sqrt()
}

pub fn measure(width: usize, height: usize, data: &[u8], input: Input) -> Value {
    let pixels = width * height;
    let planes: Vec<_> = data.chunks_exact(pixels).collect();
    let furniture_mask = planes[6];
    let has_mask = furniture_mask.iter().any(|&pixel| pixel != 0);
    let mut furniture_sums = ColorSums::default();
    for (index, &mask) in furniture_mask.iter().enumerate() {
        if !has_mask || mask != 0 {
            furniture_sums.add(&planes, index);
        }
    }
    let (before, after, _) = furniture_sums.means();
    let mut furniture = color_distance(before, after);
    let mut material = 0.0f64;
    let mut accent = 1.0f64;
    let mut reason = String::new();
    for component in input.components {
        let material_sensitive = component.is_material_sensitive();
        if !component.is_structural && !material_sensitive {
            continue;
        }
        let region = component.region.pixels(width, height);
        let min_side = (region.right - region.left).min(region.bottom - region.top);
        if min_side < 6 {
            continue;
        }
        let mut sums = ColorSums::default();
        for y in region.top..region.bottom {
            for x in region.left..region.right {
                sums.add(&planes, y * width + x);
            }
        }
        let (original, aligned, diff) = sums.means();
        if component.is_structural && min_side >= 8 {
            let pixel_distance = (diff[0] + diff[1] + diff[2]) / (3.0 * 255.0);
            furniture = furniture
                .max(color_distance(original, aligned))
                .max(pixel_distance);
        }
        if component.is_structural && input.has_accents {
            let da = (original[1] - aligned[1]) / 255.0;
            let db = (original[2] - aligned[2]) / 255.0;
            let distance = (da * da + db * db).sqrt();
            if distance > 0.020 {
                accent = accent.min((1.0 - (distance - 0.020) * 8.0).max(0.0));
            }
        }
        if material_sensitive {
            let (difference, violation) = material_difference(original, aligned);
            material = material.max(difference);
            if let Some(violation) = violation {
                reason = violation;
            }
        }
    }
    json!({"furniture": furniture, "material": material, "accent": accent,
        "hasMaterialViolation": !reason.is_empty(), "materialViolationReason": reason})
}

fn material_difference(original: [f64; 3], aligned: [f64; 3]) -> (f64, Option<String>) {
    let (a1, b1) = (original[1] - 128.0, original[2] - 128.0);
    let (a2, b2) = (aligned[1] - 128.0, aligned[2] - 128.0);
    let chroma1 = (a1 * a1 + b1 * b1).sqrt();
    let chroma2 = (a2 * a2 + b2 * b2).sqrt();
    let hue = if chroma1 >= 8.0 && chroma2 >= 8.0 {
        let angle = (b1.atan2(a1) - b2.atan2(a2)).abs();
        angle.min(std::f64::consts::TAU - angle) / std::f64::consts::PI
    } else {
        0.0
    };
    let (da, db) = (a2 - a1, b2 - b1);
    let ca = da.abs() / 128.0;
    let cb = db.abs() / 128.0;
    let mut distance = hue.max((ca * ca + cb * cb).sqrt());
    let dl = (aligned[0] - original[0]) * (100.0 / 255.0);
    let delta_e = (dl * dl + da * da + db * db).sqrt();
    let grey_to_brown = a1.abs() <= 1.0
        && b1 <= 0.8
        && chroma1 <= 2.2
        && a2 >= 2.5
        && b2 >= 2.2
        && chroma2 >= 3.5
        && da >= 2.5
        && db >= 2.0
        && delta_e >= 10.0;
    let reason = grey_to_brown.then(|| {
        distance = distance.max(0.35 + delta_e / 100.0);
        format!("Furniture material color identity altered: original cool/neutral grey finish (a={a1:.1}, b={b1:.1}, Chroma={chroma1:.1}) was altered to warm brown (a={a2:.1}, b={b2:.1}, Chroma={chroma2:.1}, DeltaE={delta_e:.1}).")
    });
    (distance, reason)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn combines_furniture_material_and_accent_checks_for_structural_regions() {
        let specification = serde_json::from_value(json!({
            "components": [{"region":{"x":0.0,"y":0.0,"width":1.0,"height":1.0},
                "isStructural":true,"material":null,"type":"panel"}],
            "hasAccents":true
        }))
        .unwrap();
        let pixels = [80, 128, 128, 120, 133, 134, 255]
            .into_iter()
            .flat_map(|value| [value; 64])
            .collect::<Vec<_>>();
        let result = measure(8, 8, &pixels, specification);
        assert_eq!(result["hasMaterialViolation"], true);
        assert!(result["furniture"].as_f64().unwrap() > 0.15);
        assert!(result["accent"].as_f64().unwrap() < 1.0);
    }

    #[test]
    fn distinguishes_material_shift_from_luminance_change() {
        assert_eq!(
            material_difference([80.0, 128.0, 128.0], [120.0, 128.0, 128.0]),
            (0.0, None)
        );
        let (score, reason) = material_difference([80.0, 128.0, 128.0], [120.0, 133.0, 134.0]);
        assert!(score > 0.35);
        assert!(reason.unwrap().contains("warm brown"));
    }
}
