//! Photographic quality analysis matching `OpenCvQualityAnalyzer` from OpenIMG.Application.

use std::error::Error;

#[derive(Debug, Clone, PartialEq, serde::Serialize)]
#[serde(rename_all = "camelCase")]
pub struct LocalImageQualityAssessment {
    pub sharpness_score: f64,
    pub sharpness_level: &'static str,
    pub contrast_score: f64,
    pub contrast_level: &'static str,
    pub exposure_mean: f64,
    pub exposure_issue: &'static str,
    pub haze_score: f64,
    pub haze_level: &'static str,
    pub color_cast_delta: f64,
    pub color_cast_detected: bool,
    pub dynamic_range_span: f64,
    pub dynamic_range_level: &'static str,
    pub noise_score: f64,
    pub noise_level: &'static str,
}

impl LocalImageQualityAssessment {
    pub fn has_measurable_defects(&self) -> bool {
        matches!(self.sharpness_level, "VeryLow" | "Low")
            || self.contrast_level == "Low"
            || matches!(self.haze_level, "Moderate" | "High")
            || self.exposure_issue != "None"
            || self.color_cast_detected
    }
}

// ======================================================================
// Rounding helper matching C# Math.Round (MidpointRounding.ToEven)
// ======================================================================

#[inline(always)]
pub fn round_to_even(val: f64, decimals: u32) -> f64 {
    let factor = 10f64.powi(decimals as i32);
    let shifted = val * factor;
    let floor = shifted.floor();
    let diff = shifted - floor;
    let rounded = if (diff - 0.5).abs() < 1e-10 {
        if (floor as i64) % 2 == 0 {
            floor
        } else {
            floor + 1.0
        }
    } else {
        shifted.round()
    };
    rounded / factor
}

// ======================================================================
// ETAPA 1: Exposición, Contraste y Rango Dinámico
// ======================================================================

/// Calculates exposure mean and issue matching OpenCV's `Cv2.MeanStdDev`.
pub fn calculate_exposure(gray: &[u8]) -> (f64, &'static str) {
    if gray.is_empty() {
        return (0.0, "Underexposed");
    }
    let sum: u64 = gray.iter().map(|&x| x as u64).sum();
    let mean = sum as f64 / gray.len() as f64;
    let exposure_mean = round_to_even(mean, 2);
    let issue = if exposure_mean < 75.0 {
        "Underexposed"
    } else if exposure_mean > 180.0 {
        "Overexposed"
    } else {
        "None"
    };
    (exposure_mean, issue)
}

/// Calculates contrast score (population standard deviation of luminance)
/// matching OpenCV's `Cv2.MeanStdDev`.
pub fn calculate_contrast(gray: &[u8]) -> (f64, &'static str) {
    if gray.is_empty() {
        return (0.0, "Low");
    }
    let n = gray.len() as f64;
    let sum: f64 = gray.iter().map(|&x| x as f64).sum();
    let mean = sum / n;
    let var: f64 = gray
        .iter()
        .map(|&x| {
            let diff = x as f64 - mean;
            diff * diff
        })
        .sum::<f64>()
        / n;
    let std = var.sqrt();
    let contrast_score = round_to_even(std, 2);
    let level = if contrast_score < 45.0 {
        "Low"
    } else if contrast_score < 68.0 {
        "Moderate"
    } else {
        "Good"
    };
    (contrast_score, level)
}

/// Calculates dynamic range span (1st to 99th percentile luminance span)
/// matching OpenCV's `CalculateDynamicRange`.
pub fn calculate_dynamic_range(gray: &[u8]) -> (f64, &'static str) {
    if gray.is_empty() {
        return (0.0, "Low");
    }
    let mut hist = [0usize; 256];
    for &val in gray {
        hist[val as usize] += 1;
    }

    let total = gray.len() as f64;
    let p1 = total * 0.01;
    let p99 = total * 0.99;

    let mut accum = 0.0;
    let mut low_val = 0usize;
    let mut high_val = 255usize;
    let mut found_low = false;

    for (i, &count) in hist.iter().enumerate() {
        accum += count as f64;
        if !found_low && accum >= p1 {
            low_val = i;
            found_low = true;
        }
        if accum >= p99 {
            high_val = i;
            break;
        }
    }

    let span = if high_val >= low_val {
        (high_val - low_val) as f64
    } else {
        0.0
    };
    let dynamic_range_span = round_to_even(span, 2);
    let level = if dynamic_range_span < 160.0 {
        "Low"
    } else if dynamic_range_span < 220.0 {
        "Moderate"
    } else {
        "High"
    };
    (dynamic_range_span, level)
}

// ======================================================================
// ETAPA 2: Nitidez y Ruido
// ======================================================================

/// Calculates sharpness score (Laplacian variance) matching OpenCV's
/// `Cv2.Laplacian(gray, lap, MatType.CV_64F)` with default aperture 3x3 and BORDER_REFLECT_101.
pub fn calculate_sharpness(
    gray: &[u8],
    width: usize,
    height: usize,
) -> Result<(f64, &'static str), Box<dyn Error>> {
    let pixels = width * height;
    if gray.len() != pixels {
        return Err("Gray plane size does not match width * height".into());
    }
    if width < 2 || height < 2 {
        return Ok((0.0, "VeryLow"));
    }

    // Helper for BORDER_REFLECT_101 coordinate mapping
    #[inline(always)]
    fn reflect_101(idx: isize, max: isize) -> usize {
        if idx < 0 {
            (-idx) as usize
        } else if idx >= max {
            (2 * max - 2 - idx) as usize
        } else {
            idx as usize
        }
    }

    let w = width as isize;
    let h = height as isize;

    // Laplacian kernel: [0, 1, 0; 1, -4, 1; 0, 1, 0]
    let mut sum_lap = 0.0f64;
    let mut sum_sq_lap = 0.0f64;
    let n = pixels as f64;

    for y in 0..height {
        let y_isize = y as isize;
        let y_up = reflect_101(y_isize - 1, h) * width;
        let y_cur = y * width;
        let y_down = reflect_101(y_isize + 1, h) * width;

        for x in 0..width {
            let x_isize = x as isize;
            let x_left = reflect_101(x_isize - 1, w);
            let x_right = reflect_101(x_isize + 1, w);

            let center = gray[y_cur + x] as f64;
            let up = gray[y_up + x] as f64;
            let down = gray[y_down + x] as f64;
            let left = gray[y_cur + x_left] as f64;
            let right = gray[y_cur + x_right] as f64;

            let lap = up + down + left + right - 4.0 * center;
            sum_lap += lap;
            sum_sq_lap += lap * lap;
        }
    }

    let mean_lap = sum_lap / n;
    let var_lap = (sum_sq_lap / n) - (mean_lap * mean_lap);
    let var_lap = var_lap.max(0.0);
    let sharpness_score = round_to_even(var_lap, 2);

    let level = if sharpness_score < 180.0 {
        "VeryLow"
    } else if sharpness_score < 500.0 {
        "Low"
    } else if sharpness_score < 1400.0 {
        "Moderate"
    } else {
        "Good"
    };

    Ok((sharpness_score, level))
}

/// Calculates noise estimate (3x3 median blur high-frequency residual std dev)
/// matching OpenCV's `Cv2.MedianBlur(gray, med, 3)` + `Cv2.Absdiff` + `Cv2.MeanStdDev`.
pub fn calculate_noise(
    gray: &[u8],
    width: usize,
    height: usize,
) -> Result<(f64, &'static str), Box<dyn Error>> {
    let pixels = width * height;
    if gray.len() != pixels {
        return Err("Gray plane size does not match width * height".into());
    }
    if width < 2 || height < 2 {
        return Ok((0.0, "Low"));
    }

    let w = width as isize;
    let h = height as isize;

    // Helper for BORDER_REPLICATE coordinate clamping used by OpenCV medianBlur
    #[inline(always)]
    fn clamp(idx: isize, max: isize) -> usize {
        idx.clamp(0, max - 1) as usize
    }

    let mut sum_res = 0.0f64;
    let mut sum_sq_res = 0.0f64;
    let n = pixels as f64;

    for y in 0..height {
        let y_isize = y as isize;
        let y_up = clamp(y_isize - 1, h) * width;
        let y_cur = y * width;
        let y_down = clamp(y_isize + 1, h) * width;

        for x in 0..width {
            let x_isize = x as isize;
            let x_left = clamp(x_isize - 1, w);
            let x_right = clamp(x_isize + 1, w);

            let mut window = [
                gray[y_up + x_left],
                gray[y_up + x],
                gray[y_up + x_right],
                gray[y_cur + x_left],
                gray[y_cur + x],
                gray[y_cur + x_right],
                gray[y_down + x_left],
                gray[y_down + x],
                gray[y_down + x_right],
            ];
            // Sort window to find median at index 4
            window.sort_unstable();
            let median = window[4] as f64;
            let orig = gray[y_cur + x] as f64;
            let res = (orig - median).abs();

            sum_res += res;
            sum_sq_res += res * res;
        }
    }

    let mean_res = sum_res / n;
    let var_res = (sum_sq_res / n) - (mean_res * mean_res);
    let std_res = var_res.max(0.0).sqrt();
    let noise_score = round_to_even(std_res, 2);

    let level = if noise_score < 2.5 {
        "Low"
    } else if noise_score < 5.5 {
        "Moderate"
    } else {
        "High"
    };

    Ok((noise_score, level))
}

// ======================================================================
// ETAPA 3: Neblina y Dominante de Color
// ======================================================================

/// Calculates color cast delta (CIELAB distance from neutral 128, 128)
/// matching OpenCV's `OpenCvQualityAnalyzer`.
pub fn calculate_color_cast(lab_a: &[u8], lab_b: &[u8]) -> (f64, bool) {
    if lab_a.is_empty() || lab_a.len() != lab_b.len() {
        return (0.0, false);
    }
    let n = lab_a.len() as f64;
    let sum_a: u64 = lab_a.iter().map(|&x| x as u64).sum();
    let sum_b: u64 = lab_b.iter().map(|&x| x as u64).sum();

    let mean_a = sum_a as f64 / n;
    let mean_b = sum_b as f64 / n;

    let d_lab_a = mean_a - 128.0;
    let d_lab_b = mean_b - 128.0;
    let delta = (d_lab_a * d_lab_a + d_lab_b * d_lab_b).sqrt();
    let color_cast_delta = round_to_even(delta, 2);
    let color_cast_detected = color_cast_delta > 14.0;

    (color_cast_delta, color_cast_detected)
}

/// Calculates dark channel veil (haze metric) from the un-eroded dark channel
/// (min of B, G, R) eroded with a 15x15 rectangular structuring element.
///
/// Matches OpenCV's `CalculateDarkChannelVeil`.
pub fn calculate_dark_channel_veil(
    dark_channel: &[u8],
    width: usize,
    height: usize,
) -> Result<(f64, &'static str), Box<dyn Error>> {
    let pixels = width * height;
    if dark_channel.len() != pixels {
        return Err("Dark channel size does not match width * height".into());
    }
    if width == 0 || height == 0 {
        return Ok((0.0, "None"));
    }

    // 15x15 separable rectangular erosion:
    // Pass 1: horizontal min over radius 7
    let r = 7isize;
    let w = width as isize;
    let h = height as isize;

    let mut temp = vec![0u8; pixels];
    for y in 0..height {
        let row_offset = y * width;
        for x in 0..width {
            let x_isize = x as isize;
            let start = (x_isize - r).max(0) as usize;
            let end = (x_isize + r).min(w - 1) as usize;
            let mut min_val = 255u8;
            for k in start..=end {
                min_val = min_val.min(dark_channel[row_offset + k]);
            }
            temp[row_offset + x] = min_val;
        }
    }

    // Pass 2: vertical min over radius 7
    let mut sum_eroded = 0u64;
    for y in 0..height {
        let y_isize = y as isize;
        let start = (y_isize - r).max(0) as usize;
        let end = (y_isize + r).min(h - 1) as usize;

        for x in 0..width {
            let mut min_val = 255u8;
            for k in start..=end {
                min_val = min_val.min(temp[k * width + x]);
            }
            sum_eroded += min_val as u64;
        }
    }

    let mean = sum_eroded as f64 / pixels as f64;
    let haze_score = round_to_even(mean, 2);
    let haze_level = if haze_score < 20.0 {
        "None"
    } else if haze_score < 35.0 {
        "Low"
    } else if haze_score < 55.0 {
        "Moderate"
    } else {
        "High"
    };

    Ok((haze_score, haze_level))
}

// ======================================================================
// Comprehensive Analysis and Gains
// ======================================================================

/// Full quality analysis of an image.
pub fn analyze_quality(
    gray: &[u8],
    lab_a: Option<&[u8]>,
    lab_b: Option<&[u8]>,
    dark_channel: Option<&[u8]>,
    width: usize,
    height: usize,
) -> Result<LocalImageQualityAssessment, Box<dyn Error>> {
    let (exposure_mean, exposure_issue) = calculate_exposure(gray);
    let (contrast_score, contrast_level) = calculate_contrast(gray);
    let (dynamic_range_span, dynamic_range_level) = calculate_dynamic_range(gray);
    let (sharpness_score, sharpness_level) = calculate_sharpness(gray, width, height)?;
    let (noise_score, noise_level) = calculate_noise(gray, width, height)?;

    let (color_cast_delta, color_cast_detected) = if let (Some(a), Some(b)) = (lab_a, lab_b) {
        calculate_color_cast(a, b)
    } else {
        (0.0, false)
    };

    let (haze_score, haze_level) = if let Some(dark) = dark_channel {
        calculate_dark_channel_veil(dark, width, height)?
    } else {
        (0.0, "None")
    };

    Ok(LocalImageQualityAssessment {
        sharpness_score,
        sharpness_level,
        contrast_score,
        contrast_level,
        exposure_mean,
        exposure_issue,
        haze_score,
        haze_level,
        color_cast_delta,
        color_cast_detected,
        dynamic_range_span,
        dynamic_range_level,
        noise_score,
        noise_level,
    })
}

/// Calculates sharpness gain matching `Math.Round((sharpnessAfter - sharpnessBefore) / sharpnessBefore, 4)`.
pub fn calculate_sharpness_gain(before: f64, after: f64) -> f64 {
    if before > 0.0 {
        round_to_even((after - before) / before, 4)
    } else {
        0.0
    }
}

/// Calculates contrast gain matching `Math.Round((localContrastAfter - localContrastBefore) / localContrastBefore, 4)`.
pub fn calculate_contrast_gain(before: f64, after: f64) -> f64 {
    if before > 0.0 {
        round_to_even((after - before) / before, 4)
    } else {
        0.0
    }
}

/// Calculates dynamic range gain matching `Math.Round(dynamicRangeAfter - dynamicRangeBefore, 2)`.
pub fn calculate_dynamic_range_gain(before: f64, after: f64) -> f64 {
    round_to_even(after - before, 2)
}

/// Calculates exposure shift matching `Math.Round(exposureAfter - exposureBefore, 2)`.
pub fn calculate_exposure_shift(before: f64, after: f64) -> f64 {
    round_to_even(after - before, 2)
}

/// Calculates haze reduction matching `Math.Round(hazeBefore - hazeAfter, 2)`.
pub fn calculate_haze_reduction(before: f64, after: f64) -> f64 {
    round_to_even(before - after, 2)
}

/// Calculates color cast reduction matching `Math.Round(colorCastBefore - colorCastAfter, 2)`.
pub fn calculate_color_cast_reduction(before: f64, after: f64) -> f64 {
    round_to_even(before - after, 2)
}

/// Calculates white balance shift matching `Math.Round(Math.Sqrt(dLabA * dLabA + dLabB * dLabB), 2)`.
pub fn calculate_white_balance_shift(
    orig_lab_a: &[u8],
    orig_lab_b: &[u8],
    rest_lab_a: &[u8],
    rest_lab_b: &[u8],
) -> f64 {
    if orig_lab_a.is_empty() || rest_lab_a.is_empty() {
        return 0.0;
    }
    let orig_n = orig_lab_a.len() as f64;
    let rest_n = rest_lab_a.len() as f64;
    let mean_orig_a = orig_lab_a.iter().map(|&x| x as u64).sum::<u64>() as f64 / orig_n;
    let mean_orig_b = orig_lab_b.iter().map(|&x| x as u64).sum::<u64>() as f64 / orig_n;
    let mean_rest_a = rest_lab_a.iter().map(|&x| x as u64).sum::<u64>() as f64 / rest_n;
    let mean_rest_b = rest_lab_b.iter().map(|&x| x as u64).sum::<u64>() as f64 / rest_n;
    let d_a = mean_rest_a - mean_orig_a;
    let d_b = mean_rest_b - mean_orig_b;
    let shift = (d_a * d_a + d_b * d_b).sqrt();
    round_to_even(shift, 2)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn uniform_image_produces_zero_variance_and_expected_exposure() {
        let gray = vec![120u8; 100];
        let (exp, issue) = calculate_exposure(&gray);
        assert_eq!(exp, 120.0);
        assert_eq!(issue, "None");

        let (contrast, level) = calculate_contrast(&gray);
        assert_eq!(contrast, 0.0);
        assert_eq!(level, "Low");

        let (dr, dr_level) = calculate_dynamic_range(&gray);
        assert_eq!(dr, 0.0);
        assert_eq!(dr_level, "Low");

        let (sharp, sharp_level) = calculate_sharpness(&gray, 10, 10).unwrap();
        assert_eq!(sharp, 0.0);
        assert_eq!(sharp_level, "VeryLow");

        let (noise, noise_level) = calculate_noise(&gray, 10, 10).unwrap();
        assert_eq!(noise, 0.0);
        assert_eq!(noise_level, "Low");
    }

    #[test]
    fn low_and_over_exposure_classification() {
        let low_gray = vec![50u8; 100];
        let (low_exp, low_issue) = calculate_exposure(&low_gray);
        assert_eq!(low_exp, 50.0);
        assert_eq!(low_issue, "Underexposed");

        let high_gray = vec![200u8; 100];
        let (high_exp, high_issue) = calculate_exposure(&high_gray);
        assert_eq!(high_exp, 200.0);
        assert_eq!(high_issue, "Overexposed");
    }

    #[test]
    fn dynamic_range_spans_percentiles() {
        // 100 pixels: 1 at 10, 98 at 128, 1 at 240
        let mut gray = vec![128u8; 100];
        gray[0] = 10;
        gray[99] = 240;
        let (dr, _) = calculate_dynamic_range(&gray);
        // p1 = 1.0 -> low_val = 10. p99 = 99.0 -> high_val = 128. span = 118
        assert_eq!(dr, 118.0);
    }

    #[test]
    fn sharpness_detects_checkerboard_edges() {
        // 4x4 checkerboard
        let mut gray = vec![0u8; 16];
        for y in 0..4 {
            for x in 0..4 {
                if (x + y) % 2 == 0 {
                    gray[y * 4 + x] = 255;
                }
            }
        }
        let (sharp, level) = calculate_sharpness(&gray, 4, 4).unwrap();
        assert!(sharp > 1000.0);
        assert!(level == "Moderate" || level == "Good");
    }

    #[test]
    fn noise_detects_salt_and_pepper_impulses() {
        let mut gray = vec![128u8; 100];
        // Inject single-pixel impulse that median filter will remove
        gray[55] = 250;
        let (noise, _) = calculate_noise(&gray, 10, 10).unwrap();
        assert!(noise > 0.0);
    }

    #[test]
    fn color_cast_detects_tint() {
        // Neutral: a=128, b=128
        let a_neutral = vec![128u8; 50];
        let b_neutral = vec![128u8; 50];
        let (delta_neutral, detected_neutral) = calculate_color_cast(&a_neutral, &b_neutral);
        assert_eq!(delta_neutral, 0.0);
        assert!(!detected_neutral);

        // Strong color cast: a=150, b=110
        // da = 22, db = -18 -> sqrt(22^2 + 18^2) = sqrt(484 + 324) = sqrt(808) = 28.43
        let a_cast = vec![150u8; 50];
        let b_cast = vec![110u8; 50];
        let (delta_cast, detected_cast) = calculate_color_cast(&a_cast, &b_cast);
        assert_eq!(delta_cast, 28.43);
        assert!(detected_cast);
    }

    #[test]
    fn dark_channel_veil_erosion() {
        // 20x20 dark channel: all 100 except center 15x15 has lower values
        let dark = vec![50u8; 400]; // 20x20
        let (haze, level) = calculate_dark_channel_veil(&dark, 20, 20).unwrap();
        assert_eq!(haze, 50.0);
        assert_eq!(level, "Moderate");
    }

    #[test]
    fn gains_calculate_and_round_correctly() {
        assert_eq!(calculate_sharpness_gain(200.0, 300.0), 0.50);
        assert_eq!(calculate_contrast_gain(50.0, 55.0), 0.10);
        assert_eq!(calculate_dynamic_range_gain(150.0, 175.5), 25.5);
        assert_eq!(calculate_exposure_shift(100.0, 110.25), 10.25);
        assert_eq!(calculate_haze_reduction(45.0, 30.2), 14.8);
        assert_eq!(calculate_color_cast_reduction(20.0, 15.3), 4.7);
    }
}
