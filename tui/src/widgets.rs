//! Small rendering primitives shared by the panels: sub-cell gauges, the per-core
//! strip, and the value formatters.

use ratatui::style::{Color, Style};
use ratatui::text::{Line, Span};

use crate::theme;

/// Left-to-right eighth blocks give a gauge eight times the horizontal resolution
/// of a plain full-block bar, which matters a lot in a narrow column.
const EIGHTHS: [&str; 9] = ["", "▏", "▎", "▍", "▌", "▋", "▊", "▉", "█"];

/// Vertical eighths, used for the per-core strip and inline sparklines.
const BARS: [char; 9] = [' ', '▁', '▂', '▃', '▄', '▅', '▆', '▇', '█'];

/// Light shade reads as an empty channel the bar runs through, which makes the
/// gauge's full extent obvious without competing with the filled portion.
const TRACK: &str = "░";

/// A filled gauge of exactly `width` cells, drawn in one flat colour.
pub fn gauge(width: usize, pct: Option<f64>, color: Color) -> Vec<Span<'static>> {
    gauge_impl(width, pct, &|_| color)
}

/// A gauge whose colour varies **along its length**, each cell coloured by the
/// value that cell represents. A CPU bar therefore runs green→amber→red as it
/// extends, so severity is legible from the bar's shape and not only from reading
/// the number beside it. Pass any of the scales in [`theme`].
pub fn gauge_scaled(
    width: usize,
    pct: Option<f64>,
    scale: fn(Option<f64>) -> Color,
) -> Vec<Span<'static>> {
    gauge_impl(width, pct, &|frac| scale(Some(frac * 100.0)))
}

fn gauge_impl(
    width: usize,
    pct: Option<f64>,
    color_at: &dyn Fn(f64) -> Color,
) -> Vec<Span<'static>> {
    if width == 0 {
        return Vec::new();
    }
    let Some(pct) = pct else {
        return vec![Span::styled(
            "─".repeat(width),
            Style::default().fg(theme::TRACK),
        )];
    };

    let pct = pct.clamp(0.0, 100.0);
    let eighths = ((pct / 100.0) * width as f64 * 8.0).round() as usize;
    let full = (eighths / 8).min(width);
    let rem = eighths % 8;

    let mut spans: Vec<Span> = Vec::new();

    // Consecutive cells that resolve to the same colour are emitted as one span,
    // so a flat-coloured gauge still costs a single span rather than `width`.
    let mut run_start = 0usize;
    for i in 0..full {
        let here = color_at((i as f64 + 0.5) / width as f64);
        let next = if i + 1 < full {
            Some(color_at((i as f64 + 1.5) / width as f64))
        } else {
            None
        };
        if next != Some(here) {
            spans.push(Span::styled(
                "█".repeat(i - run_start + 1),
                Style::default().fg(here),
            ));
            run_start = i + 1;
        }
    }

    if full < width && rem > 0 {
        spans.push(Span::styled(
            EIGHTHS[rem].to_string(),
            Style::default().fg(color_at((full as f64 + 0.5) / width as f64)),
        ));
    }

    let used = full + usize::from(full < width && rem > 0);
    if used < width {
        spans.push(Span::styled(
            TRACK.repeat(width - used),
            Style::default().fg(theme::TRACK),
        ));
    }
    spans
}

/// A labelled gauge row with a gradient bar; the trailing value is coloured
/// by the reading itself.
///
/// `value_w` right-aligns the trailing figure into a fixed column. Left-aligned
/// values of differing length made the panel look ragged and forced the eye to
/// hunt for each number.
pub fn gauge_row_scaled(
    label: &str,
    label_w: usize,
    bar_w: usize,
    value_w: usize,
    pct: Option<f64>,
    scale: fn(Option<f64>) -> Color,
    value: String,
) -> Line<'static> {
    let mut spans = vec![Span::styled(
        format!("{:<w$} ", label, w = label_w),
        theme::label(),
    )];
    spans.extend(gauge_scaled(bar_w, pct, scale));
    spans.push(Span::styled(
        format!("{:>w$}", value, w = value_w + 2),
        theme::bold(scale(pct)),
    ));
    Line::from(spans)
}

/// Per-logical-processor load as one character per core, each coloured by its own
/// utilisation. On the Ryzen AI 7 350 this is 16 cells wide and shows scheduling
/// behaviour (one pegged core vs. a spread load) that a single average hides.
pub fn core_strip(cores: &[f64]) -> Line<'static> {
    if cores.is_empty() {
        return Line::from(Span::styled("no per-core data", theme::dim()));
    }
    let spans: Vec<Span> = cores
        .iter()
        .map(|&v| {
            let idx = ((v / 100.0) * 8.0).round().clamp(0.0, 8.0) as usize;
            if idx == 0 {
                // A blank for an idle core makes the strip read as a gap rather than
                // as a core, so idle gets a visible-but-faint tick instead.
                Span::styled("·".to_string(), Style::default().fg(theme::FAINT))
            } else {
                Span::styled(
                    BARS[idx].to_string(),
                    Style::default().fg(theme::load(Some(v))),
                )
            }
        })
        .collect();
    Line::from(spans)
}

// ------------------------------------------------------------------ area chart

/// A solid filled area chart, `height` rows tall and `width` columns wide.
///
/// Built from block characters rather than ratatui's Chart widget. Braille markers
/// give fine resolution but render a *dotted* texture when used to fill an area,
/// which is why the earlier charts looked like noise. Vertical eighth-blocks fill
/// solidly and still carry 8x sub-row resolution, so the shape reads instantly.
///
/// Samples are right-aligned: the newest value is always at the right edge, and a
/// short history leaves the left blank instead of being stretched across the plot.
pub fn area_chart(
    values: &[f64],
    width: usize,
    height: usize,
    lo: f64,
    hi: f64,
    color_for: &dyn Fn(f64) -> Color,
) -> Vec<Line<'static>> {
    if width == 0 || height == 0 {
        return Vec::new();
    }

    let take = width.min(values.len());
    let slice = &values[values.len() - take..];
    let pad = width - take;
    let span = if hi > lo { hi - lo } else { 1.0 };

    // Precompute each column's fill in eighths and its colour once, rather than
    // recomputing per row.
    let mut levels: Vec<usize> = Vec::with_capacity(take);
    let mut colors: Vec<Color> = Vec::with_capacity(take);
    for &v in slice {
        let frac = ((v - lo) / span).clamp(0.0, 1.0);
        levels.push((frac * (height * 8) as f64).round() as usize);
        colors.push(color_for(v));
    }

    let mut lines = Vec::with_capacity(height);
    for row in 0..height {
        // Rows are emitted top-down; this column's fill grows from the bottom.
        let floor = (height - 1 - row) * 8;
        let mut spans: Vec<Span> = Vec::new();
        if pad > 0 {
            spans.push(Span::raw(" ".repeat(pad)));
        }

        // Coalesce runs of identical (char, colour) into single spans.
        let mut run = String::new();
        let mut run_color: Option<Color> = None;
        for i in 0..take {
            let cell = levels[i].saturating_sub(floor);
            let ch = if cell >= 8 {
                '█'
            } else if cell == 0 {
                ' '
            } else {
                BARS[cell]
            };
            let color = if ch == ' ' { theme::TRACK } else { colors[i] };
            if run_color != Some(color) && !run.is_empty() {
                spans.push(Span::styled(
                    std::mem::take(&mut run),
                    Style::default().fg(run_color.unwrap_or(theme::TRACK)),
                ));
            }
            run_color = Some(color);
            run.push(ch);
        }
        if !run.is_empty() {
            spans.push(Span::styled(
                run,
                Style::default().fg(run_color.unwrap_or(theme::TRACK)),
            ));
        }
        lines.push(Line::from(spans));
    }
    lines
}

/// Sparkline on a log scale, for quantities that span orders of magnitude.
///
/// Network and disk rates idle in the hundreds of B/s and burst into the MB/s.
/// Linear scaling against the window peak flattens everything below the burst into
/// a dead line, which is exactly what made the THROUGHPUT rows unreadable.
/// log1p compresses the bursts so ordinary traffic still has visible shape.
pub fn sparkline_log(values: &[f64], width: usize, color: Color) -> Vec<Span<'static>> {
    if width == 0 {
        return Vec::new();
    }
    if values.is_empty() {
        return vec![Span::styled(" ".repeat(width), Style::default())];
    }
    let take = width.min(values.len());
    let slice = &values[values.len() - take..];
    let max = slice.iter().copied().fold(0.0_f64, f64::max);
    let denom = (1.0 + max).ln();

    let mut spans: Vec<Span> = Vec::with_capacity(2);
    if take < width {
        spans.push(Span::raw(" ".repeat(width - take)));
    }
    let mut out = String::with_capacity(take);
    for &v in slice {
        let idx = if denom <= 0.0 {
            0
        } else {
            (((1.0 + v.max(0.0)).ln() / denom) * 8.0).round().clamp(0.0, 8.0) as usize
        };
        out.push(BARS[idx]);
    }
    spans.push(Span::styled(out, Style::default().fg(color)));
    spans
}

// ---------------------------------------------------------------- big numerals

/// 4x6 pixel bitmaps, rendered two pixel-rows per text row using half blocks.
/// Storing them as pixels rather than as pre-drawn strings keeps the glyphs
/// consistent and made them easy to get right.
const GLYPH_ROWS: usize = 6;
const GLYPH_COLS: usize = 4;

fn glyph(c: char) -> Option<[&'static str; GLYPH_ROWS]> {
    Some(match c {
        '0' => ["####", "#  #", "#  #", "#  #", "#  #", "####"],
        '1' => [" ###", "  ##", "  ##", "  ##", "  ##", "  ##"],
        '2' => ["####", "   #", "   #", "####", "#   ", "####"],
        '3' => ["####", "   #", "   #", "####", "   #", "####"],
        '4' => ["#  #", "#  #", "#  #", "####", "   #", "   #"],
        '5' => ["####", "#   ", "#   ", "####", "   #", "####"],
        '6' => ["####", "#   ", "#   ", "####", "#  #", "####"],
        '7' => ["####", "   #", "   #", "   #", "   #", "   #"],
        '8' => ["####", "#  #", "#  #", "####", "#  #", "####"],
        '9' => ["####", "#  #", "#  #", "####", "   #", "####"],
        '-' => ["    ", "    ", "    ", "####", "    ", "    "],
        '—' => ["    ", "    ", "    ", "####", "    ", "    "],
        '.' => ["    ", "    ", "    ", "    ", "  ##", "  ##"],
        ' ' => ["    ", "    ", "    ", "    ", "    ", "    "],
        _ => return None,
    })
}

/// Render `text` as three rows of oversized numerals. Unsupported characters are
/// skipped, so callers can pass "47" or "9.5" but should keep units out of it.
pub fn big_number(text: &str) -> [String; 3] {
    let mut out = [String::new(), String::new(), String::new()];
    for ch in text.chars() {
        let Some(bmp) = glyph(ch) else { continue };
        for (row, line) in out.iter_mut().enumerate() {
            let top: Vec<char> = bmp[row * 2].chars().collect();
            let bot: Vec<char> = bmp[row * 2 + 1].chars().collect();
            for col in 0..GLYPH_COLS {
                let t = top.get(col).copied().unwrap_or(' ') == '#';
                let b = bot.get(col).copied().unwrap_or(' ') == '#';
                line.push(match (t, b) {
                    (true, true) => '█',
                    (true, false) => '▀',
                    (false, true) => '▄',
                    (false, false) => ' ',
                });
            }
            line.push(' '); // inter-glyph gap
        }
    }
    out
}

/// Width in cells that [`big_number`] will produce for `text`.
pub fn big_number_width(text: &str) -> usize {
    text.chars().filter(|c| glyph(*c).is_some()).count() * (GLYPH_COLS + 1)
}

// ------------------------------------------------------------------ formatters

pub fn opt_f(v: Option<f64>, decimals: usize, suffix: &str) -> String {
    match v {
        Some(x) => format!("{:.*}{}", decimals, x, suffix),
        None => "—".to_string(),
    }
}

/// Bytes per second in human units. Uses decimal MB/s because that is what every
/// other network and disk tool reports.
pub fn rate(bps: Option<f64>) -> String {
    let Some(b) = bps else { return "—".into() };
    if b < 1000.0 {
        format!("{:.0} B/s", b)
    } else if b < 1_000_000.0 {
        format!("{:.1} KB/s", b / 1000.0)
    } else if b < 1_000_000_000.0 {
        format!("{:.1} MB/s", b / 1_000_000.0)
    } else {
        format!("{:.2} GB/s", b / 1_000_000_000.0)
    }
}

pub fn mib(mb: Option<f64>) -> String {
    let Some(m) = mb else { return "—".into() };
    if m >= 1024.0 {
        format!("{:.1}G", m / 1024.0)
    } else {
        format!("{:.0}M", m)
    }
}

pub fn uptime(secs: Option<i64>) -> String {
    let Some(s) = secs else { return "—".into() };
    let (d, h, m) = (s / 86400, (s % 86400) / 3600, (s % 3600) / 60);
    if d > 0 {
        format!("{d}d {h}h {m}m")
    } else {
        format!("{h}h {m}m")
    }
}

pub fn minutes_left(secs: Option<i64>) -> Option<String> {
    let s = secs?;
    if s <= 0 {
        return None;
    }
    Some(format!("{}h {:02}m", s / 3600, (s % 3600) / 60))
}
