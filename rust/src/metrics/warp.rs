const FRACTION: i32 = 32;

pub fn linear_bgr(
    source: &[u8],
    source_size: (usize, usize),
    target_size: (usize, usize),
    matrix: &[f64],
) -> Result<Vec<u8>, &'static str> {
    let (width, height) = target_size;
    if source.len() != source_size.0 * source_size.1 * 3
        || source.is_empty()
        || width == 0
        || height == 0
        || matrix.iter().any(|value| !value.is_finite())
    {
        return Err("Invalid native registration warp");
    }
    let mut destination = vec![0; width * height * 3];
    match matrix {
        &[a, b, tx, c, d, ty] => {
            let determinant = a * d - b * c;
            let inverse_scale = if determinant == 0.0 {
                0.0
            } else {
                1.0 / determinant
            };
            let inverse = [
                d * inverse_scale,
                b * -inverse_scale,
                c * -inverse_scale,
                a * inverse_scale,
            ];
            let translation = [
                -inverse[0] * tx - inverse[1] * ty,
                -inverse[2] * tx - inverse[3] * ty,
            ];
            let columns: Vec<_> = (0..width)
                .map(|x| {
                    (
                        round_coordinate(inverse[0] * x as f64 * 1024.0),
                        round_coordinate(inverse[2] * x as f64 * 1024.0),
                    )
                })
                .collect();
            for (y, row) in destination.chunks_exact_mut(width * 3).enumerate() {
                let x0 = round_coordinate((inverse[1] * y as f64 + translation[0]) * 1024.0)
                    .wrapping_add(16);
                let y0 = round_coordinate((inverse[3] * y as f64 + translation[1]) * 1024.0)
                    .wrapping_add(16);
                for (pixel, &(dx, dy)) in row.chunks_exact_mut(3).zip(&columns) {
                    sample(
                        source,
                        source_size,
                        x0.wrapping_add(dx) >> 5,
                        y0.wrapping_add(dy) >> 5,
                        pixel,
                    );
                }
            }
        }
        &[a, b, tx, c, d, ty, p, q, w] => {
            // The perspective matrix is supplied in inverse-map orientation.
            let block_width = (1024 / height.min(16)).min(width);
            for (y, row) in destination.chunks_exact_mut(width * 3).enumerate() {
                for (block, block_pixels) in row.chunks_mut(block_width * 3).enumerate() {
                    let (x0, y0) = ((block * block_width) as f64, y as f64);
                    let x_base = a * x0 + b * y0 + tx;
                    let y_base = c * x0 + d * y0 + ty;
                    let w_base = p * x0 + q * y0 + w;
                    for (offset, pixel) in block_pixels.chunks_exact_mut(3).enumerate() {
                        let x = offset as f64;
                        let weight = w_base + p * x;
                        let scale = if weight == 0.0 {
                            0.0
                        } else {
                            f64::from(FRACTION) / weight
                        };
                        sample(
                            source,
                            source_size,
                            round_coordinate((x_base + a * x) * scale),
                            round_coordinate((y_base + c * x) * scale),
                            pixel,
                        );
                    }
                }
            }
        }
        _ => return Err("Invalid registration warp matrix shape"),
    }
    Ok(destination)
}

fn round_coordinate(value: f64) -> i32 {
    value.round_ties_even() as i32
}

fn sample(source: &[u8], (width, height): (usize, usize), x: i32, y: i32, pixel: &mut [u8]) {
    let (base_x, base_y) = (x.div_euclid(FRACTION), y.div_euclid(FRACTION));
    let (fx, fy) = (x.rem_euclid(FRACTION), y.rem_euclid(FRACTION));
    let mut accumulated = [0; 3];
    for (dy, wy) in [(0, FRACTION - fy), (1, fy)] {
        for (dx, wx) in [(0, FRACTION - fx), (1, fx)] {
            let (x, y) = (base_x + dx, base_y + dy);
            if x >= 0 && y >= 0 && (x as usize) < width && (y as usize) < height {
                let start = (y as usize * width + x as usize) * 3;
                for (sum, &channel) in accumulated.iter_mut().zip(&source[start..start + 3]) {
                    *sum += i32::from(channel) * wx * wy;
                }
            }
        }
    }
    for (channel, sum) in pixel.iter_mut().zip(accumulated) {
        *channel = ((sum + 512) >> 10) as u8;
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn interpolates_bgr_against_a_black_border() {
        let bgr = [100, 120, 140, 200, 220, 240];
        let affine = [1.0, 0.0, 0.5, 0.0, 1.0, 0.0];
        let inverse_perspective = [1.0, 0.0, -0.5, 0.0, 1.0, 0.0, 0.0, 0.0, 1.0];
        for matrix in [&affine[..], &inverse_perspective[..]] {
            assert_eq!(
                linear_bgr(&bgr, (2, 1), (2, 1), matrix).unwrap(),
                [50, 60, 70, 150, 170, 190]
            );
        }
    }
}
