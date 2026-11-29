//! Isolated verification tests for the Rust SSIM module (`rust/src/metrics/ssim.rs`).
//!
//! This test binary can be executed completely in isolation via:
//! `cargo test --test ssim_tests`
//! without depending on modifications to `rust/src/metrics.rs` or any shared files.

#[path = "../src/metrics.rs"]
mod metrics;

use metrics::ssim::{
    calculate_ssim, calculate_ssim_f32_pair, calculate_ssim_masked, calculate_ssim_pair,
    SsimError,
};
use metrics::assess_photographic_improvement;

#[test]
fn ssim_identifies_zero_dimensions_and_mismatches() {
    let p = vec![128_u8; 100];
    assert_eq!(
        calculate_ssim_pair(&p, &p, 0, 10, None),
        Err(SsimError::ZeroDimensions)
    );
    assert_eq!(
        calculate_ssim_pair(&p, &p, 10, 0, None),
        Err(SsimError::ZeroDimensions)
    );
    assert_eq!(
        calculate_ssim_pair(&p[..90], &p, 10, 10, None),
        Err(SsimError::DimensionMismatch {
            expected: 100,
            actual: 90,
            plane: "img1"
        })
    );
    assert_eq!(
        calculate_ssim_pair(&p, &p[..80], 10, 10, None),
        Err(SsimError::DimensionMismatch {
            expected: 100,
            actual: 80,
            plane: "img2"
        })
    );
    assert_eq!(
        calculate_ssim_pair(&p, &p, 10, 10, Some(&p[..50])),
        Err(SsimError::DimensionMismatch {
            expected: 100,
            actual: 50,
            plane: "mask"
        })
    );
}

#[test]
fn ssim_scenario_1_identical_images() {
    let w = 50;
    let h = 50;
    let mut b1 = vec![0_u8; w * h];
    for y in 0..h {
        for x in 0..w {
            b1[y * w + x] = ((x * 5 + y * 3) % 256) as u8;
        }
    }
    let b2 = b1.clone();
    let mask = vec![255_u8; w * h];

    // OpenCV Reference: Global = 1.00000000, Masked = 1.00000000
    let res = calculate_ssim_pair(&b1, &b2, w, h, Some(&mask)).unwrap();
    assert_eq!(res.global, 1.0);
    assert_eq!(res.masked, 1.0);
    assert_eq!(calculate_ssim(&b1, &b2, w, h).unwrap(), 1.0);
    assert_eq!(
        calculate_ssim_masked(&b1, &b2, w, h, Some(&mask)).unwrap(),
        1.0
    );
}

#[test]
fn ssim_scenario_2_luminance_shift() {
    let w = 64;
    let h = 64;
    let mut b1 = vec![0_u8; w * h];
    let mut b2 = vec![0_u8; w * h];
    let mask = vec![255_u8; w * h];

    for y in 0..h {
        for x in 0..w {
            let orig = (100 + (x % 30)) as u8;
            let shifted = ((orig as u16 + 15).min(255)) as u8;
            b1[y * w + x] = orig;
            b2[y * w + x] = shifted;
        }
    }

    // OpenCV Reference: Global = 0.99228876, Masked = 0.99228876
    let opencv_global = 0.99228876_f64;
    let opencv_masked = 0.99228876_f64;

    let res = calculate_ssim_pair(&b1, &b2, w, h, Some(&mask)).unwrap();

    let diff_global = (res.global - opencv_global).abs();
    let diff_masked = (res.masked - opencv_masked).abs();

    println!("Scenario 2 (Luminance shift):");
    println!("  Global: Rust={:.8}, OpenCV={:.8}, AbsErr={:e}", res.global, opencv_global, diff_global);
    println!("  Masked: Rust={:.8}, OpenCV={:.8}, AbsErr={:e}", res.masked, opencv_masked, diff_masked);

    assert!(diff_global < 5e-6, "Global diff was {diff_global}");
    assert!(diff_masked < 2e-5, "Masked diff was {diff_masked}");
}

#[test]
fn ssim_scenario_3_localized_change_with_mask_excluding_change() {
    let w = 64;
    let h = 64;
    let mut b1 = vec![0_u8; w * h];
    let mut b2 = vec![0_u8; w * h];
    let mut mask = vec![255_u8; w * h];

    for y in 0..h {
        for x in 0..w {
            let orig = (120 + ((x + y) % 50)) as u8;
            let in_center = (20..=44).contains(&x) && (20..=44).contains(&y);
            let rest = if in_center { 240 } else { orig };
            let m = if in_center { 0 } else { 255 }; // Excludes the altered area

            b1[y * w + x] = orig;
            b2[y * w + x] = rest;
            mask[y * w + x] = m;
        }
    }

    // OpenCV Reference: Global = 0.81661192, Masked = 0.89721078
    let opencv_global = 0.81661192_f64;
    let opencv_masked = 0.89721078_f64;

    let res = calculate_ssim_pair(&b1, &b2, w, h, Some(&mask)).unwrap();

    let diff_global = (res.global - opencv_global).abs();
    let diff_masked = (res.masked - opencv_masked).abs();

    println!("Scenario 3 (Localized change with mask excluding altered area):");
    println!("  Global: Rust={:.8}, OpenCV={:.8}, AbsErr={:e}", res.global, opencv_global, diff_global);
    println!("  Masked: Rust={:.8}, OpenCV={:.8}, AbsErr={:e}", res.masked, opencv_masked, diff_masked);

    // Masked SSIM is higher than global because the altered square was masked out!
    assert!(res.masked > res.global);
    assert!(diff_global < 5e-6, "Global diff was {diff_global}");
    assert!(diff_masked < 2e-5, "Masked diff was {diff_masked}");
}

#[test]
fn ssim_scenario_3b_localized_change_with_mask_including_change() {
    let w = 64;
    let h = 64;
    let mut b1 = vec![0_u8; w * h];
    let mut b2 = vec![0_u8; w * h];
    let mut mask = vec![0_u8; w * h];

    for y in 0..h {
        for x in 0..w {
            let orig = (120 + ((x + y) % 50)) as u8;
            let in_center = (20..=44).contains(&x) && (20..=44).contains(&y);
            let rest = if in_center { 240 } else { orig };
            let m = if in_center { 255 } else { 0 }; // Focuses on the altered area

            b1[y * w + x] = orig;
            b2[y * w + x] = rest;
            mask[y * w + x] = m;
        }
    }

    // OpenCV Reference: Global = 0.81661192, Masked = 0.36899811
    let opencv_global = 0.81661192_f64;
    let opencv_masked = 0.36899811_f64;

    let res = calculate_ssim_pair(&b1, &b2, w, h, Some(&mask)).unwrap();

    let diff_global = (res.global - opencv_global).abs();
    let diff_masked = (res.masked - opencv_masked).abs();

    println!("Scenario 3b (Localized change with mask including altered area):");
    println!("  Global: Rust={:.8}, OpenCV={:.8}, AbsErr={:e}", res.global, opencv_global, diff_global);
    println!("  Masked: Rust={:.8}, OpenCV={:.8}, AbsErr={:e}", res.masked, opencv_masked, diff_masked);

    // Masked SSIM is much lower than global because it focuses only on the altered square!
    assert!(res.masked < res.global);
    assert!(diff_global < 5e-6, "Global diff was {diff_global}");
    assert!(diff_masked < 2e-5, "Masked diff was {diff_masked}");
}

#[test]
fn ssim_scenario_4_small_images() {
    // 4a. 3x3
    {
        let w = 3;
        let h = 3;
        let mut b1 = vec![0_u8; 9];
        let mut b2 = vec![0_u8; 9];
        let mut mask = vec![0_u8; 9];
        for y in 0..h {
            for x in 0..w {
                b1[y * w + x] = (x * 50) as u8;
                b2[y * w + x] = (x * 50 + y * 10) as u8;
                mask[y * w + x] = if x == 1 { 255 } else { 0 };
            }
        }
        let opencv_global = 0.96464360_f64;
        let opencv_masked = 0.96484353_f64;

        let res = calculate_ssim_pair(&b1, &b2, w, h, Some(&mask)).unwrap();
        let diff_g = (res.global - opencv_global).abs();
        let diff_m = (res.masked - opencv_masked).abs();
        assert!(diff_g < 1e-6, "3x3 Global diff: {diff_g}");
        assert!(diff_m < 1e-6, "3x3 Masked diff: {diff_m}");
    }

    // 4b. 5x5
    {
        let w = 5;
        let h = 5;
        let mut b1 = vec![0_u8; 25];
        let mut b2 = vec![0_u8; 25];
        for y in 0..h {
            for x in 0..w {
                b1[y * w + x] = (x * 30) as u8;
                b2[y * w + x] = (x * 30 + 10) as u8;
            }
        }
        let opencv_global = 0.98417770_f64;
        let res = calculate_ssim(&b1, &b2, w, h).unwrap();
        let diff = (res - opencv_global).abs();
        assert!(diff < 1e-6, "5x5 Global diff: {diff}");
    }

    // 4c. 11x11
    {
        let w = 11;
        let h = 11;
        let mut b1 = vec![0_u8; 121];
        let mut b2 = vec![0_u8; 121];
        for y in 0..h {
            for x in 0..w {
                b1[y * w + x] = (x * 15 + y * 5) as u8;
                b2[y * w + x] = (x * 15 + y * 5 + 5) as u8;
            }
        }
        let opencv_global = 0.99742306_f64;
        let res = calculate_ssim(&b1, &b2, w, h).unwrap();
        let diff = (res - opencv_global).abs();
        assert!(diff < 1e-6, "11x11 Global diff: {diff}");
    }
}

#[test]
fn ssim_scenario_5_border_changes() {
    let w = 40;
    let h = 40;
    let b1 = vec![150_u8; w * h];
    let mut b2 = vec![150_u8; w * h];
    for y in 0..h {
        for x in 0..w {
            let is_border = x < 2 || x >= 38 || y < 2 || y >= 38;
            if is_border {
                b2[y * w + x] = 50;
            }
        }
    }

    // OpenCV Reference: Global = 0.52755727
    let opencv_global = 0.52755727_f64;
    let res = calculate_ssim(&b1, &b2, w, h).unwrap();
    let diff = (res - opencv_global).abs();

    println!("Scenario 5 (Border change):");
    println!("  Rust={:.8}, OpenCV={:.8}, AbsErr={:e}", res, opencv_global, diff);

    assert!(diff < 5e-6, "Border diff was {diff}");
}

#[test]
fn ssim_scenario_6_empty_mask_fallback() {
    let w = 40;
    let h = 40;
    let mut b1 = vec![0_u8; w * h];
    let mut b2 = vec![0_u8; w * h];
    let empty_mask = vec![0_u8; w * h];

    for y in 0..h {
        for x in 0..w {
            let orig = ((x * 4 + y * 2) % 256) as u8;
            b1[y * w + x] = orig;
            b2[y * w + x] = orig.saturating_add(10);
        }
    }

    // OpenCV Reference: Global = 0.99078196, Masked = 0.99078196 (empty mask fallback)
    let opencv_ref = 0.99078196_f64;

    let res_no_mask = calculate_ssim_pair(&b1, &b2, w, h, None).unwrap();
    let res_empty_mask = calculate_ssim_pair(&b1, &b2, w, h, Some(&empty_mask)).unwrap();

    let diff = (res_empty_mask.masked - opencv_ref).abs();

    println!("Scenario 6 (Empty mask fallback):");
    println!("  Rust={:.8}, OpenCV={:.8}, AbsErr={:e}", res_empty_mask.masked, opencv_ref, diff);

    assert_eq!(res_empty_mask.global, res_no_mask.global);
    assert_eq!(res_empty_mask.masked, res_no_mask.global);
    assert!(diff < 5e-6, "Diff was {diff}");
}

#[test]
fn ssim_f32_matches_u8_variant() {
    let w = 32;
    let h = 32;
    let b1: Vec<u8> = (0..w * h).map(|i| (i % 256) as u8).collect();
    let b2: Vec<u8> = (0..w * h).map(|i| ((i * 3 + 7) % 256) as u8).collect();
    let mask: Vec<u8> = (0..w * h).map(|i| if i % 2 == 0 { 255 } else { 0 }).collect();

    let f1: Vec<f32> = b1.iter().map(|&v| v as f32).collect();
    let f2: Vec<f32> = b2.iter().map(|&v| v as f32).collect();

    let res_u8 = calculate_ssim_pair(&b1, &b2, w, h, Some(&mask)).unwrap();
    let res_f32 = calculate_ssim_f32_pair(&f1, &f2, w, h, Some(&mask)).unwrap();

    assert_eq!(res_u8.global, res_f32.global);
    assert_eq!(res_u8.masked, res_f32.masked);
}

#[test]
fn ssim_non_square_dimensions() {
    let w = 70;
    let h = 35;
    let b1: Vec<u8> = (0..w * h).map(|i| (i % 256) as u8).collect();
    let b2: Vec<u8> = (0..w * h).map(|i| ((i + 5) % 256) as u8).collect();

    let res = calculate_ssim_pair(&b1, &b2, w, h, None).unwrap();
    assert!(res.global > 0.0 && res.global <= 1.0);
    assert_eq!(res.global, res.masked);
}

#[test]
fn test_fixture_1_change_outside_mask_preserves_furniture_ssim() {
    let w = 64;
    let h = 64;
    let mut b1 = vec![0_u8; w * h];
    let mut b2 = vec![0_u8; w * h];
    let mut mask = vec![0_u8; w * h];

    // Furniture in center (x in 20..44, y in 20..44); buffer of identical pixels 15..49 for 11x11 filter
    for y in 0..h {
        for x in 0..w {
            let base_val = (120 + ((x * 2 + y * 3) % 40)) as u8;
            let in_buffer = (15..=49).contains(&x) && (15..=49).contains(&y);
            let in_furniture = (20..=44).contains(&x) && (20..=44).contains(&y);
            b1[y * w + x] = base_val;
            b2[y * w + x] = if in_buffer { base_val } else { 50 };
            if in_furniture {
                mask[y * w + x] = 255;
            }
        }
    }

    let res = calculate_ssim_pair(&b1, &b2, w, h, Some(&mask)).unwrap();
    println!("Rust Fixture 1: Global={}, Masked={}", res.global, res.masked);
    assert!(res.masked > 0.999, "Furniture region identical, masked SSIM must be ~1.0");
    assert!(res.global < 0.85, "Background changed, global SSIM must be lower");

    // Barrier 3 evaluation: effective SSIM is masked SSIM, which passes threshold 0.70
    let effective_ssim = res.masked;
    assert!(effective_ssim >= 0.70);
}

#[test]
fn test_fixture_2_change_inside_mask_fails_furniture_ssim() {
    let w = 64;
    let h = 64;
    let mut b1 = vec![0_u8; w * h];
    let mut b2 = vec![0_u8; w * h];
    let mut mask = vec![0_u8; w * h];

    for y in 0..h {
        for x in 0..w {
            let base_val = (120 + ((x * 2 + y * 3) % 40)) as u8;
            let in_furniture = (16..=48).contains(&x) && (16..=48).contains(&y);
            b1[y * w + x] = base_val;
            b2[y * w + x] = if in_furniture { 240 } else { base_val };
            if in_furniture {
                mask[y * w + x] = 255;
            }
        }
    }

    let res = calculate_ssim_pair(&b1, &b2, w, h, Some(&mask)).unwrap();
    println!("Rust Fixture 2: Global={}, Masked={}", res.global, res.masked);
    assert!(res.masked < 0.50, "Furniture heavily altered, masked SSIM must be < 0.50");

    // Barrier 3 evaluation: effective SSIM is masked SSIM, which fails threshold 0.70
    let effective_ssim = res.masked;
    assert!(effective_ssim < 0.70);
}

#[test]
fn test_fixture_4_geometry_preservation_both_sides_of_040() {
    let w = 64;
    let h = 64;
    let mut b1 = vec![0_u8; w * h];
    let mut b_below = vec![0_u8; w * h];
    let mut b_above = vec![0_u8; w * h];
    let mut mask = vec![0_u8; w * h];

    for y in 0..h {
        for x in 0..w {
            let base_val = (100 + ((x + y * 2) % 60)) as u8;
            let in_furniture = (12..=52).contains(&x) && (12..=52).contains(&y);
            b1[y * w + x] = base_val;
            b_below[y * w + x] = if in_furniture { 255 - base_val } else { base_val };
            b_above[y * w + x] = if in_furniture { base_val.saturating_add(65) } else { base_val };
            if in_furniture {
                mask[y * w + x] = 255;
            }
        }
    }

    let res_below = calculate_ssim_pair(&b1, &b_below, w, h, Some(&mask)).unwrap();
    let res_above = calculate_ssim_pair(&b1, &b_above, w, h, Some(&mask)).unwrap();

    println!("Rust Fixture 4: Below={}, Above={}", res_below.masked, res_above.masked);
    assert!(res_below.masked < 0.40, "Expected masked SSIM < 0.40");
    assert!(res_above.masked > 0.40, "Expected masked SSIM > 0.40");

    let aspect = 0.95; // > 0.85
    let geom_below = aspect > 0.85 && res_below.masked > 0.40;
    let geom_above = aspect > 0.85 && res_above.masked > 0.40;

    assert!(!geom_below, "Geometry preservation must be FALSE when furniture SSIM < 0.40");
    assert!(geom_above, "Geometry preservation must be TRUE when furniture SSIM > 0.40");
}

#[test]
fn test_fixture_5_structural_similarity_both_sides_of_070() {
    let w = 64;
    let h = 64;
    let mut b1 = vec![0_u8; w * h];
    let mut b_below = vec![0_u8; w * h];
    let mut b_above = vec![0_u8; w * h];
    let mut mask = vec![0_u8; w * h];

    for y in 0..h {
        for x in 0..w {
            let base_val = (110 + ((x + y * 2) % 50)) as u8;
            let in_furniture = (12..=52).contains(&x) && (12..=52).contains(&y);
            b1[y * w + x] = base_val;
            let altered_val = if x % 2 == 0 { base_val as i32 + 55 } else { base_val as i32 - 30 };
            b_below[y * w + x] = if in_furniture { altered_val.clamp(0, 255) as u8 } else { base_val };
            b_above[y * w + x] = if in_furniture { base_val.saturating_add(15) } else { base_val };
            if in_furniture {
                mask[y * w + x] = 255;
            }
        }
    }

    let res_below = calculate_ssim_pair(&b1, &b_below, w, h, Some(&mask)).unwrap();
    let res_above = calculate_ssim_pair(&b1, &b_above, w, h, Some(&mask)).unwrap();

    println!("Rust Fixture 5: Below={}, Above={}", res_below.masked, res_above.masked);
    assert!(res_below.masked < 0.70, "Expected masked SSIM < 0.70");
    assert!(res_above.masked >= 0.70, "Expected masked SSIM >= 0.70");

    let threshold = 0.70;
    let passed_below = res_below.masked >= threshold;
    let passed_above = res_above.masked >= threshold;

    assert!(!passed_below, "Must fail threshold 0.70");
    assert!(passed_above, "Must pass threshold 0.70");
}

#[test]
fn test_fixture_6_photographic_improvement_both_sides_of_0995() {
    let w = 64;
    let h = 64;
    let mut b1 = vec![0_u8; w * h];
    let mut b_below = vec![0_u8; w * h];
    let mut b_above = vec![0_u8; w * h];

    for y in 0..h {
        for x in 0..w {
            let base_val = (110 + ((x + y * 2) % 50)) as u8;
            b1[y * w + x] = base_val;
            b_below[y * w + x] = base_val.saturating_add(18);
            b_above[y * w + x] = base_val.saturating_add(1);
        }
    }

    let res_below = calculate_ssim_pair(&b1, &b_below, w, h, None).unwrap();
    let res_above = calculate_ssim_pair(&b1, &b_above, w, h, None).unwrap();

    println!("Rust Fixture 6: Below={}, Above={}", res_below.global, res_above.global);
    assert!(res_below.global < 0.995, "Expected SSIM < 0.995");
    assert!(res_above.global >= 0.995, "Expected SSIM >= 0.995");

    // Case A: Below 0.995 with sharpness and contrast gains -> Strong (2)
    let assess_below = assess_photographic_improvement(
        res_below.global, 0.30, 0.15, 12.0, 6.0, 0.0, 10.0, 10.0, true, false, false,
    );
    assert_eq!(assess_below, 2, "Expected Strong assessment");

    // Case B: Above 0.995 with negligible gains -> Insufficient (0)
    let assess_above = assess_photographic_improvement(
        res_above.global, 0.03, 0.01, 1.0, 0.5, 0.0, 10.0, 10.0, true, false, false,
    );
    assert_eq!(assess_above, 0, "Expected Insufficient assessment triggered by near-identical");
}
