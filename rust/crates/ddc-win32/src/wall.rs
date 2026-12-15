use std::collections::HashMap;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Once;
use std::time::{Duration, Instant};

use ddc_core::{Bounds, Panel, Profile};
use uuid::Uuid;
use windows::core::w;
use windows::Win32::Foundation::{COLORREF, HWND, LPARAM, LRESULT, RECT, WPARAM};
use windows::Win32::Graphics::Gdi::{
    BeginPaint, CreateFontW, CreatePen, CreateSolidBrush, DeleteObject, DrawTextW, EndPaint,
    FillRect, Rectangle, SelectObject, SetBkMode, SetTextColor, DT_CENTER, DT_SINGLELINE,
    DT_VCENTER, FONT_CHARSET, FONT_CLIP_PRECISION, FONT_OUTPUT_PRECISION, FONT_QUALITY, HBRUSH,
    PAINTSTRUCT, PS_SOLID, TRANSPARENT,
};
use windows::Win32::System::LibraryLoader::GetModuleHandleW;
use windows::Win32::UI::WindowsAndMessaging::{
    CreateWindowExW, DefWindowProcW, DestroyWindow, GetWindowLongPtrW, RegisterClassExW,
    SetWindowLongPtrW, ShowWindow, CS_HREDRAW, CS_VREDRAW, GWLP_USERDATA, SWP_HIDEWINDOW,
    SWP_NOMOVE, SWP_NOSIZE, SWP_SHOWWINDOW, SW_HIDE, SW_SHOWNOACTIVATE, WINDOWPOS,
    WM_DISPLAYCHANGE, WM_DPICHANGED, WM_PAINT, WM_WINDOWPOSCHANGING, WNDCLASSEXW, WS_CLIPCHILDREN,
    WS_EX_NOACTIVATE, WS_EX_TOOLWINDOW, WS_EX_TOPMOST, WS_POPUP,
};

use crate::displays::{place_window_snap, read_displays, DisplayInfo};
use crate::webview::{pump_for, WebViewEnv, WebViewTile};
use crate::Win32Error;

static WALL_CLASS_ONCE: Once = Once::new();
static IDENTIFY_CLASS_ONCE: Once = Once::new();
const WALL_CLASS_NAME: windows::core::PCWSTR = w!("DdcRustWallWindowClass");
const IDENTIFY_CLASS_NAME: windows::core::PCWSTR = w!("DdcRustIdentifyOverlayClass");

struct WallSafety {
    expected: Bounds,
    placed: AtomicBool,
    unsafe_hit: AtomicBool,
}

unsafe extern "system" fn wall_wnd_proc(
    hwnd: HWND,
    msg: u32,
    wparam: WPARAM,
    lparam: LPARAM,
) -> LRESULT {
    let ptr = GetWindowLongPtrW(hwnd, GWLP_USERDATA) as *const WallSafety;
    if !ptr.is_null() {
        let safety = &*ptr;
        if safety.placed.load(Ordering::Acquire) {
            match msg {
                WM_WINDOWPOSCHANGING if lparam.0 != 0 => {
                    let wp = &mut *(lparam.0 as *mut WINDOWPOS);
                    let moved = (wp.flags.0 & SWP_NOMOVE.0) == 0
                        && (wp.x != safety.expected.x || wp.y != safety.expected.y);
                    let resized = (wp.flags.0 & SWP_NOSIZE.0) == 0
                        && (wp.cx != safety.expected.width || wp.cy != safety.expected.height);
                    if moved || resized {
                        safety.placed.store(false, Ordering::Release);
                        safety.unsafe_hit.store(true, Ordering::Release);
                        wp.flags.0 = (wp.flags.0 | SWP_HIDEWINDOW.0 | SWP_NOMOVE.0 | SWP_NOSIZE.0)
                            & !SWP_SHOWWINDOW.0;
                    }
                }
                WM_DISPLAYCHANGE | WM_DPICHANGED => {
                    safety.placed.store(false, Ordering::Release);
                    safety.unsafe_hit.store(true, Ordering::Release);
                    let _ = ShowWindow(hwnd, SW_HIDE);
                }
                _ => {}
            }
        }
    }
    DefWindowProcW(hwnd, msg, wparam, lparam)
}

fn ensure_wall_class() {
    WALL_CLASS_ONCE.call_once(|| unsafe {
        let hinst = GetModuleHandleW(None).unwrap_or_default();
        let black_brush: HBRUSH = CreateSolidBrush(COLORREF(0x0000_0000));
        let wc = WNDCLASSEXW {
            cbSize: std::mem::size_of::<WNDCLASSEXW>() as u32,
            style: CS_HREDRAW | CS_VREDRAW,
            lpfnWndProc: Some(wall_wnd_proc),
            hInstance: hinst.into(),
            hbrBackground: black_brush,
            lpszClassName: WALL_CLASS_NAME,
            ..Default::default()
        };
        let _ = RegisterClassExW(&wc);
    });
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum WallTickResult {
    Healthy,
    Recovered(usize),
    Recycled(usize),
    UnsafeDisplay,
}

pub struct WallSlot {
    pub panel: Panel,
    pub tile: WebViewTile,
    pub started_at: Instant,
}

/// Pure native Win32 borderless multi-panel WebView2 presentation wall (ZERO WPF/CLR).
pub struct NativeWall {
    hwnd: HWND,
    target: DisplayInfo,
    env: WebViewEnv,
    slots: HashMap<i32, WallSlot>,
    crashes: HashMap<Uuid, u32>,
    focus_slot: Option<i32>,
    safety: Box<WallSafety>,
}

impl NativeWall {
    pub fn present(target: DisplayInfo, env: WebViewEnv) -> Result<Self, Win32Error> {
        ensure_wall_class();
        let hinst = unsafe { GetModuleHandleW(None)? };
        let mut ex_style = WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
        if !target.primary {
            ex_style |= WS_EX_TOPMOST;
        }
        let hwnd = unsafe {
            CreateWindowExW(
                ex_style,
                WALL_CLASS_NAME,
                w!("Dynamic Desktop Console Wall"),
                WS_POPUP | WS_CLIPCHILDREN,
                target.area.x,
                target.area.y,
                target.area.width,
                target.area.height,
                None,
                None,
                Some(hinst.into()),
                None,
            )?
        };
        let safety = Box::new(WallSafety {
            expected: target.area,
            placed: AtomicBool::new(false),
            unsafe_hit: AtomicBool::new(false),
        });
        unsafe {
            SetWindowLongPtrW(
                hwnd,
                GWLP_USERDATA,
                (&*safety as *const WallSafety) as isize,
            );
            let _ = ShowWindow(hwnd, SW_SHOWNOACTIVATE);
        }
        place_window_snap(hwnd, target.area)?;
        // Verify monitor identity did not vanish during placement
        if !read_displays().iter().any(|d| d == &target) {
            unsafe {
                SetWindowLongPtrW(hwnd, GWLP_USERDATA, 0);
                let _ = DestroyWindow(hwnd);
            }
            return Err(Win32Error::Display("Display changed during wall start.".into()));
        }
        safety.placed.store(true, Ordering::Release);
        Ok(Self {
            hwnd,
            target,
            env,
            slots: HashMap::new(),
            crashes: HashMap::new(),
            focus_slot: None,
            safety,
        })
    }

    pub fn hwnd(&self) -> HWND {
        self.hwnd
    }

    pub fn target(&self) -> &DisplayInfo {
        &self.target
    }

    pub fn focus_slot(&self) -> Option<i32> {
        self.focus_slot
    }

    pub fn is_unsafe(&self) -> bool {
        self.safety.unsafe_hit.load(Ordering::Acquire)
    }

    pub fn tile_at(&self, slot: i32) -> Option<&WebViewTile> {
        self.slots.get(&slot).map(|s| &s.tile)
    }

    pub fn sync(&mut self, profile: &Profile) -> Result<(), Win32Error> {
        let existing_keys: Vec<i32> = self.slots.keys().copied().collect();
        for slot in existing_keys {
            let matching = profile.panels.iter().find(|p| p.slot == Some(slot));
            let keep = matching
                .zip(self.slots.get(&slot))
                .is_some_and(|(m, cur)| {
                    cur.panel.id == m.id && cur.panel.startup_url == m.startup_url
                });
            if !keep {
                if let Some(removed) = self.slots.remove(&slot) {
                    removed.tile.close();
                }
            }
        }

        if let Some(f) = self.focus_slot {
            if !self.slots.contains_key(&f) {
                self.focus_slot = None;
            }
        }

        let mut newly_added = Vec::new();
        for panel in profile.panels.iter().filter(|p| p.slot.is_some()) {
            let slot = panel.slot.unwrap();
            if let Some(existing) = self.slots.get_mut(&slot) {
                existing.panel = panel.clone();
            } else {
                let tile = self.env.create_tile(self.hwnd, false)?;
                self.slots.insert(
                    slot,
                    WallSlot {
                        panel: panel.clone(),
                        tile,
                        started_at: Instant::now(),
                    },
                );
                newly_added.push((slot, panel.startup_url.clone()));
            }
        }

        self.arrange(profile)?;
        for (slot, url) in newly_added {
            if let Some(ws) = self.slots.get(&slot) {
                let _ = ws.tile.navigate(&url);
            }
        }
        Ok(())
    }

    /// Periodic 2s health tick: detects unexpected display detachment, recovers crashed renderers
    /// (up to 2 retries per panel), and performs rolling panel recycle when `recycle_hours > 0`.
    pub fn tick_health(&mut self, profile: &Profile) -> WallTickResult {
        if self.is_unsafe() {
            return WallTickResult::UnsafeDisplay;
        }

        let mut crashed_slots = Vec::new();
        for (&slot, ws) in &self.slots {
            if ws.tile.is_crashed() {
                let count = self.crashes.get(&ws.panel.id).copied().unwrap_or(0);
                if count < 2 {
                    crashed_slots.push((slot, ws.panel.clone()));
                }
            }
        }
        if !crashed_slots.is_empty() {
            let mut recovered = 0;
            for (slot, panel) in crashed_slots {
                *self.crashes.entry(panel.id).or_insert(0) += 1;
                if let Some(old) = self.slots.remove(&slot) {
                    old.tile.close();
                }
                if let Ok(tile) = self.env.create_tile(self.hwnd, false) {
                    let url = panel.startup_url.clone();
                    self.slots.insert(
                        slot,
                        WallSlot {
                            panel,
                            tile,
                            started_at: Instant::now(),
                        },
                    );
                    let _ = self.arrange(profile);
                    if let Some(ws) = self.slots.get(&slot) {
                        let _ = ws.tile.navigate(&url);
                    }
                    recovered += 1;
                }
            }
            return WallTickResult::Recovered(recovered);
        }

        if profile.recycle_hours > 0 {
            let max_age = Duration::from_secs(profile.recycle_hours as u64 * 3600);
            let expired = self
                .slots
                .iter()
                .find(|(_, ws)| ws.started_at.elapsed() >= max_age)
                .map(|(&slot, ws)| (slot, ws.panel.clone()));
            if let Some((slot, panel)) = expired {
                if let Some(old) = self.slots.remove(&slot) {
                    old.tile.close();
                }
                if let Ok(tile) = self.env.create_tile(self.hwnd, false) {
                    let url = panel.startup_url.clone();
                    self.slots.insert(
                        slot,
                        WallSlot {
                            panel,
                            tile,
                            started_at: Instant::now(),
                        },
                    );
                    let _ = self.arrange(profile);
                    if let Some(ws) = self.slots.get(&slot) {
                        let _ = ws.tile.navigate(&url);
                    }
                    return WallTickResult::Recycled(1);
                }
            }
        }

        WallTickResult::Healthy
    }

    pub fn focus_panel(&mut self, slot: Option<i32>, profile: &Profile) -> Result<(), Win32Error> {
        self.focus_slot = slot.filter(|s| self.slots.contains_key(s));
        self.arrange(profile)
    }

    pub fn arrange(&self, profile: &Profile) -> Result<(), Win32Error> {
        let local_screen = Bounds::new(0, 0, self.target.area.width, self.target.area.height);
        for (&slot, ws) in &self.slots {
            if let Some(focused) = self.focus_slot {
                if slot == focused {
                    ws.tile.set_suspended(false);
                    ws.tile.apply_viewport(
                        local_screen,
                        ws.panel.viewport,
                        ws.panel.zoom,
                        profile.performance_mode,
                        profile.render_scale_percent,
                        self.target.dpi,
                    );
                } else {
                    ws.tile.set_suspended(true);
                }
            } else {
                ws.tile.set_suspended(false);
                let rect = profile.layout.tile(local_screen, slot)?;
                ws.tile.apply_viewport(
                    rect,
                    ws.panel.viewport,
                    ws.panel.zoom,
                    profile.performance_mode,
                    profile.render_scale_percent,
                    self.target.dpi,
                );
            }
        }
        Ok(())
    }

    pub fn reload_slot(&self, slot: i32) {
        if let Some(ws) = self.slots.get(&slot) {
            let _ = ws.tile.reload();
        }
    }

    pub fn close(mut self) {
        self.safety.placed.store(false, Ordering::Release);
        unsafe {
            SetWindowLongPtrW(self.hwnd, GWLP_USERDATA, 0);
            let _ = ShowWindow(self.hwnd, SW_HIDE);
        }
        for (_, ws) in self.slots.drain() {
            ws.tile.close();
        }
        unsafe {
            let _ = DestroyWindow(self.hwnd);
        }
    }
}

struct IdentifyText {
    title: String,
    subtitle: String,
}

unsafe extern "system" fn identify_wnd_proc(
    hwnd: HWND,
    msg: u32,
    wparam: WPARAM,
    lparam: LPARAM,
) -> LRESULT {
    if msg == WM_PAINT {
        let mut ps = PAINTSTRUCT::default();
        let hdc = BeginPaint(hwnd, &mut ps);
        let rc = ps.rcPaint;
        let bg = CreateSolidBrush(COLORREF(0x001A_1515)); // #15151A
        let pen = CreatePen(PS_SOLID, 1, COLORREF(0x0039_2D2D)); // #2D2D39
        let _ = FillRect(hdc, &rc, bg);
        let old_pen = SelectObject(hdc, pen.into());
        let old_br = SelectObject(hdc, bg.into());
        let _ = Rectangle(hdc, rc.left, rc.top, rc.right, rc.bottom);
        let _ = SelectObject(hdc, old_pen);
        let _ = SelectObject(hdc, old_br);
        let _ = DeleteObject(pen.into());
        let _ = DeleteObject(bg.into());

        let ptr = GetWindowLongPtrW(hwnd, GWLP_USERDATA) as *const IdentifyText;
        if !ptr.is_null() {
            let info = &*ptr;
            SetBkMode(hdc, TRANSPARENT);
            let font_big = CreateFontW(
                -34,
                0,
                0,
                0,
                500,
                0,
                0,
                0,
                FONT_CHARSET(0),
                FONT_OUTPUT_PRECISION(0),
                FONT_CLIP_PRECISION(0),
                FONT_QUALITY(5),
                0,
                w!("Segoe UI"),
            );
            let font_sm = CreateFontW(
                -15,
                0,
                0,
                0,
                400,
                0,
                0,
                0,
                FONT_CHARSET(0),
                FONT_OUTPUT_PRECISION(0),
                FONT_CLIP_PRECISION(0),
                FONT_QUALITY(5),
                0,
                w!("Segoe UI"),
            );
            let old_f = SelectObject(hdc, font_big.into());
            SetTextColor(hdc, COLORREF(0x00F4_EEF0));
            let mut r_top = RECT {
                left: rc.left + 16,
                top: rc.top + 26,
                right: rc.right - 16,
                bottom: rc.top + 74,
            };
            let mut t_wide: Vec<u16> = info.title.encode_utf16().collect();
            let _ = DrawTextW(hdc, &mut t_wide, &mut r_top, DT_CENTER | DT_VCENTER | DT_SINGLELINE);

            let _ = SelectObject(hdc, font_sm.into());
            SetTextColor(hdc, COLORREF(0x0090_807C));
            let mut r_bot = RECT {
                left: rc.left + 16,
                top: rc.top + 74,
                right: rc.right - 16,
                bottom: rc.bottom - 18,
            };
            let mut s_wide: Vec<u16> = info.subtitle.encode_utf16().collect();
            let _ = DrawTextW(hdc, &mut s_wide, &mut r_bot, DT_CENTER | DT_VCENTER | DT_SINGLELINE);

            let _ = SelectObject(hdc, old_f);
            let _ = DeleteObject(font_big.into());
            let _ = DeleteObject(font_sm.into());
        }
        let _ = EndPaint(hwnd, &ps);
        return LRESULT(0);
    }
    DefWindowProcW(hwnd, msg, wparam, lparam)
}

/// Shows crisp obsidian display-identifier cards centered on every connected monitor briefly.
pub fn show_identify_overlays(displays: &[DisplayInfo], duration: Duration) {
    IDENTIFY_CLASS_ONCE.call_once(|| unsafe {
        let hinst = GetModuleHandleW(None).unwrap_or_default();
        let wc = WNDCLASSEXW {
            cbSize: std::mem::size_of::<WNDCLASSEXW>() as u32,
            style: CS_HREDRAW | CS_VREDRAW,
            lpfnWndProc: Some(identify_wnd_proc),
            hInstance: hinst.into(),
            lpszClassName: IDENTIFY_CLASS_NAME,
            ..Default::default()
        };
        let _ = RegisterClassExW(&wc);
    });

    let Ok(hinst) = (unsafe { GetModuleHandleW(None) }) else {
        return;
    };
    let mut active: Vec<(HWND, Box<IdentifyText>)> = Vec::new();
    for (idx, d) in displays.iter().enumerate() {
        let card_w = 380;
        let card_h = 118;
        let x = d.area.x + (d.area.width - card_w) / 2;
        let y = d.area.y + (d.area.height - card_h) / 2;
        let data = Box::new(IdentifyText {
            title: format!("Display {} · {}", idx + 1, d.name),
            subtitle: format!(
                "{}×{} · {}%{}",
                d.area.width,
                d.area.height,
                d.dpi * 100 / 96,
                if d.primary { " · Primary" } else { "" }
            ),
        });
        unsafe {
            if let Ok(hwnd) = CreateWindowExW(
                WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
                IDENTIFY_CLASS_NAME,
                w!("Display Identify"),
                WS_POPUP,
                x,
                y,
                card_w,
                card_h,
                None,
                None,
                Some(hinst.into()),
                None,
            ) {
                SetWindowLongPtrW(
                    hwnd,
                    GWLP_USERDATA,
                    (&*data as *const IdentifyText) as isize,
                );
                crate::displays::apply_dark_chrome(hwnd);
                let _ = ShowWindow(hwnd, SW_SHOWNOACTIVATE);
                active.push((hwnd, data));
            }
        }
    }

    pump_for(duration);

    for (hwnd, _data) in active {
        unsafe {
            SetWindowLongPtrW(hwnd, GWLP_USERDATA, 0);
            let _ = DestroyWindow(hwnd);
        }
    }
}
