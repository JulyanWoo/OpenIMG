//! Structural Similarity (SSIM) index computation ported from OpenCV.
//!
//! Provides identical photometric assessment to OpenCV's:
//! - `OpenCvPhotometricMetrics.CalculateSsim(Mat i1, Mat i2)` (unmasked full-image SSIM)
//! - `OpenCvImageValidator.CalculateSsimMasked(Mat img1, Mat img2, Mat mask)` (masked furniture SSIM)
//!
//! # Specification and OpenCV Parity
//! - **Gaussian Window**: 11x11 window with standard deviation $\sigma = 1.5$.
//! - **Separable Filtering**: Horizontal followed by vertical 1D convolution.
//! - **Kernel Coefficients**: Derived from OpenCV's `getGaussianKernel(11, 1.5, CV_32F)`.
//! - **Border Treatment**: `BORDER_REFLECT_101` (also known as `BORDER_DEFAULT`),
//!   mapping indices symmetrically without repeating boundary elements (e.g. `gfedcb|abcdefgh|gfedcba`).
//! - **Constants**:
//!   - $C_1 = (K_1 \cdot L)^2 = (0.01 \cdot 255)^2 = 6.5025$
//!   - $C_2 = (K_2 \cdot L)^2 = (0.03 \cdot 255)^2 = 58.5225$
//! - **Mask Handling**: When a mask is provided and contains non-zero pixels, the masked SSIM
//!   is the arithmetic mean of SSIM map values at coordinates where `mask[i] != 0`.
//! - **Empty Mask Fallback**: When `mask` is `None` or contains 0 non-zero pixels, it falls
//!   back to full-image average, matching OpenCV `CalculateSsimMasked` exactly.
//! - **Output Bounds**: The resulting score is clamped to `[0.0, 1.0]`.

use std::fmt;

/// Constant $C_1 = (0.01 \times 255)^2 = 6.5025$ for luminance stability.
pub const C1: f32 = 6.5025;

/// Constant $C_2 = (0.03 \times 255)^2 = 58.5225$ for contrast/structural stability.
pub const C2: f32 = 58.5225;

/// Gaussian window size used by Barrier 3 (11x11).
pub const GAUSSIAN_KERNEL_SIZE: usize = 11;

/// Gaussian window radius: $(11 - 1) / 2 = 5$.
pub const GAUSSIAN_RADIUS: usize = 5;

/// Gaussian window sigma ($\sigma = 1.5$).
#[allow(dead_code)]
pub const GAUSSIAN_SIGMA: f64 = 1.5;

/// 1D Gaussian kernel coefficients for size 11 and sigma 1.5, matching
/// OpenCV's `cv::getGaussianKernel(11, 1.5, CV_32F)`.
pub const GAUSSIAN_KERNEL_11: [f32; 11] = [
    0.0010283801,
    0.0075987582,
    0.036000773,
    0.10936069,
    0.21300554,
    0.26601172,
    0.21300554,
    0.10936069,
    0.036000773,
    0.0075987582,
    0.0010283801,
];

/// Result of an SSIM calculation containing global and masked scores.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct SsimResult {
    /// Full image SSIM (unmasked mean of the SSIM map).
    pub global: f64,
    /// Masked SSIM (mean of the SSIM map within non-zero mask pixels).
    /// If no mask was provided or the mask was empty, this equals `global`.
    pub masked: f64,
}

/// Errors occurring during SSIM plane dimension validation.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum SsimError {
    /// The specified width or height is zero.
    ZeroDimensions,
    /// An input buffer's length does not match `width * height`.
    DimensionMismatch {
        /// Expected number of pixels (`width * height`).
        expected: usize,
        /// Actual buffer length.
        actual: usize,
        /// Name of the affected plane.
        plane: &'static str,
    },
}

impl fmt::Display for SsimError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Self::ZeroDimensions => write!(f, "Image dimensions must be non-zero"),
            Self::DimensionMismatch {
                expected,
                actual,
                plane,
            } => {
                write!(
                    f,
                    "Dimension mismatch for {plane}: expected {expected} pixels (width * height), got {actual}"
                )
            }
        }
    }
}

impl std::error::Error for SsimError {}

/// Border reflection matching OpenCV's `BORDER_REFLECT_101` (`BORDER_DEFAULT`).
///
/// Reflected indices do not replicate the boundary element:
/// `... 3, 2, 1 | 0, 1, 2, 3, 4 | 3, 2, 1 ...`
#[inline]
pub fn border_reflect_101(mut p: isize, len: usize) -> usize {
    if len <= 1 {
        return 0;
    }
    let len_i = len as isize;
    while p < 0 || p >= len_i {
        if p < 0 {
            p = -p;
        } else {
            p = 2 * len_i - 2 - p;
        }
    }
    p as usize
}

/// Computes separable 2D Gaussian blur with an 11x11 kernel and `BORDER_REFLECT_101`.
///
/// Uses preallocated `temp` buffer for the horizontal pass to avoid dynamic allocations.
pub fn gaussian_blur_11x11(src: &[f32], dst: &mut [f32], temp: &mut [f32], width: usize, height: usize) {
    debug_assert_eq!(src.len(), width * height);
    debug_assert_eq!(dst.len(), width * height);
    debug_assert_eq!(temp.len(), width * height);

    let k = &GAUSSIAN_KERNEL_11;

    // Horizontal pass: row by row convolved with 1D kernel
    for y in 0..height {
        let row_start = y * width;
        if width >= GAUSSIAN_KERNEL_SIZE {
            // Left boundary pixels (x < 5)
            for x in 0..GAUSSIAN_RADIUS {
                let mut sum = 0.0_f32;
                for (ki, &weight) in k.iter().enumerate() {
                    let offset = ki as isize - GAUSSIAN_RADIUS as isize;
                    let ix = border_reflect_101(x as isize + offset, width);
                    sum += src[row_start + ix] * weight;
                }
                temp[row_start + x] = sum;
            }

            // Interior pixels without bounds checking / reflection
            for x in GAUSSIAN_RADIUS..(width - GAUSSIAN_RADIUS) {
                let mut sum = src[row_start + x - 5] * k[0];
                sum += src[row_start + x - 4] * k[1];
                sum += src[row_start + x - 3] * k[2];
                sum += src[row_start + x - 2] * k[3];
                sum += src[row_start + x - 1] * k[4];
                sum += src[row_start + x] * k[5];
                sum += src[row_start + x + 1] * k[6];
                sum += src[row_start + x + 2] * k[7];
                sum += src[row_start + x + 3] * k[8];
                sum += src[row_start + x + 4] * k[9];
                sum += src[row_start + x + 5] * k[10];
                temp[row_start + x] = sum;
            }

            // Right boundary pixels (x >= width - 5)
            for x in (width - GAUSSIAN_RADIUS)..width {
                let mut sum = 0.0_f32;
                for (ki, &weight) in k.iter().enumerate() {
                    let offset = ki as isize - GAUSSIAN_RADIUS as isize;
                    let ix = border_reflect_101(x as isize + offset, width);
                    sum += src[row_start + ix] * weight;
                }
                temp[row_start + x] = sum;
            }
        } else {
            // Narrow images (width < 11): all pixels require border reflection
            for x in 0..width {
                let mut sum = 0.0_f32;
                for (ki, &weight) in k.iter().enumerate() {
                    let offset = ki as isize - GAUSSIAN_RADIUS as isize;
                    let ix = border_reflect_101(x as isize + offset, width);
                    sum += src[row_start + ix] * weight;
                }
                temp[row_start + x] = sum;
            }
        }
    }

    // Vertical pass: column by column convolved with 1D kernel
    if height >= GAUSSIAN_KERNEL_SIZE {
        // Top boundary rows (y < 5)
        for y in 0..GAUSSIAN_RADIUS {
            let row_start = y * width;
            for x in 0..width {
                let mut sum = 0.0_f32;
                for (ki, &weight) in k.iter().enumerate() {
                    let offset = ki as isize - GAUSSIAN_RADIUS as isize;
                    let iy = border_reflect_101(y as isize + offset, height);
                    sum += temp[iy * width + x] * weight;
                }
                dst[row_start + x] = sum;
            }
        }

        // Interior rows without bounds checking / reflection
        for y in GAUSSIAN_RADIUS..(height - GAUSSIAN_RADIUS) {
            let row_start = y * width;
            let r0 = (y - 5) * width;
            let r1 = (y - 4) * width;
            let r2 = (y - 3) * width;
            let r3 = (y - 2) * width;
            let r4 = (y - 1) * width;
            let r5 = y * width;
            let r6 = (y + 1) * width;
            let r7 = (y + 2) * width;
            let r8 = (y + 3) * width;
            let r9 = (y + 4) * width;
            let r10 = (y + 5) * width;

            for x in 0..width {
                let mut sum = temp[r0 + x] * k[0];
                sum += temp[r1 + x] * k[1];
                sum += temp[r2 + x] * k[2];
                sum += temp[r3 + x] * k[3];
                sum += temp[r4 + x] * k[4];
                sum += temp[r5 + x] * k[5];
                sum += temp[r6 + x] * k[6];
                sum += temp[r7 + x] * k[7];
                sum += temp[r8 + x] * k[8];
                sum += temp[r9 + x] * k[9];
                sum += temp[r10 + x] * k[10];
                dst[row_start + x] = sum;
            }
        }

        // Bottom boundary rows (y >= height - 5)
        for y in (height - GAUSSIAN_RADIUS)..height {
            let row_start = y * width;
            for x in 0..width {
                let mut sum = 0.0_f32;
                for (ki, &weight) in k.iter().enumerate() {
                    let offset = ki as isize - GAUSSIAN_RADIUS as isize;
                    let iy = border_reflect_101(y as isize + offset, height);
                    sum += temp[iy * width + x] * weight;
                }
                dst[row_start + x] = sum;
            }
        }
    } else {
        // Short images (height < 11): all pixels require border reflection
        for y in 0..height {
            let row_start = y * width;
            for x in 0..width {
                let mut sum = 0.0_f32;
                for (ki, &weight) in k.iter().enumerate() {
                    let offset = ki as isize - GAUSSIAN_RADIUS as isize;
                    let iy = border_reflect_101(y as isize + offset, height);
                    sum += temp[iy * width + x] * weight;
                }
                dst[row_start + x] = sum;
            }
        }
    }
}

/// Computes both global and masked SSIM in a single pass over aligned 8-bit luminance planes.
///
/// # Arguments
/// - `img1`: First grayscale luminance plane (`[0..=255]`).
/// - `img2`: Second grayscale luminance plane (`[0..=255]`).
/// - `width`: Image width in pixels.
/// - `height`: Image height in pixels.
/// - `mask`: Optional mask plane. Non-zero bytes are considered active mask pixels.
///   If `None` or all zeros, `masked` equals `global`.
///
/// # Errors
/// Returns `SsimError::ZeroDimensions` if `width == 0` or `height == 0`.
/// Returns `SsimError::DimensionMismatch` if any slice length != `width * height`.
pub fn calculate_ssim_pair(
    img1: &[u8],
    img2: &[u8],
    width: usize,
    height: usize,
    mask: Option<&[u8]>,
) -> Result<SsimResult, SsimError> {
    if width == 0 || height == 0 {
        return Err(SsimError::ZeroDimensions);
    }
    let expected = width * height;
    if img1.len() != expected {
        return Err(SsimError::DimensionMismatch {
            expected,
            actual: img1.len(),
            plane: "img1",
        });
    }
    if img2.len() != expected {
        return Err(SsimError::DimensionMismatch {
            expected,
            actual: img2.len(),
            plane: "img2",
        });
    }
    if let Some(m) = mask {
        if m.len() != expected {
            return Err(SsimError::DimensionMismatch {
                expected,
                actual: m.len(),
                plane: "mask",
            });
        }
    }

    // Convert u8 grayscale planes to f32 (0.0..=255.0) matching OpenCV's ConvertTo(..., CV_32F)
    let mut f1 = vec![0.0_f32; expected];
    let mut f2 = vec![0.0_f32; expected];
    let mut f1_sq = vec![0.0_f32; expected];
    let mut f2_sq = vec![0.0_f32; expected];
    let mut f1_f2 = vec![0.0_f32; expected];

    for i in 0..expected {
        let v1 = img1[i] as f32;
        let v2 = img2[i] as f32;
        f1[i] = v1;
        f2[i] = v2;
        f1_sq[i] = v1 * v1;
        f2_sq[i] = v2 * v2;
        f1_f2[i] = v1 * v2;
    }

    calculate_ssim_core(&f1, &f2, &f1_sq, &f2_sq, &f1_f2, width, height, mask)
}

/// Computes both global and masked SSIM over pre-converted `f32` luminance planes.
#[allow(dead_code)]
pub fn calculate_ssim_f32_pair(
    img1: &[f32],
    img2: &[f32],
    width: usize,
    height: usize,
    mask: Option<&[u8]>,
) -> Result<SsimResult, SsimError> {
    if width == 0 || height == 0 {
        return Err(SsimError::ZeroDimensions);
    }
    let expected = width * height;
    if img1.len() != expected {
        return Err(SsimError::DimensionMismatch {
            expected,
            actual: img1.len(),
            plane: "img1",
        });
    }
    if img2.len() != expected {
        return Err(SsimError::DimensionMismatch {
            expected,
            actual: img2.len(),
            plane: "img2",
        });
    }
    if let Some(m) = mask {
        if m.len() != expected {
            return Err(SsimError::DimensionMismatch {
                expected,
                actual: m.len(),
                plane: "mask",
            });
        }
    }

    let mut f1_sq = vec![0.0_f32; expected];
    let mut f2_sq = vec![0.0_f32; expected];
    let mut f1_f2 = vec![0.0_f32; expected];

    for i in 0..expected {
        let v1 = img1[i];
        let v2 = img2[i];
        f1_sq[i] = v1 * v1;
        f2_sq[i] = v2 * v2;
        f1_f2[i] = v1 * v2;
    }

    calculate_ssim_core(img1, img2, &f1_sq, &f2_sq, &f1_f2, width, height, mask)
}

/// Internal pipeline executing the 5 Gaussian blurs and SSIM reduction.
fn calculate_ssim_core(
    f1: &[f32],
    f2: &[f32],
    f1_sq: &[f32],
    f2_sq: &[f32],
    f1_f2: &[f32],
    width: usize,
    height: usize,
    mask: Option<&[u8]>,
) -> Result<SsimResult, SsimError> {
    let total_pixels = width * height;
    let mut temp = vec![0.0_f32; total_pixels];

    let mut mu1 = vec![0.0_f32; total_pixels];
    let mut mu2 = vec![0.0_f32; total_pixels];
    let mut g1 = vec![0.0_f32; total_pixels];
    let mut g2 = vec![0.0_f32; total_pixels];
    let mut g3 = vec![0.0_f32; total_pixels];

    // 5 Gaussian blurs matching OpenCV
    gaussian_blur_11x11(f1, &mut mu1, &mut temp, width, height);
    gaussian_blur_11x11(f2, &mut mu2, &mut temp, width, height);
    gaussian_blur_11x11(f1_sq, &mut g1, &mut temp, width, height);
    gaussian_blur_11x11(f2_sq, &mut g2, &mut temp, width, height);
    gaussian_blur_11x11(f1_f2, &mut g3, &mut temp, width, height);

    let mut global_sum = 0.0_f64;
    let mut masked_sum = 0.0_f64;
    let mut non_zero_mask_count = 0_usize;

    for i in 0..total_pixels {
        let m1 = mu1[i];
        let m2 = mu2[i];
        let m1_sq = m1 * m1;
        let m2_sq = m2 * m2;
        let m1_mu2 = m1 * m2;

        let sigma1_sq = g1[i] - m1_sq;
        let sigma2_sq = g2[i] - m2_sq;
        let sigma12 = g3[i] - m1_mu2;

        // t1 = 2 * mu1_mu2 + C1
        let t1 = 2.0 * m1_mu2 + C1;
        // t2 = 2 * sigma12 + C2
        let t2 = 2.0 * sigma12 + C2;
        let num = t1 * t2;

        // den1 = mu1_sq + mu2_sq + C1
        let den1 = m1_sq + m2_sq + C1;
        // den2 = sigma1_sq + sigma2_sq + C2
        let den2 = sigma1_sq + sigma2_sq + C2;
        let den = den1 * den2;

        let ssim_val = (num / den) as f64;
        global_sum += ssim_val;

        if let Some(m) = mask {
            if m[i] != 0 {
                masked_sum += ssim_val;
                non_zero_mask_count += 1;
            }
        }
    }

    let global = (global_sum / total_pixels as f64).clamp(0.0, 1.0);
    let masked = if non_zero_mask_count > 0 {
        (masked_sum / non_zero_mask_count as f64).clamp(0.0, 1.0)
    } else {
        // OpenCV CalculateSsimMasked fallback: when mask is null or CountNonZero == 0,
        // it falls back to full image mean.
        global
    };

    Ok(SsimResult { global, masked })
}

/// Computes unmasked global SSIM across the entire image.
#[inline]
#[allow(dead_code)]
pub fn calculate_ssim(
    img1: &[u8],
    img2: &[u8],
    width: usize,
    height: usize,
) -> Result<f64, SsimError> {
    calculate_ssim_pair(img1, img2, width, height, None).map(|r| r.global)
}

/// Computes masked SSIM across the region delimited by the mask.
///
/// If `mask` is `None` or contains no non-zero pixels, falls back to full-image SSIM,
/// exactly matching OpenCV's `CalculateSsimMasked`.
#[inline]
#[allow(dead_code)]
pub fn calculate_ssim_masked(
    img1: &[u8],
    img2: &[u8],
    width: usize,
    height: usize,
    mask: Option<&[u8]>,
) -> Result<f64, SsimError> {
    calculate_ssim_pair(img1, img2, width, height, mask).map(|r| r.masked)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn border_reflect_101_matches_opencv_rules() {
        assert_eq!(border_reflect_101(0, 5), 0);
        assert_eq!(border_reflect_101(4, 5), 4);
        assert_eq!(border_reflect_101(-1, 5), 1);
        assert_eq!(border_reflect_101(-2, 5), 2);
        assert_eq!(border_reflect_101(-4, 5), 4);
        assert_eq!(border_reflect_101(-5, 5), 3);
        assert_eq!(border_reflect_101(5, 5), 3);
        assert_eq!(border_reflect_101(6, 5), 2);
        assert_eq!(border_reflect_101(8, 5), 0);

        // Edge case: length 1 always reflects to 0
        assert_eq!(border_reflect_101(0, 1), 0);
        assert_eq!(border_reflect_101(-3, 1), 0);
        assert_eq!(border_reflect_101(5, 1), 0);
    }

    #[test]
    fn rejects_zero_or_mismatched_dimensions() {
        let data = vec![128_u8; 100];
        assert_eq!(
            calculate_ssim(&data, &data, 0, 10),
            Err(SsimError::ZeroDimensions)
        );
        assert_eq!(
            calculate_ssim(&data, &data, 10, 0),
            Err(SsimError::ZeroDimensions)
        );
        assert_eq!(
            calculate_ssim(&data[..90], &data, 10, 10),
            Err(SsimError::DimensionMismatch {
                expected: 100,
                actual: 90,
                plane: "img1"
            })
        );
        assert_eq!(
            calculate_ssim(&data, &data[..95], 10, 10),
            Err(SsimError::DimensionMismatch {
                expected: 100,
                actual: 95,
                plane: "img2"
            })
        );
        assert_eq!(
            calculate_ssim_masked(&data, &data, 10, 10, Some(&data[..50])),
            Err(SsimError::DimensionMismatch {
                expected: 100,
                actual: 50,
                plane: "mask"
            })
        );
    }

    #[test]
    fn identical_images_yield_exact_one() {
        let w = 32;
        let h = 32;
        let mut img = vec![0_u8; w * h];
        for (i, p) in img.iter_mut().enumerate() {
            *p = (i % 256) as u8;
        }

        let res = calculate_ssim_pair(&img, &img, w, h, None).unwrap();
        assert!((res.global - 1.0).abs() < 1e-12);
        assert!((res.masked - 1.0).abs() < 1e-12);
    }

    #[test]
    fn empty_mask_falls_back_to_global_ssim() {
        let w = 20;
        let h = 20;
        let img1: Vec<u8> = (0..w * h).map(|i| (i % 200) as u8).collect();
        let img2: Vec<u8> = (0..w * h).map(|i| ((i % 200) + 10) as u8).collect();
        let empty_mask = vec![0_u8; w * h];

        let res_no_mask = calculate_ssim_pair(&img1, &img2, w, h, None).unwrap();
        let res_empty_mask = calculate_ssim_pair(&img1, &img2, w, h, Some(&empty_mask)).unwrap();

        assert_eq!(res_empty_mask.global, res_no_mask.global);
        assert_eq!(res_empty_mask.masked, res_no_mask.global);
    }
}
