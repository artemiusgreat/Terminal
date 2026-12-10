# Ou60 — OU mean reversion with FIXED 60-minute half-life

## Why this exists (Task 1 finding)

An OU strategy already exists (`Strategies/Ou/OuStrategy.cs`), but it is NOT
this one:

- `OuStrategy` is a **60-minute rolling-window Bollinger fade**: fixed 1.5σ
  entry on a 60-min rolling tick window, 20-tick SL / 10-tick TP, 1 lot,
  night-session only (entries 18:00–09:30 ET, flat through the 16:00–18:00
  halt). Its "60 min" is the rolling-window length, **not** a half-life.
- Its OU refit (every 15 min on 1-min bars, `OrnsteinUhlenbeck.Fit`) is
  **diagnostics only**: the entry distance stays the fixed 1.5σ band, Kelly
  sizing was removed (`ouContracts = 1`), it trades 1 lot fixed, and the
  fitted half-life is whatever the AR(1) gives — not fixed at 60 min.

`Ou60` is the tradable version of the simulation study
(`kelly_martingale_sim.py` in the parent's analysis): a fixed-horizon
mean-reversion fade with a **fixed** 60-min half-life, 2σ entry, martingale
1/2/4 averaging, exit at the mean, 5σ cap.

## Rules

Symbol ES. 1-min bars built from ticks: bar close = last tick mid in the
minute bucket, `barMin = t / 60000000000L`.

- Rolling 60-bar window of 1-min bar closes; warm-up: no trading until 60
  bars have closed.
- `mu` = mean of the last 60 bar closes.
- `sigma_1min` = population std of the bar-to-bar price changes within the
  window — 59 diffs between the 60 closes. (The "last 60 changes" would need
  61 closes, one bar more than the warm-up allows; the 59-vs-60 difference
  moves `sigma_stat` by <1%.)
- `kappa` FIXED = ln(2)/60 per minute (half-life 60 min).
  `sigma_stat = sigma_1min / sqrt(2*kappa)`. With `sigma_1min` ≈ 1.52 pts
  this is ≈ 10 pts, so entries at ±20/±30/±40 pts and cap at ±50 pts — the
  same scale as the simulation study.
- Signals are evaluated **once per bar, at the bar close**, using the
  completed bar's close as the price (`d = barClose - mu`). This mirrors the
  simulation (one decision per bar) and `CarverMrBase`'s pattern.
  Evaluating on every tick would be a different, more responsive strategy.
- Entry (only when flat): `d >= +2*sigma_stat` → SHORT 1;
  `d <= -2*sigma_stat` → LONG 1.
- Adds (while holding, martingale 1/2/4): SHORT and `d >= +3*sigma_stat` →
  add 2 (total 3); SHORT and `d >= +4*sigma_stat` → add 4 (total 7).
  Symmetric for LONG. Each add is a separate `OpenPosition` call and fires
  once per level per trade.
- Exit (while holding): SHORT and `d <= 0` (mid back to `mu`) → close
  (reversion win); SHORT and `d >= +5*sigma_stat` → close (cap loss).
  Symmetric for LONG. Exits are checked before adds, so the cap takes
  precedence over the +4σ add.
- End of data: flatten on the last completable bar (the bar completed by the
  first tick of the final minute bucket), like `CarverMrBase` — the host's
  end-of-stream flatten cannot fill.
- No session filter, no SL/TP brackets, no trend gate.
- `IForcedFlatAware`: resets position state to flat.

## Fill semantics (SimGateway) — verified against the Carver run log

Read from `Gateways/Simulation/Libs/Grains/ConnectionGrain.cs`,
`OrdersGrain.cs`, `PositionsGrain.cs`, and confirmed empirically on
`~/workspace/runner-carverfastrm.log` (28 close records: exit price matched
the decision tick in all 28 cases, 18 of them also matching the execution
tick because the price had not moved; profit formula matched 17/17 full
closes):

- Tick flow per tick T: `ordersGrain.Tap` (execute pending orders at T's
  prices) → `positionsGrain.Tap` (update stored price + Balance) →
  `observer.StreamInstrument` (strategy acts, may send an order).
- An order sent on tick T is only **stored** (Time = T, Price = T's
  bid/ask). It executes on tick **T+1**, in `ordersGrain.Tap`.
- **Entry/add fill:** `AveragePrice` = T+1's ask (long) / bid (short),
  `Time` = T+1. I.e. entries fill at the NEXT tick's bid/ask.
- **Close fill:** the transaction's `ExitPrice` = the price stored in the
  position = **T's** bid (long close) / ask (short close), i.e. the
  decision tick's price; `Time` = T+1. Asymmetric with entries, but that
  is what the code does (`PositionsGrain.Decrease` reads
  `Price(order)` from the existing position, last updated by the previous
  tick's `positionsGrain.Tap`).
- **Profit** per closed trade: `amount * (exit - entry) * dir * 50
  - 2 * amount * 1.0` (ES leverage 50, commission $1/contract, charged
  twice — entry + exit). The Balance is computed at the last
  `positionsGrain.Tap` before the close decision, i.e. at T's price.
- **Adds:** `Increase` sets the position's `AveragePrice` to the
  volume-weighted average of the old avg and the new fill. A transaction
  record is ALSO stored for the increased position (`response.Data`):
  `Amount` = new total, `EntryPrice` = new avg, `Time` = the original
  entry time (inherited), `ExitPrice` = null, `Profit` = the position's
  Balance as computed at the last Tap BEFORE the add (stale: old amount,
  old avg, decision tick's price). These records are not closed trades.
- **Partial-close quirk (Carver only, not Ou60):** on a partial close the
  transaction record shows the closed amount but its Profit is the Balance
  of the FULL position (11/28 Carver closes had Profit exactly 2× the
  formula for the recorded amount). Ou60 always closes the full position,
  so this does not occur here.
- The Runner's `Score` metrics (Gain $, win rate, profit factor, Sharpe)
  are computed over ALL transaction records with non-null Profit,
  INCLUDING the add records with their stale Balances — so the reported
  Gain $ is not the sum of closed-trade PnL alone. The cross-validation
  report (`tick-analysis/11_ou60_crossvalidation.md`) separates the two.
- The strategy only sees spread-filtered ticks (`(ask-bid)/0.25 <= 3`,
  applied in `Program.OnTick`), but order execution (`Tap`) runs on
  EVERY file tick, so a fill can land on a tick the strategy never saw.
  Bars are built only from spread-filtered ticks.
