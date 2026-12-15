use std::collections::HashMap;
use std::mem::{size_of, zeroed};
use std::time::Instant;

use serde::{Deserialize, Serialize};
use windows::Win32::Foundation::{CloseHandle, FILETIME};
use windows::Win32::System::Diagnostics::ToolHelp::{
    CreateToolhelp32Snapshot, Process32FirstW, Process32NextW, PROCESSENTRY32W, TH32CS_SNAPPROCESS,
};
use windows::Win32::System::ProcessStatus::{
    K32GetProcessMemoryInfo, PROCESS_MEMORY_COUNTERS_EX,
};
use windows::Win32::System::Threading::{
    GetCurrentProcessId, GetProcessTimes, OpenProcess, PROCESS_QUERY_LIMITED_INFORMATION,
    PROCESS_VM_READ,
};

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TelemetrySnapshot {
    pub host_ram_mb: f64,
    pub host_private_mb: f64,
    pub host_cpu_pct: f64,
    pub wv2_procs: usize,
    pub wv2_ram_mb: f64,
    pub wv2_cpu_pct: f64,
}

#[derive(Debug, Clone, Copy)]
struct ProcTimes {
    cpu_100ns: u64,
    ram_bytes: u64,
    private_bytes: u64,
}

fn filetime_to_u64(ft: FILETIME) -> u64 {
    ((ft.dwHighDateTime as u64) << 32) | (ft.dwLowDateTime as u64)
}

fn read_proc_times(pid: u32) -> Option<ProcTimes> {
    unsafe {
        let handle = OpenProcess(
            PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_VM_READ,
            false,
            pid,
        )
        .ok()?;
        let mut creation = FILETIME::default();
        let mut exit = FILETIME::default();
        let mut kernel = FILETIME::default();
        let mut user = FILETIME::default();
        let ok_t = GetProcessTimes(handle, &mut creation, &mut exit, &mut kernel, &mut user).is_ok();
        let mut mem: PROCESS_MEMORY_COUNTERS_EX = zeroed();
        mem.cb = size_of::<PROCESS_MEMORY_COUNTERS_EX>() as u32;
        let ok_m = K32GetProcessMemoryInfo(
            handle,
            (&mut mem as *mut PROCESS_MEMORY_COUNTERS_EX).cast(),
            mem.cb,
        )
        .as_bool();
        let _ = CloseHandle(handle);
        if !ok_t || !ok_m {
            return None;
        }
        Some(ProcTimes {
            cpu_100ns: filetime_to_u64(kernel) + filetime_to_u64(user),
            ram_bytes: mem.WorkingSetSize as u64,
            private_bytes: mem.PrivateUsage as u64,
        })
    }
}

fn snapshot_tree(root_pid: u32) -> (Option<ProcTimes>, HashMap<u32, ProcTimes>) {
    let mut children_map: HashMap<u32, Vec<(u32, String)>> = HashMap::new();
    let mut wv2_all = Vec::new();
    unsafe {
        let Ok(snap) = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0) else {
            return (read_proc_times(root_pid), HashMap::new());
        };
        let mut entry: PROCESSENTRY32W = zeroed();
        entry.dwSize = size_of::<PROCESSENTRY32W>() as u32;
        if Process32FirstW(snap, &mut entry).is_ok() {
            loop {
                let end = entry
                    .szExeFile
                    .iter()
                    .position(|&c| c == 0)
                    .unwrap_or(entry.szExeFile.len());
                let name = String::from_utf16_lossy(&entry.szExeFile[..end]).to_ascii_lowercase();
                children_map
                    .entry(entry.th32ParentProcessID)
                    .or_default()
                    .push((entry.th32ProcessID, name.clone()));
                if name == "msedgewebview2.exe" {
                    wv2_all.push(entry.th32ProcessID);
                }
                if Process32NextW(snap, &mut entry).is_err() {
                    break;
                }
            }
        }
        let _ = CloseHandle(snap);
    }

    // Walk process tree rooted at root_pid to isolate our own WebView2 processes
    let mut stack = vec![root_pid];
    let mut ours = Vec::new();
    while let Some(pid) = stack.pop() {
        if let Some(kids) = children_map.get(&pid) {
            for (kid, name) in kids {
                stack.push(*kid);
                if name == "msedgewebview2.exe" {
                    ours.push(*kid);
                }
            }
        }
    }
    if ours.is_empty() {
        // Fallback if WebView2 browser broker reparented
        ours = wv2_all;
    }

    let host = read_proc_times(root_pid);
    let mut wv2 = HashMap::with_capacity(ours.len());
    for pid in ours {
        if let Some(pt) = read_proc_times(pid) {
            wv2.insert(pid, pt);
        }
    }
    (host, wv2)
}

pub struct TelemetrySampler {
    root_pid: u32,
    logical_cpus: f64,
    last_time: Instant,
    last_host_cpu: u64,
    last_wv2_cpu: HashMap<u32, u64>,
}

impl TelemetrySampler {
    pub fn new_for_current() -> Self {
        let pid = unsafe { GetCurrentProcessId() };
        Self::new(pid)
    }

    pub fn new(root_pid: u32) -> Self {
        let logical_cpus = std::thread::available_parallelism()
            .map(|n| n.get() as f64)
            .unwrap_or(4.0);
        let (host, wv2) = snapshot_tree(root_pid);
        Self {
            root_pid,
            logical_cpus,
            last_time: Instant::now(),
            last_host_cpu: host.map(|h| h.cpu_100ns).unwrap_or(0),
            last_wv2_cpu: wv2.into_iter().map(|(k, v)| (k, v.cpu_100ns)).collect(),
        }
    }

    pub fn sample(&mut self) -> TelemetrySnapshot {
        let now = Instant::now();
        let elapsed_100ns = (now.duration_since(self.last_time).as_secs_f64() * 10_000_000.0).max(1.0);
        let (host, wv2) = snapshot_tree(self.root_pid);

        let (host_ram_mb, host_private_mb, host_cpu_pct) = if let Some(h) = host {
            let delta = h.cpu_100ns.saturating_sub(self.last_host_cpu) as f64;
            self.last_host_cpu = h.cpu_100ns;
            (
                (h.ram_bytes as f64) / (1024.0 * 1024.0),
                (h.private_bytes as f64) / (1024.0 * 1024.0),
                (delta / (elapsed_100ns * self.logical_cpus)) * 100.0,
            )
        } else {
            (0.0, 0.0, 0.0)
        };

        let mut wv2_ram_bytes = 0u64;
        let mut wv2_delta_100ns = 0u64;
        let mut next_map = HashMap::with_capacity(wv2.len());
        for (pid, pt) in &wv2 {
            wv2_ram_bytes += pt.ram_bytes;
            if let Some(&prev) = self.last_wv2_cpu.get(pid) {
                wv2_delta_100ns += pt.cpu_100ns.saturating_sub(prev);
            }
            next_map.insert(*pid, pt.cpu_100ns);
        }
        self.last_wv2_cpu = next_map;
        self.last_time = now;

        TelemetrySnapshot {
            host_ram_mb: (host_ram_mb * 10.0).round() / 10.0,
            host_private_mb: (host_private_mb * 10.0).round() / 10.0,
            host_cpu_pct: (host_cpu_pct * 100.0).round() / 100.0,
            wv2_procs: wv2.len(),
            wv2_ram_mb: ((wv2_ram_bytes as f64 / (1024.0 * 1024.0)) * 10.0).round() / 10.0,
            wv2_cpu_pct: (((wv2_delta_100ns as f64) / (elapsed_100ns * self.logical_cpus)) * 100.0 * 100.0).round() / 100.0,
        }
    }
}
