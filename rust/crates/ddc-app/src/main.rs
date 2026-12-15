#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

use std::cell::RefCell;
use std::collections::HashMap;
use std::path::PathBuf;
use std::rc::Rc;

use ddc_core::{Bounds, GridSize, Panel, Profile, ProfileStore, Urls};
use ddc_win32::displays::{apply_dark_chrome, enable_per_monitor_v2_dpi, read_displays, DisplayInfo};
use ddc_win32::telemetry::TelemetrySampler;
use ddc_win32::wall::NativeWall;
use ddc_win32::webview::{init_com_sta, WebViewEnv, WebViewTile};
use serde_json::{json, Value};
use uuid::Uuid;
use windows::core::w;
use windows::Win32::Foundation::{COLORREF, HWND, LPARAM, LRESULT, RECT, WPARAM};
use windows::Win32::Graphics::Gdi::CreateSolidBrush;
use windows::Win32::System::LibraryLoader::GetModuleHandleW;
use windows::Win32::UI::Input::KeyboardAndMouse::ReleaseCapture;
use windows::Win32::UI::WindowsAndMessaging::{
    CreateWindowExW, DefWindowProcW, DestroyWindow, DispatchMessageW, GetClientRect, GetMessageW,
    IsZoomed, PostQuitMessage, RegisterClassExW, SendMessageW, SetTimer, ShowWindow,
    TranslateMessage, CS_HREDRAW, CS_VREDRAW, HTCAPTION, MSG, SW_MAXIMIZE, SW_MINIMIZE, SW_RESTORE,
    SW_SHOW, WM_DESTROY, WM_NCLBUTTONDOWN, WM_SIZE, WM_TIMER, WNDCLASSEXW, WS_CLIPCHILDREN,
    WS_MINIMIZEBOX, WS_MAXIMIZEBOX, WS_POPUP, WS_SYSMENU, WS_THICKFRAME,
};

const STUDIO_HTML: &str = include_str!("../ui/studio.html");
const TELEMETRY_TIMER_ID: usize = 1001;

struct AppState {
    hwnd: HWND,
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

fn load_all_profiles(store: &ProfileStore) -> Vec<Profile> {
    let mut out = Vec::new();
    for id in store.list() {
        if let Ok(p) = store.load(id, false) {
            out.push(p);
        }
    }
    out.sort_by(|a, b| a.name.to_lowercase().cmp(&b.name.to_lowercase()));
    out
}

fn load_cached_thumbs(_profile: &Profile, _root: &std::path::Path) -> HashMap<String, String> {
    HashMap::new()
}

fn push_state(st: &AppState, notice: Option<&str>) {
    let payload = json!({
        "type": "state",
        "displays": st.displays,
        "profiles": st.profiles,
        "active": st.active,
        "wallLive": st.wall.is_some(),
        "focusSlot": st.wall.as_ref().and_then(|w| w.focus_slot()),
        "thumbs": st.thumbs,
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
            push_state(&st, Some(""));
            let tel = st.sampler.sample();
            let _ = st
                .controller
                .post_web_message_json(&json!({ "type": "telemetry", "telemetry": tel }).to_string());
        }
        "winDrag" => unsafe {
            let hwnd = st.hwnd;
            drop(guard);
            let _ = ReleaseCapture();
            SendMessageW(hwnd, WM_NCLBUTTONDOWN, Some(WPARAM(HTCAPTION as usize)), Some(LPARAM(0)));
        },
        "winMin" => unsafe {
            let _ = ShowWindow(st.hwnd, SW_MINIMIZE);
        },
        "winMax" => unsafe {
            let cmd = if IsZoomed(st.hwnd).as_bool() {
                SW_RESTORE
            } else {
                SW_MAXIMIZE
            };
            let _ = ShowWindow(st.hwnd, cmd);
        },
        "winClose" => unsafe {
            if let Some(wall) = st.wall.take() {
                wall.close();
            }
            let _ = DestroyWindow(st.hwnd);
        },
        "refresh" => {
            st.displays = read_displays();
            if let Some(ref wall) = st.wall {
                for p in &st.active.panels {
                    if let Some(slot) = p.slot {
                        if let Some(tile) = wall.tile_at(slot) {
                            if let Ok(b64) = tile.capture_jpeg_base64() {
                                st.thumbs.insert(
                                    p.startup_url.clone(),
                                    format!("data:image/jpeg;base64,{b64}"),
                                );
                            }
                        }
                    }
                }
            }
            push_state(&st, Some("Displays refreshed."));
        }
        "newProfile" => {
            st.active = Profile::default();
            push_state(&st, Some("Created new unsaved layout."));
        }
        "selectProfile" => {
            if let Some(id_str) = msg.get("id").and_then(|v| v.as_str()) {
                if let Ok(id) = Uuid::parse_str(id_str) {
                    if let Some(found) = st.profiles.iter().find(|p| p.id == id).cloned() {
                        st.active = found;
                        if let Some(ref mut wall) = st.wall {
                            let _ = wall.sync(&st.active);
                        }
                        push_state(&st, Some(""));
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
                    push_state(&st, Some("Layout saved."));
                }
                Err(e) => push_state(&st, Some(&format!("Save failed: {e}"))),
            }
        }
        "deleteProfile" => {
            if let Some(id_str) = msg.get("id").and_then(|v| v.as_str()) {
                if let Ok(id) = Uuid::parse_str(id_str) {
                    st.store.delete(id);
                    st.profiles = load_all_profiles(&st.store);
                    if st.active.id == id {
                        st.active = st.profiles.first().cloned().unwrap_or_default();
                    }
                    push_state(&st, Some("Layout deleted."));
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
                push_state(&st, Some(""));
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
                push_state(&st, Some("Invalid URL (use clean http:// or https:// without tokens)."));
                return;
            }
            if let Some(existing) = st.active.panels.iter_mut().find(|p| p.slot == Some(slot)) {
                existing.name = if name.is_empty() { format!("Panel {}", slot + 1) } else { name };
                existing.startup_url = url;
                existing.zoom = zoom;
            } else {
                st.active.panels.push(Panel {
                    home: slot,
                    slot: Some(slot),
                    name: if name.is_empty() { format!("Panel {}", slot + 1) } else { name },
                    startup_url: url,
                    zoom,
                    ..Default::default()
                });
            }
            if let Some(ref mut wall) = st.wall {
                let _ = wall.sync(&st.active);
            }
            push_state(&st, Some("Panel applied."));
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
                push_state(&st, Some("Panel duplicated (shares browser session)."));
            }
        }
        "clearPanel" => {
            let slot = msg.get("slot").and_then(|v| v.as_i64()).unwrap_or(0) as i32;
            st.active.panels.retain(|p| p.slot != Some(slot));
            if let Some(ref mut wall) = st.wall {
                let _ = wall.sync(&st.active);
            }
            push_state(&st, Some("Panel cleared."));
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
            if let Some(ref mut wall) = st.wall {
                let _ = wall.arrange(&st.active);
            }
            push_state(&st, Some("Performance settings applied."));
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
                push_state(&st, Some("Select a valid display first."));
                return;
            };
            if let Some(old) = st.wall.take() {
                old.close();
            }
            match NativeWall::present(target, st.env.clone()) {
                Ok(mut wall) => {
                    let _ = wall.sync(&st.active);
                    st.wall = Some(wall);
                    push_state(&st, Some("Wall is live."));
                }
                Err(e) => push_state(&st, Some(&format!("Failed to start wall: {e}"))),
            }
        }
        "stopWall" => {
            if let Some(wall) = st.wall.take() {
                wall.close();
            }
            push_state(&st, Some("Wall stopped."));
        }
        "focusPanel" => {
            let slot = msg.get("slot").and_then(|v| v.as_i64()).map(|s| s as i32);
            let active = st.active.clone();
            if let Some(ref mut wall) = st.wall {
                let _ = wall.focus_panel(slot, &active);
            }
            push_state(&st, Some(""));
        }
        "reloadPanel" => {
            let slot = msg.get("slot").and_then(|v| v.as_i64()).unwrap_or(0) as i32;
            if let Some(ref wall) = st.wall {
                wall.reload_slot(slot);
            }
        }
        _ => {}
    }
}

unsafe extern "system" fn main_wnd_proc(
    hwnd: HWND,
    msg: u32,
    wparam: WPARAM,
    lparam: LPARAM,
) -> LRESULT {
    match msg {
        WM_SIZE => {
            APP.with(|cell| {
                if let Some(app) = cell.borrow().as_ref() {
                    if let Ok(st) = app.try_borrow() {
                        let mut r = RECT::default();
                        if GetClientRect(hwnd, &mut r).is_ok() {
                            st.controller.set_bounds(Bounds::new(
                                0,
                                0,
                                r.right - r.left,
                                r.bottom - r.top,
                            ));
                        }
                    }
                }
            });
            LRESULT(0)
        }
        WM_TIMER => {
            if wparam.0 == TELEMETRY_TIMER_ID {
                APP.with(|cell| {
                    if let Some(app) = cell.borrow().as_ref() {
                        if let Ok(mut st) = app.try_borrow_mut() {
                            let tel = st.sampler.sample();
                            let _ = st.controller.post_web_message_json(
                                &json!({ "type": "telemetry", "telemetry": tel }).to_string(),
                            );
                        }
                    }
                });
            }
            LRESULT(0)
        }
        WM_DESTROY => {
            APP.with(|cell| {
                if let Some(app) = cell.borrow_mut().take() {
                    if let Ok(mut st) = app.try_borrow_mut() {
                        if let Some(wall) = st.wall.take() {
                            wall.close();
                        }
                    }
                }
            });
            PostQuitMessage(0);
            LRESULT(0)
        }
        _ => DefWindowProcW(hwnd, msg, wparam, lparam),
    }
}

fn main() {
    enable_per_monitor_v2_dpi();
    init_com_sta();

    let hinst = unsafe { GetModuleHandleW(None).expect("module handle") };
    let class_name = w!("DdcRustStudioWindowClass");
    let bg_brush = unsafe { CreateSolidBrush(COLORREF(0x0014_1111)) }; // #111114
    let wc = WNDCLASSEXW {
        cbSize: std::mem::size_of::<WNDCLASSEXW>() as u32,
        style: CS_HREDRAW | CS_VREDRAW,
        lpfnWndProc: Some(main_wnd_proc),
        hInstance: hinst.into(),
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
            w!("Dynamic Desktop Console"),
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
    apply_dark_chrome(hwnd);
    unsafe {
        let _ = ShowWindow(hwnd, SW_SHOW);
    }

    let root = app_data_root();
    let store = ProfileStore::new(root.join("profiles"));
    let profiles = load_all_profiles(&store);
    let active = profiles.first().cloned().unwrap_or_default();
    let displays = read_displays();

    let env = WebViewEnv::create(&root.join("webview2-rust"), None).expect("WebView2 env");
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
    let app = Rc::new(RefCell::new(AppState {
        hwnd,
        store,
        env,
        controller,
        displays,
        profiles,
        active,
        wall: None,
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
