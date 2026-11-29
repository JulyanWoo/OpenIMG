use std::{
    error::Error,
    ffi::c_void,
    os::windows::ffi::OsStrExt,
    path::{Path, PathBuf},
    ptr,
    sync::Arc,
};

type Pointer = *mut c_void;
type DeleteFn = unsafe extern "C" fn(Pointer) -> i32;

#[link(name = "kernel32")]
unsafe extern "system" {
    fn LoadLibraryExW(path: *const u16, file: Pointer, flags: u32) -> Pointer;
    fn GetProcAddress(module: Pointer, name: *const i8) -> Pointer;
    fn FreeLibrary(module: Pointer) -> i32;
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct Size {
    pub width: i32,
    pub height: i32,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct Point {
    pub x: i32,
    pub y: i32,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Point2f {
    pub x: f32,
    pub y: f32,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct Rect {
    pub x: i32,
    pub y: i32,
    pub width: i32,
    pub height: i32,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Scalar {
    pub v0: f64,
    pub v1: f64,
    pub v2: f64,
    pub v3: f64,
}

impl Scalar {
    pub const fn all(val: f64) -> Self {
        Self { v0: val, v1: val, v2: val, v3: val }
    }

}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct TermCriteria {
    pub criteria_type: i32,
    pub max_count: i32,
    pub epsilon: f64,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct KeyPoint {
    pub pt: Point2f,
    pub size: f32,
    pub angle: f32,
    pub response: f32,
    pub octave: i32,
    pub class_id: i32,
}

pub const CV_8UC1: i32 = 0;
pub const CV_8UC3: i32 = 16;
pub const CV_32FC1: i32 = 5;
pub const CV_32FC2: i32 = 13;
pub const CV_32SC1: i32 = 4;
pub const CV_64FC1: i32 = 6;

pub const COLOR_BGR2GRAY: i32 = 6;
pub const COLOR_BGR2LAB: i32 = 44;
pub const COLOR_LAB2BGR: i32 = 56;

pub const RETR_EXTERNAL: i32 = 0;
pub const RETR_TREE: i32 = 3;
pub const CHAIN_APPROX_SIMPLE: i32 = 2;

pub const MORPH_RECT: i32 = 0;
pub const MORPH_CLOSE: i32 = 3;
pub const MORPH_TOPHAT: i32 = 5;
pub const MORPH_BLACKHAT: i32 = 6;

pub const THRESH_BINARY: i32 = 0;
pub const INTER_AREA: i32 = 3;

struct Symbols {
    core_invert: unsafe extern "C" fn(Pointer, Pointer, i32, *mut f64) -> i32,
    core_mat_new1: unsafe extern "C" fn(*mut Pointer) -> i32,
    core_mat_new2: unsafe extern "C" fn(i32, i32, i32, *mut Pointer) -> i32,
    core_mat_new8: unsafe extern "C" fn(i32, i32, i32, Pointer, usize, *mut Pointer) -> i32,
    core_mat_delete: DeleteFn,
    core_mat_rows: unsafe extern "C" fn(Pointer, *mut i32) -> i32,
    core_mat_cols: unsafe extern "C" fn(Pointer, *mut i32) -> i32,
    core_mat_type: unsafe extern "C" fn(Pointer, *mut i32) -> i32,
    core_mat_ptr1d: unsafe extern "C" fn(Pointer, i32, *mut *mut u8) -> i32,
    core_mat_submat1: unsafe extern "C" fn(Pointer, i32, i32, i32, i32, *mut Pointer) -> i32,

    core_input_array_new_by_mat: unsafe extern "C" fn(Pointer, *mut Pointer) -> i32,
    core_input_array_delete: DeleteFn,
    core_output_array_new_by_mat: unsafe extern "C" fn(Pointer, *mut Pointer) -> i32,
    core_output_array_delete: DeleteFn,

    imgcodecs_imread: unsafe extern "C" fn(*const i8, i32, *mut Pointer) -> i32,

    imgproc_resize: unsafe extern "C" fn(Pointer, Pointer, Size, f64, f64, i32) -> i32,
    imgproc_cvt_color: unsafe extern "C" fn(Pointer, Pointer, i32, i32) -> i32,
    imgproc_gaussian_blur: unsafe extern "C" fn(Pointer, Pointer, Size, f64, f64, i32) -> i32,
    imgproc_canny1: unsafe extern "C" fn(Pointer, Pointer, f64, f64, i32, i32) -> i32,

    imgproc_create_clahe: unsafe extern "C" fn(f64, Size, *mut Pointer) -> i32,
    imgproc_ptr_clahe_get: unsafe extern "C" fn(Pointer, *mut Pointer) -> i32,
    imgproc_ptr_clahe_delete: DeleteFn,
    imgproc_clahe_apply: unsafe extern "C" fn(Pointer, Pointer, Pointer) -> i32,

    imgproc_hough_lines_p: unsafe extern "C" fn(Pointer, Pointer, f64, f64, i32, f64, f64) -> i32,
    imgproc_get_structuring_element: unsafe extern "C" fn(i32, Size, Point, *mut Pointer) -> i32,
    imgproc_morphology_ex: unsafe extern "C" fn(Pointer, Pointer, i32, Pointer, Point, i32, i32, Scalar) -> i32,
    imgproc_threshold: unsafe extern "C" fn(Pointer, Pointer, f64, f64, i32, *mut f64) -> i32,
    core_add: unsafe extern "C" fn(Pointer, Pointer, Pointer, Pointer, i32) -> i32,

    imgproc_find_contours1_vector: unsafe extern "C" fn(Pointer, Pointer, Pointer, i32, i32, Point) -> i32,
    imgproc_bounding_rect_point: unsafe extern "C" fn(*const Point, i32, *mut Rect) -> i32,
    imgproc_contour_area_point: unsafe extern "C" fn(*const Point, i32, i32, *mut f64) -> i32,

    core_kmeans: unsafe extern "C" fn(Pointer, i32, Pointer, TermCriteria, i32, i32, Pointer, *mut f64) -> i32,
    core_mean: unsafe extern "C" fn(Pointer, Pointer, *mut Scalar) -> i32,
    core_mean_std_dev_scalar: unsafe extern "C" fn(Pointer, *mut Scalar, *mut Scalar, Pointer) -> i32,

    features2d_orb_create: unsafe extern "C" fn(i32, f32, i32, i32, i32, i32, i32, i32, i32, *mut Pointer) -> i32,
    features2d_ptr_feature2d_get: unsafe extern "C" fn(Pointer, *mut Pointer) -> i32,
    features2d_ptr_orb_delete: DeleteFn,
    features2d_feature2d_detect_and_compute: unsafe extern "C" fn(Pointer, Pointer, Pointer, Pointer, Pointer, i32) -> i32,

    vector_vec4i_new1: unsafe extern "C" fn() -> Pointer,
    vector_vec4i_get_size: unsafe extern "C" fn(Pointer) -> usize,
    vector_vec4i_get_pointer: unsafe extern "C" fn(Pointer) -> *const [i32; 4],
    vector_vec4i_delete: unsafe extern "C" fn(Pointer),

    vector_keypoint_new1: unsafe extern "C" fn() -> Pointer,
    vector_keypoint_get_size: unsafe extern "C" fn(Pointer) -> usize,
    vector_keypoint_get_pointer: unsafe extern "C" fn(Pointer) -> *const KeyPoint,
    vector_keypoint_delete: unsafe extern "C" fn(Pointer),

    vector_vector_point_new1: unsafe extern "C" fn() -> Pointer,
    vector_vector_point_get_size1: unsafe extern "C" fn(Pointer) -> usize,
    vector_vector_point_get_size2: unsafe extern "C" fn(Pointer, *mut usize),
    vector_vector_point_copy: unsafe extern "C" fn(Pointer, *mut *mut Point),
    vector_vector_point_delete: unsafe extern "C" fn(Pointer),
}

struct Inner {
    handle: Pointer,
    symbols: Symbols,
}

impl Drop for Inner {
    fn drop(&mut self) {
        if !self.handle.is_null() {
            unsafe { FreeLibrary(self.handle) };
        }
    }
}

#[derive(Clone)]
pub struct OpenCv {
    inner: Arc<Inner>,
}

pub struct Mat {
    ptr: Pointer,
    opencv: OpenCv,
}

impl Drop for Mat {
    fn drop(&mut self) {
        if !self.ptr.is_null() {
            unsafe { (self.opencv.inner.symbols.core_mat_delete)(self.ptr) };
        }
    }
}

impl Mat {
    pub fn rows(&self) -> i32 {
        let mut val = 0;
        unsafe { (self.opencv.inner.symbols.core_mat_rows)(self.ptr, &mut val) };
        val
    }

    pub fn cols(&self) -> i32 {
        let mut val = 0;
        unsafe { (self.opencv.inner.symbols.core_mat_cols)(self.ptr, &mut val) };
        val
    }

    pub fn width(&self) -> i32 {
        self.cols()
    }

    pub fn height(&self) -> i32 {
        self.rows()
    }

    pub fn mat_type(&self) -> i32 {
        let mut val = 0;
        unsafe { (self.opencv.inner.symbols.core_mat_type)(self.ptr, &mut val) };
        val
    }

    pub fn is_empty(&self) -> bool {
        self.rows() == 0 || self.cols() == 0
    }

    pub fn ptr_1d(&self, y: i32) -> Result<*mut u8, Box<dyn Error>> {
        let mut ptr = ptr::null_mut();
        let code = unsafe { (self.opencv.inner.symbols.core_mat_ptr1d)(self.ptr, y, &mut ptr) };
        if code != 0 || ptr.is_null() {
            return Err("Failed to obtain Mat row pointer".into());
        }
        Ok(ptr)
    }

    pub fn to_bytes(&self) -> Result<Vec<u8>, Box<dyn Error>> {
        let w = self.cols() as usize;
        let h = self.rows() as usize;
        let channels = match self.mat_type() {
            CV_8UC1 => 1,
            CV_8UC3 => 3,
            CV_32FC1 | CV_32SC1 => 4,
            CV_32FC2 => 8,
            CV_64FC1 => 8,
            _ => 1,
        };
        let row_bytes = w * channels;
        let mut out = vec![0u8; h * row_bytes];
        for y in 0..h {
            let row_ptr = self.ptr_1d(y as i32)?;
            unsafe {
                ptr::copy_nonoverlapping(row_ptr, out.as_mut_ptr().add(y * row_bytes), row_bytes);
            }
        }
        Ok(out)
    }

    pub fn sub_mat(&self, x: i32, y: i32, width: i32, height: i32) -> Result<Mat, Box<dyn Error>> {
        let mut sub_ptr = ptr::null_mut();
        let code = unsafe {
            (self.opencv.inner.symbols.core_mat_submat1)(
                self.ptr,
                y,
                y + height,
                x,
                x + width,
                &mut sub_ptr,
            )
        };
        if code != 0 || sub_ptr.is_null() {
            return Err("Failed to create subMat".into());
        }
        Ok(Mat {
            ptr: sub_ptr,
            opencv: self.opencv.clone(),
        })
    }
}

impl OpenCv {
    pub fn locate_dll() -> Result<PathBuf, Box<dyn Error>> {
        let mut candidates = Vec::new();

        if let Ok(env_path) = std::env::var("OPENIMG_OPENCV_DLL") {
            candidates.push(PathBuf::from(env_path));
        }

        if let Ok(exe) = std::env::current_exe() {
            if let Some(dir) = exe.parent() {
                candidates.push(dir.join("OpenCvSharpExtern.dll"));
                candidates.push(dir.join("runtimes/win-x64/native/OpenCvSharpExtern.dll"));
            }
        }

        for p in candidates {
            if p.is_file() {
                return Ok(p.canonicalize()?);
            }
        }

        Err("Could not find OpenCvSharpExtern.dll. Place it next to OpenIMG.exe or specify via OPENIMG_OPENCV_DLL.".into())
    }

    pub fn load() -> Result<Self, Box<dyn Error>> {
        let dll_path = Self::locate_dll()?;
        let wide: Vec<u16> = dll_path.as_os_str().encode_wide().chain([0]).collect();
        let handle = unsafe { LoadLibraryExW(wide.as_ptr(), ptr::null_mut(), 0x0000_0900) };
        if handle.is_null() {
            return Err(format!("Failed to load OpenCvSharpExtern.dll from {}", dll_path.display()).into());
        }

        macro_rules! sym {
            ($name:literal, $ty:ty) => {{
                let s = unsafe { GetProcAddress(handle, concat!($name, "\0").as_ptr().cast()) };
                if s.is_null() {
                    unsafe { FreeLibrary(handle) };
                    return Err(format!("Symbol {} missing from OpenCvSharpExtern.dll", $name).into());
                }
                unsafe { std::mem::transmute::<Pointer, $ty>(s) }
            }};
        }

        let symbols = Symbols {
            core_invert: sym!("core_invert", unsafe extern "C" fn(Pointer, Pointer, i32, *mut f64) -> i32),
            core_mat_new1: sym!("core_Mat_new1", unsafe extern "C" fn(*mut Pointer) -> i32),
            core_mat_new2: sym!("core_Mat_new2", unsafe extern "C" fn(i32, i32, i32, *mut Pointer) -> i32),
            core_mat_new8: sym!("core_Mat_new8", unsafe extern "C" fn(i32, i32, i32, Pointer, usize, *mut Pointer) -> i32),
            core_mat_delete: sym!("core_Mat_delete", DeleteFn),
            core_mat_rows: sym!("core_Mat_rows", unsafe extern "C" fn(Pointer, *mut i32) -> i32),
            core_mat_cols: sym!("core_Mat_cols", unsafe extern "C" fn(Pointer, *mut i32) -> i32),
            core_mat_type: sym!("core_Mat_type", unsafe extern "C" fn(Pointer, *mut i32) -> i32),
            core_mat_ptr1d: sym!("core_Mat_ptr1d", unsafe extern "C" fn(Pointer, i32, *mut *mut u8) -> i32),
            core_mat_submat1: sym!("core_Mat_subMat1", unsafe extern "C" fn(Pointer, i32, i32, i32, i32, *mut Pointer) -> i32),

            core_input_array_new_by_mat: sym!("core_InputArray_new_byMat", unsafe extern "C" fn(Pointer, *mut Pointer) -> i32),
            core_input_array_delete: sym!("core_InputArray_delete", DeleteFn),
            core_output_array_new_by_mat: sym!("core_OutputArray_new_byMat", unsafe extern "C" fn(Pointer, *mut Pointer) -> i32),
            core_output_array_delete: sym!("core_OutputArray_delete", DeleteFn),

            imgcodecs_imread: sym!("imgcodecs_imread", unsafe extern "C" fn(*const i8, i32, *mut Pointer) -> i32),

            imgproc_resize: sym!("imgproc_resize", unsafe extern "C" fn(Pointer, Pointer, Size, f64, f64, i32) -> i32),
            imgproc_cvt_color: sym!("imgproc_cvtColor", unsafe extern "C" fn(Pointer, Pointer, i32, i32) -> i32),
            imgproc_gaussian_blur: sym!("imgproc_GaussianBlur", unsafe extern "C" fn(Pointer, Pointer, Size, f64, f64, i32) -> i32),
            imgproc_canny1: sym!("imgproc_Canny1", unsafe extern "C" fn(Pointer, Pointer, f64, f64, i32, i32) -> i32),

            imgproc_create_clahe: sym!("imgproc_createCLAHE", unsafe extern "C" fn(f64, Size, *mut Pointer) -> i32),
            imgproc_ptr_clahe_get: sym!("imgproc_Ptr_CLAHE_get", unsafe extern "C" fn(Pointer, *mut Pointer) -> i32),
            imgproc_ptr_clahe_delete: sym!("imgproc_Ptr_CLAHE_delete", DeleteFn),
            imgproc_clahe_apply: sym!("imgproc_CLAHE_apply", unsafe extern "C" fn(Pointer, Pointer, Pointer) -> i32),

            imgproc_hough_lines_p: sym!("imgproc_HoughLinesP", unsafe extern "C" fn(Pointer, Pointer, f64, f64, i32, f64, f64) -> i32),
            imgproc_get_structuring_element: sym!("imgproc_getStructuringElement", unsafe extern "C" fn(i32, Size, Point, *mut Pointer) -> i32),
            imgproc_morphology_ex: sym!("imgproc_morphologyEx", unsafe extern "C" fn(Pointer, Pointer, i32, Pointer, Point, i32, i32, Scalar) -> i32),
            imgproc_threshold: sym!("imgproc_threshold", unsafe extern "C" fn(Pointer, Pointer, f64, f64, i32, *mut f64) -> i32),
            core_add: sym!("core_add", unsafe extern "C" fn(Pointer, Pointer, Pointer, Pointer, i32) -> i32),

            imgproc_find_contours1_vector: sym!("imgproc_findContours1_vector", unsafe extern "C" fn(Pointer, Pointer, Pointer, i32, i32, Point) -> i32),
            imgproc_bounding_rect_point: sym!("imgproc_boundingRect_Point", unsafe extern "C" fn(*const Point, i32, *mut Rect) -> i32),
            imgproc_contour_area_point: sym!("imgproc_contourArea_Point", unsafe extern "C" fn(*const Point, i32, i32, *mut f64) -> i32),

            core_kmeans: sym!("core_kmeans", unsafe extern "C" fn(Pointer, i32, Pointer, TermCriteria, i32, i32, Pointer, *mut f64) -> i32),
            core_mean: sym!("core_mean", unsafe extern "C" fn(Pointer, Pointer, *mut Scalar) -> i32),
            core_mean_std_dev_scalar: sym!("core_meanStdDev_Scalar", unsafe extern "C" fn(Pointer, *mut Scalar, *mut Scalar, Pointer) -> i32),

            features2d_orb_create: sym!("features2d_ORB_create", unsafe extern "C" fn(i32, f32, i32, i32, i32, i32, i32, i32, i32, *mut Pointer) -> i32),
            features2d_ptr_feature2d_get: sym!("features2d_Ptr_Feature2D_get", unsafe extern "C" fn(Pointer, *mut Pointer) -> i32),
            features2d_ptr_orb_delete: sym!("features2d_Ptr_ORB_delete", DeleteFn),
            features2d_feature2d_detect_and_compute: sym!("features2d_Feature2D_detectAndCompute", unsafe extern "C" fn(Pointer, Pointer, Pointer, Pointer, Pointer, i32) -> i32),

            vector_vec4i_new1: sym!("vector_Vec4i_new1", unsafe extern "C" fn() -> Pointer),
            vector_vec4i_get_size: sym!("vector_Vec4i_getSize", unsafe extern "C" fn(Pointer) -> usize),
            vector_vec4i_get_pointer: sym!("vector_Vec4i_getPointer", unsafe extern "C" fn(Pointer) -> *const [i32; 4]),
            vector_vec4i_delete: sym!("vector_Vec4i_delete", unsafe extern "C" fn(Pointer)),

            vector_keypoint_new1: sym!("vector_KeyPoint_new1", unsafe extern "C" fn() -> Pointer),
            vector_keypoint_get_size: sym!("vector_KeyPoint_getSize", unsafe extern "C" fn(Pointer) -> usize),
            vector_keypoint_get_pointer: sym!("vector_KeyPoint_getPointer", unsafe extern "C" fn(Pointer) -> *const KeyPoint),
            vector_keypoint_delete: sym!("vector_KeyPoint_delete", unsafe extern "C" fn(Pointer)),

            vector_vector_point_new1: sym!("vector_vector_Point_new1", unsafe extern "C" fn() -> Pointer),
            vector_vector_point_get_size1: sym!("vector_vector_Point_getSize1", unsafe extern "C" fn(Pointer) -> usize),
            vector_vector_point_get_size2: sym!("vector_vector_Point_getSize2", unsafe extern "C" fn(Pointer, *mut usize)),
            vector_vector_point_copy: sym!("vector_vector_Point_copy", unsafe extern "C" fn(Pointer, *mut *mut Point)),
            vector_vector_point_delete: sym!("vector_vector_Point_delete", unsafe extern "C" fn(Pointer)),
        };

        Ok(Self {
            inner: Arc::new(Inner { handle, symbols }),
        })
    }

    pub fn new_mat(&self) -> Result<Mat, Box<dyn Error>> {
        let mut ptr = ptr::null_mut();
        let code = unsafe { (self.inner.symbols.core_mat_new1)(&mut ptr) };
        if code != 0 || ptr.is_null() {
            return Err("Failed to create empty Mat".into());
        }
        Ok(Mat { ptr, opencv: self.clone() })
    }

    pub fn new_mat_size(&self, rows: i32, cols: i32, mat_type: i32) -> Result<Mat, Box<dyn Error>> {
        let mut ptr = ptr::null_mut();
        let code = unsafe { (self.inner.symbols.core_mat_new2)(rows, cols, mat_type, &mut ptr) };
        if code != 0 || ptr.is_null() {
            return Err("Failed to create Mat with dimensions".into());
        }
        Ok(Mat { ptr, opencv: self.clone() })
    }

    pub fn new_mat_from_data(&self, rows: i32, cols: i32, mat_type: i32, data: *mut c_void, step: usize) -> Result<Mat, Box<dyn Error>> {
        let mut ptr = ptr::null_mut();
        let code = unsafe { (self.inner.symbols.core_mat_new8)(rows, cols, mat_type, data, step, &mut ptr) };
        if code != 0 || ptr.is_null() {
            return Err("Failed to create Mat from pointer".into());
        }
        Ok(Mat { ptr, opencv: self.clone() })
    }

    pub fn new_mat_from_bytes(&self, rows: i32, cols: i32, mat_type: i32, bytes: &[u8]) -> Result<Mat, Box<dyn Error>> {
        let mat = self.new_mat_size(rows, cols, mat_type)?;
        let channels = match mat_type {
            CV_8UC1 => 1,
            CV_8UC3 => 3,
            CV_32FC1 | CV_32SC1 => 4,
            CV_32FC2 => 8,
            CV_64FC1 => 8,
            _ => 1,
        };
        let row_bytes = cols as usize * channels;
        for y in 0..rows as usize {
            let row_ptr = mat.ptr_1d(y as i32)?;
            unsafe {
                ptr::copy_nonoverlapping(bytes.as_ptr().add(y * row_bytes), row_ptr, row_bytes);
            }
        }
        Ok(mat)
    }

    pub fn new_input_array(&self, mat: &Mat) -> Result<Pointer, Box<dyn Error>> {
        let mut arr = ptr::null_mut();
        let code = unsafe { (self.inner.symbols.core_input_array_new_by_mat)(mat.ptr, &mut arr) };
        if code != 0 || arr.is_null() {
            return Err("Failed to create InputArray".into());
        }
        Ok(arr)
    }

    pub fn delete_input_array(&self, arr: Pointer) {
        if !arr.is_null() {
            unsafe { (self.inner.symbols.core_input_array_delete)(arr) };
        }
    }

    pub fn new_output_array(&self, mat: &Mat) -> Result<Pointer, Box<dyn Error>> {
        let mut arr = ptr::null_mut();
        let code = unsafe { (self.inner.symbols.core_output_array_new_by_mat)(mat.ptr, &mut arr) };
        if code != 0 || arr.is_null() {
            return Err("Failed to create OutputArray".into());
        }
        Ok(arr)
    }

    pub fn delete_output_array(&self, arr: Pointer) {
        if !arr.is_null() {
            unsafe { (self.inner.symbols.core_output_array_delete)(arr) };
        }
    }

    pub fn imread(&self, path: &Path, flags: i32) -> Result<Mat, Box<dyn Error>> {
        let path_str = path.to_str().ok_or("Invalid image path string")?;
        let c_path = std::ffi::CString::new(path_str)?;
        let mut mat_ptr = ptr::null_mut();
        let code = unsafe { (self.inner.symbols.imgcodecs_imread)(c_path.as_ptr(), flags, &mut mat_ptr) };
        if code != 0 || mat_ptr.is_null() {
            return Err(format!("OpenCV imread failed for {}", path.display()).into());
        }
        let mat = Mat { ptr: mat_ptr, opencv: self.clone() };
        if mat.is_empty() {
            return Err(format!("OpenCV could not decode image {}", path.display()).into());
        }
        Ok(mat)
    }

    pub fn resize(&self, src: &Mat, target_w: i32, target_h: i32, interpolation: i32) -> Result<Mat, Box<dyn Error>> {
        let dst = self.new_mat()?;
        let in_src = self.new_input_array(src)?;
        let out_dst = self.new_output_array(&dst)?;
        let dsize = Size { width: target_w, height: target_h };
        let code = unsafe {
            (self.inner.symbols.imgproc_resize)(in_src, out_dst, dsize, 0.0, 0.0, interpolation)
        };
        self.delete_input_array(in_src);
        self.delete_output_array(out_dst);
        if code != 0 {
            return Err("OpenCV resize failed".into());
        }
        Ok(dst)
    }

    pub fn cvt_color(&self, src: &Mat, code_val: i32) -> Result<Mat, Box<dyn Error>> {
        let dst = self.new_mat()?;
        let in_src = self.new_input_array(src)?;
        let out_dst = self.new_output_array(&dst)?;
        let code = unsafe {
            (self.inner.symbols.imgproc_cvt_color)(in_src, out_dst, code_val, 0)
        };
        self.delete_input_array(in_src);
        self.delete_output_array(out_dst);
        if code != 0 {
            return Err("OpenCV cvtColor failed".into());
        }
        Ok(dst)
    }

    pub fn gaussian_blur(&self, src: &Mat, ksize_w: i32, ksize_h: i32, sigma_x: f64, sigma_y: f64) -> Result<Mat, Box<dyn Error>> {
        let dst = self.new_mat()?;
        let in_src = self.new_input_array(src)?;
        let out_dst = self.new_output_array(&dst)?;
        let ksize = Size { width: ksize_w, height: ksize_h };
        let code = unsafe {
            (self.inner.symbols.imgproc_gaussian_blur)(in_src, out_dst, ksize, sigma_x, sigma_y, 4 /* BORDER_DEFAULT */)
        };
        self.delete_input_array(in_src);
        self.delete_output_array(out_dst);
        if code != 0 {
            return Err("OpenCV GaussianBlur failed".into());
        }
        Ok(dst)
    }

    pub fn canny(&self, src: &Mat, t1: f64, t2: f64, aperture: i32) -> Result<Mat, Box<dyn Error>> {
        let dst = self.new_mat()?;
        let in_src = self.new_input_array(src)?;
        let out_dst = self.new_output_array(&dst)?;
        let code = unsafe {
            (self.inner.symbols.imgproc_canny1)(in_src, out_dst, t1, t2, aperture, 0)
        };
        self.delete_input_array(in_src);
        self.delete_output_array(out_dst);
        if code != 0 {
            return Err("OpenCV Canny failed".into());
        }
        Ok(dst)
    }

    pub fn clahe(&self, gray: &Mat, clip_limit: f64, grid_w: i32, grid_h: i32) -> Result<Mat, Box<dyn Error>> {
        let dst = self.new_mat()?;
        let in_src = self.new_input_array(gray)?;
        let out_dst = self.new_output_array(&dst)?;

        let mut ptr_clahe = ptr::null_mut();
        let code = unsafe {
            (self.inner.symbols.imgproc_create_clahe)(
                clip_limit,
                Size { width: grid_w, height: grid_h },
                &mut ptr_clahe,
            )
        };
        if code != 0 || ptr_clahe.is_null() {
            self.delete_input_array(in_src);
            self.delete_output_array(out_dst);
            return Err("OpenCV createCLAHE failed".into());
        }

        let mut raw_clahe = ptr::null_mut();
        unsafe { (self.inner.symbols.imgproc_ptr_clahe_get)(ptr_clahe, &mut raw_clahe) };
        let apply_code = unsafe { (self.inner.symbols.imgproc_clahe_apply)(raw_clahe, in_src, out_dst) };

        unsafe { (self.inner.symbols.imgproc_ptr_clahe_delete)(ptr_clahe) };
        self.delete_input_array(in_src);
        self.delete_output_array(out_dst);

        if apply_code != 0 {
            return Err("OpenCV CLAHE apply failed".into());
        }
        Ok(dst)
    }

    pub fn hough_lines_p(&self, edges: &Mat, rho: f64, theta: f64, threshold: i32, min_len: f64, max_gap: f64) -> Result<Vec<[i32; 4]>, Box<dyn Error>> {
        let in_edges = self.new_input_array(edges)?;
        let v_lines = unsafe { (self.inner.symbols.vector_vec4i_new1)() };

        let code = unsafe {
            (self.inner.symbols.imgproc_hough_lines_p)(
                in_edges,
                v_lines,
                rho,
                theta,
                threshold,
                min_len,
                max_gap,
            )
        };
        self.delete_input_array(in_edges);
        if code != 0 {
            unsafe { (self.inner.symbols.vector_vec4i_delete)(v_lines) };
            return Err("OpenCV HoughLinesP failed".into());
        }

        let count = unsafe { (self.inner.symbols.vector_vec4i_get_size)(v_lines) };
        let mut lines = Vec::with_capacity(count);
        if count > 0 {
            let data_ptr = unsafe { (self.inner.symbols.vector_vec4i_get_pointer)(v_lines) };
            if !data_ptr.is_null() {
                unsafe {
                    for i in 0..count {
                        lines.push(*data_ptr.add(i));
                    }
                }
            }
        }
        unsafe { (self.inner.symbols.vector_vec4i_delete)(v_lines) };
        Ok(lines)
    }

    pub fn get_structuring_element(&self, shape: i32, ksize: (i32, i32)) -> Result<Mat, Box<dyn Error>> {
        let mut elem = ptr::null_mut();
        let code = unsafe {
            (self.inner.symbols.imgproc_get_structuring_element)(
                shape,
                Size { width: ksize.0, height: ksize.1 },
                Point { x: -1, y: -1 },
                &mut elem,
            )
        };
        if code != 0 || elem.is_null() {
            return Err("OpenCV getStructuringElement failed".into());
        }
        Ok(Mat { ptr: elem, opencv: self.clone() })
    }

    pub fn morphology_ex(&self, src: &Mat, op: i32, kernel: &Mat) -> Result<Mat, Box<dyn Error>> {
        let dst = self.new_mat()?;
        let in_src = self.new_input_array(src)?;
        let out_dst = self.new_output_array(&dst)?;
        let in_kernel = self.new_input_array(kernel)?;

        let code = unsafe {
            (self.inner.symbols.imgproc_morphology_ex)(
                in_src,
                out_dst,
                op,
                in_kernel,
                Point { x: -1, y: -1 },
                1,
                0,
                Scalar::all(f64::MAX),
            )
        };
        self.delete_input_array(in_src);
        self.delete_output_array(out_dst);
        self.delete_input_array(in_kernel);

        if code != 0 {
            return Err("OpenCV morphologyEx failed".into());
        }
        Ok(dst)
    }

    pub fn threshold(&self, src: &Mat, thresh: f64, max_val: f64, thresh_type: i32) -> Result<Mat, Box<dyn Error>> {
        let dst = self.new_mat()?;
        let in_src = self.new_input_array(src)?;
        let out_dst = self.new_output_array(&dst)?;
        let mut ret = 0.0;
        let code = unsafe {
            (self.inner.symbols.imgproc_threshold)(in_src, out_dst, thresh, max_val, thresh_type, &mut ret)
        };
        self.delete_input_array(in_src);
        self.delete_output_array(out_dst);
        if code != 0 {
            return Err("OpenCV threshold failed".into());
        }
        Ok(dst)
    }

    pub fn add(&self, src1: &Mat, src2: &Mat) -> Result<Mat, Box<dyn Error>> {
        let dst = self.new_mat()?;
        let in1 = self.new_input_array(src1)?;
        let in2 = self.new_input_array(src2)?;
        let out = self.new_output_array(&dst)?;

        let code = unsafe { (self.inner.symbols.core_add)(in1, in2, out, ptr::null_mut(), -1) };
        self.delete_input_array(in1);
        self.delete_input_array(in2);
        self.delete_output_array(out);
        if code != 0 {
            return Err("OpenCV add failed".into());
        }
        Ok(dst)
    }

    pub fn find_contours(&self, binary: &Mat, mode: i32, method: i32) -> Result<Vec<Vec<Point>>, Box<dyn Error>> {
        let in_bin = self.new_input_array(binary)?;
        let vv = unsafe { (self.inner.symbols.vector_vector_point_new1)() };
        let v_hier = unsafe { (self.inner.symbols.vector_vec4i_new1)() };

        let code = unsafe {
            (self.inner.symbols.imgproc_find_contours1_vector)(
                in_bin,
                vv,
                v_hier,
                mode,
                method,
                Point { x: 0, y: 0 },
            )
        };
        self.delete_input_array(in_bin);
        unsafe { (self.inner.symbols.vector_vec4i_delete)(v_hier) };

        if code != 0 {
            unsafe { (self.inner.symbols.vector_vector_point_delete)(vv) };
            return Err("OpenCV findContours failed".into());
        }

        let num_contours = unsafe { (self.inner.symbols.vector_vector_point_get_size1)(vv) };
        if num_contours == 0 {
            unsafe { (self.inner.symbols.vector_vector_point_delete)(vv) };
            return Ok(Vec::new());
        }

        let mut sizes = vec![0usize; num_contours];
        unsafe { (self.inner.symbols.vector_vector_point_get_size2)(vv, sizes.as_mut_ptr()) };

        let mut result = Vec::with_capacity(num_contours);
        let mut pt_ptrs = Vec::with_capacity(num_contours);
        for &s in &sizes {
            let mut buf = vec![Point::default(); s];
            pt_ptrs.push(buf.as_mut_ptr());
            result.push(buf);
        }

        unsafe { (self.inner.symbols.vector_vector_point_copy)(vv, pt_ptrs.as_mut_ptr()) };
        unsafe { (self.inner.symbols.vector_vector_point_delete)(vv) };

        Ok(result)
    }

    pub fn bounding_rect(&self, contour: &[Point]) -> Rect {
        if contour.is_empty() {
            return Rect::default();
        }
        let mut r = Rect::default();
        let code = unsafe {
            (self.inner.symbols.imgproc_bounding_rect_point)(
                contour.as_ptr(),
                contour.len() as i32,
                &mut r,
            )
        };
        if code != 0 {
            return Rect::default();
        }
        r
    }

    pub fn contour_area(&self, contour: &[Point]) -> f64 {
        if contour.is_empty() {
            return 0.0;
        }
        let mut a = 0.0;
        let code = unsafe {
            (self.inner.symbols.imgproc_contour_area_point)(
                contour.as_ptr(),
                contour.len() as i32,
                0,
                &mut a,
            )
        };
        if code != 0 {
            return 0.0;
        }
        a
    }

    pub fn kmeans(
        &self,
        points: &[[f32; 3]],
        k: i32,
        max_iter: i32,
        eps: f64,
        attempts: i32,
    ) -> Result<(Vec<i32>, Vec<[f32; 3]>), Box<dyn Error>> {
        let n = points.len();
        if n == 0 || k <= 0 {
            return Err("Empty points or invalid K for kmeans".into());
        }

        let data_mat = self.new_mat_from_data(
            n as i32,
            3,
            CV_32FC1,
            points.as_ptr() as *mut c_void,
            3 * std::mem::size_of::<f32>(),
        )?;
        let labels_mat = self.new_mat_size(n as i32, 1, CV_32SC1)?;
        let centers_mat = self.new_mat_size(k, 3, CV_32FC1)?;

        let in_data = self.new_input_array(&data_mat)?;
        let out_labels = self.new_output_array(&labels_mat)?;
        let out_centers = self.new_output_array(&centers_mat)?;

        let crit = TermCriteria {
            criteria_type: 3, // TermCriteria::Type::Eps | MaxIter
            max_count: max_iter,
            epsilon: eps,
        };
        let mut compactness = 0.0;
        let code = unsafe {
            (self.inner.symbols.core_kmeans)(
                in_data,
                k,
                out_labels,
                crit,
                attempts,
                2, // KMeansFlags::PpCenters
                out_centers,
                &mut compactness,
            )
        };

        self.delete_input_array(in_data);
        self.delete_output_array(out_labels);
        self.delete_output_array(out_centers);

        if code != 0 {
            return Err("OpenCV kmeans failed".into());
        }

        let mut labels = vec![0i32; n];
        for y in 0..n {
            let row_ptr = labels_mat.ptr_1d(y as i32)? as *const i32;
            labels[y] = unsafe { *row_ptr };
        }

        let mut centers = vec![[0.0f32; 3]; k as usize];
        for y in 0..k as usize {
            let row_ptr = centers_mat.ptr_1d(y as i32)? as *const f32;
            unsafe {
                centers[y][0] = *row_ptr;
                centers[y][1] = *row_ptr.add(1);
                centers[y][2] = *row_ptr.add(2);
            }
        }

        Ok((labels, centers))
    }

    pub fn mean(&self, src: &Mat, mask: Option<&Mat>) -> Result<Scalar, Box<dyn Error>> {
        let in_src = self.new_input_array(src)?;
        let in_mask = if let Some(m) = mask {
            self.new_input_array(m)?
        } else {
            ptr::null_mut()
        };

        let mut s = Scalar::default();
        let code = unsafe { (self.inner.symbols.core_mean)(in_src, in_mask, &mut s) };

        self.delete_input_array(in_src);
        if !in_mask.is_null() {
            self.delete_input_array(in_mask);
        }

        if code != 0 {
            return Err("OpenCV mean failed".into());
        }
        Ok(s)
    }

    pub fn mean_std_dev(&self, src: &Mat) -> Result<(Scalar, Scalar), Box<dyn Error>> {
        let in_src = self.new_input_array(src)?;
        let mut mean_s = Scalar::default();
        let mut std_s = Scalar::default();

        let code = unsafe {
            (self.inner.symbols.core_mean_std_dev_scalar)(
                in_src,
                &mut mean_s,
                &mut std_s,
                ptr::null_mut(),
            )
        };
        self.delete_input_array(in_src);
        if code != 0 {
            return Err("OpenCV meanStdDev failed".into());
        }
        Ok((mean_s, std_s))
    }

    pub fn invert_homography(&self, coefficients: &[f64]) -> Result<Vec<f64>, Box<dyn Error>> {
        if coefficients.len() != 9 {
            return Err("A homography requires nine coefficients".into());
        }
        let bytes: Vec<_> = coefficients.iter().flat_map(|value| value.to_ne_bytes()).collect();
        let source = self.new_mat_from_bytes(3, 3, CV_64FC1, &bytes)?;
        let destination = self.new_mat()?;
        let output = self.new_output_array(&destination)?;
        let result = self.new_input_array(&source).map(|input| {
            let mut determinant = 0.0;
            let status = unsafe { (self.inner.symbols.core_invert)(input, output, 0, &mut determinant) };
            self.delete_input_array(input);
            status
        });
        self.delete_output_array(output);
        if result? != 0 || destination.rows() != 3 || destination.cols() != 3 || destination.mat_type() != CV_64FC1 {
            return Err("OpenCV failed to invert the registration homography".into());
        }
        Ok(destination.to_bytes()?.chunks_exact(8).map(|bytes| {
            f64::from_ne_bytes(bytes.try_into().expect("eight-byte matrix element"))
        }).collect())
    }

    pub fn detect_orb(&self, img: &Mat, max_features: usize) -> Result<(Vec<KeyPoint>, Vec<u8>), Box<dyn Error>> {
        let mut orb_ptr = ptr::null_mut();
        let code = unsafe {
            (self.inner.symbols.features2d_orb_create)(
                max_features as i32,
                1.2,
                8,
                31,
                0,
                2,
                0,
                31,
                20,
                &mut orb_ptr,
            )
        };
        if code != 0 || orb_ptr.is_null() {
            return Err("OpenCV ORB::create failed".into());
        }

        let mut raw_detector = ptr::null_mut();
        unsafe { (self.inner.symbols.features2d_ptr_feature2d_get)(orb_ptr, &mut raw_detector) };

        let in_img = self.new_input_array(img)?;
        let vkp = unsafe { (self.inner.symbols.vector_keypoint_new1)() };
        let desc_mat = self.new_mat()?;
        let out_desc = self.new_output_array(&desc_mat)?;

        let dc_code = unsafe {
            (self.inner.symbols.features2d_feature2d_detect_and_compute)(
                raw_detector,
                in_img,
                ptr::null_mut(),
                vkp,
                out_desc,
                0,
            )
        };

        self.delete_input_array(in_img);
        self.delete_output_array(out_desc);
        unsafe { (self.inner.symbols.features2d_ptr_orb_delete)(orb_ptr) };

        if dc_code != 0 {
            unsafe { (self.inner.symbols.vector_keypoint_delete)(vkp) };
            return Err("OpenCV detectAndCompute failed".into());
        }

        let num_kp = unsafe { (self.inner.symbols.vector_keypoint_get_size)(vkp) };
        let mut keypoints = Vec::with_capacity(num_kp);
        if num_kp > 0 {
            let kp_ptr = unsafe { (self.inner.symbols.vector_keypoint_get_pointer)(vkp) };
            if !kp_ptr.is_null() {
                unsafe {
                    for i in 0..num_kp {
                        keypoints.push(*kp_ptr.add(i));
                    }
                }
            }
        }
        unsafe { (self.inner.symbols.vector_keypoint_delete)(vkp) };

        let descriptors = desc_mat.to_bytes()?;
        Ok((keypoints, descriptors))
    }

}
