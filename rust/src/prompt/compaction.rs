use serde::Deserialize;

use super::{ADVISORY, Assembly, Region, STRICT, UNCERTAIN};

const VERIFIED: f64 = 0.70;
const PANEL: u8 = 0;
const HORIZONTAL: u8 = 1;
const VERTICAL: u8 = 2;
const RECTANGULAR: u8 = 3;
const SHELF: u8 = 4;
const DOOR: u8 = 5;
const DRAWER: u8 = 6;
const ENVELOPE: u8 = 7;

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
pub(super) struct LocalEvidence {
    furniture_bounds: Option<Region>,
    furniture_envelope_authority: u8,
    structural_regions: Vec<StructuralRegion>,
    hardware_candidates: Vec<Hardware>,
}

fn deserialize_region_type<'de, D>(deserializer: D) -> Result<u8, D::Error>
where
    D: serde::Deserializer<'de>,
{
    struct RegionTypeVisitor;

    impl<'de> serde::de::Visitor<'de> for RegionTypeVisitor {
        type Value = u8;

        fn expecting(&self, formatter: &mut std::fmt::Formatter) -> std::fmt::Result {
            formatter.write_str("a u8 integer or a structural region type string")
        }

        fn visit_u64<E>(self, value: u64) -> Result<u8, E>
        where
            E: serde::de::Error,
        {
            Ok(value as u8)
        }

        fn visit_i64<E>(self, value: i64) -> Result<u8, E>
        where
            E: serde::de::Error,
        {
            Ok(value as u8)
        }

        fn visit_str<E>(self, value: &str) -> Result<u8, E>
        where
            E: serde::de::Error,
        {
            match value {
                "StructuralPanelCandidate" => Ok(0),
                "HorizontalDivision" => Ok(1),
                "VerticalDivision" => Ok(2),
                "RectangularComponentCandidate" => Ok(3),
                "ShelfCandidate" => Ok(4),
                "DoorLikeRegion" => Ok(5),
                "DrawerLikeRegion" => Ok(6),
                "LargeFurnitureRegion" => Ok(7),
                _ => Ok(8),
            }
        }
    }

    deserializer.deserialize_any(RegionTypeVisitor)
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct StructuralRegion {
    id: String,
    region: Region,
    #[serde(deserialize_with = "deserialize_region_type")]
    region_type: u8,
    confidence: f64,
}

#[derive(Deserialize)]
struct Hardware {
    id: String,
    region: Region,
    confidence: f64,
    orientation: String,
}

pub(super) struct Compacted {
    pub(super) assemblies: Vec<Assembly>,
    pub(super) individual_critical_region_ids: Vec<String>,
}

impl Region {
    fn right(self) -> f64 {
        self.x + self.width
    }
    fn bottom(self) -> f64 {
        self.y + self.height
    }
}

fn coordinates(region: Region) -> String {
    format!(
        "[{:.2}, {:.2}, {:.2}, {:.2}]",
        region.x, region.y, region.width, region.height
    )
}

fn enclosing(regions: &[&StructuralRegion]) -> Region {
    let first = regions[0].region;
    let (x, y, right, bottom) = regions.iter().fold(
        (first.x, first.y, first.right(), first.bottom()),
        |(x, y, right, bottom), member| {
            (
                x.min(member.region.x),
                y.min(member.region.y),
                right.max(member.region.right()),
                bottom.max(member.region.bottom()),
            )
        },
    );
    Region {
        x,
        y,
        width: right - x,
        height: bottom - y,
    }
}

pub(super) fn compact(input: &LocalEvidence) -> Compacted {
    let mut output = Compacted {
        assemblies: Vec::new(),
        individual_critical_region_ids: Vec::new(),
    };
    let authority = input.furniture_envelope_authority;
    let envelope = coordinates(input.furniture_bounds.unwrap_or(Region {
        x: 0.05,
        y: 0.05,
        width: 0.9,
        height: 0.9,
    }));
    let members: Vec<_> = input
        .structural_regions
        .iter()
        .filter(|item| item.region_type == ENVELOPE)
        .map(|item| item.id.clone())
        .collect();
    let summary = if authority == UNCERTAIN {
        format!(
            "Furniture envelope coverage from local analysis is incomplete/uncertain {envelope}. Do NOT restrict furniture to this partial region. Use the entire original photograph as visual truth for full furniture extent."
        )
    } else {
        format!(
            "Preserve overall furniture structural envelope and outer geometry at {envelope}. Maintain strict aspect ratio and boundary continuity."
        )
    };
    output.assemblies.push(Assembly {
        authority,
        protected: authority == STRICT,
        member_count: members.len().max(1),
        member_region_ids: members,
        assembly_id: "assembly_envelope".into(),
        assembly_type: "structural_assembly".into(),
        summary,
    });

    for group in [HORIZONTAL, VERTICAL, DRAWER, DOOR, PANEL] {
        let mut regions: Vec<_> = input
            .structural_regions
            .iter()
            .filter(|item| match group {
                HORIZONTAL => matches!(item.region_type, HORIZONTAL | SHELF),
                PANEL => matches!(item.region_type, PANEL | RECTANGULAR),
                _ => item.region_type == group,
            })
            .collect();
        regions.sort_by(|a, b| match group {
            HORIZONTAL | PANEL => a
                .region
                .y
                .total_cmp(&b.region.y)
                .then_with(|| a.region.x.total_cmp(&b.region.x)),
            VERTICAL => a
                .region
                .x
                .total_cmp(&b.region.x)
                .then_with(|| a.region.y.total_cmp(&b.region.y)),
            DOOR => a.region.x.total_cmp(&b.region.x),
            _ => a.region.y.total_cmp(&b.region.y),
        });
        let count = regions.len();
        if count == 1 {
            output
                .individual_critical_region_ids
                .push(regions[0].id.clone());
        } else if count > 1 {
            let box_text = coordinates(enclosing(&regions));
            let confidence = regions.iter().map(|item| item.confidence).sum::<f64>() / count as f64;
            let strict = authority == STRICT && confidence >= VERIFIED;
            let (id, kind, summary) = match group {
                HORIZONTAL => (
                    "assembly_h_divisions",
                    "horizontal_division_group",
                    format!(
                        "Preserve the pattern of {count} parallel horizontal structural divisions and shelf boundaries across {box_text}. Preserve their exact alignment, vertical positions, spacing, and component boundaries without adding or removing divisions."
                    ),
                ),
                VERTICAL => (
                    "assembly_v_divisions",
                    "vertical_division_group",
                    format!(
                        "Preserve the pattern of {count} parallel vertical structural divisions and panel seams across {box_text}. Maintain their relative horizontal positions, vertical alignment, and spacing with zero structural redesign."
                    ),
                ),
                DRAWER => (
                    "assembly_drawer_stack",
                    "drawer_stack_group",
                    format!(
                        "Preserve the stack of {count} drawer-like structural regions across {box_text}. Keep their count, relative heights, horizontal alignment, and reveal seams exactly as observed."
                    ),
                ),
                DOOR => (
                    "assembly_repeated_panels",
                    "repeated_panel_group",
                    format!(
                        "Preserve the set of {count} door-like panel regions across {box_text}. Maintain their widths, vertical orientation, alignment, and separation without modification."
                    ),
                ),
                _ => (
                    "assembly_structural_panels",
                    "structural_assembly",
                    format!(
                        "Preserve the assembly of {count} structural panel divisions across {box_text}. Zero component addition or removal."
                    ),
                ),
            };
            output.assemblies.push(Assembly {
                authority: if strict { STRICT } else { ADVISORY },
                protected: strict,
                member_count: count,
                member_region_ids: regions.iter().map(|item| item.id.clone()).collect(),
                assembly_id: id.into(),
                assembly_type: kind.into(),
                summary,
            });
        }
    }

    compact_hardware(&mut output, input);
    output
        .assemblies
        .sort_by(|a, b| a.assembly_id.cmp(&b.assembly_id));
    output
}

fn compact_hardware(output: &mut Compacted, input: &LocalEvidence) {
    let bounds = input.furniture_bounds.unwrap_or(Region {
        x: 0.1,
        y: 0.15,
        width: 0.8,
        height: 0.7,
    });
    let mid = bounds.x + bounds.width / 2.0;
    let right = |region: Region| region.x > mid && region.right() > bounds.right() - 0.22;
    let left = |region: Region| region.right() < mid && region.x < bounds.x + 0.22;
    let mut hardware: Vec<_> = input.hardware_candidates.iter().collect();
    hardware.sort_by(|a, b| {
        a.region
            .y
            .total_cmp(&b.region.y)
            .then_with(|| a.region.x.total_cmp(&b.region.x))
    });
    let mut non_singletons = Vec::new();
    for item in &hardware {
        let on_right = right(item.region);
        let on_left = left(item.region);
        let tall = item.orientation == "vertical" && item.region.height > item.region.width * 1.3;
        let has_opposite = hardware.iter().any(|other| {
            other.id != item.id
                && (other.region.y - item.region.y).abs() < 0.15
                && ((on_right && left(other.region)) || (on_left && right(other.region)))
                && other.orientation == "vertical"
                && other.region.height >= item.region.height * 0.55
                && other.region.width >= item.region.width * 0.40
        });
        if (on_right || on_left) && tall && item.confidence >= VERIFIED && !has_opposite {
            output.individual_critical_region_ids.push(item.id.clone());
        } else {
            non_singletons.push(*item);
        }
    }

    let verified: Vec<_> = non_singletons
        .iter()
        .filter(|item| item.confidence >= VERIFIED)
        .collect();
    let count = verified.len();
    if count >= 2 {
        output.assemblies.push(Assembly { authority: STRICT, protected: true, member_count: count,
            member_region_ids: verified.iter().map(|item| item.id.clone()).collect(), assembly_id: "assembly_hardware_candidates".into(),
            assembly_type: "hardware_candidate_group".into(), summary: format!("Preserve the set of {count} observed elongated hardware candidates across the drawer/door assembly. Keep their count, approximate positions, orientations, spacing, and metallic appearance unchanged. Do not add, remove, merge, or redesign any of them.") });
    } else if let Some(single) = verified.first() {
        output
            .individual_critical_region_ids
            .push(single.id.clone());
    } else if let [single] = non_singletons.as_slice() {
        output
            .individual_critical_region_ids
            .push(single.id.clone());
    }
}
