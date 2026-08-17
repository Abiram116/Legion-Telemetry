//! The dashboard's panels.
//!
//! Every panel is written to degrade rather than lie: a metric with no reading
//! renders "—" in a faint style, and anything derived from a heuristic says so.

use ratatui::Frame as TFrame;
use ratatui::layout::{Constraint, Layout, Rect};
use ratatui::style::{Color, Modifier, Style};
use ratatui::text::{Line, Span};
use ratatui::widgets::{Block, BorderType, Paragraph, Row, Table};

use crate::model::{Frame as Telemetry, History, Inventory, Series};
use crate::theme;
use crate::widgets as w;

/// Secondary panel chrome: a quiet rounded border with the title set as a filled
/// chip, so titles read as labels attached to the frame rather than as content.
pub fn panel(title: &str, accent: Color) -> Block<'static> {
    Block::bordered()
        .border_type(BorderType::Rounded)
        .border_style(Style::default().fg(theme::FAINT))
        .title(Span::styled(
            format!(" {title} "),
            Style::default()
                .fg(theme::INK)
                .bg(accent)
                .add_modifier(Modifier::BOLD),
        ))
}

/// Hero chrome: the same chip, but a heavy border in the accent colour. The weight
/// difference is what separates the headline band from everything below it.
pub fn hero_panel(title: &str, accent: Color) -> Block<'static> {
    Block::bordered()
        .border_type(BorderType::Thick)
        .border_style(Style::default().fg(accent))
        .title(Span::styled(
            format!(" {title} "),
            Style::default()
                .fg(theme::INK)
                .bg(accent)
                .add_modifier(Modifier::BOLD),
        ))
}

/// Three rows of oversized numerals plus a unit set beside them, used for the one
/// number each hero card exists to communicate.
fn big_value(value: Option<f64>, unit: &str, color: Color) -> Vec<Line<'static>> {
    let text = match value {
        Some(v) => format!("{v:.0}"),
        None => "—".to_string(),
    };
    let rows = w::big_number(&text);
    let mut lines = Vec::with_capacity(3);
    for (i, row) in rows.iter().enumerate() {
        let mut spans = vec![Span::styled(row.clone(), theme::bold(color))];
        // Hang the unit off the last row so it sits on the numerals' baseline.
        if i == 2 && !unit.is_empty() {
            spans.push(Span::styled(unit.to_string(), theme::plain(color)));
        }
        lines.push(Line::from(spans));
    }
    lines
}

fn truncate(s: &str, max: usize) -> String {
    if s.chars().count() <= max {
        s.to_string()
    } else if max <= 1 {
        "…".to_string()
    } else {
        let mut out: String = s.chars().take(max - 1).collect();
        out.push('…');
        out
    }
}

// =============================================================== hero cards

/// The headline cards, drawn in priority order into however many slots the
/// layout planner decided fit. GPU comes last because on this machine the dGPU is
/// parked most of the time and so has the least to report.
pub fn hero(f: &mut TFrame, areas: &[Rect], t: &Telemetry, inv: &Option<Inventory>) {
    type Card = fn(&mut TFrame, Rect, &Telemetry, &Option<Inventory>);
    let cards: [Card; 4] = [
        cpu_card,
        |f, a, t, _| power_card(f, a, t),
        |f, a, t, _| battery_card(f, a, t),
        gpu_card,
    ];
    for (draw_card, slot) in cards.iter().zip(areas.iter()) {
        draw_card(f, *slot, t, inv);
    }
}

fn cpu_card(f: &mut TFrame, area: Rect, t: &Telemetry, inv: &Option<Inventory>) {
    let block = hero_panel("CPU", theme::CYAN);
    let inner = block.inner(area);
    f.render_widget(block, area);
    if inner.height == 0 {
        return;
    }
    let width = inner.width as usize;

    let (temp, source) = t.cpu_temp();
    let color = theme::temp(temp);

    // The big numerals carry the temperature; the column beside them carries load,
    // clock and power, so the card has one obvious focal point rather than four
    // competing lines of equal weight.
    let mut lines = big_value(temp, "°C", color);
    let gutter = w::big_number_width(&match temp {
        Some(v) => format!("{v:.0}"),
        None => "—".into(),
    }) + 2;

    let side: [Vec<Span>; 3] = [
        vec![Span::styled(source.to_string(), theme::plain(theme::FAINT))],
        vec![
            Span::styled("load ", theme::label()),
            Span::styled(
                w::opt_f(t.cpu_load, 0, "%"),
                theme::bold(theme::load(t.cpu_load)),
            ),
        ],
        match (t.cpu_clock_mhz, t.cpu_package_w) {
            (Some(ghz), Some(pw)) => vec![Span::styled(
                format!("{:.1}GHz {pw:.0}W", ghz / 1000.0),
                theme::plain(theme::AMBER),
            )],
            (Some(ghz), None) => vec![Span::styled(
                format!("{:.2} GHz", ghz / 1000.0),
                theme::plain(theme::FG),
            )],
            _ => vec![Span::styled(
                format!("{} threads", t.cpu_cores.len()),
                theme::dim(),
            )],
        },
    ];

    for (line, extra) in lines.iter_mut().zip(side) {
        if width > gutter + 6 {
            line.spans.push(Span::raw("  "));
            line.spans.extend(extra);
        }
    }

    lines.push(w::core_strip(&t.cpu_cores));

    let model = inv
        .as_ref()
        .and_then(|i| i.cpu_model.clone())
        .unwrap_or_else(|| "—".into());
    lines.push(Line::from(Span::styled(
        truncate(&model, width),
        theme::dim(),
    )));

    f.render_widget(Paragraph::new(lines), inner);
}

fn gpu_card(f: &mut TFrame, area: Rect, t: &Telemetry, inv: &Option<Inventory>) {
    let block = hero_panel("GPU", theme::MAGENTA);
    let inner = block.inner(area);
    f.render_widget(block, area);
    if inner.height == 0 {
        return;
    }
    let width = inner.width as usize;

    // Headline whichever GPU is actually doing work: the RTX when it is awake,
    // otherwise the Radeon that is carrying the display.
    let (headline, unit, color, caption) = if t.dgpu_active {
        (
            t.dgpu_util,
            "%",
            theme::load(t.dgpu_util),
            "dGPU load".to_string(),
        )
    } else if t.igpu_disabled() {
        (None, "", theme::FAINT, "iGPU disabled".to_string())
    } else {
        (
            t.igpu_load_pct,
            "%",
            theme::load(t.igpu_load_pct),
            "iGPU load".to_string(),
        )
    };

    let mut lines = big_value(headline, unit, color);
    let gutter = w::big_number_width(&match headline {
        Some(v) => format!("{v:.0}"),
        None => "—".into(),
    }) + 2;

    let side: [Vec<Span>; 3] = [
        vec![Span::styled(caption, theme::plain(theme::FAINT))],
        if t.dgpu_active {
            let mut l = vec![
                Span::styled(
                    w::opt_f(t.dgpu_temp_c, 0, "°C"),
                    theme::bold(theme::temp(t.dgpu_temp_c)),
                ),
                Span::styled(
                    format!(" {}", w::opt_f(t.dgpu_power_w, 0, "W")),
                    theme::plain(theme::AMBER),
                ),
            ];
            // Hotspot runs hotter than the edge sensor under load, and is only
            // available via LHM -- NVML on this card exposes just the edge temp.
            if let Some(hs) = t.dgpu_hotspot_c {
                l.push(Span::styled(
                    format!(" hot {hs:.0}°C"),
                    theme::plain(theme::temp(Some(hs))),
                ));
            }
            l
        } else if let (Some(pw), Some(mhz)) = (t.igpu_power_w, t.igpu_clock_mhz) {
            // iGPU power and clock have no source but LHM, so this row is blank
            // until it is running -- shown here rather than the CPU card because
            // it is the iGPU, not the CPU, that these numbers describe.
            vec![Span::styled(
                format!("{pw:.1}W {:.2}GHz", mhz / 1000.0),
                theme::plain(theme::AMBER),
            )]
        } else {
            vec![
                Span::styled("dGPU ", theme::label()),
                Span::styled("PARKED", theme::plain(theme::FAINT)),
            ]
        },
        {
            let (u, tot) = if t.dgpu_active {
                (t.dgpu_vram_used_mb, t.dgpu_vram_total_mb)
            } else {
                (t.igpu_vram_used_mb, t.igpu_vram_total_mb)
            };
            vec![Span::styled(
                format!("{}/{}", w::mib(u), w::mib(tot)),
                theme::dim(),
            )]
        },
    ];

    for (line, extra) in lines.iter_mut().zip(side) {
        if width > gutter + 8 {
            line.spans.push(Span::raw("  "));
            line.spans.extend(extra);
        }
    }

    lines.push(Line::from(Span::styled(
        truncate(t.gpu_mode(), width),
        theme::bold(theme::MAGENTA),
    )));

    let name = inv
        .as_ref()
        .and_then(|i| i.dgpu_name.clone())
        .unwrap_or_else(|| "—".into());
    lines.push(Line::from(Span::styled(truncate(&name, width), theme::dim())));

    f.render_widget(Paragraph::new(lines), inner);
}

fn power_card(f: &mut TFrame, area: Rect, t: &Telemetry) {
    let block = hero_panel("COOLING", theme::AMBER);
    let inner = block.inner(area);
    f.render_widget(block, area);
    if inner.height == 0 {
        return;
    }
    let width = inner.width as usize;

    let mode = t.power_mode();
    let mode_color = match mode {
        "QUIET" => theme::GREEN,
        "BALANCED" => theme::CYAN,
        "PERFORMANCE" => theme::RED,
        _ => theme::DIM,
    };

    // Fan RPM is the headline: it is the one number that tells you what the
    // cooling system is actually doing right now.
    let rpm = t.fans.first().map(|f| f.rpm);
    let mut lines = big_value(rpm, "", theme::fan(rpm, t.fan_max()));
    let gutter = w::big_number_width(&match rpm {
        Some(v) => format!("{v:.0}"),
        None => "—".into(),
    }) + 2;

    let second = t.fans.get(1).map(|f| f.rpm);
    let side: [Vec<Span>; 3] = [
        vec![Span::styled(
            if t.fans.is_empty() { "no fan data" } else { "RPM" },
            theme::plain(theme::FAINT),
        )],
        vec![Span::styled(mode, theme::bold(mode_color))],
        match second {
            Some(r) => vec![Span::styled(
                format!("fan2 {r:.0}"),
                theme::plain(theme::fan(second, t.fan_max())),
            )],
            None => vec![Span::styled("Fn+Q profile", theme::dim())],
        },
    ];

    for (line, extra) in lines.iter_mut().zip(side) {
        if width > gutter + 6 {
            line.spans.push(Span::raw("  "));
            line.spans.extend(extra);
        }
    }

    // A gauge across the card's full width, scaled to the firmware's own RPM
    // ceiling rather than an assumed maximum.
    lines.push(Line::from(w::gauge(
        width,
        rpm.map(|r| (r / t.fan_max() * 100.0).clamp(0.0, 100.0)),
        theme::fan(rpm, t.fan_max()),
    )));

    let mut last = Vec::new();
    if let Some(pw) = t.cpu_package_w {
        last.push(Span::styled(format!("pkg {pw:.0}W  "), theme::plain(theme::AMBER)));
    }
    last.push(Span::styled(
        if t.fans.is_empty() && !t.helper_available {
            "install helper for fans".to_string()
        } else {
            format!("max {:.0} rpm", t.fan_max())
        },
        theme::dim(),
    ));
    lines.push(Line::from(last));

    f.render_widget(Paragraph::new(lines), inner);
}

fn battery_card(f: &mut TFrame, area: Rect, t: &Telemetry) {
    let block = hero_panel("BATTERY", theme::GREEN);
    let inner = block.inner(area);
    f.render_widget(block, area);
    if inner.height == 0 {
        return;
    }
    let width = inner.width as usize;

    let pct = t.batt_pct;
    let (state, state_color) = if t.batt_charging {
        ("CHARGING", theme::GREEN)
    } else if t.batt_discharging {
        ("ON BATTERY", theme::AMBER)
    } else if t.batt_ac_online {
        ("PLUGGED IN", theme::CYAN)
    } else {
        ("—", theme::DIM)
    };

    let flow = t.batt_flow_w.unwrap_or(0.0);
    let arrow = if t.batt_charging {
        "▲"
    } else if t.batt_discharging {
        "▼"
    } else {
        "◆"
    };

    let mut lines = big_value(pct, "%", theme::battery(pct));
    let gutter = w::big_number_width(&match pct {
        Some(v) => format!("{v:.0}"),
        None => "—".into(),
    }) + 2;

    let side: [Vec<Span>; 3] = [
        vec![Span::styled(state, theme::bold(state_color))],
        vec![Span::styled(
            format!("{arrow} {:.1} W", flow.abs()),
            theme::bold(state_color),
        )],
        match w::minutes_left(t.batt_seconds_left) {
            Some(left) => vec![Span::styled(format!("{left} left"), theme::dim())],
            None => vec![Span::styled(
                format!("{} cyc", t.batt_cycles.unwrap_or(0)),
                theme::dim(),
            )],
        },
    ];

    for (line, extra) in lines.iter_mut().zip(side) {
        if width > gutter + 8 {
            line.spans.push(Span::raw("  "));
            line.spans.extend(extra);
        }
    }

    lines.push(Line::from(w::gauge(width, pct, theme::battery(pct))));

    lines.push(Line::from(vec![
        Span::styled("health ", theme::label()),
        Span::styled(
            w::opt_f(t.batt_health_pct, 0, "%"),
            theme::plain(theme::health(t.batt_health_pct)),
        ),
        Span::styled(
            match (t.batt_remaining_mwh, t.batt_full_mwh) {
                (Some(r), Some(fu)) if fu > 0 => {
                    format!("  {:.1}/{:.1} Wh", r as f64 / 1000.0, fu as f64 / 1000.0)
                }
                _ => String::new(),
            },
            theme::dim(),
        ),
    ]));

    f.render_widget(Paragraph::new(lines), inner);
}

// ============================================================ compute panel

/// Exact height the COMPUTE panel needs, borders included. The caller sizes the
/// slot from this so no row is ever silently clipped.
pub fn compute_height(t: &Telemetry) -> u16 {
    let mut rows = 1; // CPU
    rows += 1; // RAM
    if t.commit_total_gb.is_some() {
        rows += 1;
    }
    rows += 1; // group separator
    rows += if t.igpu_disabled() { 1 } else { 2 }; // iGPU (+ VRAM)
    rows += if t.dgpu_active { 2 } else { 1 }; // dGPU (+ dVRAM)
    rows + 2
}

/// Exact height the SYSTEM panel needs, borders included.
pub fn system_height(t: &Telemetry, inv: &Option<Inventory>, width: u16) -> u16 {
    let mut rows = 1 + t.disks.len() as u16; // "STORAGE" + one row per volume
    if let Some(i) = inv {
        let per_row = if width >= 62 { 2 } else { 1 };
        rows += 1 + 1 + (i.drivers.len() as u16).div_ceil(per_row); // blank + heading + entries
        rows += 2 + 6; // blank + "HARDWARE" + six key/value rows
    } else {
        rows += 2;
    }
    rows + 2
}

pub fn compute(f: &mut TFrame, area: Rect, t: &Telemetry) {
    let block = panel("COMPUTE", theme::CYAN);
    let inner = block.inner(area);
    f.render_widget(block, area);
    if inner.height == 0 || inner.width < 20 {
        return;
    }

    // Fixed label and value columns: every bar starts and ends at the same x, so
    // the panel scans as a single chart rather than seven unrelated rows.
    let label_w = 6usize;
    let value_w = 13usize;
    let bar_w = (inner.width as usize)
        .saturating_sub(label_w + value_w + 3)
        .max(4);

    // Plain function (not a closure) so it never has to borrow `lines`, which
    // would otherwise conflict with pushing the blank separator row directly.
    fn row(
        label: &str,
        label_w: usize,
        bar_w: usize,
        value_w: usize,
        pct: Option<f64>,
        scale: fn(Option<f64>) -> Color,
        val: String,
    ) -> Line<'static> {
        w::gauge_row_scaled(label, label_w, bar_w, value_w, pct, scale, val)
    }

    let mut lines: Vec<Line> = Vec::new();

    lines.push(row(
        "CPU", label_w, bar_w, value_w, t.cpu_load, theme::load,
        w::opt_f(t.cpu_load, 0, "%"),
    ));

    let ram_val = match (t.ram_used_gb, t.ram_total_gb) {
        (Some(u), Some(tot)) => format!("{u:.1}/{tot:.0}G"),
        _ => "—".into(),
    };
    lines.push(row("RAM", label_w, bar_w, value_w, t.ram_used_pct, theme::memory, ram_val));

    // Commit charge exposes memory pressure that physical RAM usage alone hides.
    if let (Some(cu), Some(ct)) = (t.commit_used_gb, t.commit_total_gb) {
        let pct = if ct > 0.0 { cu / ct * 100.0 } else { 0.0 };
        lines.push(row(
            "COMMIT", label_w, bar_w, value_w, Some(pct), theme::memory,
            format!("{cu:.1}/{ct:.0}G"),
        ));
    }

    // Blank row separates the CPU/memory group from the graphics group.
    lines.push(Line::from(""));

    if t.igpu_disabled() {
        lines.push(row("iGPU", label_w, bar_w, value_w, None, theme::load, "DISABLED".into()));
    } else {
        lines.push(row(
            "iGPU", label_w, bar_w, value_w, t.igpu_load_pct, theme::load,
            w::opt_f(t.igpu_load_pct, 0, "%"),
        ));
        let vram_pct = match (t.igpu_vram_used_mb, t.igpu_vram_total_mb) {
            (Some(u), Some(tot)) if tot > 0.0 => Some(u / tot * 100.0),
            _ => None,
        };
        lines.push(row(
            "VRAM", label_w, bar_w, value_w, vram_pct, theme::load,
            format!("{}/{}", w::mib(t.igpu_vram_used_mb), w::mib(t.igpu_vram_total_mb)),
        ));
    }

    if t.dgpu_active {
        lines.push(row(
            "dGPU", label_w, bar_w, value_w, t.dgpu_util, theme::load,
            w::opt_f(t.dgpu_util, 0, "%"),
        ));
        let dv = match (t.dgpu_vram_used_mb, t.dgpu_vram_total_mb) {
            (Some(u), Some(tot)) if tot > 0.0 => Some(u / tot * 100.0),
            _ => None,
        };
        lines.push(row(
            "dVRAM", label_w, bar_w, value_w, dv, theme::load,
            format!("{}/{}", w::mib(t.dgpu_vram_used_mb), w::mib(t.dgpu_vram_total_mb)),
        ));
    } else {
        lines.push(row("dGPU", label_w, bar_w, value_w, None, theme::load, "PARKED".into()));
    }

    f.render_widget(Paragraph::new(lines), inner);
}

// ========================================================= throughput panel

pub fn throughput(f: &mut TFrame, area: Rect, t: &Telemetry, h: &History) {
    let block = panel("THROUGHPUT", theme::TEAL);
    let inner = block.inner(area);
    f.render_widget(block, area);
    if inner.height == 0 || inner.width < 24 {
        return;
    }

    let label_w = 8usize;
    // current rate (11) + "  peak " (7) + peak rate (10)
    let value_w = 28usize;
    let spark_w = (inner.width as usize).saturating_sub(label_w + value_w + 1).max(4);

    let rows: [(&str, &Series, Option<f64>, Color); 4] = [
        ("NET ▼", &h.net_rx, t.net_rx_bps, theme::TEAL),
        ("NET ▲", &h.net_tx, t.net_tx_bps, theme::BLUE),
        ("DISK R", &h.disk_read, t.disk_read_bps, theme::VIOLET),
        ("DISK W", &h.disk_write, t.disk_write_bps, theme::MAGENTA),
    ];

    let mut lines: Vec<Line> = Vec::new();
    for (label, series, now, color) in rows {
        let values: Vec<f64> = series.data.iter().copied().collect();
        let peak = values
            .iter()
            .rev()
            .take(spark_w)
            .copied()
            .fold(0.0_f64, f64::max);
        let mut spans = vec![Span::styled(
            format!("{:<w$}", label, w = label_w),
            theme::label(),
        )];
        // Log scale: these rates span three or four orders of magnitude, and a
        // linear bar against the window peak flattens everything below a burst.
        spans.extend(w::sparkline_log(&values, spark_w, color));
        spans.push(Span::styled(
            format!(" {:>10}", w::rate(now)),
            theme::bold(color),
        ));
        // The peak is what makes a log-scaled bar readable: without a ceiling
        // printed somewhere, the bar heights have no absolute meaning.
        spans.push(Span::styled(
            format!("  peak {:>10}", w::rate(Some(peak))),
            theme::plain(theme::FAINT),
        ));
        lines.push(Line::from(spans));
    }

    // Disk busy time is a better saturation signal than raw bytes/sec.
    lines.push(Line::from(vec![
        Span::styled(format!("{:<w$}", "ACTIVE", w = label_w), theme::label()),
        Span::styled(
            w::opt_f(t.disk_active_pct, 0, "%"),
            theme::plain(theme::load(t.disk_active_pct)),
        ),
        Span::styled(
            format!("   SSD {}", w::opt_f(t.ssd_temp_c, 0, "°C")),
            theme::plain(theme::temp(t.ssd_temp_c)),
        ),
    ]));

    f.render_widget(Paragraph::new(lines), inner);
}

// ============================================================ thermal panel

/// Exact height the THERMAL panel needs, borders included.
pub fn thermal_height(t: &Telemetry) -> u16 {
    let temps = 1 + t.ec_sensors.len().max(1) as u16
        + u16::from(t.ssd_temp_c.is_some())
        + u16::from(t.ram_dimm_temp_c.is_some())
        + u16::from(t.dgpu_active && t.dgpu_hotspot_c.is_some());
    let fans = if t.fans.is_empty() { 2 } else { 1 + t.fans.len() as u16 };
    temps + fans + 1 + 2
}

/// Every thermal zone and fan in one place, each as a gauge so relative heat is
/// readable at a glance instead of having to compare numbers.
pub fn thermal(f: &mut TFrame, area: Rect, t: &Telemetry) {
    let block = panel("THERMAL", theme::ORANGE);
    let inner = block.inner(area);
    f.render_widget(block, area);
    if inner.height == 0 || inner.width < 24 {
        return;
    }

    let label_w = 8usize;
    let value_w = 12usize;
    let bar_w = (inner.width as usize)
        .saturating_sub(label_w + value_w)
        .max(6);

    let mut lines: Vec<Line> = Vec::new();

    // --- temperatures. 30-100 C is the useful display span for this hardware.
    let temp_pct = |c: f64| ((c - 30.0) / 70.0 * 100.0).clamp(0.0, 100.0);

    let (cpu, src) = t.cpu_temp();
    if let Some(c) = cpu {
        let mut spans = vec![Span::styled(format!("{:<w$}", "CPU", w = label_w), theme::label())];
        spans.extend(w::gauge(bar_w, Some(temp_pct(c)), theme::temp(Some(c))));
        spans.push(Span::styled(
            format!(" {c:>5.1}°C", ),
            theme::bold(theme::temp(Some(c))),
        ));
        lines.push(Line::from(spans));
        lines.push(Line::from(Span::styled(
            format!("{:<w$}{src}", "", w = label_w),
            theme::plain(theme::FAINT),
        )));
    }

    // Remaining EC zones, skipping whichever one is already displayed as the CPU.
    // They are labelled by number: measurement told us which zone tracks the CPU,
    // but not where the others physically sit, and inventing names for them is how
    // the zone-1 mistake happened in the first place.
    let shown = t.cpu_source_zone();
    for s in t.ec_sensors.iter().filter(|s| Some(s.id) != shown) {
        let mut spans = vec![Span::styled(
            format!("{:<w$}", format!("ZONE {}", s.id), w = label_w),
            theme::label(),
        )];
        spans.extend(w::gauge(bar_w, Some(temp_pct(s.c)), theme::temp(Some(s.c))));
        spans.push(Span::styled(
            format!(" {:>5.1}°C", s.c),
            theme::plain(theme::temp(Some(s.c))),
        ));
        lines.push(Line::from(spans));
    }

    if let Some(ssd) = t.ssd_temp_c {
        let mut spans = vec![Span::styled(format!("{:<w$}", "SSD", w = label_w), theme::label())];
        spans.extend(w::gauge(bar_w, Some(temp_pct(ssd)), theme::temp(Some(ssd))));
        spans.push(Span::styled(
            format!(" {ssd:>5.1}°C"),
            theme::plain(theme::temp(Some(ssd))),
        ));
        lines.push(Line::from(spans));
    }

    // RAM and dGPU hotspot are LHM-only: no other source on this machine exposes
    // per-DIMM temperature or the GPU die hotspot (NVML gives only the edge temp).
    if let Some(ram) = t.ram_dimm_temp_c {
        let mut spans = vec![Span::styled(format!("{:<w$}", "RAM", w = label_w), theme::label())];
        spans.extend(w::gauge(bar_w, Some(temp_pct(ram)), theme::temp(Some(ram))));
        spans.push(Span::styled(
            format!(" {ram:>5.1}°C"),
            theme::plain(theme::temp(Some(ram))),
        ));
        lines.push(Line::from(spans));
    }

    if t.dgpu_active {
        if let Some(hs) = t.dgpu_hotspot_c {
            let mut spans =
                vec![Span::styled(format!("{:<w$}", "dGPU hot", w = label_w), theme::label())];
            spans.extend(w::gauge(bar_w, Some(temp_pct(hs)), theme::temp(Some(hs))));
            spans.push(Span::styled(
                format!(" {hs:>5.1}°C"),
                theme::plain(theme::temp(Some(hs))),
            ));
            lines.push(Line::from(spans));
        }
    }

    lines.push(Line::from(""));

    // --- fans, scaled to the firmware's reported ceiling.
    if t.fans.is_empty() {
        lines.push(Line::from(Span::styled(
            if t.helper_available {
                "fans: not reported by firmware"
            } else {
                "fans: install the Lenovo helper"
            },
            theme::dim(),
        )));
    } else {
        for (i, fan) in t.fans.iter().enumerate() {
            let pct = (fan.rpm / t.fan_max() * 100.0).clamp(0.0, 100.0);
            let color = theme::fan(Some(fan.rpm), t.fan_max());
            let name = if fan.name.is_empty() {
                format!("FAN {}", i + 1)
            } else {
                fan.name.replace('#', "").to_uppercase()
            };
            let mut spans = vec![Span::styled(
                format!("{:<w$}", truncate(&name, label_w), w = label_w),
                theme::label(),
            )];
            spans.extend(w::gauge(bar_w, Some(pct), color));
            spans.push(Span::styled(
                format!(" {:>5.0} rpm", fan.rpm),
                theme::bold(color),
            ));
            lines.push(Line::from(spans));
        }
    }

    f.render_widget(Paragraph::new(lines), inner);
}

// ========================================================== processes panel

pub fn processes(f: &mut TFrame, area: Rect, t: &Telemetry) {
    let block = panel("TOP PROCESSES", theme::ORANGE);
    let inner = block.inner(area);
    f.render_widget(block, area);
    if inner.height == 0 {
        return;
    }

    if t.top_procs.is_empty() {
        f.render_widget(
            Paragraph::new(Line::from(Span::styled("sampling…", theme::dim()))),
            inner,
        );
        return;
    }

    let rows: Vec<Row> = t
        .top_procs
        .iter()
        .take(inner.height as usize)
        .map(|p| {
            Row::new(vec![
                Span::styled(truncate(&p.name, 20), theme::plain(theme::FG)),
                Span::styled(
                    format!("{:.1}%", p.cpu_pct),
                    theme::plain(theme::load(Some(p.cpu_pct))),
                ),
                Span::styled(format!("{:.0}M", p.mem_mb), theme::plain(theme::VIOLET)),
            ])
        })
        .collect();

    let table = Table::new(
        rows,
        [
            Constraint::Min(10),
            Constraint::Length(7),
            Constraint::Length(7),
        ],
    );
    f.render_widget(table, inner);
}

// ============================================================ system panel

pub fn system(f: &mut TFrame, area: Rect, t: &Telemetry, inv: &Option<Inventory>) {
    let block = panel("SYSTEM", theme::BLUE);
    let inner = block.inner(area);
    f.render_widget(block, area);
    if inner.height == 0 || inner.width < 20 {
        return;
    }

    let mut lines: Vec<Line> = Vec::new();
    let width = inner.width as usize;

    // --- storage
    lines.push(Line::from(Span::styled("STORAGE", theme::bold(theme::CYAN))));
    let bar_w = width.saturating_sub(30).clamp(6, 24);
    for d in &t.disks {
        let label = d.label.clone().unwrap_or_default();
        let mut spans = vec![Span::styled(
            format!("{:<4}", d.drive),
            theme::plain(theme::FG),
        )];
        spans.extend(w::gauge_scaled(bar_w, Some(d.pct), theme::disk));
        spans.push(Span::styled(
            format!(" {:.0}/{:.0}G", d.used_gb, d.total_gb),
            theme::plain(theme::disk(Some(d.pct))),
        ));
        spans.push(Span::styled(format!("  {:.0}G free", d.free_gb), theme::dim()));
        if !label.is_empty() && width > 56 {
            spans.push(Span::styled(format!("  {}", truncate(&label, 12)), theme::dim()));
        }
        lines.push(Line::from(spans));
    }

    // --- drivers
    if let Some(i) = inv {
        lines.push(Line::from(Span::styled("DRIVERS", theme::bold(theme::CYAN))));
        // Two per row when there is width for it: seven single-item rows crowded
        // out the history charts on a 46-row terminal for no informational gain.
        let two_up = width >= 62;
        let entries: Vec<(String, String)> = i
            .drivers
            .iter()
            .map(|(name, ver)| {
                // NVIDIA's Windows version string is unrecognisable; show the release
                // number people actually compare against (32.0.15.9649 -> 596.49).
                let v = if name == "dGPU" {
                    match &i.dgpu_driver_release {
                        Some(rel) => format!("{ver} ({rel})"),
                        None => ver.clone(),
                    }
                } else {
                    ver.clone()
                };
                (name.clone(), v)
            })
            .collect();

        let col_w = if two_up { width / 2 } else { width };
        for pair in entries.chunks(if two_up { 2 } else { 1 }) {
            let mut spans = Vec::new();
            for (name, ver) in pair {
                let cell = format!("{:<10}{}", name, ver);
                spans.push(Span::styled(
                    format!("{:<w$}", truncate(&cell, col_w), w = col_w),
                    theme::plain(theme::FG),
                ));
            }
            lines.push(Line::from(spans));
        }

        lines.push(Line::from(""));
        lines.push(Line::from(Span::styled("HARDWARE", theme::bold(theme::CYAN))));
        let mut kv = |k: &str, v: String| {
            lines.push(Line::from(vec![
                Span::styled(format!("{:<11}", k), theme::label()),
                Span::styled(truncate(&v, width.saturating_sub(11)), theme::plain(theme::FG)),
            ]));
        };
        kv("BIOS", i.bios_version.clone().unwrap_or_else(|| "—".into()));
        kv(
            "SSD",
            format!(
                "{} {}",
                i.ssd_model.clone().unwrap_or_else(|| "—".into()),
                i.ssd_health.clone().unwrap_or_default()
            ),
        );
        kv(
            "RAM",
            match (t.ram_total_gb, i.ram_speed_mhz) {
                (Some(g), Some(s)) => format!("{g:.0} GB · {s} MT/s"),
                (Some(g), None) => format!("{g:.0} GB"),
                _ => "—".into(),
            },
        );
        kv("Uptime", w::uptime(t.uptime_sec));
        kv("Host", i.host.clone().unwrap_or_else(|| "—".into()));
        kv("OS", i.os_name.clone().unwrap_or_else(|| "—".into()));
    } else {
        lines.push(Line::from(""));
        lines.push(Line::from(Span::styled(
            "reading hardware inventory…",
            theme::dim(),
        )));
    }

    f.render_widget(Paragraph::new(lines), inner);
}

// =========================================================== history charts

struct ChartSpec<'a> {
    title: &'a str,
    series: &'a Series,
    lo: f64,
    hi: f64,
    unit: &'a str,
    /// Charts are coloured by the same severity scale as the gauges, so a glance
    /// at the history shows *when* a metric went into the red, not just its shape.
    scale: fn(Option<f64>) -> Color,
    /// Percentages keep a fixed 0-100 axis because the position of the trace is
    /// itself meaningful. Temperatures do not: an idle laptop lives in a
    /// 10-degree band, so a fixed 30-100 axis renders every reading as the same
    /// flat line. These auto-range to the visible window instead.
    autoscale: bool,
}

/// Stacked filled area charts, newest sample at the right edge.
pub fn history(f: &mut TFrame, area: Rect, t: &Telemetry, h: &History) {
    let block = panel("HISTORY", theme::VIOLET);
    let inner = block.inner(area);
    f.render_widget(block, area);
    if inner.height < 3 || inner.width < 12 {
        return;
    }

    let mut specs: Vec<ChartSpec> = vec![
        ChartSpec {
            title: "CPU LOAD",
            series: &h.cpu_load,
            lo: 0.0,
            hi: 100.0,
            unit: "%",
            scale: theme::load,
            autoscale: false,
        },
        ChartSpec {
            title: "CPU TEMP",
            series: &h.cpu_temp,
            lo: 30.0,
            hi: 100.0,
            unit: "\u{b0}C",
            scale: theme::temp,
            autoscale: true,
        },
        ChartSpec {
            title: "MEMORY",
            series: &h.ram,
            lo: 0.0,
            hi: 100.0,
            unit: "%",
            scale: theme::memory,
            autoscale: false,
        },
    ];
    if t.dgpu_active {
        specs.push(ChartSpec {
            title: "dGPU LOAD",
            series: &h.dgpu_load,
            lo: 0.0,
            hi: 100.0,
            unit: "%",
            scale: theme::load,
            autoscale: false,
        });
    } else if !t.igpu_disabled() {
        specs.push(ChartSpec {
            title: "iGPU LOAD",
            series: &h.igpu_load,
            lo: 0.0,
            hi: 100.0,
            unit: "%",
            scale: theme::load,
            autoscale: false,
        });
    }

    // Each chart needs a title row plus at least two plot rows to say anything.
    // Rather than shrink every chart below that, drop the ones that will not fit.
    const MIN_CHART_H: usize = 4;
    let fit = (inner.height as usize / MIN_CHART_H).max(1);
    specs.truncate(fit.min(specs.len()));

    let n = specs.len().max(1) as u32;
    let constraints: Vec<Constraint> = (0..n).map(|_| Constraint::Ratio(1, n)).collect();
    let slots = Layout::vertical(constraints).split(inner);

    for (spec, slot) in specs.iter().zip(slots.iter()) {
        one_chart(f, *slot, spec);
    }
}

fn one_chart(f: &mut TFrame, area: Rect, spec: &ChartSpec) {
    if area.height < 2 {
        return;
    }
    let [head, body] = Layout::vertical([Constraint::Length(1), Constraint::Min(1)]).areas(area);

    let width = body.width as usize;
    let values: Vec<f64> = spec.series.data.iter().copied().collect();
    let now = values.last().copied();

    let visible: &[f64] = if values.len() > width {
        &values[values.len() - width..]
    } else {
        &values
    };
    let peak = visible.iter().copied().fold(f64::NEG_INFINITY, f64::max);

    // Auto-ranged axes get headroom so the trace never rides the frame, and a
    // minimum span so a steady reading does not blow up to full scale on noise.
    let (lo, hi) = if spec.autoscale && !visible.is_empty() {
        let min = visible.iter().copied().fold(f64::INFINITY, f64::min);
        let pad = ((peak - min) * 0.2).max(2.0);
        ((min - pad).max(0.0), peak + pad)
    } else {
        (spec.lo, spec.hi)
    };

    let accent = (spec.scale)(now);
    let mut head_spans = vec![
        Span::styled(format!("{} ", spec.title), theme::label()),
        Span::styled(
            match now {
                Some(v) => format!("{v:.0}{}", spec.unit),
                None => "\u{2014}".into(),
            },
            theme::bold(accent),
        ),
    ];
    if peak.is_finite() {
        head_spans.push(Span::styled(
            format!("   peak {peak:.0}{}", spec.unit),
            theme::plain(theme::FAINT),
        ));
    }
    if spec.autoscale && !visible.is_empty() {
        // An auto-ranged axis is only honest if its bounds are on screen.
        head_spans.push(Span::styled(
            format!("   [{lo:.0}\u{2013}{hi:.0}]"),
            theme::plain(theme::FAINT),
        ));
    }
    f.render_widget(Paragraph::new(Line::from(head_spans)), head);

    if visible.is_empty() {
        f.render_widget(
            Paragraph::new(Line::from(Span::styled("collecting\u{2026}", theme::dim()))),
            body,
        );
        return;
    }

    let scale = spec.scale;
    let color_for = move |v: f64| scale(Some(v));
    let lines = w::area_chart(&values, width, body.height as usize, lo, hi, &color_for);
    f.render_widget(Paragraph::new(lines), body);
}
