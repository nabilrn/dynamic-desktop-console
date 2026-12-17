use std::cell::{Cell, RefCell};
use std::path::Path;
use std::rc::Rc;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::mpsc;
use std::sync::Once;
use std::time::{Duration, Instant};

use base64::Engine;
use ddc_core::{Bounds, DesktopViewport, Urls, ViewportMode};
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use uuid::Uuid;
use webview2_com::Microsoft::Web::WebView2::Win32::{
    CreateCoreWebView2EnvironmentWithOptions, ICoreWebView2, ICoreWebView2Controller,
    ICoreWebView2Controller2, ICoreWebView2Controller3, ICoreWebView2Deferral,
    ICoreWebView2Environment, ICoreWebView2EnvironmentOptions,
    ICoreWebView2NavigationCompletedEventArgs2, ICoreWebView2ServerCertificateErrorDetectedEventArgs,
    ICoreWebView2_14, ICoreWebView2_19, ICoreWebView2_3, ICoreWebView2_8,
    COREWEBVIEW2_BOUNDS_MODE_USE_RAW_PIXELS, COREWEBVIEW2_COLOR,
    COREWEBVIEW2_MEMORY_USAGE_TARGET_LEVEL_LOW, COREWEBVIEW2_MEMORY_USAGE_TARGET_LEVEL_NORMAL,
    COREWEBVIEW2_SERVER_CERTIFICATE_ERROR_ACTION_ALWAYS_ALLOW,
    COREWEBVIEW2_SERVER_CERTIFICATE_ERROR_ACTION_CANCEL, COREWEBVIEW2_WEB_ERROR_STATUS,
    COREWEBVIEW2_WEB_ERROR_STATUS_CANNOT_CONNECT,
    COREWEBVIEW2_WEB_ERROR_STATUS_CERTIFICATE_COMMON_NAME_IS_INCORRECT,
    COREWEBVIEW2_WEB_ERROR_STATUS_CERTIFICATE_EXPIRED,
    COREWEBVIEW2_WEB_ERROR_STATUS_CERTIFICATE_IS_INVALID,
    COREWEBVIEW2_WEB_ERROR_STATUS_CERTIFICATE_REVOKED,
    COREWEBVIEW2_WEB_ERROR_STATUS_CLIENT_CERTIFICATE_CONTAINS_ERRORS,
    COREWEBVIEW2_WEB_ERROR_STATUS_CONNECTION_ABORTED,
    COREWEBVIEW2_WEB_ERROR_STATUS_CONNECTION_RESET,
    COREWEBVIEW2_WEB_ERROR_STATUS_DISCONNECTED,
    COREWEBVIEW2_WEB_ERROR_STATUS_ERROR_HTTP_INVALID_SERVER_RESPONSE,
    COREWEBVIEW2_WEB_ERROR_STATUS_HOST_NAME_NOT_RESOLVED,
    COREWEBVIEW2_WEB_ERROR_STATUS_OPERATION_CANCELED,
    COREWEBVIEW2_WEB_ERROR_STATUS_SERVER_UNREACHABLE,
    COREWEBVIEW2_WEB_ERROR_STATUS_TIMEOUT,
};
use webview2_com::{
    CallDevToolsProtocolMethodCompletedHandler, ClearServerCertificateErrorActionsCompletedHandler,
    ContainsFullScreenElementChangedEventHandler, CoreWebView2EnvironmentOptions,
    CreateCoreWebView2ControllerCompletedHandler, CreateCoreWebView2EnvironmentCompletedHandler,
    ExecuteScriptCompletedHandler, NavigationCompletedEventHandler, NavigationStartingEventHandler,
    NewWindowRequestedEventHandler, ProcessFailedEventHandler,
    ServerCertificateErrorDetectedEventHandler, SourceChangedEventHandler,
    TrySuspendCompletedHandler, WebMessageReceivedEventHandler, WindowCloseRequestedEventHandler,
};
use windows::core::{w, Interface, HSTRING, PCWSTR};
use windows::Win32::Foundation::{COLORREF, HWND, LPARAM, LRESULT, RECT, WPARAM};
use windows::Win32::Graphics::Gdi::CreateSolidBrush;
use windows::Win32::System::Com::{CoInitializeEx, COINIT_APARTMENTTHREADED};
use windows::Win32::System::LibraryLoader::GetModuleHandleW;
use windows::Win32::UI::WindowsAndMessaging::{
    CreateWindowExW, DefWindowProcW, DestroyWindow, DispatchMessageW, GetClientRect,
    GetWindowLongPtrW, MsgWaitForMultipleObjects, PeekMessageW, RegisterClassExW,
    SetWindowLongPtrW, SetWindowTextW, ShowWindow, TranslateMessage, CS_HREDRAW, CS_VREDRAW,
    GWLP_USERDATA, MSG, PM_REMOVE, QS_ALLINPUT, SW_SHOW, WM_DESTROY, WM_QUIT, WM_SIZE,
    WNDCLASSEXW, WS_CLIPCHILDREN, WS_OVERLAPPEDWINDOW,
};

use crate::displays::apply_dark_chrome;
use crate::Win32Error;

pub const DEFAULT_BROWSER_ARGS: &str = "--disable-backgrounding-occluded-windows --disable-renderer-backgrounding --enable-gpu-rasterization --enable-zero-copy --disable-features=CalculateNativeWinOcclusion,IntensiveWakeUpThrottling";

static POPUP_CLASS_ONCE: Once = Once::new();
const POPUP_CLASS_NAME: PCWSTR = w!("DdcRustAuthPopupClass");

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

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PendingCertInfo {
    pub id: String,
    pub authority: String,
    pub uri: String,
    pub fingerprint: String,
    pub error_name: String,
}

pub struct PendingCertRequest {
    pub info: PendingCertInfo,
    args: ICoreWebView2ServerCertificateErrorDetectedEventArgs,
    deferral: ICoreWebView2Deferral,
}

impl PendingCertRequest {
    pub fn resolve(self, approve: bool) {
        let action = if approve {
            COREWEBVIEW2_SERVER_CERTIFICATE_ERROR_ACTION_ALWAYS_ALLOW
        } else {
            COREWEBVIEW2_SERVER_CERTIFICATE_ERROR_ACTION_CANCEL
        };
        unsafe {
            let _ = self.args.SetAction(action);
            let _ = self.deferral.Complete();
        }
    }
}

pub type CertQueue = Rc<RefCell<Vec<PendingCertRequest>>>;

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TileStatusSnapshot {
    pub state: String,
    pub current_url: String,
    pub http_status: Option<i32>,
    pub error_text: String,
    pub auth_required: bool,
    pub can_go_back: bool,
    pub can_go_forward: bool,
    pub website_fullscreen: bool,
    pub clean: bool,
    pub retry_attempts: usize,
    pub probe_health: String,
}

fn web_error_label(code: COREWEBVIEW2_WEB_ERROR_STATUS) -> &'static str {
    match code {
        COREWEBVIEW2_WEB_ERROR_STATUS_HOST_NAME_NOT_RESOLVED => {
            "Host not resolved (check VPN or DNS)"
        }
        COREWEBVIEW2_WEB_ERROR_STATUS_CANNOT_CONNECT => "Connection refused by server",
        COREWEBVIEW2_WEB_ERROR_STATUS_SERVER_UNREACHABLE => "Server unreachable",
        COREWEBVIEW2_WEB_ERROR_STATUS_TIMEOUT => "Connection timed out",
        COREWEBVIEW2_WEB_ERROR_STATUS_DISCONNECTED => "Network disconnected",
        COREWEBVIEW2_WEB_ERROR_STATUS_CONNECTION_ABORTED => "Connection aborted",
        COREWEBVIEW2_WEB_ERROR_STATUS_CONNECTION_RESET => "Connection reset by peer",
        COREWEBVIEW2_WEB_ERROR_STATUS_CERTIFICATE_COMMON_NAME_IS_INCORRECT => {
            "TLS certificate hostname mismatch"
        }
        COREWEBVIEW2_WEB_ERROR_STATUS_CERTIFICATE_EXPIRED => "TLS certificate expired",
        COREWEBVIEW2_WEB_ERROR_STATUS_CERTIFICATE_REVOKED => "TLS certificate revoked",
        COREWEBVIEW2_WEB_ERROR_STATUS_CERTIFICATE_IS_INVALID => "TLS certificate untrusted",
        COREWEBVIEW2_WEB_ERROR_STATUS_CLIENT_CERTIFICATE_CONTAINS_ERRORS => {
            "Client certificate error"
        }
        COREWEBVIEW2_WEB_ERROR_STATUS_ERROR_HTTP_INVALID_SERVER_RESPONSE => {
            "Invalid HTTP response from server"
        }
        _ => "Unable to reach dashboard",
    }
}

fn html_escape(s: &str) -> String {
    s.replace('&', "&amp;")
        .replace('<', "&lt;")
        .replace('>', "&gt;")
        .replace('"', "&quot;")
}

fn extract_host(url: &str) -> String {
    url::Url::parse(url)
        .ok()
        .map(|u| {
            let host = u.host_str().unwrap_or(url);
            match u.port() {
                Some(p) => format!("{host}:{p}"),
                None => host.to_string(),
            }
        })
        .unwrap_or_else(|| url.to_string())
}

fn render_error_card_html(url: &str, reason: &str, retry_hint: &str) -> String {
    let host = html_escape(&extract_host(url));
    let reason_e = html_escape(reason);
    let hint_e = html_escape(retry_hint);
    format!(
        r#"<!doctype html><html><head><meta charset="utf-8"><style>
*{{box-sizing:border-box;margin:0;padding:0;}}
html,body{{width:100%;height:100%;background:#0e0e13;color:#f3f4f8;font-family:"Inter","Segoe UI",sans-serif;display:flex;align-items:center;justify-content:center;overflow:hidden;border:1px solid #222230;}}
.card{{background:#171720;border:1px solid #303042;border-radius:16px;padding:34px 40px;max-width:640px;width:84%;display:flex;flex-direction:column;gap:14px;text-align:center;align-items:center;box-shadow:0 16px 48px rgba(0,0,0,0.45);}}
.icon{{width:48px;height:48px;border-radius:12px;background:#20202c;border:1px solid #353548;display:flex;align-items:center;justify-content:center;color:#c2c7d8;}}
h2{{font-size:22px;font-weight:500;color:#ffffff;letter-spacing:-0.2px;}}
.host{{font-size:16px;color:#b2b8cb;word-break:break-all;}}
.reason{{font-size:14.5px;color:#fca5a5;background:rgba(239,68,68,0.14);border:1px solid rgba(239,68,68,0.32);border-radius:9px;padding:9px 16px;}}
.hint{{font-size:13px;color:#8e94aa;margin-top:2px;}}
</style></head><body><div class="card">
<div class="icon"><svg width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M12 20h.01"/><path d="M8.5 16.429a5 5 0 0 1 7 0"/><path d="M5 12.859a10 10 0 0 1 5.17-2.69"/><path d="M19 12.859a10 10 0 0 0-2.007-1.523"/><path d="M2 8.82a15 15 0 0 1 4.177-2.643"/><path d="M22 8.82a15 15 0 0 0-11.288-3.764"/><path d="m2 2 20 20"/></svg></div>
<h2>Dashboard unavailable</h2>
<div class="host">{host}</div>
<div class="reason">{reason_e}</div>
<div class="hint">{hint_e}</div>
</div></body></html>"#
    )
}

fn sha256_fingerprint_from_pem(pem: &str) -> String {
    let b64: String = pem
        .lines()
        .filter(|l| !l.starts_with("-----"))
        .map(str::trim)
        .collect();
    if let Ok(der) = base64::engine::general_purpose::STANDARD.decode(b64.as_bytes()) {
        let digest = Sha256::digest(&der);
        let mut out = String::with_capacity(digest.len() * 3);
        for (i, b) in digest.iter().enumerate() {
            if i > 0 {
                out.push(':');
            }
            use std::fmt::Write;
            let _ = write!(&mut out, "{b:02X}");
        }
        return out;
    }
    "Unavailable".to_string()
}

struct PopupState {
    controller: ICoreWebView2Controller,
}

unsafe extern "system" fn popup_wnd_proc(
    hwnd: HWND,
    msg: u32,
    wparam: WPARAM,
    lparam: LPARAM,
) -> LRESULT {
    match msg {
        WM_SIZE => {
            let ptr = GetWindowLongPtrW(hwnd, GWLP_USERDATA) as *const PopupState;
            if !ptr.is_null() {
                let mut r = RECT::default();
                if GetClientRect(hwnd, &mut r).is_ok() {
                    let _ = (*ptr).controller.SetBounds(r);
                }
            }
            LRESULT(0)
        }
        WM_DESTROY => {
            let ptr = GetWindowLongPtrW(hwnd, GWLP_USERDATA) as *mut PopupState;
            if !ptr.is_null() {
                SetWindowLongPtrW(hwnd, GWLP_USERDATA, 0);
                let boxed = Box::from_raw(ptr);
                let _ = boxed.controller.Close();
            }
            LRESULT(0)
        }
        _ => DefWindowProcW(hwnd, msg, wparam, lparam),
    }
}

fn ensure_popup_class() {
    POPUP_CLASS_ONCE.call_once(|| unsafe {
        let hinst = GetModuleHandleW(None).unwrap_or_default();
        let bg = CreateSolidBrush(COLORREF(0x0014_1111));
        let wc = WNDCLASSEXW {
            cbSize: std::mem::size_of::<WNDCLASSEXW>() as u32,
            style: CS_HREDRAW | CS_VREDRAW,
            lpfnWndProc: Some(popup_wnd_proc),
            hInstance: hinst.into(),
            hbrBackground: bg,
            lpszClassName: POPUP_CLASS_NAME,
            ..Default::default()
        };
        let _ = RegisterClassExW(&wc);
    });
}

#[derive(Clone)]
pub struct WebViewEnv {
    env: ICoreWebView2Environment,
    popups: Rc<RefCell<Vec<HWND>>>,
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
                    env.ok_or_else(|| {
                        windows::core::Error::from(windows::Win32::Foundation::E_POINTER)
                    })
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
        Ok(Self {
            env,
            popups: Rc::new(RefCell::new(Vec::new())),
        })
    }

    pub fn close_all_popups(&self) {
        let handles: Vec<HWND> = self.popups.borrow_mut().drain(..).collect();
        for hwnd in handles {
            unsafe {
                let _ = DestroyWindow(hwnd);
            }
        }
    }

    pub fn create_tile(
        &self,
        parent: HWND,
        allow_web_message: bool,
    ) -> Result<WebViewTile, Win32Error> {
        self.create_tile_with_certs(parent, allow_web_message, None)
    }

    pub fn create_tile_with_certs(
        &self,
        parent: HWND,
        allow_web_message: bool,
        cert_queue: Option<CertQueue>,
    ) -> Result<WebViewTile, Win32Error> {
        let (tx, rx) = mpsc::channel();
        let handler = CreateCoreWebView2ControllerCompletedHandler::create(Box::new(
            move |hr, ctrl| {
                let _ = tx.send(hr.and_then(|_| {
                    ctrl.ok_or_else(|| {
                        windows::core::Error::from(windows::Win32::Foundation::E_POINTER)
                    })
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
                        R: 11,
                        G: 11,
                        B: 14,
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
            if let Ok(wv8) = webview.cast::<ICoreWebView2_8>() {
                let _ = wv8.SetIsMuted(true);
            }
        }

        let loaded = Rc::new(Cell::new(false));
        let failed = Rc::new(Cell::new(false));
        let crashed = Rc::new(Cell::new(false));
        let showing_error_card = Rc::new(Cell::new(false));
        let website_fullscreen = Rc::new(Cell::new(false));
        let auth_required = Rc::new(Cell::new(false));
        let http_status = Rc::new(Cell::new(None::<i32>));
        let last_url = Rc::new(RefCell::new(String::new()));
        let error_text = Rc::new(RefCell::new(String::new()));

        if !allow_web_message {
            // Strict HTTP/HTTPS policy (allow data: only when we intentionally display our error card)
            let showing_err_c = showing_error_card.clone();
            let mut token = 0i64;
            let nav_start = NavigationStartingEventHandler::create(Box::new(move |_, args| {
                if let Some(args) = args {
                    let mut uri = windows::core::PWSTR::null();
                    unsafe {
                        if args.Uri(&mut uri).is_ok() && !uri.is_null() {
                            let s = webview2_com::take_pwstr(uri);
                            let allowed = Urls::web(&s)
                                || s == "about:blank"
                                || (showing_err_c.get() && s.starts_with("data:text/html"));
                            if !allowed {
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

            // Corporate TLS Certificate Error prompt (for internal self-signed / hostname-mismatch dashboards)
            if let Some(queue) = cert_queue {
                if let Ok(wv14) = webview.cast::<ICoreWebView2_14>() {
                    let mut token = 0i64;
                    let cert_handler =
                        ServerCertificateErrorDetectedEventHandler::create(Box::new(
                            move |_, args| {
                                if let Some(args) = args {
                                    unsafe {
                                        let _ = args.SetAction(
                                            COREWEBVIEW2_SERVER_CERTIFICATE_ERROR_ACTION_CANCEL,
                                        );
                                        let mut uri_pw = windows::core::PWSTR::null();
                                        let uri = if args.RequestUri(&mut uri_pw).is_ok()
                                            && !uri_pw.is_null()
                                        {
                                            webview2_com::take_pwstr(uri_pw)
                                        } else {
                                            String::new()
                                        };
                                        let mut err_status = COREWEBVIEW2_WEB_ERROR_STATUS(0);
                                        let _ = args.ErrorStatus(&mut err_status);
                                        let fingerprint = args
                                            .ServerCertificate()
                                            .ok()
                                            .and_then(|cert| {
                                                let mut pem_pw = windows::core::PWSTR::null();
                                                if cert.ToPemEncoding(&mut pem_pw).is_ok()
                                                    && !pem_pw.is_null()
                                                {
                                                    Some(sha256_fingerprint_from_pem(
                                                        &webview2_com::take_pwstr(pem_pw),
                                                    ))
                                                } else {
                                                    None
                                                }
                                            })
                                            .unwrap_or_else(|| "Unavailable".into());
                                        let authority = extract_host(&uri);
                                        if let Ok(deferral) = args.GetDeferral() {
                                            queue.borrow_mut().push(PendingCertRequest {
                                                info: PendingCertInfo {
                                                    id: Uuid::new_v4().to_string(),
                                                    authority,
                                                    uri,
                                                    fingerprint,
                                                    error_name: web_error_label(err_status)
                                                        .to_string(),
                                                },
                                                args,
                                                deferral,
                                            });
                                        }
                                    }
                                }
                                Ok(())
                            },
                        ));
                    unsafe {
                        let _ = wv14.add_ServerCertificateErrorDetected(&cert_handler, &mut token);
                    }
                }
            }

            // Dark Sign-In / SSO Popup Window (shares WebViewEnv session cookies!)
            {
                let env_c = self.env.clone();
                let popups_c = self.popups.clone();
                let mut token = 0i64;
                let nw_handler = NewWindowRequestedEventHandler::create(Box::new(move |_, args| {
                    let Some(args) = args else {
                        return Ok(());
                    };
                    unsafe {
                        let _ = args.SetHandled(true);
                        let mut user_init = windows::core::BOOL(0);
                        let _ = args.IsUserInitiated(&mut user_init);
                        let mut uri_pw = windows::core::PWSTR::null();
                        let uri = if args.Uri(&mut uri_pw).is_ok() && !uri_pw.is_null() {
                            webview2_com::take_pwstr(uri_pw)
                        } else {
                            String::new()
                        };
                        if !user_init.as_bool() || !Urls::web(&uri) {
                            return Ok(());
                        }
                        let Ok(deferral) = args.GetDeferral() else {
                            return Ok(());
                        };
                        ensure_popup_class();
                        let Ok(hinst) = GetModuleHandleW(None) else {
                            let _ = deferral.Complete();
                            return Ok(());
                        };
                        let title = HSTRING::from(format!("Sign in · {}", extract_host(&uri)));
                        let Ok(popup_hwnd) = CreateWindowExW(
                            Default::default(),
                            POPUP_CLASS_NAME,
                            PCWSTR(title.as_ptr()),
                            WS_OVERLAPPEDWINDOW | WS_CLIPCHILDREN,
                            180,
                            90,
                            760,
                            680,
                            None,
                            None,
                            Some(hinst.into()),
                            None,
                        ) else {
                            let _ = deferral.Complete();
                            return Ok(());
                        };
                        apply_dark_chrome(popup_hwnd);
                        let _ = ShowWindow(popup_hwnd, SW_SHOW);
                        popups_c.borrow_mut().push(popup_hwnd);

                        let args_c = args.clone();
                        let popups_close = popups_c.clone();
                        let ctrl_handler = CreateCoreWebView2ControllerCompletedHandler::create(
                            Box::new(move |hr, ctrl| {
                                if hr.is_ok() {
                                    if let Some(ctrl) = ctrl {
                                        if let Ok(wv) = ctrl.CoreWebView2() {
                                            let mut r = RECT::default();
                                            let _ = GetClientRect(popup_hwnd, &mut r);
                                            let _ = ctrl.SetBounds(r);
                                            let _ = ctrl.SetIsVisible(true);
                                            if let Ok(s) = wv.Settings() {
                                                let _ = s.SetAreHostObjectsAllowed(false);
                                                let _ = s.SetIsWebMessageEnabled(false);
                                                let _ = s.SetAreDevToolsEnabled(false);
                                            }
                                            let mut src_tok = 0i64;
                                            let src_h = SourceChangedEventHandler::create(Box::new(
                                                move |sender, _| {
                                                    if let Some(wv) = sender {
                                                        let mut pw = windows::core::PWSTR::null();
                                                        if wv.Source(&mut pw).is_ok()
                                                            && !pw.is_null()
                                                        {
                                                            let u = webview2_com::take_pwstr(pw);
                                                            let t = HSTRING::from(format!(
                                                                "Sign in · {}",
                                                                extract_host(&u)
                                                            ));
                                                            let _ = SetWindowTextW(
                                                                popup_hwnd,
                                                                PCWSTR(t.as_ptr()),
                                                            );
                                                        }
                                                    }
                                                    Ok(())
                                                },
                                            ));
                                            let _ = wv.add_SourceChanged(&src_h, &mut src_tok);

                                            let mut close_tok = 0i64;
                                            let pop_ref = popups_close.clone();
                                            let close_h = WindowCloseRequestedEventHandler::create(
                                                Box::new(move |_, _| {
                                                    pop_ref
                                                        .borrow_mut()
                                                        .retain(|&h| h != popup_hwnd);
                                                    let _ = DestroyWindow(popup_hwnd);
                                                    Ok(())
                                                }),
                                            );
                                            let _ = wv.add_WindowCloseRequested(
                                                &close_h,
                                                &mut close_tok,
                                            );

                                            let boxed = Box::new(PopupState {
                                                controller: ctrl.clone(),
                                            });
                                            SetWindowLongPtrW(
                                                popup_hwnd,
                                                GWLP_USERDATA,
                                                Box::into_raw(boxed) as isize,
                                            );
                                            let _ = args_c.SetNewWindow(&wv);
                                        }
                                    }
                                }
                                let _ = deferral.Complete();
                                Ok(())
                            }),
                        );
                        let _ = env_c.CreateCoreWebView2Controller(popup_hwnd, &ctrl_handler);
                    }
                    Ok(())
                }));
                unsafe {
                    let _ = webview.add_NewWindowRequested(&nw_handler, &mut token);
                }
            }

            // Track website-requested fullscreen element (e.g. YouTube/Grafana kiosk fullscreen)
            {
                let fs_c = website_fullscreen.clone();
                let mut token = 0i64;
                let fs_h = ContainsFullScreenElementChangedEventHandler::create(Box::new(
                    move |sender, _| {
                        if let Some(wv) = sender {
                            let mut val = windows::core::BOOL(0);
                            unsafe {
                                if wv.ContainsFullScreenElement(&mut val).is_ok() {
                                    fs_c.set(val.as_bool());
                                }
                            }
                        }
                        Ok(())
                    },
                ));
                unsafe {
                    let _ = webview.add_ContainsFullScreenElementChanged(&fs_h, &mut token);
                }
            }
        }

        // Track SourceChanged so live address bar always reflects current URL
        {
            let last_url_c = last_url.clone();
            let showing_err_c = showing_error_card.clone();
            let mut token = 0i64;
            let src_h = SourceChangedEventHandler::create(Box::new(move |wv, _| {
                if !showing_err_c.get() {
                    if let Some(wv) = wv {
                        let mut uri = windows::core::PWSTR::null();
                        unsafe {
                            if wv.Source(&mut uri).is_ok() && !uri.is_null() {
                                let s = webview2_com::take_pwstr(uri);
                                if Urls::web(&s) {
                                    *last_url_c.borrow_mut() = s;
                                }
                            }
                        }
                    }
                }
                Ok(())
            }));
            unsafe {
                let _ = webview.add_SourceChanged(&src_h, &mut token);
            }
        }

        // NavigationCompleted: capture HTTP status, error status, and render obsidian offline card on failure
        {
            let loaded_c = loaded.clone();
            let failed_c = failed.clone();
            let showing_err_c = showing_error_card.clone();
            let http_c = http_status.clone();
            let last_url_c = last_url.clone();
            let err_text_c = error_text.clone();
            let is_wall = !allow_web_message;
            let mut token = 0i64;
            let nav_done = NavigationCompletedEventHandler::create(Box::new(move |wv, args| {
                if showing_err_c.get() {
                    // This completion is our own obsidian offline/error card finishing paint
                    showing_err_c.set(false);
                    return Ok(());
                }
                let mut is_ok = windows::core::BOOL(0);
                let mut web_err = COREWEBVIEW2_WEB_ERROR_STATUS(0);
                let mut status_code: Option<i32> = None;
                if let Some(ref a) = args {
                    unsafe {
                        let _ = a.IsSuccess(&mut is_ok);
                        let _ = a.WebErrorStatus(&mut web_err);
                        if let Ok(a2) = a.cast::<ICoreWebView2NavigationCompletedEventArgs2>() {
                            let mut code = 0i32;
                            if a2.HttpStatusCode(&mut code).is_ok() && code > 0 {
                                status_code = Some(code);
                            }
                        }
                    }
                }
                http_c.set(status_code);
                let ok = is_ok.as_bool();
                if let Some(ref wv) = wv {
                    let mut uri = windows::core::PWSTR::null();
                    unsafe {
                        if wv.Source(&mut uri).is_ok() && !uri.is_null() {
                            let s = webview2_com::take_pwstr(uri);
                            if Urls::web(&s) {
                                *last_url_c.borrow_mut() = s;
                            }
                        }
                    }
                }
                if ok {
                    loaded_c.set(true);
                    failed_c.set(false);
                    err_text_c.borrow_mut().clear();
                } else if web_err == COREWEBVIEW2_WEB_ERROR_STATUS_OPERATION_CANCELED {
                    // User clicked Stop or superseded by newer navigation — do not show error card
                    loaded_c.set(false);
                } else {
                    let reason = match status_code {
                        Some(code) if code >= 400 => format!("HTTP {code} · {}", web_error_label(web_err)),
                        _ => web_error_label(web_err).to_string(),
                    };
                    // Keep interactive HTTP 401/403 SSO login pages visible instead of overwriting them!
                    let show_offline_card = is_wall
                        && status_code.is_none_or(|c| c >= 500 || c == 404);
                    loaded_c.set(false);
                    failed_c.set(true);
                    *err_text_c.borrow_mut() = reason.clone();
                    if show_offline_card {
                        if let Some(wv) = wv {
                            let cur = last_url_c.borrow().clone();
                            let card = render_error_card_html(
                                &cur,
                                &reason,
                                "Automatic retry is scheduled · Click Reload in Studio to retry now",
                            );
                            showing_err_c.set(true);
                            let wide = HSTRING::from(card);
                            unsafe {
                                let _ = wv.NavigateToString(PCWSTR(wide.as_ptr()));
                            }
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
            let err_text_c = error_text.clone();
            let mut token = 0i64;
            let proc_failed = ProcessFailedEventHandler::create(Box::new(move |_, _| {
                failed_c.set(true);
                crashed_c.set(true);
                *err_text_c.borrow_mut() = "Renderer process crashed (auto-recovering)".into();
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
            showing_error_card,
            website_fullscreen,
            auth_required,
            http_status,
            suspended: Cell::new(false),
            reduced_motion: Cell::new(false),
            last_url,
            error_text,
        })
    }

    /// Captures a standby JPEG thumbnail for a URL using a transient offscreen Win32 WebView2 window
    /// that is destroyed immediately after capture (zero lingering memory).
    /// If `cancel` becomes true (e.g. user clicked Go Live), aborts immediately!
    pub fn capture_standby_jpeg(
        &self,
        url: &str,
        zoom: f64,
        cancel: Option<&AtomicBool>,
    ) -> Result<Vec<u8>, Win32Error> {
        use windows::Win32::UI::WindowsAndMessaging::{
            SW_SHOWNOACTIVATE, WS_EX_NOACTIVATE, WS_EX_TOOLWINDOW, WS_POPUP,
        };

        if !Urls::web(url) {
            return Err(Win32Error::WebView2("Invalid preview URL".into()));
        }
        if cancel.is_some_and(|c| c.load(Ordering::Relaxed)) {
            return Err(Win32Error::WebView2("Preview canceled".into()));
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
            if cancel.is_some_and(|c| c.load(Ordering::Relaxed)) {
                tile.close();
                return Err(Win32Error::WebView2("Preview canceled".into()));
            }
            tile.set_bounds(Bounds::new(0, 0, 1280, 720));
            unsafe {
                let _ = tile.controller.SetZoomFactor(zoom.clamp(0.5, 2.0));
                if let Ok(wv19) = tile.webview.cast::<ICoreWebView2_19>() {
                    let _ = wv19
                        .SetMemoryUsageTargetLevel(COREWEBVIEW2_MEMORY_USAGE_TARGET_LEVEL_LOW);
                }
            }
            tile.navigate(url)?;
            let ok = pump_until(Duration::from_secs(6), || {
                tile.is_loaded()
                    || tile.is_failed()
                    || cancel.is_some_and(|c| c.load(Ordering::Relaxed))
            });
            if !ok || tile.is_failed() || cancel.is_some_and(|c| c.load(Ordering::Relaxed)) {
                tile.close();
                return Err(Win32Error::WebView2("Standby preview navigation failed or canceled".into()));
            }
            pump_for(Duration::from_millis(650));
            if cancel.is_some_and(|c| c.load(Ordering::Relaxed)) {
                tile.close();
                return Err(Win32Error::WebView2("Preview canceled".into()));
            }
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
    showing_error_card: Rc<Cell<bool>>,
    website_fullscreen: Rc<Cell<bool>>,
    auth_required: Rc<Cell<bool>>,
    http_status: Rc<Cell<Option<i32>>>,
    suspended: Cell<bool>,
    reduced_motion: Cell<bool>,
    last_url: Rc<RefCell<String>>,
    error_text: Rc<RefCell<String>>,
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

    pub fn is_website_fullscreen(&self) -> bool {
        self.website_fullscreen.get()
    }

    pub fn is_auth_required(&self) -> bool {
        self.auth_required.get()
    }

    pub fn set_auth_required(&self, auth: bool) {
        self.auth_required.set(auth);
    }

    pub fn current_url(&self) -> String {
        self.last_url.borrow().clone()
    }

    pub fn http_status(&self) -> Option<i32> {
        self.http_status.get()
    }

    pub fn error_text(&self) -> String {
        self.error_text.borrow().clone()
    }

    pub fn can_go_back(&self) -> bool {
        let mut b = windows::core::BOOL(0);
        unsafe { self.webview.CanGoBack(&mut b).is_ok() && b.as_bool() }
    }

    pub fn can_go_forward(&self) -> bool {
        let mut b = windows::core::BOOL(0);
        unsafe { self.webview.CanGoForward(&mut b).is_ok() && b.as_bool() }
    }

    pub fn state_label(&self) -> &'static str {
        if self.crashed.get() {
            "Crashed"
        } else if self.auth_required.get() {
            "Auth required"
        } else if self.failed.get() {
            "Offline"
        } else if self.loaded.get() {
            "Loaded"
        } else {
            "Loading"
        }
    }

    pub fn snapshot(&self, clean: bool, retry_attempts: usize, probe_health: String) -> TileStatusSnapshot {
        TileStatusSnapshot {
            state: self.state_label().to_string(),
            current_url: self.current_url(),
            http_status: self.http_status(),
            error_text: self.error_text(),
            auth_required: self.is_auth_required(),
            can_go_back: self.can_go_back(),
            can_go_forward: self.can_go_forward(),
            website_fullscreen: self.is_website_fullscreen(),
            clean,
            retry_attempts,
            probe_health,
        }
    }

    pub fn navigate(&self, url: &str) -> Result<(), Win32Error> {
        self.showing_error_card.set(false);
        self.loaded.set(false);
        self.failed.set(false);
        self.error_text.borrow_mut().clear();
        *self.last_url.borrow_mut() = url.to_string();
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
        let cur = self.current_url();
        if self.failed.get() && Urls::web(&cur) {
            return self.navigate(&cur);
        }
        self.loaded.set(false);
        self.failed.set(false);
        unsafe {
            self.webview.Reload()?;
        }
        Ok(())
    }

    pub fn go_back(&self) {
        if self.can_go_back() {
            unsafe {
                let _ = self.webview.GoBack();
            }
        }
    }

    pub fn go_forward(&self) {
        if self.can_go_forward() {
            unsafe {
                let _ = self.webview.GoForward();
            }
        }
    }

    pub fn stop_loading(&self) {
        unsafe {
            let _ = self.webview.Stop();
        }
    }

    pub fn exit_website_fullscreen(&self) {
        if self.website_fullscreen.get() {
            let _ = self.eval_js(
                "if (document.fullscreenElement) document.exitFullscreen().catch(()=>{});",
                Duration::from_secs(2),
            );
            self.website_fullscreen.set(false);
        }
    }

    pub fn clear_certificate_approvals(&self) {
        if let Ok(wv14) = self.webview.cast::<ICoreWebView2_14>() {
            let h = ClearServerCertificateErrorActionsCompletedHandler::create(Box::new(|_| Ok(())));
            unsafe {
                let _ = wv14.ClearServerCertificateErrorActions(&h);
            }
        }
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

    pub fn capture_png_bytes(&self) -> Result<Vec<u8>, Win32Error> {
        let raw = self.call_cdp(
            "Page.captureScreenshot",
            r#"{"format":"png"}"#,
            Duration::from_secs(5),
        )?;
        let val: serde_json::Value = serde_json::from_str(&raw)
            .map_err(|e| Win32Error::WebView2(format!("Invalid screenshot JSON: {e}")))?;
        let b64 = val
            .get("data")
            .and_then(|d| d.as_str())
            .ok_or_else(|| Win32Error::WebView2("Missing screenshot data".into()))?;
        base64::engine::general_purpose::STANDARD
            .decode(b64.as_bytes())
            .map_err(|e| Win32Error::WebView2(format!("Invalid PNG base64: {e}")))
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
