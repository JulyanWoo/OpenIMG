//! Tolerant edge agreement metrics matching OpenCV's `OpenCvStructuralEvidenceAnalyzer`.

use std::error::Error;

/// Weights for Borgefors 5-5 Euclidean distance transform approximation,
/// matching OpenCV's `DistanceTypes.L2, DistanceTransformMasks.Mask5`.
const W1: f32 = 1.0;
const W2: f32 = 1.4;
const W3: f32 = 2.1969;
const INF: f32 = 1e9;

#[derive(Debug, Clone, PartialEq, serde::Serialize)]
#[serde(rename_all = "camelCase")]
pub struct TolerantEdgeResult {
    pub precision: f64,
    pub recall: f64,
    pub f1: f64,
    pub mean_dist: f64,
    pub unexpected_edge_ratio: f64,
    pub missing_edge_ratio: f64,
    pub unexpected_edge_pixel_count: usize,
    pub missing_edge_pixel_count: usize,
    #[serde(skip_serializing)]
    pub unexpected_edge_map: Vec<u8>,
    #[serde(skip_serializing)]
    pub missing_edge_map: Vec<u8>,
}

/// Computes the Borgefors 5-5 distance transform on a binary edge map.
/// Edge pixels (> 0) receive distance 0.0, non-edge pixels receive distance to nearest edge.
pub fn distance_transform_5x5(edges: &[u8], width: usize, height: usize) -> Vec<f32> {
    let mut dist = vec![INF; width * height];

    // Seed edge pixels with 0.0
    for i in 0..dist.len() {
        if edges[i] > 0 {
            dist[i] = 0.0;
        }
    }

    // Forward pass
    for y in 0..height {
        let row_offset = y * width;
        for x in 0..width {
            let idx = row_offset + x;
            let current = dist[idx];
            if current == 0.0 {
                continue;
            }
            let mut d = current;

            if y >= 1 {
                let prev1 = (y - 1) * width;
                if x >= 1 {
                    d = d.min(dist[prev1 + x - 1] + W2);
                }
                d = d.min(dist[prev1 + x] + W1);
                if x + 1 < width {
                    d = d.min(dist[prev1 + x + 1] + W2);
                }
                if x >= 2 {
                    d = d.min(dist[prev1 + x - 2] + W3);
                }
                if x + 2 < width {
                    d = d.min(dist[prev1 + x + 2] + W3);
                }

                if y >= 2 {
                    let prev2 = (y - 2) * width;
                    if x >= 1 {
                        d = d.min(dist[prev2 + x - 1] + W3);
                    }
                    if x + 1 < width {
                        d = d.min(dist[prev2 + x + 1] + W3);
                    }
                }
            }

            if x >= 1 {
                d = d.min(dist[row_offset + x - 1] + W1);
            }

            dist[idx] = d;
        }
    }

    // Backward pass
    for y in (0..height).rev() {
        let row_offset = y * width;
        for x in (0..width).rev() {
            let idx = row_offset + x;
            let current = dist[idx];
            let mut d = current;

            if x + 1 < width {
                d = d.min(dist[row_offset + x + 1] + W1);
            }

            if y + 1 < height {
                let next1 = (y + 1) * width;
                if x >= 1 {
                    d = d.min(dist[next1 + x - 1] + W2);
                }
                d = d.min(dist[next1 + x] + W1);
                if x + 1 < width {
                    d = d.min(dist[next1 + x + 1] + W2);
                }
                if x >= 2 {
                    d = d.min(dist[next1 + x - 2] + W3);
                }
                if x + 2 < width {
                    d = d.min(dist[next1 + x + 2] + W3);
                }

                if y + 2 < height {
                    let next2 = (y + 2) * width;
                    if x >= 1 {
                        d = d.min(dist[next2 + x - 1] + W3);
                    }
                    if x + 1 < width {
                        d = d.min(dist[next2 + x + 1] + W3);
                    }
                }
            }

            dist[idx] = d;
        }
    }

    dist
}

/// Calculates tolerant edge agreement matching `OpenCvStructuralEvidenceAnalyzer.CalculateTolerantEdgeAgreement`.
pub fn calculate_tolerant_edge_agreement(
    edges_orig: &[u8],
    edges_rest: &[u8],
    width: usize,
    height: usize,
    tolerance: f64,
) -> Result<TolerantEdgeResult, Box<dyn Error>> {
    let pixels = width * height;
    if edges_orig.len() != pixels || edges_rest.len() != pixels {
        return Err("Edge map dimensions do not match width * height".into());
    }

    let count_orig = edges_orig.iter().filter(|&&p| p > 0).count();
    let count_rest = edges_rest.iter().filter(|&&p| p > 0).count();

    let mut unexpected_map = vec![0u8; pixels];
    let mut missing_map = vec![0u8; pixels];

    if count_orig == 0 && count_rest == 0 {
        return Ok(TolerantEdgeResult {
            precision: 1.0,
            recall: 1.0,
            f1: 1.0,
            mean_dist: 0.0,
            unexpected_edge_ratio: 0.0,
            missing_edge_ratio: 0.0,
            unexpected_edge_pixel_count: 0,
            missing_edge_pixel_count: 0,
            unexpected_edge_map: unexpected_map,
            missing_edge_map: missing_map,
        });
    }

    if count_orig == 0 && count_rest > 0 {
        unexpected_map.copy_from_slice(edges_rest);
        return Ok(TolerantEdgeResult {
            precision: 0.0,
            recall: 0.0,
            f1: 0.0,
            mean_dist: 100.0,
            unexpected_edge_ratio: 1.0,
            missing_edge_ratio: 0.0,
            unexpected_edge_pixel_count: count_rest,
            missing_edge_pixel_count: 0,
            unexpected_edge_map: unexpected_map,
            missing_edge_map: missing_map,
        });
    }

    if count_rest == 0 && count_orig > 0 {
        missing_map.copy_from_slice(edges_orig);
        return Ok(TolerantEdgeResult {
            precision: 0.0,
            recall: 0.0,
            f1: 0.0,
            mean_dist: 100.0,
            unexpected_edge_ratio: 0.0,
            missing_edge_ratio: 1.0,
            unexpected_edge_pixel_count: 0,
            missing_edge_pixel_count: count_orig,
            unexpected_edge_map: unexpected_map,
            missing_edge_map: missing_map,
        });
    }

    let dist_orig = distance_transform_5x5(edges_orig, width, height);
    let dist_rest = distance_transform_5x5(edges_rest, width, height);

    let mut matched_rest = 0usize;
    let mut unexpected_count = 0usize;
    let mut sum_dist_rest_to_orig = 0.0f64;

    let mut matched_orig = 0usize;
    let mut missing_count = 0usize;
    let mut sum_dist_orig_to_rest = 0.0f64;

    for i in 0..pixels {
        if edges_rest[i] > 0 {
            let d = dist_orig[i] as f64;
            sum_dist_rest_to_orig += d;
            if d <= tolerance {
                matched_rest += 1;
            } else {
                unexpected_count += 1;
                unexpected_map[i] = 255;
            }
        }

        if edges_orig[i] > 0 {
            let d = dist_rest[i] as f64;
            sum_dist_orig_to_rest += d;
            if d <= tolerance {
                matched_orig += 1;
            } else {
                missing_count += 1;
                missing_map[i] = 255;
            }
        }
    }

    let precision = if count_rest > 0 {
        matched_rest as f64 / count_rest as f64
    } else {
        1.0
    };
    let recall = if count_orig > 0 {
        matched_orig as f64 / count_orig as f64
    } else {
        1.0
    };
    let f1 = if precision + recall > 0.0 {
        2.0 * precision * recall / (precision + recall)
    } else {
        0.0
    };
    let mean_dist = ((sum_dist_rest_to_orig / count_rest as f64)
        + (sum_dist_orig_to_rest / count_orig as f64))
        / 2.0;
    let unexpected_edge_ratio = if count_rest > 0 {
        unexpected_count as f64 / count_rest as f64
    } else {
        0.0
    };
    let missing_edge_ratio = if count_orig > 0 {
        missing_count as f64 / count_orig as f64
    } else {
        0.0
    };

    Ok(TolerantEdgeResult {
        precision,
        recall,
        f1,
        mean_dist,
        unexpected_edge_ratio,
        missing_edge_ratio,
        unexpected_edge_pixel_count: unexpected_count,
        missing_edge_pixel_count: missing_count,
        unexpected_edge_map: unexpected_map,
        missing_edge_map: missing_map,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn distance_transform_7x7_matches_opencv_borgefors() {
        let mut edges = vec![0u8; 49];
        edges[3 * 7 + 3] = 255; // point at (3, 3)
        let dist = distance_transform_5x5(&edges, 7, 7);

        assert_eq!(dist[3 * 7 + 3], 0.0);
        assert!((dist[3 * 7 + 4] - 1.0).abs() < 1e-4);
        assert!((dist[2 * 7 + 4] - 1.4).abs() < 1e-4);
        assert!((dist[1 * 7 + 4] - 2.1969).abs() < 1e-4);
        assert!((dist[3 * 7 + 5] - 2.0).abs() < 1e-4);
        assert!((dist[2 * 7 + 5] - 2.1969).abs() < 1e-4);
        assert!((dist[1 * 7 + 5] - 2.8).abs() < 1e-4);
        assert!((dist[0 * 7 + 5] - 3.5969).abs() < 1e-4);
        assert!((dist[0 * 7 + 6] - 4.2).abs() < 1e-4);
    }

    #[test]
    fn identical_edges_yield_perfect_agreement() {
        let w = 20;
        let h = 20;
        let mut edges = vec![0u8; w * h];
        for x in 5..15 {
            edges[10 * w + x] = 255;
        }

        let res = calculate_tolerant_edge_agreement(&edges, &edges, w, h, 3.0).unwrap();
        assert_eq!(res.precision, 1.0);
        assert_eq!(res.recall, 1.0);
        assert_eq!(res.f1, 1.0);
        assert_eq!(res.mean_dist, 0.0);
        assert_eq!(res.unexpected_edge_pixel_count, 0);
        assert_eq!(res.missing_edge_pixel_count, 0);
        assert_eq!(res.unexpected_edge_ratio, 0.0);
        assert_eq!(res.missing_edge_ratio, 0.0);
    }

    #[test]
    fn shift_within_tolerance_is_fully_matched() {
        let w = 20;
        let h = 20;
        let mut orig = vec![0u8; w * h];
        let mut rest = vec![0u8; w * h];
        // orig at y=10, rest at y=11 (shift of 1 px, within tolerance 2.0)
        for x in 5..15 {
            orig[10 * w + x] = 255;
            rest[11 * w + x] = 255;
        }

        let res = calculate_tolerant_edge_agreement(&orig, &rest, w, h, 2.0).unwrap();
        assert_eq!(res.precision, 1.0);
        assert_eq!(res.recall, 1.0);
        assert_eq!(res.f1, 1.0);
        assert!((res.mean_dist - 1.0).abs() < 1e-5);
        assert_eq!(res.unexpected_edge_pixel_count, 0);
        assert_eq!(res.missing_edge_pixel_count, 0);
    }

    #[test]
    fn shift_outside_tolerance_fails_agreement() {
        let w = 20;
        let h = 20;
        let mut orig = vec![0u8; w * h];
        let mut rest = vec![0u8; w * h];
        // orig at y=5, rest at y=15 (distance = 10 px, well outside tolerance 3.0)
        for x in 5..15 {
            orig[5 * w + x] = 255;
            rest[15 * w + x] = 255;
        }

        let res = calculate_tolerant_edge_agreement(&orig, &rest, w, h, 3.0).unwrap();
        assert_eq!(res.precision, 0.0);
        assert_eq!(res.recall, 0.0);
        assert_eq!(res.f1, 0.0);
        assert_eq!(res.unexpected_edge_pixel_count, 10);
        assert_eq!(res.missing_edge_pixel_count, 10);
        assert_eq!(res.unexpected_edge_ratio, 1.0);
        assert_eq!(res.missing_edge_ratio, 1.0);
    }

    #[test]
    fn added_and_removed_edges() {
        let w = 20;
        let h = 20;
        let mut orig = vec![0u8; w * h];
        let mut rest = vec![0u8; w * h];
        // shared line at y=5
        for x in 5..15 {
            orig[5 * w + x] = 255;
            rest[5 * w + x] = 255;
        }
        // extra line in rest at y=15 (10 pixels added)
        for x in 5..15 {
            rest[15 * w + x] = 255;
        }

        let res = calculate_tolerant_edge_agreement(&orig, &rest, w, h, 3.0).unwrap();
        assert_eq!(res.recall, 1.0); // all orig matched
        assert_eq!(res.precision, 0.5); // 10 out of 20 matched
        assert_eq!(res.unexpected_edge_pixel_count, 10);
        assert_eq!(res.missing_edge_pixel_count, 0);
    }

    #[test]
    fn empty_edge_maps() {
        let w = 10;
        let h = 10;
        let empty = vec![0u8; w * h];
        let mut non_empty = vec![0u8; w * h];
        non_empty[5] = 255;

        // Both empty
        let res_both_empty =
            calculate_tolerant_edge_agreement(&empty, &empty, w, h, 3.0).unwrap();
        assert_eq!(res_both_empty.precision, 1.0);
        assert_eq!(res_both_empty.recall, 1.0);
        assert_eq!(res_both_empty.f1, 1.0);
        assert_eq!(res_both_empty.mean_dist, 0.0);

        // Orig empty, rest non-empty
        let res_orig_empty =
            calculate_tolerant_edge_agreement(&empty, &non_empty, w, h, 3.0).unwrap();
        assert_eq!(res_orig_empty.precision, 0.0);
        assert_eq!(res_orig_empty.recall, 0.0);
        assert_eq!(res_orig_empty.mean_dist, 100.0);
        assert_eq!(res_orig_empty.unexpected_edge_pixel_count, 1);

        // Rest empty, orig non-empty
        let res_rest_empty =
            calculate_tolerant_edge_agreement(&non_empty, &empty, w, h, 3.0).unwrap();
        assert_eq!(res_rest_empty.precision, 0.0);
        assert_eq!(res_rest_empty.recall, 0.0);
        assert_eq!(res_rest_empty.mean_dist, 100.0);
        assert_eq!(res_rest_empty.missing_edge_pixel_count, 1);
    }
}
