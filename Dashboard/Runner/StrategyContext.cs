using Core.Conventions;
using Core.Enums;
using Core.Models;
using Simulation;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Runner
{
  /// <summary>
  /// Services a strategy needs from the pipeline. Registered as a singleton;
  /// the pipeline (<see cref="Strategy"/>) fills in the gateway, instruments
  /// and shutdown hook in <c>Setup()</c>, before any tick is delivered.
  /// </summary>
  public class StrategyContext
  {
    /// <summary>Gateway accessor. Set by the pipeline in Setup().</summary>
    public Func<IGateway> GetAdapter { get; set; } =
      () => throw new InvalidOperationException("StrategyContext not initialized: Strategy.Setup() has not run.");

    /// <summary>Bar timeframe (minutes) for bar-building strategies. Set by the pipeline in Setup().</summary>
    public int BarMinutes { get; set; } = 1;

    /// <summary>Bar length in nanoseconds (BarMinutes * 60e9).</summary>
    public long BarNs => BarMinutes * 60000000000L;

    /// <summary>Unix-ns timestamp of the last tick in the data file (0 if unset).
    /// Set by the pipeline in Setup(). Bar strategies use it to flatten at the
    /// last completable bar: the host's end-of-stream ClosePosition cannot
    /// fill (no price updates arrive after the final tick), so the residual
    /// position would otherwise stay open and unrecorded.</summary>
    public long DataEndNs { get; set; }

    /// <summary>Tradable instruments by symbol. Set by the pipeline in Setup().</summary>
    public IReadOnlyDictionary<string, Instrument> Instruments { get; set; } =
      new Dictionary<string, Instrument>();

    /// <summary>
    /// Topstep gate: while true, OpenPosition is refused (returns false).
    /// Set by the pipeline during the 16:00-18:00 ET halt and after the
    /// $1000 daily stop triggers. Closing is never blocked.
    /// </summary>
    public bool EntriesBlocked { get; set; }

    /// <summary>
    /// Host-forced flatten in flight: set by the pipeline when it issues a
    /// forced flatten, cleared on the next tick. While true, ClosePosition
    /// is a no-op — the position is already being closed, and a second
    /// close order sent on the same tick would be treated by the grain as
    /// a new reverse position once the first close fills (a close order
    /// with no open position opens a position). The pipeline sets this
    /// after its own ClosePosition call, so the forced flatten itself is
    /// not suppressed; it is cleared at the start of the next OnTick, by
    /// which time the flatten has filled.
    /// </summary>
    public bool FlattenPending { get; set; }

    /// <summary>
    /// An order was sent since the host last refreshed its open-position
    /// snapshot. Set by OpenPosition/ClosePosition whenever an order is
    /// actually sent; the host clears it when it refreshes the snapshot
    /// (the fill lands on the next tick, so the snapshot is at most one
    /// tick stale after any open/add/close). Used by the Table B v2
    /// per-position stop so it can evaluate the position every tick
    /// without a grain call per tick.
    /// </summary>
    public bool PositionDirty { get; set; }

    /// <summary>Requests pipeline shutdown (idempotent). Set by the pipeline in Setup().</summary>
    public Func<Task> RequestShutdownAsync { get; set; } = () => Task.CompletedTask;

    /// <summary>The gateway. Only valid after Setup().</summary>
    public IGateway Adapter => GetAdapter();

    public static readonly TimeZoneInfo EtZone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    /// <summary>Seconds since midnight ET for a unix-nanosecond timestamp.</summary>
    public static double EtSecondsOfDay(long timeNs) =>
      TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(timeNs / 1000000L), EtZone).TimeOfDay.TotalSeconds;

    /// <summary>Opens a market position, optionally with braced SL/TP.
    /// Returns false when the Topstep gate blocks entries (nothing sent).</summary>
    public virtual async Task<bool> OpenPosition(string symbol, OrderSideEnum side, double amount = 1, double? sl = null, double? tp = null)
    {
      if (EntriesBlocked) return false;

      var asset = Instruments[symbol];
      var order = new Order
      {
        Side = side,
        Amount = amount,
        Type = OrderTypeEnum.Market,
        Operation = new() { Instrument = asset }
      };

      if (sl is not null)
      {
        order = order with
        {
          Orders = [..order.Orders,
            new()
            {
              Price = sl,
              Amount = amount,
              Type = OrderTypeEnum.Stop,
              Instruction = InstructionEnum.Brace,
              Side = side is OrderSideEnum.Long ? OrderSideEnum.Short : OrderSideEnum.Long,
              Operation = new() { Instrument = asset }
            }
          ]
        };
      }

      if (tp is not null)
      {
        order = order with
        {
          Orders = [..order.Orders,
            new()
            {
              Price = tp,
              Amount = amount,
              Type = OrderTypeEnum.Limit,
              Instruction = InstructionEnum.Brace,
              Side = side is OrderSideEnum.Long ? OrderSideEnum.Short : OrderSideEnum.Long,
              Operation = new() { Instrument = asset }
            }
          ]
        };
      }

      await Adapter.SendOrder(order);
      PositionDirty = true;
      return true;
    }

    /// <summary>Closes all open positions at market. No-op while a host-forced
    /// flatten is in flight (see FlattenPending).</summary>
    public virtual async Task ClosePosition()
    {
      if (FlattenPending) return;

      var positions = await Adapter.GetPositions(new() { Source = true });

      var sent = false;
      foreach (var position in positions.Data)
      {
        var order = new Order
        {
          Amount = position.Operation.Amount,
          Side = position.Side is OrderSideEnum.Long ? OrderSideEnum.Short : OrderSideEnum.Long,
          Type = OrderTypeEnum.Market,
          Operation = new()
          {
            Instrument = position.Operation.Instrument
          }
        };

        await Adapter.SendOrder(order);
        sent = true;
      }
      if (sent) PositionDirty = true;
    }
  }
}
