use serde::Deserialize;

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct MaskRegions {
    furniture: Vec<Region>,
    scene: Vec<SceneRegion>,
}

#[derive(Deserialize)]
pub(super) struct Region {
    x: f64,
    y: f64,
    width: f64,
    height: f64,
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn applies_boundary_and_scene_precedence() {
        let input = r#"{
            "furniture":[{"x":0.25,"y":0.25,"width":0.25,"height":0.25}],
            "scene":[
                {"region":{"x":0.25,"y":0.25,"width":0.0625,"height":0.0625},"id":"box","description":"", "confidence":1,"reflectionOnGlass":false,"overlapsFurniture":false,"occludesFurniture":false,"unclearOwnership":false,"removable":true,"permanent":false},
                {"region":{"x":0.875,"y":0.875,"width":0.0625,"height":0.0625},"id":"bag","description":"", "confidence":1,"reflectionOnGlass":false,"overlapsFurniture":false,"occludesFurniture":false,"unclearOwnership":false,"removable":true,"permanent":false}
            ]
        }"#;
        let masks = build(32, 32, &[0; 1024], serde_json::from_str(input).unwrap());
        assert_eq!(masks[0][4 * 32 + 4], 255);
        assert_eq!(masks[4][4 * 32 + 4], 255);
        assert_eq!(masks[4][12 * 32 + 12], 0);
        assert_eq!(masks[3][8 * 32 + 8], 255);
        assert_eq!(masks[2][8 * 32 + 8], 0);
        assert_eq!(masks[1][28 * 32 + 28], 255);
        assert_eq!(masks[2][28 * 32 + 28], 255);
    }

    #[test]
    fn classifies_changes_on_either_side_of_the_luminance_threshold() {
        let before = [0; 9];
        let after = [35, 35, 35, 36, 36, 36, 0, 0, 255];
        let mut planes = before.to_vec();
        planes.extend(after);
        planes.extend([0, 255, 0, 0, 0, 0]);
        let [changed, edge, interior, outside] = build_changes(3, 1, &planes, 0);
        assert_eq!(changed, [0, 255, 255]);
        assert_eq!(edge, [0, 255, 0]);
        assert_eq!(interior, [0, 0, 255]);
        assert_eq!(outside, [255, 0, 255]);
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct SceneRegion {
    region: Region,
    id: Option<String>,
    description: Option<String>,
    confidence: f64,
    reflection_on_glass: bool,
    overlaps_furniture: bool,
    occludes_furniture: bool,
    unclear_ownership: bool,
    removable: bool,
    permanent: bool,
}

pub(super) struct PixelRegion {
    pub left: usize,
    pub top: usize,
    pub right: usize,
    pub bottom: usize,
}

impl Region {
    pub(super) fn pixels(&self, width: usize, height: usize) -> PixelRegion {
        let left = ((self.x * width as f64) as usize).min(width - 1);
        let top = ((self.y * height as f64) as usize).min(height - 1);
        let w = ((self.width * width as f64) as usize).clamp(1, width - left);
        let h = ((self.height * height as f64) as usize).clamp(1, height - top);
        PixelRegion {
            left,
            top,
            right: left + w,
            bottom: top + h,
        }
    }
}

impl PixelRegion {
    fn paint(&self, plane: &mut [u8], width: usize) {
        for y in self.top..self.bottom {
            plane[y * width + self.left..y * width + self.right].fill(255);
        }
    }

    fn overlaps(&self, plane: &[u8], width: usize) -> bool {
        (self.top..self.bottom)
            .any(|y| plane[y * width + self.left..y * width + self.right].contains(&255))
    }
}

pub fn build(width: usize, height: usize, gray: &[u8], regions: MaskRegions) -> [Vec<u8>; 5] {
    let pixels = width * height;
    let mut furniture = vec![0; pixels];
    let mut uncertain = vec![0; pixels];
    let mut removable = vec![0; pixels];
    for region in &regions.furniture {
        region.pixels(width, height).paint(&mut furniture, width);
    }
    if !regions.scene.is_empty() {
        let (initial_outer, initial_inner) = morphology(&furniture, width, height);
        for scene in regions.scene {
            let region = scene.region.pixels(width, height);
            let overlap = !scene.reflection_on_glass
                && (scene.overlaps_furniture || region.overlaps(&furniture, width));
            let boundary = (region.top..region.bottom).any(|y| {
                (region.left..region.right).any(|x| {
                    let i = y * width + x;
                    initial_outer[i] != initial_inner[i]
                })
            });
            let id = scene.id.as_deref().unwrap_or_default();
            let description = scene.description.as_deref().unwrap_or_default();
            let text = format!("{id} {description}").to_lowercase();
            const FURNITURE_TERMS: [&str; 23] = [
                "appliance",
                "microwave",
                "oven",
                "stove",
                "range",
                "cooktop",
                "dishwasher",
                "sink",
                "faucet",
                "tap",
                "fridge",
                "refrigerator",
                "hood",
                "handle",
                "knob",
                "pull",
                "hinge",
                "hardware",
                "trim",
                "moulding",
                "molding",
                "decoration",
                "attached",
            ];
            let feature = FURNITURE_TERMS.iter().any(|term| text.contains(term))
                || text.contains("integrated")
                || text.contains("built-in");
            if scene.confidence < 0.85
                || overlap
                || boundary
                || feature
                || scene.occludes_furniture
                || scene.unclear_ownership
                || (id.trim().is_empty() && description.trim().is_empty())
            {
                region.paint(&mut uncertain, width);
                region.paint(&mut furniture, width);
            } else if scene.removable {
                region.paint(&mut removable, width);
            } else if !scene.permanent {
                region.paint(&mut furniture, width);
            }
        }
    }
    if !furniture.contains(&255) {
        let threshold = super::silhouette::otsu_threshold(gray);
        for (pixel, &gray) in furniture.iter_mut().zip(gray) {
            *pixel = if gray > threshold { 255 } else { 0 };
        }
    }
    let (outer, inner) = morphology(&furniture, width, height);
    let scene: Vec<_> = outer.iter().map(|pixel| !pixel).collect();
    let boundary = outer
        .iter()
        .zip(inner)
        .map(|(&out, inside)| out - inside)
        .collect();
    for (pixel, &outside) in removable.iter_mut().zip(&scene) {
        *pixel &= outside;
    }
    [outer, scene, removable, uncertain, boundary]
}

fn morphology(plane: &[u8], width: usize, height: usize) -> (Vec<u8>, Vec<u8>) {
    (
        rectangular_filter(plane, width, height, 4, u8::max, 0),
        rectangular_filter(plane, width, height, 2, u8::min, 255),
    )
}

pub fn build_changes(width: usize, height: usize, planes: &[u8], radius: usize) -> [Vec<u8>; 4] {
    let pixels = width * height;
    let (before, rest) = planes.split_at(pixels * 3);
    let (after, edges) = rest.split_at(pixels * 3);
    let (coarse, medium) = edges.split_at(pixels);
    let all_edges: Vec<_> = coarse.iter().zip(medium).map(|(a, b)| a | b).collect();
    let dilated = rectangular_filter(&all_edges, width, height, radius, u8::max, 0);
    let changed: Vec<_> = before
        .chunks_exact(3)
        .zip(after.chunks_exact(3))
        .map(|(before, after)| {
            let b = u32::from(before[0].abs_diff(after[0]));
            let g = u32::from(before[1].abs_diff(after[1]));
            let r = u32::from(before[2].abs_diff(after[2]));
            // Match OpenCV's fixed-point BGR-to-gray rounding before thresholding.
            let gray = (3735 * b + 19235 * g + 9798 * r + (1 << 14)) >> 15;
            if gray > 35 { 255 } else { 0 }
        })
        .collect();
    let outside: Vec<_> = dilated.iter().map(|pixel| !pixel).collect();
    let edge_aligned = changed
        .iter()
        .zip(dilated)
        .map(|(&change, edge)| change & edge)
        .collect();
    let interior = changed
        .iter()
        .zip(&outside)
        .map(|(change, edge)| change & edge)
        .collect();
    [changed, edge_aligned, interior, outside]
}

pub(super) fn rectangular_filter(
    plane: &[u8],
    width: usize,
    height: usize,
    radius: usize,
    combine: fn(u8, u8) -> u8,
    neutral: u8,
) -> Vec<u8> {
    let mut horizontal = vec![0; plane.len()];
    let mut result = vec![0; plane.len()];
    for y in 0..height {
        let row = y * width;
        for x in 0..width {
            let start = row + x.saturating_sub(radius);
            let end = row + (x + radius + 1).min(width);
            horizontal[row + x] = plane[start..end].iter().copied().fold(neutral, combine);
        }
    }
    for y in 0..height {
        for x in 0..width {
            result[y * width + x] = (y.saturating_sub(radius)..(y + radius + 1).min(height))
                .map(|row| horizontal[row * width + x])
                .fold(neutral, combine);
        }
    }
    result
}
