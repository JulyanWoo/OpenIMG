pub(super) fn similarity(original: &[u8], aligned: &[u8], mask: &[u8]) -> f64 {
    let original_threshold = otsu_threshold(original);
    let aligned_threshold = otsu_threshold(aligned);
    let mut intersection = 0;
    let mut union = 0;
    for ((&before, &after), &region) in original.iter().zip(aligned).zip(mask) {
        if region != 0 {
            let before = before > original_threshold;
            let after = after > aligned_threshold;
            intersection += usize::from(before && after);
            union += usize::from(before || after);
        }
    }
    if union == 0 {
        1.0
    } else {
        intersection as f64 / union as f64
    }
}

pub(super) fn otsu_threshold(image: &[u8]) -> u8 {
    let mut histogram = [0u32; 256];
    for &pixel in image {
        histogram[usize::from(pixel)] += 1;
    }
    let scale = 1.0 / image.len() as f64;
    let mean = histogram
        .iter()
        .enumerate()
        .map(|(level, &count)| level as f64 * f64::from(count))
        .sum::<f64>()
        * scale;
    let mut background_weight = 0.0;
    let mut background_mean = 0.0;
    let mut best_variance = 0.0;
    let mut threshold = 0;
    let epsilon = f64::from(f32::EPSILON);
    for (level, count) in histogram.into_iter().enumerate() {
        let weight = f64::from(count) * scale;
        let previous_moment = background_mean * background_weight;
        background_weight += weight;
        let foreground_weight = 1.0 - background_weight;
        // Match OpenCV's 8-bit Otsu class guards and first-maximum rule.
        if background_weight.min(foreground_weight) < epsilon
            || background_weight.max(foreground_weight) > 1.0 - epsilon
        {
            background_mean = previous_moment;
            continue;
        }
        background_mean = (previous_moment + level as f64 * weight) / background_weight;
        let foreground_mean = (mean - background_weight * background_mean) / foreground_weight;
        let separation = background_mean - foreground_mean;
        let variance = background_weight * foreground_weight * separation * separation;
        if variance > best_variance {
            best_variance = variance;
            threshold = level as u8;
        }
    }
    threshold
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn thresholds_full_images_before_masking() {
        assert_eq!(
            similarity(&[0, 40, 90, 0], &[0, 90, 90, 0], &[0, 255, 255, 0]),
            0.5
        );
    }

    #[test]
    fn empty_union_is_identical() {
        assert_eq!(similarity(&[0, 90], &[90, 0], &[0, 0]), 1.0);
        assert_eq!(similarity(&[0, 0], &[0, 0], &[255, 255]), 1.0);
    }
}
