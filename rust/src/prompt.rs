use serde::Deserialize;
use serde_json::Value;

mod compaction;
use std::{
    error::Error,
    ffi::OsStr,
    fmt::{self, Write},
    fs,
    path::Path,
};

const TEMPLATE: &str = include_str!("restoration-v4.txt");
const STRICT: u8 = 0;
const ADVISORY: u8 = 1;
const UNCERTAIN: u8 = 2;
const NL: &str = if cfg!(windows) { "\r\n" } else { "\n" };

pub fn tool(kind: &str, argument: Option<&OsStr>) -> Result<String, Box<dyn Error>> {
    if kind == "corrective" {
        let path = argument.ok_or("Missing corrective contract JSON path")?;
        return crate::corrective::render(&fs::read(Path::new(path))?);
    }
    let argument = argument
        .map(|value| value.to_str().ok_or("Prompt argument must be Unicode"))
        .transpose()?;
    let (template, parameter, value) = match (kind, argument) {
        ("analysis", Some("v1.0")) => (include_str!("prompt_templates/analysis-v1.txt"), "@@version@@", "v1.0"),
        ("analysis", version) => (include_str!("prompt_templates/analysis-v4.txt"), "@@version@@", version.unwrap_or("analysis-v4")),
        ("comparative", Some("v1.0")) => (include_str!("prompt_templates/validation-v1.txt"), "@@version@@", "v1.0"),
        ("comparative", version) => (include_str!("prompt_templates/validation-v4.txt"), "@@version@@", version.unwrap_or("validation-v4")),
        ("three-way", calibration) => (include_str!("prompt_templates/validation-three-way.txt"), "@@calibration@@", calibration.unwrap_or_default()),
        _ => return Err("Usage: --prompt analysis [version] | comparative [version] | three-way [calibration-id] | corrective <contract.json>".into()),
    };
    Ok(template
        .replace("\r\n", "\n")
        .replace('\n', NL)
        .replace(parameter, value))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Input {
    analysis: Analysis,
    local: compaction::LocalEvidence,
    color_locations: Vec<ColorLocation>,
    max_characters: usize,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Analysis {
    #[serde(default)]
    furniture_type: String,
    #[serde(default)]
    geometry_description: String,
    #[serde(default)]
    furniture_envelope_authority: u8,
    #[serde(default)]
    main_colors: Vec<String>,
    #[serde(default)]
    accent_colors: Vec<String>,
    #[serde(default)]
    main_materials: Vec<String>,
    #[serde(default)]
    components: Vec<Component>,
    #[serde(default)]
    component_cardinality_constraints: Vec<Cardinality>,
    #[serde(default)]
    hardware_absence_constraints: Vec<HardwareAbsence>,
    #[serde(default)]
    protected_absence_regions: Vec<OpenSpace>,
    #[serde(default)]
    persistent_scene_details: Vec<SceneDetail>,
    #[serde(default)]
    scene_color_references: Vec<SceneColor>,
    #[serde(default)]
    scene_objects: Vec<SceneObject>,
    #[serde(default)]
    removable_clutter: Vec<String>,
    #[serde(default)]
    protected_features: Vec<String>,
    #[serde(default)]
    uncertain_features: Vec<String>,
}

#[derive(Clone, Copy, Deserialize)]
struct Region {
    x: f64,
    y: f64,
    width: f64,
    height: f64,
}

impl fmt::Display for Region {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(
            f,
            "[{:.2},{:.2},{:.2},{:.2}]",
            self.x, self.y, self.width, self.height
        )
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Component {
    id: String,
    #[serde(rename = "type")]
    kind: String,
    #[serde(default)]
    is_structural: bool,
    #[serde(default)]
    color: String,
    #[serde(default)]
    material: String,
    #[serde(default)]
    description: String,
    #[serde(default)]
    region: Option<Region>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Cardinality {
    category: String,
    region: Region,
    strict: bool,
    side: String,
    deduplicated_count: usize,
    is_singleton_mechanism: bool,
}

#[derive(Deserialize)]
struct HardwareAbsence {
    region: Region,
    strict: bool,
    side: String,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct OpenSpace {
    region: Region,
    strict: bool,
    absence_type: String,
}

#[derive(Deserialize)]
struct SceneDetail {
    region: Region,
    strict: bool,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct SceneColor {
    protected: bool,
    authority: u8,
    color_conflict_detected: bool,
    hue_family: String,
    warm_cool_bias: String,
    role: String,
    region: Region,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct SceneObject {
    #[serde(default)]
    is_removable: bool,
    #[serde(default)]
    classification: u8,
    #[serde(default)]
    occlusion: u8,
    #[serde(default)]
    confidence: f64,
    #[serde(default)]
    description: String,
}

struct Assembly {
    authority: u8,
    protected: bool,
    member_region_ids: Vec<String>,
    member_count: usize,
    assembly_id: String,
    assembly_type: String,
    summary: String,
}

#[derive(Deserialize)]
struct ColorLocation {
    key: String,
    value: String,
}

macro_rules! line {
    ($output:expr) => { $output.push_str(NL) };
    ($output:expr, $($arguments:tt)*) => {{
        write!($output, $($arguments)*).expect("writing to a String is infallible");
        $output.push_str(NL);
    }};
}

pub fn render(input: &Value) -> Result<String, Box<dyn Error>> {
    let input = Input::deserialize(input)?;
    let analysis = &input.analysis;
    let compacted = compaction::compact(&input.local);
    let mut output = String::new();
    for part in TEMPLATE.lines() {
        match part {
            "@@clutter@@" => clutter(&mut output, analysis),
            "@@cardinality@@" => cardinality(&mut output, analysis),
            "@@hardware_absence@@" => hardware_absence(&mut output, analysis),
            "@@open_space@@" => open_space(&mut output, analysis),
            "@@strict_colors@@" => strict_colors(&mut output, analysis),
            "@@scene_details@@" => scene_details(&mut output, analysis),
            "@@contract@@" => furniture(&mut output, &input, &compacted),
            "@@advisory@@" => advisory(&mut output, analysis, &compacted.assemblies),
            "@@uncertain@@" => uncertain(&mut output, analysis),
            _ => line!(output, "{part}"),
        }
    }
    let length = output.encode_utf16().count();
    if input.max_characters == 0 || length > input.max_characters {
        return Err(format!("Restoration prompt length ({length} chars) exceeds the configured budget of {} characters.", input.max_characters).into());
    }
    Ok(output)
}

fn clutter(out: &mut String, a: &Analysis) {
    let candidates: Vec<_> = a
        .scene_objects
        .iter()
        .filter(|item| {
            item.is_removable
                && item.classification == 1
                && item.occlusion == 0
                && item.confidence >= 0.65
        })
        .map(|item| item.description.as_str())
        .collect();
    let names = if candidates.is_empty() {
        a.removable_clutter.join(", ")
    } else {
        candidates.join(", ")
    };
    if !candidates.is_empty() || !a.removable_clutter.is_empty() {
        line!(
            out,
            "LOCAL DETECTOR EVIDENCE (SUPPORTING ONLY; NOT THE CLEANUP GATE):"
        );
        line!(
            out,
            "- High-confidence removable-object candidates identified: {names}."
        );
        line!(out);
    }
}

fn cardinality(out: &mut String, a: &Analysis) {
    let mut derived: Vec<Cardinality> = Vec::new();
    let constraints = if a.component_cardinality_constraints.is_empty() {
        for component in a
            .components
            .iter()
            .filter(|item| !item.kind.trim().is_empty() && item.region.is_some())
        {
            if let Some(existing) = derived
                .iter_mut()
                .find(|item| item.category.eq_ignore_ascii_case(&component.kind))
            {
                existing.deduplicated_count += 1;
            } else {
                derived.push(Cardinality {
                    category: component.kind.clone(),
                    region: Region {
                        x: 0.0,
                        y: 0.0,
                        width: 0.0,
                        height: 0.0,
                    },
                    strict: true,
                    side: String::new(),
                    deduplicated_count: 1,
                    is_singleton_mechanism: false,
                });
            }
        }
        &derived
    } else {
        &a.component_cardinality_constraints
    };
    if constraints.is_empty() {
        return;
    }
    line!(
        out,
        "2. EXACT COMPONENT COUNT & HARDWARE ASYMMETRY PRESERVATION:"
    );
    for item in constraints.iter().filter(|item| item.strict) {
        if item.is_singleton_mechanism {
            line!(
                out,
                "- Exactly 1 {} is visually confirmed in {} on the {} side. There is NO corresponding mechanism on the opposite side. Preserve count = 1. Do not mirror, duplicate, complete, infer, or symmetrize this hardware mechanism.",
                item.category,
                item.region,
                item.side
            );
        } else {
            line!(
                out,
                "- Exactly {0} observed {1} component(s) exist in {2}. Preserve exactly {0}; do not add, duplicate, mirror, complete, or remove them.",
                item.deduplicated_count,
                item.category,
                item.region
            );
        }
    }
    line!(out);
}

fn hardware_absence(out: &mut String, a: &Analysis) {
    if a.hardware_absence_constraints.is_empty() {
        return;
    }
    line!(out, "3. NEGATIVE HARDWARE ABSENCE PRESERVATION:");
    line!(
        out,
        "Regions visually confirmed to have NO hardware mechanism must remain completely free of hardware. Do not invent or mirror hardware mechanisms across bilateral axes."
    );
    for item in a
        .hardware_absence_constraints
        .iter()
        .filter(|item| item.strict)
    {
        line!(
            out,
            "- Region {} on the {} side is visually confirmed EMPTY of any hardware mechanism (Observed count = 0). Do not invent, mirror, add, or complete any gas strut, support arm, hinge, or hardware mechanism in this region.",
            item.region,
            item.side
        );
    }
    line!(out);
}

fn open_space(out: &mut String, a: &Analysis) {
    if a.protected_absence_regions.is_empty() {
        return;
    }
    line!(out, "4. NEGATIVE SPACE PRESERVATION:");
    line!(
        out,
        "Regions identified as non-furniture/open scene must remain non-furniture/open scene. Do not extend the upper cabinet downward. Do not add: lower cabinet, shelf, panel, drawer, door, furniture volume into protected open space."
    );
    for item in a
        .protected_absence_regions
        .iter()
        .filter(|item| item.strict)
    {
        line!(
            out,
            "- Region {} is verified {}. Keep it non-furniture; do not extend a cabinet or add panels, shelves, drawers, doors, hardware, or any furniture volume there.",
            item.region,
            item.absence_type
        );
    }
    line!(out);
}

fn strict_colors(out: &mut String, a: &Analysis) {
    let mut colors = a
        .scene_color_references
        .iter()
        .filter(|item| {
            item.protected
                && item.authority == STRICT
                && !item.color_conflict_detected
                && !item
                    .hue_family
                    .eq_ignore_ascii_case("observed_surface_tone")
        })
        .peekable();
    if colors.peek().is_none() {
        return;
    }
    line!(
        out,
        "5. PERMANENT SCENE SURFACE COLOR PRESERVATION: [STRICT VERIFIED CONSTRAINTS]"
    );
    line!(
        out,
        "Permanent background surfaces (such as walls and ceilings) have an established real color identity. While photographic exposure, dynamic range, and clarity should be enhanced, their intrinsic color character must remain faithful."
    );
    for item in colors {
        line!(
            out,
            "- The {0} at {1} is a permanent {2} ({3} tone) surface. You may improve photographic exposure, cleanliness, and clarity, but PRESERVE its {3} color identity. STRICT PROHIBITION: Do NOT neutralize, bleach, or alter this {4} surface into an incorrect or neutralized color. The original wall color character must remain unmistakably {2}.",
            item.role,
            item.region,
            item.hue_family,
            item.warm_cool_bias,
            item.warm_cool_bias.to_lowercase()
        );
    }
    line!(out);
}

fn scene_details(out: &mut String, a: &Analysis) {
    if a.persistent_scene_details.is_empty() {
        return;
    }
    line!(out, "6. PERSISTENT SCENE DETAIL PRESERVATION:");
    line!(
        out,
        "Small real physical scene details identified near the furniture must remain present. Do not remove or paint over wall-mounted details or controls merely because they are visually small."
    );
    for item in a.persistent_scene_details.iter().filter(|item| item.strict) {
        line!(
            out,
            "- Preserve the visually distinct real scene detail at {}. Do not remove, smooth away, or replace it.",
            item.region
        );
    }
    line!(out);
}

fn furniture(out: &mut String, input: &Input, compacted: &compaction::Compacted) {
    let a = &input.analysis;
    line!(out, "7. FURNITURE CONTRACT TO PRESERVE EXACTLY:");
    if a.furniture_envelope_authority == STRICT {
        if !a.furniture_type.trim().is_empty() {
            line!(out, "- Furniture Type: {}", a.furniture_type);
        }
        if !a.geometry_description.trim().is_empty() {
            line!(out, "- Geometry & Layout: {}", a.geometry_description);
        }
    } else {
        line!(
            out,
            "- Geometry & Extent: Do not infer furniture outside clearly observed structural regions; use the entire original photograph as visual truth for complete furniture boundaries."
        );
    }
    if !a.main_colors.is_empty() {
        line!(
            out,
            "- Dominant Structural Colors: {}",
            a.main_colors.join(", ")
        );
    }
    if !a.accent_colors.is_empty() {
        line!(out, "- Accent Colors: {}", a.accent_colors.join(", "));
    }
    if !input.color_locations.is_empty() {
        line!(out, "- Color Spatial Constraints:");
        for item in &input.color_locations {
            line!(
                out,
                "  * {}: MUST REMAIN STRICTLY RESTRICTED TO {}. DO NOT SPREAD OR EXPAND THIS COLOR.",
                item.key,
                item.value
            );
        }
    }
    if !compacted.assemblies.is_empty() {
        let mut strict = compacted
            .assemblies
            .iter()
            .filter(|item| item.authority == STRICT)
            .peekable();
        if strict.peek().is_some() {
            line!(out, "- Strict Structural Assemblies (Verified Invariants):");
        }
        for item in strict {
            let members = &item.member_region_ids;
            let trace = match members.len() {
                0 => String::new(),
                1..=4 => format!(
                    " (Preserves {} local regions: {})",
                    item.member_count,
                    members.join(", ")
                ),
                _ => format!(
                    " (Preserves {} local regions: {}...)",
                    item.member_count,
                    members[..3].join(", ")
                ),
            };
            line!(
                out,
                "  * {} ({}) {}: {}{trace}",
                item.assembly_id,
                item.assembly_type,
                tag(item.protected),
                item.summary
            );
        }
        for item in a
            .components
            .iter()
            .filter(|item| {
                compacted
                    .individual_critical_region_ids
                    .iter()
                    .any(|id| id.eq_ignore_ascii_case(&item.id))
                    && !compacted
                        .assemblies
                        .iter()
                        .flat_map(|assembly| &assembly.member_region_ids)
                        .any(|id| id.eq_ignore_ascii_case(&item.id))
            })
            .take(10)
        {
            component(out, item);
        }
    } else if !a.components.is_empty() {
        line!(out, "- Structured Component Invariants:");
        for item in &a.components {
            component(out, item);
        }
    }
    if !a.protected_features.is_empty() {
        line!(out, "- Protected Features:");
        for item in &a.protected_features {
            line!(out, "  * {item}");
        }
    }
}

fn tag(structural: bool) -> &'static str {
    if structural {
        "[STRUCTURAL]"
    } else {
        "[ACCENT/DECORATIVE]"
    }
}

fn component(out: &mut String, item: &Component) {
    line!(
        out,
        "  * {} ({}) {}: Color must remain {}, Material must remain {}. {}",
        item.id,
        item.kind,
        tag(item.is_structural),
        item.color,
        item.material,
        item.description
    );
}

fn advisory(out: &mut String, analysis: &Analysis, assemblies: &[Assembly]) {
    let mut assemblies = assemblies
        .iter()
        .filter(|item| item.authority == ADVISORY)
        .peekable();
    if assemblies.peek().is_some() {
        line!(out, "- Advisory Structural Patterns:");
    }
    for item in assemblies {
        line!(out, "  * {}: {}", item.assembly_id, item.summary);
    }
    let mut colors = analysis
        .scene_color_references
        .iter()
        .filter(|item| {
            item.protected && item.authority == ADVISORY && !item.color_conflict_detected
        })
        .peekable();
    if colors.peek().is_some() {
        line!(out, "- Advisory Permanent Scene Colors:");
    }
    for item in colors {
        line!(
            out,
            "  * The {} at {} is an advisory {} surface. Preserve its authentic observed appearance.",
            item.role,
            item.region,
            item.hue_family
        );
    }
    if !analysis.main_materials.is_empty() {
        line!(
            out,
            "- Material Observations: {}",
            analysis.main_materials.join(", ")
        );
    }
}

fn uncertain(out: &mut String, a: &Analysis) {
    if a.furniture_envelope_authority == UNCERTAIN {
        line!(
            out,
            "- Furniture Envelope Localization: The furniture envelope could not be determined reliably from local analysis. Do not infer furniture outside clearly observed structural regions; use the entire original photograph as visual truth for full furniture extent."
        );
    }
    for item in a.scene_color_references.iter().filter(|item| {
        item.authority == UNCERTAIN
            || item.color_conflict_detected
            || item
                .hue_family
                .eq_ignore_ascii_case("observed_surface_tone")
    }) {
        line!(
            out,
            "- Surface Color Uncertainty: The {} color could not be determined reliably. Preserve the observed source color; do not recolor it. Source appearance at {} remains the absolute reference.",
            item.role.to_lowercase(),
            item.region
        );
    }
    for item in &a.uncertain_features {
        line!(out, "- {item}");
    }
}
