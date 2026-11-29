use std::{error::Error, fs, path::Path};

use image::{DynamicImage, ImageDecoder, ImageReader, imageops::FilterType};
use ort::{session::Session, value::Tensor};
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};

const SIZE: u32 = 640;
const CLASSES: usize = 80;
const MODEL_SHA256: &str = "634279b40c07c6391472c51ad45b81ebc48706a9a1fe72dd3396322acd0c053b";

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
struct Manifest {
    model_sha256: String,
    model_file: String,
    classes_file: String,
    input_size: String,
}

#[derive(Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Detection {
    pub id: String,
    pub class_name: String,
    pub confidence: f32,
    pub region: Region,
    pub source: &'static str,
}

pub struct DetectionResult {
    pub detections: Vec<Detection>,
    pub model_info: serde_json::Value,
}

#[derive(Clone, Copy, Serialize)]
pub struct Region {
    pub x: f32,
    pub y: f32,
    pub width: f32,
    pub height: f32,
}

impl Region {
    fn iou(self, other: Self) -> f32 {
        let intersection_width =
            (self.x + self.width).min(other.x + other.width) - self.x.max(other.x);
        let intersection_height =
            (self.y + self.height).min(other.y + other.height) - self.y.max(other.y);
        let intersection = intersection_width.max(0.0) * intersection_height.max(0.0);
        intersection / (self.width * self.height + other.width * other.height - intersection)
    }
}

struct Letterbox {
    width: f32,
    height: f32,
    scale: f32,
    pad_x: u32,
    pad_y: u32,
}

impl Letterbox {
    fn prepare(image: DynamicImage) -> (Self, Vec<f32>) {
        let width = image.width() as f32;
        let height = image.height() as f32;
        let scale = SIZE as f32 / width.max(height);
        let scaled_width = (width * scale).round_ties_even().max(1.0) as u32;
        let scaled_height = (height * scale).round_ties_even().max(1.0) as u32;
        let pad_x = (SIZE - scaled_width) / 2;
        let pad_y = (SIZE - scaled_height) / 2;
        let resized = image::imageops::resize(
            &image.into_rgb8(),
            scaled_width,
            scaled_height,
            FilterType::Triangle,
        );
        let stride = (SIZE * SIZE) as usize;
        let mut data = vec![114.0 / 255.0; stride * 3];
        for (x, y, pixel) in resized.enumerate_pixels() {
            let offset = ((y + pad_y) * SIZE + x + pad_x) as usize;
            for (channel, value) in pixel.0.into_iter().enumerate() {
                data[channel * stride + offset] = f32::from(value) / 255.0;
            }
        }
        (
            Self {
                width,
                height,
                scale,
                pad_x,
                pad_y,
            },
            data,
        )
    }

    fn region(&self, [cx, cy, width, height]: [f32; 4]) -> Region {
        let x = ((cx - width / 2.0 - self.pad_x as f32) / self.scale / self.width).clamp(0.0, 1.0);
        let y =
            ((cy - height / 2.0 - self.pad_y as f32) / self.scale / self.height).clamp(0.0, 1.0);
        Region {
            x,
            y,
            width: (width / self.scale / self.width).clamp(0.0, 1.0 - x),
            height: (height / self.scale / self.height).clamp(0.0, 1.0 - y),
        }
    }
}

pub fn detect(
    original: &Path,
    model_dir: &Path,
    runtime: &Path,
) -> Result<DetectionResult, Box<dyn Error>> {
    let manifest_bytes = fs::read(model_dir.join("model_manifest.json"))?;
    let manifest: Manifest = serde_json::from_slice(&manifest_bytes)?;
    if manifest.model_file != "yolo11n.onnx"
        || manifest.classes_file != "classes.json"
        || manifest.input_size != "640x640"
        || !manifest.model_sha256.eq_ignore_ascii_case(MODEL_SHA256)
    {
        return Err("Unsupported YOLO model manifest".into());
    }
    let model = fs::read(model_dir.join("yolo11n.onnx"))?;
    if format!("{:x}", Sha256::digest(&model)) != MODEL_SHA256 {
        return Err("The YOLO model does not match its reference SHA-256".into());
    }
    let classes: Vec<String> = serde_json::from_slice(&fs::read(model_dir.join("classes.json"))?)?;
    if classes.len() != CLASSES {
        return Err("The YOLO label file must contain 80 COCO classes".into());
    }

    let mut decoder = ImageReader::open(original)?
        .with_guessed_format()?
        .into_decoder()?;
    let orientation = decoder.orientation()?;
    let mut image = DynamicImage::from_decoder(decoder)?;
    image.apply_orientation(orientation);
    let (letterbox, data) = Letterbox::prepare(image);

    let environment = ort::init_from(runtime.canonicalize()?)?
        .with_telemetry(false)
        .build()?;
    let mut session = Session::builder(&environment)?.commit_from_memory(&model)?;
    let input = Tensor::from_array(([1, 3, SIZE as usize, SIZE as usize], data))?;
    let outputs = session.run(ort::inputs!["images" => input])?;
    let (_, output) = outputs.iter().next().ok_or("Missing YOLO output")?;
    let (shape, data) = output.try_extract_tensor::<f32>()?;
    Ok(DetectionResult {
        detections: decode(shape, data, &classes, &letterbox)?,
        model_info: serde_json::from_slice(&manifest_bytes)?,
    })
}

fn decode(
    shape: &[i64],
    data: &[f32],
    classes: &[String],
    letterbox: &Letterbox,
) -> Result<Vec<Detection>, Box<dyn Error>> {
    let channels = (CLASSES + 4) as i64;
    let (predictions, channels_first) = match shape {
        [1, c, n] if *c == channels && *n > 0 => (*n as usize, true),
        [1, n, c] if *c == channels && *n > 0 => (*n as usize, false),
        _ => return Err("Unsupported YOLO output dimensions".into()),
    };
    if predictions.checked_mul(channels as usize) != Some(data.len()) {
        return Err("Invalid YOLO output length".into());
    }
    let mut candidates = Vec::new();
    for row in 0..predictions {
        let at = |column| {
            if channels_first {
                data[column * predictions + row]
            } else {
                data[row * channels as usize + column]
            }
        };
        let mut best = (0, 0.0);
        for class in 0..CLASSES {
            let score = at(class + 4);
            if score.is_finite() && score > best.1 {
                best = (class, score);
            }
        }
        let bounds = [at(0), at(1), at(2), at(3)];
        if best.1 >= 0.25 && bounds.iter().all(|value| value.is_finite()) {
            let region = letterbox.region(bounds);
            if region.width * region.height > 0.001 {
                candidates.push((best.0, best.1, region));
            }
        }
    }
    candidates.sort_by(|left, right| right.1.total_cmp(&left.1));
    let mut kept: Vec<(usize, f32, Region)> = Vec::new();
    for candidate in candidates {
        if !kept
            .iter()
            .any(|entry| entry.0 == candidate.0 && entry.2.iou(candidate.2) > 0.45)
        {
            kept.push(candidate);
        }
    }
    Ok(kept
        .into_iter()
        .enumerate()
        .map(|(index, (class, score, region))| Detection {
            id: format!("obj_{}", index + 1),
            class_name: classes[class].clone(),
            confidence: (score * 1000.0).round_ties_even() / 1000.0,
            region,
            source: "OnnxDetector",
        })
        .collect())
}
