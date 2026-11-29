use serde::Deserialize;
use serde_json::{Value, json};

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Sample {
    original_l: f64,
    original_a: f64,
    original_b: f64,
    restored_l: f64,
    restored_a: f64,
    restored_b: f64,
    protect_warm_color: bool,
}

pub fn assess(sample: Sample) -> Value {
    let dl = sample.restored_l - sample.original_l;
    let da = sample.restored_a - sample.original_a;
    let db = sample.restored_b - sample.original_b;
    let delta_e = (dl * dl + da * da + db * db).sqrt();
    let chroma = |a: f64, b: f64| (a * a + b * b).sqrt();
    let original_chroma = chroma(sample.original_a, sample.original_b);
    let restored_chroma = chroma(sample.restored_a, sample.restored_b);
    let chroma_ratio = restored_chroma / original_chroma.max(0.5);
    let hue = |a: f64, b: f64| (b.atan2(a) * (180.0 / std::f64::consts::PI) + 360.0) % 360.0;
    let hue_shift = (hue(sample.restored_a, sample.restored_b)
        - hue(sample.original_a, sample.original_b))
    .abs();
    let hue_shift = hue_shift.min(360.0 - hue_shift);
    let warm_color = sample.protect_warm_color && original_chroma >= 1.2;
    let neutralized = warm_color
        && (chroma_ratio < 0.45
            || (sample.restored_b <= 1.0 && restored_chroma <= 1.5 && dl > 0.0));
    let radical_hue_shift = warm_color && hue_shift > 45.0 && restored_chroma >= 2.5;
    let color_identity_preserved = !neutralized && !radical_hue_shift;
    json!({
        "deltaE": delta_e, "hueShift": hue_shift, "chromaRatio": chroma_ratio,
        "warmCoolBiasDelta": (sample.restored_b - sample.restored_a) - (sample.original_b - sample.original_a),
        "lightnessChange": dl, "originalChroma": original_chroma, "restoredChroma": restored_chroma,
        "neutralized": neutralized, "radicalHueShift": radical_hue_shift,
        "colorIdentityPreserved": color_identity_preserved
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn warm_scene_can_get_brighter_without_being_neutralized() {
        let sample = Sample {
            original_l: 55.0,
            original_a: 4.0,
            original_b: 10.0,
            restored_l: 75.0,
            restored_a: 4.0,
            restored_b: 10.0,
            protect_warm_color: true,
        };
        let brightened = assess(sample);
        assert_eq!(brightened["neutralized"], false);
        assert_eq!(brightened["lightnessChange"], 20.0);
        let neutral = Sample {
            original_l: 55.0,
            original_a: 4.0,
            original_b: 10.0,
            restored_l: 75.0,
            restored_a: 0.0,
            restored_b: 0.0,
            protect_warm_color: true,
        };
        assert_eq!(assess(neutral)["neutralized"], true);
    }
}
