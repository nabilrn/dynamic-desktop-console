use std::collections::HashMap;
use std::sync::Once;

use ddc_core::{Bounds, Panel, Profile};
use windows::core::w;
use windows::Win32::Foundation::{HWND, LPARAM, LRESULT, WPARAM};
use windows::Win32::Graphics::Gdi::{CreateSolidBrush, HBRUSH};
use windows::Win32::System::LibraryLoader::GetModuleHandleW;
use windows::Win32::UI::WindowsAndMessaging::{
    CreateWindowExW, DefWindowProcW, DestroyWindow, RegisterClassExW, ShowWindow, CS_HREDRAW,
    CS_VREDRAW, SW_HIDE, SW_SHOWNOACTIVATE, WM_DISPLAYCHANGE, WM_DPICHANGED, WM_WINDOWPOSCHANGING,
    WNDCLASSEXW, WS_CLIPCHILDREN, WS_EX_NOACTIVATE, WS_EX_TOOLWINDOW, WS_EX_TOPMOST, WS_POPUP,
};

use crate::displays::{place_window_snap, DisplayInfo};
use crate::webview::{WebViewEnv, WebViewTile};
use crate::Win32Error;

static WALL_CLASS_ONCE: Once = Once::new();
const WALL_CLASS_NAME: windows::core::PCWSTR = w!("DdcRustWallWindowClass");

unsafe extern "system" fn wall_wnd_proc(
    hwnd: HWND,
    msg: u32,
    wparam: WPARAM,
    lparam: LPARAM,
) -> LRESULT {
    match msg {
        WM_DISPLAYCHANGE | WM_DPICHANGED | WM_WINDOWPOSCHANGING => {
            DefWindowProcW(hwnd, msg, wparam, lparam)
        }
        _ => DefWindowProcW(hwnd, msg, wparam, lparam),
    }
}

fn ensure_wall_class() {
    WALL_CLASS_ONCE.call_once(|| unsafe {
        let hinst = GetModuleHandleW(None).unwrap_or_default();
        let black_brush: HBRUSH = CreateSolidBrush(windows::Win32::Foundation::COLORREF(0x0000_0000));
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

pub struct WallSlot {
    pub panel: Panel,
    pub tile: WebViewTile,
}

/// Pure native Win32 borderless multi-panel WebView2 presentation wall (ZERO WPF/CLR).
pub struct NativeWall {
    hwnd: HWND,
    target: DisplayInfo,
    env: WebViewEnv,
    slots: HashMap<i32, WallSlot>,
    focus_slot: Option<i32>,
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
                w!("Dynamic Desktop Console Wall (Rust)"),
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
        unsafe {
            let _ = ShowWindow(hwnd, SW_SHOWNOACTIVATE);
        }
        place_window_snap(hwnd, target.area)?;
        Ok(Self {
            hwnd,
            target,
            env,
            slots: HashMap::new(),
            focus_slot: None,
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

    pub fn tile_at(&self, slot: i32) -> Option<&WebViewTile> {
        self.slots.get(&slot).map(|s| &s.tile)
    }

    pub fn sync(&mut self, profile: &Profile) -> Result<(), Win32Error> {
        // Remove tiles no longer mapped or changed in identity/URL
        let existing_keys: Vec<i32> = self.slots.keys().copied().collect();
        for slot in existing_keys {
            let matching = profile.panels.iter().find(|p| p.slot == Some(slot));
            let keep = matching
                .zip(self.slots.get(&slot))
                .is_some_and(|(m, cur)| cur.panel.id == m.id && cur.panel.startup_url == m.startup_url);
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

        // Create missing tiles and update panel models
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
        unsafe {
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
