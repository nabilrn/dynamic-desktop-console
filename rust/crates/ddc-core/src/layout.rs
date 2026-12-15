use std::fmt;
use std::time::Duration;

use rand::Rng;
use serde::{Deserialize, Serialize};

use crate::profiles::CoreError;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Bounds {
    pub x: i32,
    pub y: i32,
    pub width: i32,
    pub height: i32,
}

impl Bounds {
    pub const fn new(x: i32, y: i32, width: i32, height: i32) -> Self {
        Self {
            x,
            y,
            width,
            height,
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct GridSize {
    pub columns: i32,
    pub rows: i32,
}

impl GridSize {
    pub const PRESETS: [GridSize; 7] = [
        GridSize {
            columns: 1,
            rows: 1,
        },
        GridSize {
            columns: 2,
            rows: 1,
        },
        GridSize {
            columns: 1,
            rows: 2,
        },
        GridSize {
            columns: 2,
            rows: 2,
        },
        GridSize {
            columns: 3,
            rows: 2,
        },
        GridSize {
            columns: 2,
            rows: 3,
        },
        GridSize {
            columns: 3,
            rows: 3,
        },
    ];

    pub const fn new(columns: i32, rows: i32) -> Self {
        Self { columns, rows }
    }

    pub const fn count(self) -> i32 {
        self.columns * self.rows
    }

    pub fn is_preset(self) -> bool {
        Self::PRESETS.contains(&self)
    }

    /// Exact seam-free integer partition of `screen` into `columns × rows` physical-pixel tiles.
    pub fn tile(self, screen: Bounds, slot: i32) -> Result<Bounds, CoreError> {
        if !self.is_preset()
            || slot < 0
            || slot >= self.count()
            || screen.width < self.columns
            || screen.height < self.rows
        {
            return Err(CoreError::InvalidSlot {
                slot,
                columns: self.columns,
                rows: self.rows,
            });
        }
        let col = slot % self.columns;
        let row = slot / self.columns;
        let edge = |i: i32, extent: i32, count: i32| -> i32 {
            ((i as i64) * (extent as i64) / (count as i64)) as i32
        };
        let x = edge(col, screen.width, self.columns);
        let y = edge(row, screen.height, self.rows);
        Ok(Bounds {
            x: screen.x + x,
            y: screen.y + y,
            width: edge(col + 1, screen.width, self.columns) - x,
            height: edge(row + 1, screen.height, self.rows) - y,
        })
    }

    pub fn suggest(bounds: Bounds, inches: Option<f64>) -> Self {
        if inches.is_some_and(|v| v >= 80.0) && bounds.width >= 3840 && bounds.height >= 2160 {
            Self::new(3, 3)
        } else {
            Self::new(2, 2)
        }
    }
}

impl Default for GridSize {
    fn default() -> Self {
        Self::new(2, 2)
    }
}

impl fmt::Display for GridSize {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "{} × {}", self.columns, self.rows)
    }
}

#[derive(Debug, Default, Clone)]
pub struct RetryBudget {
    attempts: usize,
}

impl RetryBudget {
    const SECONDS: [u64; 5] = [5, 15, 30, 60, 120];

    pub const fn new() -> Self {
        Self { attempts: 0 }
    }

    pub const fn attempts(&self) -> usize {
        self.attempts
    }

    pub fn next_delay(&mut self) -> Option<Duration> {
        if self.attempts >= Self::SECONDS.len() {
            return None;
        }
        let base = Self::SECONDS[self.attempts] as f64;
        self.attempts += 1;
        let jitter: f64 = rand::thread_rng().gen_range(0.8..=1.2);
        Some(Duration::from_secs_f64(base * jitter))
    }

    pub fn reset(&mut self) {
        self.attempts = 0;
    }
}
