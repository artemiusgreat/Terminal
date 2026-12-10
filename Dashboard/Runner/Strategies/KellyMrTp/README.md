# KellyMrTp — ES winner from the averaging search

## Why this exists

The averaging search (`tick-analysis/12_averaging_search.md`, 549
combinations on the real ES/NQ ticks) found one combination that works on
ES: **ez1.5_w120_kelly_mean_tp10_cap5**. This is its C# implementation in
the Runner, following the Ou60 pattern. It is NOT Ou60: Ou60 enters at 2σ
with martingale 1/2/4 adds and exits only at the mean or a 5σ cap; this
one enters at 1.5σ from a 120-min mean, adds +1 per +0.5σ (Kelly-linear,
cap 4), and exits at a +10-tick take-profit first.

## Rules

Symbol ES. 1-min bars built from ticks: bar close = last tick mid in the
minute bucket, `barMin = t / 60000000000L`.

- Rolling 120-bar window of 1-min bar closes; warm-up: no trading until
  120 bars have closed.
- `mu` = mean of the last 120 bar closes.
- `sigma_1min` = population std of the bar-to-bar price changes within the
  window (119 diffs between the 120 closes).
- `kappa` FIXED = ln(2)/60 per minute (half-life 60 min).
  `sigma_stat = sigma_1min / sqrt(2*kappa)`.
- Signals are evaluated **once per bar, at the bar close**, using the
  completed bar's close as the price (`d = barClose - mu`).
- Entry (only when flat): `d >= +1.5*sigma_stat` → SHORT 1;
  `d <= -1.5*sigma_stat` → LONG 1.
- Adds (Kelly-linear, +1 per +0.5σ adverse, cap 4 total): while holding,
  at |z| = 2.0, 2.5, 3.0 add 1 contract each. One add at most per bar;
  each add is a separate `OpenPosition` call and fires once per level
  per trade.
- Exits, checked each bar in this order: (1) cap at |z| >= 5σ (adverse)
  → close; (2) take-profit +10 ticks (+2.5 pts) from the volume-weighted
  average ENTRY BAR-CLOSE MID → close; (3) mean reversion (d crosses 0)
  → close. No add on a bar where an exit fires. The TP decision uses the
  average entry bar-close mid (as the search and its tick-level replay
  do), NOT the fill price.
- End of data: flatten on the last completable bar, like `CarverMrBase` —
  the host's end-of-stream flatten cannot fill.
- No session filter, no vol filter, no SL/TP brackets, no trend gate.
- `IForcedFlatAware`: resets position state to flat.

## Files

- `KellyMrTpStrategy.cs` — strategy logic

## Parameters

| Param | Value |
|---|---|
| Window | 120 min (1-min bars) |
| Entry | ±1.5σ_stat |
| Adds | +1 per +0.5σ adverse (2.0 / 2.5 / 3.0σ), cap 4 contracts |
| Take-profit | +10 ticks (+2.5 pts) from avg entry bar-close mid |
| Cap | 5σ |
| Exit | TP → mean reversion (z crosses 0) |
| Commission | $1 per contract per order |

## Search results (real ticks, 2026-06-30 → 2026-07-17)

Bar-level model (mid ± half-spread fills): **+$13,794, 113 trades, win
0.91, PF 2.96**, half 1 +$5,125, half 2 +$8,669, placebo rank 0.99.
Exact tick-level replay (`12_tick_verify.py`): **+$13,425, 113 trades**
(−2.7% vs bar-level — not a fill artefact; survives doubled spread at
+$11,919).

Caveat (from the search report): the edge is real on ES but
regime-dependent — every finalist lost on NQ half 1 (NQ fell ~1,014 pts
while ES was flat). This C# run is the ES implementation only; NQ
results are ignored per the comparison task.
