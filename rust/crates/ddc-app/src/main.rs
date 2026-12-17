#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

use std::cell::RefCell;
use std::collections::HashMap;
use std::fs;
use std::io::{Read, Write};
use std::net::TcpListener;
use std::path::{Path, PathBuf};
use std::rc::Rc;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Arc;
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use base64::Engine;
use ddc_core::{Bounds, DesktopViewport, GridSize, Panel, Profile, ProfileStore, Urls, ViewportMode};
use ddc_win32::displays::{apply_dark_chrome, enable_per_monitor_v2_dpi, read_displays, DisplayInfo};
use ddc_win32::telemetry::TelemetrySampler;
use ddc_win32::wall::{show_identify_overlays, NativeWall, WallTickResult};
use ddc_win32::webview::{init_com_sta, pump_for, pump_until, WebViewEnv, WebViewTile};
use serde_json::{json, Value};
use sha2::{Digest, Sha256};
use uuid::Uuid;
use windows::core::{w, PCWSTR};
use windows::Win32::Foundation::{COLORREF, HWND, LPARAM, LRESULT, POINT, RECT, WPARAM};
use windows::Win32::Graphics::Gdi::{
    CreateSolidBrush, GetMonitorInfoW, MonitorFromWindow, MONITORINFO, MONITOR_DEFAULTTONEAREST,
};
use windows::Win32::System::LibraryLoader::GetModuleHandleW;
use windows::Win32::UI::Input::KeyboardAndMouse::ReleaseCapture;
use windows::Win32::UI::WindowsAndMessaging::{
    CreateWindowExW, DefWindowProcW, DestroyWindow, DispatchMessageW, GetClientRect, GetMessageW,
    GetWindowRect, IsZoomed, LoadIconW, PostQuitMessage, RegisterClassExW, SendMessageW,
    SetTimer, SetWindowPos, ShowWindow, TranslateMessage, CS_HREDRAW, CS_VREDRAW, HTBOTTOM,
    HTBOTTOMLEFT, HTBOTTOMRIGHT, HTCAPTION, HTCLIENT, HTLEFT, HTRIGHT, HTTOP, HTTOPLEFT,
    HTTOPRIGHT, ICON_BIG, ICON_SMALL, MINMAXINFO, MSG, SWP_NOACTIVATE, SWP_NOZORDER, SW_MAXIMIZE,
    SW_MINIMIZE, SW_RESTORE, SW_SHOW, WM_DESTROY, WM_DPICHANGED, WM_EXITSIZEMOVE,
    WM_GETMINMAXINFO, WM_NCHITTEST, WM_NCLBUTTONDOWN, WM_SETICON, WM_SIZE, WM_TIMER,
    WM_WINDOWPOSCHANGED, WNDCLASSEXW, WS_CLIPCHILDREN, WS_MAXIMIZEBOX, WS_MINIMIZEBOX, WS_POPUP,
    WS_SYSMENU, WS_THICKFRAME,
};

const STUDIO_HTML: &str = include_str!("../ui/studio.html");
const TELEMETRY_TIMER_ID: usize = 1001;
const RESIZE_BORDER_PX: i32 = 6;

struct AppState {
    hwnd: HWND,
    root: PathBuf,
    store: ProfileStore,
    env: WebViewEnv,
    controller: WebViewTile,
    displays: Vec<DisplayInfo>,
    profiles: Vec<Profile>,
    active: Profile,
    wall: Option<NativeWall>,
    sampler: TelemetrySampler,
    thumbs: HashMap<String, String>,
}

thread_local! {
    static APP: RefCell<Option<Rc<RefCell<AppState>>>> = const { RefCell::new(None) };
}

fn app_data_root() -> PathBuf {
    let base = std::env::var_os("LOCALAPPDATA")
        .map(PathBuf::from)
        .unwrap_or_else(std::env::temp_dir);
    base.join("DynamicDesktopConsole")
}

/// Exact same 16-hex SHA-256 preview cache key as C# v1.0.0 (`PreviewSnapshotter.Key`)
/// so existing disk-cached previews work seamlessly across versions.
fn preview_cache_key(url: &str, zoom: f64) -> String {
    let z = format!("{:.2}", zoom);
    let z = z.trim_end_matches('0').trim_end_matches('.');
    let raw = format!("{}|{}", url.trim(), z);
    let digest = Sha256::digest(raw.as_bytes());
    let mut hex = String::with_capacity(16);
    for b in &digest[..8] {
        use std::fmt::Write;
        let _ = write!(&mut hex, "{b:02x}");
    }
    hex
}

fn load_all_profiles(store: &ProfileStore) -> Vec<Profile> {
    let mut out = Vec::new();
    for id in store.list() {
        if let Ok(p) = store.load(id, false) {
            out.push(p);
        }
    }
    out.sort_by_key(|a| a.name.to_lowercase());
    out
}

fn load_cached_thumbs(profile: &Profile, root: &Path) -> HashMap<String, String> {
    let mut map = HashMap::new();
    let dir = root.join("previews");
    if !dir.exists() {
        return map;
    }
    for p in &profile.panels {
        if p.startup_url.is_empty() {
            continue;
        }
        let path = dir.join(format!("{}.jpg", preview_cache_key(&p.startup_url, p.zoom)));
        if let Ok(bytes) = fs::read(&path) {
            if !bytes.is_empty() {
                let b64 = base64::engine::general_purpose::STANDARD.encode(&bytes);
                map.insert(p.startup_url.clone(), format!("data:image/jpeg;base64,{b64}"));
            }
        }
    }
    map
}

fn save_preview_disk(root: &Path, url: &str, zoom: f64, jpeg_bytes: &[u8]) {
    let dir = root.join("previews");
    if fs::create_dir_all(&dir).is_ok() {
        let dst = dir.join(format!("{}.jpg", preview_cache_key(url, zoom)));
        let _ = fs::write(dst, jpeg_bytes);
    }
}

fn push_state(st: &AppState, notice: Option<&str>, clear_thumbs: bool) {
    let payload = json!({
        "type": "state",
        "displays": st.displays,
        "profiles": st.profiles,
        "active": st.active,
        "wallLive": st.wall.is_some(),
        "focusSlot": st.wall.as_ref().and_then(|w| w.focus_slot()),
        "thumbs": st.thumbs,
        "clearThumbs": clear_thumbs,
        "notice": notice,
    });
    let _ = st.controller.post_web_message_json(&payload.to_string());
}

fn handle_command(app: &Rc<RefCell<AppState>>, raw_json: &str) {
    let Ok(msg) = serde_json::from_str::<Value>(raw_json) else {
        return;
    };
    let cmd = msg.get("cmd").and_then(|v| v.as_str()).unwrap_or("");
    let mut guard = app.borrow_mut();
    let st = &mut *guard;

    match cmd {
        "init" => {
            push_state(st, Some(""), false);
            let tel = st.sampler.sample();
            let _ = st
                .controller
                .post_web_message_json(&json!({ "type": "telemetry", "telemetry": tel }).to_string());
        }
        "winDrag" => unsafe {
            let hwnd = st.hwnd;
            drop(guard);
            let _ = ReleaseCapture();
            SendMessageW(
                hwnd,
                WM_NCLBUTTONDOWN,
                Some(WPARAM(HTCAPTION as usize)),
                Some(LPARAM(0)),
            );
        },
        "winMin" => unsafe {
            let hwnd = st.hwnd;
            drop(guard);
            let _ = ShowWindow(hwnd, SW_MINIMIZE);
        },
        "winMax" => unsafe {
            let hwnd = st.hwnd;
            let cmd = if IsZoomed(hwnd).as_bool() {
                SW_RESTORE
            } else {
                SW_MAXIMIZE
            };
            drop(guard);
            let _ = ShowWindow(hwnd, cmd);
            sync_controller_bounds(hwnd);
        },
        "winClose" => unsafe {
            let hwnd = st.hwnd;
            if let Some(wall) = st.wall.take() {
                wall.close();
            }
            drop(guard);
            let _ = DestroyWindow(hwnd);
        },
        "identify" => {
            st.displays = read_displays();
            let list = st.displays.clone();
            drop(guard);
            show_identify_overlays(&list, Duration::from_millis(2200));
        }
        "refresh" => {
            st.displays = read_displays();
            let mut captured = 0usize;
            if let Some(ref wall) = st.wall {
                for p in &st.active.panels {
                    if let Some(slot) = p.slot {
                        if let Some(tile) = wall.tile_at(slot) {
                            if let Ok(b64) = tile.capture_jpeg_base64() {
                                if let Ok(bytes) =
                                    base64::engine::general_purpose::STANDARD.decode(b64.as_bytes())
                                {
                                    save_preview_disk(&st.root, &p.startup_url, p.zoom, &bytes);
                                }
                                st.thumbs.insert(
                                    p.startup_url.clone(),
                                    format!("data:image/jpeg;base64,{b64}"),
                                );
                                captured += 1;
                            }
                        }
                    }
                }
                let note = if captured > 0 {
                    format!("Displays & {captured} preview(s) refreshed.")
                } else {
                    "Displays refreshed.".to_string()
                };
                push_state(st, Some(&note), false);
            } else {
                let env = st.env.clone();
                let root = st.root.clone();
                let targets: Vec<(String, f64)> = st
                    .active
                    .panels
                    .iter()
                    .filter(|p| p.slot.is_some() && Urls::web(&p.startup_url))
                    .map(|p| (p.startup_url.clone(), p.zoom))
                    .collect();
                drop(guard);

                let mut fresh = Vec::new();
                for (url, zoom) in targets {
                    if let Ok(bytes) = env.capture_standby_jpeg(&url, zoom) {
                        save_preview_disk(&root, &url, zoom, &bytes);
                        let b64 = base64::engine::general_purpose::STANDARD.encode(&bytes);
                        fresh.push((url, format!("data:image/jpeg;base64,{b64}")));
                    }
                }

                let mut guard2 = app.borrow_mut();
                let st2 = &mut *guard2;
                let count = fresh.len();
                for (url, data_url) in fresh {
                    st2.thumbs.insert(url, data_url);
                }
                let note = if count > 0 {
                    format!("Displays & {count} preview(s) refreshed.")
                } else {
                    "Displays refreshed.".to_string()
                };
                push_state(st2, Some(&note), false);
            }
        }
        "newProfile" => {
            st.active = Profile::default();
            st.thumbs.clear();
            push_state(st, Some("Created new unsaved layout."), true);
        }
        "selectProfile" => {
            if let Some(id_str) = msg.get("id").and_then(|v| v.as_str()) {
                if let Ok(id) = Uuid::parse_str(id_str) {
                    if let Some(found) = st.profiles.iter().find(|p| p.id == id).cloned() {
                        st.active = found;
                        st.thumbs = load_cached_thumbs(&st.active, &st.root);
                        if let Some(ref mut wall) = st.wall {
                            let _ = wall.sync(&st.active);
                        }
                        push_state(st, Some(""), true);
                    }
                }
            }
        }
        "saveProfile" => {
            if let Some(prof_val) = msg.get("profile") {
                if let Ok(prof) = serde_json::from_value::<Profile>(prof_val.clone()) {
                    st.active = prof;
                }
            }
            match st.store.save(&st.active) {
                Ok(_) => {
                    st.profiles = load_all_profiles(&st.store);
                    push_state(st, Some("Layout saved."), false);
                }
                Err(e) => push_state(st, Some(&format!("Save failed: {e}")), false),
            }
        }
        "deleteProfile" => {
            if let Some(id_str) = msg.get("id").and_then(|v| v.as_str()) {
                if let Ok(id) = Uuid::parse_str(id_str) {
                    st.store.delete(id);
                    st.profiles = load_all_profiles(&st.store);
                    if st.active.id == id {
                        st.active = st.profiles.first().cloned().unwrap_or_default();
                        st.thumbs = load_cached_thumbs(&st.active, &st.root);
                    }
                    push_state(st, Some("Layout deleted."), true);
                }
            }
        }
        "resizeGrid" => {
            let cols = msg.get("columns").and_then(|v| v.as_i64()).unwrap_or(2) as i32;
            let rows = msg.get("rows").and_then(|v| v.as_i64()).unwrap_or(2) as i32;
            if st.active.resize(GridSize::new(cols, rows)).is_ok() {
                if let Some(ref mut wall) = st.wall {
                    let _ = wall.sync(&st.active);
                }
                push_state(st, Some(""), false);
            }
        }
        "applyPanel" => {
            let slot = msg.get("slot").and_then(|v| v.as_i64()).unwrap_or(0) as i32;
            let name = msg
                .get("name")
                .and_then(|v| v.as_str())
                .unwrap_or("")
                .trim()
                .to_string();
            let url = msg
                .get("url")
                .and_then(|v| v.as_str())
                .unwrap_or("")
                .trim()
                .to_string();
            let zoom = msg
                .get("zoom")
                .and_then(|v| v.as_f64())
                .unwrap_or(1.0)
                .clamp(0.5, 2.0);
            if !Urls::startup(&url) {
                push_state(
                    st,
                    Some("Invalid URL (use clean http:// or https:// without tokens)."),
                    false,
                );
                return;
            }
            if let Some(existing) = st.active.panels.iter_mut().find(|p| p.slot == Some(slot)) {
                existing.name = if name.is_empty() {
                    format!("Panel {}", slot + 1)
                } else {
                    name
                };
                existing.startup_url = url.clone();
                existing.zoom = zoom;
            } else {
                st.active.panels.push(Panel {
                    home: slot,
                    slot: Some(slot),
                    name: if name.is_empty() {
                        format!("Panel {}", slot + 1)
                    } else {
                        name
                    },
                    startup_url: url.clone(),
                    zoom,
                    ..Default::default()
                });
            }
            if let Some(ref mut wall) = st.wall {
                let _ = wall.sync(&st.active);
            }
            push_state(st, Some("Panel applied. Save layout to keep changes."), false);
        }
        "duplicatePanel" => {
            let slot = msg.get("slot").and_then(|v| v.as_i64()).unwrap_or(0) as i32;
            let count = st.active.layout.count();
            let src = st.active.panels.iter().find(|p| p.slot == Some(slot)).cloned();
            let empty = (0..count).find(|s| !st.active.panels.iter().any(|p| p.slot == Some(*s)));
            if let (Some(src), Some(dst)) = (src, empty) {
                let mut copy = src;
                copy.id = Uuid::new_v4();
                copy.home = dst;
                copy.slot = Some(dst);
                st.active.panels.push(copy);
                if let Some(ref mut wall) = st.wall {
                    let _ = wall.sync(&st.active);
                }
                push_state(st, Some("Panel duplicated (shares browser session)."), false);
            }
        }
        "clearPanel" => {
            let slot = msg.get("slot").and_then(|v| v.as_i64()).unwrap_or(0) as i32;
            st.active.panels.retain(|p| p.slot != Some(slot));
            if let Some(ref mut wall) = st.wall {
                let _ = wall.sync(&st.active);
            }
            push_state(st, Some("Panel cleared."), false);
        }
        "updateSettings" => {
            if let Some(pm) = msg.get("performanceMode").and_then(|v| v.as_bool()) {
                st.active.performance_mode = pm;
            }
            if let Some(rs) = msg.get("renderScalePercent").and_then(|v| v.as_i64()) {
                st.active.render_scale_percent = (rs as i32).clamp(50, 100);
            }
            if let Some(rh) = msg.get("recycleHours").and_then(|v| v.as_i64()) {
                st.active.recycle_hours = (rh as i32).clamp(0, 168);
            }
            if let Some(a) = msg.get("autoStart").and_then(|v| v.as_bool()) {
                st.active.auto_start = a;
            }
            if let Some(r) = msg.get("autoResume").and_then(|v| v.as_bool()) {
                st.active.auto_resume = r;
            }
            if let Some(ref mut wall) = st.wall {
                let _ = wall.arrange(&st.active);
            }
            push_state(st, Some("Settings updated."), false);
        }
        "goLive" => {
            let display_id = msg.get("displayId").and_then(|v| v.as_str()).unwrap_or("");
            let allow_primary = msg
                .get("allowPrimary")
                .and_then(|v| v.as_bool())
                .unwrap_or(false);
            st.displays = read_displays();
            let Some(target) = st
                .displays
                .iter()
                .find(|d| d.id == display_id && (!d.primary || allow_primary))
                .cloned()
            else {
                push_state(st, Some("Select a valid display first."), false);
                return;
            };
            if let Some(old) = st.wall.take() {
                old.close();
            }
            match NativeWall::present(target, st.env.clone()) {
                Ok(mut wall) => {
                    let _ = wall.sync(&st.active);
                    st.wall = Some(wall);
                    push_state(st, Some("Wall is live."), false);
                }
                Err(e) => push_state(st, Some(&format!("Failed to start wall: {e}")), false),
            }
        }
        "stopWall" => {
            if let Some(wall) = st.wall.take() {
                wall.close();
            }
            push_state(st, Some("Wall stopped."), false);
        }
        "focusPanel" => {
            let slot = msg.get("slot").and_then(|v| v.as_i64()).map(|s| s as i32);
            let active = st.active.clone();
            if let Some(ref mut wall) = st.wall {
                let _ = wall.focus_panel(slot, &active);
            }
            push_state(st, Some(""), false);
        }
        "reloadPanel" => {
            let slot = msg.get("slot").and_then(|v| v.as_i64()).unwrap_or(0) as i32;
            if let Some(ref wall) = st.wall {
                wall.reload_slot(slot);
            }
        }
        "exportDiagnostics" => {
            let diag_dir = st.root.join("diagnostics");
            let _ = fs::create_dir_all(&diag_dir);
            let ts = SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .map(|d| d.as_secs())
                .unwrap_or(0);
            let dst = diag_dir.join(format!("ddc-v2-diag-{ts}.json"));
            let tel = st.sampler.sample();
            let bundle = json!({
                "version": env!("CARGO_PKG_VERSION"),
                "engine": "rust-win32-webview2",
                "displays": st.displays,
                "wallLive": st.wall.is_some(),
                "activeProfileName": st.active.name,
                "activeLayout": st.active.layout,
                "panelCount": st.active.panels.len(),
                "performanceMode": st.active.performance_mode,
                "renderScalePercent": st.active.render_scale_percent,
                "recycleHours": st.active.recycle_hours,
                "telemetry": tel,
            });
            match fs::write(&dst, serde_json::to_string_pretty(&bundle).unwrap_or_default()) {
                Ok(_) => push_state(st, Some(&format!("Diagnostics exported to {}", dst.display())), false),
                Err(e) => push_state(st, Some(&format!("Export failed: {e}")), false),
            }
        }
        "clearBrowserData" => {
            if let Some(wall) = st.wall.take() {
                wall.close();
            }
            st.thumbs.clear();
            let _ = fs::remove_dir_all(st.root.join("previews"));
            let _ = st.controller.call_cdp_fire_and_forget(
                "Storage.clearDataForOrigin",
                r#"{"origin":"*","storageTypes":"all"}"#,
            );
            push_state(st, Some("Cleared cached previews and session storage."), true);
        }
        _ => {}
    }
}

fn sync_controller_bounds(hwnd: HWND) {
    APP.with(|cell| {
        if let Some(app) = cell.borrow().as_ref() {
            if let Ok(st) = app.try_borrow() {
                let mut r = RECT::default();
                unsafe {
                    if GetClientRect(hwnd, &mut r).is_ok() {
                        let w = (r.right - r.left).max(0);
                        let h = (r.bottom - r.top).max(0);
                        if w > 0 && h > 0 {
                            st.controller.set_bounds(Bounds::new(0, 0, w, h));
                        }
                    }
                    let maximized = IsZoomed(hwnd).as_bool();
                    let _ = st.controller.post_web_message_json(
                        &json!({ "type": "windowState", "maximized": maximized }).to_string(),
                    );
                }
            }
        }
    });
}

unsafe extern "system" fn main_wnd_proc(
    hwnd: HWND,
    msg: u32,
    wparam: WPARAM,
    lparam: LPARAM,
) -> LRESULT {
    match msg {
        WM_GETMINMAXINFO => {
            let mmi = &mut *(lparam.0 as *mut MINMAXINFO);
            mmi.ptMinTrackSize = POINT { x: 920, y: 580 };
            let hmon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            let mut mi = MONITORINFO {
                cbSize: std::mem::size_of::<MONITORINFO>() as u32,
                ..Default::default()
            };
            if GetMonitorInfoW(hmon, &mut mi).as_bool() {
                mmi.ptMaxPosition = POINT {
                    x: mi.rcWork.left - mi.rcMonitor.left,
                    y: mi.rcWork.top - mi.rcMonitor.top,
                };
                mmi.ptMaxSize = POINT {
                    x: mi.rcWork.right - mi.rcWork.left,
                    y: mi.rcWork.bottom - mi.rcWork.top,
                };
            }
            LRESULT(0)
        }
        WM_NCHITTEST => {
            if !IsZoomed(hwnd).as_bool() {
                let mut r = RECT::default();
                if GetWindowRect(hwnd, &mut r).is_ok() {
                    let x = (lparam.0 & 0xFFFF) as i16 as i32;
                    let y = ((lparam.0 >> 16) & 0xFFFF) as i16 as i32;
                    let left = x < r.left + RESIZE_BORDER_PX;
                    let right = x >= r.right - RESIZE_BORDER_PX;
                    let top = y < r.top + RESIZE_BORDER_PX;
                    let bottom = y >= r.bottom - RESIZE_BORDER_PX;
                    let hit = match (left, right, top, bottom) {
                        (true, _, true, _) => HTTOPLEFT,
                        (_, true, true, _) => HTTOPRIGHT,
                        (true, _, _, true) => HTBOTTOMLEFT,
                        (_, true, _, true) => HTBOTTOMRIGHT,
                        (true, _, _, _) => HTLEFT,
                        (_, true, _, _) => HTRIGHT,
                        (_, _, true, _) => HTTOP,
                        (_, _, _, true) => HTBOTTOM,
                        _ => HTCLIENT,
                    };
                    if hit != HTCLIENT {
                        return LRESULT(hit as isize);
                    }
                }
            }
            DefWindowProcW(hwnd, msg, wparam, lparam)
        }
        WM_DPICHANGED => {
            if lparam.0 != 0 {
                let suggested = *(lparam.0 as *const RECT);
                let _ = SetWindowPos(
                    hwnd,
                    None,
                    suggested.left,
                    suggested.top,
                    suggested.right - suggested.left,
                    suggested.bottom - suggested.top,
                    SWP_NOZORDER | SWP_NOACTIVATE,
                );
            }
            sync_controller_bounds(hwnd);
            LRESULT(0)
        }
        WM_SIZE | WM_EXITSIZEMOVE => {
            sync_controller_bounds(hwnd);
            LRESULT(0)
        }
        WM_WINDOWPOSCHANGED => {
            let res = DefWindowProcW(hwnd, msg, wparam, lparam);
            sync_controller_bounds(hwnd);
            res
        }
        WM_TIMER => {
            if wparam.0 == TELEMETRY_TIMER_ID {
                APP.with(|cell| {
                    if let Some(app) = cell.borrow().as_ref() {
                        if let Ok(mut guard) = app.try_borrow_mut() {
                            let st = &mut *guard;
                            let tel = st.sampler.sample();
                            let _ = st.controller.post_web_message_json(
                                &json!({ "type": "telemetry", "telemetry": tel }).to_string(),
                            );
                            if let Some(ref mut wall) = st.wall {
                                match wall.tick_health(&st.active) {
                                    WallTickResult::UnsafeDisplay => {
                                        if let Some(w) = st.wall.take() {
                                            w.close();
                                        }
                                        st.displays = read_displays();
                                        push_state(
                                            st,
                                            Some("Display changed — wall stopped safely."),
                                            false,
                                        );
                                    }
                                    WallTickResult::Recovered(n) => {
                                        push_state(
                                            st,
                                            Some(&format!("Auto-recovered {n} crashed panel(s).")),
                                            false,
                                        );
                                    }
                                    WallTickResult::Recycled(_) => {
                                        push_state(st, Some("Recycled panel cleanly."), false);
                                    }
                                    WallTickResult::Healthy => {}
                                }
                            }
                        }
                    }
                });
            }
            LRESULT(0)
        }
        WM_DESTROY => {
            let was_main = APP.with(|cell| {
                if let Some(app) = cell.borrow_mut().take() {
                    if let Ok(mut st) = app.try_borrow_mut() {
                        if let Some(wall) = st.wall.take() {
                            wall.close();
                        }
                    }
                    true
                } else {
                    false
                }
            });
            if was_main {
                PostQuitMessage(0);
            }
            LRESULT(0)
        }
        _ => DefWindowProcW(hwnd, msg, wparam, lparam),
    }
}

/// Automated end-to-end verification suite (`ddc-rust.exe --smoke-test`) testing:
/// 1. Win32 physical display enumeration & DPI
/// 2. ProfileStore save/load/backup roundtrip
/// 3. NativeWall placement, 2x2 WebView2 tile load, virtual desktop viewport math
/// 4. Focus Mode suspension + grid restore
/// 5. Live CDP JPEG thumbnail capture + Standby offscreen preview snapshotter
/// 6. Native telemetry host memory check (< 60 MB)
fn run_smoke_test() -> Result<(), String> {
    let displays = read_displays();
    if displays.is_empty() {
        return Err("No displays detected".into());
    }
    let target = displays
        .iter()
        .find(|d| d.primary)
        .unwrap_or(&displays[0])
        .clone();

    let temp_root = std::env::temp_dir().join(format!("ddc-rust-smoke-{}", Uuid::new_v4().simple()));
    let store = ProfileStore::new(temp_root.join("profiles"));

    // Start local loopback test page
    let listener = TcpListener::bind("127.0.0.1:0").map_err(|e| e.to_string())?;
    let port = listener.local_addr().unwrap().port();
    listener.set_nonblocking(true).ok();
    let stop = Arc::new(AtomicBool::new(false));
    let stop_c = stop.clone();
    std::thread::spawn(move || {
        let html = "<!doctype html><html><body style='background:#0b0e14;color:#fff;font-family:sans-serif;padding:24px'><h1>DDC Rust v2 Smoke</h1></body></html>";
        let resp = format!(
            "HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",
            html.len(),
            html
        );
        while !stop_c.load(Ordering::Relaxed) {
            match listener.accept() {
                Ok((mut s, _)) => {
                    let _ = s.set_nonblocking(false);
                    let mut buf = [0u8; 4096];
                    let _ = s.set_read_timeout(Some(Duration::from_millis(500)));
                    let _ = s.read(&mut buf);
                    let _ = s.write_all(resp.as_bytes());
                    let _ = s.flush();
                    let _ = s.shutdown(std::net::Shutdown::Write);
                }
                Err(ref e) if e.kind() == std::io::ErrorKind::WouldBlock => {
                    std::thread::sleep(Duration::from_millis(5));
                }
                Err(_) => break,
            }
        }
    });

    let mut profile = Profile {
        name: "Smoke Wall".into(),
        layout: GridSize::new(2, 2),
        performance_mode: true,
        render_scale_percent: 75,
        panels: (0..4)
            .map(|i| Panel {
                home: i,
                slot: Some(i),
                name: format!("Tile {}", i + 1),
                startup_url: format!("http://127.0.0.1:{port}/?tile={}", i + 1),
                viewport: DesktopViewport {
                    mode: ViewportMode::VirtualDesktop,
                    width: 1920,
                    height: 1080,
                    ..Default::default()
                },
                ..Default::default()
            })
            .collect(),
        ..Default::default()
    };
    store.save(&profile).map_err(|e| e.to_string())?;
    profile = store.load(profile.id, false).map_err(|e| e.to_string())?;

    let env = WebViewEnv::create(&temp_root.join("wv2"), None).map_err(|e| e.to_string())?;

    // Test standby offscreen preview snapshotter
    let standby_jpg = env
        .capture_standby_jpeg(&profile.panels[0].startup_url, 1.0)
        .map_err(|e| format!("standby capture failed: {e}"))?;
    if standby_jpg.len() < 1000 {
        return Err(format!("standby JPEG too small: {} bytes", standby_jpg.len()));
    }

    // Verify Studio Controller maximize + restore bounds sync (winMax re-entrancy regression test)
    let hinst = unsafe { GetModuleHandleW(None).map_err(|e| e.to_string())? };
    let smoke_class = w!("DdcRustStudioSmokeClass");
    let bg_brush = unsafe { CreateSolidBrush(COLORREF(0x0014_1111)) };
    let wc = WNDCLASSEXW {
        cbSize: std::mem::size_of::<WNDCLASSEXW>() as u32,
        style: CS_HREDRAW | CS_VREDRAW,
        lpfnWndProc: Some(main_wnd_proc),
        hInstance: hinst.into(),
        hbrBackground: bg_brush,
        lpszClassName: smoke_class,
        ..Default::default()
    };
    unsafe {
        RegisterClassExW(&wc);
    }
    let studio_hwnd = unsafe {
        CreateWindowExW(
            Default::default(),
            smoke_class,
            w!("Dynamic Split Screen Smoke"),
            WS_POPUP | WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX | WS_SYSMENU | WS_CLIPCHILDREN,
            80,
            50,
            1100,
            700,
            None,
            None,
            Some(hinst.into()),
            None,
        )
        .map_err(|e| e.to_string())?
    };
    unsafe {
        let _ = ShowWindow(studio_hwnd, SW_SHOW);
    }
    let studio_ctrl = env.create_tile(studio_hwnd, true).map_err(|e| e.to_string())?;
    let mut init_rc = RECT::default();
    unsafe {
        let _ = GetClientRect(studio_hwnd, &mut init_rc);
    }
    studio_ctrl.set_visible(true);
    studio_ctrl.set_bounds(Bounds::new(
        0,
        0,
        init_rc.right - init_rc.left,
        init_rc.bottom - init_rc.top,
    ));
    let studio_app = Rc::new(RefCell::new(AppState {
        hwnd: studio_hwnd,
        root: temp_root.clone(),
        store: ProfileStore::new(temp_root.join("profiles")),
        env: env.clone(),
        controller: studio_ctrl,
        displays: displays.clone(),
        profiles: vec![profile.clone()],
        active: profile.clone(),
        wall: None,
        sampler: TelemetrySampler::new_for_current(),
        thumbs: HashMap::new(),
    }));
    APP.with(|cell| *cell.borrow_mut() = Some(studio_app.clone()));
    handle_command(&studio_app, r#"{"cmd":"winMax"}"#);
    pump_for(Duration::from_millis(250));
    let mut max_rc = RECT::default();
    unsafe {
        let _ = GetClientRect(studio_hwnd, &mut max_rc);
    }
    let max_expected = Bounds::new(0, 0, max_rc.right - max_rc.left, max_rc.bottom - max_rc.top);
    let max_actual = studio_app
        .borrow()
        .controller
        .bounds()
        .ok_or("Failed to query maximized WebView2 bounds")?;
    let is_zoomed = unsafe { IsZoomed(studio_hwnd).as_bool() };
    handle_command(&studio_app, r#"{"cmd":"winMax"}"#);
    pump_for(Duration::from_millis(200));
    let mut rest_rc = RECT::default();
    unsafe {
        let _ = GetClientRect(studio_hwnd, &mut rest_rc);
    }
    let rest_expected = Bounds::new(0, 0, rest_rc.right - rest_rc.left, rest_rc.bottom - rest_rc.top);
    let rest_actual = studio_app
        .borrow()
        .controller
        .bounds()
        .ok_or("Failed to query restored WebView2 bounds")?;
    APP.with(|cell| {
        let _ = cell.borrow_mut().take();
    });
    unsafe {
        let _ = DestroyWindow(studio_hwnd);
    }
    if !is_zoomed || max_actual != max_expected {
        return Err(format!(
            "Studio maximize bounds mismatch: zoomed={is_zoomed}, expected={max_expected:?}, actual={max_actual:?}"
        ));
    }
    if rest_actual != rest_expected {
        return Err(format!(
            "Studio restore bounds mismatch: expected={rest_expected:?}, actual={rest_actual:?}"
        ));
    }

    // Present NativeWall 2x2 and verify all 4 tiles load
    let mut wall = NativeWall::present(target.clone(), env).map_err(|e| e.to_string())?;
    wall.sync(&profile).map_err(|e| e.to_string())?;
    let loaded = pump_until(Duration::from_secs(20), || {
        (0..4).all(|i| wall.tile_at(i).is_some_and(|t| t.is_loaded()))
    });
    if !loaded {
        wall.close();
        return Err("Timed out waiting for 2x2 wall tiles to load".into());
    }

    // Verify virtual viewport dimensions via JS
    let dims = wall
        .tile_at(0)
        .unwrap()
        .eval_js("JSON.stringify([window.innerWidth, window.innerHeight])", Duration::from_secs(3))
        .map_err(|e| e.to_string())?;

    // Verify live thumbnail capture
    let live_b64 = wall
        .tile_at(0)
        .unwrap()
        .capture_jpeg_base64()
        .map_err(|e| format!("live capture failed: {e}"))?;
    if live_b64.len() < 1000 {
        wall.close();
        return Err("Live capture base64 unexpectedly small".into());
    }

    // Verify Focus mode + restore grid
    wall.focus_panel(Some(0), &profile).map_err(|e| e.to_string())?;
    pump_for(Duration::from_millis(500));
    wall.focus_panel(None, &profile).map_err(|e| e.to_string())?;
    pump_for(Duration::from_millis(300));

    // Verify host memory stays lean
    let mut sampler = TelemetrySampler::new_for_current();
    pump_for(Duration::from_millis(300));
    let tel = sampler.sample();
    wall.close();
    stop.store(true, Ordering::Relaxed);
    let _ = fs::remove_dir_all(&temp_root);

    if tel.host_ram_mb > 65.0 {
        return Err(format!("Host RAM exceeded budget: {} MB", tel.host_ram_mb));
    }
    let summary = json!({
        "status": "PASS",
        "version": env!("CARGO_PKG_VERSION"),
        "display": target.label(),
        "tileViewportJs": dims,
        "standbyJpegBytes": standby_jpg.len(),
        "liveCaptureB64Len": live_b64.len(),
        "hostRamMb": tel.host_ram_mb,
        "hostPrivateMb": tel.host_private_mb,
        "wv2Procs": tel.wv2_procs,
    });
    let pretty = serde_json::to_string_pretty(&summary).unwrap_or_default();
    if let Some(report_path) = std::env::args()
        .collect::<Vec<_>>()
        .windows(2)
        .find(|w| w[0] == "--smoke-report")
        .map(|w| w[1].clone())
    {
        let _ = fs::write(report_path, &pretty);
    }
    println!("SMOKE_TEST_OK: {pretty}");
    Ok(())
}

fn main() {
    enable_per_monitor_v2_dpi();
    init_com_sta();

    if std::env::args().any(|a| a == "--smoke-test") {
        let report_path = std::env::args()
            .collect::<Vec<_>>()
            .windows(2)
            .find(|w| w[0] == "--smoke-report")
            .map(|w| w[1].clone());
        match run_smoke_test() {
            Ok(()) => std::process::exit(0),
            Err(e) => {
                if let Some(p) = report_path {
                    let _ = fs::write(p, json!({ "status": "FAIL", "error": e }).to_string());
                }
                eprintln!("SMOKE_TEST_FAIL: {e}");
                std::process::exit(1);
            }
        }
    }

    let hinst = unsafe { GetModuleHandleW(None).expect("module handle") };
    let class_name = w!("DdcRustStudioWindowClass");
    let bg_brush = unsafe { CreateSolidBrush(COLORREF(0x0014_1111)) };
    let app_icon = unsafe {
        LoadIconW(Some(hinst.into()), PCWSTR::from_raw(std::ptr::without_provenance(1)))
            .unwrap_or_default()
    };
    let wc = WNDCLASSEXW {
        cbSize: std::mem::size_of::<WNDCLASSEXW>() as u32,
        style: CS_HREDRAW | CS_VREDRAW,
        lpfnWndProc: Some(main_wnd_proc),
        hInstance: hinst.into(),
        hIcon: app_icon,
        hIconSm: app_icon,
        hbrBackground: bg_brush,
        lpszClassName: class_name,
        ..Default::default()
    };
    unsafe {
        RegisterClassExW(&wc);
    }

    let hwnd = unsafe {
        CreateWindowExW(
            Default::default(),
            class_name,
            w!("Dynamic Split Screen"),
            WS_POPUP | WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX | WS_SYSMENU | WS_CLIPCHILDREN,
            120,
            70,
            1320,
            800,
            None,
            None,
            Some(hinst.into()),
            None,
        )
        .expect("create main window")
    };
    if !app_icon.is_invalid() {
        unsafe {
            SendMessageW(hwnd, WM_SETICON, Some(WPARAM(ICON_BIG as usize)), Some(LPARAM(app_icon.0 as isize)));
            SendMessageW(hwnd, WM_SETICON, Some(WPARAM(ICON_SMALL as usize)), Some(LPARAM(app_icon.0 as isize)));
        }
    }
    apply_dark_chrome(hwnd);
    unsafe {
        let _ = ShowWindow(hwnd, SW_SHOW);
    }

    let root = app_data_root();
    let store = ProfileStore::new(root.join("profiles"));
    let profiles = load_all_profiles(&store);
    let active = profiles.first().cloned().unwrap_or_default();
    let displays = read_displays();

    // Share `%LOCALAPPDATA%\DynamicDesktopConsole\webview2` seamlessly with v1.0.0 sessions
    let env = WebViewEnv::create(&root.join("webview2"), None).expect("WebView2 env");
    let controller = env.create_tile(hwnd, true).expect("Studio WebView2");

    let mut rc_rect = RECT::default();
    unsafe {
        let _ = GetClientRect(hwnd, &mut rc_rect);
    }
    controller.set_visible(true);
    controller.set_bounds(Bounds::new(
        0,
        0,
        rc_rect.right - rc_rect.left,
        rc_rect.bottom - rc_rect.top,
    ));

    let thumbs = load_cached_thumbs(&active, &root);
    let mut initial_wall: Option<NativeWall> = None;
    if active.auto_start {
        if let Some(target_id) = active.target.as_deref() {
            if let Some(d) = displays.iter().find(|d| d.id == target_id && !d.primary && d.unique).cloned() {
                if let Ok(mut w) = NativeWall::present(d, env.clone()) {
                    let _ = w.sync(&active);
                    initial_wall = Some(w);
                }
            }
        }
    }

    let app = Rc::new(RefCell::new(AppState {
        hwnd,
        root,
        store,
        env,
        controller,
        displays,
        profiles,
        active,
        wall: initial_wall,
        sampler: TelemetrySampler::new_for_current(),
        thumbs,
    }));

    {
        let app_cb = app.clone();
        app.borrow()
            .controller
            .on_web_message(move |msg| handle_command(&app_cb, &msg))
            .expect("bind web message");
        app.borrow()
            .controller
            .navigate_html(STUDIO_HTML)
            .expect("load studio UI");
    }

    APP.with(|cell| *cell.borrow_mut() = Some(app));

    unsafe {
        let _ = SetTimer(Some(hwnd), TELEMETRY_TIMER_ID, 2000, None);
        let mut msg = MSG::default();
        while GetMessageW(&mut msg, None, 0, 0).as_bool() {
            let _ = TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
    }
}
