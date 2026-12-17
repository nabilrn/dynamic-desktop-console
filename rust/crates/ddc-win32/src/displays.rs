use std::mem::{size_of, zeroed};

use ddc_core::Bounds;
use serde::{Deserialize, Serialize};
use windows::core::{BOOL, PCWSTR, PWSTR};
use windows::Win32::Devices::Display::{
    DisplayConfigGetDeviceInfo, GetDisplayConfigBufferSizes, QueryDisplayConfig,
    DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME, DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME,
    DISPLAYCONFIG_DEVICE_INFO_HEADER, DISPLAYCONFIG_MODE_INFO, DISPLAYCONFIG_PATH_INFO,
    DISPLAYCONFIG_SOURCE_DEVICE_NAME, DISPLAYCONFIG_TARGET_DEVICE_NAME, QDC_ONLY_ACTIVE_PATHS,
};
use windows::Win32::Foundation::{COLORREF, HWND, LPARAM, RECT, TRUE};
use windows::Win32::Graphics::Dwm::{
    DwmSetWindowAttribute, DWMWA_BORDER_COLOR, DWMWA_USE_IMMERSIVE_DARK_MODE,
    DWMWA_WINDOW_CORNER_PREFERENCE, DWMWCP_ROUND,
};
use windows::Win32::Graphics::Gdi::{
    EnumDisplayMonitors, GetMonitorInfoW, HDC, HMONITOR, MONITORINFOEXW,
};
use windows::Win32::System::Registry::{
    RegCloseKey, RegOpenKeyExW, RegQueryValueExW, HKEY, HKEY_LOCAL_MACHINE, KEY_READ, REG_BINARY,
    REG_VALUE_TYPE,
};
use windows::Win32::UI::HiDpi::{
    GetDpiForMonitor, SetProcessDpiAwarenessContext, DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2,
    MDT_EFFECTIVE_DPI,
};
use windows::Win32::UI::WindowsAndMessaging::{
    GetWindowRect, SetWindowPos, SWP_NOACTIVATE, SWP_NOZORDER,
};

use crate::Win32Error;

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DisplayInfo {
    pub id: String,
    pub name: String,
    pub area: Bounds,
    pub primary: bool,
    pub dpi: u32,
    pub rotation: u32,
    pub inches: Option<f64>,
    pub unique: bool,
}

impl DisplayInfo {
    pub fn label(&self) -> String {
        let orient = if self.area.width >= self.area.height {
            "landscape"
        } else {
            "portrait"
        };
        let scale = self.dpi * 100 / 96;
        let mut s = format!(
            "{} · {}×{} · {}% · {} · ({}, {})",
            self.name, self.area.width, self.area.height, scale, orient, self.area.x, self.area.y
        );
        if self.primary {
            s.push_str(" · primary");
        }
        if !self.unique {
            s.push_str(" · mirrored / unidentified");
        }
        s
    }
}

pub fn enable_per_monitor_v2_dpi() {
    unsafe {
        let _ = SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    }
}

pub fn apply_dark_chrome(hwnd: HWND) {
    unsafe {
        let dark: BOOL = TRUE;
        let _ = DwmSetWindowAttribute(
            hwnd,
            DWMWA_USE_IMMERSIVE_DARK_MODE,
            (&dark as *const BOOL).cast(),
            size_of::<BOOL>() as u32,
        );
        let round: i32 = DWMWCP_ROUND.0;
        let _ = DwmSetWindowAttribute(
            hwnd,
            DWMWA_WINDOW_CORNER_PREFERENCE,
            (&round as *const i32).cast(),
            size_of::<i32>() as u32,
        );
        // Subtle Antigravity carbon hairline border (#1C1C22 -> BGR 0x00221C1C)
        let border = COLORREF(0x0022_1C1C);
        let _ = DwmSetWindowAttribute(
            hwnd,
            DWMWA_BORDER_COLOR,
            (&border as *const COLORREF).cast(),
            size_of::<COLORREF>() as u32,
        );
    }
}

fn utf16_to_string(slice: &[u16]) -> String {
    let end = slice.iter().position(|&c| c == 0).unwrap_or(slice.len());
    String::from_utf16_lossy(&slice[..end])
}

fn to_wide_null(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

fn edid_diagonal_inches(device_path: &str) -> Option<f64> {
    let parts: Vec<&str> = device_path.split('#').collect();
    if parts.len() != 4 || !parts[0].to_ascii_uppercase().ends_with("DISPLAY") {
        return None;
    }
    let subkey = format!(
        "SYSTEM\\CurrentControlSet\\Enum\\DISPLAY\\{}\\{}\\Device Parameters",
        parts[1], parts[2]
    );
    let wide_key = to_wide_null(&subkey);
    let wide_val = to_wide_null("EDID");
    unsafe {
        let mut hkey = HKEY::default();
        if RegOpenKeyExW(
            HKEY_LOCAL_MACHINE,
            PCWSTR(wide_key.as_ptr()),
            Some(0),
            KEY_READ,
            &mut hkey,
        )
        .is_err()
        {
            return None;
        }
        let mut val_type = REG_VALUE_TYPE::default();
        let mut len: u32 = 256;
        let mut buf = vec![0u8; len as usize];
        let res = RegQueryValueExW(
            hkey,
            PCWSTR(wide_val.as_ptr()),
            None,
            Some(&mut val_type),
            Some(buf.as_mut_ptr()),
            Some(&mut len),
        );
        let _ = RegCloseKey(hkey);
        if res.is_ok() && val_type == REG_BINARY && len >= 128 {
            let w_cm = buf[21] as f64;
            let h_cm = buf[22] as f64;
            if w_cm > 0.0 && h_cm > 0.0 {
                let diag = (w_cm * w_cm + h_cm * h_cm).sqrt() / 2.54;
                return Some((diag * 10.0).round() / 10.0);
            }
        }
    }
    None
}

struct TargetEntry {
    source_device: String,
    friendly_name: String,
    device_path: String,
    rotation: u32,
}

fn query_display_config_entries() -> Vec<TargetEntry> {
    let mut entries = Vec::new();
    unsafe {
        let mut num_paths = 0u32;
        let mut num_modes = 0u32;
        if GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, &mut num_paths, &mut num_modes)
            .is_err()
        {
            return entries;
        }
        let mut paths = vec![DISPLAYCONFIG_PATH_INFO::default(); num_paths as usize];
        let mut modes = vec![DISPLAYCONFIG_MODE_INFO::default(); num_modes as usize];
        if QueryDisplayConfig(
            QDC_ONLY_ACTIVE_PATHS,
            &mut num_paths,
            paths.as_mut_ptr(),
            &mut num_modes,
            modes.as_mut_ptr(),
            None,
        )
        .is_err()
        {
            return entries;
        }
        for p in paths.iter().take(num_paths as usize) {
            let mut src: DISPLAYCONFIG_SOURCE_DEVICE_NAME = zeroed();
            src.header = DISPLAYCONFIG_DEVICE_INFO_HEADER {
                r#type: DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME,
                size: size_of::<DISPLAYCONFIG_SOURCE_DEVICE_NAME>() as u32,
                adapterId: p.sourceInfo.adapterId,
                id: p.sourceInfo.id,
            };
            let mut tgt: DISPLAYCONFIG_TARGET_DEVICE_NAME = zeroed();
            tgt.header = DISPLAYCONFIG_DEVICE_INFO_HEADER {
                r#type: DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME,
                size: size_of::<DISPLAYCONFIG_TARGET_DEVICE_NAME>() as u32,
                adapterId: p.targetInfo.adapterId,
                id: p.targetInfo.id,
            };
            if DisplayConfigGetDeviceInfo(&mut src.header) == 0
                && DisplayConfigGetDeviceInfo(&mut tgt.header) == 0
            {
                entries.push(TargetEntry {
                    source_device: utf16_to_string(&src.viewGdiDeviceName),
                    friendly_name: utf16_to_string(&tgt.monitorFriendlyDeviceName),
                    device_path: utf16_to_string(&tgt.monitorDevicePath),
                    rotation: p.targetInfo.rotation.0 as u32,
                });
            }
        }
    }
    entries
}

struct EnumCtx {
    entries: Vec<TargetEntry>,
    displays: Vec<DisplayInfo>,
}

unsafe extern "system" fn monitor_enum_proc(
    hmon: HMONITOR,
    _hdc: HDC,
    _lprect: *mut RECT,
    lparam: LPARAM,
) -> BOOL {
    let ctx = &mut *(lparam.0 as *mut EnumCtx);
    let mut info: MONITORINFOEXW = zeroed();
    info.monitorInfo.cbSize = size_of::<MONITORINFOEXW>() as u32;
    if !GetMonitorInfoW(hmon, &mut info.monitorInfo as *mut _ as *mut _).as_bool() {
        return TRUE;
    }
    let gdi_name = utf16_to_string(&info.szDevice);
    let matches: Vec<&TargetEntry> = ctx
        .entries
        .iter()
        .filter(|e| e.source_device == gdi_name)
        .collect();
    let first = matches.first().copied();
    let mut dpi_x = 96u32;
    let mut dpi_y = 96u32;
    let _ = GetDpiForMonitor(hmon, MDT_EFFECTIVE_DPI, &mut dpi_x, &mut dpi_y);
    if dpi_x == 0 {
        dpi_x = 96;
    }
    let r = info.monitorInfo.rcMonitor;
    let raw_id = first.map(|e| e.device_path.clone()).unwrap_or_default();
    let id = if raw_id.is_empty() {
        format!("gdi:{gdi_name}")
    } else {
        raw_id.clone()
    };
    let name = first
        .map(|e| e.friendly_name.trim().to_string())
        .filter(|s| !s.is_empty())
        .unwrap_or_else(|| gdi_name.clone());
    let rotation = first.map(|e| e.rotation).unwrap_or(1);
    let path_count = if raw_id.is_empty() {
        1
    } else {
        ctx.entries.iter().filter(|e| e.device_path == raw_id).count()
    };
    let unique = (matches.len() == 1 && !raw_id.is_empty() && path_count == 1)
        || (raw_id.is_empty() && matches.is_empty());
    let inches = edid_diagonal_inches(&raw_id);
    ctx.displays.push(DisplayInfo {
        id,
        name,
        area: Bounds::new(r.left, r.top, r.right - r.left, r.bottom - r.top),
        primary: (info.monitorInfo.dwFlags & 1) != 0,
        dpi: dpi_x,
        rotation,
        inches,
        unique,
    });
    TRUE
}

pub fn read_displays() -> Vec<DisplayInfo> {
    let mut ctx = EnumCtx {
        entries: query_display_config_entries(),
        displays: Vec::new(),
    };
    unsafe {
        let _ = EnumDisplayMonitors(
            None,
            None,
            Some(monitor_enum_proc),
            LPARAM(&mut ctx as *mut EnumCtx as isize),
        );
    }
    ctx.displays
}

pub fn window_rect(hwnd: HWND) -> Option<Bounds> {
    unsafe {
        let mut r = RECT::default();
        if GetWindowRect(hwnd, &mut r).is_ok() {
            Some(Bounds::new(r.left, r.top, r.right - r.left, r.bottom - r.top))
        } else {
            None
        }
    }
}

pub fn place_window(hwnd: HWND, area: Bounds) -> Result<(), Win32Error> {
    unsafe {
        SetWindowPos(
            hwnd,
            None,
            area.x,
            area.y,
            area.width,
            area.height,
            SWP_NOZORDER | SWP_NOACTIVATE,
        )?;
    }
    Ok(())
}

/// Places a window across potentially mixed-DPI monitors (e.g. 125% laptop -> 300% 4K TV).
/// Calling SetWindowPos twice lets WM_DPICHANGED settle on the first pass and snaps exact
/// physical pixel bounds on the second pass.
pub fn place_window_snap(hwnd: HWND, area: Bounds) -> Result<(), Win32Error> {
    place_window(hwnd, area)?;
    place_window(hwnd, area)?;
    let actual = window_rect(hwnd).ok_or_else(|| {
        Win32Error::Display("GetWindowRect failed after window placement".to_string())
    })?;
    if actual != area {
        return Err(Win32Error::Display(format!(
            "Bounds mismatch after placement: expected {:?}, got {:?}",
            area, actual
        )));
    }
    Ok(())
}

pub fn make_pwstr(buf: &mut [u16]) -> PWSTR {
    PWSTR(buf.as_mut_ptr())
}
