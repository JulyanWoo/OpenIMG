//! Unexpected edge cluster analysis matching OpenCV's `OpenCvStructuralEvidenceAnalyzer.AnalyzeUnexpectedEdgeClusters`.

use std::error::Error;

#[derive(Debug, Clone, PartialEq)]
pub struct ClusterAnalysisResult {
    pub cluster_count: usize,
    pub largest_pixels: usize,
    pub largest_ratio: f64,
    pub cluster_map: Vec<u8>,
}

#[derive(Debug, PartialEq, Eq)]
pub struct ComponentBounds {
    pub area: usize,
    pub left: usize,
    pub top: usize,
    pub width: usize,
    pub height: usize,
}

/// Analyzes unexpected edge clusters using 8-connectivity.
///
/// Excludes removable scene clutter if `removable_scene_mask` is provided.
/// Counts clusters with at least `min_cluster_pixels`.
pub fn analyze_unexpected_edge_clusters(
    unexpected_edge_map: &[u8],
    removable_scene_mask: Option<&[u8]>,
    total_restored_edges: usize,
    min_cluster_pixels: usize,
    width: usize,
    height: usize,
) -> Result<ClusterAnalysisResult, Box<dyn Error>> {
    let pixels = width * height;
    if unexpected_edge_map.len() != pixels {
        return Err("Unexpected edge map size does not match width * height".into());
    }
    if let Some(mask) = removable_scene_mask {
        if mask.len() != pixels {
            return Err("Removable scene mask size does not match width * height".into());
        }
    }

    // 1. Exclude removable scene clutter if mask has active pixels
    let has_removable = removable_scene_mask.is_some_and(|m| m.iter().any(|&p| p > 0));
    let mut filtered = vec![0u8; pixels];
    for i in 0..pixels {
        if unexpected_edge_map[i] > 0 {
            if has_removable && removable_scene_mask.unwrap()[i] > 0 {
                filtered[i] = 0;
            } else {
                filtered[i] = 255;
            }
        }
    }

    let (labels, components) = label_components(&filtered, width, height);

    // 3. Filter clusters by min_cluster_pixels
    let mut cluster_count = 0usize;
    let mut largest_pixels = 0usize;
    let mut is_meaningful = vec![false; components.len() + 1];

    for (index, component) in components.iter().enumerate() {
        let size = component.area;
        if size >= min_cluster_pixels {
            cluster_count += 1;
            is_meaningful[index + 1] = true;
            if size > largest_pixels {
                largest_pixels = size;
            }
        }
    }

    let mut cluster_map = vec![0u8; pixels];
    if cluster_count > 0 {
        for i in 0..pixels {
            let lbl = labels[i] as usize;
            if lbl > 0 && is_meaningful[lbl] {
                cluster_map[i] = 255;
            }
        }
    }

    let largest_ratio = if total_restored_edges > 0 {
        largest_pixels as f64 / total_restored_edges as f64
    } else {
        0.0
    };

    Ok(ClusterAnalysisResult {
        cluster_count,
        largest_pixels,
        largest_ratio,
        cluster_map,
    })
}

pub fn connected_bounds(plane: &[u8], width: usize, height: usize) -> Vec<ComponentBounds> {
    label_components(plane, width, height).1
}

fn label_components(plane: &[u8], width: usize, height: usize) -> (Vec<u32>, Vec<ComponentBounds>) {
    let mut labels = vec![0; plane.len()];
    let mut components = Vec::new();
    let mut stack = Vec::new();
    // Each 2x2 block belongs to at most one foreground label in 8-connectivity.
    // Scan blocks in the same order as OpenCV's default 8-connected labeler.
    for block_y in (0..height).step_by(2) {
        for block_x in (0..width).step_by(2) {
            let start = (block_y..(block_y + 2).min(height))
                .flat_map(|y| (block_x..(block_x + 2).min(width)).map(move |x| (x, y)))
                .find(|&(x, y)| {
                    let index = y * width + x;
                    plane[index] != 0 && labels[index] == 0
                });
            let Some((x, y)) = start else { continue };
            let label = (components.len() + 1) as u32;
            let (mut left, mut top, mut right, mut bottom) = (x, y, x, y);
            let mut area = 0;
            labels[y * width + x] = label;
            stack.push((x, y));
            while let Some((x, y)) = stack.pop() {
                area += 1;
                left = left.min(x);
                top = top.min(y);
                right = right.max(x);
                bottom = bottom.max(y);
                for ny in y.saturating_sub(1)..=(y + 1).min(height - 1) {
                    for nx in x.saturating_sub(1)..=(x + 1).min(width - 1) {
                        let index = ny * width + nx;
                        if plane[index] != 0 && labels[index] == 0 {
                            labels[index] = label;
                            stack.push((nx, ny));
                        }
                    }
                }
            }
            components.push(ComponentBounds {
                area,
                left,
                top,
                width: right - left + 1,
                height: bottom - top + 1,
            });
        }
    }
    (labels, components)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn bounds_keep_block_order_when_components_start_on_different_rows() {
        let mut mask = [0; 15];
        mask[4] = 255;
        mask[5] = 255;
        mask[11] = 255;
        assert_eq!(
            connected_bounds(&mask, 5, 3),
            vec![
                ComponentBounds {
                    area: 2,
                    left: 0,
                    top: 1,
                    width: 2,
                    height: 2
                },
                ComponentBounds {
                    area: 1,
                    left: 4,
                    top: 0,
                    width: 1,
                    height: 1
                },
            ]
        );
    }

    #[test]
    fn connects_diagonal_pixels_under_eight_connectivity() {
        let w = 10;
        let h = 10;
        let mut map = vec![0u8; w * h];
        // 5 diagonal pixels from (0,0) to (4,4)
        for i in 0..5 {
            map[i * w + i] = 255;
        }

        let res = analyze_unexpected_edge_clusters(&map, None, 10, 5, w, h).unwrap();
        assert_eq!(res.cluster_count, 1);
        assert_eq!(res.largest_pixels, 5);
        assert!((res.largest_ratio - 0.5).abs() < 1e-5);
    }

    #[test]
    fn respects_min_cluster_pixels_threshold() {
        let w = 10;
        let h = 10;
        let mut map = vec![0u8; w * h];
        // cluster of 4 pixels
        for i in 0..4 {
            map[i * w + 0] = 255;
        }
        // cluster of 6 pixels
        for i in 0..6 {
            map[i * w + 5] = 255;
        }

        // minCluster = 5 -> only the 6-pixel cluster qualifies
        let res = analyze_unexpected_edge_clusters(&map, None, 10, 5, w, h).unwrap();
        assert_eq!(res.cluster_count, 1);
        assert_eq!(res.largest_pixels, 6);
        assert_eq!(res.largest_ratio, 0.6);

        // minCluster = 7 -> neither qualifies
        let res_none = analyze_unexpected_edge_clusters(&map, None, 10, 7, w, h).unwrap();
        assert_eq!(res_none.cluster_count, 0);
        assert_eq!(res_none.largest_pixels, 0);
        assert_eq!(res_none.largest_ratio, 0.0);
    }

    #[test]
    fn excludes_pixels_inside_removable_scene_mask() {
        let w = 10;
        let h = 10;
        let mut map = vec![0u8; w * h];
        let mut removable = vec![0u8; w * h];

        // 6 unexpected pixels in a line
        for i in 0..6 {
            map[i * w + 2] = 255;
        }
        // removable mask covers 3 of those pixels (leaving only 3)
        for i in 0..3 {
            removable[i * w + 2] = 255;
        }

        // With minCluster = 5: the remaining 3 pixels do not reach threshold
        let res = analyze_unexpected_edge_clusters(&map, Some(&removable), 10, 5, w, h).unwrap();
        assert_eq!(res.cluster_count, 0);
        assert_eq!(res.largest_pixels, 0);

        // Without removable mask: all 6 pixels are counted
        let res_no_mask = analyze_unexpected_edge_clusters(&map, None, 10, 5, w, h).unwrap();
        assert_eq!(res_no_mask.cluster_count, 1);
        assert_eq!(res_no_mask.largest_pixels, 6);
    }
}
