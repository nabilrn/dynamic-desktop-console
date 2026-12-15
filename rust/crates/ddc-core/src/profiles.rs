use std::collections::HashSet;
use std::fs;
use std::path::{Path, PathBuf};

use serde::{Deserialize, Serialize};
use thiserror::Error;
use url::Url;
use uuid::Uuid;

use crate::layout::GridSize;
use crate::viewport::DesktopViewport;

#[derive(Debug, Error)]
pub enum CoreError {
    #[error("Invalid tile slot {slot} for grid {columns}×{rows}")]
    InvalidSlot { slot: i32, columns: i32, rows: i32 },
    #[error("{0}")]
    InvalidViewport(&'static str),
    #[error("{0}")]
    InvalidProfile(&'static str),
    #[error("I/O error: {0}")]
    Io(#[from] std::io::Error),
    #[error("JSON error: {0}")]
    Json(#[from] serde_json::Error),
}

fn default_schema_version() -> i32 {
    1
}
fn default_profile_name() -> String {
    "Operations wall".to_string()
}
fn default_render_scale() -> i32 {
    100
}
fn default_zoom() -> f64 {
    1.0
}
fn default_clean() -> bool {
    true
}
fn default_probe_interval() -> i32 {
    30
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Panel {
    #[serde(default = "Uuid::new_v4")]
    pub id: Uuid,
    #[serde(default)]
    pub slot: Option<i32>,
    #[serde(default)]
    pub home: i32,
    #[serde(default)]
    pub name: String,
    #[serde(default)]
    pub startup_url: String,
    #[serde(default = "default_zoom")]
    pub zoom: f64,
    #[serde(default)]
    pub viewport: DesktopViewport,
    #[serde(default = "default_clean")]
    pub clean: bool,
    #[serde(default)]
    pub refresh_seconds: i32,
    #[serde(default)]
    pub health_probe_url: String,
    #[serde(default = "default_probe_interval")]
    pub health_probe_interval_seconds: i32,
}

impl Default for Panel {
    fn default() -> Self {
        Self {
            id: Uuid::new_v4(),
            slot: None,
            home: 0,
            name: String::new(),
            startup_url: String::new(),
            zoom: 1.0,
            viewport: DesktopViewport::default(),
            clean: true,
            refresh_seconds: 0,
            health_probe_url: String::new(),
            health_probe_interval_seconds: 30,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Profile {
    #[serde(default = "default_schema_version")]
    pub schema_version: i32,
    #[serde(default = "Uuid::new_v4")]
    pub id: Uuid,
    #[serde(default = "default_profile_name")]
    pub name: String,
    #[serde(default)]
    pub target: Option<String>,
    #[serde(default)]
    pub inches: Option<f64>,
    #[serde(default)]
    pub auto_resume: bool,
    #[serde(default)]
    pub auto_start: bool,
    #[serde(default)]
    pub performance_mode: bool,
    #[serde(default = "default_render_scale")]
    pub render_scale_percent: i32,
    #[serde(default)]
    pub recycle_hours: i32,
    #[serde(default)]
    pub layout: GridSize,
    #[serde(default)]
    pub panels: Vec<Panel>,
}

impl Default for Profile {
    fn default() -> Self {
        Self {
            schema_version: 1,
            id: Uuid::new_v4(),
            name: default_profile_name(),
            target: None,
            inches: None,
            auto_resume: false,
            auto_start: false,
            performance_mode: false,
            render_scale_percent: 100,
            recycle_hours: 0,
            layout: GridSize::default(),
            panels: Vec::new(),
        }
    }
}

impl Profile {
    pub fn resize(&mut self, grid: GridSize) -> Result<(), CoreError> {
        if !grid.is_preset() {
            return Err(CoreError::InvalidProfile("Unsupported grid."));
        }
        self.layout = grid;
        let count = grid.count();
        for p in &mut self.panels {
            p.slot = if p.home < count { Some(p.home) } else { None };
        }
        Ok(())
    }

    pub fn validate(&self) -> Result<(), CoreError> {
        if self.schema_version != 1
            || self.id.is_nil()
            || self.name.trim().is_empty()
            || !self.layout.is_preset()
            || self.inches.is_some_and(|v| !v.is_finite() || v <= 0.0 || v > 1000.0)
            || !(50..=100).contains(&self.render_scale_percent)
            || !(0..=168).contains(&self.recycle_hours)
            || self.panels.len() > 9
        {
            return Err(CoreError::InvalidProfile("Unsupported or invalid profile."));
        }

        let mut ids = HashSet::with_capacity(self.panels.len());
        let mut homes = HashSet::with_capacity(self.panels.len());
        for p in &self.panels {
            p.viewport.validate()?;
            let expected_slot = if p.home < self.layout.count() {
                Some(p.home)
            } else {
                None
            };
            if p.id.is_nil()
                || !ids.insert(p.id)
                || !homes.insert(p.home)
                || !(0..=8).contains(&p.home)
                || p.slot != expected_slot
                || !Urls::startup(&p.startup_url)
                || !p.zoom.is_finite()
                || !(0.5..=2.0).contains(&p.zoom)
                || p.refresh_seconds < 0
                || (p.refresh_seconds > 0 && p.refresh_seconds < 60)
                || !(15..=3600).contains(&p.health_probe_interval_seconds)
                || (!p.health_probe_url.trim().is_empty() && !Urls::startup(&p.health_probe_url))
            {
                return Err(CoreError::InvalidProfile(
                    "Invalid panel assignment, startup URL, zoom, refresh interval or health probe settings.",
                ));
            }
        }
        Ok(())
    }
}

pub struct Urls;

impl Urls {
    const SENSITIVE: [&'static str; 12] = [
        "access_token",
        "id_token",
        "refresh_token",
        "token",
        "password",
        "passwd",
        "api_key",
        "apikey",
        "code",
        "client_secret",
        "signature",
        "sig",
    ];

    pub fn web(value: &str) -> bool {
        let Ok(uri) = Url::parse(value) else {
            return false;
        };
        let scheme_ok = matches!(uri.scheme(), "https" | "http");
        let no_userinfo = uri.username().is_empty() && uri.password().is_none();
        let has_host = uri.host_str().is_some_and(|h| !h.is_empty());
        scheme_ok && no_userinfo && has_host
    }

    pub fn startup(value: &str) -> bool {
        if !Self::web(value) {
            return false;
        }
        let Ok(uri) = Url::parse(value) else {
            return false;
        };
        let query = uri.query().unwrap_or("");
        let frag = uri.fragment().unwrap_or("");
        for segment in [query, frag] {
            for pair in segment.split(['?', '#', '&', ';']) {
                if pair.is_empty() {
                    continue;
                }
                let raw_key = pair.split('=').next().unwrap_or("");
                let decoded = percent_decode(raw_key).to_ascii_lowercase();
                if Self::SENSITIVE.contains(&decoded.as_str()) {
                    return false;
                }
            }
        }
        true
    }
}

fn percent_decode(input: &str) -> String {
    let bytes = input.as_bytes();
    let mut out = Vec::with_capacity(bytes.len());
    let mut i = 0;
    while i < bytes.len() {
        if bytes[i] == b'%' && i + 2 < bytes.len() {
            if let (Some(h), Some(l)) = (hex_val(bytes[i + 1]), hex_val(bytes[i + 2])) {
                out.push((h << 4) | l);
                i += 3;
                continue;
            }
        }
        out.push(bytes[i]);
        i += 1;
    }
    String::from_utf8_lossy(&out).into_owned()
}

const fn hex_val(b: u8) -> Option<u8> {
    match b {
        b'0'..=b'9' => Some(b - b'0'),
        b'a'..=b'f' => Some(b - b'a' + 10),
        b'A'..=b'F' => Some(b - b'A' + 10),
        _ => None,
    }
}

#[derive(Debug, Clone)]
pub struct ProfileStore {
    dir: PathBuf,
}

impl ProfileStore {
    pub fn new<P: AsRef<Path>>(dir: P) -> Self {
        Self {
            dir: dir.as_ref().to_path_buf(),
        }
    }

    pub fn dir(&self) -> &Path {
        &self.dir
    }

    fn file_for(&self, id: Uuid) -> PathBuf {
        self.dir.join(format!("{}.json", id.simple()))
    }

    pub fn list(&self) -> Vec<Uuid> {
        let Ok(entries) = fs::read_dir(&self.dir) else {
            return Vec::new();
        };
        let mut out = Vec::new();
        for entry in entries.flatten() {
            let path = entry.path();
            if path.extension().and_then(|e| e.to_str()) != Some("json") {
                continue;
            }
            if let Some(stem) = path.file_stem().and_then(|s| s.to_str()) {
                if stem.len() == 32 {
                    if let Ok(id) = Uuid::parse_str(stem) {
                        out.push(id);
                    }
                }
            }
        }
        out
    }

    pub fn load(&self, id: Uuid, backup: bool) -> Result<Profile, CoreError> {
        let mut path = self.file_for(id);
        if backup {
            let mut os = path.into_os_string();
            os.push(".bak");
            path = PathBuf::from(os);
        }
        let json = fs::read_to_string(&path)?;
        let val: serde_json::Value = serde_json::from_str(&json)?;
        let schema = val
            .as_object()
            .and_then(|o| o.get("schemaVersion"))
            .and_then(|v| v.as_i64());
        if schema != Some(1) {
            return Err(CoreError::InvalidProfile("Unsupported profile version."));
        }
        let profile: Profile = serde_json::from_value(val)?;
        profile.validate()?;
        if profile.id != id {
            return Err(CoreError::InvalidProfile("Profile identity mismatch."));
        }
        Ok(profile)
    }

    pub fn save(&self, profile: &Profile) -> Result<(), CoreError> {
        profile.validate()?;
        fs::create_dir_all(&self.dir)?;
        let path = self.file_for(profile.id);
        if path.exists() {
            // Preserve unreadable/corrupted files without overwriting them silently.
            self.load(profile.id, false)?;
        }
        let temp = self
            .dir
            .join(format!("{}.json.{}.tmp", profile.id.simple(), Uuid::new_v4().simple()));
        let bak = {
            let mut os = path.clone().into_os_string();
            os.push(".bak");
            PathBuf::from(os)
        };
        let json = serde_json::to_string_pretty(profile)?;
        let write_res = (|| -> Result<(), CoreError> {
            fs::write(&temp, json)?;
            if path.exists() {
                if bak.exists() {
                    let _ = fs::remove_file(&bak);
                }
                fs::rename(&path, &bak)?;
            }
            fs::rename(&temp, &path)?;
            Ok(())
        })();
        if temp.exists() {
            let _ = fs::remove_file(&temp);
        }
        write_res
    }

    pub fn delete(&self, id: Uuid) {
        let path = self.file_for(id);
        let _ = fs::remove_file(&path);
        let mut os = path.into_os_string();
        os.push(".bak");
        let _ = fs::remove_file(PathBuf::from(os));
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::layout::{Bounds, RetryBudget};
    use crate::viewport::{ViewportFit, ViewportMode};
    use rand::rngs::StdRng;
    use rand::{Rng, SeedableRng};

    #[test]
    fn seven_thousand_geometry_cases() {
        let mut rng = StdRng::seed_from_u64(17);
        for grid in GridSize::PRESETS {
            for _ in 0..1000 {
                let screen = Bounds::new(
                    rng.gen_range(-5000..5000),
                    rng.gen_range(-3000..3000),
                    rng.gen_range(3..8000),
                    rng.gen_range(3..8000),
                );
                let mut area: i64 = 0;
                for s in 0..grid.count() {
                    let tile = grid.tile(screen, s).unwrap();
                    assert!(tile.width > 0 && tile.height > 0);
                    let expected_x = if s % grid.columns == 0 {
                        screen.x
                    } else {
                        let prev = grid.tile(screen, s - 1).unwrap();
                        prev.x + prev.width
                    };
                    assert_eq!(tile.x, expected_x);
                    let expected_y = if s < grid.columns {
                        screen.y
                    } else {
                        let above = grid.tile(screen, s - grid.columns).unwrap();
                        above.y + above.height
                    };
                    assert_eq!(tile.y, expected_y);
                    area += tile.width as i64 * tile.height as i64;
                }
                assert_eq!(area, screen.width as i64 * screen.height as i64);
            }
        }
    }

    #[test]
    fn url_security_policy() {
        for bad in [
            "file:///c:/temp/a",
            "javascript:alert(1)",
            "https://someone@example.com",
            "https://example.com/?%74oken=x",
            "https://example.com/#access_token=x",
            "data:,a",
            " ",
        ] {
            assert!(!Urls::startup(bad), "should reject {bad}");
        }
        assert!(Urls::startup("https://example.com/chart?range=24h"));
    }

    #[test]
    fn viewport_scaling_and_high_fps_floor() {
        let desktop = DesktopViewport::default();
        assert_eq!(desktop.scale(960.0, 540.0), 0.5);
        assert_eq!(desktop.scale(1920.0, 1080.0), 1.0);
        let shrink = DesktopViewport {
            fit: ViewportFit::ShrinkOnly,
            ..desktop
        };
        assert_eq!(shrink.scale(3840.0, 2160.0), 1.0);

        let uhd = DesktopViewport {
            mode: ViewportMode::VirtualDesktop,
            width: 3840,
            height: 2160,
            fit: ViewportFit::Contain,
        };
        assert_eq!(uhd.effective_size(1920.0, 1080.0, false, 100), (3840, 2160));
        assert_eq!(uhd.effective_size(1920.0, 1080.0, true, 100), (1920, 1080));
        assert_eq!(uhd.effective_size(1920.0, 1080.0, true, 75), (1440, 810));
        assert_eq!(uhd.effective_size(1280.0, 720.0, true, 67), (1280, 720));
        assert_eq!(uhd.effective_size(960.0, 540.0, true, 100), (1280, 720));
    }

    #[test]
    fn retry_budget_bounds_and_reset() {
        let mut budget = RetryBudget::new();
        for sec in [5.0, 15.0, 30.0, 60.0, 120.0] {
            let v = budget.next_delay().unwrap().as_secs_f64();
            assert!(v >= sec * 0.8 && v <= sec * 1.2);
        }
        assert!(budget.next_delay().is_none());
        budget.reset();
        assert_eq!(budget.attempts(), 0);
    }

    #[test]
    fn profile_store_roundtrip_legacy_and_corruption() {
        let dir = std::env::temp_dir().join(format!("ddc-rust-test-{}", Uuid::new_v4().simple()));
        let store = ProfileStore::new(&dir);
        let mut p = Profile::default();
        p.panels.push(Panel {
            home: 8,
            startup_url: "https://example.com".to_string(),
            zoom: 0.75,
            viewport: DesktopViewport {
                mode: ViewportMode::VirtualDesktop,
                width: 1536,
                height: 960,
                fit: ViewportFit::ShrinkOnly,
            },
            health_probe_url: "https://example.com/health".to_string(),
            health_probe_interval_seconds: 45,
            ..Default::default()
        });
        p.resize(GridSize::new(3, 3)).unwrap();
        p.validate().unwrap();
        p.resize(GridSize::new(2, 2)).unwrap();
        assert_eq!(p.panels[0].slot, None);
        store.save(&p).unwrap();

        let mut loaded = store.load(p.id, false).unwrap();
        assert_eq!(loaded.panels[0].viewport.width, 1536);
        assert_eq!(loaded.panels[0].viewport.fit, ViewportFit::ShrinkOnly);
        assert_eq!(loaded.panels[0].health_probe_interval_seconds, 45);

        loaded.resize(GridSize::new(3, 3)).unwrap();
        assert_eq!(loaded.panels[0].slot, Some(8));
        store.save(&loaded).unwrap();
        assert_eq!(store.load(p.id, true).unwrap().layout, GridSize::new(2, 2));

        // Legacy profile without viewport or probe fields
        let file = dir.join(format!("{}.json", p.id.simple()));
        let mut node: serde_json::Value =
            serde_json::from_str(&fs::read_to_string(&file).unwrap()).unwrap();
        let panel_obj = node["panels"][0].as_object_mut().unwrap();
        panel_obj.remove("viewport");
        panel_obj.remove("healthProbeUrl");
        panel_obj.remove("healthProbeIntervalSeconds");
        fs::write(&file, serde_json::to_string_pretty(&node).unwrap()).unwrap();
        let legacy = store.load(p.id, false).unwrap();
        assert_eq!(legacy.panels[0].viewport, DesktopViewport::default());
        assert_eq!(legacy.panels[0].health_probe_url, "");
        assert_eq!(legacy.panels[0].health_probe_interval_seconds, 30);

        // Unreadable / unsupported files are preserved
        for bad in ["{", "{\"schemaVersion\":2}", "{}"] {
            fs::write(&file, bad).unwrap();
            assert!(store.save(&loaded).is_err());
            assert_eq!(fs::read_to_string(&file).unwrap(), bad);
        }

        let _ = fs::remove_dir_all(&dir);
    }
}
