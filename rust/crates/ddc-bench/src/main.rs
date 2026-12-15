use std::io::{Read, Write};
use std::net::TcpListener;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Arc;
use std::time::{Duration, Instant};

use ddc_core::{Bounds, DesktopViewport, GridSize, Panel, Profile, Urls, ViewportMode};
use ddc_win32::displays::{enable_per_monitor_v2_dpi, read_displays};
use ddc_win32::telemetry::TelemetrySampler;
use ddc_win32::wall::NativeWall;
use ddc_win32::webview::{init_com_sta, pump_for, pump_until, WebViewEnv};
use serde::{Deserialize, Serialize};
use uuid::Uuid;

// Identical Dynatrace-sim 12-animated-canvas-chart dashboard used in the C# v1.0.0 benchmark.
const DASHBOARD_HTML: &str = r#"<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8" />
<title>Observability Stress Dashboard</title>
<style>
  * { box-sizing: border-box; margin: 0; padding: 0; }
  body { background: #0c0e14; color: #e5e7eb; font: 12px/1.3 system-ui, sans-serif; overflow: hidden; height: 100vh; display: flex; flex-direction: column; padding: 10px; gap: 8px; }
  header { display: flex; justify-content: space-between; align-items: center; padding: 6px 10px; background: #141824; border: 1px solid #242a3d; border-radius: 6px; }
  .badge { padding: 2px 8px; border-radius: 99px; background: #163022; color: #4ade80; font-weight: 600; animation: pulse 1.2s ease-in-out infinite; }
  @keyframes pulse { 0%,100% { opacity: 1; transform: scale(1); } 50% { opacity: 0.65; transform: scale(1.03); } }
  @media (prefers-reduced-motion: reduce) {
    .badge, .card { animation: none !important; transition: none !important; }
  }
  .kpis { display: grid; grid-template-columns: repeat(6, 1fr); gap: 6px; }
  .kpi { background: #141824; border: 1px solid #23293a; border-radius: 6px; padding: 6px 8px; }
  .kpi b { font-size: 16px; display: block; margin-top: 2px; color: #60a5fa; }
  .grid { flex: 1; display: grid; grid-template-columns: repeat(4, 1fr); grid-template-rows: repeat(3, 1fr); gap: 8px; min-height: 0; }
  .card { background: #121621; border: 1px solid #23293a; border-radius: 6px; padding: 6px; display: flex; flex-direction: column; transition: border-color 0.25s ease; min-height: 0; }
  .card h4 { font-size: 11px; color: #94a3b8; margin-bottom: 4px; display: flex; justify-content: space-between; }
  canvas { width: 100%; height: 100%; flex: 1; display: block; }
</style>
</head>
<body>
<header>
  <div><strong id="title">Dynatrace-Sim Panel</strong> · <span id="vp"></span></div>
  <div class="badge" id="status">LIVE · 60Hz</div>
</header>
<div class="kpis" id="kpis"></div>
<div class="grid" id="grid"></div>
<script>
const reducedMotion = () => window.matchMedia('(prefers-reduced-motion: reduce)').matches;
const params = new URLSearchParams(location.search);
document.getElementById('title').textContent = 'Observability Wall · Panel ' + (params.get('p') || '1');

const kpis = document.getElementById('kpis');
const kpiEls = [];
for (let i = 0; i < 6; i++) {
  const d = document.createElement('div');
  d.className = 'kpi';
  d.innerHTML = '<span>Service Metric ' + (i+1) + '</span><b>0.0 ms</b>';
  kpis.appendChild(d);
  kpiEls.push(d.querySelector('b'));
}

const grid = document.getElementById('grid');
const charts = [];
const colors = ['#38bdf8', '#a78bfa', '#34d399', '#fbbf24'];
for (let i = 0; i < 12; i++) {
  const c = document.createElement('div');
  c.className = 'card';
  c.innerHTML = '<h4><span>Cluster Host-' + (i+1) + ' CPU / Latency</span><span class="val">--</span></h4><canvas></canvas>';
  grid.appendChild(c);
  const canvas = c.querySelector('canvas');
  const ctx = canvas.getContext('2d', { alpha: false });
  const series = [0,1,2,3].map(() => Array.from({length: 90}, (_, j) => 30 + Math.sin(j*0.2 + i)*20 + Math.random()*15));
  charts.push({ canvas, ctx, series, val: c.querySelector('.val'), idx: i });
}

let frameTimes = [];
let lastTs = performance.now();
let phase = 0;
let domTick = 0;

window.__benchReset = () => {
  frameTimes = [];
  lastTs = performance.now();
  return 'ok';
};

window.__benchRead = () => {
  const n = frameTimes.length;
  if (n === 0) return JSON.stringify({ frames: 0, avgFps: 0, low1Fps: 0, p95Ms: 0, dropped: 0, w: window.innerWidth, h: window.innerHeight, rm: reducedMotion() });
  const sum = frameTimes.reduce((a, b) => a + b, 0);
  const avgMs = sum / n;
  const sorted = frameTimes.slice().sort((a, b) => a - b);
  const p95Ms = sorted[Math.min(n - 1, Math.floor(n * 0.95))];
  const p99Ms = sorted[Math.min(n - 1, Math.floor(n * 0.99))];
  const dropped = frameTimes.filter(dt => dt > 25).length;
  return JSON.stringify({
    frames: n,
    avgFps: +(1000 / avgMs).toFixed(1),
    low1Fps: +(1000 / Math.max(1, p99Ms)).toFixed(1),
    p95Ms: +p95Ms.toFixed(1),
    dropped,
    w: window.innerWidth,
    h: window.innerHeight,
    rm: reducedMotion()
  });
};

function render(now) {
  const dt = now - lastTs;
  lastTs = now;
  if (dt > 0 && dt < 2000) frameTimes.push(dt);
  phase += 0.08;
  const rm = reducedMotion();

  const shouldPaintCharts = !rm || (domTick % 3 === 0);
  if (shouldPaintCharts) {
    for (let c of charts) {
      const rect = c.canvas.getBoundingClientRect();
      const cw = Math.max(64, Math.floor(rect.width));
      const ch = Math.max(40, Math.floor(rect.height));
      if (c.canvas.width !== cw || c.canvas.height !== ch) {
        c.canvas.width = cw;
        c.canvas.height = ch;
      }
      const ctx = c.ctx;
      ctx.fillStyle = '#0f131d';
      ctx.fillRect(0, 0, cw, ch);

      ctx.strokeStyle = '#1e2638';
      ctx.lineWidth = 1;
      ctx.beginPath();
      for (let g = 1; g < 4; g++) {
        const y = (ch * g) / 4;
        ctx.moveTo(0, y); ctx.lineTo(cw, y);
      }
      ctx.stroke();

      for (let s = 0; s < 4; s++) {
        const arr = c.series[s];
        arr.shift();
        arr.push(40 + Math.sin(phase + s * 1.1 + c.idx) * 28 + Math.cos(phase * 0.5 + s) * 14);
        ctx.strokeStyle = colors[s];
        ctx.lineWidth = 1.5;
        ctx.beginPath();
        for (let x = 0; x < arr.length; x++) {
          const px = (x / (arr.length - 1)) * cw;
          const py = ch - (arr[x] / 100) * (ch - 6) - 3;
          if (x === 0) ctx.moveTo(px, py); else ctx.lineTo(px, py);
        }
        ctx.stroke();
      }
    }
  }

  domTick++;
  if (domTick % 20 === 0) {
    document.getElementById('vp').textContent = window.innerWidth + 'x' + window.innerHeight + (rm ? ' · reduced-motion' : '');
    for (let i = 0; i < kpiEls.length; i++) {
      kpiEls[i].textContent = (12 + Math.abs(Math.sin(phase + i)) * 85).toFixed(1) + ' ms';
    }
  }
  requestAnimationFrame(render);
}
requestAnimationFrame(render);
</script>
</body>
</html>
"#;

#[derive(Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct PanelMetrics {
    frames: u32,
    avg_fps: f64,
    low1_fps: f64,
    p95_ms: f64,
    dropped: u32,
    w: i32,
    h: i32,
    rm: bool,
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
struct ScenarioResult {
    name: String,
    effective_viewport: String,
    avg_fps: f64,
    low1_fps: f64,
    p95_ms: f64,
    host_cpu_pct: f64,
    host_ram_mb: f64,
    host_private_mb: f64,
    wv2_cpu_pct: f64,
    wv2_ram_mb: f64,
    wv2_procs: usize,
    reduced_motion: bool,
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
struct MicroResult {
    tile_100k_ms: f64,
    viewport_100k_ms: f64,
    url_policy_100k_ms: f64,
    profile_validate_50k_ms: f64,
    profile_serde_10k_ms: f64,
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
struct FullReport {
    engine: &'static str,
    target_display: String,
    micro: MicroResult,
    scenarios: Vec<ScenarioResult>,
}

fn run_micro() -> MicroResult {
    let screen = Bounds::new(0, 0, 3840, 2160);
    let t0 = Instant::now();
    let mut acc: i64 = 0;
    for i in 0..100_000 {
        let g = GridSize::PRESETS[i % 7];
        let b = g.tile(screen, (i as i32) % g.count()).unwrap();
        acc = acc.wrapping_add(b.width as i64 + b.height as i64);
    }
    let tile_100k_ms = t0.elapsed().as_secs_f64() * 1000.0;

    let vp = DesktopViewport {
        mode: ViewportMode::VirtualDesktop,
        width: 3840,
        height: 2160,
        ..Default::default()
    };
    let t1 = Instant::now();
    for i in 0..100_000 {
        let (w, h) = vp.effective_size(1920.0, 1080.0, true, 50 + (i % 51));
        acc = acc.wrapping_add(w as i64 + h as i64);
    }
    let viewport_100k_ms = t1.elapsed().as_secs_f64() * 1000.0;

    let t2 = Instant::now();
    for _ in 0..100_000 {
        if Urls::startup("https://monitoring.example.com/dash/cluster?range=24h&env=prod") {
            acc = acc.wrapping_add(1);
        }
    }
    let url_policy_100k_ms = t2.elapsed().as_secs_f64() * 1000.0;

    let mut profile = Profile {
        name: "Bench Wall".into(),
        performance_mode: true,
        render_scale_percent: 75,
        layout: GridSize::new(2, 2),
        ..Default::default()
    };
    for i in 0..4 {
        profile.panels.push(Panel {
            home: i,
            slot: Some(i),
            name: format!("Panel {}", i + 1),
            startup_url: format!("https://monitoring.example.com/panel/{}", i + 1),
            ..Default::default()
        });
    }

    let t3 = Instant::now();
    for _ in 0..50_000 {
        profile.validate().unwrap();
        acc = acc.wrapping_add(1);
    }
    let profile_validate_50k_ms = t3.elapsed().as_secs_f64() * 1000.0;

    let t4 = Instant::now();
    for _ in 0..10_000 {
        let json = serde_json::to_string(&profile).unwrap();
        let back: Profile = serde_json::from_str(&json).unwrap();
        acc = acc.wrapping_add(back.panels.len() as i64);
    }
    let profile_serde_10k_ms = t4.elapsed().as_secs_f64() * 1000.0;

    std::hint::black_box(acc);
    MicroResult {
        tile_100k_ms: (tile_100k_ms * 100.0).round() / 100.0,
        viewport_100k_ms: (viewport_100k_ms * 100.0).round() / 100.0,
        url_policy_100k_ms: (url_policy_100k_ms * 100.0).round() / 100.0,
        profile_validate_50k_ms: (profile_validate_50k_ms * 100.0).round() / 100.0,
        profile_serde_10k_ms: (profile_serde_10k_ms * 100.0).round() / 100.0,
    }
}

fn start_local_server() -> (u16, Arc<AtomicBool>) {
    let listener = TcpListener::bind("127.0.0.1:0").expect("bind loopback");
    let port = listener.local_addr().unwrap().port();
    listener.set_nonblocking(true).ok();
    let stop = Arc::new(AtomicBool::new(false));
    let stop_c = stop.clone();
    std::thread::spawn(move || {
        let header = format!(
            "HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {}\r\nConnection: close\r\n\r\n",
            DASHBOARD_HTML.len()
        );
        let mut resp = Vec::with_capacity(header.len() + DASHBOARD_HTML.len());
        resp.extend_from_slice(header.as_bytes());
        resp.extend_from_slice(DASHBOARD_HTML.as_bytes());
        while !stop_c.load(Ordering::Relaxed) {
            match listener.accept() {
                Ok((mut stream, _)) => {
                    let _ = stream.set_nonblocking(false);
                    let mut buf = [0u8; 4096];
                    let _ = stream.set_read_timeout(Some(Duration::from_millis(500)));
                    let _ = stream.read(&mut buf);
                    let _ = stream.write_all(&resp);
                    let _ = stream.flush();
                    let _ = stream.shutdown(std::net::Shutdown::Write);
                }
                Err(ref e) if e.kind() == std::io::ErrorKind::WouldBlock => {
                    std::thread::sleep(Duration::from_millis(5));
                }
                Err(_) => break,
            }
        }
    });
    (port, stop)
}

fn parse_metrics(raw: &str) -> Option<PanelMetrics> {
    // WebView2 ExecuteScript returns a JSON-encoded string literal (double-encoded)
    let inner: String = serde_json::from_str(raw).ok()?;
    serde_json::from_str(&inner).ok()
}

fn main() {
    enable_per_monitor_v2_dpi();
    init_com_sta();

    let args: Vec<String> = std::env::args().collect();
    let out_path = args
        .windows(2)
        .find(|w| w[0] == "--out")
        .map(|w| w[1].clone());
    let micro_only = args.iter().any(|a| a == "--micro");

    let micro = run_micro();
    println!("MICRO: {}", serde_json::to_string(&micro).unwrap());
    if micro_only {
        return;
    }

    let displays = read_displays();
    let target = displays
        .iter()
        .find(|d| !d.primary && d.unique)
        .or_else(|| displays.iter().find(|d| d.primary))
        .expect("no display detected")
        .clone();
    let target_desc = format!(
        "{} ({}x{}@{}DPI, primary={})",
        target.name, target.area.width, target.area.height, target.dpi, target.primary
    );
    println!("TARGET DISPLAY: {target_desc}");

    let (port, stop_srv) = start_local_server();
    let temp_dir = std::env::temp_dir().join(format!("ddc-rust-bench-{}", Uuid::new_v4().simple()));
    let env = WebViewEnv::create(&temp_dir, None).expect("create WebView2 env");

    let mut profile = Profile {
        name: "Rust Bench".into(),
        layout: GridSize::new(2, 2),
        performance_mode: false,
        render_scale_percent: 100,
        panels: (0..4)
            .map(|i| Panel {
                home: i,
                slot: Some(i),
                name: format!("Dynatrace {}", i + 1),
                startup_url: format!("http://127.0.0.1:{port}/?p={}", i + 1),
                viewport: DesktopViewport {
                    mode: ViewportMode::VirtualDesktop,
                    width: 3840,
                    height: 2160,
                    ..Default::default()
                },
                ..Default::default()
            })
            .collect(),
        ..Default::default()
    };

    let mut wall = NativeWall::present(target.clone(), env).expect("present NativeWall");
    wall.sync(&profile).expect("initial sync");

    let t_load = Instant::now();
    pump_until(Duration::from_secs(30), || {
        (0..4).all(|i| wall.tile_at(i).is_some_and(|t| t.is_loaded()))
    });
    println!("Initial 4 panels loaded in {:.2}s", t_load.elapsed().as_secs_f64());

    let mut sampler = TelemetrySampler::new_for_current();
    let mut scenarios = Vec::new();

    type ScenarioSpec<'a> = (&'a str, bool, i32, Option<i32>, i32, i32, GridSize);
    let plan: Vec<ScenarioSpec<'_>> = vec![
        ("1. 2x2 Standard 4x4K", false, 100, None, 3840, 2160, GridSize::new(2, 2)),
        ("2. 2x2 High-FPS 4x4K (100%)", true, 100, None, 3840, 2160, GridSize::new(2, 2)),
        ("3. 2x2 Standard 1080p", false, 100, None, 1920, 1080, GridSize::new(2, 2)),
        ("4. 2x2 High-FPS 1080p (100%)", true, 100, None, 1920, 1080, GridSize::new(2, 2)),
        ("5. 2x2 High-FPS 1080p (75% Smooth)", true, 75, None, 1920, 1080, GridSize::new(2, 2)),
        ("6. 2x2 Focus 1-of-4 (75%)", true, 75, Some(0), 1920, 1080, GridSize::new(2, 2)),
        ("7. 3x3 9-Panel High-FPS (75%)", true, 75, None, 1920, 1080, GridSize::new(3, 3)),
    ];

    for (name, perf, scale, focus, vp_w, vp_h, grid) in plan {
        if profile.layout != grid {
            profile.resize(grid).unwrap();
            for i in 0..grid.count() {
                if !profile.panels.iter().any(|p| p.slot == Some(i)) {
                    profile.panels.push(Panel {
                        home: i,
                        slot: Some(i),
                        name: format!("Dynatrace {}", i + 1),
                        startup_url: format!("http://127.0.0.1:{port}/?p={}", i + 1),
                        viewport: DesktopViewport {
                            mode: ViewportMode::VirtualDesktop,
                            width: vp_w,
                            height: vp_h,
                            ..Default::default()
                        },
                        ..Default::default()
                    });
                }
            }
        }
        for p in &mut profile.panels {
            p.viewport.width = vp_w;
            p.viewport.height = vp_h;
        }
        profile.performance_mode = perf;
        profile.render_scale_percent = scale;

        wall.sync(&profile).unwrap();
        wall.focus_panel(focus, &profile).unwrap();

        // Wait for all active tiles to finish loading
        let slot_count = grid.count();
        pump_until(Duration::from_secs(25), || {
            (0..slot_count).all(|i| {
                focus.is_some_and(|f| f != i) || wall.tile_at(i).is_some_and(|t| t.is_loaded())
            })
        });

        // 3.5s warmup
        pump_for(Duration::from_millis(3500));

        // Reset JS frame counters
        let active_slots: Vec<i32> = match focus {
            Some(f) => vec![f],
            None => (0..slot_count).collect(),
        };
        for &s in &active_slots {
            if let Some(t) = wall.tile_at(s) {
                let _ = t.eval_js("window.__benchReset()", Duration::from_secs(3));
            }
        }
        let _ = sampler.sample(); // baseline CPU counters

        // 7s measurement window
        pump_for(Duration::from_secs(7));
        let tel = sampler.sample();

        let mut samples = Vec::new();
        for &s in &active_slots {
            if let Some(t) = wall.tile_at(s) {
                if let Ok(raw) = t.eval_js("window.__benchRead()", Duration::from_secs(3)) {
                    if let Some(m) = parse_metrics(&raw) {
                        samples.push(m);
                    }
                }
            }
        }

        let avg_fps = if samples.is_empty() {
            0.0
        } else {
            samples.iter().map(|m| m.avg_fps).sum::<f64>() / samples.len() as f64
        };
        let low1_fps = samples
            .iter()
            .map(|m| m.low1_fps)
            .fold(f64::INFINITY, f64::min);
        let low1_fps = if low1_fps.is_finite() { low1_fps } else { 0.0 };
        let p95_ms = samples.iter().map(|m| m.p95_ms).fold(0.0_f64, f64::max);
        let vp_str = samples
            .first()
            .map(|m| format!("{}x{}", m.w, m.h))
            .unwrap_or_else(|| "0x0".into());
        let rm = samples.first().map(|m| m.rm).unwrap_or(false);

        let res = ScenarioResult {
            name: name.to_string(),
            effective_viewport: vp_str,
            avg_fps: (avg_fps * 10.0).round() / 10.0,
            low1_fps: (low1_fps * 10.0).round() / 10.0,
            p95_ms: (p95_ms * 10.0).round() / 10.0,
            host_cpu_pct: tel.host_cpu_pct,
            host_ram_mb: tel.host_ram_mb,
            host_private_mb: tel.host_private_mb,
            wv2_cpu_pct: tel.wv2_cpu_pct,
            wv2_ram_mb: tel.wv2_ram_mb,
            wv2_procs: tel.wv2_procs,
            reduced_motion: rm,
        };
        println!(
            "{:<35} | {:>9} | {:>5.1} FPS | 1%L {:>4.1} | p95 {:>5.1}ms | Host {:>4.2}% / {:>5.1}MB | WV2 {:>4.1}% / {:>6.1}MB ({}p)",
            res.name,
            res.effective_viewport,
            res.avg_fps,
            res.low1_fps,
            res.p95_ms,
            res.host_cpu_pct,
            res.host_ram_mb,
            res.wv2_cpu_pct,
            res.wv2_ram_mb,
            res.wv2_procs,
        );
        scenarios.push(res);
    }

    wall.close();
    stop_srv.store(true, Ordering::Relaxed);
    let _ = std::fs::remove_dir_all(&temp_dir);

    let report = FullReport {
        engine: "Rust v2.0.0 (native Win32 + WebView2 COM)",
        target_display: target_desc,
        micro,
        scenarios,
    };
    let json = serde_json::to_string_pretty(&report).unwrap();
    if let Some(p) = out_path {
        let _ = std::fs::write(&p, &json);
        println!("Saved Rust benchmark report -> {p}");
    }
}
