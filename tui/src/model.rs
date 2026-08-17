//! Frame decoding and rolling history.
//!
//! Every field is optional. The collector emits JSON `null` for a sensor it could
//! not read, which is deliberately different from a zero reading — the UI must be
//! able to render "—" rather than a confident and wrong `0`.

use std::collections::VecDeque;

use serde::Deserialize;

/// How many samples each history series retains. At the default 1 s cadence this
/// is 10 minutes, comfortably more than the widest terminal can plot.
pub const HISTORY: usize = 600;

/// Mirrors the collector's wire format. Some fields are carried for `--json`
/// consumers and future panels rather than being rendered today.
#[allow(dead_code)]
#[derive(Debug, Clone, Default, Deserialize)]
pub struct GpuAdapter {
    #[serde(default)]
    pub key: String,
    #[serde(default)]
    pub util_3d: f64,
    #[serde(default)]
    pub util_total: f64,
    #[serde(default)]
    pub dedicated_mb: f64,
    #[serde(default)]
    pub shared_mb: f64,
}

#[derive(Debug, Clone, Default, Deserialize)]
pub struct Disk {
    #[serde(default)]
    pub drive: String,
    #[serde(default)]
    pub label: Option<String>,
    #[serde(default)]
    pub total_gb: f64,
    #[serde(default)]
    pub used_gb: f64,
    #[serde(default)]
    pub free_gb: f64,
    #[serde(default)]
    pub pct: f64,
}

/// Mirrors the collector's wire format. Some fields are carried for `--json`
/// consumers and future panels rather than being rendered today.
#[allow(dead_code)]
#[derive(Debug, Clone, Default, Deserialize)]
pub struct Proc {
    #[serde(default)]
    pub pid: i64,
    #[serde(default)]
    pub name: String,
    #[serde(default)]
    pub cpu_pct: f64,
    #[serde(default)]
    pub mem_mb: f64,
}

#[derive(Debug, Clone, Default, Deserialize)]
pub struct Fan {
    #[serde(default)]
    pub name: String,
    #[serde(default)]
    pub rpm: f64,
}

/// An EC thermal zone. The id matches `Sensor_ID` in LENOVO_FAN_TABLE_DATA.
/// Measurement (tools/verify-cpu-sensor.sh) showed zone 4 is the one that tracks
/// the CPU; zone 1 barely moves under load despite the fan table pairing it with
/// fan 1, so zone identity here is established by response, not by that table.
#[derive(Debug, Clone, Default, Deserialize)]
pub struct EcSensor {
    #[serde(default)]
    pub id: i64,
    #[serde(default)]
    pub c: f64,
}

/// Mirrors the collector's wire format. Some fields are carried for `--json`
/// consumers and future panels rather than being rendered today.
#[allow(dead_code)]
#[derive(Debug, Clone, Default, Deserialize)]
pub struct Inventory {
    pub cpu_model: Option<String>,
    pub cpu_cores: Option<i64>,
    pub cpu_threads: Option<i64>,
    pub igpu_name: Option<String>,
    pub igpu_driver: Option<String>,
    pub igpu_vram_total_mb: Option<i64>,
    pub dgpu_name: Option<String>,
    pub dgpu_driver: Option<String>,
    pub dgpu_driver_release: Option<String>,
    pub dgpu_pnp_status: Option<String>,
    pub bios_version: Option<String>,
    pub board_model: Option<String>,
    pub host: Option<String>,
    pub os_name: Option<String>,
    pub ssd_model: Option<String>,
    pub ssd_health: Option<String>,
    pub ram_speed_mhz: Option<i64>,
    #[serde(default)]
    pub drivers: std::collections::BTreeMap<String, String>,
    #[serde(default)]
    pub problem_devices: Vec<String>,
}

/// Mirrors the collector's wire format. Some fields are carried for `--json`
/// consumers and future panels rather than being rendered today.
#[allow(dead_code)]
#[derive(Debug, Clone, Default, Deserialize)]
pub struct Frame {
    #[serde(default)]
    pub t: i64,

    // CPU
    pub cpu_load: Option<f64>,
    #[serde(default)]
    pub cpu_cores: Vec<f64>,
    pub cpu_die_temp_c: Option<f64>,
    pub cpu_skin_temp_c: Option<f64>,
    #[serde(default)]
    pub cpu_temp_source: String,
    pub cpu_package_w: Option<f64>,
    pub cpu_clock_mhz: Option<f64>,

    // memory
    pub ram_total_gb: Option<f64>,
    pub ram_used_gb: Option<f64>,
    pub ram_used_pct: Option<f64>,
    pub commit_total_gb: Option<f64>,
    pub commit_used_gb: Option<f64>,
    pub uptime_sec: Option<i64>,

    // iGPU
    pub igpu_load_pct: Option<f64>,
    pub igpu_load_total_pct: Option<f64>,
    pub igpu_copy_pct: Option<f64>,
    pub igpu_video_pct: Option<f64>,
    pub igpu_vram_used_mb: Option<f64>,
    pub igpu_vram_total_mb: Option<f64>,
    pub igpu_shared_mb: Option<f64>,
    pub igpu_temp_c: Option<f64>,
    pub igpu_power_w: Option<f64>,
    pub igpu_clock_mhz: Option<f64>,
    #[serde(default)]
    pub gpu_adapters: Vec<GpuAdapter>,

    // dGPU
    #[serde(default)]
    pub dgpu_active: bool,
    #[serde(default)]
    pub dgpu_powered_off: bool,
    pub dgpu_temp_c: Option<f64>,
    pub dgpu_util: Option<f64>,
    pub dgpu_mem_util: Option<f64>,
    pub dgpu_power_w: Option<f64>,
    pub dgpu_power_limit_w: Option<f64>,
    pub dgpu_clock_mhz: Option<f64>,
    pub dgpu_mem_clock_mhz: Option<f64>,
    pub dgpu_fan_pct: Option<f64>,
    pub dgpu_pstate: Option<i64>,
    pub dgpu_vram_used_mb: Option<f64>,
    pub dgpu_vram_total_mb: Option<f64>,
    /// GPU die hotspot, distinct from the edge/core temp NVML reports elsewhere.
    /// LHM-only: NVML on this system exposes only the core sensor.
    pub dgpu_hotspot_c: Option<f64>,

    // battery
    pub batt_pct: Option<f64>,
    pub batt_flow_w: Option<f64>,
    pub batt_voltage_v: Option<f64>,
    #[serde(default)]
    pub batt_ac_online: bool,
    #[serde(default)]
    pub batt_charging: bool,
    #[serde(default)]
    pub batt_discharging: bool,
    #[serde(default)]
    pub batt_critical: bool,
    pub batt_seconds_left: Option<i64>,
    pub batt_remaining_mwh: Option<i64>,
    pub batt_full_mwh: Option<i64>,
    pub batt_design_mwh: Option<i64>,
    pub batt_cycles: Option<i64>,
    pub batt_health_pct: Option<f64>,
    pub batt_chemistry: Option<String>,

    // throughput
    pub net_rx_bps: Option<f64>,
    pub net_tx_bps: Option<f64>,
    pub disk_read_bps: Option<f64>,
    pub disk_write_bps: Option<f64>,
    pub disk_active_pct: Option<f64>,

    // Lenovo / platform
    #[serde(default)]
    pub helper_available: bool,
    pub power_mode_raw: Option<i64>,
    pub gpu_mode_raw: Option<i64>,
    pub thermal_mode_raw: Option<i64>,
    pub ssd_temp_c: Option<f64>,
    pub ssd_wear_pct: Option<f64>,
    /// Per-DIMM temperature, hottest of the two sticks. LHM-only.
    pub ram_dimm_temp_c: Option<f64>,
    pub ssd_power_on_hours: Option<i64>,
    #[serde(default)]
    pub lhm_available: bool,
    #[serde(default)]
    pub fans: Vec<Fan>,
    pub fan_min_rpm: Option<f64>,
    pub fan_max_rpm: Option<f64>,
    #[serde(default)]
    pub ec_sensors: Vec<EcSensor>,

    #[serde(default)]
    pub disks: Vec<Disk>,
    #[serde(default)]
    pub top_procs: Vec<Proc>,

    pub inventory: Option<Inventory>,
}

impl Frame {
    /// The temperature to headline for the CPU, plus a label describing where it
    /// came from. Never silently presents the chassis sensor as a die temperature.
    pub fn cpu_temp(&self) -> (Option<f64>, &'static str) {
        if let Some(t) = self.cpu_die_temp_c {
            // The collector already picked the best available source and told us
            // which one it was, so the label is never a guess made here.
            // Labels name the actual source. Only LHM is true die silicon; the EC
            // zone and TZ01 are heatsink-coupled and read below Tctl, so calling
            // either one "CPU temp" without qualification would overstate them.
            let label = match self.cpu_temp_source.as_str() {
                "lhm-tctl" => "Tctl/Tdie",
                "ec-zone4" => "EC zone 4",
                "acpi-tz01" => "TZ01",
                _ => "sensor",
            };
            (Some(t), label)
        } else if let Some(t) = self.cpu_skin_temp_c {
            (Some(t), "TZ01")
        } else {
            (None, "no sensor")
        }
    }

    pub fn power_mode(&self) -> &'static str {
        // Confirmed against Legion Space on this BIOS; 1 = Quiet verified directly.
        match self.power_mode_raw {
            Some(1) => "QUIET",
            Some(2) => "BALANCED",
            Some(3) => "PERFORMANCE",
            Some(0) | Some(255) => "CUSTOM",
            Some(_) => "UNKNOWN",
            None => "—",
        }
    }

    pub fn gpu_mode(&self) -> &'static str {
        // 0/1/2 verified by toggling in Legion Space; 3 inferred from the sequence.
        match self.gpu_mode_raw {
            Some(0) => "Hybrid · iGPU off",
            Some(1) => "Hybrid · iGPU on",
            Some(2) => "Hybrid · iGPU auto",
            Some(3) => "dGPU only",
            Some(_) => "Hybrid · unknown",
            None => "—",
        }
    }

    /// Which EC zone id is currently being shown as the CPU temperature, so the
    /// THERMAL panel does not list the same reading twice.
    pub fn cpu_source_zone(&self) -> Option<i64> {
        match self.cpu_temp_source.as_str() {
            "ec-zone4" => Some(4),
            _ => None,
        }
    }

    /// The firmware's reported fan ceiling, falling back to this chassis's known
    /// maximum so gauges still scale when the fan table is unreadable.
    pub fn fan_max(&self) -> f64 {
        match self.fan_max_rpm {
            Some(v) if v > 0.0 => v,
            _ => 4600.0,
        }
    }

    /// True when the Radeon is disabled outright by the hybrid setting, in which
    /// case its VRAM and load figures are meaningless rather than merely zero.
    pub fn igpu_disabled(&self) -> bool {
        self.gpu_mode_raw == Some(3)
    }
}

/// A fixed-capacity ring of samples, plotted right-aligned so the newest value is
/// always at the right edge regardless of how long the program has been running.
#[derive(Debug, Default, Clone)]
pub struct Series {
    pub data: VecDeque<f64>,
}

impl Series {
    pub fn push(&mut self, v: f64) {
        if self.data.len() == HISTORY {
            self.data.pop_front();
        }
        self.data.push_back(v);
    }

    pub fn push_opt(&mut self, v: Option<f64>) {
        if let Some(v) = v {
            self.push(v);
        }
    }

    #[allow(dead_code)] // kept for --json consumers and future panels
    pub fn last(&self) -> Option<f64> {
        self.data.back().copied()
    }

    #[allow(dead_code)]
    pub fn is_empty(&self) -> bool {
        self.data.is_empty()
    }

    /// The most recent `n` samples as (x, y) pairs for ratatui's Chart widget,
    /// **right-aligned** within a 0..n x-axis.
    ///
    /// Indexing from 0 instead would spread a handful of early samples evenly
    /// across the whole plot, so a freshly started dashboard drew a few lonely
    /// bars stretched edge to edge. Anchoring to the right means history grows
    /// leftward from the newest sample, which also matches the sparklines.
    #[allow(dead_code)]
    pub fn points(&self, n: usize) -> Vec<(f64, f64)> {
        let take = n.min(self.data.len());
        let skip = self.data.len() - take;
        let offset = n.saturating_sub(take);
        self.data
            .iter()
            .skip(skip)
            .enumerate()
            .map(|(i, v)| ((offset + i) as f64, *v))
            .collect()
    }

    #[allow(dead_code)]
    pub fn max_of(&self, n: usize) -> f64 {
        let take = n.min(self.data.len());
        let skip = self.data.len() - take;
        self.data
            .iter()
            .skip(skip)
            .copied()
            .fold(f64::NEG_INFINITY, f64::max)
    }
}

/// All plotted series for the session.
#[derive(Debug, Default, Clone)]
pub struct History {
    pub cpu_load: Series,
    pub cpu_temp: Series,
    pub cpu_power: Series,
    pub ram: Series,
    pub igpu_load: Series,
    pub igpu_vram: Series,
    pub dgpu_load: Series,
    pub dgpu_temp: Series,
    pub net_rx: Series,
    pub net_tx: Series,
    pub disk_read: Series,
    pub disk_write: Series,
    pub batt: Series,
    pub fan1: Series,
    pub fan2: Series,
}

impl History {
    pub fn ingest(&mut self, f: &Frame) {
        self.cpu_load.push_opt(f.cpu_load);
        self.cpu_temp.push_opt(f.cpu_temp().0);
        self.cpu_power.push_opt(f.cpu_package_w);
        self.ram.push_opt(f.ram_used_pct);

        if !f.igpu_disabled() {
            self.igpu_load.push_opt(f.igpu_load_pct);
            if let (Some(u), Some(t)) = (f.igpu_vram_used_mb, f.igpu_vram_total_mb) {
                if t > 0.0 {
                    self.igpu_vram.push(u / t * 100.0);
                }
            }
        }

        if f.dgpu_active {
            self.dgpu_load.push_opt(f.dgpu_util);
            self.dgpu_temp.push_opt(f.dgpu_temp_c);
        }

        self.net_rx.push_opt(f.net_rx_bps);
        self.net_tx.push_opt(f.net_tx_bps);
        self.disk_read.push_opt(f.disk_read_bps);
        self.disk_write.push_opt(f.disk_write_bps);
        self.batt.push_opt(f.batt_pct);

        if let Some(f1) = f.fans.first() {
            self.fan1.push(f1.rpm);
        }
        if let Some(f2) = f.fans.get(1) {
            self.fan2.push(f2.rpm);
        }
    }
}
