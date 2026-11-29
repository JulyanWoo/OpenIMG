use serde::Serialize;

pub const DESCRIPTOR_BYTES: usize = 32;

#[derive(Debug, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct DescriptorMatch {
    pub query_idx: usize,
    pub train_idx: usize,
    pub distance: u32,
}

pub fn cross_checked(original: &[u8], candidate: &[u8]) -> Vec<DescriptorMatch> {
    let original = unpack(original);
    let candidate = unpack(candidate);
    if original.is_empty() || candidate.is_empty() {
        return Vec::new();
    }
    let mut forward = vec![(0, u32::MAX); original.len()];
    let mut reverse = vec![(0, u32::MAX); candidate.len()];
    for (query, left) in original.iter().enumerate() {
        for (train, right) in candidate.iter().enumerate() {
            let distance = (left[0] ^ right[0]).count_ones()
                + (left[1] ^ right[1]).count_ones()
                + (left[2] ^ right[2]).count_ones()
                + (left[3] ^ right[3]).count_ones();
            if distance < forward[query].1 {
                forward[query] = (train, distance);
            }
            if distance < reverse[train].1 {
                reverse[train] = (query, distance);
            }
        }
    }
    forward
        .into_iter()
        .enumerate()
        .filter_map(|(query_idx, (train_idx, distance))| {
            (reverse[train_idx].0 == query_idx).then_some(DescriptorMatch {
                query_idx,
                train_idx,
                distance,
            })
        })
        .collect()
}

fn unpack(bytes: &[u8]) -> Vec<[u64; 4]> {
    bytes
        .chunks_exact(DESCRIPTOR_BYTES)
        .map(|descriptor| {
            std::array::from_fn(|index| {
                let offset = index * 8;
                u64::from_le_bytes(
                    descriptor[offset..offset + 8]
                        .try_into()
                        .expect("eight descriptor bytes"),
                )
            })
        })
        .collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn keeps_first_ties_and_requires_mutual_nearest_neighbors() {
        let before = [[0; 32], [0; 32], [255; 32]].concat();
        let after = [[255; 32], [1; 32], [1; 32]].concat();
        assert_eq!(
            cross_checked(&before, &after),
            vec![
                DescriptorMatch {
                    query_idx: 0,
                    train_idx: 1,
                    distance: 32
                },
                DescriptorMatch {
                    query_idx: 2,
                    train_idx: 0,
                    distance: 0
                },
            ]
        );
    }
}
