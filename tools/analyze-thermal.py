#!/usr/bin/env python3
"""Quantify how each thermal sensor responded to the load in verify-cpu-sensor.sh.

Reports, per sensor: idle baseline, peak under load, excursion, and how quickly it
got most of the way there. A die sensor shows a large excursion with a short rise
time; a chassis sensor shows a small excursion with a long one.

Also reports Pearson correlation against CPU load, computed over a lag-corrected
window, since a sensor physically coupled to the die tracks load closely while one
buried in the case does not.
"""

import json
import sys
from statistics import mean


def pearson(xs, ys):
    """Correlation coefficient. Returns None when a series is constant, because
    the coefficient is undefined there rather than zero."""
    n = min(len(xs), len(ys))
    if n < 3:
        return None
    xs, ys = xs[:n], ys[:n]
    mx, my = mean(xs), mean(ys)
    sxy = sum((x - mx) * (y - my) for x, y in zip(xs, ys))
    sxx = sum((x - mx) ** 2 for x in xs)
    syy = sum((y - my) ** 2 for y in ys)
    if sxx <= 0 or syy <= 0:
        return None
    return sxy / (sxx * syy) ** 0.5


def rise_time(series, t0, baseline, peak, frac=0.632):
    """Time to reach `frac` of the total excursion — the time constant tau for a
    first-order thermal response. Small tau = low thermal mass = close to the die."""
    if peak - baseline < 1.0:
        return None
    target = baseline + frac * (peak - baseline)
    for t, v in series:
        if t >= t0 and v >= target:
            return t - t0
    return None


def main():
    path = sys.argv[1]
    baseline_s = float(sys.argv[2])
    load_s = float(sys.argv[3])

    rows = []
    with open(path) as fh:
        for line in fh:
            line = line.strip()
            if not line:
                continue
            try:
                rows.append(json.loads(line))
            except json.JSONDecodeError:
                continue

    if not rows:
        print("no samples")
        return 1

    t0 = rows[0]["t"] / 1000.0
    load_start, load_end = baseline_s, baseline_s + load_s

    # series[name] = list of (elapsed_seconds, value)
    series = {}

    def add(name, t, v):
        if v is None:
            return
        series.setdefault(name, []).append((t, float(v)))

    for r in rows:
        t = r["t"] / 1000.0 - t0
        add("CPU load %", t, r.get("cpu_load"))
        add("TZ01 chassis", t, r.get("cpu_skin_temp_c"))
        for s in r.get("ec_sensors") or []:
            add(f"EC zone {s['id']}", t, s.get("c"))
        for i, f in enumerate(r.get("fans") or []):
            add(f"Fan {i + 1} rpm", t, f.get("rpm"))
        add("SSD", t, r.get("ssd_temp_c"))

    def window(name, lo, hi):
        return [v for t, v in series.get(name, []) if lo <= t < hi]

    load_ref = window("CPU load %", load_start + 3, load_end)
    idle_load = window("CPU load %", 0, load_start)
    print()
    print(f"CPU load: idle {mean(idle_load):.0f}%  ->  under load {mean(load_ref):.0f}%")
    print()

    hdr = f"{'sensor':<16}{'idle':>8}{'peak':>8}{'delta':>8}{'tau(s)':>8}{'r vs load':>11}"
    print(hdr)
    print("-" * len(hdr))

    verdict_rows = []
    for name, pts in series.items():
        if name in ("CPU load %",):
            continue
        idle = window(name, 0, load_start)
        during = window(name, load_start, load_end)
        if not idle or not during:
            continue
        base = mean(idle)
        peak = max(during)
        delta = peak - base
        tau = rise_time(pts, load_start, base, peak)

        # Correlate on the load window only; the cooldown tail would otherwise
        # reward slow sensors for lagging.
        vals = [v for t, v in pts if load_start <= t < load_end]
        ref = [v for t, v in series["CPU load %"] if load_start <= t < load_end]
        r = pearson(vals, ref)

        print(
            f"{name:<16}{base:>8.1f}{peak:>8.1f}{delta:>+8.1f}"
            f"{('%.0f' % tau) if tau is not None else '—':>8}"
            f"{('%+.2f' % r) if r is not None else '—':>11}"
        )
        if "rpm" not in name:
            verdict_rows.append((name, delta, tau))

    print()
    temps = [v for v in verdict_rows if v[1] is not None]
    if temps:
        temps.sort(key=lambda x: -x[1])
        best, best_delta, best_tau = temps[0]
        print(f"Largest excursion: {best} ({best_delta:+.1f} C", end="")
        if best_tau is not None:
            print(f", tau {best_tau:.0f}s)")
        else:
            print(")")
        for name, delta, tau in temps[1:]:
            ratio = best_delta / delta if delta > 0.05 else float("inf")
            print(f"  vs {name}: {delta:+.1f} C  ({ratio:.1f}x smaller swing)")
    return 0


if __name__ == "__main__":
    sys.exit(main())
