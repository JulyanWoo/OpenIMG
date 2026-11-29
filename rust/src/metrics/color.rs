//! Global color metrics matching OpenCV's `OpenCvPhotometricMetrics.CalculateColorMetrics`.

use std::error::Error;

#[derive(Debug, Clone, PartialEq)]
pub struct GlobalColorResult {
    pub raw_color_difference: f64,
    pub normalized_color_distribution_difference: f64,
}

/// Computes raw color difference and normalized spatial color distribution difference
/// from aligned L*a*b* image planes.
pub fn calculate_color_metrics(
    orig_l: &[u8],
    orig_a: &[u8],
    orig_b: &[u8],
    aligned_l: &[u8],
    aligned_a: &[u8],
    aligned_b: &[u8],
) -> Result<GlobalColorResult, Box<dyn Error>> {
    let n = orig_l.len();
    if orig_a.len() != n
        || orig_b.len() != n
        || aligned_l.len() != n
        || aligned_a.len() != n
        || aligned_b.len() != n
    {
        return Err("Color plane dimensions must all match".into());
    }
    if n == 0 {
        return Ok(GlobalColorResult {
            raw_color_difference: 0.0,
            normalized_color_distribution_difference: 0.0,
        });
    }

    let n_f64 = n as f64;

    // Calculate means for each channel
    let sum_orig_l: u64 = orig_l.iter().map(|&x| x as u64).sum();
    let sum_orig_a: u64 = orig_a.iter().map(|&x| x as u64).sum();
    let sum_orig_b: u64 = orig_b.iter().map(|&x| x as u64).sum();

    let sum_aligned_l: u64 = aligned_l.iter().map(|&x| x as u64).sum();
    let sum_aligned_a: u64 = aligned_a.iter().map(|&x| x as u64).sum();
    let sum_aligned_b: u64 = aligned_b.iter().map(|&x| x as u64).sum();

    let mean1_l = sum_orig_l as f64 / n_f64;
    let mean1_a = sum_orig_a as f64 / n_f64;
    let mean1_b = sum_orig_b as f64 / n_f64;

    let mean2_l = sum_aligned_l as f64 / n_f64;
    let mean2_a = sum_aligned_a as f64 / n_f64;
    let mean2_b = sum_aligned_b as f64 / n_f64;

    // Raw color difference: Euclidean distance of means normalized by 255
    let dl = (mean1_l - mean2_l) / 255.0;
    let da = (mean1_a - mean2_a) / 255.0;
    let db = (mean1_b - mean2_b) / 255.0;
    let raw_color_difference = (dl * dl + da * da + db * db).sqrt();

    // Normalized color difference: subtract global shift and compute mean absolute difference
    let shift_l = mean2_l - mean1_l;
    let shift_a = mean2_a - mean1_a;
    let shift_b = mean2_b - mean1_b;

    let mut sum_diff_l = 0.0f64;
    let mut sum_diff_a = 0.0f64;
    let mut sum_diff_b = 0.0f64;

    for i in 0..n {
        let shifted_l = (aligned_l[i] as f64 - shift_l).round().clamp(0.0, 255.0) as u8;
        let shifted_a = (aligned_a[i] as f64 - shift_a).round().clamp(0.0, 255.0) as u8;
        let shifted_b = (aligned_b[i] as f64 - shift_b).round().clamp(0.0, 255.0) as u8;

        sum_diff_l += (orig_l[i] as f64 - shifted_l as f64).abs();
        sum_diff_a += (orig_a[i] as f64 - shifted_a as f64).abs();
        sum_diff_b += (orig_b[i] as f64 - shifted_b as f64).abs();
    }

    let diff_mean_l = sum_diff_l / n_f64;
    let diff_mean_a = sum_diff_a / n_f64;
    let diff_mean_b = sum_diff_b / n_f64;

    let normalized_color_distribution_difference =
        (diff_mean_l + diff_mean_a + diff_mean_b) / (3.0 * 255.0);

    Ok(GlobalColorResult {
        raw_color_difference,
        normalized_color_distribution_difference,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn identical_planes_yield_zero_differences() {
        let l = vec![128u8; 100];
        let a = vec![128u8; 100];
        let b = vec![128u8; 100];

        let res = calculate_color_metrics(&l, &a, &b, &l, &a, &b).unwrap();
        assert_eq!(res.raw_color_difference, 0.0);
        assert_eq!(res.normalized_color_distribution_difference, 0.0);
    }

    #[test]
    fn uniform_luminance_shift_preserves_zero_normalized_difference() {
        let l1 = vec![100u8; 100];
        let a1 = vec![128u8; 100];
        let b1 = vec![128u8; 100];

        // Shift L by +20 uniformly
        let l2 = vec![120u8; 100];
        let a2 = vec![128u8; 100];
        let b2 = vec![128u8; 100];

        let res = calculate_color_metrics(&l1, &a1, &b1, &l2, &a2, &b2).unwrap();
        // raw diff: 20 / 255 = 0.07843137...
        assert!((res.raw_color_difference - 20.0 / 255.0).abs() < 1e-6);
        // normalized distribution subtracts the uniform shift, so norm diff = 0
        assert!(res.normalized_color_distribution_difference < 1e-6);
    }

    #[test]
    fn spatial_chrominance_change_produces_normalized_difference() {
        let l1 = vec![128u8; 100];
        let a1 = vec![128u8; 100];
        let b1 = vec![128u8; 100];
        let mut a2 = a1.clone();

        // Alter half the pixels in channel a
        for i in 0..50 {
            a2[i] = 160;
        }

        let res = calculate_color_metrics(&l1, &a1, &b1, &l1, &a2, &b1).unwrap();
        assert!(res.raw_color_difference > 0.0);
        assert!(res.normalized_color_distribution_difference > 0.0);
    }
}
