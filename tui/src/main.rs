//! legion-stat — live hardware telemetry for the Lenovo Legion 5 15AKP10.
//!
//! The UI thread does no I/O. A background thread owns the collector subprocess and
//! publishes decoded frames into shared state; the render loop wakes on input, on a
//! new frame, or on resize, and otherwise sleeps. Redraws are skipped entirely when
//! neither the data version nor the terminal size has changed.

mod layout_plan;
mod model;
mod panels;
mod source;
mod theme;
mod widgets;

use std::io;
use std::sync::atomic::Ordering;
use std::time::{Duration, Instant};

use crossterm::event::{self, Event, KeyCode, KeyEventKind, KeyModifiers};
use ratatui::Frame as TFrame;
use ratatui::layout::{Constraint, Layout, Rect};
use ratatui::style::{Modifier, Style};
use ratatui::text::{Line, Span};
use ratatui::widgets::Paragraph;

use layout_plan::{Panel, Slot};
use model::{Frame as Telemetry, History, Inventory};
use source::{Collector, find_collector};

struct Args {
    interval_ms: u64,
    collector: Option<String>,
    no_nvml: bool,
    /// One-shot JSON to stdout instead of the dashboard, for scripting.
    json: bool,
}

fn parse_args() -> Result<Args, String> {
    let mut a = Args {
        interval_ms: 1000,
        collector: None,
        no_nvml: false,
        json: false,
    };
    let mut it = std::env::args().skip(1);
    while let Some(arg) = it.next() {
        match arg.as_str() {
            "--interval" | "-i" => {
                let v = it.next().ok_or("--interval needs a value in seconds")?;
                let secs: f64 = v.parse().map_err(|_| format!("bad interval: {v}"))?;
                a.interval_ms = ((secs * 1000.0) as u64).max(100);
            }
            "--collector" => {
                a.collector = Some(it.next().ok_or("--collector needs a path")?);
            }
            "--no-nvml" => a.no_nvml = true,
            "--json" => a.json = true,
            "--help" | "-h" => {
                print_help();
                std::process::exit(0);
            }
            other => return Err(format!("unknown argument: {other}")),
        }
    }
    Ok(a)
}

fn print_help() {
    println!("legion-stat — live telemetry dashboard for the Legion 5 15AKP10\n");
    println!("  -i, --interval SECONDS   refresh period (default 1.0, min 0.1)");
    println!("      --collector PATH     explicit path to legion-collector.exe");
    println!("      --no-nvml            never probe nvml.dll (keeps the dGPU parked)");
    println!("      --json               print one telemetry snapshot as JSON and exit");
    println!("  -h, --help               this message\n");
    println!("Keys:  q / Esc quit    p pause    r reset history");
}

fn main() -> io::Result<()> {
    let args = match parse_args() {
        Ok(a) => a,
        Err(e) => {
            eprintln!("legion-stat: {e}");
            std::process::exit(2);
        }
    };

    let Some(exe) = find_collector(args.collector.as_deref()) else {
        eprintln!(
            "legion-stat: could not find legion-collector.exe.\n\
             Build it with  ./collector/build.sh  or pass --collector <path>."
        );
        std::process::exit(1);
    };

    // --json is a straight pass-through to the collector's own one-shot mode, so
    // scripts get the full frame including the hardware inventory.
    if args.json {
        let status = std::process::Command::new(&exe)
            .arg("--once")
            .status()
            .unwrap_or_else(|e| {
                eprintln!("legion-stat: failed to run {}: {e}", exe.display());
                std::process::exit(1);
            });
        std::process::exit(status.code().unwrap_or(1));
    }

    let mut collector = match Collector::spawn(&exe, args.interval_ms, args.no_nvml) {
        Ok(c) => c,
        Err(e) => {
            eprintln!("legion-stat: failed to start {}: {e}", exe.display());
            eprintln!("This tool needs WSL interop so it can run a Windows executable.");
            std::process::exit(1);
        }
    };

    let mut terminal = ratatui::init();
    let result = run(&mut terminal, &collector);
    ratatui::restore();
    collector.shutdown();
    result
}

fn run(terminal: &mut ratatui::DefaultTerminal, collector: &Collector) -> io::Result<()> {
    let shared = &collector.shared;
    let mut last_version = u64::MAX;
    let mut last_size = Rect::default();
    let mut paused = false;
    let started = Instant::now();

    loop {
        // Block briefly on input; this is also what paces the loop when idle.
        if event::poll(Duration::from_millis(200))? {
            match event::read()? {
                Event::Key(k) if k.kind == KeyEventKind::Press => match k.code {
                    KeyCode::Char('q') | KeyCode::Esc => break,
                    KeyCode::Char('c') if k.modifiers.contains(KeyModifiers::CONTROL) => break,
                    KeyCode::Char('p') => paused = !paused,
                    KeyCode::Char('r') => {
                        *shared.history.lock().unwrap() = History::default();
                        last_version = u64::MAX;
                    }
                    _ => {}
                },
                Event::Resize(_, _) => last_size = Rect::default(),
                _ => {}
            }
        }

        let version = shared.version.load(Ordering::Relaxed);
        let size = terminal.size()?;
        let size = Rect::new(0, 0, size.width, size.height);
        let dirty = (!paused && version != last_version) || size != last_size;

        if dirty {
            let connected = shared.connected.load(Ordering::Relaxed);

            // Render under the locks rather than cloning first. History holds 13
            // series of up to 600 samples, so the old clone copied ~62 KB and made
            // 13 allocations on every redraw purely to avoid holding a lock for the
            // ~1 ms a draw takes. The reader thread acquires these one at a time and
            // never holds two at once, so there is no lock-ordering hazard here.
            let telemetry = shared.frame.lock().unwrap();
            let history = shared.history.lock().unwrap();
            let inventory = shared.inventory.lock().unwrap();

            terminal.draw(|f| {
                draw(
                    f,
                    &telemetry,
                    &history,
                    &inventory,
                    connected,
                    paused,
                    started.elapsed(),
                )
            })?;

            drop(inventory);
            drop(history);
            drop(telemetry);
            last_version = version;
            last_size = size;
        }

        // The collector exited and nothing ever arrived — surface it rather than
        // sitting on an empty screen forever.
        if shared.ended.load(Ordering::Relaxed) && !shared.connected.load(Ordering::Relaxed) {
            ratatui::restore();
            eprintln!("legion-stat: the collector exited without producing any data.");
            eprintln!("Try running it directly:  ./collector/bin/legion-collector.exe --once");
            std::process::exit(1);
        }
    }
    Ok(())
}

fn draw(
    f: &mut TFrame,
    t: &Telemetry,
    h: &History,
    inv: &Option<Inventory>,
    connected: bool,
    paused: bool,
    elapsed: Duration,
) {
    let area = f.area();

    // Hero cards keep their full height at every terminal size; when there is not
    // room for all four, fewer are drawn rather than all four being crushed.
    let (hero_cols, hero_count) = layout_plan::hero_plan(area.width, area.height);
    let hero_rows = if hero_cols == 0 {
        0
    } else {
        hero_count.div_ceil(hero_cols) as u16
    };
    let hero_h = hero_rows * 7;

    let [header, hero, body, footer] = Layout::vertical([
        Constraint::Length(1),
        Constraint::Length(hero_h),
        Constraint::Min(0),
        Constraint::Length(1),
    ])
    .areas(area);

    draw_header(f, header, t, inv, paused);

    if !connected {
        let msg = format!("connecting to sensors…  ({:.0}s)", elapsed.as_secs_f64());
        f.render_widget(
            Paragraph::new(Line::from(Span::styled(msg, theme::bold(theme::AMBER)))).centered(),
            body,
        );
        draw_footer(f, footer, t, connected);
        return;
    }

    if hero_count > 0 {
        let cells = grid(hero, hero_cols, hero_count);
        panels::hero(f, &cells, t, inv);
    }

    // --- body -------------------------------------------------------------
    let compute_h = panels::compute_height(t);
    let thermal_h = panels::thermal_height(t);
    let system_h = panels::system_height(t, inv, body.width);

    if area.width >= 108 {
        let [left, right] =
            Layout::horizontal([Constraint::Percentage(52), Constraint::Percentage(48)])
                .areas(body);

        // Left column: what the machine is doing right now.
        let left_plan = layout_plan::plan(
            left.height,
            &[
                Slot::new(Panel::Compute, compute_h, compute_h, false),
                Slot::new(Panel::Throughput, 7, 7, false),
                Slot::new(Panel::Processes, 5, 8, true),
            ],
        );
        render_column(f, left, &left_plan, t, h, inv);

        // Right column: history and reference. THERMAL outranks HISTORY because a
        // fan or a zone running hot is actionable; the charts are context.
        let right_plan = layout_plan::plan(
            right.height,
            &[
                Slot::new(Panel::Thermal, thermal_h, thermal_h, false),
                Slot::new(Panel::History, 9, 24, true),
                Slot::new(Panel::System, 8, system_h, false),
            ],
        );
        render_column(f, right, &right_plan, t, h, inv);
    } else {
        // Single column: the same priority order, minus the panels that need width.
        let plan = layout_plan::plan(
            body.height,
            &[
                Slot::new(Panel::Compute, compute_h, compute_h, false),
                Slot::new(Panel::Thermal, thermal_h, thermal_h, false),
                Slot::new(Panel::Throughput, 7, 7, false),
                Slot::new(Panel::System, 8, system_h, false),
                Slot::new(Panel::Processes, 5, 10, true),
            ],
        );
        render_column(f, body, &plan, t, h, inv);
    }

    draw_footer(f, footer, t, connected);
}

/// Lay a planned column out top to bottom and draw each panel into its slot.
fn render_column(
    f: &mut TFrame,
    area: Rect,
    plan: &[(Panel, u16)],
    t: &Telemetry,
    h: &History,
    inv: &Option<Inventory>,
) {
    if plan.is_empty() {
        return;
    }
    let constraints: Vec<Constraint> = plan.iter().map(|(_, x)| Constraint::Length(*x)).collect();
    let slots = Layout::vertical(constraints).split(area);
    for ((panel, _), slot) in plan.iter().zip(slots.iter()) {
        match panel {
            Panel::Compute => panels::compute(f, *slot, t),
            Panel::Thermal => panels::thermal(f, *slot, t),
            Panel::History => panels::history(f, *slot, t, h),
            Panel::Throughput => panels::throughput(f, *slot, t, h),
            Panel::System => panels::system(f, *slot, t, inv),
            Panel::Processes => panels::processes(f, *slot, t),
        }
    }
}

/// Split `area` into `cols` columns of equal width, laying out `count` cells.
fn grid(area: Rect, cols: usize, count: usize) -> Vec<Rect> {
    let rows = count.div_ceil(cols);
    let row_constraints: Vec<Constraint> =
        (0..rows).map(|_| Constraint::Ratio(1, rows as u32)).collect();
    let row_areas = Layout::vertical(row_constraints).split(area);

    let mut out = Vec::with_capacity(count);
    for r in 0..rows {
        let col_constraints: Vec<Constraint> =
            (0..cols).map(|_| Constraint::Ratio(1, cols as u32)).collect();
        let cells = Layout::horizontal(col_constraints).split(row_areas[r]);
        for c in 0..cols {
            if out.len() < count {
                out.push(cells[c]);
            }
        }
    }
    out
}

fn draw_header(
    f: &mut TFrame,
    area: Rect,
    t: &Telemetry,
    inv: &Option<Inventory>,
    paused: bool,
) {
    let model = inv
        .as_ref()
        .and_then(|i| i.board_model.clone())
        .unwrap_or_default();
    // board_model now carries the marketing name ("Legion 5 15AKP10") rather than
    // Lenovo's machine-type code ("83F1"), so prefixing "LEGION 5" would say it
    // twice.
    let title = if model.is_empty() || model == "N/A" {
        "LEGION 5".to_string()
    } else {
        model.to_uppercase()
    };

    // A filled banner rather than bare text: it anchors the top of the screen and
    // gives the accent palette somewhere to start.
    let banner = Style::default().bg(theme::BANNER);
    f.render_widget(Paragraph::new(Line::from(Span::raw(""))).style(banner), area);

    let mut spans = vec![
        Span::styled(
            " ⚡ ",
            Style::default()
                .fg(theme::INK)
                .bg(theme::AMBER)
                .add_modifier(Modifier::BOLD),
        ),
        Span::styled(
            format!(" {title} "),
            Style::default()
                .fg(theme::FG)
                .bg(theme::BANNER)
                .add_modifier(Modifier::BOLD),
        ),
    ];

    // Provenance badges: the user should be able to tell at a glance whether the
    // temperature on screen is a real die reading and whether Lenovo's exact
    // power/GPU modes are available, rather than assuming.
    spans.push(Span::styled("  ", banner));
    spans.push(badge("LHM", t.lhm_available));
    spans.push(Span::styled(" ", banner));
    spans.push(badge("EC", t.helper_available));
    spans.push(Span::styled(" ", banner));
    spans.push(badge("FANS", !t.fans.is_empty()));
    if paused {
        spans.push(Span::styled("  ", banner));
        spans.push(Span::styled(
            " PAUSED ",
            Style::default()
                .fg(theme::INK)
                .bg(theme::AMBER)
                .add_modifier(Modifier::BOLD),
        ));
    }

    f.render_widget(Paragraph::new(Line::from(spans)).style(banner), area);

    let uptime = format!("up {} ", widgets::uptime(t.uptime_sec));
    let w = uptime.chars().count() as u16;
    if area.width > w + 2 {
        let right = Rect::new(area.x + area.width - w, area.y, w, 1);
        f.render_widget(
            Paragraph::new(Line::from(Span::styled(
                uptime,
                Style::default().fg(theme::DIM).bg(theme::BANNER),
            ))),
            right,
        );
    }
}

fn badge(text: &str, on: bool) -> Span<'static> {
    let (fg, glyph) = if on {
        (theme::GREEN, "●")
    } else {
        (theme::FAINT, "○")
    };
    Span::styled(
        format!("{glyph}{text}"),
        Style::default().fg(fg).bg(theme::BANNER),
    )
}

/// Threshold alerts. Ordered most severe first and only the top one is shown, so
/// the footer stays a single glanceable line instead of a wall of warnings.
fn alerts(t: &Telemetry) -> Vec<(String, ratatui::style::Color)> {
    let mut out = Vec::new();

    if let (Some(temp), _) = (t.cpu_die_temp_c, ()) {
        if temp >= 95.0 {
            out.push((format!("CPU {temp:.0}°C — thermal limit"), theme::RED));
        } else if temp >= 88.0 {
            out.push((format!("CPU {temp:.0}°C — running hot"), theme::ORANGE));
        }
    }
    if let Some(temp) = t.dgpu_temp_c {
        if t.dgpu_active && temp >= 87.0 {
            out.push((format!("dGPU {temp:.0}°C"), theme::ORANGE));
        }
    }
    if t.batt_critical {
        out.push(("battery critical".into(), theme::RED));
    } else if t.batt_discharging {
        if let Some(p) = t.batt_pct {
            if p <= 10.0 {
                out.push((format!("battery {p:.0}% — plug in"), theme::RED));
            } else if p <= 20.0 {
                out.push((format!("battery {p:.0}%"), theme::AMBER));
            }
        }
    }
    if let Some(p) = t.ram_used_pct {
        if p >= 93.0 {
            out.push((format!("memory {p:.0}%"), theme::ORANGE));
        }
    }
    for d in &t.disks {
        if d.pct >= 95.0 {
            out.push((
                format!("{} {:.0}% full ({:.0}G free)", d.drive, d.pct, d.free_gb),
                theme::ORANGE,
            ));
        }
    }
    if let Some(ssd) = t.ssd_temp_c {
        if ssd >= 70.0 {
            out.push((format!("SSD {ssd:.0}°C"), theme::ORANGE));
        }
    }
    out
}

fn draw_footer(f: &mut TFrame, area: Rect, t: &Telemetry, connected: bool) {
    let alerts = alerts(t);

    let left = if let Some((msg, color)) = alerts.first() {
        let extra = alerts.len() - 1;
        let mut spans = vec![
            Span::styled(" ▲ ", theme::bold(*color)),
            Span::styled(msg.clone(), theme::bold(*color)),
        ];
        if extra > 0 {
            spans.push(Span::styled(format!("  (+{extra} more)"), theme::dim()));
        }
        Line::from(spans)
    } else {
        Line::from(vec![
            Span::styled("q", theme::bold(theme::AMBER)),
            Span::styled(" quit  ", theme::dim()),
            Span::styled("p", theme::bold(theme::AMBER)),
            Span::styled(" pause  ", theme::dim()),
            Span::styled("r", theme::bold(theme::AMBER)),
            Span::styled(" reset history", theme::dim()),
        ])
    };
    f.render_widget(Paragraph::new(left), area);

    let tag = if connected { "● live" } else { "○ waiting" };
    let color = if connected { theme::GREEN } else { theme::DIM };
    let w = tag.chars().count() as u16;
    if area.width > w + 2 {
        let right = Rect::new(area.x + area.width - w - 1, area.y, w, 1);
        f.render_widget(
            Paragraph::new(Line::from(Span::styled(tag, theme::bold(color)))),
            right,
        );
    }
}
