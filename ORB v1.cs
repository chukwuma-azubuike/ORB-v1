using System;
using cAlgo.API;
using cAlgo.API.Indicators;
using cAlgo.API.Internals;

namespace cAlgo.Robots
{
    /// <summary>
    /// Opening Range Breakout (ORB) Strategy
    ///
    /// Opening Range : 09:30–09:44 ET (first 15 one-minute bars)
    /// Trading Window: 09:45–16:00 ET
    /// Entry          : Market order on bar close outside the range,
    ///                  provided price had previously been inside the range.
    /// Stop Loss      : ATR × multiplier away from the breakout level
    /// Take Profit    : Breakout level ± (ATR × multiplier × R:R)
    /// Position Size  : Risk % of account balance per trade
    ///
    /// Dynamic R:R schedule (backtested, ET):
    ///   09:45–10:30 → 2 : 1
    ///   10:31–13:00 → 4 : 1
    ///   13:01–16:00 → 5 : 1
    ///
    /// NOTE: Bar times are assumed to be UTC. The bot tries the system
    /// "Eastern Standard Time" timezone first (handles DST automatically).
    /// If that fails it falls back to the EtUtcOffsetHours parameter
    /// (-5 = EST, -4 = EDT).
    /// </summary>
    [Robot(AccessRights = AccessRights.None, AddIndicators = true)]
    public class ORBv1 : Robot
    {
        // ── Indicator Parameters ──────────────────────────────────────────────
        [Parameter("SMA Period", Group = "Indicators", DefaultValue = 200, MinValue = 1)]
        public int SmaPeriod { get; set; }

        [Parameter("ATR Period", Group = "Indicators", DefaultValue = 14, MinValue = 1)]
        public int AtrPeriod { get; set; }

        [Parameter("ATR Multiplier", Group = "Indicators", DefaultValue = 1.5, MinValue = 0.1, Step = 0.1)]
        public double AtrMultiplier { get; set; }

        // ── Risk Parameters ───────────────────────────────────────────────────
        [Parameter("Risk % Per Trade", Group = "Risk", DefaultValue = 1.0, MinValue = 0.01, MaxValue = 10, Step = 0.1)]
        public double RiskPercent { get; set; }

        // ── Time Zone ─────────────────────────────────────────────────────────
        [Parameter("ET UTC Offset Hours", Group = "Time Zone", DefaultValue = -5, MinValue = -12, MaxValue = 12)]
        public int EtUtcOffsetHours { get; set; }

        // ── Indicators ────────────────────────────────────────────────────────
        private SimpleMovingAverage _sma;
        private AverageTrueRange    _atr;

        // ── Daily State ───────────────────────────────────────────────────────
        private DateTime _currentDay    = DateTime.MinValue;
        private double   _rangeHigh     = double.NaN;
        private double   _rangeLow      = double.NaN;
        private bool     _rangeReady    = false;
        private bool     _tradeActive   = false;
        private bool     _isWithinRange = false;

        // ── R:R Schedule (ET) ─────────────────────────────────────────────────
        private static readonly (TimeSpan Start, TimeSpan End, double RR)[] RRSchedule =
        {
            (new TimeSpan(9, 45, 0),  new TimeSpan(10, 30, 0), 2.0),
            (new TimeSpan(10, 31, 0), new TimeSpan(13,  0, 0), 4.0),
            (new TimeSpan(13,  1, 0), new TimeSpan(16,  0, 0), 5.0),
        };

        private static readonly TimeSpan RangeOpen   = new TimeSpan(9,  30, 0);
        private static readonly TimeSpan RangeClose  = new TimeSpan(9,  44, 0);
        private static readonly TimeSpan SessionOpen  = new TimeSpan(9,  45, 0);
        private static readonly TimeSpan SessionClose = new TimeSpan(16,  0, 0);

        // ─────────────────────────────────────────────────────────────────────
        protected override void OnStart()
        {
            _sma = Indicators.SimpleMovingAverage(Bars.ClosePrices, SmaPeriod);
            _atr = Indicators.AverageTrueRange(AtrPeriod, MovingAverageType.Simple);

            Positions.Closed += OnPositionClosed;

            Print("[ORB] cBot started. ET UTC offset = " + EtUtcOffsetHours + "h");
        }

        // ── Called on every completed bar ─────────────────────────────────────
        protected override void OnBar()
        {
            int i = Bars.Count - 2;   // last closed bar
            if (i < 1) return;

            DateTime etTime = ToEasternTime(Bars.OpenTimes[i]);

            // Reset on new trading day
            if (etTime.Date != _currentDay)
            {
                _currentDay    = etTime.Date;
                _rangeHigh     = double.NaN;
                _rangeLow      = double.NaN;
                _rangeReady    = false;
                _tradeActive   = false;
                _isWithinRange = false;
                Print("[ORB] New day: " + _currentDay.ToShortDateString());
            }

            // Close any open ORB position at end of session (16:00 ET)
            ClosePositionsAtEndOfDay(etTime);

            UpdateOpeningRange(etTime, i);
            CheckSignal(etTime, i);
        }

        private void ClosePositionsAtEndOfDay(DateTime etTime)
        {
            if (etTime.TimeOfDay < SessionClose) return;

            foreach (var position in Positions)
            {
                if (position.Label == "ORB")
                {
                    ClosePosition(position);
                    Print($"[ORB] EOD close at {etTime:HH:mm} ET. Gross P&L: {position.GrossProfit:F2}");
                }
            }
        }

        // ─────────────────────────────────────────────────────────────────────

        private DateTime ToEasternTime(DateTime utcTime)
        {
            try
            {
                TimeZoneInfo tz = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
                return TimeZoneInfo.ConvertTimeFromUtc(
                    DateTime.SpecifyKind(utcTime, DateTimeKind.Utc), tz);
            }
            catch
            {
                return utcTime.AddHours(EtUtcOffsetHours);
            }
        }

        private void UpdateOpeningRange(DateTime etTime, int i)
        {
            if (_rangeReady) return;

            TimeSpan t = etTime.TimeOfDay;
            if (t < RangeOpen || t > RangeClose) return;

            double h = Bars.HighPrices[i];
            double l = Bars.LowPrices[i];

            if (double.IsNaN(_rangeHigh) || h > _rangeHigh) _rangeHigh = h;
            if (double.IsNaN(_rangeLow)  || l < _rangeLow)  _rangeLow  = l;

            if (t >= RangeClose)
            {
                _rangeReady = true;
                Print($"[ORB] Opening range finalised: HIGH={_rangeHigh}, LOW={_rangeLow}");
            }
        }

        private void CheckSignal(DateTime etTime, int i)
        {
            if (!_rangeReady || _tradeActive) return;

            TimeSpan t = etTime.TimeOfDay;
            if (t < SessionOpen || t > SessionClose) return;

            double high  = Bars.HighPrices[i];
            double low   = Bars.LowPrices[i];
            double close = Bars.ClosePrices[i];
            double atr   = _atr.Result[i];
            double sma   = _sma.Result[i];

            if (double.IsNaN(atr) || atr <= 0) return;
            if (double.IsNaN(sma)) return;

            // Bar is fully inside range only when BOTH high and low are within bounds
            if (high < _rangeHigh && low > _rangeLow)
                _isWithinRange = true;
            else if (high > _rangeHigh || low < _rangeLow)
                _isWithinRange = false;

            if (!_isWithinRange) return;

            // Trend filter: only trade in the direction of the SMA 200
            if (close > _rangeHigh && close > sma)
            {
                ExecuteBreakout(TradeType.Buy, etTime, atr);
                _isWithinRange = false;
            }
            else if (close < _rangeLow && close < sma)
            {
                ExecuteBreakout(TradeType.Sell, etTime, atr);
                _isWithinRange = false;
            }
        }

        private void ExecuteBreakout(TradeType direction, DateTime etTime, double atr)
        {
            double entry    = direction == TradeType.Buy ? _rangeHigh : _rangeLow;
            double rr       = GetRRForTime(etTime.TimeOfDay);
            double riskDist = atr * AtrMultiplier;

            if (riskDist <= 0) return;

            double sl = direction == TradeType.Buy ? entry - riskDist : entry + riskDist;
            double tp = direction == TradeType.Buy ? entry + riskDist * rr : entry - riskDist * rr;

            double volume = CalculateVolume(entry, sl);

            // Execute at market; SL/TP are applied via ModifyStopLossPrice /
            // ModifyTakeProfitPrice so we avoid PlaceStopOrder overload issues.
            var result = ExecuteMarketOrder(direction, SymbolName, volume, "ORB");

            if (result.IsSuccessful)
            {
                result.Position.ModifyStopLossPrice(sl);
                result.Position.ModifyTakeProfitPrice(tp);
                _tradeActive = true;
                Print($"[ORB] Entered {direction} @ {result.Position.EntryPrice:F5} | SL={sl:F5} TP={tp:F5} | RR={rr} | vol={volume}");
            }
            else
            {
                Print($"[ORB] Order failed: {result.Error}");
            }
        }

        /// Mirrors risk_management.py:calculate_quantity()
        private double CalculateVolume(double entry, double stopLoss)
        {
            double riskAmount    = Account.Balance * (RiskPercent / 100.0);
            double riskPerUnit   = Math.Abs(entry - stopLoss);

            if (riskPerUnit <= 0) return Symbol.VolumeInUnitsMin;

            double pipRisk       = riskPerUnit / Symbol.PipSize;
            double riskPerUnitAc = pipRisk * Symbol.PipValue;

            if (riskPerUnitAc <= 0) return Symbol.VolumeInUnitsMin;

            double rawUnits = riskAmount / riskPerUnitAc;
            double units    = Symbol.NormalizeVolumeInUnits(rawUnits, RoundingMode.Down);
            return Math.Max(units, Symbol.VolumeInUnitsMin);
        }

        private double GetRRForTime(TimeSpan t)
        {
            foreach (var (start, end, rr) in RRSchedule)
                if (t >= start && t <= end) return rr;

            return RRSchedule[RRSchedule.Length - 1].RR;
        }

        private void OnPositionClosed(PositionClosedEventArgs args)
        {
            if (args.Position.Label != "ORB") return;
            // _tradeActive stays true — one trade per day, no re-entries
            Print($"[ORB] Position closed. Gross P&L: {args.Position.GrossProfit:F2}");
        }

        protected override void OnTick() { }

        protected override void OnStop()
        {
            Positions.Closed -= OnPositionClosed;
        }
    }
}
