use std::cell::{Cell, RefCell};
use std::path::Path;
use std::rc::Rc;
use std::sync::mpsc;
use std::time::{Duration, Instant};

use ddc_core::{Bounds, DesktopViewport, Urls, ViewportMode};
use webview2_com::Microsoft::Web::WebView2::Win32::{
    CreateCoreWebView2EnvironmentWithOptions, ICoreWebView2, ICoreWebView2Controller,
    ICoreWebView2Controller2, ICoreWebView2Controller3, ICoreWebView2Environment,
    ICoreWebView2EnvironmentOptions, ICoreWebView2_19, ICoreWebView2_3,
    COREWEBVIEW2_BOUNDS_MODE_USE_RAW_PIXELS, COREWEBVIEW2_COLOR,
    COREWEBVIEW2_MEMORY_USAGE_TARGET_LEVEL_LOW, COREWEBVIEW2_MEMORY_USAGE_TARGET_LEVEL_NORMAL,
};
use webview2_com::{
    CallDevToolsProtocolMethodCompletedHandler, CoreWebView2EnvironmentOptions,
    CreateCoreWebView2ControllerCompletedHandler, CreateCoreWebView2EnvironmentCompletedHandler,
    ExecuteScriptCompletedHandler, NavigationCompletedEventHandler, NavigationStartingEventHandler,
    ProcessFailedEventHandler, TrySuspendCompletedHandler, WebMessageReceivedEventHandler,
};
use windows::core::{Interface, HSTRING, PCWSTR};
use windows::Win32::Foundation::{HWND, RECT};
use windows::Win32::System::Com::{CoInitializeEx, COINIT_APARTMENTTHREADED};
use windows::Win32::UI::WindowsAndMessaging::{
    DispatchMessageW, MsgWaitForMultipleObjects, PeekMessageW, TranslateMessage, MSG, PM_REMOVE,
    QS_ALLINPUT, WM_QUIT,
};

use crate::Win32Error;

pub const DEFAULT_BROWSER_ARGS: &str = "--disable-backgrounding-occluded-windows --disable-renderer-backgrounding --enable-gpu-rasterization --enable-zero-copy --disable-features=CalculateNativeWinOcclusion,IntensiveWakeUpThrottling";

pub fn init_com_sta() {
    unsafe {
        let _ = CoInitializeEx(None, COINIT_APARTMENTTHREADED);
    }
}

/// Pumps Win32 STA messages cleanly without busy-spinning until `pred()` returns true or timeout expires.
pub fn pump_until<F>(timeout: Duration, mut pred: F) -> bool
where
    F: FnMut() -> bool,
{
    let start = Instant::now();
    let mut msg = MSG::default();
    loop {
        if pred() {
            return true;
        }
        unsafe {
            while PeekMessageW(&mut msg, None, 0, 0, PM_REMOVE).as_bool() {
                if msg.message == WM_QUIT {
                    return false;
                }
                let _ = TranslateMessage(&msg);
                DispatchMessageW(&msg);
            }
        }
        if pred() {
            return true;
        }
        let elapsed = start.elapsed();
        if elapsed >= timeout {
            return false;
        }
        let remaining_ms = (timeout - elapsed).as_millis().min(15) as u32;
        unsafe {
            let _ = MsgWaitForMultipleObjects(None, false, remaining_ms, QS_ALLINPUT);
        }
    }
}

pub fn pump_for(duration: Duration) {
    let _ = pump_until(duration, || false);
}

#[derive(Clone)]
pub struct WebViewEnv {
    env: ICoreWebView2Environment,
}

impl WebViewEnv {
    pub fn create(user_data_folder: &Path, extra_args: Option<&str>) -> Result<Self, Win32Error> {
        let _ = std::fs::create_dir_all(user_data_folder);
        let opts = CoreWebView2EnvironmentOptions::default();
        unsafe {
            opts.set_additional_browser_arguments(
                extra_args.unwrap_or(DEFAULT_BROWSER_ARGS).to_string(),
            );
        }
        let opts_iface: ICoreWebView2EnvironmentOptions = opts.into();

        let udf = HSTRING::from(user_data_folder.as_os_str());
        let (tx, rx) = mpsc::channel();
        let handler = CreateCoreWebView2EnvironmentCompletedHandler::create(Box::new(
            move |hr, env| {
                let _ = tx.send(hr.and_then(|_| {
                    env.ok_or_else(|| windows::core::Error::from(windows::Win32::Foundation::E_POINTER))
                }));
                Ok(())
            },
        ));
        unsafe {
            CreateCoreWebView2EnvironmentWithOptions(
                PCWSTR::null(),
                PCWSTR(udf.as_ptr()),
                &opts_iface,
                &handler,
            )?;
        }

        let mut result: Option<windows::core::Result<ICoreWebView2Environment>> = None;
        pump_until(Duration::from_secs(20), || {
            if let Ok(r) = rx.try_recv() {
                result = Some(r);
                true
            } else {
                false
            }
        });
        let env = result
            .ok_or_else(|| Win32Error::WebView2("Timed out creating WebView2 environment".into()))??;
        Ok(Self { env })
    }

    pub fn create_tile(
        &self,
        parent: HWND,
        allow_web_message: bool,
    ) -> Result<WebViewTile, Win32Error> {
        let (tx, rx) = mpsc::channel();
        let handler = CreateCoreWebView2ControllerCompletedHandler::create(Box::new(
            move |hr, ctrl| {
                let _ = tx.send(hr.and_then(|_| {
                    ctrl.ok_or_else(|| windows::core::Error::from(windows::Win32::Foundation::E_POINTER))
                }));
                Ok(())
            },
        ));
        unsafe {
            self.env.CreateCoreWebView2Controller(parent, &handler)?;
        }

        let mut result: Option<windows::core::Result<ICoreWebView2Controller>> = None;
        pump_until(Duration::from_secs(20), || {
            if let Ok(r) = rx.try_recv() {
                result = Some(r);
                true
            } else {
                false
            }
        });
        let controller = result
            .ok_or_else(|| Win32Error::WebView2("Timed out creating WebView2 controller".into()))??;
        let webview = unsafe { controller.CoreWebView2()? };

        // Harden WebView2 surface settings
        unsafe {
            let settings = webview.Settings()?;
            let _ = settings.SetAreHostObjectsAllowed(false);
            let _ = settings.SetIsWebMessageEnabled(allow_web_message);
            let _ = settings.SetAreDevToolsEnabled(false);
            let _ = settings.SetAreDefaultContextMenusEnabled(false);
            let _ = settings.SetIsZoomControlEnabled(false);
            let _ = settings.SetIsStatusBarEnabled(false);
            let _ = settings.SetIsBuiltInErrorPageEnabled(false);
            if let Ok(ctrl2) = controller.cast::<ICoreWebView2Controller2>() {
                let bg = if allow_web_message {
                    COREWEBVIEW2_COLOR {
                        A: 255,
                        R: 17,
                        G: 17,
                        B: 20,
                    }
                } else {
                    COREWEBVIEW2_COLOR {
                        A: 255,
                        R: 0,
                        G: 0,
                        B: 0,
                    }
                };
                let _ = ctrl2.SetDefaultBackgroundColor(bg);
            }
            if let Ok(ctrl3) = controller.cast::<ICoreWebView2Controller3>() {
                let _ = ctrl3.SetBoundsMode(COREWEBVIEW2_BOUNDS_MODE_USE_RAW_PIXELS);
                let _ = ctrl3.SetShouldDetectMonitorScaleChanges(allow_web_message);
                if !allow_web_message {
                    let _ = ctrl3.SetRasterizationScale(1.0);
                }
            }
            let _ = controller.SetIsVisible(true);
            if let Ok(wv8) = webview.cast::<webview2_com::Microsoft::Web::WebView2::Win32::ICoreWebView2_8>() {
                let _ = wv8.SetIsMuted(true);
            }
        }

        let loaded = Rc::new(Cell::new(false));
        let failed = Rc::new(Cell::new(false));
        let crashed = Rc::new(Cell::new(false));
        let last_url = Rc::new(RefCell::new(String::new()));

        // Enforce strict HTTP/HTTPS URL policy on wall panels
        if !allow_web_message {
            let mut token = 0i64;
            let nav_start = NavigationStartingEventHandler::create(Box::new(|_, args| {
                if let Some(args) = args {
                    let mut uri = windows::core::PWSTR::null();
                    unsafe {
                        if args.Uri(&mut uri).is_ok() && !uri.is_null() {
                            let s = webview2_com::take_pwstr(uri);
                            if !Urls::web(&s) && s != "about:blank" {
                                let _ = args.SetCancel(true);
                            }
                        }
                    }
                }
                Ok(())
            }));
            unsafe {
                let _ = webview.add_NavigationStarting(&nav_start, &mut token);
            }
        }

        {
            let loaded_c = loaded.clone();
            let failed_c = failed.clone();
            let last_url_c = last_url.clone();
            let mut token = 0i64;
            let nav_done = NavigationCompletedEventHandler::create(Box::new(move |wv, args| {
                let mut is_ok = windows::core::BOOL(0);
                let ok = args
                    .is_some_and(|a| unsafe { a.IsSuccess(&mut is_ok).is_ok() } && is_ok.as_bool());
                loaded_c.set(ok);
                failed_c.set(!ok);
                if let Some(wv) = wv {
                    let mut uri = windows::core::PWSTR::null();
                    unsafe {
                        if wv.Source(&mut uri).is_ok() && !uri.is_null() {
                            *last_url_c.borrow_mut() = webview2_com::take_pwstr(uri);
                        }
                    }
                }
                Ok(())
            }));
            unsafe {
                let _ = webview.add_NavigationCompleted(&nav_done, &mut token);
            }
        }

        {
            let failed_c = failed.clone();
            let crashed_c = crashed.clone();
            let mut token = 0i64;
            let proc_failed = ProcessFailedEventHandler::create(Box::new(move |_, _| {
                failed_c.set(true);
                crashed_c.set(true);
                Ok(())
            }));
            unsafe {
                let _ = webview.add_ProcessFailed(&proc_failed, &mut token);
            }
        }

        Ok(WebViewTile {
            controller,
            webview,
            loaded,
            failed,
            crashed,
            suspended: Cell::new(false),
            reduced_motion: Cell::new(false),
            last_url,
        })
    }

    /// Captures a standby JPEG thumbnail for a URL using a transient offscreen Win32 WebView2 window
    /// that is destroyed immediately after capture (zero lingering memory).
    pub fn capture_standby_jpeg(&self, url: &str, zoom: f64) -> Result<Vec<u8>, Win32Error> {
        use base64::Engine;
        use windows::core::w;
        use windows::Win32::System::LibraryLoader::GetModuleHandleW;
        use windows::Win32::UI::WindowsAndMessaging::{
            CreateWindowExW, DestroyWindow, ShowWindow, SW_SHOWNOACTIVATE, WS_EX_NOACTIVATE,
            WS_EX_TOOLWINDOW, WS_POPUP,
        };

        if !Urls::web(url) {
            return Err(Win32Error::WebView2("Invalid preview URL".into()));
        }
        let hinst = unsafe { GetModuleHandleW(None)? };
        let host = unsafe {
            CreateWindowExW(
                WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
                w!("STATIC"),
                w!("DDC Preview"),
                WS_POPUP,
                -32000,
                -32000,
                1280,
                720,
                None,
                None,
                Some(hinst.into()),
                None,
            )?
        };
        unsafe {
            let _ = ShowWindow(host, SW_SHOWNOACTIVATE);
        }

        let res = (|| -> Result<Vec<u8>, Win32Error> {
            let tile = self.create_tile(host, false)?;
            tile.set_bounds(Bounds::new(0, 0, 1280, 720));
            unsafe {
                let _ = tile.controller.SetZoomFactor(zoom.clamp(0.5, 2.0));
                if let Ok(wv19) = tile.webview.cast::<ICoreWebView2_19>() {
                    let _ = wv19.SetMemoryUsageTargetLevel(COREWEBVIEW2_MEMORY_USAGE_TARGET_LEVEL_LOW);
                }
            }
            tile.navigate(url)?;
            let ok = pump_until(Duration::from_secs(9), || tile.is_loaded() || tile.is_failed());
            if !ok || tile.is_failed() {
                tile.close();
                return Err(Win32Error::WebView2("Standby preview navigation failed".into()));
            }
            pump_for(Duration::from_millis(750));
            let b64 = tile.capture_jpeg_base64()?;
            tile.close();
            base64::engine::general_purpose::STANDARD
                .decode(b64.as_bytes())
                .map_err(|e| Win32Error::WebView2(format!("Invalid JPEG base64: {e}")))
        })();

        unsafe {
            let _ = DestroyWindow(host);
        }
        res
    }
}

pub struct WebViewTile {
    controller: ICoreWebView2Controller,
    webview: ICoreWebView2,
    loaded: Rc<Cell<bool>>,
    failed: Rc<Cell<bool>>,
    crashed: Rc<Cell<bool>>,
    suspended: Cell<bool>,
    reduced_motion: Cell<bool>,
    last_url: Rc<RefCell<String>>,
}

impl WebViewTile {
    pub fn is_loaded(&self) -> bool {
        self.loaded.get()
    }

    pub fn is_failed(&self) -> bool {
        self.failed.get()
    }

    pub fn is_crashed(&self) -> bool {
        self.crashed.get()
    }

    pub fn current_url(&self) -> String {
        self.last_url.borrow().clone()
    }

    pub fn navigate(&self, url: &str) -> Result<(), Win32Error> {
        self.loaded.set(false);
        self.failed.set(false);
        let wide = HSTRING::from(url);
        unsafe {
            self.webview.Navigate(PCWSTR(wide.as_ptr()))?;
        }
        Ok(())
    }

    pub fn navigate_html(&self, html: &str) -> Result<(), Win32Error> {
        self.loaded.set(false);
        self.failed.set(false);
        let wide = HSTRING::from(html);
        unsafe {
            self.webview.NavigateToString(PCWSTR(wide.as_ptr()))?;
        }
        Ok(())
    }

    pub fn reload(&self) -> Result<(), Win32Error> {
        self.loaded.set(false);
        self.failed.set(false);
        unsafe {
            self.webview.Reload()?;
        }
        Ok(())
    }

    pub fn set_visible(&self, visible: bool) {
        unsafe {
            let _ = self.controller.SetIsVisible(visible);
        }
    }

    pub fn set_bounds(&self, rect: Bounds) {
        let r = RECT {
            left: rect.x,
            top: rect.y,
            right: rect.x + rect.width,
            bottom: rect.y + rect.height,
        };
        unsafe {
            let _ = self.controller.SetBounds(r);
        }
    }

    pub fn bounds(&self) -> Option<Bounds> {
        let mut r = RECT::default();
        unsafe { self.controller.Bounds(&mut r).ok()? };
        Some(Bounds::new(r.left, r.top, r.right - r.left, r.bottom - r.top))
    }

    /// Pure native DirectComposition viewport & High-FPS scaling (zero WPF Viewbox overhead).
    pub fn apply_viewport(
        &self,
        tile: Bounds,
        viewport: DesktopViewport,
        zoom: f64,
        perf_mode: bool,
        render_scale: i32,
        host_dpi: u32,
    ) {
        self.set_bounds(tile);
        let scale = match viewport.mode {
            ViewportMode::VirtualDesktop => {
                let (eff_w, eff_h) = viewport.effective_size(
                    tile.width as f64,
                    tile.height as f64,
                    perf_mode,
                    render_scale,
                );
                let fit =
                    viewport.scale_for(tile.width as f64, tile.height as f64, eff_w, eff_h);
                (fit * zoom).clamp(0.25, 3.0)
            }
            ViewportMode::Native => ((host_dpi as f64 / 96.0) * zoom).clamp(0.25, 3.0),
        };
        unsafe {
            if let Ok(ctrl3) = self.controller.cast::<ICoreWebView2Controller3>() {
                let _ = ctrl3.SetBoundsMode(COREWEBVIEW2_BOUNDS_MODE_USE_RAW_PIXELS);
                let _ = ctrl3.SetRasterizationScale(1.0);
            }
            let _ = self.controller.SetZoomFactor(scale);
            if let Ok(wv19) = self.webview.cast::<ICoreWebView2_19>() {
                let level = if perf_mode {
                    COREWEBVIEW2_MEMORY_USAGE_TARGET_LEVEL_LOW
                } else {
                    COREWEBVIEW2_MEMORY_USAGE_TARGET_LEVEL_NORMAL
                };
                let _ = wv19.SetMemoryUsageTargetLevel(level);
            }
        }
        if self.reduced_motion.get() != perf_mode {
            self.reduced_motion.set(perf_mode);
            let params = if perf_mode {
                r#"{"features":[{"name":"prefers-reduced-motion","value":"reduce"}]}"#
            } else {
                r#"{"features":[]}"#
            };
            let _ = self.call_cdp_fire_and_forget("Emulation.setEmulatedMedia", params);
        }
    }

    pub fn set_suspended(&self, suspend: bool) {
        if self.suspended.get() == suspend {
            return;
        }
        let Ok(wv3) = self.webview.cast::<ICoreWebView2_3>() else {
            return;
        };
        if suspend {
            self.set_visible(false);
            let handler = TrySuspendCompletedHandler::create(Box::new(|_, _| Ok(())));
            unsafe {
                let _ = wv3.TrySuspend(&handler);
            }
            self.suspended.set(true);
        } else {
            unsafe {
                let _ = wv3.Resume();
            }
            self.set_visible(true);
            self.suspended.set(false);
        }
    }

    pub fn call_cdp_fire_and_forget(&self, method: &str, params_json: &str) -> Result<(), Win32Error> {
        let m = HSTRING::from(method);
        let p = HSTRING::from(params_json);
        let handler = CallDevToolsProtocolMethodCompletedHandler::create(Box::new(|_, _| Ok(())));
        unsafe {
            self.webview
                .CallDevToolsProtocolMethod(PCWSTR(m.as_ptr()), PCWSTR(p.as_ptr()), &handler)?;
        }
        Ok(())
    }

    pub fn call_cdp(&self, method: &str, params_json: &str, timeout: Duration) -> Result<String, Win32Error> {
        let m = HSTRING::from(method);
        let p = HSTRING::from(params_json);
        let (tx, rx) = mpsc::channel();
        let handler = CallDevToolsProtocolMethodCompletedHandler::create(Box::new(move |hr, res| {
            let _ = tx.send(hr.map(|_| res));
            Ok(())
        }));
        unsafe {
            self.webview
                .CallDevToolsProtocolMethod(PCWSTR(m.as_ptr()), PCWSTR(p.as_ptr()), &handler)?;
        }
        let mut out: Option<windows::core::Result<String>> = None;
        pump_until(timeout, || {
            if let Ok(r) = rx.try_recv() {
                out = Some(r);
                true
            } else {
                false
            }
        });
        let val = out.ok_or_else(|| Win32Error::WebView2(format!("CDP {method} timed out")))??;
        Ok(val)
    }

    pub fn eval_js(&self, script: &str, timeout: Duration) -> Result<String, Win32Error> {
        let s = HSTRING::from(script);
        let (tx, rx) = mpsc::channel();
        let handler = ExecuteScriptCompletedHandler::create(Box::new(move |hr, res| {
            let _ = tx.send(hr.map(|_| res));
            Ok(())
        }));
        unsafe {
            self.webview.ExecuteScript(PCWSTR(s.as_ptr()), &handler)?;
        }
        let mut out: Option<windows::core::Result<String>> = None;
        pump_until(timeout, || {
            if let Ok(r) = rx.try_recv() {
                out = Some(r);
                true
            } else {
                false
            }
        });
        let val = out.ok_or_else(|| Win32Error::WebView2("ExecuteScript timed out".into()))??;
        Ok(val)
    }

    pub fn capture_jpeg_base64(&self) -> Result<String, Win32Error> {
        let raw = self.call_cdp(
            "Page.captureScreenshot",
            r#"{"format":"jpeg","quality":72}"#,
            Duration::from_secs(5),
        )?;
        let val: serde_json::Value = serde_json::from_str(&raw)
            .map_err(|e| Win32Error::WebView2(format!("Invalid screenshot JSON: {e}")))?;
        val.get("data")
            .and_then(|d| d.as_str())
            .map(|s| s.to_string())
            .ok_or_else(|| Win32Error::WebView2("Missing screenshot data".into()))
    }

    pub fn post_web_message_json(&self, json: &str) -> Result<(), Win32Error> {
        let wide = HSTRING::from(json);
        unsafe {
            self.webview.PostWebMessageAsJson(PCWSTR(wide.as_ptr()))?;
        }
        Ok(())
    }

    pub fn on_web_message<F>(&self, mut cb: F) -> Result<(), Win32Error>
    where
        F: FnMut(String) + 'static,
    {
        let mut token = 0i64;
        let handler = WebMessageReceivedEventHandler::create(Box::new(move |_, args| {
            if let Some(args) = args {
                let mut msg = windows::core::PWSTR::null();
                unsafe {
                    if args.WebMessageAsJson(&mut msg).is_ok() && !msg.is_null() {
                        let s = webview2_com::take_pwstr(msg);
                        cb(s);
                    }
                }
            }
            Ok(())
        }));
        unsafe {
            self.webview.add_WebMessageReceived(&handler, &mut token)?;
        }
        Ok(())
    }

    pub fn close(self) {
        unsafe {
            let _ = self.controller.Close();
        }
    }
}
