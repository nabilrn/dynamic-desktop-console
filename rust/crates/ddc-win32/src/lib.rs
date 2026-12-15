pub mod displays;
pub mod telemetry;
pub mod wall;
pub mod webview;

use thiserror::Error;

#[derive(Debug, Error)]
pub enum Win32Error {
    #[error("Win32 API error: {0}")]
    Windows(#[from] windows_core::Error),
    #[error("WebView2 error: {0}")]
    WebView2(String),
    #[error("Display placement failed: {0}")]
    Display(String),
    #[error("Core error: {0}")]
    Core(#[from] ddc_core::CoreError),
}
