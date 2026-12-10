using Canvas.Core.Services;
using Core.Conventions;
using Core.Enums;
using Core.Groups;
using Core.Models;
using Core.Services;
using Estimator.Models;
using Estimator.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Newtonsoft.Json;
using Orleans;
using Orleans.Configuration;
using Orleans.Hosting;
using Orleans.Providers;
using Orleans.Serialization;
using Simulation;
using Simulation.Models;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Runner.Strategies.CarverFastMr;
using Runner.Strategies.ConnorsPctB;
using Runner.Strategies.KeltnerMr;
using Runner.Strategies.LeadLag;
using Runner.Strategies.Ou;
using Runner.Strategies.Ou60;
using Runner.Strategies.Supertrend;
using Runner.Strategies.TsMomentum;
using Runner.Strategies.WilliamsR;
using Runner.Strategies.KellyMrTp;
using Runner.Strategies.CarverSpread;

namespace Runner
{
  internal class Program
  {
    static async Task Main(string[] args)
    {
      var builder = WebApplication.CreateBuilder(args);

      builder.Configuration
        .SetBasePath(AppContext.BaseDirectory)
        .AddJsonFile("appsettings.json", optional: false, reloadOnChange: true)
        .AddJsonFile($"appsettings.{builder.Environment.EnvironmentName}.json", optional: true, reloadOnChange: true)
        .AddEnvironmentVariables()
        .AddCommandLine(args);

      var setup = builder.Configuration;

      builder.Host.UseOrleans(orleans =>
      {
        orleans.UseLocalhostClustering();
        orleans.AddMemoryGrainStorageAsDefault();
        orleans.AddMemoryStreams<DefaultMemoryMessageBodySerializer>(nameof(Message));
        orleans.AddMemoryGrainStorage("PubSubStore");
        // orleans.AddDashboard(); // disabled: headless backtest, dashboard is pure overhead
        orleans.Configure<GrainCollectionOptions>(options =>
        {
          options.CollectionAge = TimeSpan.FromDays(100);
          options.CollectionQuantum = TimeSpan.FromDays(1);
          options.DeactivationTimeout = TimeSpan.FromDays(1);
        });

        orleans.ConfigureServices(services =>
        {
          var converter = new ConversionService();

          services.AddSingleton(converter.MessageOptions);
          services.AddSerializer(serBuilder => serBuilder.AddMessagePackSerializer(
            o => true,
            o => true,
            o => o.Configure(options => options.SerializerOptions = converter.MessageOptions)));
        });
      });

      builder.Services.AddSingleton<StrategyContext>();
      builder.Services.AddSingleton<IStrategy, WilliamsRStrategy>();
      builder.Services.AddSingleton<Strategy>();
      builder.Services.AddSingleton<StateService>();
      builder.Services.AddSingleton<SchedulerService>();
      //builder.Services.AddSingleton(o => new LogService("D:/Code/NET/Terminal/Logs"));

      var app = builder.Build();
      var strategy = app.Services.GetRequiredService<Strategy>();

      await app.StartAsync();
      strategy.Setup();
      await strategy.Adapter.Connect();
      await app.WaitForShutdownAsync();
    }
  }

  public class Strategy(IClusterClient connector, IConfiguration configuration, IHostApplicationLifetime lifetime, IStrategy strategy, StrategyContext context)
  {
    protected virtual IClusterClient Connector { get; set; } = connector;
    protected virtual IConfiguration Configuration { get; set; } = configuration;
    protected virtual IHostApplicationLifetime Lifetime { get; set; } = lifetime;

    /// <summary>
    /// Primary gateway
    /// </summary>
    public virtual IGateway Adapter { get; set; }

    TimeGroup SpanDay { get; set; }
    TimeGroup SpanMin { get; set; }
    TimeGroup SpanHour { get; set; }
    int PosDirection { get; set; }
    int Direction { get; set; }
    long endTime;
    int finalized;

    // Bar timeframe (minutes) for bar-building strategies in this run.
    const int BarMinutes = 1;

    // Non-RTH test mode: when true, entries are allowed only outside regular
    // trading hours (18:00-09:30 ET); any open position is force-flattened at
    // the RTH open. Topstep rules still apply on top.
    const bool NonRthOnly = false;

    // Screening runs: Topstep guard disabled entirely when false
    // (no halt window, no daily stop, entries never blocked).
    const bool TopstepEnabled = false;

    // Table A: regular-market-hours only — entries allowed 09:30-16:00 ET,
    // open positions force-flattened at 16:00 ET (first tick at/after 16:00).
    // The strategy still receives every tick and computes its indicators on
    // the full data; only orders are gated (see EvaluateTopstepAsync).
    const bool RthOnly = false;

    // Table B: $950 realised daily max loss — once the current ET day's
    // realised (closed-trade) PnL falls below -$950, entries are blocked
    // for the rest of that day. Open positions are NOT flattened; they
    // close normally. Unrealised PnL does not count.
    const bool DailyLossLimit = false;
    const double DailyLossLimitDollars = 950.0;

    // Table B v2 (supersedes DailyLossLimit): per-position $950 stop — if
    // an OPEN position's unrealised PnL (its Balance, the same value the
    // Score uses as Profit) falls below -$950, close it immediately and
    // block all new trades for the rest of that ET day. The Balance is
    // exactly as PositionsGrain.Balance computes it: exit-side price
    // (Bid for Long, Ask for Short) minus $2/contract commission — NET of
    // commission. For CarverSpread the "position" is the PACK: the combined
    // unrealised PnL of the ES + NQ legs. A gap past -$950 still stands;
    // the stop fires on the first tick where the position is already past it.
    const bool PositionStop = false;
    const double PositionStopDollars = 950.0;

    // --- Topstep guard + run window (host-level, applies to every strategy) ---
    long runEndNs;                 // window end (unix ns): first tick >= this ends the run
    long lastTopstepMinute = -1;   // last ET minute the Topstep check ran
    DateTime topstepDay;           // current ET calendar day being tracked
    bool dayStopped;               // $1000 daily loss stop hit for topstepDay
    bool windowClosed;             // window-end flatten already issued

    // Table B state: incremental realised-PnL tracking. The transaction
    // list is append-only (SimTransactionsGrain.Store appends), so each
    // scan only processes records past the last processed (Time, count)
    // watermark — a full rescan every minute would be O(N^2) on LeadLag.
    DateTime lossLimitDay;         // ET day whose realised PnL is tracked
    double realisedToday;          // standalone realised PnL for lossLimitDay
    bool lossLimitHit;             // realisedToday < -limit for lossLimitDay
    long lastTxTimeNs = -1;        // Time of the most recent processed record
    int lastTxTimeCount;           // # processed records with Time == lastTxTimeNs
    readonly Dictionary<string, double> lastMid = new();

    // Table B v2 state: per-tick position-stop tracking.
    readonly Dictionary<string, double> lastBid = new();
    readonly Dictionary<string, double> lastAsk = new();
    // Cached open-position snapshot (Side/Amount/VWAP per instrument),
    // refreshed when an order is sent (context.PositionDirty) and once per
    // minute by the gate evaluation. The unrealised PnL is computed from
    // this snapshot + the live bid/ask, exactly as PositionsGrain.Balance
    // does — no grain call per tick.
    sealed record OpenPos(string Name, string Side, double Amount, double AvgPrice);
    readonly List<OpenPos> positionSnapshot = new();
    int snapshotAgeTicks;          // ticks since the snapshot last changed
    DateTime stopDay;              // ET day the stop last tripped
    bool stopTripped;              // stop tripped for stopDay: entries blocked
    int stopTrips;                 // forced closes this run
    readonly HashSet<DateTime> stopDays = new(); // ET days the stop tripped
    long nextStopDayBoundaryNs;    // unix-ns of the next ET midnight

    const double TickSize = 0.25;

    Dictionary<string, Instrument> Instruments = new()
    {
      ["ES"] = new() { Name = "ES", Leverage = 50, Commission = 1.0, StepSize = 0.25 },
      //["NQ"] = new() { Name = "NQ", Leverage = 20, Commission = 1.0, StepSize = 0.25 },
    };

    public void Setup()
    {
      var adapter = Adapter = new SimGateway
      {
        Connector = Connector,
        Source = "/home/hatch/workspace/Terminal/Data",
        Account = new()
        {
          Descriptor = "Demo",
          Balance = 25000,
          Instruments = Instruments
        }
      };

      SpanDay = new() { TimeFrame = TimeSpan.FromDays(1) };
      SpanMin = new() { TimeFrame = TimeSpan.FromMinutes(1) };
      SpanHour = new() { TimeFrame = TimeSpan.FromHours(1) };

      // End of available tick history (timestamps are unix-ns): finalize when reached.
      // Read up-front from the last 56-byte record of the .ticks file
      // (Time is the first field); the sim opens the file afterwards.
      var ticksPath = Path.Combine(((SimGateway)adapter).Source, "ES.ticks");
      using (var ticksFs = new FileStream(ticksPath, FileMode.Open, FileAccess.Read, FileShare.Read))
      {
        var buffer = new byte[8];
        ticksFs.Seek(-56, SeekOrigin.End);
        ticksFs.ReadExactly(buffer, 0, 8);
        endTime = BitConverter.ToInt64(buffer, 0);
      }

      // Run window: FULL data file. Cutoff Jul 18 2026 00:00 ET is past the
      // last tick, so the clamp below sets runEndNs = endTime (end of stream
      // flattens + finalizes).
      var runEndLocal = new DateTime(2026, 7, 18, 0, 0, 0, DateTimeKind.Unspecified);
      var runEndUtc = TimeZoneInfo.ConvertTimeToUtc(runEndLocal, StrategyContext.EtZone);
      runEndNs = (runEndUtc.Ticks - DateTime.UnixEpoch.Ticks) * 100L;
      if (endTime > 0 && endTime < runEndNs) runEndNs = endTime;

      adapter.OnInstrument = async instrument =>
      {
        await OnTick(instrument);
      };

      // End of history: the final summaries carry no price updates, so the last
      // record arrives here (its order time equals endTime). Shut down from a
      // separate thread: StopApplication must not run on the grain callback thread.
      adapter.OnDomOrder = order =>
      {
        if (order is not null && endTime > 0 && order.Time >= endTime)
        {
          _ = Task.Run(() => FinalizeAsync());
        }

        return Task.CompletedTask;
      };

      // Wire the strategy context now that the gateway exists.
      context.BarMinutes = BarMinutes;
      context.DataEndNs = endTime;
      context.GetAdapter = () => Adapter;
      context.Instruments = Instruments;
      context.RequestShutdownAsync = () =>
      {
        _ = Task.Run(() => FinalizeAsync());
        return Task.CompletedTask;
      };
    }

    async Task FinalizeAsync()
    {
      if (Interlocked.Exchange(ref finalized, 1) != 0) return;

      var openPos = await Adapter.GetPositions(new() { Source = true });
      Console.WriteLine("OPENPOSITIONS " + JsonConvert.SerializeObject(openPos.Data.Select(p => new
      {
        Name = p.Operation.Instrument.Name,
        p.Operation.Amount,
        Side = p.Side?.ToString(),
        p.Operation.AveragePrice
      })));

      var metrics = await GetMetrics(Adapter);

      Console.WriteLine(JsonConvert.SerializeObject(metrics, Formatting.Indented));

      if (PositionStop)
      {
        Console.WriteLine($"[STOP] summary: {stopTrips} forced closes on {stopDays.Count} day(s): {string.Join(", ", stopDays.OrderBy(d => d).Select(d => d.ToString("yyyy-MM-dd")))}");
        Console.Out.Flush();
      }

      var transactions = await GetTransactionLog(Adapter);

      Console.WriteLine("TRANSACTIONS");
      Console.WriteLine(JsonConvert.SerializeObject(transactions, Formatting.Indented));
      Console.Out.Flush();

      await Adapter.Disconnect();
      Lifetime.StopApplication();
    }

    public async Task OnTick(Instrument instrument)
    {
      var price = instrument.Price;
      var bid = price.Bid ?? double.NaN;
      var ask = price.Ask ?? double.NaN;
      if (double.IsNaN(bid) || double.IsNaN(ask)) return;
      if ((ask - bid) / TickSize > 3) return; // skip insane quotes (see tick study)
      var mid = (bid + ask) / 2;
      var t = price.Time.Value;

      // A forced flatten issued on the previous tick has filled by now
      // (the grain tap runs before the strategy tick), so a strategy close
      // is safe again. Cleared here, before any new flatten can be issued.
      context.FlattenPending = false;

      lastMid[instrument.Name] = mid;
      lastBid[instrument.Name] = bid;
      lastAsk[instrument.Name] = ask;

      // Run window end: flatten once and finalize; later ticks are ignored.
      if (runEndNs > 0 && t >= runEndNs)
      {
        if (!windowClosed)
        {
          windowClosed = true;
          await context.ClosePosition();
          (strategy as IForcedFlatAware)?.OnForcedFlat();
          _ = Task.Run(() => FinalizeAsync());
        }
        return;
      }

      // Refresh the open-position snapshot when an order was sent since the
      // last tick (fills land on the next tick, so the snapshot is at most
      // one tick stale after any open/add/close). StoreSnapshot resets the
      // snapshot age, so the stop check waits until the snapshot is stable.
      if (PositionStop && context.PositionDirty)
      {
        await RefreshPositionSnapshotAsync();
      }
      snapshotAgeTicks++;

      // Per-minute gate evaluation (cheap; not per tick). Runs when any
      // gate is enabled: Topstep, Table A (RTH-only), Table B (daily
      // loss limit) or Table B v2 (per-position stop). Skipped entirely on
      // screening runs (all false).
      var minute = t / 60000000000L;
      if ((TopstepEnabled || RthOnly || DailyLossLimit || PositionStop) && minute != lastTopstepMinute)
      {
        lastTopstepMinute = minute;
        await EvaluateTopstepAsync(t);
      }

      // Per-tick position stop (Table B v2): close + ban the day as soon as
      // an open position's unrealised PnL is past -$950. Runs before the
      // strategy tick so the close is issued at the current tick's price.
      if (PositionStop)
      {
        await CheckPositionStopAsync(t);
      }

      await strategy.OnTickAsync(new StrategyTick(instrument.Name, bid, ask, mid, t));
    }

    /// <summary>
    /// Per-minute gates, evaluated once per data minute (before the strategy
    /// tick). Each rule applies only when its flag is on; on screening runs
    /// (all flags false) this method never runs.
    /// Topstep (TopstepEnabled):
    /// - no trading 16:00-18:00 ET: entries blocked, open position force-flattened;
    /// - max $1000 loss per ET calendar day (realized + unrealized at last mid):
    ///   on breach, flatten and block entries until the next ET day.
    /// Table A (RthOnly): entries allowed 09:30-16:00 ET only; an open
    /// position is force-flattened on the first tick at/after 16:00 ET
    /// (on a normal day within seconds of 16:00; on the Jul 3 early close
    /// — last tick 12:59:59 ET — at the next session's first tick, Sun
    /// Jul 5 18:00 ET). The strategy still receives every tick.
    /// Table B (DailyLossLimit): once the current ET day's REALISED
    /// (closed-trade) PnL falls below -$950, entries are blocked for the
    /// rest of that day. No flatten — open positions close normally.
    /// A single closing trade may take the day past -$950; that loss stands.
    /// </summary>
    async Task EvaluateTopstepAsync(long t)
    {
      var et = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(t / 1000000L), StrategyContext.EtZone);
      var day = et.Date;

      if (day != topstepDay)
      {
        topstepDay = day;
        dayStopped = false;
      }

      // Table B v2: the daily ban resets at midnight ET.
      if (day != stopDay)
      {
        stopDay = day;
        stopTripped = false;
      }

      var secs = et.TimeOfDay.TotalSeconds;
      var inHalt = secs >= 16 * 3600 && secs < 18 * 3600;
      var inRth = secs >= 9.5 * 3600 && secs < 16 * 3600;

      var positions = (await Adapter.GetPositions(new() { Source = true })).Data;
      var hasPosition = positions is not null && positions.Count > 0;

      // Table B v2: the per-minute fetch doubles as the snapshot refresh
      // (also clears context.PositionDirty and resets the snapshot age).
      if (PositionStop) StoreSnapshot(positions);

      var needFlat = false;
      var blocked = false;

      if (TopstepEnabled)
      {
        if (inHalt && hasPosition) needFlat = true;
        if (NonRthOnly && inRth && hasPosition) needFlat = true;

        if (!dayStopped)
        {
          var dayPnl = await DayPnlAsync(day, positions);
          if (dayPnl <= -1000.0) { dayStopped = true; needFlat = true; }
        }

        blocked = inHalt || dayStopped || (NonRthOnly && inRth);
      }

      // Table A: outside 09:30-16:00 ET, no entries; flatten if holding.
      if (RthOnly && !inRth)
      {
        blocked = true;
        if (hasPosition) needFlat = true;
      }

      // Table B: realised daily loss limit (entries only, no flatten).
      if (DailyLossLimit)
      {
        await UpdateRealisedTodayAsync(day);
        if (!lossLimitHit && realisedToday < -DailyLossLimitDollars)
        {
          lossLimitHit = true;
          Console.WriteLine($"[LIMIT] {et:yyyy-MM-dd HH:mm} ET realised {realisedToday:F2} < -{DailyLossLimitDollars:F0}, entries blocked for the rest of the day");
          Console.Out.Flush();
        }
        if (lossLimitHit) blocked = true;
      }

      // Table B v2: while the stop is tripped for today, entries stay
      // blocked (the per-tick check sets EntriesBlocked immediately when it
      // trips; the gate re-asserts it once a minute).
      if (PositionStop && stopTripped) blocked = true;

      context.EntriesBlocked = blocked;

      if (needFlat && hasPosition)
      {
        await ForceFlattenAsync(et);
      }
    }

    /// <summary>
    /// Host-forced flatten: close all open positions at market (fill price
    /// is the decision tick's price, filled on the next tick — same as a
    /// normal close), then reset the strategy's position state and mark a
    /// flatten in flight so a strategy close on this same tick does not
    /// send a duplicate close order (the grain would treat a close order
    /// with no open position as a new reverse position).
    /// </summary>
    async Task ForceFlattenAsync(DateTimeOffset et, string tag = "[RTH]", string reason = "force-flatten (outside RTH)")
    {
      Console.WriteLine($"{tag} {et:yyyy-MM-dd HH:mm:ss} ET {reason}");
      Console.Out.Flush();
      await context.ClosePosition();
      context.FlattenPending = true;
      (strategy as IForcedFlatAware)?.OnForcedFlat();
    }

    /// <summary>
    /// Table B v2: per-position $950 stop, checked on EVERY tick (not once
    /// per minute). The unrealised PnL is computed from the cached position
    /// snapshot + the live bid/ask, exactly as PositionsGrain.Balance does:
    /// Long (Bid - VWAP) * amount * leverage - 2 * amount * commission;
    /// Short (VWAP - Ask) * amount * leverage - 2 * amount * commission.
    /// Net of commission ($2/contract). For CarverSpread the snapshot holds
    /// both legs, so the combined PnL is the PACK's unrealised PnL.
    /// On breach: confirm with a fresh GetPositions (the snapshot can be
    /// stale if a braced SL/TP closed the position), then close the whole
    /// position/pack immediately and block entries for the rest of the ET day.
    /// The stop waits until the snapshot has been stable for 2 ticks, so a
    /// partially-filled pack (one leg filled, the other not yet) can never
    /// trip it on a single leg's PnL.
    /// </summary>
    async Task CheckPositionStopAsync(long t)
    {
      // Day rollover (cheap: only a full timezone conversion at ET midnight).
      if (nextStopDayBoundaryNs == 0 || t >= nextStopDayBoundaryNs)
      {
        var etNow = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(t / 1000000L), StrategyContext.EtZone);
        stopDay = etNow.Date;
        stopTripped = false;
        var nextMidnightUtc = TimeZoneInfo.ConvertTimeToUtc(stopDay.AddDays(1), StrategyContext.EtZone);
        nextStopDayBoundaryNs = (nextMidnightUtc.Ticks - DateTime.UnixEpoch.Ticks) * 100L;
      }
      if (stopTripped)
      {
        context.EntriesBlocked = true;
        return;
      }
      if (positionSnapshot.Count == 0) return;
      if (snapshotAgeTicks < 2) return; // let a fresh/partial snapshot settle
      if (!TryCombinedUnrealised(out var pnl, out var detail)) return; // a leg has no price yet
      if (pnl >= -PositionStopDollars) return;

      // Confirm against live positions (snapshot may be stale: a braced
      // SL/TP can close a position without a context call).
      await RefreshPositionSnapshotAsync();
      if (positionSnapshot.Count == 0) return;
      if (!TryCombinedUnrealised(out pnl, out detail)) return;
      if (pnl >= -PositionStopDollars) return;

      stopTripped = true;
      stopTrips++;
      stopDays.Add(stopDay);
      context.EntriesBlocked = true;
      positionSnapshot.Clear();
      var et = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(t / 1000000L), StrategyContext.EtZone);
      await ForceFlattenAsync(et, "[STOP]",
        $"position stop: unrealised {pnl:F2} < -{PositionStopDollars:F0} ({detail}); closing position and blocking entries for the rest of the day (trip #{stopTrips})");
    }

    /// <summary>
    /// Combined unrealised PnL of the open positions in the snapshot, using
    /// the grain's Balance formula (exit-side price, net of $2/contract).
    /// Returns false if any leg has no live price yet.
    /// </summary>
    bool TryCombinedUnrealised(out double pnl, out string detail)
    {
      pnl = 0;
      var parts = new List<string>();
      foreach (var pos in positionSnapshot)
      {
        double? exit = pos.Side == "Long"
          ? (lastBid.TryGetValue(pos.Name, out var b) ? b : (double?)null)
          : (lastAsk.TryGetValue(pos.Name, out var a) ? a : (double?)null);
        if (exit is null) { detail = ""; return false; }
        var dir = pos.Side == "Long" ? 1.0 : -1.0;
        var mult = Instruments.TryGetValue(pos.Name, out var instr) ? instr.Leverage ?? 0 : 0;
        var comm = Instruments.TryGetValue(pos.Name, out var instr2) ? instr2.Commission ?? 1.0 : 1.0;
        var leg = dir * (exit.Value - pos.AvgPrice) * pos.Amount * mult - 2 * pos.Amount * comm;
        pnl += leg;
        parts.Add($"{pos.Name} {pos.Side} {pos.Amount:g} @ {pos.AvgPrice} unrealised {leg:F2}");
      }
      detail = string.Join("; ", parts);
      return true;
    }

    /// <summary>Cache the open positions (Side/Amount/VWAP per instrument).</summary>
    void StoreSnapshot(IList<Order> positions)
    {
      positionSnapshot.Clear();
      snapshotAgeTicks = 0;
      if (positions is null) return;
      foreach (var p in positions)
      {
        var op = p.Operation;
        if (op?.Instrument is null || op.AveragePrice is null || op.Amount is null || p.Side is null) continue;
        positionSnapshot.Add(new OpenPos(op.Instrument.Name, p.Side.ToString(), op.Amount.Value, op.AveragePrice.Value));
      }
      context.PositionDirty = false;
    }

    async Task RefreshPositionSnapshotAsync()
    {
      var positions = (await Adapter.GetPositions(new() { Source = true })).Data;
      StoreSnapshot(positions);
    }

    /// <summary>
    /// Table B: fold newly arrived close records into the current ET day's
    /// realised PnL (standalone basis: side * (exit - entry) * multiplier
    /// * amount - $2/contract; ES $50/pt, NQ $20/pt). Only records with an
    /// exit price count — open/add records have none and are not realised.
    /// A close is attributed to its fill tick's ET date (a trade opened
    /// Monday and closed Tuesday counts on Tuesday). Unrealised PnL on open
    /// positions does not count. The transaction list is append-only, so
    /// only records past the (Time, count) watermark are new; the fetch
    /// takes the last 500 records and grows if that window ever saturates.
    /// </summary>
    async Task UpdateRealisedTodayAsync(DateTime day)
    {
      if (day != lossLimitDay)
      {
        lossLimitDay = day;
        realisedToday = 0;
        lossLimitHit = false;
      }

      var batch = (await Adapter.GetTransactions(new TransactionCriteria { Count = 500 })).Data;
      if (batch is null || batch.Count == 0) return;

      // If the window saturated and its first record is unprocessed, there
      // may be unprocessed records before the window — refetch wider.
      if (batch.Count == 500 && IsUnprocessed(batch[0]))
      {
        batch = (await Adapter.GetTransactions(new TransactionCriteria { Count = 10000 })).Data;
        if (batch is null || batch.Count == 0) return;
        if (batch.Count == 10000 && IsUnprocessed(batch[0]))
        {
          batch = (await Adapter.GetTransactions(default)).Data;
          if (batch is null || batch.Count == 0) return;
        }
      }

      var equalSeen = 0;
      foreach (var txn in batch)
      {
        if (txn?.Operation?.Time is null) continue;
        var txTime = txn.Operation.Time.Value;
        if (txTime < lastTxTimeNs) continue;
        if (txTime == lastTxTimeNs)
        {
          if (equalSeen < lastTxTimeCount) { equalSeen++; continue; }
        }
        else
        {
          lastTxTimeNs = txTime;
          lastTxTimeCount = 0;
        }
        lastTxTimeCount++;

        if (txn.Operation.Price is null) continue; // open/add record: not realised
        var txEt = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(txTime / 1000000L), StrategyContext.EtZone);
        if (txEt.Date != day) continue; // belongs to another day (moot for this gate)
        var dir = txn.Side is OrderSideEnum.Long ? 1.0 : -1.0;
        var mult = Instruments.TryGetValue(txn.Operation.Instrument.Name, out var instr) ? instr.Leverage ?? 0 : 0;
        var amt = txn.Operation.Amount ?? 0;
        var comm = txn.Operation.Instrument.Commission ?? 1.0;
        realisedToday += dir * (txn.Operation.Price.Value - txn.Operation.AveragePrice.Value) * mult * amt - 2 * amt * comm;
      }
    }

    bool IsUnprocessed(Order txn)
    {
      if (txn?.Operation?.Time is null) return false;
      var txTime = txn.Operation.Time.Value;
      if (txTime > lastTxTimeNs) return true;
      if (txTime < lastTxTimeNs) return false;
      // Same Time as the watermark: unprocessed only if more records share
      // this Time than have been processed. (Counted conservatively: any
      // record at the watermark Time is treated as possibly unprocessed.)
      return true;
    }

    /// <summary>Realized PnL for the ET day + unrealized on open positions.</summary>
    async Task<double> DayPnlAsync(DateTime day, IList<Order> positions)
    {
      double pnl = 0;

      var txns = (await Adapter.GetTransactions(default)).Data;
      foreach (var txn in txns)
      {
        if (txn?.Operation?.Time is null || txn.Balance?.Current is null) continue;
        var et = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(txn.Operation.Time.Value / 1000000L), StrategyContext.EtZone);
        if (et.Date == day) pnl += txn.Balance.Current.Value;
      }

      if (positions is not null)
      {
        foreach (var position in positions)
        {
          var op = position.Operation;
          if (op?.Instrument is null || op.AveragePrice is null || op.Amount is null) continue;
          if (!lastMid.TryGetValue(op.Instrument.Name, out var mid)) continue;
          var dir = position.Side is OrderSideEnum.Long ? 1.0 : -1.0;
          var pointValue = Instruments.TryGetValue(op.Instrument.Name, out var instr) ? instr.Leverage ?? 0 : 0;
          pnl += dir * (mid - op.AveragePrice.Value) * op.Amount.Value * pointValue;
        }
      }

      return pnl;
    }

    /// <summary>
    /// Completed transactions ordered by close time
    /// </summary>
    /// <param name="adapters"></param>
    public virtual async Task<IList<object>> GetTransactionLog(params IGateway[] adapters)
    {
      var actionResponses = await Task.WhenAll(adapters.Select(o => o.GetTransactions(default)));
      return actionResponses
        .SelectMany(o => o.Data)
        .Where(o => o?.Operation?.Time is not null)
        .OrderBy(o => o.Operation.Time)
        .Select(o => (object)new
        {
          Time = new DateTime(o.Operation.Time.Value),
          Name = o.Operation.Instrument?.Name,
          Side = o.Side?.ToString(),
          Amount = o.Operation.Amount,
          EntryPrice = o.Operation.AveragePrice,
          ExitPrice = o.Operation.Price,
          Profit = o.Balance.Current,
          Commission = o.Operation.Instrument?.Commission
        })
        .ToList();
    }

    /// <summary>
    /// Trading metrics
    /// </summary>
    /// <param name="adapters"></param>
    public virtual async Task<IDictionary<string, IList<ScoreData>>> GetMetrics(params IGateway[] adapters)
    {
      var values = new List<InputData>();
      var actionResponses = await Task.WhenAll(adapters.Select(o => o.GetTransactions(default)));
      var balance = adapters.Sum(o => o.Account.Balance ?? 0);
      var actions = actionResponses
        .SelectMany(o => o.Data)
        .Where(o => o?.Operation?.Time is not null)
        .OrderBy(o => o.Operation.Time)
        .ToList();

      if (actions.Count > 0)
      {
        values.Add(new InputData
        {
          Time = new DateTime(actions.First().Operation.Time.Value),
          Value = 0,
          Min = 0,
          Max = 0
        });
      }

      foreach (var o in actions)
      {
        values.Add(new InputData
        {
          Min = o.Balance.Min ?? 0,
          Max = o.Balance.Max ?? 0,
          Value = o.Balance.Current ?? 0,
          Time = new DateTime(o.Operation.Time.Value),
          Direction = o.Side is OrderSideEnum.Long ? 1 : -1,
          Commission = o.Operation.Instrument.Commission.Value
        });
      }

      return new Score { Items = values, Balance = balance }.Calculate();
    }
  }
}
