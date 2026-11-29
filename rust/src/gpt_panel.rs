use std::{cell::Cell, env, error::Error, ffi::c_void, sync::OnceLock};

use eframe::egui;
use raw_window_handle::{HasWindowHandle, RawWindowHandle};
use windows::{
    Win32::{
        Foundation::{COLORREF, HINSTANCE, HWND, LPARAM, LRESULT, RECT, WPARAM},
        Graphics::Gdi::{
            BeginPaint, DC_BRUSH, EndPaint, FillRect, GetStockObject, HBRUSH, InvalidateRect,
            PAINTSTRUCT, SetDCBrushColor,
        },
        System::LibraryLoader::GetModuleHandleW,
        UI::WindowsAndMessaging::{
            CreateWindowExW, DefWindowProcW, DestroyWindow, GWLP_USERDATA, GetClientRect,
            GetWindowLongPtrW, GetWindowThreadProcessId, IsWindow, RegisterClassW, SW_HIDE,
            SW_SHOWNA, SWP_NOACTIVATE, SWP_NOCOPYBITS, SWP_NOZORDER, SetWindowLongPtrW,
            SetWindowPos, ShowWindow, WINDOW_EX_STYLE, WM_ERASEBKGND, WM_PAINT, WNDCLASSW,
            WS_CHILD, WS_CLIPCHILDREN, WS_CLIPSIBLINGS,
        },
    },
    core::{PCWSTR, w},
};

pub(crate) const HOST_ENV: &str = "OPENIMG_GPT_PANEL_HOST";
const HOST_CLASS: PCWSTR = w!("OpenIMG.GptPanel");
static HOST_CLASS_REGISTERED: OnceLock<windows::core::Result<()>> = OnceLock::new();

unsafe extern "system" fn host_window_proc(
    window: HWND,
    message: u32,
    wparam: WPARAM,
    lparam: LPARAM,
) -> LRESULT {
    unsafe {
        match message {
            WM_ERASEBKGND => LRESULT(1),
            WM_PAINT => {
                let mut paint = PAINTSTRUCT::default();
                let dc = BeginPaint(window, &mut paint);
                if !dc.is_invalid() {
                    let color = COLORREF(GetWindowLongPtrW(window, GWLP_USERDATA) as u32);
                    let old_color = SetDCBrushColor(dc, color);
                    FillRect(dc, &paint.rcPaint, HBRUSH(GetStockObject(DC_BRUSH).0));
                    SetDCBrushColor(dc, old_color);
                }
                let _ = EndPaint(window, &paint);
                LRESULT(0)
            }
            _ => DefWindowProcW(window, message, wparam, lparam),
        }
    }
}

pub(crate) fn position_window(
    window: HWND,
    x: i32,
    y: i32,
    width: i32,
    height: i32,
) -> windows::core::Result<()> {
    unsafe {
        SetWindowPos(
            window,
            None,
            x,
            y,
            width,
            height,
            SWP_NOACTIVATE | SWP_NOZORDER | SWP_NOCOPYBITS,
        )
    }
}

pub(crate) struct Host {
    window: HWND,
    bounds: Cell<Option<(i32, i32, i32, i32)>>,
    color: Cell<Option<u32>>,
}

impl Host {
    pub(crate) fn new(frame: &eframe::Frame) -> Result<Self, Box<dyn Error>> {
        let RawWindowHandle::Win32(handle) = frame.window_handle()?.as_raw() else {
            return Err("El panel de ChatGPT requiere una ventana de Windows.".into());
        };
        let parent = HWND(handle.hwnd.get() as *mut c_void);
        let instance = HINSTANCE(unsafe { GetModuleHandleW(None)? }.0);
        HOST_CLASS_REGISTERED
            .get_or_init(|| {
                let class = WNDCLASSW {
                    hInstance: instance,
                    lpszClassName: HOST_CLASS,
                    lpfnWndProc: Some(host_window_proc),
                    ..Default::default()
                };
                if unsafe { RegisterClassW(&class) } == 0 {
                    return Err(windows::core::Error::from_thread());
                }
                Ok(())
            })
            .clone()?;
        // The host clips the browser to the panel and is owned by the desktop thread.
        let window = unsafe {
            CreateWindowExW(
                WINDOW_EX_STYLE::default(),
                HOST_CLASS,
                PCWSTR::null(),
                WS_CHILD | WS_CLIPCHILDREN | WS_CLIPSIBLINGS,
                0,
                0,
                1,
                1,
                Some(parent),
                None,
                Some(instance),
                None,
            )?
        };
        Ok(Self {
            window,
            bounds: Cell::new(None),
            color: Cell::new(None),
        })
    }

    pub(crate) fn ticket(&self) -> String {
        format!("{}:{}", self.window.0 as usize, std::process::id())
    }

    pub(crate) fn layout(&self, rect: Option<(egui::Rect, f32)>, fill: egui::Color32) {
        let bounds = rect.map(|(rect, scale)| {
            let x = (rect.min.x * scale).round() as i32;
            let y = (rect.min.y * scale).round() as i32;
            let width = (rect.max.x * scale).round() as i32 - x;
            let height = (rect.max.y * scale).round() as i32 - y;
            (x, y, width.max(1), height.max(1))
        });
        let color = u32::from_le_bytes([fill.r(), fill.g(), fill.b(), 0]);
        let color_changed = self.color.replace(Some(color)) != Some(color);
        let bounds_changed = self.bounds.replace(bounds) != bounds;
        if !bounds_changed && !color_changed {
            return;
        }
        unsafe {
            if color_changed {
                SetWindowLongPtrW(self.window, GWLP_USERDATA, color as isize);
            }
            if let Some((x, y, width, height)) = bounds {
                if bounds_changed {
                    let _ = position_window(self.window, x, y, width, height);
                    let _ = ShowWindow(self.window, SW_SHOWNA);
                }
                let _ = InvalidateRect(Some(self.window), None, false);
            } else if bounds_changed {
                let _ = ShowWindow(self.window, SW_HIDE);
            }
        }
    }
}

impl Drop for Host {
    fn drop(&mut self) {
        let _ = unsafe { DestroyWindow(self.window) };
    }
}

pub(crate) struct Parent {
    pub(crate) window: HWND,
    process: u32,
}

impl Parent {
    pub(crate) fn from_environment() -> Result<Option<Self>, Box<dyn Error>> {
        let Some(value) = env::var_os(HOST_ENV) else {
            return Ok(None);
        };
        let (window, process) = value
            .to_str()
            .and_then(|value| value.split_once(':'))
            .ok_or("El identificador del panel de ChatGPT no es válido.")?;
        let host = Self {
            window: HWND(window.parse::<usize>()? as *mut c_void),
            process: process.parse()?,
        };
        host.size().ok_or("El panel de ChatGPT se cerró.")?;
        Ok(Some(host))
    }

    pub(crate) fn size(&self) -> Option<(u32, u32)> {
        let mut process = 0;
        let mut rect = RECT::default();
        unsafe {
            if !IsWindow(Some(self.window)).as_bool()
                || GetWindowThreadProcessId(self.window, Some(&mut process)) == 0
                || process != self.process
                || GetClientRect(self.window, &mut rect).is_err()
            {
                return None;
            }
        }
        Some((
            (rect.right - rect.left).max(1) as u32,
            (rect.bottom - rect.top).max(1) as u32,
        ))
    }
}
