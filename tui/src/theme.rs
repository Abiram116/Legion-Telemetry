//! Palette and value→colour scales.
//!
//! The original Python dashboard ran every chart through one `temp_attr()` helper,
//! so a RAM bar at 69% and a VRAM bar at 86% were painted with *temperature*
//! thresholds and rendered alarming red while nothing was actually wrong. Colour
//! here is always chosen by a scale that matches the quantity being shown:
//! temperatures use thermal limits, utilisation uses saturation, charge inverts,
//! and free space has its own thresholds. Getting this wrong is not cosmetic — it
//! makes the dashboard lie about whether the machine is in trouble.

use ratatui::style::{Color, Modifier, Style};

// Base palette. Deliberately desaturated backgrounds with vivid accents so the
// severity colours below are the brightest things on screen and read as signal.
pub const FG: Color = Color::Rgb(0xE6, 0xE8, 0xF0);
/// Dark ink for text set *on* an accent-coloured chip.
pub const INK: Color = Color::Rgb(0x0B, 0x0D, 0x14);
/// Banner fill for the header strip.
pub const BANNER: Color = Color::Rgb(0x18, 0x1C, 0x2A);
/// Unfilled gauge channel. Deliberately much darker than FAINT: at FAINT the
/// empty half of every bar read as a second filled bar, which made the COMPUTE
/// panel look like a wall of blocks instead of a set of readings.
pub const TRACK: Color = Color::Rgb(0x23, 0x27, 0x36);
pub const DIM: Color = Color::Rgb(0x6B, 0x72, 0x8A);
pub const FAINT: Color = Color::Rgb(0x3A, 0x3F, 0x52);

pub const CYAN: Color = Color::Rgb(0x22, 0xD3, 0xEE);
pub const MAGENTA: Color = Color::Rgb(0xE8, 0x79, 0xF9);
pub const VIOLET: Color = Color::Rgb(0xA7, 0x8B, 0xFA);
pub const AMBER: Color = Color::Rgb(0xFB, 0xBF, 0x24);
pub const GREEN: Color = Color::Rgb(0x34, 0xD3, 0x99);
pub const BLUE: Color = Color::Rgb(0x60, 0xA5, 0xFA);
pub const ORANGE: Color = Color::Rgb(0xFB, 0x92, 0x3C);
pub const RED: Color = Color::Rgb(0xF8, 0x71, 0x71);
pub const TEAL: Color = Color::Rgb(0x2D, 0xD4, 0xBF);

/// Severity ladder shared by every scale, so "yellow" means the same urgency
/// whether it came from a temperature or a utilisation figure.
pub const OK: Color = GREEN;
pub const WARN: Color = AMBER;
pub const HIGH: Color = ORANGE;
pub const CRIT: Color = RED;

/// Silicon temperature. Mobile Ryzen sustains high 80s by design, so the alarm
/// threshold sits near the ~95 C throttle point rather than at a desktop-like 75.
pub fn temp(v: Option<f64>) -> Color {
    match v {
        None => FAINT,
        Some(t) if t < 60.0 => OK,
        Some(t) if t < 78.0 => WARN,
        Some(t) if t < 90.0 => HIGH,
        Some(_) => CRIT,
    }
}

/// Utilisation of any resource that saturates at 100%.
pub fn load(v: Option<f64>) -> Color {
    match v {
        None => FAINT,
        Some(p) if p < 50.0 => OK,
        Some(p) if p < 80.0 => WARN,
        Some(p) if p < 95.0 => HIGH,
        Some(_) => CRIT,
    }
}

/// Memory pressure. Tighter than generic load: an OS at 90% RAM is already
/// paging, whereas a CPU at 90% is simply working.
pub fn memory(v: Option<f64>) -> Color {
    match v {
        None => FAINT,
        Some(p) if p < 65.0 => OK,
        Some(p) if p < 85.0 => WARN,
        Some(p) if p < 93.0 => HIGH,
        Some(_) => CRIT,
    }
}

/// Charge level — inverted, because low is the bad end.
pub fn battery(v: Option<f64>) -> Color {
    match v {
        None => FAINT,
        Some(p) if p > 50.0 => OK,
        Some(p) if p > 25.0 => WARN,
        Some(p) if p > 12.0 => HIGH,
        Some(_) => CRIT,
    }
}

/// Volume occupancy. Only genuinely urgent once a disk is nearly full.
pub fn disk(v: Option<f64>) -> Color {
    match v {
        None => FAINT,
        Some(p) if p < 80.0 => OK,
        Some(p) if p < 90.0 => WARN,
        Some(p) if p < 96.0 => HIGH,
        Some(_) => CRIT,
    }
}

/// Battery health, where anything meaningfully under 100% is wear. Values just
/// over 100% are normal on a new pack (calibration), so they are not "better".
pub fn health(v: Option<f64>) -> Color {
    match v {
        None => FAINT,
        Some(p) if p >= 90.0 => OK,
        Some(p) if p >= 80.0 => WARN,
        Some(p) if p >= 65.0 => HIGH,
        Some(_) => CRIT,
    }
}

/// Fan speed, coloured by how close it is to the firmware's own RPM ceiling.
/// A fan is not a fault at any speed, so this tops out at "working hard" rather
/// than red-alert — the temperature scales are what signal actual trouble.
pub fn fan(rpm: Option<f64>, max: f64) -> Color {
    let Some(r) = rpm else { return FAINT };
    if max <= 0.0 {
        return CYAN;
    }
    let frac = r / max;
    if frac < 0.01 {
        FAINT // genuinely stopped
    } else if frac < 0.5 {
        TEAL
    } else if frac < 0.75 {
        AMBER
    } else {
        ORANGE
    }
}

pub fn bold(c: Color) -> Style {
    Style::default().fg(c).add_modifier(Modifier::BOLD)
}

pub fn plain(c: Color) -> Style {
    Style::default().fg(c)
}

pub fn dim() -> Style {
    Style::default().fg(DIM)
}

pub fn label() -> Style {
    Style::default().fg(DIM)
}
