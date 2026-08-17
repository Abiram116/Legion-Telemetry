//! Owns the collector subprocess and turns its NDJSON stream into frames.
//!
//! The collector is a Windows executable reached over WSL interop. It is spawned
//! once and streams for the life of the dashboard, so there is no per-frame process
//! cost. A reader thread parses lines and publishes into shared state; the UI thread
//! never blocks on I/O.

use std::io::{BufRead, BufReader};
use std::path::{Path, PathBuf};
use std::process::{Child, ChildStdout, Command, Stdio};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, Mutex};
use std::thread;

use crate::model::{Frame, History, Inventory};

#[derive(Default)]
pub struct Shared {
    pub frame: Mutex<Frame>,
    pub history: Mutex<History>,
    pub inventory: Mutex<Option<Inventory>>,
    /// Bumped on every accepted frame so the UI can skip redundant redraws.
    pub version: AtomicU64,
    pub connected: AtomicBool,
    pub ended: AtomicBool,
    pub decode_errors: AtomicU64,
}

pub struct Collector {
    child: Child,
    pub shared: Arc<Shared>,
}

/// Locate `legion-collector.exe`.
///
/// Checked in order: an explicit override, next to this binary (the installed
/// layout), then the in-repo build output so a `cargo run` during development
/// works without installing anything.
pub fn find_collector(explicit: Option<&str>) -> Option<PathBuf> {
    if let Some(p) = explicit {
        let p = PathBuf::from(p);
        return if p.exists() { Some(p) } else { None };
    }

    let mut candidates: Vec<PathBuf> = Vec::new();
    if let Ok(exe) = std::env::current_exe() {
        if let Some(dir) = exe.parent() {
            // install.sh writes the collector under a content-hashed name to dodge
            // Windows' per-path caching of executables reached over WSL interop, so
            // look for the newest legion-collector-*.exe before the plain name.
            if let Some(hashed) = newest_hashed_collector(dir) {
                candidates.push(hashed);
            }
            candidates.push(dir.join("legion-collector.exe"));
            candidates.push(dir.join("../libexec/legion-collector.exe"));
        }
    }
    // Development layout: <repo>/tui/target/<profile>/legion-stat
    if let Ok(cwd) = std::env::current_dir() {
        candidates.push(cwd.join("collector/bin/legion-collector.exe"));
        candidates.push(cwd.join("../collector/bin/legion-collector.exe"));
    }
    if let Ok(exe) = std::env::current_exe() {
        if let Some(dir) = exe.parent() {
            candidates.push(dir.join("../../../../collector/bin/legion-collector.exe"));
        }
    }

    candidates.into_iter().find(|p| p.exists())
}

/// Newest `legion-collector-<hash>.exe` in `dir`, if any.
fn newest_hashed_collector(dir: &Path) -> Option<PathBuf> {
    let mut best: Option<(std::time::SystemTime, PathBuf)> = None;
    for entry in std::fs::read_dir(dir).ok()?.flatten() {
        let path = entry.path();
        let Some(name) = path.file_name().and_then(|n| n.to_str()) else {
            continue;
        };
        if !name.starts_with("legion-collector-") || !name.ends_with(".exe") {
            continue;
        }
        let Ok(modified) = entry.metadata().and_then(|m| m.modified()) else {
            continue;
        };
        if best.as_ref().is_none_or(|(t, _)| modified > *t) {
            best = Some((modified, path));
        }
    }
    best.map(|(_, p)| p)
}

/// Convert a WSL path to the Windows form the collector's own arguments need.
/// Not required for launching (interop handles that) but kept for diagnostics.
#[allow(dead_code)]
pub fn to_windows_path(p: &Path) -> Option<String> {
    let out = Command::new("wslpath").arg("-w").arg(p).output().ok()?;
    if !out.status.success() {
        return None;
    }
    Some(String::from_utf8_lossy(&out.stdout).trim().to_string())
}

impl Collector {
    pub fn spawn(exe: &Path, interval_ms: u64, no_nvml: bool) -> std::io::Result<Self> {
        let mut cmd = Command::new(exe);
        cmd.arg("--interval-ms")
            .arg(interval_ms.to_string())
            .stdout(Stdio::piped())
            .stderr(Stdio::null())
            .stdin(Stdio::null());
        if no_nvml {
            cmd.arg("--no-nvml");
        }

        let mut child = cmd.spawn()?;
        let stdout = child.stdout.take().expect("stdout was piped");
        let shared = Arc::new(Shared::default());

        {
            let shared = Arc::clone(&shared);
            thread::spawn(move || read_loop(stdout, shared));
        }

        Ok(Collector { child, shared })
    }

    /// Close the pipe first: the collector detects the broken stdout and exits on
    /// its own, which is more reliable than signalling across the WSL boundary.
    pub fn shutdown(&mut self) {
        let _ = self.child.kill();
        let _ = self.child.wait();
    }
}

impl Drop for Collector {
    fn drop(&mut self) {
        self.shutdown();
    }
}

fn read_loop(stdout: ChildStdout, shared: Arc<Shared>) {
    let reader = BufReader::new(stdout);
    for line in reader.lines() {
        let Ok(line) = line else { break };
        let line = line.trim();
        if line.is_empty() {
            continue;
        }
        match serde_json::from_str::<Frame>(line) {
            Ok(frame) => {
                if let Some(inv) = frame.inventory.clone() {
                    *shared.inventory.lock().unwrap() = Some(inv);
                }
                shared.history.lock().unwrap().ingest(&frame);
                *shared.frame.lock().unwrap() = frame;
                shared.connected.store(true, Ordering::Relaxed);
                shared.version.fetch_add(1, Ordering::Relaxed);
            }
            Err(_) => {
                shared.decode_errors.fetch_add(1, Ordering::Relaxed);
            }
        }
    }
    shared.ended.store(true, Ordering::Relaxed);
}
