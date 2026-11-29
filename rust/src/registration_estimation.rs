use std::{
    error::Error,
    ffi::{CStr, c_void},
    io,
    marker::PhantomData,
    os::windows::ffi::OsStrExt,
    ptr::{self, NonNull},
};

use serde::{Deserialize, Serialize};

type Pointer = *mut c_void;
type Delete = unsafe extern "C" fn(Pointer) -> i32;
type Property = unsafe extern "C" fn(Pointer, *mut i32) -> i32;
type Affine =
    unsafe extern "C" fn(Pointer, Pointer, Pointer, i32, f64, u64, f64, u64, *mut Pointer) -> i32;
type Homography =
    unsafe extern "C" fn(Pointer, Pointer, i32, f64, Pointer, i32, f64, *mut Pointer) -> i32;

#[link(name = "kernel32")]
unsafe extern "system" {
    fn LoadLibraryExW(path: *const u16, file: Pointer, flags: u32) -> Pointer;
    fn GetProcAddress(module: Pointer, name: *const i8) -> Pointer;
    fn FreeLibrary(module: Pointer) -> i32;
}

struct Library(NonNull<c_void>);

impl Library {
    fn open() -> io::Result<Self> {
        let path = crate::opencv::OpenCv::locate_dll()
            .map_err(|e| io::Error::new(io::ErrorKind::NotFound, e.to_string()))?;
        let wide: Vec<_> = path.as_os_str().encode_wide().chain([0]).collect();
        // Resolve transitive DLLs from this library's directory or System32.
        let handle = unsafe { LoadLibraryExW(wide.as_ptr(), ptr::null_mut(), 0x0000_0900) };
        NonNull::new(handle)
            .map(Self)
            .ok_or_else(io::Error::last_os_error)
    }

    fn symbol(&self, name: &CStr) -> io::Result<Pointer> {
        let symbol = unsafe { GetProcAddress(self.0.as_ptr(), name.as_ptr()) };
        NonNull::new(symbol)
            .map(NonNull::as_ptr)
            .ok_or_else(io::Error::last_os_error)
    }
}

impl Drop for Library {
    fn drop(&mut self) {
        unsafe { FreeLibrary(self.0.as_ptr()) };
    }
}

struct Handle<'a> {
    pointer: NonNull<c_void>,
    delete: Delete,
    library: PhantomData<&'a Library>,
}

impl Handle<'_> {
    fn ptr(&self) -> Pointer {
        self.pointer.as_ptr()
    }
}

impl Drop for Handle<'_> {
    fn drop(&mut self) {
        unsafe { (self.delete)(self.ptr()) };
    }
}

fn status(code: i32) -> Result<(), Box<dyn Error>> {
    if code == 0 {
        return Ok(());
    }
    Err(format!("OpenCV registration returned error status {code}").into())
}

fn handle(
    _: &Library,
    delete: Delete,
    create: impl FnOnce(*mut Pointer) -> i32,
) -> Result<Handle<'_>, Box<dyn Error>> {
    let mut pointer = ptr::null_mut();
    let code = create(&mut pointer);
    let result = NonNull::new(pointer).map(|pointer| Handle {
        pointer,
        delete,
        library: PhantomData,
    });
    status(code)?;
    result.ok_or_else(|| "OpenCV registration returned a null handle".into())
}

#[derive(Deserialize)]
pub struct Correspondences {
    pub original: Vec<[f32; 2]>,
    pub candidate: Vec<[f32; 2]>,
}

#[derive(Clone, Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Estimate {
    pub model: u8,
    pub matrix: Vec<f64>,
    pub confidence: f64,
    pub scale: f64,
    pub aspect_consistency: f64,
}

pub fn estimate(mut points: Correspondences) -> Result<Estimate, Box<dyn Error>> {
    let count = points.original.len();
    if !(10..=200).contains(&count)
        || points.candidate.len() != count
        || points
            .original
            .iter()
            .chain(&points.candidate)
            .flatten()
            .any(|p| !p.is_finite())
    {
        return Err("Invalid registration correspondences".into());
    }

    let library = Library::open()?;
    // The signatures match the OpenCvSharpExtern ABI pinned by the worker project.
    macro_rules! symbol {
        ($name:literal, $ty:ty) => {{
            let address = library.symbol($name)?;
            unsafe { std::mem::transmute::<Pointer, $ty>(address) }
        }};
    }
    let delete_mat = symbol!(c"core_Mat_delete", Delete);
    let new_points = symbol!(
        c"core_Mat_new8",
        unsafe extern "C" fn(i32, i32, i32, Pointer, usize, *mut Pointer) -> i32
    );
    let new_mat = symbol!(c"core_Mat_new1", unsafe extern "C" fn(*mut Pointer) -> i32);
    let input = symbol!(
        c"core_InputArray_new_byMat",
        unsafe extern "C" fn(Pointer, *mut Pointer) -> i32
    );
    let output = symbol!(
        c"core_OutputArray_new_byMat",
        unsafe extern "C" fn(Pointer, *mut Pointer) -> i32
    );
    let delete_input = symbol!(c"core_InputArray_delete", Delete);
    let delete_output = symbol!(c"core_OutputArray_delete", Delete);
    let rows = symbol!(c"core_Mat_rows", Property);
    let cols = symbol!(c"core_Mat_cols", Property);
    let mat_type = symbol!(c"core_Mat_type", Property);
    let row_ptr = symbol!(
        c"core_Mat_ptr1d",
        unsafe extern "C" fn(Pointer, i32, *mut *mut u8) -> i32
    );
    let similarity = symbol!(c"calib3d_estimateAffinePartial2D", Affine);
    let affine = symbol!(c"calib3d_estimateAffine2D", Affine);
    let homography = symbol!(c"calib3d_findHomography_InputArray", Homography);

    // The borrowed point buffers remain allocated and unmodified through all calls.
    let original = handle(&library, delete_mat, |out| unsafe {
        new_points(
            count as i32,
            1,
            13,
            points.original.as_mut_ptr().cast(),
            8,
            out,
        )
    })?;
    let candidate = handle(&library, delete_mat, |out| unsafe {
        new_points(
            count as i32,
            1,
            13,
            points.candidate.as_mut_ptr().cast(),
            8,
            out,
        )
    })?;
    let from = handle(&library, delete_input, |out| unsafe {
        input(candidate.ptr(), out)
    })?;
    let to = handle(&library, delete_input, |out| unsafe {
        input(original.ptr(), out)
    })?;
    let property = |mat: &Handle, get: Property| -> Result<i32, Box<dyn Error>> {
        let mut value = 0;
        status(unsafe { get(mat.ptr(), &mut value) })?;
        Ok(value)
    };
    let row = |mat: &Handle, index| -> Result<NonNull<u8>, Box<dyn Error>> {
        let mut data = ptr::null_mut();
        status(unsafe { row_ptr(mat.ptr(), index, &mut data) })?;
        NonNull::new(data).ok_or_else(|| "OpenCV returned an empty matrix row".into())
    };

    for (model, threshold, min_ratio, min_count, confidence_divisor) in [
        (2, 3.0, 0.40, 30, 40.0),
        (3, 4.0, 0.35, 25, 35.0),
        (4, 5.0, 0.30, 25, 35.0),
    ] {
        let mask = handle(&library, delete_mat, |out| unsafe { new_mat(out) })?;
        let inliers = handle(&library, delete_output, |out| unsafe {
            output(mask.ptr(), out)
        })?;
        let transform = handle(&library, delete_mat, |out| unsafe {
            match model {
                2 => similarity(
                    from.ptr(),
                    to.ptr(),
                    inliers.ptr(),
                    8,
                    threshold,
                    2000,
                    0.99,
                    10,
                    out,
                ),
                3 => affine(
                    from.ptr(),
                    to.ptr(),
                    inliers.ptr(),
                    8,
                    threshold,
                    2000,
                    0.99,
                    10,
                    out,
                ),
                _ => homography(
                    from.ptr(),
                    to.ptr(),
                    8,
                    threshold,
                    inliers.ptr(),
                    2000,
                    0.995,
                    out,
                ),
            }
        })?;
        let height = property(&transform, rows)?;
        if height == 0 {
            continue;
        }
        let mask_height = property(&mask, rows)?;
        let mask_width = property(&mask, cols)?;
        if height != if model == 4 { 3 } else { 2 }
            || property(&transform, cols)? != 3
            || property(&transform, mat_type)? != 6
            || !matches!((mask_height, mask_width), (1, _) | (_, 1))
            || mask_height.checked_mul(mask_width) != Some(count as i32)
            || property(&mask, mat_type)? != 0
        {
            return Err("Invalid OpenCV registration output dimensions".into());
        }
        let mut inlier_count = 0;
        for index in 0..mask_height {
            let data = row(&mask, index)?;
            let values = unsafe { std::slice::from_raw_parts(data.as_ptr(), mask_width as usize) };
            inlier_count += values.iter().filter(|&&value| value != 0).count();
        }
        let ratio = inlier_count as f64 / count as f64;
        if ratio < min_ratio && inlier_count < min_count {
            continue;
        }
        let mut matrix = Vec::with_capacity(height as usize * 3);
        for index in 0..height {
            let data = row(&transform, index)?.as_ptr().cast::<f64>();
            matrix.extend((0..3).map(|column| unsafe { data.add(column).read_unaligned() }));
        }
        if matrix.iter().any(|value| !value.is_finite()) {
            return Err("Invalid OpenCV registration coefficients".into());
        }
        let length = |x: f64, y: f64| (x * x + y * y).sqrt();
        let (sx, sy) = match model {
            2 => {
                let scale = length(matrix[0], matrix[3]);
                (scale, scale)
            }
            3 => (length(matrix[0], matrix[1]), length(matrix[3], matrix[4])),
            _ => (1.0, 1.0),
        };
        return Ok(Estimate {
            model,
            matrix,
            confidence: ratio
                .max(inlier_count as f64 / confidence_divisor)
                .clamp(0.0, 1.0),
            scale: if sx > 0.001 { 1.0 / sx } else { 1.0 },
            aspect_consistency: if sx.max(sy) > 0.001 {
                sx.min(sy) / sx.max(sy)
            } else {
                1.0
            },
        });
    }

    let original_spread = spread(&points.original);
    Ok(Estimate {
        model: 0,
        matrix: Vec::new(),
        confidence: 0.0,
        scale: if original_spread > 5.0 {
            spread(&points.candidate) / original_spread
        } else {
            1.0
        },
        aspect_consistency: 1.0,
    })
}

fn spread(points: &[[f32; 2]]) -> f64 {
    let count = points.len() as f64;
    let center = |axis| {
        (points
            .iter()
            .map(|point| f64::from(point[axis]))
            .sum::<f64>()
            / count) as f32
    };
    let (x, y) = (center(0), center(1));
    points
        .iter()
        .map(|point| {
            let dx = f64::from(point[0] - x);
            let dy = f64::from(point[1] - y);
            (dx * dx + dy * dy).sqrt()
        })
        .sum::<f64>()
        / count
}
