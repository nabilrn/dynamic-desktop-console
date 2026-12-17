#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

use std::cell::RefCell;
use std::collections::{HashMap, VecDeque};
use std::fs;
use std::io::{Read, Write};
use std::net::TcpListener;
use std::path::{Path, PathBuf};
use std::rc::Rc;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Arc;
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use base64::Engine;
use ddc_core::{
    Bounds, DesktopViewport, GridSize, Panel, Profile, ProfileStore, Urls, ViewportFit,
    ViewportMode,
};
use ddc_win32::displays::{apply_dark_chrome, enable_per_monitor_v2_dpi, read_displays, DisplayInfo};
use ddc_win32::telemetry::TelemetrySampler;
use ddc_win32::wall::{show_identify_overlays, NativeWall, WallTickResult};
use ddc_win32::webview::{init_com_sta, pump_for, pump_until, WebViewEnv, WebViewTile};
use serde_json::{json, Map, Value};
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
    GetWindowRect, IsZoomed, KillTimer, LoadIconW, PostMessageW, PostQuitMessage, RegisterClassExW,
    SendMessageW, SetTimer, SetWindowPos, ShowWindow, TranslateMessage, CS_HREDRAW, CS_VREDRAW,
    HTBOTTOM, HTBOTTOMLEFT, HTBOTTOMRIGHT, HTCAPTION, HTCLIENT, HTLEFT, HTRIGHT, HTTOP, HTTOPLEFT,
    HTTOPRIGHT, HWND_BOTTOM, ICON_BIG, ICON_SMALL, MINMAXINFO, MSG, SWP_NOACTIVATE, SWP_NOZORDER,
    SWP_SHOWWINDOW, SW_MAXIMIZE, SW_MINIMIZE, SW_RESTORE, SW_SHOW, WM_APP, WM_DESTROY,
    WM_DPICHANGED, WM_EXITSIZEMOVE, WM_GETMINMAXINFO, WM_NCHITTEST, WM_NCLBUTTONDOWN, WM_SETICON,
    WM_SIZE, WM_TIMER, WM_WINDOWPOSCHANGED, WNDCLASSEXW, WS_CLIPCHILDREN, WS_EX_NOACTIVATE,
    WS_MAXIMIZEBOX, WS_MINIMIZEBOX, WS_POPUP, WS_SYSMENU, WS_THICKFRAME,
};

const STUDIO_HTML: &str = include_str!("../ui/studio.html");
const TELEMETRY_TIMER_ID: usize = 1001;
const PREVIEW_TIMER_ID: usize = 1002;
const CMD_RETRY_TIMER_ID: usize = 1003;
const WM_APP_CMD: u32 = WM_APP + 1;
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
    wall_busy: bool,
    sampler: TelemetrySampler,
    thumbs: HashMap<String, String>,
    previews_enabled: bool,
    preview_queue: VecDeque<(String, f64)>,
    preview_busy: bool,
    preview_notify_done: bool,
    preview_cancel: Arc<AtomicBool>,
    live_preview_cursor: usize,
    auto_resume_target: Option<String>,
    debug_log: VecDeque<Value>,
    last_tile_states: HashMap<i32, String>,
}

thread_local! {
    static APP: RefCell<Option<Rc<RefCell<AppState>>>> = const { RefCell::new(None) };
    static CMD_RUNNING: std::cell::Cell<bool> = const { std::cell::Cell::new(false) };
    static PENDING_CMDS: RefCell<VecDeque<String>> = const { RefCell::new(VecDeque::new()) };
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

/// Returns (`ISO-8601 UTC timestamp`, `YYYYMMDD`) without extra dependencies.
fn utc_now_parts() -> (String, String) {
    let d = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default();
    let secs = d.as_secs() as i64;
    let ms = d.subsec_millis();
    let days = secs.div_euclid(86_400);
    let sod = secs.rem_euclid(86_400);
    let z = days + 719_468;
    let era = z.div_euclid(146_097);
    let doe = z - era * 146_097;
    let yoe = (doe - doe / 1460 + doe / 36_524 - doe / 146_096) / 365;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let day = doy - (153 * mp + 2) / 5 + 1;
    let month = if mp < 10 { mp + 3 } else { mp - 9 };
    let year = yoe + era * 400 + if month <= 2 { 1 } else { 0 };
    (
        format!(
            "{year:04}-{month:02}-{day:02}T{:02}:{:02}:{:02}.{ms:03}Z",
            sod / 3600,
            (sod % 3600) / 60,
            sod % 60
        ),
        format!("{year:04}{month:02}{day:02}"),
    )
}

/// Records a debug event: appends to `%LOCALAPPDATA%\DynamicDesktopConsole\logs\YYYYMMDD.jsonl`
/// (same format as C# v1.0.0), keeps a 300-entry ring buffer, and streams it live to the Studio UI.
fn log_event(st: &mut AppState, kind: &str, detail: &str) {
    let (utc, day) = utc_now_parts();
    let entry = json!({ "utc": utc, "kind": kind, "detail": detail });
    let dir = st.root.join("logs");
    if fs::create_dir_all(&dir).is_ok() {
        if let Ok(mut f) = fs::OpenOptions::new()
            .create(true)
            .append(true)
            .open(dir.join(format!("{day}.jsonl")))
        {
            let _ = writeln!(f, "{entry}");
        }
    }
    st.debug_log.push_back(entry.clone());
    while st.debug_log.len() > 300 {
        st.debug_log.pop_front();
    }
    let _ = st
        .controller
        .post_web_message_json(&json!({ "type": "debugEvent", "entry": entry }).to_string());
}

fn arm_preview_timer(hwnd: HWND) {
    unsafe {
        let _ = SetTimer(Some(hwnd), PREVIEW_TIMER_ID, 200, None);
    }
}

fn stop_preview_timer(hwnd: HWND) {
    unsafe {
        let _ = KillTimer(Some(hwnd), PREVIEW_TIMER_ID);
    }
}

fn enqueue_standby_previews(st: &mut AppState, include_cached: bool) {
    if !st.previews_enabled || st.wall.is_some() {
        return;
    }
    let mut seen = Vec::new();
    for p in &st.active.panels {
        if p.slot.is_none() || !Urls::web(&p.startup_url) {
            continue;
        }
        if !include_cached && st.thumbs.contains_key(&p.startup_url) {
            continue;
        }
        if seen.iter().any(|u: &String| u == &p.startup_url) {
            continue;
        }
        seen.push(p.startup_url.clone());
        if !st
            .preview_queue
            .iter()
            .any(|(u, _)| u == &p.startup_url)
        {
            st.preview_queue.push_back((p.startup_url.clone(), p.zoom));
        }
    }
    if !st.preview_queue.is_empty() {
        arm_preview_timer(st.hwnd);
    }
}

fn push_state(st: &AppState, notice: Option<&str>, clear_thumbs: bool, force_form_sync: bool) {
    let tile_states: Map<String, Value> = st
        .wall
        .as_ref()
        .map(|w| {
            w.tile_snapshots()
                .into_iter()
                .filter_map(|(slot, snap)| {
                    serde_json::to_value(snap)
                        .ok()
                        .map(|v| (slot.to_string(), v))
                })
                .collect()
        })
        .unwrap_or_default();

    let mut obj = Map::new();
    obj.insert("type".into(), json!("state"));
    obj.insert("displays".into(), json!(st.displays));
    obj.insert("profiles".into(), json!(st.profiles));
    obj.insert("active".into(), json!(st.active));
    obj.insert("wallLive".into(), json!(st.wall.is_some() || st.wall_busy));
    obj.insert(
        "focusSlot".into(),
        json!(st.wall.as_ref().and_then(|w| w.focus_slot())),
    );
    obj.insert(
        "anyWebsiteFs".into(),
        json!(st.wall.as_ref().is_some_and(|w| w.any_website_fullscreen())),
    );
    obj.insert("tileStates".into(), Value::Object(tile_states));
    obj.insert("thumbs".into(), json!(st.thumbs));
    obj.insert("clearThumbs".into(), json!(clear_thumbs));
    obj.insert(
        "previewBusy".into(),
        json!(!st.preview_queue.is_empty() || st.preview_busy),
    );
    obj.insert("forceFormSync".into(), json!(force_form_sync));
    if let Some(n) = notice {
        obj.insert("notice".into(), json!(n));
    }
    let _ = st
        .controller
        .post_web_message_json(&Value::Object(obj).to_string());
}

/// Safely syncs the live `NativeWall` WITHOUT holding `AppState::borrow_mut()` while WebView2
/// controller creation pumps Win32 messages (eliminates `RefCell` re-entrancy panics).
fn sync_wall_safe(app: &Rc<RefCell<AppState>>, notice: Option<&str>, clear_thumbs: bool, force_form_sync: bool) {
    let checkout = {
        let Ok(mut guard) = app.try_borrow_mut() else {
            return;
        };
        let st = &mut *guard;
        if st.wall_busy {
            push_state(st, notice, clear_thumbs, force_form_sync);
            return;
        }
        if let Some(wall) = st.wall.take() {
            st.wall_busy = true;
            Some((wall, st.active.clone()))
        } else {
            push_state(st, notice, clear_thumbs, force_form_sync);
            return;
        }
    };

    if let Some((mut wall, active)) = checkout {
        let res = wall.sync(&active);
        let certs = wall.drain_pending_certs();
        if let Ok(mut guard) = app.try_borrow_mut() {
            let st = &mut *guard;
            st.wall_busy = false;
            st.wall = Some(wall);
            for cert in certs {
                let _ = st.controller.post_web_message_json(
                    &json!({ "type": "certPrompt", "cert": cert }).to_string(),
                );
            }
            match res {
                Ok(()) => push_state(st, notice, clear_thumbs, force_form_sync),
                Err(e) => {
                    let note = format!("Wall sync error: {e}");
                    log_event(st, "error", &note);
                    push_state(st, Some(&note), clear_thumbs, force_form_sync);
                }
            }
        }
    }
}

/// CRITICAL WebView2 re-entrancy rule:
/// NEVER run nested Win32 message loops (`pump_until` / `CreateCoreWebView2Controller` / `ShowWindow`)
/// synchronously inside `WebMessageReceived`! Doing so blocks WebView2's COM STA IPC queue and causes
/// `CreateCoreWebView2Controller` to time out after 20s. Posting `WM_APP_CMD` returns immediately to
/// WebView2 and executes the command on the top-level Win32 message loop (like C# `Dispatcher.BeginInvoke`).
fn enqueue_web_command(hwnd: HWND, raw_json: String) {
    PENDING_CMDS.with(|q| q.borrow_mut().push_back(raw_json));
    unsafe {
        let _ = PostMessageW(Some(hwnd), WM_APP_CMD, WPARAM(0), LPARAM(0));
    }
}

fn drain_pending_commands(app: &Rc<RefCell<AppState>>) {
    let already_running = CMD_RUNNING.with(|c| {
        if c.get() {
            true
        } else {
            c.set(true);
            false
        }
    });
    if already_running {
        return;
    }

    loop {
        // Never spin if an outer borrow (e.g. eval_js in tests) is active; schedule a 25ms retry timer.
        if app.try_borrow_mut().is_err() {
            if let Ok(st) = app.try_borrow() {
                let hwnd = st.hwnd;
                unsafe {
                    let _ = SetTimer(Some(hwnd), CMD_RETRY_TIMER_ID, 25, None);
                }
            }
            break;
        }
        let next = PENDING_CMDS.with(|q| q.borrow_mut().pop_front());
        match next {
            Some(cmd_json) => handle_command_inner(app, &cmd_json),
            None => break,
        }
    }
    CMD_RUNNING.with(|c| c.set(false));
}

fn handle_command(app: &Rc<RefCell<AppState>>, raw_json: &str) {
    PENDING_CMDS.with(|q| q.borrow_mut().push_back(raw_json.to_string()));
    drain_pending_commands(app);
}

fn handle_command_inner(app: &Rc<RefCell<AppState>>, raw_json: &str) {
    let Ok(msg) = serde_json::from_str::<Value>(raw_json) else {
        return;
    };
    let cmd = msg.get("cmd").and_then(|v| v.as_str()).unwrap_or("");
    let Ok(mut guard) = app.try_borrow_mut() else {
        PENDING_CMDS.with(|q| q.borrow_mut().push_back(raw_json.to_string()));
        return;
    };
    let st = &mut *guard;

    match cmd {
        "init" => {
            enqueue_standby_previews(st, false);
            push_state(st, Some(""), false, true);
            let entries: Vec<Value> = st.debug_log.iter().cloned().collect();
            let _ = st.controller.post_web_message_json(
                &json!({ "type": "debugLog", "entries": entries }).to_string(),
            );
            let tel = st.sampler.sample();
            let _ = st.controller.post_web_message_json(
                &json!({ "type": "telemetry", "telemetry": tel }).to_string(),
            );
            let maximized = unsafe { IsZoomed(st.hwnd).as_bool() };
            let _ = st.controller.post_web_message_json(
                &json!({ "type": "windowState", "maximized": maximized }).to_string(),
            );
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
            let sw = if IsZoomed(hwnd).as_bool() {
                SW_RESTORE
            } else {
                SW_MAXIMIZE
            };
            drop(guard);
            let _ = ShowWindow(hwnd, sw);
            sync_controller_bounds(hwnd);
        },
        "winClose" => unsafe {
            let hwnd = st.hwnd;
            stop_preview_timer(hwnd);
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
        "setPreviewsEnabled" => {
            let enabled = msg.get("enabled").and_then(|v| v.as_bool()).unwrap_or(true);
            st.previews_enabled = enabled;
            if !enabled {
                st.preview_queue.clear();
                stop_preview_timer(st.hwnd);
            } else {
                enqueue_standby_previews(st, false);
            }
            push_state(st, None, false, false);
        }
        "refresh" => {
            st.displays = read_displays();
            if st.wall.is_some() && !st.wall_busy {
                let wall = st.wall.take().unwrap();
                st.wall_busy = true;
                let panels: Vec<(i32, String, f64)> = if st.previews_enabled {
                    st.active
                        .panels
                        .iter()
                        .filter_map(|p| p.slot.map(|s| (s, p.startup_url.clone(), p.zoom)))
                        .collect()
                } else {
                    Vec::new()
                };
                let root = st.root.clone();
                drop(guard);

                let mut captured = Vec::new();
                for (slot, url, zoom) in panels {
                    if let Some(tile) = wall.tile_at(slot) {
                        if tile.is_loaded() {
                            if let Ok(b64) = tile.capture_jpeg_base64() {
                                if let Ok(bytes) = base64::engine::general_purpose::STANDARD
                                    .decode(b64.as_bytes())
                                {
                                    save_preview_disk(&root, &url, zoom, &bytes);
                                }
                                captured.push((url, format!("data:image/jpeg;base64,{b64}")));
                            }
                        }
                    }
                }
                if let Ok(mut g2) = app.try_borrow_mut() {
                    let st2 = &mut *g2;
                    st2.wall_busy = false;
                    st2.wall = Some(wall);
                    let count = captured.len();
                    for (url, data_url) in captured {
                        st2.thumbs.insert(url, data_url);
                    }
                    let note = if count > 0 {
                        format!("Displays & {count} live preview(s) refreshed.")
                    } else {
                        "Displays refreshed.".to_string()
                    };
                    push_state(st2, Some(&note), false, false);
                }
            } else {
                st.preview_cancel.store(false, Ordering::Relaxed);
                st.preview_queue.clear();
                enqueue_standby_previews(st, true);
                st.preview_notify_done = !st.preview_queue.is_empty();
                let note = if !st.preview_queue.is_empty() {
                    format!(
                        "Displays refreshed — updating {} standby preview(s)...",
                        st.preview_queue.len()
                    )
                } else {
                    "Displays refreshed.".to_string()
                };
                push_state(st, Some(&note), false, false);
            }
        }
        "newProfile" => {
            st.active = Profile::default();
            st.thumbs.clear();
            st.preview_queue.clear();
            stop_preview_timer(st.hwnd);
            drop(guard);
            sync_wall_safe(app, Some("Created new unsaved layout."), true, true);
        }
        "selectProfile" => {
            if let Some(id_str) = msg.get("id").and_then(|v| v.as_str()) {
                if let Ok(id) = Uuid::parse_str(id_str) {
                    if let Some(found) = st.profiles.iter().find(|p| p.id == id).cloned() {
                        st.active = found;
                        st.thumbs = load_cached_thumbs(&st.active, &st.root);
                        st.preview_queue.clear();
                        if st.wall.is_none() {
                            enqueue_standby_previews(st, false);
                        }
                        drop(guard);
                        sync_wall_safe(app, Some(""), true, true);
                    }
                }
            }
        }
        "saveProfile" => {
            if let Some(prof_val) = msg.get("profile") {
                if let Ok(mut prof) = serde_json::from_value::<Profile>(prof_val.clone()) {
                    let trimmed = prof.name.trim().to_string();
                    prof.name = if trimmed.is_empty() {
                        "Operations wall".to_string()
                    } else {
                        trimmed
                    };
                    st.active = prof;
                } else if let Some(obj) = prof_val.as_object() {
                    if let Some(name) = obj.get("name").and_then(|v| v.as_str()) {
                        let trimmed = name.trim();
                        if !trimmed.is_empty() {
                            st.active.name = trimmed.to_string();
                        }
                    }
                    if let Some(target) = obj.get("target") {
                        st.active.target = target.as_str().map(String::from);
                    }
                }
            }
            match st.store.save(&st.active) {
                Ok(_) => {
                    st.profiles = load_all_profiles(&st.store);
                    push_state(st, Some("Layout saved."), false, true);
                }
                Err(e) => push_state(st, Some(&format!("Save failed: {e}")), false, false),
            }
        }
        "saveProfileCopy" => {
            let mut copy = st.active.clone();
            copy.id = Uuid::new_v4();
            let requested = msg
                .get("name")
                .and_then(|v| v.as_str())
                .unwrap_or("")
                .trim();
            copy.name = if requested.is_empty() {
                format!("{} copy", st.active.name)
            } else {
                requested.to_string()
            };
            for p in &mut copy.panels {
                p.id = Uuid::new_v4();
            }
            match st.store.save(&copy) {
                Ok(_) => {
                    st.active = copy;
                    st.profiles = load_all_profiles(&st.store);
                    push_state(st, Some("Saved layout copy."), false, true);
                }
                Err(e) => push_state(st, Some(&format!("Save copy failed: {e}")), false, false),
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
                        st.preview_queue.clear();
                        if st.wall.is_none() {
                            enqueue_standby_previews(st, false);
                        }
                    }
                    drop(guard);
                    sync_wall_safe(app, Some("Layout deleted."), true, true);
                }
            }
        }
        "resizeGrid" => {
            let cols = msg.get("columns").and_then(|v| v.as_i64()).unwrap_or(2) as i32;
            let rows = msg.get("rows").and_then(|v| v.as_i64()).unwrap_or(2) as i32;
            if st.active.resize(GridSize::new(cols, rows)).is_ok() {
                drop(guard);
                sync_wall_safe(app, Some(""), false, false);
            }
        }
        "suggestGrid" => {
            st.displays = read_displays();
            if let Some(inches) = msg.get("inches").and_then(|v| v.as_f64()) {
                if inches.is_finite() && inches > 0.0 && inches <= 1000.0 {
                    st.active.inches = Some(inches);
                }
            }
            let display_id = msg.get("displayId").and_then(|v| v.as_str()).unwrap_or("");
            let disp = st
                .displays
                .iter()
                .find(|d| d.id == display_id)
                .or_else(|| st.displays.iter().find(|d| !d.primary))
                .or_else(|| st.displays.first())
                .cloned();
            if let Some(d) = disp {
                let suggested = GridSize::suggest(d.area, st.active.inches.or(d.inches));
                if st.active.resize(suggested).is_ok() {
                    drop(guard);
                    sync_wall_safe(
                        app,
                        Some(&format!("Suggested grid applied: {suggested}")),
                        false,
                        false,
                    );
                }
            } else {
                push_state(st, Some("No display detected to suggest grid."), false, false);
            }
        }
        "applyPanel" => {
            let slot = msg.get("slot").and_then(|v| v.as_i64()).unwrap_or(0) as i32;
            if slot < 0 || slot >= st.active.layout.count() {
                return;
            }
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
            let vp_mode = match msg.get("viewportMode").and_then(|v| v.as_i64()).unwrap_or(0) {
                1 => ViewportMode::Native,
                _ => ViewportMode::VirtualDesktop,
            };
            let vp_width = msg
                .get("viewportWidth")
                .and_then(|v| v.as_i64())
                .unwrap_or(1920)
                .clamp(320, 8192) as i32;
            let vp_height = msg
                .get("viewportHeight")
                .and_then(|v| v.as_i64())
                .unwrap_or(1080)
                .clamp(200, 8192) as i32;
            let vp_fit = match msg.get("viewportFit").and_then(|v| v.as_i64()).unwrap_or(0) {
                1 => ViewportFit::ShrinkOnly,
                _ => ViewportFit::Contain,
            };
            let probe_url = msg
                .get("healthProbeUrl")
                .and_then(|v| v.as_str())
                .unwrap_or("")
                .trim()
                .to_string();
            let probe_interval = msg
                .get("healthProbeIntervalSeconds")
                .and_then(|v| v.as_i64())
                .unwrap_or(30)
                .clamp(15, 3600) as i32;
            let refresh_seconds = msg
                .get("refreshSeconds")
                .and_then(|v| v.as_i64())
                .unwrap_or(0) as i32;

            if !Urls::startup(&url) {
                push_state(
                    st,
                    Some("Invalid URL (use clean http:// or https:// without tokens)."),
                    false,
                    false,
                );
                return;
            }
            if !probe_url.is_empty() && !Urls::startup(&probe_url) {
                push_state(
                    st,
                    Some("Invalid health probe URL (use clean http:// or https://)."),
                    false,
                    false,
                );
                return;
            }
            if refresh_seconds < 0 || (refresh_seconds > 0 && refresh_seconds < 60) {
                push_state(
                    st,
                    Some("Auto-reload must be 0 (off) or at least 60 seconds."),
                    false,
                    false,
                );
                return;
            }

            let viewport = DesktopViewport {
                mode: vp_mode,
                width: vp_width,
                height: vp_height,
                fit: vp_fit,
            };

            let mut changed_preview_target = false;
            if let Some(existing) = st.active.panels.iter_mut().find(|p| p.slot == Some(slot)) {
                if existing.startup_url != url || (existing.zoom - zoom).abs() > 0.001 {
                    changed_preview_target = true;
                }
                existing.name = if name.is_empty() {
                    format!("Panel {}", slot + 1)
                } else {
                    name
                };
                existing.startup_url = url.clone();
                existing.zoom = zoom;
                existing.viewport = viewport;
                existing.health_probe_url = probe_url;
                existing.health_probe_interval_seconds = probe_interval;
                existing.refresh_seconds = refresh_seconds;
            } else {
                changed_preview_target = true;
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
                    viewport,
                    health_probe_url: probe_url,
                    health_probe_interval_seconds: probe_interval,
                    refresh_seconds,
                    ..Default::default()
                });
            }

            if changed_preview_target {
                st.thumbs.remove(&url);
                if st.wall.is_none() && st.previews_enabled {
                    st.preview_cancel.store(false, Ordering::Relaxed);
                    st.preview_queue.push_back((url, zoom));
                    arm_preview_timer(st.hwnd);
                }
            }
            drop(guard);
            sync_wall_safe(
                app,
                Some("Panel applied. Save layout to keep changes."),
                false,
                true,
            );
        }
        "duplicatePanel" => {
            let slot = msg.get("slot").and_then(|v| v.as_i64()).unwrap_or(0) as i32;
            let count = st.active.layout.count();
            let src = st
                .active
                .panels
                .iter()
                .find(|p| p.slot == Some(slot))
                .cloned();
            let empty = (0..count).find(|s| !st.active.panels.iter().any(|p| p.slot == Some(*s)));
            match (src, empty) {
                (Some(src), Some(dst)) => {
                    let mut copy = src;
                    copy.id = Uuid::new_v4();
                    copy.home = dst;
                    copy.slot = Some(dst);
                    st.active.panels.push(copy);
                    drop(guard);
                    sync_wall_safe(
                        app,
                        Some("Panel duplicated (shares browser session)."),
                        false,
                        false,
                    );
                }
                (Some(_), None) => {
                    push_state(
                        st,
                        Some("No empty panel slot available in current grid."),
                        false,
                        false,
                    );
                }
                _ => {}
            }
        }
        "clearPanel" => {
            let slot = msg.get("slot").and_then(|v| v.as_i64()).unwrap_or(0) as i32;
            st.active.panels.retain(|p| p.slot != Some(slot));
            drop(guard);
            sync_wall_safe(app, Some("Panel cleared."), false, true);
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
            if let Some(inches_val) = msg.get("inches") {
                if inches_val.is_null() {
                    st.active.inches = None;
                } else if let Some(v) = inches_val.as_f64() {
                    if v.is_finite() && v > 0.0 && v <= 1000.0 {
                        st.active.inches = Some(v);
                    }
                }
            }
            if let Some(ref mut wall) = st.wall {
                let _ = wall.arrange(&st.active);
            }
            push_state(st, Some("Settings updated."), false, false);
        }
        "goLive" => {
            if st.wall_busy {
                return;
            }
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
                push_state(st, Some("Select a valid display first."), false, false);
                return;
            };
            st.active.target = Some(target.id.clone());
            st.auto_resume_target = None;
            st.preview_cancel.store(true, Ordering::Relaxed);
            st.preview_queue.clear();
            stop_preview_timer(st.hwnd);
            let label = target.label();
            let panel_count = st.active.panels.iter().filter(|p| p.slot.is_some()).count();
            log_event(
                st,
                "wall",
                &format!("Starting wall on {label} with {panel_count} panel(s)"),
            );
            st.last_tile_states.clear();
            st.wall_busy = true;
            let old_wall = st.wall.take();
            let env = st.env.clone();
            let active = st.active.clone();
            push_state(st, Some("Starting wall..."), false, false);
            drop(guard);

            if let Some(old) = old_wall {
                old.close();
            }
            let started = match NativeWall::present(target, env) {
                Ok(mut wall) => match wall.sync(&active) {
                    Ok(()) => Ok(wall),
                    Err(e) => {
                        wall.close();
                        Err(format!("Failed to initialize panels: {e}"))
                    }
                },
                Err(e) => Err(format!("Failed to start wall: {e}")),
            };

            if let Ok(mut g2) = app.try_borrow_mut() {
                let st2 = &mut *g2;
                st2.wall_busy = false;
                match started {
                    Ok(mut wall) => {
                        let certs = wall.drain_pending_certs();
                        st2.wall = Some(wall);
                        for cert in certs {
                            let _ = st2.controller.post_web_message_json(
                                &json!({ "type": "certPrompt", "cert": cert }).to_string(),
                            );
                        }
                        log_event(st2, "wall", "Wall is live.");
                        push_state(st2, Some("Wall is live."), false, false);
                    }
                    Err(msg) => {
                        log_event(st2, "error", &msg);
                        push_state(st2, Some(&msg), false, false);
                    }
                }
            } else if let Ok(wall) = started {
                wall.close();
            }
        }
        "stopWall" => {
            st.auto_resume_target = None;
            st.preview_cancel.store(false, Ordering::Relaxed);
            let old = st.wall.take();
            st.last_tile_states.clear();
            log_event(st, "wall", "Wall stopped by user.");
            push_state(st, Some("Wall stopped."), false, false);
            drop(guard);
            if let Some(wall) = old {
                wall.close();
            }
        }
        "focusPanel" => {
            let slot = msg.get("slot").and_then(|v| v.as_i64()).map(|s| s as i32);
            let active = st.active.clone();
            if let Some(ref mut wall) = st.wall {
                let _ = wall.focus_panel(slot, &active);
            }
            push_state(st, None, false, false);
        }
        "liveGo" => {
            let slot = msg.get("slot").and_then(|v| v.as_i64()).unwrap_or(0) as i32;
            let url = msg
                .get("url")
                .and_then(|v| v.as_str())
                .unwrap_or("")
                .trim();
            if let Some(ref mut wall) = st.wall {
                if wall.go_url(slot, url) {
                    push_state(st, Some("Navigating panel..."), false, false);
                } else {
                    push_state(
                        st,
                        Some("Enter a valid http:// or https:// URL."),
                        false,
                        false,
                    );
                }
            }
        }
        "liveBack" => {
            let slot = msg.get("slot").and_then(|v| v.as_i64()).unwrap_or(0) as i32;
            if let Some(ref wall) = st.wall {
                wall.go_back(slot);
                push_state(st, None, false, false);
            }
        }
        "liveForward" => {
            let slot = msg.get("slot").and_then(|v| v.as_i64()).unwrap_or(0) as i32;
            if let Some(ref wall) = st.wall {
                wall.go_forward(slot);
                push_state(st, None, false, false);
            }
        }
        "liveStop" => {
            let slot = msg.get("slot").and_then(|v| v.as_i64()).unwrap_or(0) as i32;
            if let Some(ref wall) = st.wall {
                wall.stop_loading(slot);
                push_state(st, Some("Stopped panel loading."), false, false);
            }
        }
        "reloadPanel" => {
            let slot = msg.get("slot").and_then(|v| v.as_i64()).unwrap_or(0) as i32;
            if let Some(ref mut wall) = st.wall {
                wall.reload_slot(slot);
                push_state(st, Some("Reloading panel..."), false, false);
            }
        }
        "toggleAuth" => {
            let slot = msg.get("slot").and_then(|v| v.as_i64()).unwrap_or(0) as i32;
            if let Some(ref wall) = st.wall {
                let auth = wall.toggle_auth(slot);
                let note = if auth {
                    "Marked auth required (auto-retry paused until cleared)."
                } else {
                    "Authentication flag cleared."
                };
                push_state(st, Some(note), false, false);
            }
        }
        "syncSession" => {
            let slot = msg.get("slot").and_then(|v| v.as_i64()).unwrap_or(0) as i32;
            if let Some(ref mut wall) = st.wall {
                let count = wall.reload_others_to_startup(slot);
                push_state(
                    st,
                    Some(&format!("Synced shared session to {count} other panel(s).")),
                    false,
                    false,
                );
            }
        }
        "toggleClean" => {
            let slot = msg.get("slot").and_then(|v| v.as_i64()).unwrap_or(0) as i32;
            let mut next_clean = true;
            if let Some(panel) = st.active.panels.iter_mut().find(|p| p.slot == Some(slot)) {
                panel.clean = !panel.clean;
                next_clean = panel.clean;
            }
            if let Some(ref mut wall) = st.wall {
                let _ = wall.toggle_clean(slot);
            }
            let note = if next_clean {
                "Segment fullscreen enabled."
            } else {
                "Windowed panel mode enabled."
            };
            push_state(st, Some(note), false, false);
        }
        "exitWebsiteFullscreen" => {
            if let Some(ref wall) = st.wall {
                wall.exit_all_website_fullscreen();
                push_state(st, Some("Exited website fullscreen."), false, false);
            }
        }
        "resolveCert" => {
            let id = msg.get("id").and_then(|v| v.as_str()).unwrap_or("");
            let approve = msg.get("approve").and_then(|v| v.as_bool()).unwrap_or(false);
            if let Some(ref mut wall) = st.wall {
                if wall.resolve_cert(id, approve) {
                    let note = if approve {
                        "TLS certificate trusted for this session."
                    } else {
                        "TLS certificate rejected."
                    };
                    log_event(st, "tls", note);
                    push_state(st, Some(note), false, false);
                }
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
            let tile_states = st.wall.as_ref().map(|w| w.tile_snapshots());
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
                "tileStates": tile_states,
                "telemetry": tel,
            });
            match fs::write(
                &dst,
                serde_json::to_string_pretty(&bundle).unwrap_or_default(),
            ) {
                Ok(_) => push_state(
                    st,
                    Some(&format!("Diagnostics exported to {}", dst.display())),
                    false,
                    false,
                ),
                Err(e) => push_state(st, Some(&format!("Export failed: {e}")), false, false),
            }
        }
        "clearBrowserData" => {
            st.auto_resume_target = None;
            st.preview_queue.clear();
            stop_preview_timer(st.hwnd);
            if let Some(wall) = st.wall.take() {
                wall.close();
            }
            st.thumbs.clear();
            let _ = fs::remove_dir_all(st.root.join("previews"));
            st.controller.clear_certificate_approvals();
            log_event(st, "wall", "Cleared shared browser data and TLS approvals.");
            let _ = st.controller.call_cdp_fire_and_forget(
                "Storage.clearDataForOrigin",
                r#"{"origin":"*","storageTypes":"all"}"#,
            );
            push_state(
                st,
                Some("Cleared cached previews, browser sessions, and TLS approvals."),
                true,
                false,
            );
        }
        "openLogsFolder" => {
            let dir = st.root.join("logs");
            let _ = fs::create_dir_all(&dir);
            let _ = std::process::Command::new("explorer").arg(&dir).spawn();
        }
        "clearDebugLog" => {
            st.debug_log.clear();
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

fn handle_telemetry_tick(app: &Rc<RefCell<AppState>>) {
    let checkout = {
        let Ok(mut guard) = app.try_borrow_mut() else {
            return;
        };
        let st = &mut *guard;
        let tel = st.sampler.sample();
        let _ = st
            .controller
            .post_web_message_json(&json!({ "type": "telemetry", "telemetry": tel }).to_string());

        if st.wall_busy {
            return;
        }
        if let Some(wall) = st.wall.take() {
            st.wall_busy = true;
            let active = st.active.clone();
            let capture_target = if st.previews_enabled && !active.panels.is_empty() {
                let configured: Vec<(i32, String, f64)> = active
                    .panels
                    .iter()
                    .filter_map(|p| p.slot.map(|s| (s, p.startup_url.clone(), p.zoom)))
                    .collect();
                if !configured.is_empty() {
                    let idx = st.live_preview_cursor % configured.len();
                    st.live_preview_cursor = st.live_preview_cursor.wrapping_add(1);
                    Some(configured[idx].clone())
                } else {
                    None
                }
            } else {
                None
            };
            Some((wall, active, capture_target, st.root.clone()))
        } else {
            if let Some(target_id) = st.auto_resume_target.clone() {
                st.displays = read_displays();
                if let Some(d) = st
                    .displays
                    .iter()
                    .find(|d| d.id == target_id && !d.primary && d.unique)
                    .cloned()
                {
                    st.wall_busy = true;
                    let env = st.env.clone();
                    let active = st.active.clone();
                    drop(guard);
                    let resumed = match NativeWall::present(d, env) {
                        Ok(mut wall) => match wall.sync(&active) {
                            Ok(()) => Some(wall),
                            Err(_) => {
                                wall.close();
                                None
                            }
                        },
                        Err(_) => None,
                    };
                    if let Ok(mut g2) = app.try_borrow_mut() {
                        let st2 = &mut *g2;
                        st2.wall_busy = false;
                        if let Some(wall) = resumed {
                            st2.wall = Some(wall);
                            st2.auto_resume_target = None;
                            push_state(st2, Some("Display reconnected — wall resumed."), false, false);
                        }
                    } else if let Some(wall) = resumed {
                        wall.close();
                    }
                }
            }
            return;
        }
    };

    // IMPORTANT: `guard` is dropped BEFORE `tick_health` or `capture_jpeg_base64` pumps messages!
    let Some((mut wall, active, capture_target, root)) = checkout else {
        return;
    };
    let certs = wall.drain_pending_certs();
    let tick = wall.tick_health(&active);

    if tick == WallTickResult::UnsafeDisplay {
        let target_id = wall.target().id.clone();
        wall.close();
        if let Ok(mut g2) = app.try_borrow_mut() {
            let st2 = &mut *g2;
            st2.wall_busy = false;
            st2.last_tile_states.clear();
            st2.displays = read_displays();
            let note = if st2.active.auto_resume {
                st2.auto_resume_target = Some(target_id);
                "Display disconnected — wall stopped (auto-resume armed)."
            } else {
                "Display changed — wall stopped safely."
            };
            log_event(st2, "display", note);
            push_state(st2, Some(note), false, false);
        }
        return;
    }

    let mut fresh_thumb: Option<(String, String)> = None;
    if tick == WallTickResult::Healthy {
        if let Some((slot, url, zoom)) = capture_target {
            if let Some(tile) = wall.tile_at(slot) {
                if tile.is_loaded() {
                    if let Ok(b64) = tile.capture_jpeg_base64() {
                        if let Ok(bytes) = base64::engine::general_purpose::STANDARD.decode(b64.as_bytes()) {
                            save_preview_disk(&root, &url, zoom, &bytes);
                        }
                        fresh_thumb = Some((url, format!("data:image/jpeg;base64,{b64}")));
                    }
                }
            }
        }
    }

    if let Ok(mut g2) = app.try_borrow_mut() {
        let st2 = &mut *g2;
        st2.wall_busy = false;
        st2.wall = Some(wall);
        for cert in certs {
            log_event(
                st2,
                "tls",
                &format!("Certificate prompt: {} ({})", cert.authority, cert.error_name),
            );
            let _ = st2
                .controller
                .post_web_message_json(&json!({ "type": "certPrompt", "cert": cert }).to_string());
        }
        if let Some((url, data_url)) = fresh_thumb {
            st2.thumbs.insert(url, data_url);
        }

        // Detect per-panel state transitions and surface errors (DNS / TLS / HTTP / crash) to the UI
        let snaps = st2
            .wall
            .as_ref()
            .map(|w| w.tile_snapshots())
            .unwrap_or_default();
        let mut slots: Vec<i32> = snaps.keys().copied().collect();
        slots.sort_unstable();
        let mut events: Vec<(&'static str, String)> = Vec::new();
        let mut first_err: Option<String> = None;
        for slot in slots {
            let snap = &snaps[&slot];
            let key = format!("{}|{}", snap.state, snap.error_text);
            if st2.last_tile_states.get(&slot) == Some(&key) {
                continue;
            }
            st2.last_tile_states.insert(slot, key);
            let name = st2
                .active
                .panels
                .iter()
                .find(|p| p.slot == Some(slot))
                .map(|p| p.name.clone())
                .unwrap_or_default();
            let label = format!("Panel {} ({name})", slot + 1);
            match snap.state.as_str() {
                "Offline" | "Crashed" | "Auth required" => {
                    let reason = if snap.error_text.is_empty() {
                        "no detail".to_string()
                    } else {
                        snap.error_text.clone()
                    };
                    if first_err.is_none() {
                        first_err = Some(format!("{label} {}: {reason}", snap.state));
                    }
                    events.push((
                        "panel-error",
                        format!("{label} {}: {reason} · {}", snap.state, snap.current_url),
                    ));
                }
                "Loaded" => {
                    let http = snap
                        .http_status
                        .map(|c| format!(" (HTTP {c})"))
                        .unwrap_or_default();
                    events.push(("panel", format!("{label} loaded{http} · {}", snap.current_url)));
                }
                _ => {}
            }
        }
        for (kind, detail) in events {
            log_event(st2, kind, &detail);
        }

        match tick {
            WallTickResult::Recovered(n) => {
                let note = format!("Auto-recovered {n} crashed panel(s).");
                log_event(st2, "panel", &note);
                push_state(st2, Some(&note), false, false);
            }
            WallTickResult::Recycled(_) => {
                log_event(st2, "panel", "Recycled panel cleanly.");
                push_state(st2, Some("Recycled panel cleanly."), false, false);
            }
            WallTickResult::Retried(n) => {
                let note = format!("Retrying {n} offline panel(s)...");
                log_event(st2, "panel", &note);
                push_state(st2, Some(&note), false, false);
            }
            WallTickResult::Healthy | WallTickResult::UnsafeDisplay => {
                push_state(st2, first_err.as_deref(), false, false);
            }
        }
    } else {
        wall.close();
    }
}

fn handle_preview_tick(app: &Rc<RefCell<AppState>>) {
    let next_job = {
        let Ok(mut guard) = app.try_borrow_mut() else {
            return;
        };
        let st = &mut *guard;
        if !st.previews_enabled || st.wall.is_some() || st.wall_busy || st.preview_busy {
            return;
        }
        let Some((url, zoom)) = st.preview_queue.pop_front() else {
            stop_preview_timer(st.hwnd);
            return;
        };
        st.preview_cancel.store(false, Ordering::Relaxed);
        st.preview_busy = true;
        (url, zoom, st.env.clone(), st.root.clone(), st.preview_cancel.clone())
    };

    // IMPORTANT: `guard` is dropped BEFORE `capture_standby_jpeg` pumps Win32 messages!
    let (url, zoom, env, root, cancel) = next_job;
    let captured = env.capture_standby_jpeg(&url, zoom, Some(&cancel));

    if let Ok(mut guard) = app.try_borrow_mut() {
        let st = &mut *guard;
        st.preview_busy = false;
        match captured {
            Ok(bytes) => {
                save_preview_disk(&root, &url, zoom, &bytes);
                let b64 = base64::engine::general_purpose::STANDARD.encode(&bytes);
                st.thumbs
                    .insert(url, format!("data:image/jpeg;base64,{b64}"));
            }
            Err(e) => {
                if !cancel.load(Ordering::Relaxed) {
                    log_event(st, "preview-error", &format!("Preview failed for {url}: {e}"));
                }
            }
        }
        if st.preview_queue.is_empty() {
            stop_preview_timer(st.hwnd);
            let done_note = if st.preview_notify_done {
                st.preview_notify_done = false;
                Some("Previews updated.")
            } else {
                None
            };
            push_state(st, done_note, false, false);
        } else {
            push_state(st, None, false, false);
        }
    }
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
        WM_APP_CMD => {
            let app_opt = APP.with(|cell| cell.borrow().clone());
            if let Some(app) = app_opt {
                drain_pending_commands(&app);
            }
            LRESULT(0)
        }
        WM_TIMER => {
            let app_opt = APP.with(|cell| cell.borrow().clone());
            if let Some(app) = app_opt {
                if wparam.0 == TELEMETRY_TIMER_ID {
                    handle_telemetry_tick(&app);
                } else if wparam.0 == PREVIEW_TIMER_ID {
                    handle_preview_tick(&app);
                } else if wparam.0 == CMD_RETRY_TIMER_ID {
                    let _ = KillTimer(Some(hwnd), CMD_RETRY_TIMER_ID);
                    drain_pending_commands(&app);
                }
            }
            LRESULT(0)
        }
        WM_DESTROY => {
            let was_main = APP.with(|cell| {
                if let Some(app) = cell.borrow_mut().take() {
                    if let Ok(mut st) = app.try_borrow_mut() {
                        stop_preview_timer(st.hwnd);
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
/// 2. ProfileStore save/load/backup/copy roundtrip + advanced panel IPC
/// 3. Studio Controller maximize + restore bounds sync (`winMax` regression test)
/// 4. NativeWall placement, 2x2 WebView2 tile load, virtual desktop viewport math, live snapshots
/// 5. Focus Mode suspension + grid restore + live controls (`toggle_auth`, `reload_others`)
/// 6. Live CDP JPEG thumbnail capture + Standby offscreen preview snapshotter
/// 7. Native telemetry host memory check (< 65 MB)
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

    let temp_root =
        std::env::temp_dir().join(format!("ddc-rust-smoke-{}", Uuid::new_v4().simple()));
    let store = ProfileStore::new(temp_root.join("profiles"));

    // Start local loopback test page
    let listener = TcpListener::bind("127.0.0.1:0").map_err(|e| e.to_string())?;
    let port = listener.local_addr().unwrap().port();
    listener.set_nonblocking(true).ok();
    let stop = Arc::new(AtomicBool::new(false));
    let stop_c = stop.clone();
    std::thread::spawn(move || {
        let html = "<!doctype html><html><body style='background:#0b0e14;color:#fff;font-family:sans-serif;padding:24px'><h1>DDC Rust v2.1 Smoke</h1></body></html>";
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
        .capture_standby_jpeg(&profile.panels[0].startup_url, 1.0, None)
        .map_err(|e| format!("standby capture failed: {e}"))?;
    if standby_jpg.len() < 1000 {
        return Err(format!("standby JPEG too small: {} bytes", standby_jpg.len()));
    }

    // Verify Studio Controller maximize + restore bounds sync + IPC parity commands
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
        wall_busy: false,
        sampler: TelemetrySampler::new_for_current(),
        thumbs: HashMap::new(),
        previews_enabled: false,
        preview_queue: VecDeque::new(),
        preview_busy: false,
        preview_notify_done: false,
        preview_cancel: Arc::new(AtomicBool::new(false)),
        live_preview_cursor: 0,
        auto_resume_target: None,
        debug_log: VecDeque::new(),
        last_tile_states: HashMap::new(),
    }));
    APP.with(|cell| *cell.borrow_mut() = Some(studio_app.clone()));

    // Test advanced applyPanel + saveProfileCopy IPC roundtrip
    let apply_cmd = json!({
        "cmd": "applyPanel",
        "slot": 0,
        "name": "Adv Tile 1",
        "url": format!("http://127.0.0.1:{port}/?tile=1"),
        "zoom": 0.9,
        "viewportMode": 0,
        "viewportWidth": 2560,
        "viewportHeight": 1440,
        "viewportFit": 1,
        "healthProbeUrl": format!("http://127.0.0.1:{port}/health"),
        "healthProbeIntervalSeconds": 20,
        "refreshSeconds": 120,
    });
    handle_command(&studio_app, &apply_cmd.to_string());
    {
        let st = studio_app.borrow();
        let p0 = st
            .active
            .panels
            .iter()
            .find(|p| p.slot == Some(0))
            .ok_or("applyPanel lost slot 0")?;
        if p0.viewport.width != 2560
            || p0.viewport.fit != ViewportFit::ShrinkOnly
            || p0.refresh_seconds != 120
            || p0.health_probe_interval_seconds != 20
        {
            return Err("applyPanel advanced settings did not persist".into());
        }
    }
    handle_command(
        &studio_app,
        r#"{"cmd":"saveProfileCopy","name":"Smoke Wall Copy"}"#,
    );
    if studio_app.borrow().profiles.len() < 2 {
        return Err("saveProfileCopy did not create second saved profile".into());
    }

    // Regression test: real JS `postMessage({ cmd: "goLive" })` via WebMessageReceived -> PostMessageW(WM_APP_CMD)
    // must create all 4 wall WebView2 controllers cleanly without COM STA IPC deadlock!
    {
        studio_app
            .borrow()
            .controller
            .on_web_message(move |msg| enqueue_web_command(studio_hwnd, msg))
            .map_err(|e| e.to_string())?;
        studio_app
            .borrow()
            .controller
            .navigate_html("<!doctype html><html><body>ok</body></html>")
            .map_err(|e| e.to_string())?;
    }
    pump_for(Duration::from_millis(300));
    let go_js = format!(
        "window.chrome.webview.postMessage({})",
        json!({ "cmd": "goLive", "displayId": target.id, "allowPrimary": true })
    );
    studio_app
        .borrow()
        .controller
        .eval_js(&go_js, Duration::from_secs(3))
        .map_err(|e| e.to_string())?;
    let wall_started = pump_until(Duration::from_secs(12), || {
        studio_app.try_borrow().is_ok_and(|s| s.wall.is_some())
    });
    if !wall_started {
        APP.with(|cell| {
            let _ = cell.borrow_mut().take();
        });
        unsafe {
            let _ = DestroyWindow(studio_hwnd);
        }
        return Err("WebMessageReceived -> goLive failed to start wall (IPC deadlock regression)".into());
    }
    handle_command(&studio_app, r#"{"cmd":"stopWall"}"#);
    pump_for(Duration::from_millis(200));

    // Test maximize + restore WebView2 bounds sync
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
    let rest_expected = Bounds::new(
        0,
        0,
        rest_rc.right - rest_rc.left,
        rest_rc.bottom - rest_rc.top,
    );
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

    // Verify tile status snapshots & live auth toggle
    let snaps = wall.tile_snapshots();
    if snaps.len() != 4 || snaps.get(&0).is_none_or(|s| s.state != "Loaded") {
        wall.close();
        return Err(format!("Unexpected tile snapshots: {snaps:?}"));
    }
    if !wall.toggle_auth(0) || wall.toggle_auth(0) {
        wall.close();
        return Err("toggle_auth did not flip state cleanly".into());
    }

    // Verify virtual viewport dimensions via JS
    let dims = wall
        .tile_at(0)
        .unwrap()
        .eval_js(
            "JSON.stringify([window.innerWidth, window.innerHeight])",
            Duration::from_secs(3),
        )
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

/// Non-intrusive visual UI audit (`ddc-rust.exe --ui-audit <out_dir>`):
/// Renders real `STUDIO_HTML` inside real Win32 + WebView2 behind active windows (`HWND_BOTTOM`,
/// `WS_EX_NOACTIVATE`) and captures crisp PNGs of every UI view via CDP `Page.captureScreenshot`.
fn run_ui_audit(out_dir: &Path) -> Result<(), String> {
    fs::create_dir_all(out_dir).map_err(|e| e.to_string())?;
    let temp_root =
        std::env::temp_dir().join(format!("ddc-rust-audit-{}", Uuid::new_v4().simple()));
    let env = WebViewEnv::create(&temp_root.join("wv2"), None).map_err(|e| e.to_string())?;

    let hinst = unsafe { GetModuleHandleW(None).map_err(|e| e.to_string())? };
    let cls = w!("DdcRustUiAuditClass");
    let bg_brush = unsafe { CreateSolidBrush(COLORREF(0x0014_1111)) };
    let wc = WNDCLASSEXW {
        cbSize: std::mem::size_of::<WNDCLASSEXW>() as u32,
        style: CS_HREDRAW | CS_VREDRAW,
        lpfnWndProc: Some(main_wnd_proc),
        hInstance: hinst.into(),
        hbrBackground: bg_brush,
        lpszClassName: cls,
        ..Default::default()
    };
    unsafe {
        RegisterClassExW(&wc);
    }
    let hwnd = unsafe {
        CreateWindowExW(
            WS_EX_NOACTIVATE,
            cls,
            w!("Dynamic Split Screen UI Audit"),
            WS_POPUP | WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX | WS_SYSMENU | WS_CLIPCHILDREN,
            40,
            30,
            1320,
            800,
            None,
            None,
            Some(hinst.into()),
            None,
        )
        .map_err(|e| e.to_string())?
    };
    unsafe {
        let _ = SetWindowPos(
            hwnd,
            Some(HWND_BOTTOM),
            40,
            30,
            1320,
            800,
            SWP_NOACTIVATE | SWP_SHOWWINDOW,
        );
    }

    let ctrl = env.create_tile(hwnd, true).map_err(|e| e.to_string())?;
    ctrl.set_visible(true);
    ctrl.set_bounds(Bounds::new(0, 0, 1320, 800));

    let displays = read_displays();
    let profile = Profile {
        name: "NOC Operations".into(),
        layout: GridSize::new(2, 2),
        performance_mode: true,
        render_scale_percent: 75,
        recycle_hours: 6,
        inches: Some(55.0),
        panels: vec![
            Panel {
                home: 0,
                slot: Some(0),
                name: "Dynatrace Services".into(),
                startup_url: "https://dayno.antam.com:19443/ui/services".into(),
                zoom: 0.9,
                health_probe_url: "https://dayno.antam.com:19443/health".into(),
                refresh_seconds: 300,
                ..Default::default()
            },
            Panel {
                home: 1,
                slot: Some(1),
                name: "Kubernetes Cluster".into(),
                startup_url: "https://dayno.antam.com:19443/ui/k8s".into(),
                zoom: 0.9,
                ..Default::default()
            },
            Panel {
                home: 2,
                slot: Some(2),
                name: "API Latency & SLO".into(),
                startup_url: "https://dayno.antam.com:19443/ui/slo".into(),
                zoom: 1.0,
                ..Default::default()
            },
        ],
        ..Default::default()
    };
    let second = Profile {
        name: "TV Wall 3×3".into(),
        layout: GridSize::new(3, 3),
        ..Default::default()
    };

    let app = Rc::new(RefCell::new(AppState {
        hwnd,
        root: temp_root.clone(),
        store: ProfileStore::new(temp_root.join("profiles")),
        env: env.clone(),
        controller: ctrl,
        displays: displays.clone(),
        profiles: vec![profile.clone(), second],
        active: profile.clone(),
        wall: None,
        wall_busy: false,
        sampler: TelemetrySampler::new_for_current(),
        thumbs: HashMap::new(),
        previews_enabled: true,
        preview_queue: VecDeque::new(),
        preview_busy: false,
        preview_notify_done: false,
        preview_cancel: Arc::new(AtomicBool::new(false)),
        live_preview_cursor: 0,
        auto_resume_target: None,
        debug_log: VecDeque::new(),
        last_tile_states: HashMap::new(),
    }));

    {
        app.borrow()
            .controller
            .on_web_message(move |msg| enqueue_web_command(hwnd, msg))
            .map_err(|e| e.to_string())?;
        app.borrow()
            .controller
            .navigate_html(STUDIO_HTML)
            .map_err(|e| e.to_string())?;
    }
    APP.with(|cell| *cell.borrow_mut() = Some(app.clone()));
    pump_for(Duration::from_millis(900));

    let save_shot = |name: &str| -> Result<(), String> {
        pump_for(Duration::from_millis(300));
        let png = app
            .borrow()
            .controller
            .capture_png_bytes()
            .map_err(|e| e.to_string())?;
        fs::write(out_dir.join(name), png).map_err(|e| e.to_string())?;
        println!("AUDIT_SHOT: {name}");
        Ok(())
    };

    // 1. Default 1320x800 view
    save_shot("ddc-v210-1-default.png")?;

    // 2. Open custom obsidian Display dropdown menu upward
    let _ = app
        .borrow()
        .controller
        .eval_js(
            "document.querySelector('#displaySelectHost .cselect-btn').click()",
            Duration::from_secs(2),
        );
    save_shot("ddc-v210-2-dropdown.png")?;
    let _ = app
        .borrow()
        .controller
        .eval_js("closeSelectMenu()", Duration::from_secs(2));

    // 3. Resize to maximized work-area 1920x1020 (non-intrusive behind user window) + open Panel Inspector + Advanced + Live state preview
    unsafe {
        let _ = SetWindowPos(
            hwnd,
            Some(HWND_BOTTOM),
            0,
            0,
            1920,
            1020,
            SWP_NOACTIVATE | SWP_SHOWWINDOW,
        );
    }
    sync_controller_bounds(hwnd);
    pump_for(Duration::from_millis(250));
    let _ = app.borrow().controller.eval_js(
        r#"
        state.wallLive = true;
        state.tileStates = {
          "0": { state: "Loaded", currentUrl: "https://dayno.antam.com:19443/ui/services", httpStatus: 200, errorText: "", authRequired: false, canGoBack: true, canGoForward: false, websiteFullscreen: false, clean: true, retryAttempts: 0, probeHealth: "Reachable (12 ms)" },
          "1": { state: "Loaded", currentUrl: "https://dayno.antam.com:19443/ui/k8s", httpStatus: 200, errorText: "", authRequired: false, canGoBack: false, canGoForward: false, websiteFullscreen: false, clean: true, retryAttempts: 0, probeHealth: "Disabled" },
          "2": { state: "Offline", currentUrl: "https://dayno.antam.com:19443/ui/slo", httpStatus: 503, errorText: "Service Unavailable", authRequired: false, canGoBack: false, canGoForward: false, websiteFullscreen: false, clean: true, retryAttempts: 1, probeHealth: "Unreachable" }
        };
        state.selectedSlot = 0;
        state.drawerMode = 'panel';
        render(true);
        document.getElementById('advToggleBtn').click();
        "#,
        Duration::from_secs(2),
    );
    save_shot("ddc-v210-3-max-inspector.png")?;

    // 4. Settings Drawer open
    let _ = app
        .borrow()
        .controller
        .eval_js("state.drawerMode = 'settings'; render(true);", Duration::from_secs(2));
    save_shot("ddc-v210-4-settings.png")?;

    // 5. Connection Diagnostics Obsidian Modal open
    let _ = app
        .borrow()
        .controller
        .eval_js("document.getElementById('connDiagBtn').click();", Duration::from_secs(2));
    save_shot("ddc-v210-5-diag-modal.png")?;
    let _ = app
        .borrow()
        .controller
        .eval_js("document.getElementById('closeDiagBtn').click();", Duration::from_secs(2));

    // 5b. Debug log modal with real-world error events
    let _ = app.borrow().controller.eval_js(
        r#"
        const now = Date.now();
        state.debugLog = [
          { utc: new Date(now - 9000).toISOString(), kind: 'startup', detail: 'v2.1.1 (Rust) · profile \'NOC Operations\'' },
          { utc: new Date(now - 8800).toISOString(), kind: 'displays', detail: '\\\\.\\DISPLAY1 · 1920×1080 · 125% · primary | SAMSUNG · 3840×2160 · 300%' },
          { utc: new Date(now - 6000).toISOString(), kind: 'wall', detail: 'Starting wall on SAMSUNG · 3840×2160 · 300% with 3 panel(s)' },
          { utc: new Date(now - 5200).toISOString(), kind: 'wall', detail: 'Wall is live.' },
          { utc: new Date(now - 4100).toISOString(), kind: 'panel', detail: 'Panel 1 (Dynatrace Services) loaded (HTTP 200) · https://dayno.antam.com:19443/ui/services' },
          { utc: new Date(now - 3900).toISOString(), kind: 'tls', detail: 'Certificate prompt: dayno.antam.com (Untrusted certificate authority)' },
          { utc: new Date(now - 2100).toISOString(), kind: 'panel-error', detail: 'Panel 3 (API Latency & SLO) Offline: Host not resolved (check VPN or DNS) · https://pantau.antam.com:19443/' },
          { utc: new Date(now - 900).toISOString(), kind: 'panel', detail: 'Retrying 1 offline panel(s)...' }
        ];
        openDebugModal();
        "#,
        Duration::from_secs(2),
    );
    save_shot("ddc-v211-8-debug-log.png")?;
    let _ = app
        .borrow()
        .controller
        .eval_js("closeDebugModal();", Duration::from_secs(2));

    // 6. TLS Certificate Trust Obsidian Modal + 3x3 Grid behind it
    let _ = app.borrow().controller.eval_js(
        r#"
        state.drawerMode = null;
        state.active.layout = { columns: 3, rows: 3 };
        render(true);
        "#,
        Duration::from_secs(2),
    );
    save_shot("ddc-v210-6-grid3x3.png")?;

    let _ = app.borrow().controller.eval_js(
        r#"
        state.pendingCerts.push({
          id: 'demo-cert',
          authority: 'dayno.antam.com',
          uri: 'https://dayno.antam.com:19443/ui/services',
          fingerprint: '4A:9C:1F:88:E2:10:67:B3:9F:55:21:0D:7E:A4:C1:80:3B:7D:22:F6:11:9A:0E:C4:58:2F:73:D0:84:1B:6E:A9',
          errorName: 'Untrusted certificate authority'
        });
        showNextPendingCert();
        "#,
        Duration::from_secs(2),
    );
    save_shot("ddc-v210-7-tls-modal.png")?;

    APP.with(|cell| {
        let _ = cell.borrow_mut().take();
    });
    unsafe {
        let _ = DestroyWindow(hwnd);
    }
    let _ = fs::remove_dir_all(&temp_root);
    Ok(())
}

fn main() {
    enable_per_monitor_v2_dpi();
    init_com_sta();

    if let Some(audit_dir) = std::env::args()
        .collect::<Vec<_>>()
        .windows(2)
        .find(|w| w[0] == "--ui-audit")
        .map(|w| w[1].clone())
    {
        match run_ui_audit(Path::new(&audit_dir)) {
            Ok(()) => std::process::exit(0),
            Err(e) => {
                eprintln!("UI_AUDIT_FAIL: {e}");
                std::process::exit(1);
            }
        }
    }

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
        LoadIconW(
            Some(hinst.into()),
            PCWSTR::from_raw(std::ptr::without_provenance(1)),
        )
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
            WS_POPUP
                | WS_THICKFRAME
                | WS_MINIMIZEBOX
                | WS_MAXIMIZEBOX
                | WS_SYSMENU
                | WS_CLIPCHILDREN,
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
            SendMessageW(
                hwnd,
                WM_SETICON,
                Some(WPARAM(ICON_BIG as usize)),
                Some(LPARAM(app_icon.0 as isize)),
            );
            SendMessageW(
                hwnd,
                WM_SETICON,
                Some(WPARAM(ICON_SMALL as usize)),
                Some(LPARAM(app_icon.0 as isize)),
            );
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
            if let Some(d) = displays
                .iter()
                .find(|d| d.id == target_id && !d.primary && d.unique)
                .cloned()
            {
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
        wall_busy: false,
        sampler: TelemetrySampler::new_for_current(),
        thumbs,
        previews_enabled: true,
        preview_queue: VecDeque::new(),
        preview_busy: false,
        preview_notify_done: false,
        preview_cancel: Arc::new(AtomicBool::new(false)),
        live_preview_cursor: 0,
        auto_resume_target: None,
        debug_log: VecDeque::new(),
        last_tile_states: HashMap::new(),
    }));

    {
        app.borrow()
            .controller
            .on_web_message(move |msg| enqueue_web_command(hwnd, msg))
            .expect("bind web message");
        app.borrow()
            .controller
            .navigate_html(STUDIO_HTML)
            .expect("load studio UI");
    }

    {
        let mut st = app.borrow_mut();
        let displays_txt = st
            .displays
            .iter()
            .map(|d| d.label())
            .collect::<Vec<_>>()
            .join(" | ");
        let startup_msg = format!("v{} (Rust) · profile '{}'", env!("CARGO_PKG_VERSION"), st.active.name);
        log_event(&mut st, "startup", &startup_msg);
        log_event(&mut st, "displays", &displays_txt);
    }

    APP.with(|cell| *cell.borrow_mut() = Some(app));

    unsafe {
        let _ = SetTimer(Some(hwnd), TELEMETRY_TIMER_ID, 1200, None);
        let mut msg = MSG::default();
        while GetMessageW(&mut msg, None, 0, 0).as_bool() {
            let _ = TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
    }
}
