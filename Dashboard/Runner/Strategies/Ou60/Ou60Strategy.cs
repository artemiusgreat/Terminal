using Core.Enums;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Runner.Strategies.Ou60
{
  /// <summary>
  /// Ou60: OU mean reversion with FIXED 60-minute half-life.
  ///
  /// This is the tradable version of the parent's simulation study
  /// (kelly_martingale_sim.py): a fixed-horizon mean-reversion fade on 1-min
  /// bars, with martingale 1/2/4 averaging. It is NOT OuStrategy: that one is
  /// a 60-minute rolling-window Bollinger fade (fixed 1.5-sigma entry, 20-tick
  /// SL / 10-tick TP, 1 lot, night-session only) whose "60 min" is the
  /// rolling-window length, not a half-life, and whose OU refit is
  /// diagnostics only (Kelly sizing removed, 1 lot fixed, fitted half-life).
  ///
  /// Rules (symbol ES, 1-min bars; bar close = last tick mid in the minute
  /// bucket, barMin = t / 60000000000L):
  /// - Rolling 60-bar window of 1-min bar closes; warm-up: no trading until
  ///   60 bars have closed.
  /// - mu = mean of the last 60 bar closes.
  /// - sigma_1min = population std of the bar-to-bar price changes within
  ///   the window (59 diffs between the 60 closes; the "last 60 changes"
  ///   would need 61 closes, one bar more than the warm-up allows).
  /// - kappa FIXED = ln(2)/60 per minute (half-life 60 min).
  ///   sigma_stat = sigma_1min / sqrt(2*kappa). With sigma_1min ~= 1.52 pts
  ///   this is ~= 10 pts, so entries at +/-20/30/40 pts and cap at +/-50 pts
  ///   -- the same scale as the simulation study.
  /// - Signals are evaluated ONCE per bar, at the bar close, using the
  ///   completed bar's close as the price (d = barClose - mu). This mirrors
  ///   the simulation (one decision per bar) and CarverMrBase's pattern;
  ///   evaluating on every tick would be a different, more responsive
  ///   strategy.
  /// - Entry (only when flat): d &gt;= +2*sigma_stat -&gt; SHORT 1; d &lt;=
  ///   -2*sigma_stat -&gt; LONG 1.
  /// - Adds (while holding, martingale 1/2/4): SHORT and d &gt;= +3*sigma_stat
  ///   -&gt; add 2 (total 3); SHORT and d &gt;= +4*sigma_stat -&gt; add 4
  ///   (total 7). Symmetric for LONG. Each add is a separate OpenPosition
  ///   call and fires once per level per trade.
  /// - Exit (while holding): SHORT and d &lt;= 0 (mid back to mu) -&gt; close
  ///   (reversion win); SHORT and d &gt;= +5*sigma_stat -&gt; close (cap
  ///   loss). Symmetric for LONG. Exits are checked before adds, so the cap
  ///   takes precedence over the +4-sigma add.
  /// - End of data: flatten on the last completable bar (the bar completed
  ///   by the first tick of the final minute bucket), like CarverMrBase --
  ///   the host's end-of-stream flatten cannot fill.
  /// - No session filter, no SL/TP brackets, no trend gate.
  ///
  /// Fill semantics (SimGateway, verified against the Carver run log):
  /// an order sent on tick T executes on tick T+1 at T+1's bid/ask for
  /// entries/adds; a close executes on T+1 but at T's bid/ask (the price
  /// stored in the position) with Time = T+1. See README.md.
  /// </summary>
  public sealed class Ou60Strategy : IStrategy, IForcedFlatAware
  {
    readonly StrategyContext _ctx;

    const string Sym = "ES";

    /// <summary>Fixed half-life 60 min: kappa = ln(2)/60 per minute.</summary>
    const double KappaPerMin = 0.6931471805599453 / 60.0;

    const int WindowBars = 60;
    const long BarNs = 60000000000L; // 1 minute in ns

    // 1-min bar under construction (close = last tick mid)
    long _lastBarMin = -1;
    double _barClose;
    int _barN;

    // Rolling window of the last 60 bar closes
    readonly Queue<double> _closes = new();
    double _closeSum;

    int _pos;       // signed contracts held (strategy's view)
    int _addLevel;  // 0 = no adds fired, 1 = 3-sigma add fired, 2 = 4-sigma add fired

    public Ou60Strategy(StrategyContext ctx) { _ctx = ctx; }

    public void OnForcedFlat() { _pos = 0; _addLevel = 0; }

    public async Task OnTickAsync(StrategyTick tick)
    {
      if (tick.Symbol != Sym) return;

      var barMin = tick.TimeNs / BarNs;
      if (barMin != _lastBarMin)
      {
        // The bar being completed is the last one that can ever complete if
        // the tick completing it sits in the final minute bucket of the file.
        var lastCompletable = _ctx.DataEndNs > 0 && barMin >= _ctx.DataEndNs / BarNs;
        if (_lastBarMin >= 0 && _barN > 0) await OnBarCloseAsync(lastCompletable);
        _lastBarMin = barMin; _barClose = tick.Mid; _barN = 1;
      }
      else { _barClose = tick.Mid; _barN++; }
    }

    async Task OnBarCloseAsync(bool lastCompletable)
    {
      // Push the completed bar's close into the rolling window.
      _closes.Enqueue(_barClose);
      _closeSum += _barClose;
      if (_closes.Count > WindowBars) _closeSum -= _closes.Dequeue();

      // End of data: flatten here so the close fills on real ticks during
      // the final minute (the host's end-of-stream flatten cannot fill).
      if (lastCompletable)
      {
        if (_pos != 0)
        {
          await _ctx.ClosePosition();
          _pos = 0; _addLevel = 0;
        }
        return;
      }

      if (_closes.Count < WindowBars) return; // warm-up: need 60 bars

      var closes = _closes.ToArray();
      var mu = _closeSum / WindowBars;

      // sigma_1min: population std of the bar-to-bar changes within the
      // window (59 diffs between the 60 closes).
      double sumD = 0, sumD2 = 0;
      for (int i = 1; i < closes.Length; i++)
      {
        var diff = closes[i] - closes[i - 1];
        sumD += diff; sumD2 += diff * diff;
      }
      var nD = closes.Length - 1;
      var meanD = sumD / nD;
      var varD = sumD2 / nD - meanD * meanD;
      if (varD < 0) varD = 0;
      var sigma1 = Math.Sqrt(varD);
      if (double.IsNaN(sigma1) || sigma1 <= 0) return;

      var sigmaStat = sigma1 / Math.Sqrt(2 * KappaPerMin);
      var d = _barClose - mu;

      if (_pos != 0)
      {
        if (_pos > 0) // LONG
        {
          // Exits first: reversion win (d >= 0) or cap loss (d <= -5 sigma).
          if (d >= 0 || d <= -5 * sigmaStat)
          {
            await _ctx.ClosePosition();
            _pos = 0; _addLevel = 0;
            return;
          }
          // Adds: 3-sigma then 4-sigma, once per level per trade.
          if (_addLevel == 0 && d <= -3 * sigmaStat)
          {
            if (await _ctx.OpenPosition(Sym, OrderSideEnum.Long, 2)) { _pos += 2; _addLevel = 1; }
          }
          else if (_addLevel == 1 && d <= -4 * sigmaStat)
          {
            if (await _ctx.OpenPosition(Sym, OrderSideEnum.Long, 4)) { _pos += 4; _addLevel = 2; }
          }
        }
        else // SHORT
        {
          // Exits first: reversion win (d <= 0) or cap loss (d >= +5 sigma).
          if (d <= 0 || d >= 5 * sigmaStat)
          {
            await _ctx.ClosePosition();
            _pos = 0; _addLevel = 0;
            return;
          }
          // Adds: 3-sigma then 4-sigma, once per level per trade.
          if (_addLevel == 0 && d >= 3 * sigmaStat)
          {
            if (await _ctx.OpenPosition(Sym, OrderSideEnum.Short, 2)) { _pos -= 2; _addLevel = 1; }
          }
          else if (_addLevel == 1 && d >= 4 * sigmaStat)
          {
            if (await _ctx.OpenPosition(Sym, OrderSideEnum.Short, 4)) { _pos -= 4; _addLevel = 2; }
          }
        }
        return;
      }

      // Flat: entries.
      if (d >= 2 * sigmaStat)
      {
        if (await _ctx.OpenPosition(Sym, OrderSideEnum.Short, 1)) { _pos = -1; _addLevel = 0; }
      }
      else if (d <= -2 * sigmaStat)
      {
        if (await _ctx.OpenPosition(Sym, OrderSideEnum.Long, 1)) { _pos = 1; _addLevel = 0; }
      }
    }
  }
}
