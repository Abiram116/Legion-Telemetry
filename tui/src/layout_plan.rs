//! Deciding what fits, and dropping what does not.
//!
//! The rule this encodes: a panel is either shown at a height where it actually
//! communicates something, or it is not shown at all. Squeezing every panel into
//! whatever space is left produces a screen full of two-row stubs — technically
//! everything is present, but nothing is readable.
//!
//! So each panel declares a `min` (below this it is worthless) and an `ideal`
//! (above this it gains nothing). The planner fills in priority order, drops
//! whole panels that cannot make `min`, and hands leftover rows to the panels
//! that can genuinely use them.

/// Panels, in the order they earn their place on screen.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Panel {
    Compute,
    Thermal,
    History,
    Throughput,
    System,
    Processes,
}

#[derive(Debug, Clone, Copy)]
pub struct Slot {
    pub panel: Panel,
    pub min: u16,
    pub ideal: u16,
    /// Whether extra rows make the panel better (a chart, a longer list) or are
    /// simply wasted on it (a fixed set of key/value rows).
    pub flexible: bool,
}

impl Slot {
    pub fn new(panel: Panel, min: u16, ideal: u16, flexible: bool) -> Self {
        Slot { panel, min, ideal, flexible }
    }
}

/// Fit `slots` (highest priority first) into `height` rows.
///
/// Returns the panels that made the cut with their allotted heights, preserving
/// the input order. Panels that cannot reach `min` are omitted entirely.
pub fn plan(height: u16, slots: &[Slot]) -> Vec<(Panel, u16)> {
    if height == 0 || slots.is_empty() {
        return Vec::new();
    }

    // Take panels in priority order for as long as their minimums all still fit.
    let mut kept: Vec<Slot> = Vec::new();
    let mut used = 0u16;
    for s in slots {
        if used + s.min <= height {
            kept.push(*s);
            used += s.min;
        }
    }
    if kept.is_empty() {
        return Vec::new();
    }

    // Grow towards ideal, priority first, so the most important panel is the one
    // that gets to be comfortable rather than the last one to be laid out.
    let mut heights: Vec<u16> = kept.iter().map(|s| s.min).collect();
    let mut spare = height - used;
    for (i, s) in kept.iter().enumerate() {
        if spare == 0 {
            break;
        }
        let want = s.ideal.saturating_sub(heights[i]).min(spare);
        heights[i] += want;
        spare -= want;
    }

    // Anything still left goes to the flexible panels, split evenly. A chart or a
    // process list keeps getting better with height; a driver table does not.
    if spare > 0 {
        let flex: Vec<usize> = kept
            .iter()
            .enumerate()
            .filter(|(_, s)| s.flexible)
            .map(|(i, _)| i)
            .collect();
        if !flex.is_empty() {
            let each = spare / flex.len() as u16;
            let mut rem = spare % flex.len() as u16;
            for &i in &flex {
                heights[i] += each;
                if rem > 0 {
                    heights[i] += 1;
                    rem -= 1;
                }
            }
        } else {
            // Nothing wants the space; give it to the last panel so the column
            // still reaches the bottom border rather than leaving a gap.
            let last = heights.len() - 1;
            heights[last] += spare;
        }
    }

    kept.iter().map(|s| s.panel).zip(heights).collect()
}

/// How many hero cards to draw, and in how many columns.
///
/// Cards are never compressed below their full six rows of content: at small
/// sizes we show *fewer* cards instead. Priority is CPU, COOLING, BATTERY, GPU —
/// the GPU card is last because on this machine the dGPU is parked most of the
/// time and therefore has the least to say.
pub fn hero_plan(width: u16, height: u16) -> (usize, usize) {
    const CARD_H: u16 = 7;
    // Header, footer, and enough body left over for at least one useful panel.
    const MIN_BODY: u16 = 10;

    let cols = if width >= 104 {
        4
    } else if width >= 54 {
        2
    } else {
        1
    };

    if height < 2 + CARD_H + MIN_BODY {
        return (0, 0);
    }

    // The hero band is a header, not the dashboard, so it defaults to a single
    // row: a narrow terminal shows fewer cards rather than stacking rows and
    // squeezing the panels below into nothing. A second row is only allowed when
    // the body still ends up with a generous budget afterwards.
    let max_rows = 4usize.div_ceil(cols);
    let rows = if height >= 2 + 2 * CARD_H + 20 {
        2.min(max_rows)
    } else {
        1
    };
    (cols, (rows * cols).min(4))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn slots() -> Vec<Slot> {
        vec![
            Slot::new(Panel::Compute, 8, 10, false),
            Slot::new(Panel::Thermal, 6, 10, false),
            Slot::new(Panel::History, 9, 20, true),
            Slot::new(Panel::System, 8, 22, false),
        ]
    }

    #[test]
    fn drops_whole_panels_rather_than_shrinking_below_min() {
        let got = plan(15, &slots());
        // Only Compute (8) fits with Thermal (6) at 14; History needs 9 more.
        assert_eq!(got.len(), 2);
        assert_eq!(got[0].0, Panel::Compute);
        assert_eq!(got[1].0, Panel::Thermal);
        assert!(got.iter().all(|(_, h)| *h >= 6));
    }

    #[test]
    fn every_kept_panel_meets_its_minimum() {
        for h in 0..80u16 {
            for (panel, got_h) in plan(h, &slots()) {
                let want = slots().iter().find(|s| s.panel == panel).unwrap().min;
                assert!(got_h >= want, "{panel:?} got {got_h} < min {want} at height {h}");
            }
        }
    }

    #[test]
    fn never_exceeds_the_available_height() {
        for h in 0..80u16 {
            let total: u16 = plan(h, &slots()).iter().map(|(_, x)| *x).sum();
            assert!(total <= h, "used {total} of {h}");
        }
    }

    #[test]
    fn fills_the_column_when_anything_is_shown() {
        for h in 8..80u16 {
            let got = plan(h, &slots());
            if !got.is_empty() {
                let total: u16 = got.iter().map(|(_, x)| *x).sum();
                assert_eq!(total, h, "left a gap at height {h}");
            }
        }
    }

    #[test]
    fn hero_shows_fewer_cards_rather_than_shorter_ones() {
        // Wide and tall: all four.
        assert_eq!(hero_plan(190, 46), (4, 4));
        // Wide but short: still four across, just one row of them.
        assert_eq!(hero_plan(190, 20).1, 4);
        // Narrow and mid-height: two columns, one row, so two cards.
        assert_eq!(hero_plan(100, 26), (2, 2));
        // Narrow but tall: a second row is affordable, so all four appear.
        assert_eq!(hero_plan(100, 46), (2, 4));
        // Tiny: nothing at all rather than a crushed card.
        assert_eq!(hero_plan(100, 12), (0, 0));
    }
}
