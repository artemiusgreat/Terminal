using Core.Enums;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Runner.Strategies.KellyMrTp
{
  /// <summary>
  /// KellyMrTp: the ES winner from the averaging search
  /// (tick-analysis/12_averaging_search.md): ez1.5_w120_kelly_mean_tp10_cap5.
  ///
  /// A 60-minute-reversal fade on 1-min bars: enter at 1.5 sigma from a
  /// trailing 120-min mean, add +1 contract per further 0.5 sigma of adverse
  /// deviation (Kelly-linear sizing, cap 4 contracts), exit at a +10-tick
  /// take-profit or on mean reversion, with a 5-sigma cap. This is the
  /// combination that made +$13,794 on 113 ES trades in the search
  /// (bar-level) and +$13,425 in the exact tick-level replay.
  ///
  /// Rules (symbol ES, 1-min bars; bar close = last tick mid in the minute
  /// bucket, barMin = t / 60000000000L), following the Ou60Strategy pattern:
  /// - Rolling 120-bar window of 1-min bar closes; warm-up: no trading
  ///   until 120 bars have closed.
  /// - mu = mean of the last 120 bar closes.
  /// - sigma_1min = population std of the bar-to-bar price changes within
  ///   the window (119 diffs between the 120 closes).
  /// - kappa FIXED = ln(2)/60 per minute (half-life 60 min).
  ///   sigma_stat = sigma_1min / sqrt(2*kappa).
  /// - Signals are evaluated ONCE per bar, at the bar close, using the
  ///   completed bar's close as the price (d = barClose - mu). This mirrors
  ///   the search's simulate() and the tick-level replay (12_tick_verify.py);
  ///   evaluating on every tick would be a different strategy.
  /// - Entry (only when flat): d &gt;= +1.5*sigma_stat -&gt; SHORT 1;
  ///   d &lt;= -1.5*sigma_stat -&gt; LONG 1.
  /// - Adds (Kelly-linear, +1 per +0.5 sigma adverse, cap 4 total): while
  ///   holding, at |z| = 2.0, 2.5, 3.0 add 1 contract each. One add at most
  ///   per bar; each add is a separate OpenPosition call and fires once per
  ///   level per trade.
  /// - Exits, checked each bar in this order: (1) cap at |z| &gt;= 5 sigma
  ///   (adverse) -&gt; close; (2) take-profit +10 ticks (+2.5 pts) from the
  ///   volume-weighted average ENTRY BAR-CLOSE MID -&gt; close; (3) mean
  ///   reversion (d crosses 0) -&gt; close. No add on a bar where an exit
  ///   fires. The TP decision uses the average entry bar-close mid (as the
  ///   search and the tick-level replay do), NOT the fill price.
  /// - End of data: flatten on the last completable bar (the bar completed
  ///   by the first tick of the final minute bucket), like CarverMrBase --
  ///   the host's end-of-stream flatten cannot fill.
  /// - No session filter, no vol filter, no SL/TP brackets, no trend gate.
  ///
  /// Fill semantics (SimGateway, verified in 11_ou60_crossvalidation.md):
  /// an order sent on tick T executes on tick T+1 at T+1's bid/ask for
  /// entries/adds; a close executes on T+1 but at T's bid/ask (the price
  /// stored in the position) with Time = T+1.
  /// </summary>
  public sealed class KellyMrTpStrategy : IStrategy, IForcedFlatAware
  {
    readonly StrategyContext _ctx;

    const string Sym = "ES";

    /// <summary>Fixed half-life 60 min: kappa = ln(2)/60 per minute.</summary>
    const double KappaPerMin = 0.6931471805599453 / 60.0;

    const int WindowBars = 120;
    const double EntryZ = 1.5;
    const double CapZ = 5.0;
    const double TpPts = 10 * 0.25; // +10 ticks = +2.5 pts from avg entry mid
    const long BarNs = 60000000000L; // 1 minute in ns

    /// <summary>Kelly adds: +1 contract at each further +0.5 sigma adverse.</summary>
    static readonly double[] AddOffsets = { 0.5, 1.0, 1.5 };

    // 1-min bar under construction (close = last tick mid)
    long _lastBarMin = -1;
    double _barClose;
    int _barN;

    // Rolling window of the last 120 bar closes
    readonly Queue<double> _closes = new();
    double _closeSum;

    int _pos;       // signed contracts held (strategy's view)
    int _addLevel;  // 0 = no adds fired, 1..3 = adds fired (cap 4 contracts)

    // Average ENTRY BAR-CLOSE MID (decision basis for the TP), tracked
    // separately from the fill-based average price. Legs are (mid, amount).
    readonly List<(double mid, int amt)> _legsMid = new();
    double _avgEntryMid = double.NaN;

    public KellyMrTpStrategy(StrategyContext ctx) { _ctx = ctx; }

    public void OnForcedFlat()
    {
      _pos = 0; _addLevel = 0;
      _legsMid.Clear(); _avgEntryMid = double.NaN;
    }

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
          ResetPosition();
        }
        return;
      }

      if (_closes.Count < WindowBars) return; // warm-up: need 120 bars

      var closes = _closes.ToArray();
      var mu = _closeSum / WindowBars;

      // sigma_1min: population std of the bar-to-bar changes within the
      // window (119 diffs between the 120 closes).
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
          // Exits first, in order: cap, take-profit, mean reversion.
          if (d <= -CapZ * sigmaStat
              || (!double.IsNaN(_avgEntryMid) && _barClose >= _avgEntryMid + TpPts)
              || d >= 0)
          {
            await _ctx.ClosePosition();
            ResetPosition();
            return;
          }
          // Adds: +1 at each further +0.5 sigma adverse, one per bar.
          if (_addLevel < AddOffsets.Length)
          {
            var thresh = (EntryZ + AddOffsets[_addLevel]) * sigmaStat;
            if (d <= -thresh)
            {
              if (await _ctx.OpenPosition(Sym, OrderSideEnum.Long, 1))
              {
                _pos += 1; _addLevel++;
                _legsMid.Add((_barClose, 1));
                RecalcAvgEntryMid();
              }
            }
          }
        }
        else // SHORT
        {
          // Exits first, in order: cap, take-profit, mean reversion.
          if (d >= CapZ * sigmaStat
              || (!double.IsNaN(_avgEntryMid) && _barClose <= _avgEntryMid - TpPts)
              || d <= 0)
          {
            await _ctx.ClosePosition();
            ResetPosition();
            return;
          }
          // Adds: +1 at each further +0.5 sigma adverse, one per bar.
          if (_addLevel < AddOffsets.Length)
          {
            var thresh = (EntryZ + AddOffsets[_addLevel]) * sigmaStat;
            if (d >= thresh)
            {
              if (await _ctx.OpenPosition(Sym, OrderSideEnum.Short, 1))
              {
                _pos -= 1; _addLevel++;
                _legsMid.Add((_barClose, 1));
                RecalcAvgEntryMid();
              }
            }
          }
        }
        return;
      }

      // Flat: entries.
      if (d >= EntryZ * sigmaStat)
      {
        if (await _ctx.OpenPosition(Sym, OrderSideEnum.Short, 1))
        {
          _pos = -1; _addLevel = 0;
          _legsMid.Clear(); _legsMid.Add((_barClose, 1));
          _avgEntryMid = _barClose;
        }
      }
      else if (d <= -EntryZ * sigmaStat)
      {
        if (await _ctx.OpenPosition(Sym, OrderSideEnum.Long, 1))
        {
          _pos = 1; _addLevel = 0;
          _legsMid.Clear(); _legsMid.Add((_barClose, 1));
          _avgEntryMid = _barClose;
        }
      }
    }

    void RecalcAvgEntryMid()
    {
      double tot = 0, sum = 0;
      foreach (var (mid, amt) in _legsMid) { tot += amt; sum += mid * amt; }
      _avgEntryMid = tot > 0 ? sum / tot : double.NaN;
    }

    void ResetPosition()
    {
      _pos = 0; _addLevel = 0;
      _legsMid.Clear(); _avgEntryMid = double.NaN;
    }
  }
}
