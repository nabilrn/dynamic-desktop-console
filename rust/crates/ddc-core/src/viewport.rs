use serde::de::{self, Visitor};
use serde::{Deserialize, Deserializer, Serialize, Serializer};
use std::fmt;

use crate::profiles::CoreError;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum ViewportMode {
    #[default]
    VirtualDesktop = 0,
    Native = 1,
}

impl Serialize for ViewportMode {
    fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        serializer.serialize_u8(*self as u8)
    }
}

impl<'de> Deserialize<'de> for ViewportMode {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        struct ModeVisitor;
        impl<'de> Visitor<'de> for ModeVisitor {
            type Value = ViewportMode;
            fn expecting(&self, f: &mut fmt::Formatter) -> fmt::Result {
                f.write_str("0, 1, \"VirtualDesktop\", or \"Native\"")
            }
            fn visit_u64<E: de::Error>(self, v: u64) -> Result<Self::Value, E> {
                match v {
                    0 => Ok(ViewportMode::VirtualDesktop),
                    1 => Ok(ViewportMode::Native),
                    _ => Err(E::custom(format!("invalid viewport mode: {v}"))),
                }
            }
            fn visit_i64<E: de::Error>(self, v: i64) -> Result<Self::Value, E> {
                if v < 0 {
                    return Err(E::custom(format!("invalid viewport mode: {v}")));
                }
                self.visit_u64(v as u64)
            }
            fn visit_str<E: de::Error>(self, v: &str) -> Result<Self::Value, E> {
                match v.to_ascii_lowercase().as_str() {
                    "virtualdesktop" | "virtual_desktop" => Ok(ViewportMode::VirtualDesktop),
                    "native" => Ok(ViewportMode::Native),
                    _ => Err(E::custom(format!("invalid viewport mode: {v}"))),
                }
            }
        }
        deserializer.deserialize_any(ModeVisitor)
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum ViewportFit {
    #[default]
    Contain = 0,
    ShrinkOnly = 1,
}

impl Serialize for ViewportFit {
    fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        serializer.serialize_u8(*self as u8)
    }
}

impl<'de> Deserialize<'de> for ViewportFit {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        struct FitVisitor;
        impl<'de> Visitor<'de> for FitVisitor {
            type Value = ViewportFit;
            fn expecting(&self, f: &mut fmt::Formatter) -> fmt::Result {
                f.write_str("0, 1, \"Contain\", or \"ShrinkOnly\"")
            }
            fn visit_u64<E: de::Error>(self, v: u64) -> Result<Self::Value, E> {
                match v {
                    0 => Ok(ViewportFit::Contain),
                    1 => Ok(ViewportFit::ShrinkOnly),
                    _ => Err(E::custom(format!("invalid viewport fit: {v}"))),
                }
            }
            fn visit_i64<E: de::Error>(self, v: i64) -> Result<Self::Value, E> {
                if v < 0 {
                    return Err(E::custom(format!("invalid viewport fit: {v}")));
                }
                self.visit_u64(v as u64)
            }
            fn visit_str<E: de::Error>(self, v: &str) -> Result<Self::Value, E> {
                match v.to_ascii_lowercase().as_str() {
                    "contain" => Ok(ViewportFit::Contain),
                    "shrinkonly" | "shrink_only" => Ok(ViewportFit::ShrinkOnly),
                    _ => Err(E::custom(format!("invalid viewport fit: {v}"))),
                }
            }
        }
        deserializer.deserialize_any(FitVisitor)
    }
}

fn default_width() -> i32 {
    1920
}
fn default_height() -> i32 {
    1080
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DesktopViewport {
    #[serde(default)]
    pub mode: ViewportMode,
    #[serde(default = "default_width")]
    pub width: i32,
    #[serde(default = "default_height")]
    pub height: i32,
    #[serde(default)]
    pub fit: ViewportFit,
}

impl Default for DesktopViewport {
    fn default() -> Self {
        Self {
            mode: ViewportMode::VirtualDesktop,
            width: 1920,
            height: 1080,
            fit: ViewportFit::Contain,
        }
    }
}

impl DesktopViewport {
    pub fn validate(&self) -> Result<(), CoreError> {
        if !(320..=8192).contains(&self.width) || !(200..=8192).contains(&self.height) {
            return Err(CoreError::InvalidViewport(
                "Use a desktop width of 320–8192 and height of 200–8192.",
            ));
        }
        Ok(())
    }

    pub fn scale(&self, physical_width: f64, physical_height: f64) -> f64 {
        let factor = (physical_width / self.width as f64).min(physical_height / self.height as f64);
        match self.fit {
            ViewportFit::ShrinkOnly => factor.min(1.0),
            ViewportFit::Contain => factor,
        }
    }

    /// In High-FPS mode or with `render_scale_percent < 100`, scales down oversized rasterization
    /// while preserving a 1280×720 desktop sharpness floor so 3×3 on a 98-inch 4K wall stays crisp.
    pub fn effective_size(
        &self,
        physical_width: f64,
        physical_height: f64,
        performance_mode: bool,
        render_scale_percent: i32,
    ) -> (i32, i32) {
        let clamped_scale = render_scale_percent.clamp(50, 100);
        if (!performance_mode && clamped_scale >= 100)
            || self.mode != ViewportMode::VirtualDesktop
            || physical_width <= 0.0
            || physical_height <= 0.0
        {
            return (self.width, self.height);
        }
        let base_w = if performance_mode {
            1280.0_f64.max(physical_width)
        } else {
            self.width as f64
        };
        let base_h = if performance_mode {
            720.0_f64.max(physical_height)
        } else {
            self.height as f64
        };
        let scale = clamped_scale as f64 / 100.0;
        let max_w = 1280.0_f64.max(base_w * scale);
        let max_h = 720.0_f64.max(base_h * scale);
        let down = 1.0_f64.min((max_w / self.width as f64).min(max_h / self.height as f64));
        if down >= 0.999 {
            return (self.width, self.height);
        }
        (
            320.max((self.width as f64 * down).round() as i32),
            200.max((self.height as f64 * down).round() as i32),
        )
    }

    pub fn scale_for(
        &self,
        physical_width: f64,
        physical_height: f64,
        effective_width: i32,
        effective_height: i32,
    ) -> f64 {
        let factor =
            (physical_width / effective_width as f64).min(physical_height / effective_height as f64);
        match self.fit {
            ViewportFit::ShrinkOnly => factor.min(1.0),
            ViewportFit::Contain => factor,
        }
    }
}
