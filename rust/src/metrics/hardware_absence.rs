use serde_json::{Value, json};

use super::{clusters::connected_bounds, masks::rectangular_filter};

pub fn measure(width: usize, height: usize, data: &[u8]) -> Value {
    let (original, candidate) = data.split_at(width * height);
    let restored_edges = candidate.iter().filter(|&&pixel| pixel != 0).count();
    if restored_edges < 20 {
        return json!({"edgeRatio": 0.0, "largestCluster": 0, "isElongated": false, "violated": false});
    }
    let dilated = rectangular_filter(original, width, height, 1, u8::max, 0);
    let unexpected: Vec<_> = candidate
        .iter()
        .zip(dilated)
        .map(|(&after, before)| after.saturating_sub(before))
        .collect();
    let edge_ratio =
        unexpected.iter().filter(|&&pixel| pixel != 0).count() as f64 / restored_edges as f64;
    let bounds = connected_bounds(&unexpected, width, height);
    let largest = bounds
        .iter()
        .reduce(|best, next| if next.area > best.area { next } else { best });
    let largest_cluster = largest.map_or(0, |region| region.area);
    let elongated = largest.is_some_and(|region| {
        region.width.max(region.height) >= 2 * region.width.min(region.height)
    });
    json!({"edgeRatio": edge_ratio, "largestCluster": largest_cluster, "isElongated": elongated,
        "violated": edge_ratio > 0.25 && largest_cluster > 30 && elongated})
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn flags_new_elongated_edges_but_excludes_a_one_pixel_displacement() {
        let pixels = 40 * 4;
        let mut data = vec![0; pixels * 2];
        let candidate = pixels + 2 * 40;
        data[candidate..candidate + 35].fill(255);
        let new_hardware = measure(40, 4, &data);
        assert_eq!(new_hardware["largestCluster"], 35);
        assert_eq!(new_hardware["violated"], true);
        data[40..75].fill(255);
        assert_eq!(measure(40, 4, &data)["violated"], false);
    }
}
