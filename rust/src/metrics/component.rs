use std::error::Error;

use serde_json::{Value, json};

use super::{clusters, color, edges, ssim};

pub fn measure(
    width: usize,
    height: usize,
    planes: &[u8],
    tolerance: f64,
    min_cluster_pixels: usize,
) -> Result<Value, Box<dyn Error>> {
    let pixels = width * height;
    if pixels == 0 || planes.len() != pixels * 11 {
        return Err("Invalid component measurement dimensions".into());
    }
    let planes: Vec<_> = planes.chunks_exact(pixels).collect();
    let [
        gray_before,
        gray_after,
        edges_before,
        edges_after,
        interior,
        l_before,
        a_before,
        b_before,
        l_after,
        a_after,
        b_after,
    ] = planes.as_slice()
    else {
        return Err("Invalid component measurement planes".into());
    };
    let ssim = ssim::calculate_ssim_pair(gray_before, gray_after, width, height, None)?;
    let mut edges = edges::calculate_tolerant_edge_agreement(
        edges_before,
        edges_after,
        width,
        height,
        tolerance,
    )?;
    for (edge, mask) in edges.unexpected_edge_map.iter_mut().zip(*interior) {
        *edge &= mask;
    }
    let restored_edge_count = edges_after.iter().filter(|&&edge| edge != 0).count();
    let clusters = clusters::analyze_unexpected_edge_clusters(
        &edges.unexpected_edge_map,
        None,
        restored_edge_count,
        min_cluster_pixels,
        width,
        height,
    )?;
    let color =
        color::calculate_color_metrics(l_before, a_before, b_before, l_after, a_after, b_after)?;
    let scale = 1.0 / pixels as f64;
    let mean = |channel: &[u8]| channel.iter().copied().map(u64::from).sum::<u64>() as f64 * scale;
    let (a_before, b_before) = (mean(a_before), mean(b_before));
    let (a_after, b_after) = (mean(a_after), mean(b_after));
    let da = a_after - a_before;
    let db = b_after - b_before;
    let chroma_before = (a_before * a_before + b_before * b_before).sqrt();
    let chroma_after = (a_after * a_after + b_after * b_after).sqrt();

    Ok(json!({
        "structuralSimilarity": ssim.global,
        "edgePrecision": edges.precision,
        "edgeRecall": edges.recall,
        "edgeF1": edges.f1,
        "unexpectedEdgeRatio": edges.unexpected_edge_ratio,
        "missingEdgeRatio": edges.missing_edge_ratio,
        "meanEdgeDistance": edges.mean_dist,
        "clusterCount": clusters.cluster_count,
        "largestClusterPixels": clusters.largest_pixels,
        "largestClusterRatio": clusters.largest_ratio,
        "normalizedColorDifference": color.normalized_color_distribution_difference,
        "luminanceDelta": (mean(l_after) - mean(l_before)).abs(),
        "chromaDelta": (chroma_after - chroma_before).abs(),
        "chromaticDistance": (da * da + db * db).sqrt(),
    }))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn counts_clusters_only_inside_the_component_interior() {
        let pixels = 64;
        let mut planes = vec![0; pixels * 11];
        planes[pixels * 3..pixels * 4].fill(255);
        planes[pixels * 4..pixels * 4 + 8].fill(255);
        let report = measure(8, 8, &planes, 1.0, 4).unwrap();
        assert_eq!(report["structuralSimilarity"], 1.0);
        assert_eq!(report["clusterCount"], 1);
        assert_eq!(report["largestClusterPixels"], 8);
        assert_eq!(report["largestClusterRatio"], 0.125);
    }
}
