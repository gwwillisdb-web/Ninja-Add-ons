#region Using declarations
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using NinjaTrader.Cbi;
using NinjaTrader.Code;
using NinjaTrader.Data;
using NinjaTrader.Gui;
using NinjaTrader.Gui.Tools;
using NinjaTrader.NinjaScript;
#endregion

// ProDockAddOn
// Install: Tools > Edit NinjaScript > AddOn. Add this as a NEW file (ProDockAddOn.cs) and compile.
// Standalone: every type here is named PDock*, order names use the prefix PDKBr_, settings are kept in
// Documents\NinjaTrader 8\PDockSettings.txt. Do NOT run it next to the older CT Dock add-on on the same chart:
// both dock over the native Chart Trader. Disable or remove PDockAddOn.cs first.
//
// WHAT IT IS
//  Docks an order panel over the native Chart Trader on every chart. The native panel stays enabled underneath
//  (order lines / drag-to-modify keep working). Instrument = the chart's instrument. Account = the dock's own
//  selector, kept in sync with the native Chart Trader account. Ctrl+Shift+P (or NATIVE) flips between the dock
//  and the native panel. Classic look only (no cockpit theme). A red LIVE banner + thick red border shows
//  whenever the selected account is not a simulation account.
//
// LAYOUT (each feature lives in exactly one place)
//  ENTRY            TIF, LADDER: up to 4 targets. Each target has a row (qty / SL / TP / BE box / trail On /
//                   trail @BE / trail type) and a BE row under it (BE + = where the stop goes, Trig = profit that
//                   arms it). BUY and SELL at MKT / ASK (limit at ask) / BID (limit at bid). One target = a plain
//                   bracket. One entry for the total size; on the fill each target gets its own OCO stop + target
//                   from the real fill price.
//  POSITION         FLATTEN and REVERSE (two clicks; REVERSE can re-place the ladder), CANCEL ALL ORDERS.
//  STOP MANAGEMENT  BREAKEVEN: the MOVE TO BE+ button (its own plus value) and the Ticks / ATR unit used by the
//                   button and by every per-target BE. TRAIL: T1/T2 ATR, T3 prior candle, T4 ticks, T5 steps
//                   (ATM style: stop loss / profit trigger / frequency, 1-3 steps).
//                   Each ladder row carries its own strategy: auto BE (own plus + trigger), a trail type, a trail
//                   On switch, and an "@BE" switch (the trail waits until that stop is at its BE+ or better).
//                   The T1-T5 buttons are manual: they trail every working stop. MOVE TO BE+ also moves every
//                   working stop.
//  SESSION          Trades, W/L, net, averages rebuilt from the account's executions.
//  SETTINGS         ATR bars, bar timer, session start hour, fee per side. (collapsed by default)
//
// NOT INCLUDED: the stock "Simulated stop" (volume trigger), limit / stop entries at a typed price, themes.
//
// CAUTION: do not run a trail / auto BE here AND in another panel on the same account + instrument.
// Their stop-move logic touches every working stop on the instrument, so both would manage it.
// TEST ON SIM FIRST.

namespace NinjaTrader.NinjaScript.AddOns
{
    public class PDockAddOn : AddOnBase
    {
        private readonly Dictionary<Window, PDockHost> hosts = new Dictionary<Window, PDockHost>();
        private readonly object hostLock = new object();

        protected override void OnStateChange()
        {
            if (State == State.SetDefaults)
            {
                Description = "Pro Dock: ladder entries, ATM-style stop strategy and trade tools docked over Chart Trader";
                Name = "Pro Dock";
            }
            else if (State == State.Terminated)
            {
                lock (hostLock)
                {
                    foreach (PDockHost h in hosts.Values)
                        h.Stop();
                    hosts.Clear();
                }
            }
        }

        protected override void OnWindowCreated(Window window)
        {
            if (!PDockHost.IsChartWindow(window))
                return;

            lock (hostLock)
            {
                if (hosts.ContainsKey(window))
                    return;
                PDockHost h = new PDockHost(window);
                hosts[window] = h;
                h.Start();
            }
        }

        protected override void OnWindowDestroyed(Window window)
        {
            if (window == null)
                return;

            lock (hostLock)
            {
                PDockHost h;
                if (hosts.TryGetValue(window, out h))
                {
                    h.Stop();
                    hosts.Remove(window);
                }
            }
        }
    }

    // ====================================================================== settings (per instrument root)

    internal class PDockSettings
    {
        public int ReverseMode = 0;           // 0 plain, 1 ladder

        public int BeMode = 0;                // unit for every BE value: 0 ticks, 1 ATR
        public double BeTicksVal = 20;        // MOVE TO BE+ button: stop goes to entry + this (ticks)
        public double BeAtrVal = 0.25;        // same, in ATR

        public double Trail1 = 1.25;          // x ATR
        public double Trail2 = 0.5;           // x ATR
        public double Trail3 = 0;             // ticks offset from prior candle
        public double Trail4 = 40;            // fixed ticks distance

        public int AtrPeriod = 14;
        public int BarType = 0;               // 0 minute, 1 tick, 2 range
        public int BarVal = 5;

        public int TmrType = 0;               // bar timer: 0 minute, 1 second, 2 tick
        public int TmrVal = 5;
        public int SessionHour = 17;          // session stats start (hour of day, chart time zone)
        public bool StatsInstrOnly = false;
        public double CommFee = 0;            // per contract per side, only used when NT reports none

        public int Tif = 0;                   // 0 GTC, 1 Day (entries and exits)
        public int TgtCount = 2;              // active targets in the ladder (1-4)
        // per target: qty / stop ticks / target ticks / auto BE on (0,1) / trail type (0 none, 1-5 = T1-T5)
        public int Tg1Qty = 1, Tg1Sl = 20, Tg1Tp = 40, Tg1Be = 1, Tg1Trail = 0;
        public int Tg2Qty = 1, Tg2Sl = 40, Tg2Tp = 150, Tg2Be = 1, Tg2Trail = 5;
        public int Tg3Qty = 1, Tg3Sl = 60, Tg3Tp = 200, Tg3Be = 0, Tg3Trail = 0;
        public int Tg4Qty = 1, Tg4Sl = 80, Tg4Tp = 300, Tg4Be = 0, Tg4Trail = 0;
        public int Tg1TrOn = 1, Tg2TrOn = 1, Tg3TrOn = 1, Tg4TrOn = 1;       // trail switch per target
        public int Tg1After = 1, Tg2After = 1, Tg3After = 0, Tg4After = 0;   // trail only after the stop reached BE or higher

        // per target breakeven: plus = the stop goes to entry + plus, trigger = profit that arms it.
        // BeP/BeT are in ticks, BePA/BeTA in ATR (which one is used follows BeMode).
        public double Tg1BeP = 5, Tg1BeT = 20, Tg1BePA = 0.25, Tg1BeTA = 1;
        public double Tg2BeP = 12, Tg2BeT = 30, Tg2BePA = 0.5, Tg2BeTA = 1.5;
        public double Tg3BeP = 20, Tg3BeT = 40, Tg3BePA = 0.75, Tg3BeTA = 2;
        public double Tg4BeP = 30, Tg4BeT = 60, Tg4BePA = 1, Tg4BeTA = 2.5;

        public int AtmSteps = 2;              // step trail (T5): steps in use, 1-3
        public int AtmS1Sl = 20, AtmS1Trig = 40, AtmS1Freq = 1;
        public int AtmS2Sl = 30, AtmS2Trig = 80, AtmS2Freq = 2;
        public int AtmS3Sl = 40, AtmS3Trig = 120, AtmS3Freq = 2;

        public double TgBePlus(int i, int mode)
        {
            if (mode == 0) return i == 0 ? Tg1BeP : i == 1 ? Tg2BeP : i == 2 ? Tg3BeP : Tg4BeP;
            return i == 0 ? Tg1BePA : i == 1 ? Tg2BePA : i == 2 ? Tg3BePA : Tg4BePA;
        }

        public double TgBeTrig(int i, int mode)
        {
            if (mode == 0) return i == 0 ? Tg1BeT : i == 1 ? Tg2BeT : i == 2 ? Tg3BeT : Tg4BeT;
            return i == 0 ? Tg1BeTA : i == 1 ? Tg2BeTA : i == 2 ? Tg3BeTA : Tg4BeTA;
        }

        public void SetTgBePlus(int i, int mode, double v)
        {
            if (mode == 0)
            {
                if (i == 0) Tg1BeP = v; else if (i == 1) Tg2BeP = v; else if (i == 2) Tg3BeP = v; else Tg4BeP = v;
            }
            else
            {
                if (i == 0) Tg1BePA = v; else if (i == 1) Tg2BePA = v; else if (i == 2) Tg3BePA = v; else Tg4BePA = v;
            }
        }

        public void SetTgBeTrig(int i, int mode, double v)
        {
            if (mode == 0)
            {
                if (i == 0) Tg1BeT = v; else if (i == 1) Tg2BeT = v; else if (i == 2) Tg3BeT = v; else Tg4BeT = v;
            }
            else
            {
                if (i == 0) Tg1BeTA = v; else if (i == 1) Tg2BeTA = v; else if (i == 2) Tg3BeTA = v; else Tg4BeTA = v;
            }
        }

        // Brings every value back into its valid range. Old or hand-edited settings files can hold values the UI
        // cannot show (for example AtmSteps = 0, which used to hide every step row).
        public void Normalize()
        {
            ReverseMode = Cl(ReverseMode, 0, 1);
            BeMode = Cl(BeMode, 0, 1);
            BarType = Cl(BarType, 0, 2);
            TmrType = Cl(TmrType, 0, 2);
            Tif = Cl(Tif, 0, 1);
            TgtCount = Cl(TgtCount, 1, 4);
            BeTicksVal = Math.Max(0, BeTicksVal);
            BeAtrVal = Math.Max(0, BeAtrVal);

            Tg1Be = Cl(Tg1Be, 0, 1); Tg2Be = Cl(Tg2Be, 0, 1); Tg3Be = Cl(Tg3Be, 0, 1); Tg4Be = Cl(Tg4Be, 0, 1);
            Tg1Trail = Cl(Tg1Trail, 0, 5); Tg2Trail = Cl(Tg2Trail, 0, 5); Tg3Trail = Cl(Tg3Trail, 0, 5); Tg4Trail = Cl(Tg4Trail, 0, 5);
            Tg1TrOn = Cl(Tg1TrOn, 0, 1); Tg2TrOn = Cl(Tg2TrOn, 0, 1); Tg3TrOn = Cl(Tg3TrOn, 0, 1); Tg4TrOn = Cl(Tg4TrOn, 0, 1);
            Tg1After = Cl(Tg1After, 0, 1); Tg2After = Cl(Tg2After, 0, 1); Tg3After = Cl(Tg3After, 0, 1); Tg4After = Cl(Tg4After, 0, 1);

            for (int i = 0; i < 4; i++)
            {
                for (int m = 0; m < 2; m++)
                {
                    SetTgBePlus(i, m, Math.Max(0, TgBePlus(i, m)));
                    SetTgBeTrig(i, m, Math.Max(0.01, TgBeTrig(i, m)));
                }
            }

            AtmSteps = Cl(AtmSteps, 1, 3);
            AtmS1Sl = Math.Max(0, AtmS1Sl); AtmS2Sl = Math.Max(0, AtmS2Sl); AtmS3Sl = Math.Max(0, AtmS3Sl);
            AtmS1Trig = Math.Max(1, AtmS1Trig); AtmS2Trig = Math.Max(1, AtmS2Trig); AtmS3Trig = Math.Max(1, AtmS3Trig);
            AtmS1Freq = Math.Max(1, AtmS1Freq); AtmS2Freq = Math.Max(1, AtmS2Freq); AtmS3Freq = Math.Max(1, AtmS3Freq);
        }

        private static int Cl(int v, int min, int max)
        {
            return Math.Max(min, Math.Min(max, v));
        }

        // ---- store
        private static readonly Dictionary<string, PDockSettings> store = new Dictionary<string, PDockSettings>();
        private static readonly object storeLock = new object();
        private static bool loaded;
        internal static readonly PDockSettings Dummy = new PDockSettings();

        private static string FilePath()
        {
            return Path.Combine(NinjaTrader.Core.Globals.UserDataDir, "PDockSettings.txt");
        }

        public static PDockSettings For(string root)
        {
            lock (storeLock)
            {
                if (!loaded)
                {
                    loaded = true;
                    LoadFile();
                }
                PDockSettings s;
                if (!store.TryGetValue(root, out s))
                {
                    s = new PDockSettings();
                    store[root] = s;
                }
                return s;
            }
        }

        // Lines for fields that no longer exist are ignored.
        private static void LoadFile()
        {
            try
            {
                string path = FilePath();
                if (!File.Exists(path))
                    return;
                foreach (string line in File.ReadAllLines(path))
                {
                    string[] p = line.Split('\t');
                    if (p.Length != 3)
                        continue;
                    PDockSettings s;
                    if (!store.TryGetValue(p[0], out s))
                    {
                        s = new PDockSettings();
                        store[p[0]] = s;
                    }
                    FieldInfo fi = typeof(PDockSettings).GetField(p[1], BindingFlags.Public | BindingFlags.Instance);
                    if (fi == null)
                        continue;
                    try { fi.SetValue(s, Convert.ChangeType(p[2], fi.FieldType, CultureInfo.InvariantCulture)); }
                    catch { }
                }
                foreach (PDockSettings s in store.Values)
                    s.Normalize();
            }
            catch { }
        }

        public static void Save()
        {
            try
            {
                StringBuilder sb = new StringBuilder();
                lock (storeLock)
                {
                    foreach (KeyValuePair<string, PDockSettings> kv in store)
                    {
                        foreach (FieldInfo fi in typeof(PDockSettings).GetFields(BindingFlags.Public | BindingFlags.Instance))
                        {
                            object v = fi.GetValue(kv.Value);
                            sb.AppendLine(kv.Key + "\t" + fi.Name + "\t" + Convert.ToString(v, CultureInfo.InvariantCulture));
                        }
                    }
                }
                File.WriteAllText(FilePath(), sb.ToString());
            }
            catch { }
        }
    }

    // ====================================================================== engine (no UI)

    internal class PDockEngine
    {
        internal const string Prefix = "PDKBr_";

        private class BracketSpec
        {
            public Account Account;
            public Instrument Instrument;
            public bool IsLong;
            public string Name;
            public List<TargetSpec> Targets;
        }

        private class TargetSpec
        {
            public int Qty;
            public int StopTicks;
            public int TpTicks;
            public bool Be;           // auto BE for this target's stop
            public int Trail;         // 0 none (or trail switched off), 1-5 = T1-T5 trail for this target's stop
            public bool AfterBe;      // trail waits until the stop is at BE or better
            public int BeMode;        // unit of the two values below: 0 ticks, 1 ATR
            public double BePlus;     // stop goes to entry + plus
            public double BeTrig;     // profit that arms BE
        }

        // BE numbers of one working stop, remembered from the moment its entry filled
        private class BeSpec
        {
            public int Mode;
            public double Plus;
            public double Trig;
        }

        private TimeInForce Tif
        {
            get { return S.Tif == 1 ? TimeInForce.Day : TimeInForce.Gtc; }
        }

        private static readonly Dictionary<string, PDockEngine> registry = new Dictionary<string, PDockEngine>();
        private static readonly object regLock = new object();

        public readonly Account Account;
        public readonly Instrument Instrument;
        public readonly PDockSettings S;

        private readonly string key;
        private int refs;
        private bool disposed;

        private readonly Dictionary<string, BracketSpec> pending = new Dictionary<string, BracketSpec>();
        private readonly Dictionary<string, BeSpec> beSpecs = new Dictionary<string, BeSpec>();
        private readonly object beLock = new object();
        private readonly List<string> log = new List<string>();
        private readonly object logLock = new object();

        private BarsRequest barsRequest;
        private double atr;
        private int atrPeriod = 14;
        private int lastBarCount;
        private double priorHigh;
        private double priorLow;
        private double lastPrice;
        private double lastBid;
        private double lastAsk;
        private int trailIndex;
        private double trailMult;
        private DateTime lastTrailChange = DateTime.MinValue;
        private string beInfo = "";

        public DateTime RejectUntil = DateTime.MinValue;

        public double Atr { get { return atr; } }
        public int AtrPeriodUsed { get { return atrPeriod; } }
        public int TrailIndex { get { return trailIndex; } }
        public string BeInfo { get { return beInfo; } }

        public static PDockEngine Acquire(Account a, Instrument i)
        {
            string k = a.Name + "|" + i.FullName;
            lock (regLock)
            {
                PDockEngine e;
                if (!registry.TryGetValue(k, out e))
                {
                    e = new PDockEngine(a, i, k);
                    registry[k] = e;
                }
                e.refs++;
                return e;
            }
        }

        public void Release()
        {
            lock (regLock)
            {
                refs--;
                if (refs <= 0)
                {
                    registry.Remove(key);
                    Dispose();
                }
            }
        }

        private PDockEngine(Account a, Instrument i, string k)
        {
            Account = a;
            Instrument = i;
            key = k;
            S = PDockSettings.For(i.MasterInstrument.Name);

            a.OrderUpdate += OnOrderUpdate;
            a.PositionUpdate += OnPositionUpdate;
            a.ExecutionUpdate += OnExecutionUpdate;
            i.MarketDataUpdate += OnMarketDataUpdate;
            StartBars();
            StartTimerBars();
        }

        private void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            try
            {
                Account.OrderUpdate -= OnOrderUpdate;
                Account.PositionUpdate -= OnPositionUpdate;
                Account.ExecutionUpdate -= OnExecutionUpdate;
                Instrument.MarketDataUpdate -= OnMarketDataUpdate;
                StopBars();
                StopTimerBars();
            }
            catch { }
        }

        // ------------------------------------------------------------------ status log

        public void SetStatus(string msg)
        {
            lock (logLock)
            {
                log.Add(DateTime.Now.ToString("HH:mm:ss") + " " + msg);
                while (log.Count > 5)
                    log.RemoveAt(0);
            }
        }

        public string GetLogText()
        {
            lock (logLock)
            {
                return string.Join("\n", log.ToArray());
            }
        }

        // ------------------------------------------------------------------ helpers

        private static int Clamp(int v, int min)
        {
            return Math.Max(min, v);
        }

        private bool Ready(out string why)
        {
            why = null;
            if (Account.Connection == null || Account.Connection.Status != ConnectionStatus.Connected)
            {
                why = "Account is not connected.";
                return false;
            }
            return true;
        }

        public Position GetPosition()
        {
            lock (Account.Positions)
            {
                foreach (Position p in Account.Positions)
                {
                    if (p.Instrument.FullName == Instrument.FullName && p.MarketPosition != MarketPosition.Flat)
                        return p;
                }
            }
            return null;
        }

        public string PositionText()
        {
            Position p = GetPosition();
            if (p == null)
                return "FLAT";
            return string.Format("{0} {1} @ {2}", p.MarketPosition.ToString().ToUpper(), p.Quantity, p.AveragePrice);
        }

        // Open PnL in dollars and ticks (excludes commissions). false when flat / no price.
        public bool PnlInfo(out double cash, out double ticks)
        {
            cash = 0;
            ticks = 0;
            double px = lastPrice;
            if (px <= 0)
                return false;
            Position p = GetPosition();
            if (p == null)
                return false;
            cash = p.GetUnrealizedProfitLoss(PerformanceUnit.Currency, px);
            ticks = p.GetUnrealizedProfitLoss(PerformanceUnit.Ticks, px);
            return true;
        }

        private static bool IsExitAction(OrderAction a, MarketPosition mp)
        {
            if (mp == MarketPosition.Long)
                return a == OrderAction.Sell;
            return a == OrderAction.Buy || a == OrderAction.BuyToCover;
        }

        private List<Order> GetStopOrders(MarketPosition mp)
        {
            List<Order> list = new List<Order>();
            lock (Account.Orders)
            {
                foreach (Order o in Account.Orders)
                {
                    if (o.Instrument.FullName == Instrument.FullName
                        && IsExitAction(o.OrderAction, mp)
                        && o.OrderType == OrderType.StopMarket
                        && (o.OrderState == OrderState.Working || o.OrderState == OrderState.Accepted))
                        list.Add(o);
                }
            }
            return list;
        }

        private List<Order> GetExitOrders(MarketPosition mp)
        {
            List<Order> list = new List<Order>();
            lock (Account.Orders)
            {
                foreach (Order o in Account.Orders)
                {
                    if (o.Instrument.FullName == Instrument.FullName
                        && IsExitAction(o.OrderAction, mp)
                        && (o.OrderState == OrderState.Working || o.OrderState == OrderState.Accepted))
                        list.Add(o);
                }
            }
            return list;
        }

        // Moves every working protective stop to newPrice, only if that tightens it.
        private int MoveStops(MarketPosition mp, double newPrice, out int found)
        {
            double tick = Instrument.MasterInstrument.TickSize;
            List<Order> stops = GetStopOrders(mp);
            found = stops.Count;

            List<Order> toChange = new List<Order>();
            foreach (Order o in stops)
            {
                bool tighter = mp == MarketPosition.Long
                    ? newPrice > o.StopPrice + tick * 0.5
                    : newPrice < o.StopPrice - tick * 0.5;
                if (!tighter)
                    continue;
                o.StopPriceChanged = newPrice;
                toChange.Add(o);
            }

            if (toChange.Count > 0)
                Account.Change(toChange.ToArray());
            return toChange.Count;
        }

        private void CancelLeftovers()
        {
            List<Order> toCancel = new List<Order>();
            lock (Account.Orders)
            {
                foreach (Order o in Account.Orders)
                {
                    if (o.Instrument.FullName == Instrument.FullName
                        && o.Name != null
                        && o.Name.StartsWith(Prefix)
                        && (o.Name.EndsWith("_SL") || o.Name.EndsWith("_TP"))
                        && (o.OrderState == OrderState.Working || o.OrderState == OrderState.Accepted))
                        toCancel.Add(o);
                }
            }
            if (toCancel.Count > 0)
                Account.Cancel(toCancel);
        }

        private void SetTrail(int index, double mult)
        {
            trailIndex = index;
            trailMult = mult;
        }

        public static string TrailName(int idx)
        {
            if (idx == 1) return "Trail 1 (ATR)";
            if (idx == 2) return "Trail 2 (ATR)";
            if (idx == 3) return "Trail 3 (prior candle)";
            if (idx == 5) return "Trail 5 (steps)";
            return "Trail 4 (ticks)";
        }

        // ------------------------------------------------------------------ ATR bars

        public void RestartBars()
        {
            lastBarCount = 0;
            atr = 0;
            StartBars();
        }

        private void StartBars()
        {
            StopBars();

            atrPeriod = Clamp(S.AtrPeriod, 1);
            int val = Clamp(S.BarVal, 1);
            BarsPeriodType bpt = BarsPeriodType.Minute;
            if (S.BarType == 1) bpt = BarsPeriodType.Tick;
            else if (S.BarType == 2) bpt = BarsPeriodType.Range;

            BarsRequest br = new BarsRequest(Instrument, 400);
            br.BarsPeriod = new BarsPeriod { BarsPeriodType = bpt, Value = val };
            br.TradingHours = Instrument.MasterInstrument.TradingHours;
            br.Update += OnBarsUpdate;
            barsRequest = br;

            br.Request(new Action<BarsRequest, ErrorCode, string>((request, errorCode, errorMessage) =>
            {
                if (!ReferenceEquals(request, barsRequest))
                    return;
                if (errorCode != ErrorCode.NoError)
                {
                    SetStatus("ATR bars error: " + errorMessage);
                    return;
                }
                RecalcAtr();
            }));
        }

        private void StopBars()
        {
            BarsRequest br = barsRequest;
            barsRequest = null;
            if (br != null)
            {
                br.Update -= OnBarsUpdate;
                br.Dispose();
            }
        }

        private void OnBarsUpdate(object sender, BarsUpdateEventArgs e)
        {
            BarsRequest br = barsRequest;
            if (br == null || br.Bars == null)
                return;
            if (br.Bars.Count != lastBarCount)
                RecalcAtr();
        }

        // ATR as of the last completed bar, Wilder smoothing like the built-in ATR
        private void RecalcAtr()
        {
            BarsRequest br = barsRequest;
            if (br == null || br.Bars == null)
                return;

            Bars bars = br.Bars;
            int n = bars.Count;
            lastBarCount = n;
            if (n >= 2)
            {
                priorHigh = bars.GetHigh(n - 2);
                priorLow = bars.GetLow(n - 2);
            }
            int last = n - 2;
            int period = atrPeriod;
            if (last < period)
                return;

            double a = 0;
            for (int i = 0; i <= last; i++)
            {
                double h = bars.GetHigh(i);
                double l = bars.GetLow(i);
                if (i == 0)
                {
                    a = h - l;
                }
                else
                {
                    double pc = bars.GetClose(i - 1);
                    double tr = Math.Max(h - l, Math.Max(Math.Abs(h - pc), Math.Abs(l - pc)));
                    int len = Math.Min(i + 1, period);
                    a = ((len - 1) * a + tr) / len;
                }
            }
            atr = a;
        }

        // ------------------------------------------------------------------ bar timer
        // Independent of the ATR bars: its own bar type / size. Minute and Second show the time left in
        // the current bar; Tick counts trades in the current bar (approximate, re-synced at each new bar).

        private BarsRequest tmrRequest;
        private int tmrTypeUsed;
        private int tmrValUsed = 5;
        private int tmrLastCount = -1;
        private int tmrTickCount;
        private bool tmrTickSynced;

        public void RestartTimerBars()
        {
            StartTimerBars();
        }

        private void StartTimerBars()
        {
            StopTimerBars();
            tmrTickCount = 0;
            tmrTickSynced = false;
            tmrLastCount = -1;

            int val = Clamp(S.TmrVal, 1);
            BarsPeriodType bpt = BarsPeriodType.Minute;
            int typeIdx = 0;
            if (S.TmrType == 1) { bpt = BarsPeriodType.Second; typeIdx = 1; }
            else if (S.TmrType == 2) { bpt = BarsPeriodType.Tick; typeIdx = 2; }
            tmrValUsed = val;
            tmrTypeUsed = typeIdx;

            BarsRequest br = new BarsRequest(Instrument, 5);
            br.BarsPeriod = new BarsPeriod { BarsPeriodType = bpt, Value = val };
            br.TradingHours = Instrument.MasterInstrument.TradingHours;
            br.Update += OnTimerBarsUpdate;
            tmrRequest = br;

            br.Request(new Action<BarsRequest, ErrorCode, string>((request, errorCode, errorMessage) =>
            {
                if (!ReferenceEquals(request, tmrRequest))
                    return;
                if (errorCode != ErrorCode.NoError)
                {
                    SetStatus("Bar timer bars error: " + errorMessage);
                    return;
                }
                tmrLastCount = request.Bars == null ? 0 : request.Bars.Count;
            }));
        }

        private void StopTimerBars()
        {
            BarsRequest br = tmrRequest;
            tmrRequest = null;
            if (br != null)
            {
                br.Update -= OnTimerBarsUpdate;
                br.Dispose();
            }
        }

        private void OnTimerBarsUpdate(object sender, BarsUpdateEventArgs e)
        {
            BarsRequest br = tmrRequest;
            if (br == null || br.Bars == null || tmrLastCount < 0)
                return;

            int n = br.Bars.Count;
            if (n != tmrLastCount)
            {
                // A new bar printed: restart the tick count for it
                tmrLastCount = n;
                tmrTickCount = 0;
                tmrTickSynced = true;
            }
        }

        public string GetTimerText()
        {
            string text = "Bar timer: -";
            BarsRequest br = tmrRequest;
            int val = tmrValUsed;

            try
            {
                if (br != null && br.Bars != null && br.Bars.Count > 0)
                {
                    if (tmrTypeUsed == 2)
                    {
                        int cnt = Math.Min(tmrTickCount, val);
                        int left = val - cnt;
                        if (tmrTickSynced)
                            text = string.Format("Tick bar ({0}): {1} / {0}  ({2} left)", val, cnt, left);
                        else
                            text = string.Format("Tick bar ({0}): {1}+ / {0}  (counting, syncs at next bar)", val, cnt);
                    }
                    else
                    {
                        double periodSec = val * (tmrTypeUsed == 0 ? 60.0 : 1.0);
                        DateTime end = br.Bars.GetTime(br.Bars.Count - 1);
                        // Bar times are in NinjaTrader's selected time zone, so compare against Globals.Now
                        double rem = (end - Core.Globals.Now).TotalSeconds;
                        // No tick since the last bar closed (quiet market) or a clock offset: fold into the period
                        if (rem < 0 || rem > periodSec)
                        {
                            rem = rem % periodSec;
                            if (rem < 0)
                                rem += periodSec;
                        }

                        TimeSpan t = TimeSpan.FromSeconds(Math.Ceiling(rem));
                        text = string.Format("Bar timer ({0}{1}): {2:00}:{3:00} left",
                            val, tmrTypeUsed == 0 ? "m" : "s", (int)t.TotalMinutes, t.Seconds);
                    }
                }
            }
            catch { }
            return text;
        }

        // ------------------------------------------------------------------ session stats

        private class RtState
        {
            public int Pos;          // signed open quantity
            public double Avg;       // average entry price of the open quantity
            public double Gross;     // realized gross PnL of the trade in progress (currency)
            public double Comm;      // commission accrued on the trade in progress (currency)
        }

        private PDockStats stats;
        private DateTime statsAt = DateTime.MinValue;
        private DateTime statsDirtyAt = DateTime.MinValue;
        private bool statsDirty;

        private void OnExecutionUpdate(object sender, ExecutionEventArgs e)
        {
            statsDirty = true;
            statsDirtyAt = DateTime.UtcNow;
        }

        public void InvalidateStats()
        {
            statsAt = DateTime.MinValue;
        }

        // Cached; rebuilt ~0.4 s after an execution (the account needs a moment to show it) and at
        // least every 2 s (late commissions).
        public PDockStats GetStats()
        {
            DateTime now = DateTime.UtcNow;
            bool due = stats == null
                || (now - statsAt).TotalSeconds >= 2
                || (statsDirty && (now - statsDirtyAt).TotalMilliseconds >= 400);
            if (due)
            {
                statsDirty = false;
                statsAt = now;
                try { stats = ComputeStats(); }
                catch { if (stats == null) stats = new PDockStats(); }
            }
            return stats;
        }

        // Rebuilds the session's round-trip trades from the account's executions. A trade is counted when
        // its position returns to flat at or after the session start; all executions are walked so a
        // position carried over from before the session start is paired correctly. Net = gross - commissions.
        private PDockStats ComputeStats()
        {
            PDockStats r = new PDockStats();
            bool instOnly = S.StatsInstrOnly;
            double feeSide = S.CommFee;
            DateTime nowT = Core.Globals.Now;
            DateTime start = nowT.Date + new TimeSpan(Math.Max(0, Math.Min(23, S.SessionHour)), 0, 0);
            if (start > nowT)
                start = start.AddDays(-1);

            List<Execution> execs = new List<Execution>();
            lock (Account.Executions)
            {
                foreach (Execution x in Account.Executions)
                    execs.Add(x);
            }
            execs.Sort(delegate(Execution a, Execution b) { return a.Time.CompareTo(b.Time); });

            Dictionary<string, RtState> states = new Dictionary<string, RtState>();
            int trades = 0, wins = 0, losses = 0;
            double sumWin = 0, sumLoss = 0, grossTotal = 0, commTotal = 0;

            foreach (Execution x in execs)
            {
                if (x.Instrument == null)
                    continue;
                string key = x.Instrument.FullName;
                if (instOnly && key != Instrument.FullName)
                    continue;

                bool buy = x.Order != null
                    ? (x.Order.OrderAction == OrderAction.Buy || x.Order.OrderAction == OrderAction.BuyToCover)
                    : x.MarketPosition == MarketPosition.Long;
                int remaining = buy ? x.Quantity : -x.Quantity;
                double pv = x.Instrument.MasterInstrument.PointValue;

                RtState st;
                if (!states.TryGetValue(key, out st))
                {
                    st = new RtState();
                    states[key] = st;
                }
                double fee = x.Commission;
                if (Math.Abs(fee) < 1e-9)
                    fee = x.Quantity * feeSide;   // NT reported none: use the manual per-side fee
                st.Comm += fee;

                while (remaining != 0)
                {
                    if (st.Pos == 0 || Math.Sign(st.Pos) == Math.Sign(remaining))
                    {
                        // Opening or adding
                        int have = Math.Abs(st.Pos);
                        int add = Math.Abs(remaining);
                        st.Avg = (st.Avg * have + x.Price * add) / (have + add);
                        st.Pos += remaining;
                        remaining = 0;
                    }
                    else
                    {
                        // Closing (a flip closes first, then the leftover opens the other way)
                        int closeQty = Math.Min(Math.Abs(st.Pos), Math.Abs(remaining));
                        st.Gross += (x.Price - st.Avg) * Math.Sign(st.Pos) * closeQty * pv;
                        st.Pos += Math.Sign(remaining) * closeQty;
                        remaining -= Math.Sign(remaining) * closeQty;

                        if (st.Pos == 0)
                        {
                            double net = st.Gross - st.Comm;
                            if (x.Time >= start)
                            {
                                trades++;
                                grossTotal += st.Gross;
                                commTotal += st.Comm;
                                if (net > 0) { wins++; sumWin += net; }
                                else if (net < 0) { losses++; sumLoss += net; }
                            }
                            st.Gross = 0;
                            st.Comm = 0;
                            st.Avg = 0;
                        }
                    }
                }
            }

            r.Since = start.ToString("ddd HH:mm");
            r.InstOnly = instOnly;
            r.Trades = trades;
            r.Wins = wins;
            r.Losses = losses;
            r.WinPct = trades > 0 ? 100.0 * wins / trades : 0;
            r.Gross = grossTotal;
            r.Comm = commTotal;
            r.Net = grossTotal - commTotal;
            r.AvgW = wins > 0 ? sumWin / wins : 0;
            r.AvgL = losses > 0 ? sumLoss / losses : 0;
            return r;
        }

        public string StatsText(PDockStats r)
        {
            if (r == null)
                return "Session: -";
            if (r.Trades <= 0)
                return "Session (since " + r.Since + "): no closed trades";
            return string.Format("Session (since {0}){1}\nTrades {2} | {3}W {4}L | Win {5:F1}%\nNet {6}  (gross {7}, comm ${8:F2})\nAvg win {9} | Avg loss {10}",
                r.Since, r.InstOnly ? " [this instrument]" : "", r.Trades, r.Wins, r.Losses, r.WinPct,
                PDockFmt.Money(r.Net), PDockFmt.Money(r.Gross), r.Comm, PDockFmt.Money(r.AvgW), PDockFmt.Money(r.AvgL));
        }

        // ------------------------------------------------------------------ orders

        private List<TargetSpec> BuildTargets()
        {
            List<TargetSpec> list = new List<TargetSpec>();
            int n = Math.Max(1, Math.Min(4, S.TgtCount));
            int[] q = new int[] { S.Tg1Qty, S.Tg2Qty, S.Tg3Qty, S.Tg4Qty };
            int[] sl = new int[] { S.Tg1Sl, S.Tg2Sl, S.Tg3Sl, S.Tg4Sl };
            int[] tp = new int[] { S.Tg1Tp, S.Tg2Tp, S.Tg3Tp, S.Tg4Tp };
            int[] be = new int[] { S.Tg1Be, S.Tg2Be, S.Tg3Be, S.Tg4Be };
            int[] trl = new int[] { S.Tg1Trail, S.Tg2Trail, S.Tg3Trail, S.Tg4Trail };
            int[] tron = new int[] { S.Tg1TrOn, S.Tg2TrOn, S.Tg3TrOn, S.Tg4TrOn };
            int[] aft = new int[] { S.Tg1After, S.Tg2After, S.Tg3After, S.Tg4After };
            for (int i = 0; i < n; i++)
            {
                if (q[i] <= 0)
                    continue;
                TargetSpec t = new TargetSpec();
                t.Qty = q[i];
                t.StopTicks = Clamp(sl[i], 1);
                t.TpTicks = Clamp(tp[i], 0);
                t.Be = be[i] == 1;
                t.Trail = tron[i] == 1 ? Math.Max(0, Math.Min(5, trl[i])) : 0;
                t.AfterBe = aft[i] == 1;
                t.BeMode = S.BeMode;
                t.BePlus = S.TgBePlus(i, S.BeMode);
                t.BeTrig = S.TgBeTrig(i, S.BeMode);
                list.Add(t);
            }
            return list;
        }

        // Multi-target entry. kind 0 = market, 1 = limit at the ask, 2 = limit at the bid.
        // One entry order for the total quantity; when it fills, every target gets its own OCO stop + target.
        public void PlaceLadder(bool isLong, int kind)
        {
            string why;
            if (!Ready(out why))
            {
                SetStatus(why);
                return;
            }

            Position pos = GetPosition();
            if (pos != null && ((isLong && pos.MarketPosition == MarketPosition.Short) || (!isLong && pos.MarketPosition == MarketPosition.Long)))
            {
                SetStatus("Opposite position open. Flatten first, then place a new entry.");
                return;
            }

            List<TargetSpec> targets = BuildTargets();
            int total = 0;
            foreach (TargetSpec t in targets)
                total += t.Qty;
            if (total <= 0)
            {
                SetStatus("Ladder has no quantity. Set a target quantity first.");
                return;
            }

            double px = 0;
            string kindTxt = "MKT";
            if (kind == 1) { px = lastAsk; kindTxt = "ASK"; }
            else if (kind == 2) { px = lastBid; kindTxt = "BID"; }
            if (kind != 0 && px <= 0)
            {
                SetStatus("No " + (kind == 1 ? "ask" : "bid") + " price yet. Waiting for market data.");
                return;
            }
            if (kind != 0)
                px = Instrument.MasterInstrument.RoundToTickSize(px);

            string name = Prefix + "L" + kindTxt + "_" + Guid.NewGuid().ToString("N").Substring(0, 8);
            BracketSpec spec = new BracketSpec();
            spec.Account = Account;
            spec.Instrument = Instrument;
            spec.IsLong = isLong;
            spec.Targets = targets;
            spec.Name = name;
            lock (pending) { pending[name] = spec; }

            Order entry = Account.CreateOrder(Instrument,
                isLong ? OrderAction.Buy : OrderAction.SellShort,
                kind == 0 ? OrderType.Market : OrderType.Limit, OrderEntry.Manual, Tif,
                total, kind == 0 ? 0 : px, 0, string.Empty, name, Core.Globals.MaxDate, null);
            Account.Submit(new[] { entry });

            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < targets.Count; i++)
            {
                TargetSpec t = targets[i];
                if (i > 0) sb.Append(", ");
                sb.AppendFormat("{0}x SL{1}/{2}", t.Qty, t.StopTicks, t.TpTicks > 0 ? "TP" + t.TpTicks : "noTP");
                if (t.Be)
                    sb.AppendFormat(" BE+{0:0.##}@{1:0.##}{2}", t.BePlus, t.BeTrig, t.BeMode == 0 ? "t" : "atr");
                if (t.Trail > 0)
                    sb.Append(" T" + t.Trail + (t.AfterBe ? "@BE" : ""));
            }
            SetStatus(string.Format("{0} {1} x{2}{3} sent [{4}].", isLong ? "BUY" : "SELL", kindTxt, total,
                kind == 0 ? "" : " @ " + px, sb.ToString()));
        }

        // Cancels every working order on the instrument (unfilled entries, stops, targets) without touching the position
        public void CancelAll()
        {
            string why;
            if (!Ready(out why))
            {
                SetStatus(why);
                return;
            }
            try
            {
                List<Order> working = new List<Order>();
                lock (Account.Orders)
                {
                    foreach (Order o in Account.Orders)
                    {
                        if (o.Instrument != null && o.Instrument.FullName == Instrument.FullName
                            && (o.OrderState == OrderState.Working
                                || o.OrderState == OrderState.Accepted
                                || o.OrderState == OrderState.Submitted))
                            working.Add(o);
                    }
                }
                lock (pending) { pending.Clear(); }
                if (working.Count > 0)
                    Account.Cancel(working);
                bool hasPos = GetPosition() != null;
                SetStatus(working.Count > 0
                    ? working.Count + " working order(s) cancelled." + (hasPos ? " Position is now unprotected." : "")
                    : "No working orders.");
            }
            catch (Exception ex)
            {
                SetStatus("Cancel all failed: " + ex.Message);
            }
        }

        // Cancels all working orders on the instrument and closes the position
        public void Flatten()
        {
            string why;
            if (!Ready(out why))
            {
                SetStatus(why);
                return;
            }

            SetTrail(0, 0);

            try
            {
                List<Order> working = new List<Order>();
                lock (Account.Orders)
                {
                    foreach (Order o in Account.Orders)
                    {
                        if (o.Instrument != null && o.Instrument.FullName == Instrument.FullName
                            && (o.OrderState == OrderState.Working
                                || o.OrderState == OrderState.Accepted
                                || o.OrderState == OrderState.PartFilled
                                || o.OrderState == OrderState.Submitted))
                            working.Add(o);
                    }
                }
                if (working.Count > 0)
                    Account.Cancel(working);

                Position pos = GetPosition();
                if (pos == null)
                {
                    SetStatus(working.Count > 0
                        ? "No position. " + working.Count + " working order(s) cancelled."
                        : "Nothing to flatten.");
                    return;
                }

                bool wasLong = pos.MarketPosition == MarketPosition.Long;
                Order exit = Account.CreateOrder(Instrument,
                    wasLong ? OrderAction.Sell : OrderAction.BuyToCover,
                    OrderType.Market, OrderEntry.Manual, TimeInForce.Day,
                    pos.Quantity, 0, 0, string.Empty,
                    Prefix + "F_" + Guid.NewGuid().ToString("N").Substring(0, 8),
                    Core.Globals.MaxDate, null);
                Account.Submit(new[] { exit });

                SetStatus(string.Format("Flatten sent: {0} x{1} closing, {2} order(s) cancelled.",
                    wasLong ? "long" : "short", pos.Quantity, working.Count));
            }
            catch (Exception ex)
            {
                SetStatus("Flatten failed: " + ex.Message);
            }
        }

        // Flips the position in one market order (2x size) after cancelling the old exits.
        public void Reverse()
        {
            string why;
            if (!Ready(out why))
            {
                SetStatus(why);
                return;
            }

            Position pos = GetPosition();
            if (pos == null)
            {
                SetStatus("No open position to reverse.");
                return;
            }

            bool wasLong = pos.MarketPosition == MarketPosition.Long;
            bool newLong = !wasLong;
            int posQty = pos.Quantity;

            SetTrail(0, 0);

            List<Order> exits = GetExitOrders(pos.MarketPosition);
            if (exits.Count > 0)
                Account.Cancel(exits);

            int mode = S.ReverseMode;
            string name = Prefix + "R_" + Guid.NewGuid().ToString("N").Substring(0, 8);

            if (mode == 1)
            {
                List<TargetSpec> fit = FitTargets(BuildTargets(), posQty);
                if (fit.Count > 0)
                {
                    BracketSpec spec = new BracketSpec();
                    spec.Account = Account;
                    spec.Instrument = Instrument;
                    spec.IsLong = newLong;
                    spec.Targets = fit;
                    spec.Name = name;
                    lock (pending) { pending[name] = spec; }
                }
            }

            Order entry = Account.CreateOrder(Instrument,
                newLong ? OrderAction.Buy : OrderAction.Sell,
                OrderType.Market, OrderEntry.Manual, TimeInForce.Day,
                posQty * 2, 0, 0, string.Empty, name, Core.Globals.MaxDate, null);
            Account.Submit(new[] { entry });

            SetStatus(string.Format("Reversing {0} -> {1} x{2} ({3}).",
                wasLong ? "long" : "short", newLong ? "long" : "short", posQty,
                mode == 1 ? "Ladder" : "Plain"));
        }

        // Spreads a position size over the ladder targets, in order; the last target takes the remainder.
        private static List<TargetSpec> FitTargets(List<TargetSpec> src, int qty)
        {
            List<TargetSpec> res = new List<TargetSpec>();
            int left = qty;
            for (int i = 0; i < src.Count && left > 0; i++)
            {
                TargetSpec t = new TargetSpec();
                t.Qty = i == src.Count - 1 ? left : Math.Min(src[i].Qty, left);
                t.StopTicks = src[i].StopTicks;
                t.TpTicks = src[i].TpTicks;
                t.Be = src[i].Be;
                t.Trail = src[i].Trail;
                t.AfterBe = src[i].AfterBe;
                t.BeMode = src[i].BeMode;
                t.BePlus = src[i].BePlus;
                t.BeTrig = src[i].BeTrig;
                if (t.Qty <= 0)
                    continue;
                left -= t.Qty;
                res.Add(t);
            }
            if (left > 0 && res.Count > 0)
                res[res.Count - 1].Qty += left;
            return res;
        }

        private void OnOrderUpdate(object sender, OrderEventArgs e)
        {
            Order o = e.Order;
            if (o == null || o.Name == null || !o.Name.StartsWith(Prefix))
                return;
            if (o.Instrument == null || o.Instrument.FullName != Instrument.FullName)
                return;

            if (e.OrderState == OrderState.Rejected)
                RejectUntil = DateTime.UtcNow.AddSeconds(20);

            BracketSpec spec;
            lock (pending)
            {
                if (!pending.TryGetValue(o.Name, out spec))
                    return;
            }

            if (e.OrderState == OrderState.Filled)
            {
                lock (pending) { pending.Remove(o.Name); }
                SubmitLadderExits(spec, o.AverageFillPrice);
            }
            else if (e.OrderState == OrderState.Rejected || e.OrderState == OrderState.Cancelled)
            {
                lock (pending) { pending.Remove(o.Name); }
                SetStatus("Entry " + e.OrderState + ".");
            }
        }

        private void SubmitLadderExits(BracketSpec s, double fillPrice)
        {
            MasterInstrument mi = s.Instrument.MasterInstrument;
            double tick = mi.TickSize;
            OrderAction exit = s.IsLong ? OrderAction.Sell : OrderAction.BuyToCover;
            List<Order> exits = new List<Order>();
            StringBuilder sb = new StringBuilder();

            for (int i = 0; i < s.Targets.Count; i++)
            {
                TargetSpec t = s.Targets[i];
                bool hasTp = t.TpTicks > 0;
                string oco = hasTp ? Guid.NewGuid().ToString() : string.Empty;
                // the stop's own strategy is carried in its name: _T<n>_B<0|1>_R<0-5>_G<0|1>_SL
                string tag = s.Name + "_T" + (i + 1) + "_B" + (t.Be ? 1 : 0) + "_R" + t.Trail + "_G" + (t.AfterBe ? 1 : 0);
                double stopPx = mi.RoundToTickSize(s.IsLong ? fillPrice - t.StopTicks * tick : fillPrice + t.StopTicks * tick);

                // its BE numbers are kept in memory under the same tag
                BeSpec bs = new BeSpec();
                bs.Mode = t.BeMode;
                bs.Plus = t.BePlus;
                bs.Trig = t.BeTrig;
                lock (beLock) { beSpecs[tag] = bs; }

                exits.Add(s.Account.CreateOrder(s.Instrument, exit, OrderType.StopMarket, OrderEntry.Manual, Tif,
                    t.Qty, 0, stopPx, oco, tag + "_SL", Core.Globals.MaxDate, null));
                if (hasTp)
                {
                    double tgtPx = mi.RoundToTickSize(s.IsLong ? fillPrice + t.TpTicks * tick : fillPrice - t.TpTicks * tick);
                    exits.Add(s.Account.CreateOrder(s.Instrument, exit, OrderType.Limit, OrderEntry.Manual, Tif,
                        t.Qty, tgtPx, 0, oco, tag + "_TP", Core.Globals.MaxDate, null));
                }
                if (i > 0) sb.Append(" | ");
                sb.AppendFormat("T{0} {1}x SL {2}{3}", i + 1, t.Qty, stopPx,
                    hasTp ? " / TP " + mi.RoundToTickSize(s.IsLong ? fillPrice + t.TpTicks * tick : fillPrice - t.TpTicks * tick) : "");
            }

            s.Account.Submit(exits.ToArray());

            SetStatus(string.Format("Filled @ {0}. {1}", fillPrice, sb.ToString()));
        }

        private void OnPositionUpdate(object sender, PositionEventArgs e)
        {
            if (e.Position == null || e.Position.Instrument.FullName != Instrument.FullName)
                return;

            if (e.Position.MarketPosition == MarketPosition.Flat || GetPosition() == null)
            {
                lock (beLock) { beSpecs.Clear(); }
                if (trailIndex != 0)
                {
                    SetTrail(0, 0);
                    SetStatus("Trade finished. Trail reset.");
                }
                CancelLeftovers();
            }
        }

        // ------------------------------------------------------------------ BE+ and trailing

        // MOVE TO BE+ button value: ticks, or ATR
        private double BeVal
        {
            get
            {
                if (S.BeMode == 0)
                    return Math.Max(0, Math.Round(S.BeTicksVal));
                return S.BeAtrVal > 0 ? S.BeAtrVal : 0.25;
            }
        }

        private static double OffsetFor(int mode, double value, double tick, double a)
        {
            return mode == 0 ? value * tick : value * a;
        }

        private string BeText(double value)
        {
            return S.BeMode == 0
                ? string.Format("BE+{0:0.##} ticks", value)
                : string.Format("BE+{0:0.##} ATR", value);
        }

        public void MoveToBe()
        {
            string why;
            if (!Ready(out why))
            {
                SetStatus(why);
                return;
            }

            Position pos = GetPosition();
            if (pos == null)
            {
                SetStatus("No open position.");
                return;
            }
            if (S.BeMode == 1 && atr <= 0)
            {
                SetStatus("ATR not ready yet. Check the ATR bars settings.");
                return;
            }
            if (lastPrice <= 0)
            {
                SetStatus("Waiting for market data.");
                return;
            }

            double val = BeVal;
            double tick = Instrument.MasterInstrument.TickSize;
            bool isLong = pos.MarketPosition == MarketPosition.Long;
            double offset = OffsetFor(S.BeMode, val, tick, atr);
            double be = Instrument.MasterInstrument.RoundToTickSize(pos.AveragePrice + (isLong ? offset : -offset));
            string label = BeText(val);

            if (isLong ? be >= lastPrice : be <= lastPrice)
            {
                SetStatus(string.Format("Price hasn't passed {0} ({1}) yet. Stop not moved.", label, be));
                return;
            }

            int found;
            int moved = MoveStops(pos.MarketPosition, be, out found);
            if (found == 0)
            {
                SetStatus("No working stop found to move.");
                return;
            }

            string msg = moved == 0
                ? "Stop is already at or beyond " + label + "."
                : string.Format("Stop moved to {0} ({1}).", be, label);
            SetStatus(msg);
        }

        // Per-target stop management, runs from the market data thread. Every ladder stop carries its own strategy in
        // its name (_B<0|1>_R<0-5>_G<0|1>): auto BE on/off, a trail type (0 = none / trail switched off), and whether the
        // trail waits for BE. Its BE numbers (plus, trigger) are kept in beSpecs under the same tag. Rules:
        //  - BE on: once profit reaches that target's BE trigger, its stop moves to entry + its BE plus.
        //  - Trail set and "@BE" on: the trail starts once that stop is at its entry + plus (BE) or better, however it
        //    got there (auto BE, MOVE TO BE+, or an earlier move). "@BE" off: the trail runs from the entry.
        //  - A stop only ever tightens. Stops that are not ladder stops (native orders) are left alone here.
        private DateTime lastTargetCheck = DateTime.MinValue;

        private static bool ParseStrategy(string name, out bool be, out int trail, out bool afterBe)
        {
            be = false;
            trail = 0;
            afterBe = false;
            if (name == null || !name.EndsWith("_SL"))
                return false;
            int ib = name.LastIndexOf("_B");
            int ir = name.LastIndexOf("_R");
            int ig = name.LastIndexOf("_G");
            if (ib < 0 || ir < 0 || ib > ir || ib + 2 >= name.Length || ir + 2 >= name.Length)
                return false;
            char cb = name[ib + 2];
            char cr = name[ir + 2];
            if (cb < '0' || cb > '1' || cr < '0' || cr > '5')
                return false;
            be = cb == '1';
            trail = cr - '0';
            afterBe = be;                         // old order names: the trail waited for BE only if BE was on
            if (ig > ir && ig + 2 < name.Length)
            {
                char cg = name[ig + 2];
                if (cg == '0' || cg == '1')
                    afterBe = cg == '1';
            }
            return true;
        }

        // ladder target number (1-4) from an order name, 0 if none
        private static int TargetIndex(string name)
        {
            if (name == null)
                return 0;
            int i = name.LastIndexOf("_T");
            if (i < 0 || i + 2 >= name.Length)
                return 0;
            char c = name[i + 2];
            return c >= '1' && c <= '4' ? c - '0' : 0;
        }

        // BE numbers for a stop. If the add-on was restarted mid-trade they are gone from memory; then the live
        // settings of that target number are used.
        private BeSpec GetBeSpec(string stopName)
        {
            string tag = stopName != null && stopName.EndsWith("_SL") ? stopName.Substring(0, stopName.Length - 3) : stopName;
            lock (beLock)
            {
                BeSpec found;
                if (tag != null && beSpecs.TryGetValue(tag, out found))
                    return found;
            }
            int idx = TargetIndex(stopName) - 1;
            if (idx < 0)
                idx = 0;
            BeSpec r = new BeSpec();
            r.Mode = S.BeMode;
            r.Plus = S.TgBePlus(idx, r.Mode);
            r.Trig = S.TgBeTrig(idx, r.Mode);
            return r;
        }

        private double TrailCandidate(int type, bool isLong, double avg, double tick)
        {
            double px = lastPrice;
            if (type == 1 || type == 2)
            {
                if (atr <= 0)
                    return double.NaN;
                double m = TrailValue(type);
                return isLong ? px - m * atr : px + m * atr;
            }
            if (type == 3)
            {
                if (priorHigh <= 0 || priorLow <= 0)
                    return double.NaN;
                double off = TrailValue(3);
                return isLong ? priorLow - off * tick : priorHigh + off * tick;
            }
            if (type == 4)
            {
                double d = TrailValue(4);
                return isLong ? px - d * tick : px + d * tick;
            }
            if (type == 5)
                return StepTrailStop(isLong, avg, tick);
            return double.NaN;
        }

        private void ManageTargets()
        {
            DateTime now = DateTime.UtcNow;
            if ((now - lastTargetCheck).TotalMilliseconds < 250)
                return;
            lastTargetCheck = now;

            double px = lastPrice;
            if (px <= 0)
                return;
            Position pos = GetPosition();
            if (pos == null)
            {
                beInfo = "";
                return;
            }

            MasterInstrument mi = Instrument.MasterInstrument;
            double tick = mi.TickSize;
            bool isLong = pos.MarketPosition == MarketPosition.Long;
            double avg = pos.AveragePrice;
            double a = atr;
            double profitDist = isLong ? px - avg : avg - px;

            List<Order> toChange = new List<Order>();
            List<string> notes = new List<string>();
            List<string> info = new List<string>();

            foreach (Order o in GetStopOrders(pos.MarketPosition))
            {
                bool be;
                int trail;
                bool afterBe;
                if (o.Name == null || !o.Name.StartsWith(Prefix) || !ParseStrategy(o.Name, out be, out trail, out afterBe))
                    continue;
                if (!be && trail == 0)
                    continue;

                // this target's own BE geometry (plus = where the stop goes, trigger = profit that arms it)
                BeSpec bs = GetBeSpec(o.Name);
                bool beReady = bs.Mode == 0 || a > 0;
                double offset = OffsetFor(bs.Mode, bs.Plus, tick, a);
                double trigDist = OffsetFor(bs.Mode, bs.Trig, tick, a);
                double bePx = mi.RoundToTickSize(avg + (isLong ? offset : -offset));
                bool triggered = beReady && profitDist >= trigDist;

                if (be)
                {
                    int tn = TargetIndex(o.Name);
                    string line = beReady
                        ? string.Format("T{0}: BE arms at +{1:F0} ticks, stop -> entry {2}{3:F0} ticks.", tn, trigDist / tick, isLong ? "+" : "-", offset / tick)
                        : string.Format("T{0}: BE waiting for ATR.", tn);
                    if (!info.Contains(line))
                        info.Add(line);
                }

                double cand = double.NaN;
                string why = "";
                bool beDone = false;

                if ((be || afterBe) && beReady)
                {
                    // stop already at BE or better (by auto BE, MOVE TO BE+, or a trail)
                    beDone = isLong ? o.StopPrice >= bePx - tick * 0.5 : o.StopPrice <= bePx + tick * 0.5;
                    if (be && !beDone && triggered && (isLong ? bePx <= px - tick : bePx >= px + tick))
                    {
                        cand = bePx;
                        why = "BE";
                    }
                }

                if (trail != 0 && (!afterBe || beDone))
                {
                    double t = TrailCandidate(trail, isLong, avg, tick);
                    if (!double.IsNaN(t))
                    {
                        t = mi.RoundToTickSize(t);
                        if (double.IsNaN(cand) || (isLong ? t > cand : t < cand))
                        {
                            cand = t;
                            why = "T" + trail;
                        }
                    }
                }

                if (double.IsNaN(cand))
                    continue;
                if (isLong ? cand > px - tick : cand < px + tick)
                    continue;
                bool tighter = isLong ? cand > o.StopPrice + tick * 0.5 : cand < o.StopPrice - tick * 0.5;
                if (!tighter)
                    continue;

                o.StopPriceChanged = cand;
                toChange.Add(o);
                notes.Add("T" + TargetIndex(o.Name) + " " + why + " " + cand);
            }

            info.Sort();
            beInfo = string.Join("\n", info.ToArray());

            if (toChange.Count > 0)
            {
                Account.Change(toChange.ToArray());
                SetStatus("Stop moved: " + string.Join(", ", notes.ToArray()));
            }
        }

        // Step trail (T5, ATM style). Stateless: from the current profit, work out how many ticks of profit the
        // stop should lock. Step n arms at its profit trigger: the stop sits "stop loss" ticks behind price at that
        // moment (so it locks trigger - stop loss ticks of profit), then follows price in jumps of "frequency"
        // ticks. The highest armed step wins. Returns NaN until the first step arms.
        private double StepTrailStop(bool isLong, double avg, double tick)
        {
            double profit = (isLong ? lastPrice - avg : avg - lastPrice) / tick;
            int steps = Math.Max(1, Math.Min(3, S.AtmSteps));
            int[] trig = new int[] { S.AtmS1Trig, S.AtmS2Trig, S.AtmS3Trig };
            int[] sl = new int[] { S.AtmS1Sl, S.AtmS2Sl, S.AtmS3Sl };
            int[] frq = new int[] { S.AtmS1Freq, S.AtmS2Freq, S.AtmS3Freq };

            bool armed = false;
            double locked = 0;
            for (int i = 0; i < steps; i++)
            {
                if (profit < trig[i])
                    continue;
                double f = Math.Max(1, frq[i]);
                double l = (trig[i] - sl[i]) + Math.Floor((profit - trig[i]) / f) * f;
                if (!armed || l > locked)
                    locked = l;
                armed = true;
            }
            if (!armed)
                return double.NaN;
            return avg + (isLong ? 1 : -1) * locked * tick;
        }

        private double TrailValue(int idx)
        {
            if (idx == 1) return S.Trail1 > 0 ? S.Trail1 : 1.25;
            if (idx == 2) return S.Trail2 > 0 ? S.Trail2 : 0.5;
            if (idx == 3) return Math.Max(0, S.Trail3);
            return S.Trail4 > 0 ? S.Trail4 : 40;
        }

        public void ToggleTrail(int index)
        {
            if (trailIndex == index)
            {
                SetTrail(0, 0);
                SetStatus(TrailName(index) + " off.");
                return;
            }

            string why;
            if (!Ready(out why))
            {
                SetStatus(why);
                return;
            }
            if (GetPosition() == null)
            {
                SetStatus("No open position.");
                return;
            }

            double v = TrailValue(index);
            if (index == 3)
            {
                if (priorHigh <= 0 || priorLow <= 0)
                {
                    SetStatus("Prior candle not ready yet. Check the ATR bars settings.");
                    return;
                }
                SetTrail(3, v);
                SetStatus(string.Format("{0} on: prior candle low (long) / high (short), offset {1} ticks. Stop only tightens.", TrailName(3), v));
                return;
            }

            if (index == 5)
            {
                SetTrail(5, 0);
                SetStatus(TrailName(5) + " on: arms at each step's profit trigger. Stop only tightens.");
                return;
            }

            if (index == 4)
            {
                SetTrail(4, v);
                SetStatus(string.Format("{0} on: fixed {1}-tick distance from price. Stop only tightens.", TrailName(4), v));
                return;
            }

            if (atr <= 0)
            {
                SetStatus("ATR not ready yet. Check the ATR bars settings.");
                return;
            }

            SetTrail(index, v);
            SetStatus(string.Format("{0} on: {1} x ATR ({2:F2} pts). Stop only tightens.", TrailName(index), v, atr));
        }

        private void OnMarketDataUpdate(object sender, MarketDataEventArgs e)
        {
            if (e.MarketDataType == MarketDataType.Bid) { lastBid = e.Price; return; }
            if (e.MarketDataType == MarketDataType.Ask) { lastAsk = e.Price; return; }
            if (e.MarketDataType != MarketDataType.Last)
                return;

            lastPrice = e.Price;
            if (tmrTypeUsed == 2)
                tmrTickCount++;
            ManageTargets();

            if (trailIndex == 0)
                return;

            DateTime now = DateTime.UtcNow;
            if ((now - lastTrailChange).TotalMilliseconds < 300)
                return;

            double a = atr;
            int mode = trailIndex;
            if (mode == 3 && (priorHigh <= 0 || priorLow <= 0))
                return;
            if ((mode == 1 || mode == 2) && a <= 0)
                return;

            Position pos = GetPosition();
            if (pos == null)
            {
                SetTrail(0, 0);
                SetStatus("Trade finished. Trail reset.");
                return;
            }

            double tick = Instrument.MasterInstrument.TickSize;
            bool isLong = pos.MarketPosition == MarketPosition.Long;
            double cand;
            if (mode == 5)
            {
                cand = StepTrailStop(isLong, pos.AveragePrice, tick);
                if (double.IsNaN(cand))
                    return;
            }
            else if (mode == 3)
                cand = isLong ? priorLow - trailMult * tick : priorHigh + trailMult * tick;
            else if (mode == 4)
                cand = isLong ? lastPrice - trailMult * tick : lastPrice + trailMult * tick;
            else
                cand = isLong ? lastPrice - trailMult * a : lastPrice + trailMult * a;
            cand = Instrument.MasterInstrument.RoundToTickSize(cand);

            if (isLong ? cand > lastPrice - tick : cand < lastPrice + tick)
                return;

            int found;
            int moved = MoveStops(pos.MarketPosition, cand, out found);
            if (moved > 0)
            {
                lastTrailChange = now;
                SetStatus(string.Format("{0}: stop -> {1}", TrailName(trailIndex), cand));
            }
        }
    }

    // ====================================================================== panel UI

    internal class PDockPanel : Border
    {
        private static Brush Br(byte r, byte g, byte b)
        {
            SolidColorBrush x = new SolidColorBrush(Color.FromRgb(r, g, b));
            x.Freeze();
            return x;
        }

        private static readonly Brush PanelBg = Br(0x1E, 0x1E, 0x1E);
        private static readonly Brush BoxBg = Br(0x2B, 0x2B, 0x2B);
        private static readonly Brush BoxBorder = Br(0x55, 0x55, 0x55);
        private static readonly Brush Accent = Br(0xEF, 0x6C, 0x00);
        private static readonly Brush Dim = Br(0x9E, 0x9E, 0x9E);
        private static readonly Brush Up = Br(0x4C, 0xAF, 0x50);
        private static readonly Brush Down = Br(0xEF, 0x53, 0x50);
        private static readonly Brush BuyBg = Br(0x1B, 0x6E, 0x2E);
        private static readonly Brush SellBg = Br(0x9A, 0x22, 0x22);
        private static readonly Brush ActBg = Br(0x33, 0x33, 0x33);
        private static readonly Brush FlatBg = Br(0xB2, 0x5A, 0x00);
        private static readonly Brush ArmBg = Br(0xD3, 0x2F, 0x2F);
        private static readonly Brush LiveBg = Br(0xE5, 0x1C, 0x1C);
        private static readonly Brush TrailOn = Br(0x00, 0x8B, 0x8B);
        private static readonly Brush TrailOff = Br(0x33, 0x33, 0x33);

        public readonly AccountSelector AcctSel = new AccountSelector();
        public readonly Button NativeBtn = new Button();
        private PDockEngine eng;
        private PDockSettings S = PDockSettings.Dummy;
        private bool loading;
        private readonly List<Action> loaders = new List<Action>();

        private TextBlock ladderTotalText;
        private StackPanel body;
        private Border liveBanner;
        private TextBlock liveText;
        private TextBlock instText, connText, posText, pnlText, atrText, beInfoText, statusText;
        private Button flatBtn, revBtn;
        private readonly Button[] trailBtns = new Button[5];
        private DateTime flatArm = DateTime.MinValue;
        private DateTime revArm = DateTime.MinValue;
        private string instName = "-";

        private TextBlock tmrText, statsText;

        public PDockPanel()
        {
            Background = PanelBg;
            BorderBrush = Accent;
            BorderThickness = new Thickness(1);
            ClipToBounds = true;

            body = new StackPanel();
            body.Margin = new Thickness(8, 6, 8, 8);

            // header
            Grid head = new Grid();
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            TextBlock title = Txt("PRO DOCK", Accent, 13, true);
            title.VerticalAlignment = VerticalAlignment.Center;
            Put(head, title, 0);
            NativeBtn.Content = "NATIVE";
            NativeBtn.Padding = new Thickness(6, 1, 6, 1);
            NativeBtn.ToolTip = "Show the native Chart Trader. Ctrl+Shift+P brings the dock back.";
            Put(head, NativeBtn, 1);
            body.Children.Add(head);

            // live account banner (shown only when the selected account is not a simulation account)
            liveText = Txt("LIVE ACCOUNT", Brushes.White, 12, true);
            liveText.HorizontalAlignment = HorizontalAlignment.Center;
            liveText.Margin = new Thickness(4, 3, 4, 3);
            liveBanner = new Border();
            liveBanner.Background = LiveBg;
            liveBanner.Margin = new Thickness(0, 4, 0, 0);
            liveBanner.Child = liveText;
            liveBanner.Visibility = Visibility.Collapsed;
            body.Children.Add(liveBanner);

            instText = Txt("-", Brushes.White, 13, true);
            instText.Margin = new Thickness(0, 4, 0, 0);
            body.Children.Add(instText);

            AcctSel.Margin = new Thickness(0, 4, 0, 0);
            body.Children.Add(AcctSel);

            connText = Txt("", Dim, 11, false);
            body.Children.Add(connText);

            posText = Txt("FLAT", Brushes.White, 14, true);
            posText.Margin = new Thickness(0, 6, 0, 0);
            body.Children.Add(posText);
            pnlText = Txt("", Brushes.White, 13, true);
            body.Children.Add(pnlText);
            tmrText = Txt("", Dim, 11, false);
            body.Children.Add(tmrText);

            body.Children.Add(BuildEntrySection());
            body.Children.Add(BuildPositionSection());
            body.Children.Add(BuildStopSection());
            body.Children.Add(BuildSessionSection());
            body.Children.Add(BuildSettingsSection());

            // log
            statusText = Txt("", Dim, 11, false);
            statusText.TextWrapping = TextWrapping.Wrap;
            statusText.Margin = new Thickness(0, 8, 0, 0);
            body.Children.Add(statusText);
            body.Children.Add(Txt("Ctrl+Shift+P: dock / native", Dim, 10, false));

            ScrollViewer sv = new ScrollViewer();
            sv.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            sv.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            sv.Content = body;
            Grid root = new Grid();
            root.Children.Add(sv);
            root.Children.Add(BuildKeypad());
            Child = root;

            LoadAll();
        }

        // ------------------------------------------------------------------ sections
        // 1 ENTRY (how you get in)  2 POSITION (flatten / reverse / cancel)  3 STOP MANAGEMENT (BE, trails, ATM)
        // 4 SESSION (stats)  5 SETTINGS (ATR bars, timer, fees; collapsed)

        private static Expander Section(string title, bool open, StackPanel content)
        {
            Expander ex = new Expander();
            ex.Header = title;
            ex.Foreground = Accent;
            ex.FontWeight = FontWeights.Bold;
            ex.IsExpanded = open;
            ex.Margin = new Thickness(0, 8, 0, 0);
            content.Margin = new Thickness(0, 4, 0, 0);
            // the header colour / weight would otherwise be inherited by everything inside
            content.SetValue(System.Windows.Documents.TextElement.ForegroundProperty, Brushes.White);
            content.SetValue(System.Windows.Documents.TextElement.FontWeightProperty, FontWeights.Normal);
            ex.Content = content;
            return ex;
        }

        private static UIElement Sub(string t)
        {
            TextBlock x = Txt(t, Dim, 10, true);
            x.Margin = new Thickness(0, 8, 0, 0);
            return x;
        }

        private UIElement BuildEntrySection()
        {
            StackPanel sp = new StackPanel();

            // order settings: time in force
            Grid tg = new Grid();
            tg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
            tg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
            Put(tg, Lbl("TIF"), 0);
            ComboBox tif = Combo(new string[] { "GTC", "Day" }, delegate { return S.Tif; }, delegate(int i) { S.Tif = i; });
            tif.ToolTip = "Time in force for entries and their stops and targets";
            Put(tg, tif, 1);
            sp.Children.Add(tg);

            sp.Children.Add(BuildLadder());

            return Section("ENTRY", true, sp);
        }

        private UIElement BuildPositionSection()
        {
            StackPanel sp = new StackPanel();

            // flatten / reverse (two clicks)
            Grid fr = new Grid();
            fr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            fr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            fr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(76) });
            flatBtn = Btn("FLATTEN", FlatBg, OnFlatClick);
            flatBtn.ToolTip = "Cancels all working orders and closes the position. Click twice (second click within 4 s).";
            revBtn = Btn("REVERSE", ActBg, OnRevClick);
            revBtn.ToolTip = "Flips the position with one 2x market order. Click twice (second click within 4 s).";
            Put(fr, flatBtn, 0);
            Put(fr, revBtn, 1);
            ComboBox rm = Combo(new string[] { "Plain", "Ladder" },
                delegate { return S.ReverseMode; }, delegate(int i) { S.ReverseMode = i; });
            rm.ToolTip = "What REVERSE places on the new position (Ladder = current ladder rows, sized to the position)";
            Put(fr, rm, 2);
            sp.Children.Add(fr);

            Button cancelAll = Btn("CANCEL ALL ORDERS", ActBg, delegate { if (eng != null) eng.CancelAll(); });
            cancelAll.Margin = new Thickness(0, 4, 0, 0);
            cancelAll.ToolTip = "Cancels every working order on this instrument (unfilled entries, stops, targets). The position stays open.";
            sp.Children.Add(cancelAll);

            return Section("POSITION", true, sp);
        }

        private UIElement BuildStopSection()
        {
            StackPanel sp = new StackPanel();

            // --- breakeven: the manual button. Auto BE (plus + trigger) is set per target under each ladder row.
            sp.Children.Add(Sub("BREAKEVEN  (button + unit; auto BE is set per target in the ladder)"));
            Grid be = new Grid { Margin = new Thickness(0, 2, 0, 0) };
            be.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            be.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(56) });
            be.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
            Button beBtn = Btn("MOVE TO BE+", ActBg, delegate { if (eng != null) eng.MoveToBe(); });
            beBtn.ToolTip = "Moves every working stop to entry + the value in the box (only if price has passed it)";
            Put(be, beBtn, 0);
            Put(be, DualBox(
                delegate(int m) { return m == 0 ? S.BeTicksVal : S.BeAtrVal; },
                delegate(int m, double v) { if (m == 0) S.BeTicksVal = v; else S.BeAtrVal = v; },
                0, 0), 1);
            ComboBox bm = Combo(new string[] { "Ticks", "ATR" },
                delegate { return S.BeMode; },
                delegate(int i) { S.BeMode = i; });
            bm.ToolTip = "Unit for MOVE TO BE+ and for every per-target BE value in the ladder";
            bm.SelectionChanged += delegate { if (!loading) LoadAll(); };
            Put(be, bm, 2);
            sp.Children.Add(be);

            beInfoText = Txt("", Dim, 11, false);
            beInfoText.TextWrapping = TextWrapping.Wrap;
            sp.Children.Add(beInfoText);

            // --- trails
            sp.Children.Add(Sub("TRAIL  (values for the trail types; click T1-T5 to trail every working stop now)"));
            Grid tr = new Grid { Margin = new Thickness(0, 2, 0, 0) };
            for (int i = 0; i < 5; i++)
                tr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            tr.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            tr.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            string[] names = new string[] { "T1 ATR", "T2 ATR", "T3 Prior", "T4 Ticks", "T5 Steps" };
            string[] tips = new string[]
            {
                "ATR trail: stop = price -/+ value x ATR",
                "ATR trail: stop = price -/+ value x ATR",
                "Prior candle low (long) / high (short), offset in ticks",
                "Fixed distance from price, in ticks",
                "Step trail (ATM style): see the STEP TRAIL rows below"
            };
            for (int i = 0; i < 5; i++)
            {
                int idx = i + 1;
                Button b = Btn(names[i], TrailOff, delegate { if (eng != null) eng.ToggleTrail(idx); });
                b.ToolTip = tips[i];
                b.FontSize = 11;
                b.Padding = new Thickness(0, 5, 0, 5);
                b.Margin = new Thickness(i == 0 ? 0 : 2, 0, 0, 0);
                trailBtns[i] = b;
                Grid.SetColumn(b, i);
                Grid.SetRow(b, 0);
                tr.Children.Add(b);

                if (idx == 5)
                {
                    TextBlock hint = Txt("below", Dim, 10, false);
                    hint.HorizontalAlignment = HorizontalAlignment.Center;
                    hint.VerticalAlignment = VerticalAlignment.Center;
                    Grid.SetColumn(hint, i);
                    Grid.SetRow(hint, 1);
                    tr.Children.Add(hint);
                    continue;
                }

                Func<string> get;
                Action<string> set;
                if (idx == 1) { get = delegate { return Fmt(S.Trail1); }; set = delegate(string s) { S.Trail1 = ParseDbl(s, S.Trail1, 0.05); }; }
                else if (idx == 2) { get = delegate { return Fmt(S.Trail2); }; set = delegate(string s) { S.Trail2 = ParseDbl(s, S.Trail2, 0.05); }; }
                else if (idx == 3) { get = delegate { return Fmt(S.Trail3); }; set = delegate(string s) { S.Trail3 = ParseDbl(s, S.Trail3, 0); }; }
                else { get = delegate { return Fmt(S.Trail4); }; set = delegate(string s) { S.Trail4 = ParseDbl(s, S.Trail4, 0.25); }; }
                TextBox tb = DblBox(get, set, null);
                tb.Margin = new Thickness(i == 0 ? 0 : 2, 2, 0, 0);
                Grid.SetColumn(tb, i);
                Grid.SetRow(tb, 1);
                tr.Children.Add(tb);
            }
            sp.Children.Add(tr);

            // --- step trail rows (T5)
            sp.Children.Add(BuildStepTrail());

            return Section("STOP MANAGEMENT", true, sp);
        }

        private UIElement BuildSessionSection()
        {
            StackPanel sp = new StackPanel();
            statsText = Txt("", Brushes.White, 11, false);
            statsText.TextWrapping = TextWrapping.Wrap;
            sp.Children.Add(statsText);
            return Section("SESSION", true, sp);
        }

        private UIElement BuildSettingsSection()
        {
            StackPanel sp = new StackPanel();

            atrText = Txt("ATR: waiting for bars...", Brushes.White, 12, false);
            sp.Children.Add(atrText);

            // ATR bars
            sp.Children.Add(Sub("ATR BARS"));
            Grid ag = new Grid { Margin = new Thickness(0, 2, 0, 0) };
            ag.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
            ag.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
            ag.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
            ag.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
            ag.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
            Action restart = delegate { if (eng != null) eng.RestartBars(); };
            Put(ag, Lbl("Period"), 0);
            Put(ag, IntBox(delegate { return S.AtrPeriod.ToString(); }, delegate(string s) { S.AtrPeriod = ParseInt(s, S.AtrPeriod, 1); }, restart), 1);
            Put(ag, Lbl(" Bars"), 2);
            ComboBox bt = Combo(new string[] { "Min", "Tick", "Range" },
                delegate { return S.BarType; }, delegate(int i) { S.BarType = i; });
            bt.SelectionChanged += delegate { if (!loading) restart(); };
            Put(ag, bt, 3);
            Put(ag, IntBox(delegate { return S.BarVal.ToString(); }, delegate(string s) { S.BarVal = ParseInt(s, S.BarVal, 1); }, restart), 4);
            sp.Children.Add(ag);

            // timer + session
            sp.Children.Add(Sub("BAR TIMER / SESSION"));
            Grid t1 = new Grid { Margin = new Thickness(0, 2, 0, 0) };
            t1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
            t1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
            t1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
            Action restartTimer = delegate { if (eng != null) eng.RestartTimerBars(); };
            Put(t1, Lbl("Bar timer"), 0);
            ComboBox tt = Combo(new string[] { "Minute", "Second", "Tick" },
                delegate { return S.TmrType; }, delegate(int i) { S.TmrType = i; });
            tt.SelectionChanged += delegate { if (!loading) restartTimer(); };
            Put(t1, tt, 1);
            Put(t1, IntBox(delegate { return S.TmrVal.ToString(); }, delegate(string s) { S.TmrVal = ParseInt(s, S.TmrVal, 1); }, restartTimer), 2);
            sp.Children.Add(t1);

            Action refreshStats = delegate { if (eng != null) eng.InvalidateStats(); };
            Grid t2 = new Grid { Margin = new Thickness(0, 4, 0, 0) };
            t2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(140) });
            t2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
            Put(t2, Lbl("Session start (hour)"), 0);
            Put(t2, IntBox(delegate { return S.SessionHour.ToString(); },
                delegate(string s) { S.SessionHour = Math.Min(23, ParseInt(s, S.SessionHour, 0)); }, refreshStats), 1);
            sp.Children.Add(t2);

            Grid t3 = new Grid { Margin = new Thickness(0, 4, 0, 0) };
            t3.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(140) });
            t3.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
            Put(t3, Lbl("Fee / side ($)"), 0);
            Put(t3, DblBox(delegate { return Fmt(S.CommFee); },
                delegate(string s) { S.CommFee = ParseDbl(s, S.CommFee, 0); }, refreshStats), 1);
            sp.Children.Add(t3);

            CheckBox io = Check("This instrument only", delegate { return S.StatsInstrOnly; },
                delegate(bool b) { S.StatsInstrOnly = b; refreshStats(); });
            io.Margin = new Thickness(0, 4, 0, 0);
            sp.Children.Add(io);

            return Section("SETTINGS", false, sp);
        }

        // ------------------------------------------------------------------ binding

        public void Bind(PDockEngine e, string instrumentName)
        {
            eng = e;
            S = e != null ? e.S : PDockSettings.Dummy;
            instName = instrumentName;
            LoadAll();
            SetEnabledAll(e != null);
        }

        private void SetEnabledAll(bool on)
        {
            foreach (UIElement u in body.Children)
            {
                if (u == AcctSel)
                    continue;
                u.IsEnabled = on || u is Grid && ((Grid)u).Children.Contains(NativeBtn);
            }
        }

        private void LoadAll()
        {
            loading = true;
            try
            {
                foreach (Action a in loaders)
                    a();
            }
            finally
            {
                loading = false;
            }
        }

        private static void Persist()
        {
            PDockSettings.Save();
        }

        // ------------------------------------------------------------------ live refresh

        public void Refresh()
        {
            instText.Text = instName;

            // live account banner + thick red border
            bool live = eng != null && !PDockUtil.IsSim(eng.Account);
            liveBanner.Visibility = live ? Visibility.Visible : Visibility.Collapsed;
            BorderBrush = live ? LiveBg : Accent;
            BorderThickness = new Thickness(live ? 3 : 1);
            if (live)
                liveText.Text = "LIVE ACCOUNT  -  " + eng.Account.Name;

            if (eng == null)
            {
                posText.Text = "-";
                pnlText.Text = "";
                atrText.Text = "";
                beInfoText.Text = "";
                statusText.Text = "Waiting for an account and an instrument.";
                connText.Text = "";
                return;
            }

            bool linked = eng.Account.Connection != null && eng.Account.Connection.Status == ConnectionStatus.Connected;
            if (DateTime.UtcNow < eng.RejectUntil)
            {
                connText.Text = "ORDER REJECTED - see Control Center log";
                connText.Foreground = Down;
            }
            else
            {
                connText.Text = linked ? "Connected" : "NOT CONNECTED";
                connText.Foreground = linked ? Up : Down;
            }

            posText.Text = eng.PositionText();

            double cash, ticks;
            if (eng.PnlInfo(out cash, out ticks))
            {
                pnlText.Text = string.Format("{0}{1:F2}  ({2:+0;-0;0} ticks)", cash >= 0 ? "+$" : "-$", Math.Abs(cash), ticks);
                pnlText.Foreground = cash >= 0 ? Up : Down;
            }
            else
            {
                pnlText.Text = "";
            }

            double a = eng.Atr;
            double tick = eng.Instrument.MasterInstrument.TickSize;
            atrText.Text = a > 0
                ? string.Format("ATR({0}): {1:F2} pts / {2:F0} ticks", eng.AtrPeriodUsed, a, a / tick)
                : "ATR: waiting for bars...";

            beInfoText.Text = eng.BeInfo;
            statusText.Text = eng.GetLogText();

            for (int i = 0; i < 5; i++)
            {
                trailBtns[i].Background = eng.TrailIndex == i + 1 ? TrailOn : TrailOff;
            }

            PDockStats st = eng.GetStats();
            tmrText.Text = eng.GetTimerText();
            statsText.Text = eng.StatsText(st);
            statsText.Foreground = st != null && st.Trades > 0 ? (st.Net >= 0 ? Up : Down) : Brushes.White;

            DateTime now = DateTime.UtcNow;
            if (now >= flatArm) { flatBtn.Content = "FLATTEN"; flatBtn.Background = FlatBg; }
            if (now >= revArm) { revBtn.Content = "REVERSE"; revBtn.Background = ActBg; }
        }

        // ------------------------------------------------------------------ guarded buttons

        private void OnFlatClick(object sender, RoutedEventArgs e)
        {
            if (eng == null)
                return;
            DateTime now = DateTime.UtcNow;
            if (now < flatArm)
            {
                flatArm = DateTime.MinValue;
                flatBtn.Content = "FLATTEN";
                flatBtn.Background = FlatBg;
                eng.Flatten();
                return;
            }
            flatArm = now.AddSeconds(4);
            flatBtn.Content = "CONFIRM";
            flatBtn.Background = ArmBg;
        }

        private void OnRevClick(object sender, RoutedEventArgs e)
        {
            if (eng == null)
                return;
            DateTime now = DateTime.UtcNow;
            if (now < revArm)
            {
                revArm = DateTime.MinValue;
                revBtn.Content = "REVERSE";
                revBtn.Background = ActBg;
                eng.Reverse();
                return;
            }
            revArm = now.AddSeconds(4);
            revBtn.Content = "CONFIRM";
            revBtn.Background = ArmBg;
        }

        // ------------------------------------------------------------------ ladder (multi-target) + step trail

        // f: 0 qty, 1 stop loss, 2 profit, 3 auto BE (0/1), 4 trail type (0 none, 1-5)
        private int TgGet(int i, int f)
        {
            switch (i)
            {
                case 0: return f == 0 ? S.Tg1Qty : f == 1 ? S.Tg1Sl : f == 2 ? S.Tg1Tp : f == 3 ? S.Tg1Be : S.Tg1Trail;
                case 1: return f == 0 ? S.Tg2Qty : f == 1 ? S.Tg2Sl : f == 2 ? S.Tg2Tp : f == 3 ? S.Tg2Be : S.Tg2Trail;
                case 2: return f == 0 ? S.Tg3Qty : f == 1 ? S.Tg3Sl : f == 2 ? S.Tg3Tp : f == 3 ? S.Tg3Be : S.Tg3Trail;
                default: return f == 0 ? S.Tg4Qty : f == 1 ? S.Tg4Sl : f == 2 ? S.Tg4Tp : f == 3 ? S.Tg4Be : S.Tg4Trail;
            }
        }

        private void TgSet(int i, int f, int v)
        {
            switch (i)
            {
                case 0: if (f == 0) S.Tg1Qty = v; else if (f == 1) S.Tg1Sl = v; else if (f == 2) S.Tg1Tp = v; else if (f == 3) S.Tg1Be = v; else S.Tg1Trail = v; break;
                case 1: if (f == 0) S.Tg2Qty = v; else if (f == 1) S.Tg2Sl = v; else if (f == 2) S.Tg2Tp = v; else if (f == 3) S.Tg2Be = v; else S.Tg2Trail = v; break;
                case 2: if (f == 0) S.Tg3Qty = v; else if (f == 1) S.Tg3Sl = v; else if (f == 2) S.Tg3Tp = v; else if (f == 3) S.Tg3Be = v; else S.Tg3Trail = v; break;
                default: if (f == 0) S.Tg4Qty = v; else if (f == 1) S.Tg4Sl = v; else if (f == 2) S.Tg4Tp = v; else if (f == 3) S.Tg4Be = v; else S.Tg4Trail = v; break;
            }
        }

        // trail On switch and "trail only after BE" switch, per target
        private int TrOnGet(int i) { return i == 0 ? S.Tg1TrOn : i == 1 ? S.Tg2TrOn : i == 2 ? S.Tg3TrOn : S.Tg4TrOn; }
        private void TrOnSet(int i, int v) { if (i == 0) S.Tg1TrOn = v; else if (i == 1) S.Tg2TrOn = v; else if (i == 2) S.Tg3TrOn = v; else S.Tg4TrOn = v; }
        private int AftGet(int i) { return i == 0 ? S.Tg1After : i == 1 ? S.Tg2After : i == 2 ? S.Tg3After : S.Tg4After; }
        private void AftSet(int i, int v) { if (i == 0) S.Tg1After = v; else if (i == 1) S.Tg2After = v; else if (i == 2) S.Tg3After = v; else S.Tg4After = v; }

        private UIElement BuildLadder()
        {
            StackPanel sp = new StackPanel();
            sp.Children.Add(Sub("LADDER  (1-4 targets, ticks; one target = a plain bracket)"));

            // add / remove target
            Grid top = new Grid { Margin = new Thickness(0, 2, 0, 0) };
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Put(top, Lbl("Targets (1-4)"), 0);
            Button add = Btn("+ add", ActBg, delegate { S.TgtCount = Math.Min(4, S.TgtCount + 1); Persist(); LoadAll(); });
            add.Padding = new Thickness(6, 2, 6, 2);
            add.Margin = new Thickness(4, 0, 0, 0);
            Put(top, add, 1);
            Button rem = Btn("- remove", ActBg, delegate { S.TgtCount = Math.Max(1, S.TgtCount - 1); Persist(); LoadAll(); });
            rem.Padding = new Thickness(6, 2, 6, 2);
            rem.Margin = new Thickness(2, 0, 0, 0);
            Put(top, rem, 2);
            sp.Children.Add(top);

            Grid hdr = new Grid { Margin = new Thickness(0, 6, 0, 0) };
            SetLadderCols(hdr);
            Put(hdr, Txt("Qty", Dim, 10, false), 1);
            Put(hdr, Txt("SL", Dim, 10, false), 2);
            Put(hdr, Txt("TP", Dim, 10, false), 3);
            Put(hdr, Txt("BE", Dim, 10, false), 4);
            Put(hdr, Txt("On", Dim, 10, false), 5);
            Put(hdr, Txt("@BE", Dim, 10, false), 6);
            Put(hdr, Txt("Trail", Dim, 10, false), 7);
            ((FrameworkElement)hdr.Children[hdr.Children.Count - 4]).ToolTip = "Auto breakeven for this target (its plus and trigger are in the row below)";
            ((FrameworkElement)hdr.Children[hdr.Children.Count - 3]).ToolTip = "Trail on / off for this target";
            ((FrameworkElement)hdr.Children[hdr.Children.Count - 2]).ToolTip = "Trail starts only after this target's stop is at BE+ or better";
            sp.Children.Add(hdr);

            for (int i = 0; i < 4; i++)
            {
                int ti = i;
                StackPanel blk = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };

                Grid g = new Grid();
                SetLadderCols(g);
                Put(g, Txt("T" + (i + 1), Accent, 12, true), 0);
                Action after = delegate { LoadAll(); };
                Put(g, IntBox(delegate { return TgGet(ti, 0).ToString(); }, delegate(string t) { TgSet(ti, 0, ParseInt(t, TgGet(ti, 0), 0)); }, after), 1);
                Put(g, IntBox(delegate { return TgGet(ti, 1).ToString(); }, delegate(string t) { TgSet(ti, 1, ParseInt(t, TgGet(ti, 1), 1)); }, null), 2);
                Put(g, IntBox(delegate { return TgGet(ti, 2).ToString(); }, delegate(string t) { TgSet(ti, 2, ParseInt(t, TgGet(ti, 2), 0)); }, null), 3);
                CheckBox beCb = Check("", delegate { return TgGet(ti, 3) == 1; }, delegate(bool v) { TgSet(ti, 3, v ? 1 : 0); LoadAll(); });
                beCb.HorizontalAlignment = HorizontalAlignment.Center;
                beCb.ToolTip = "Auto BE for this target: when profit reaches its BE trigger (row below), its stop moves to entry + its BE plus";
                Put(g, beCb, 4);

                CheckBox onCb = Check("", delegate { return TrOnGet(ti) == 1; }, delegate(bool v) { TrOnSet(ti, v ? 1 : 0); });
                onCb.HorizontalAlignment = HorizontalAlignment.Center;
                onCb.ToolTip = "Trail on / off for this target (the trail type is kept while it is off)";
                Put(g, onCb, 5);

                CheckBox afCb = Check("", delegate { return AftGet(ti) == 1; }, delegate(bool v) { AftSet(ti, v ? 1 : 0); LoadAll(); });
                afCb.HorizontalAlignment = HorizontalAlignment.Center;
                afCb.ToolTip = "Start this target's trail only after its stop is at its BE+ or better. Pair with the BE box (auto BE) or use MOVE TO BE+, otherwise nothing moves the stop to BE and the trail never starts.";
                Put(g, afCb, 6);

                ComboBox st = Combo(new string[] { "None", "T1 ATR", "T2 ATR", "T3 Prior", "T4 Ticks", "T5 Steps" },
                    delegate { return TgGet(ti, 4); }, delegate(int v) { TgSet(ti, 4, v); });
                st.ToolTip = "Trail type for this target's stop. Values are in the TRAIL section.";
                Grid.SetColumn(st, 7);
                st.Margin = new Thickness(3, 0, 0, 0);
                g.Children.Add(st);
                blk.Children.Add(g);

                // this target's own breakeven: plus (where the stop goes) and trigger (profit that arms it)
                Grid g2 = new Grid { Margin = new Thickness(0, 2, 0, 0) };
                g2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
                g2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
                g2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(52) });
                g2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
                g2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(52) });
                g2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                TextBlock plusLbl = Txt("BE +", Dim, 10, false);
                plusLbl.VerticalAlignment = VerticalAlignment.Center;
                plusLbl.ToolTip = "When this target's BE fires, its stop goes to entry + this (also the level its trail waits for with @BE)";
                Put(g2, plusLbl, 1);
                Put(g2, DualBox(
                    delegate(int m) { return S.TgBePlus(ti, m); },
                    delegate(int m, double v) { S.SetTgBePlus(ti, m, v); },
                    0, 0), 2);

                TextBlock trigLbl = Txt("Trig", Dim, 10, false);
                trigLbl.VerticalAlignment = VerticalAlignment.Center;
                trigLbl.HorizontalAlignment = HorizontalAlignment.Right;
                trigLbl.Margin = new Thickness(0, 0, 4, 0);
                trigLbl.ToolTip = "Profit that arms this target's BE";
                Put(g2, trigLbl, 3);
                Put(g2, DualBox(
                    delegate(int m) { return S.TgBeTrig(ti, m); },
                    delegate(int m, double v) { S.SetTgBeTrig(ti, m, v); },
                    1, 0.05), 4);

                TextBlock unit = Txt("", Dim, 10, false);
                unit.VerticalAlignment = VerticalAlignment.Center;
                unit.Margin = new Thickness(4, 0, 0, 0);
                Put(g2, unit, 5);
                loaders.Add(delegate
                {
                    unit.Text = S.BeMode == 0 ? "ticks" : "x ATR";
                    // dimmed while neither BE nor @BE uses these numbers
                    g2.Opacity = TgGet(ti, 3) == 1 || AftGet(ti) == 1 ? 1.0 : 0.45;
                });
                blk.Children.Add(g2);

                loaders.Add(delegate { blk.Visibility = ti < Math.Max(1, Math.Min(4, S.TgtCount)) ? Visibility.Visible : Visibility.Collapsed; });
                sp.Children.Add(blk);
            }

            ladderTotalText = Txt("", Dim, 11, false);
            ladderTotalText.Margin = new Thickness(0, 4, 0, 0);
            loaders.Add(delegate
            {
                int tot = 0;
                int n = Math.Max(1, Math.Min(4, S.TgtCount));
                for (int i = 0; i < n; i++)
                    tot += Math.Max(0, TgGet(i, 0));
                ladderTotalText.Text = "Entry size = " + tot + " contract" + (tot == 1 ? "" : "s") + "  (T1-T" + n + "; qty 0 skips a target)";
            });
            sp.Children.Add(ladderTotalText);

            // entry buttons: market / ask / bid
            string[] kinds = new string[] { "MKT", "ASK", "BID" };
            string[] tips = new string[]
            {
                "Market order",
                "Limit order at the current ask",
                "Limit order at the current bid"
            };
            for (int k = 0; k < 3; k++)
            {
                int kind = k;
                Grid eg = new Grid { Margin = new Thickness(0, k == 0 ? 6 : 3, 0, 0) };
                eg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                eg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                Button b = Btn("BUY " + kinds[k], BuyBg, delegate { if (eng != null) eng.PlaceLadder(true, kind); });
                b.ToolTip = tips[k] + ", then one OCO stop + target per ladder row";
                Put(eg, b, 0);
                Button se = Btn("SELL " + kinds[k], SellBg, delegate { if (eng != null) eng.PlaceLadder(false, kind); });
                se.ToolTip = tips[k] + ", then one OCO stop + target per ladder row";
                se.Margin = new Thickness(3, 0, 0, 0);
                Put(eg, se, 1);
                sp.Children.Add(eg);
            }
            return sp;
        }

        private static void SetLadderCols(Grid g)
        {
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });   // T#
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });   // qty
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });   // SL
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });   // TP
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });   // BE
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });   // trail on
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });   // trail after BE
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // trail type
        }

        private int AtmGet(int step, int f)
        {
            // f: 0 stop loss, 1 profit trigger, 2 frequency
            if (step == 0) return f == 0 ? S.AtmS1Sl : f == 1 ? S.AtmS1Trig : S.AtmS1Freq;
            if (step == 1) return f == 0 ? S.AtmS2Sl : f == 1 ? S.AtmS2Trig : S.AtmS2Freq;
            return f == 0 ? S.AtmS3Sl : f == 1 ? S.AtmS3Trig : S.AtmS3Freq;
        }

        private void AtmSet(int step, int f, int v)
        {
            if (step == 0) { if (f == 0) S.AtmS1Sl = v; else if (f == 1) S.AtmS1Trig = v; else S.AtmS1Freq = v; }
            else if (step == 1) { if (f == 0) S.AtmS2Sl = v; else if (f == 1) S.AtmS2Trig = v; else S.AtmS2Freq = v; }
            else { if (f == 0) S.AtmS3Sl = v; else if (f == 1) S.AtmS3Trig = v; else S.AtmS3Freq = v; }
        }

        // steps in use, always 1-3 (a saved value outside that range must never hide the rows)
        private int StepsN()
        {
            return Math.Max(1, Math.Min(3, S.AtmSteps));
        }

        // Step trail (T5). All three step rows are always shown; rows past the "Steps" count are dimmed and locked
        // so the fields never look like they are missing. A live line below spells out what the numbers do.
        private UIElement BuildStepTrail()
        {
            StackPanel sp = new StackPanel();
            sp.Children.Add(Sub("STEP TRAIL  (T5, ticks)"));

            Grid tr = new Grid { Margin = new Thickness(0, 2, 0, 0) };
            tr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });
            tr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(80) });
            Put(tr, Lbl("Steps"), 0);
            ComboBox steps = Combo(new string[] { "1 Step", "2 Steps", "3 Steps" },
                delegate { return StepsN() - 1; }, delegate(int i) { S.AtmSteps = i + 1; });
            steps.ToolTip = "How many steps are active. Step n arms at its profit trigger: the stop locks (trigger - stop loss) ticks of profit, then follows in jumps of 'frequency' ticks. The highest armed step wins.";
            steps.SelectionChanged += delegate { if (!loading) LoadAll(); };
            Put(tr, steps, 1);
            sp.Children.Add(tr);

            Grid hdr = new Grid { Margin = new Thickness(0, 4, 0, 0) };
            SetAtmCols(hdr);
            Put(hdr, Txt("Stop loss", Dim, 10, false), 1);
            Put(hdr, Txt("Trigger", Dim, 10, false), 2);
            Put(hdr, Txt("Freq", Dim, 10, false), 3);
            ((FrameworkElement)hdr.Children[hdr.Children.Count - 3]).ToolTip = "Ticks the stop sits behind price at the moment the step arms. Profit locked at arming = Trigger - Stop loss.";
            ((FrameworkElement)hdr.Children[hdr.Children.Count - 2]).ToolTip = "Profit in ticks (from entry) that arms this step.";
            ((FrameworkElement)hdr.Children[hdr.Children.Count - 1]).ToolTip = "After arming, the stop moves once for every this-many ticks of extra profit.";
            sp.Children.Add(hdr);

            Action after = delegate { LoadAll(); };
            for (int i = 0; i < 3; i++)
            {
                int si = i;
                Grid g = new Grid { Margin = new Thickness(0, 2, 0, 0) };
                SetAtmCols(g);
                Put(g, Txt("Step " + (i + 1), Dim, 11, false), 0);
                Put(g, IntBox(delegate { return AtmGet(si, 0).ToString(); }, delegate(string t) { AtmSet(si, 0, ParseInt(t, AtmGet(si, 0), 0)); }, after), 1);
                Put(g, IntBox(delegate { return AtmGet(si, 1).ToString(); }, delegate(string t) { AtmSet(si, 1, ParseInt(t, AtmGet(si, 1), 1)); }, after), 2);
                Put(g, IntBox(delegate { return AtmGet(si, 2).ToString(); }, delegate(string t) { AtmSet(si, 2, ParseInt(t, AtmGet(si, 2), 1)); }, after), 3);
                loaders.Add(delegate
                {
                    bool on = si < StepsN();
                    g.IsEnabled = on;
                    g.Opacity = on ? 1.0 : 0.35;
                });
                sp.Children.Add(g);
            }

            TextBlock info = Txt("", Dim, 10, false);
            info.TextWrapping = TextWrapping.Wrap;
            info.Margin = new Thickness(0, 4, 0, 0);
            loaders.Add(delegate
            {
                StringBuilder sb = new StringBuilder();
                int n = StepsN();
                for (int i = 0; i < n; i++)
                {
                    int sl = AtmGet(i, 0), trig = AtmGet(i, 1), f = Math.Max(1, AtmGet(i, 2));
                    sb.AppendFormat("Step {0}: at +{1} ticks the stop locks {2:+0;-0;0} ticks, then moves every {3} tick{4}.",
                        i + 1, trig, trig - sl, f, f == 1 ? "" : "s");
                    if (i < n - 1)
                        sb.Append("\n");
                }
                info.Text = sb.ToString();
            });
            sp.Children.Add(info);
            return sp;
        }

        private static void SetAtmCols(Grid g)
        {
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }

        // ------------------------------------------------------------------ widget helpers

        private static void Put(Grid g, UIElement e, int col)
        {
            Grid.SetColumn(e, col);
            g.Children.Add(e);
        }

        private static TextBlock Txt(string t, Brush fg, double size, bool bold)
        {
            TextBlock x = new TextBlock();
            x.Text = t;
            x.Foreground = fg;
            x.FontSize = size;
            if (bold) x.FontWeight = FontWeights.Bold;
            x.TextTrimming = TextTrimming.CharacterEllipsis;
            return x;
        }

        private static TextBlock Lbl(string t)
        {
            TextBlock x = Txt(t, Dim, 12, false);
            x.VerticalAlignment = VerticalAlignment.Center;
            return x;
        }

        private static Button Btn(string text, Brush bg, RoutedEventHandler click)
        {
            Button b = new Button();
            b.Content = text;
            b.Background = bg;
            b.Foreground = Brushes.White;
            b.FontWeight = FontWeights.Bold;
            b.Padding = new Thickness(2, 5, 2, 5);
            b.Click += click;
            return b;
        }

        private static string Fmt(double v)
        {
            return v.ToString("0.##", CultureInfo.InvariantCulture);
        }

        private static int ParseInt(string s, int fallback, int min)
        {
            int v;
            if (!int.TryParse(s.Trim(), out v))
                v = fallback;
            return Math.Max(min, v);
        }

        private static double ParseDbl(string s, double fallback, double min)
        {
            double v;
            if (!double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v))
                v = fallback;
            return Math.Max(min, v);
        }

        private TextBox IntBox(Func<string> get, Action<string> set, Action after)
        {
            return NumBox(get, set, after, 1, 10, false);
        }

        private TextBox DblBox(Func<string> get, Action<string> set, Action after)
        {
            return NumBox(get, set, after, 0.25, 1, true);
        }

        // A breakeven number that follows the Ticks / ATR unit: whole ticks in Ticks mode, decimals in ATR mode.
        // get / set take the mode (0 ticks, 1 ATR); both modes keep their own value.
        private Grid DualBox(Func<int, double> get, Action<int, double> set, double minTicks, double minAtr)
        {
            Grid g = new Grid();
            TextBox t = NumBox(
                delegate { return Fmt(get(0)); },
                delegate(string s) { set(0, Math.Max(minTicks, Math.Round(ParseDbl(s, get(0), minTicks)))); },
                null, 1, 10, false);
            TextBox a = NumBox(
                delegate { return Fmt(get(1)); },
                delegate(string s) { set(1, ParseDbl(s, get(1), minAtr)); },
                null, 0.05, 0.25, true);
            g.Children.Add(t);
            g.Children.Add(a);
            loaders.Add(delegate
            {
                t.Visibility = S.BeMode == 0 ? Visibility.Visible : Visibility.Collapsed;
                a.Visibility = S.BeMode == 0 ? Visibility.Collapsed : Visibility.Visible;
            });
            return g;
        }

        // The chart window turns typed characters into its symbol search, so these boxes are not
        // typed into. Click = on-panel number pad, mouse wheel = nudge (Shift = big step).
        private TextBox NumBox(Func<string> get, Action<string> set, Action after, double step, double bigStep, bool dot)
        {
            TextBox tb = new TextBox();
            tb.Background = BoxBg;
            tb.Foreground = Brushes.White;
            tb.BorderBrush = BoxBorder;
            tb.TextAlignment = TextAlignment.Center;
            tb.Padding = new Thickness(1, 3, 1, 3);
            tb.IsReadOnly = true;
            tb.Focusable = false;
            tb.Cursor = Cursors.Hand;
            tb.ToolTip = "Click for the number pad, or use the mouse wheel (Shift = big step)";
            loaders.Add(delegate { tb.Text = get(); });

            Action<string> commit = delegate(string text)
            {
                set(text);
                Persist();
                tb.Text = get();
                if (after != null)
                    after();
            };

            tb.PreviewMouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
            {
                OpenKeypad(tb, dot, commit);
                e.Handled = true;
            };

            tb.PreviewMouseWheel += delegate(object s, MouseWheelEventArgs e)
            {
                double cur;
                if (!double.TryParse(tb.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out cur))
                    return;
                double st = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? bigStep : step;
                cur += e.Delta > 0 ? st : -st;
                commit(Fmt(cur));
                e.Handled = true;
            };
            return tb;
        }

        // ------------------------------------------------------------------ number pad overlay

        private Grid keypad;
        private TextBlock keyDisp, keyWas;
        private Button keyDotBtn;
        private TextBox keyTarget;
        private string keyBuf = "";
        private bool keyFresh;
        private bool keyDotOk;
        private Action<string> keyCommit;

        private Grid BuildKeypad()
        {
            keypad = new Grid();
            keypad.Background = new SolidColorBrush(Color.FromArgb(0xCC, 0, 0, 0));
            keypad.Visibility = Visibility.Collapsed;
            keypad.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
            {
                if (ReferenceEquals(e.OriginalSource, keypad))
                    CloseKeypad(false);
            };

            Border card = new Border();
            card.Background = PanelBg;
            card.BorderBrush = Accent;
            card.BorderThickness = new Thickness(1);
            card.Margin = new Thickness(14);
            card.MaxWidth = 250;
            card.VerticalAlignment = VerticalAlignment.Center;
            card.HorizontalAlignment = HorizontalAlignment.Stretch;

            StackPanel sp = new StackPanel();
            sp.Margin = new Thickness(10);

            keyWas = Txt("", Dim, 11, false);
            sp.Children.Add(keyWas);

            Border dispBox = new Border();
            dispBox.Background = BoxBg;
            dispBox.BorderBrush = BoxBorder;
            dispBox.BorderThickness = new Thickness(1);
            dispBox.Margin = new Thickness(0, 4, 0, 8);
            keyDisp = Txt("0", Brushes.White, 22, true);
            keyDisp.HorizontalAlignment = HorizontalAlignment.Right;
            keyDisp.Margin = new Thickness(6, 4, 6, 4);
            dispBox.Child = keyDisp;
            sp.Children.Add(dispBox);

            string[] keys = new string[] { "7", "8", "9", "4", "5", "6", "1", "2", "3", ".", "0", "<" };
            Grid pad = new Grid();
            for (int c = 0; c < 3; c++)
                pad.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (int r = 0; r < 4; r++)
                pad.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (int i = 0; i < keys.Length; i++)
            {
                string k = keys[i];
                Button b = Btn(k == "<" ? "DEL" : k, ActBg, delegate { KeyPress(k); });
                b.FontSize = 16;
                b.Padding = new Thickness(0, 8, 0, 8);
                b.Margin = new Thickness(2);
                if (k == ".")
                    keyDotBtn = b;
                Grid.SetColumn(b, i % 3);
                Grid.SetRow(b, i / 3);
                pad.Children.Add(b);
            }
            sp.Children.Add(pad);

            Grid act = new Grid { Margin = new Thickness(0, 6, 0, 0) };
            act.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            act.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Button cancel = Btn("CANCEL", ActBg, delegate { CloseKeypad(false); });
            cancel.Margin = new Thickness(2);
            Put(act, cancel, 0);
            Button ok = Btn("OK", BuyBg, delegate { CloseKeypad(true); });
            ok.Margin = new Thickness(2);
            Put(act, ok, 1);
            sp.Children.Add(act);

            card.Child = sp;
            keypad.Children.Add(card);
            return keypad;
        }

        private void OpenKeypad(TextBox tb, bool allowDot, Action<string> commit)
        {
            if (keypad == null)
                return;
            if (keyTarget != null)
                keyTarget.BorderBrush = BoxBorder;
            keyTarget = tb;
            keyBuf = tb.Text;
            keyFresh = true;           // first key replaces the current value
            keyDotOk = allowDot;
            keyCommit = commit;
            keyDotBtn.IsEnabled = allowDot;
            tb.BorderBrush = Accent;
            keyWas.Text = "Current value: " + tb.Text;
            keyDisp.Text = keyBuf.Length > 0 ? keyBuf : "0";
            keypad.Visibility = Visibility.Visible;
        }

        private void KeyPress(string k)
        {
            if (k == "<")
            {
                if (keyFresh) { keyBuf = ""; keyFresh = false; }
                else if (keyBuf.Length > 0) keyBuf = keyBuf.Substring(0, keyBuf.Length - 1);
            }
            else if (k == ".")
            {
                if (!keyDotOk)
                    return;
                if (keyFresh) { keyBuf = ""; keyFresh = false; }
                if (keyBuf.IndexOf('.') < 0)
                    keyBuf += keyBuf.Length == 0 ? "0." : ".";
            }
            else
            {
                if (keyFresh) { keyBuf = ""; keyFresh = false; }
                if (keyBuf.Length < 8)
                    keyBuf += k;
            }
            keyDisp.Text = keyBuf.Length > 0 ? keyBuf : "0";
        }

        private void CloseKeypad(bool ok)
        {
            keypad.Visibility = Visibility.Collapsed;
            if (keyTarget != null)
                keyTarget.BorderBrush = BoxBorder;
            Action<string> c = keyCommit;
            string v = keyBuf;
            keyTarget = null;
            keyCommit = null;
            if (ok && c != null && v.Length > 0 && v != "." && !keyFresh)
                c(v);
        }

        private ComboBox Combo(string[] items, Func<int> get, Action<int> set)
        {
            ComboBox cb = new ComboBox();
            foreach (string s in items)
                cb.Items.Add(s);
            loaders.Add(delegate { cb.SelectedIndex = Math.Max(0, Math.Min(items.Length - 1, get())); });
            cb.SelectionChanged += delegate
            {
                if (loading || cb.SelectedIndex < 0)
                    return;
                set(cb.SelectedIndex);
                Persist();
            };
            return cb;
        }

        private CheckBox Check(string text, Func<bool> get, Action<bool> set)
        {
            CheckBox c = new CheckBox();
            c.Content = text;
            c.Foreground = Brushes.White;
            c.VerticalAlignment = VerticalAlignment.Center;
            loaders.Add(delegate { c.IsChecked = get(); });
            c.Click += delegate
            {
                if (loading)
                    return;
                set(c.IsChecked == true);
                Persist();
            };
            return c;
        }
    }

    internal static class PDockFmt
    {
        public static string Money(double v)
        {
            return (v >= 0 ? "+$" : "-$") + Math.Abs(v).ToString("N2", CultureInfo.InvariantCulture);
        }
    }

    internal static class PDockUtil
    {
        public static object ReadProp(object o, string name)
        {
            try
            {
                if (o == null)
                    return null;
                PropertyInfo pi = o.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
                return pi != null ? pi.GetValue(o, null) : null;
            }
            catch
            {
                return null;
            }
        }

        // true for simulation accounts (Sim101 and any account name starting with "Sim" / "Playback", or an account
        // whose connection provider reports a simulator / playback). Anything else is treated as live.
        public static bool IsSim(Account a)
        {
            if (a == null)
                return true;
            string n = a.Name ?? "";
            if (n.StartsWith("Sim", StringComparison.OrdinalIgnoreCase) || n.StartsWith("Playback", StringComparison.OrdinalIgnoreCase))
                return true;
            try
            {
                object opts = ReadProp(a.Connection, "Options");
                object prov = ReadProp(opts, "Provider");
                string p = prov == null ? "" : prov.ToString();
                if (p.IndexOf("Simulat", StringComparison.OrdinalIgnoreCase) >= 0
                    || p.IndexOf("Playback", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            catch { }
            return false;
        }
    }

    internal class PDockStats
    {
        public string Since = "";
        public bool InstOnly;
        public int Trades, Wins, Losses;
        public double WinPct, Net, Gross, Comm, AvgW, AvgL;
    }

    // ====================================================================== chart window host

    internal class PDockHost
    {
        private const string Tag = "[ProDock] ";
        private const int MaxFindTries = 70;          // x 300ms = ~21s for the chart to finish building its UI

        private readonly Window window;
        private DispatcherTimer findTimer;
        private DispatcherTimer pollTimer;
        private int tries;
        private int pollCount;
        private bool stopped;
        private bool docked;
        private bool dockOn = true;
        private bool rejectLogged;

        private FrameworkElement ct;          // native Chart Trader element
        private FrameworkElement anchor;      // the element that is a direct child of hostGrid
        private Grid hostGrid;
        private PDockPanel panel;
        private AccountSelector ctAccountSel;
        private Account lastNativeAcct;
        private PDockEngine engine;
        private readonly List<FrameworkElement> chartCtls = new List<FrameworkElement>();

        public PDockHost(Window w)
        {
            window = w;
        }

        public static bool IsChartWindow(Window w)
        {
            if (w == null)
                return false;
            string n = w.GetType().Name;
            return n == "Chart" || n == "ChartWindow";
        }

        private static void Log(string msg)
        {
            try { NinjaTrader.Code.Output.Process(Tag + msg, PrintTo.OutputTab1); }
            catch { }
        }

        // ------------------------------------------------------------------ lifecycle

        public void Start()
        {
            try
            {
                Log("chart window found: " + window.GetType().FullName);
                window.PreviewKeyDown += OnKey;

                findTimer = new DispatcherTimer(DispatcherPriority.Background, window.Dispatcher);
                findTimer.Interval = TimeSpan.FromMilliseconds(300);
                findTimer.Tick += OnFindTick;
                findTimer.Start();
            }
            catch (Exception ex)
            {
                Log("Start error: " + ex.Message);
            }
        }

        public void Stop()
        {
            if (stopped)
                return;
            stopped = true;

            try
            {
                Action a = new Action(StopCore);
                if (window.Dispatcher.CheckAccess())
                    a();
                else
                    window.Dispatcher.InvokeAsync(a);
            }
            catch { }
        }

        private void StopCore()
        {
            try
            {
                if (findTimer != null) { findTimer.Stop(); findTimer.Tick -= OnFindTick; findTimer = null; }
                if (pollTimer != null) { pollTimer.Stop(); pollTimer.Tick -= OnPoll; pollTimer = null; }
                window.PreviewKeyDown -= OnKey;
                if (ct != null)
                    ct.IsVisibleChanged -= OnCtVisibleChanged;
                if (panel != null)
                    panel.NativeBtn.Click -= OnModeClick;
                if (hostGrid != null && panel != null && hostGrid.Children.Contains(panel))
                    hostGrid.Children.Remove(panel);
                if (engine != null)
                {
                    engine.Release();
                    engine = null;
                }
            }
            catch { }
        }

        // ------------------------------------------------------------------ finding + docking

        private void OnFindTick(object sender, EventArgs e)
        {
            if (stopped)
                return;

            tries++;
            bool ok = false;
            try { ok = TryDock(); }
            catch (Exception ex) { Log("dock error: " + ex.Message); }

            if (ok)
            {
                findTimer.Stop();
                pollTimer = new DispatcherTimer(DispatcherPriority.Background, window.Dispatcher);
                pollTimer.Interval = TimeSpan.FromMilliseconds(250);
                pollTimer.Tick += OnPoll;
                pollTimer.Start();
                Refresh();
            }
            else if (tries >= MaxFindTries)
            {
                findTimer.Stop();
                Log("GAVE UP: no Chart Trader element found / usable after " + tries + " tries. Dumping named elements:");
                DumpNamed();
            }
        }

        private static bool IsChartTrader(FrameworkElement fe, int pass)
        {
            if (pass == 0) return fe.Name == "ChartWindowChartTraderControl";
            if (pass == 1) return fe.GetType().Name == "ChartTrader";
            return fe.GetType().Name == "ChartTraderControl";
        }

        private bool TryDock()
        {
            if (docked)
                return true;

            ct = null;
            for (int pass = 0; pass < 3 && ct == null; pass++)
            {
                int p = pass;
                ct = FindFirst(window, delegate(FrameworkElement fe) { return IsChartTrader(fe, p); });
            }
            if (ct == null)
                return false;

            DependencyObject cur = ct;
            Grid g = null;
            FrameworkElement child = null;
            while (cur != null)
            {
                DependencyObject par = VisualTreeHelper.GetParent(cur);
                if (par == null)
                    break;
                Grid pg = par as Grid;
                FrameworkElement fc = cur as FrameworkElement;
                if (pg != null && fc != null)
                {
                    g = pg;
                    child = fc;
                    break;
                }
                cur = par;
            }

            if (g == null || child == null)
            {
                if (!rejectLogged)
                {
                    rejectLogged = true;
                    Log("Chart Trader found (" + ct.GetType().Name + ") but no Grid ancestor. Chain:");
                    DumpChain(ct);
                }
                return false;
            }

            // safety: never cover the chart itself
            double ww = window.ActualWidth;
            if (child.ActualWidth > 0 && ww > 0 && child.ActualWidth > 0.5 * ww)
            {
                if (!rejectLogged)
                {
                    rejectLogged = true;
                    Log("REJECTED anchor " + child.GetType().Name + " (" + child.ActualWidth.ToString("0") + "px of "
                        + ww.ToString("0") + "px window) - too wide, would cover the chart. Chain:");
                    DumpChain(ct);
                }
                return false;
            }

            anchor = child;
            hostGrid = g;

            panel = new PDockPanel();
            panel.HorizontalAlignment = anchor.HorizontalAlignment;
            panel.VerticalAlignment = anchor.VerticalAlignment;
            panel.Margin = anchor.Margin;
            if (!double.IsNaN(anchor.Width)) panel.Width = anchor.Width;
            if (!double.IsNaN(anchor.Height)) panel.Height = anchor.Height;
            Grid.SetRow(panel, Grid.GetRow(anchor));
            Grid.SetColumn(panel, Grid.GetColumn(anchor));
            Grid.SetRowSpan(panel, Grid.GetRowSpan(anchor));
            Grid.SetColumnSpan(panel, Grid.GetColumnSpan(anchor));
            Panel.SetZIndex(panel, 1000);
            panel.NativeBtn.Click += OnModeClick;
            hostGrid.Children.Add(panel);

            ct.IsVisibleChanged += OnCtVisibleChanged;
            docked = true;
            ApplyVisibility();

            Log("DOCKED over " + ct.GetType().Name + " (anchor " + anchor.GetType().Name + ", cell r"
                + Grid.GetRow(anchor) + " c" + Grid.GetColumn(anchor) + ", " + anchor.ActualWidth.ToString("0") + "x"
                + anchor.ActualHeight.ToString("0") + "). Ctrl+Shift+P = native / dock.");
            return true;
        }

        // ------------------------------------------------------------------ mode switching / visibility

        private void OnKey(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.P && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
            {
                SetDock(!dockOn);
                e.Handled = true;
            }
        }

        private void OnModeClick(object sender, RoutedEventArgs e)
        {
            SetDock(false);
        }

        private void SetDock(bool on)
        {
            dockOn = on;
            ApplyVisibility();
            Log(on ? "dock ON" : "dock OFF (native showing) - Ctrl+Shift+P to restore");
        }

        private void OnCtVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            ApplyVisibility();
        }

        private void ApplyVisibility()
        {
            if (panel == null)
                return;
            bool show = dockOn && ct != null && ct.IsVisible;
            panel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        }

        // ------------------------------------------------------------------ live status

        private void OnPoll(object sender, EventArgs e)
        {
            if (stopped)
                return;
            try { Refresh(); }
            catch (Exception ex) { Log("poll error: " + ex.Message); }
        }

        private static void SetSelectedAccount(AccountSelector sel, Account a)
        {
            try
            {
                PropertyInfo pi = typeof(AccountSelector).GetProperty("SelectedAccount", BindingFlags.Public | BindingFlags.Instance);
                if (pi != null && pi.CanWrite)
                    pi.SetValue(sel, a, null);
            }
            catch { }
        }

        private void Refresh()
        {
            pollCount++;
            ApplyVisibility();

            // chart controls (one per chart tab). Re-scan now and then so new tabs are picked up.
            if (chartCtls.Count == 0 || pollCount % 40 == 0)
            {
                chartCtls.Clear();
                FindAll(window, delegate(FrameworkElement fe) { return fe.GetType().Name == "ChartControl"; }, chartCtls);
            }

            FrameworkElement active = null;
            for (int i = 0; i < chartCtls.Count; i++)
            {
                if (chartCtls[i].IsVisible && chartCtls[i].IsLoaded)
                {
                    active = chartCtls[i];
                    break;
                }
            }

            Instrument inst = null;
            if (active != null)
                inst = PDockUtil.ReadProp(active, "Instrument") as Instrument;

            // account: dock selector <-> native Chart Trader selector
            if (ctAccountSel == null || pollCount % 40 == 0)
                ctAccountSel = FindFirst(ct, delegate(FrameworkElement fe) { return fe is AccountSelector; }) as AccountSelector;

            Account nativeAcct = ctAccountSel != null ? ctAccountSel.SelectedAccount : null;
            Account dockAcct = panel.AcctSel.SelectedAccount;
            if (nativeAcct != lastNativeAcct)
            {
                // native changed (or first poll): follow it
                lastNativeAcct = nativeAcct;
                if (nativeAcct != null && dockAcct != nativeAcct)
                {
                    SetSelectedAccount(panel.AcctSel, nativeAcct);
                    dockAcct = panel.AcctSel.SelectedAccount;
                }
            }
            else if (dockAcct != null && ctAccountSel != null && nativeAcct != dockAcct)
            {
                // user changed the dock selector: push it to the native one
                SetSelectedAccount(ctAccountSel, dockAcct);
                lastNativeAcct = ctAccountSel.SelectedAccount;
            }

            // engine follows (account, instrument)
            if (dockAcct != null && inst != null)
            {
                if (engine == null || engine.Account != dockAcct || engine.Instrument.FullName != inst.FullName)
                {
                    if (engine != null)
                        engine.Release();
                    engine = PDockEngine.Acquire(dockAcct, inst);
                    panel.Bind(engine, inst.FullName);
                    Log("engine bound: " + dockAcct.Name + " / " + inst.FullName);
                }
            }
            else if (engine != null)
            {
                engine.Release();
                engine = null;
                panel.Bind(null, inst != null ? inst.FullName : "-");
            }

            panel.Refresh();
        }

        // ------------------------------------------------------------------ visual tree helpers

        private static bool IsVisualNode(DependencyObject d)
        {
            return d is Visual || d is System.Windows.Media.Media3D.Visual3D;
        }

        private static FrameworkElement FindFirst(DependencyObject root, Func<FrameworkElement, bool> match)
        {
            if (root == null || !IsVisualNode(root))
                return null;

            int n = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < n; i++)
            {
                DependencyObject c = VisualTreeHelper.GetChild(root, i);
                FrameworkElement fe = c as FrameworkElement;
                if (fe != null && match(fe))
                    return fe;
                FrameworkElement r = FindFirst(c, match);
                if (r != null)
                    return r;
            }
            return null;
        }

        private static void FindAll(DependencyObject root, Func<FrameworkElement, bool> match, List<FrameworkElement> into)
        {
            if (root == null || !IsVisualNode(root))
                return;

            int n = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < n; i++)
            {
                DependencyObject c = VisualTreeHelper.GetChild(root, i);
                FrameworkElement fe = c as FrameworkElement;
                if (fe != null && match(fe))
                    into.Add(fe);
                FindAll(c, match, into);
            }
        }

        // ------------------------------------------------------------------ diagnostics

        private void DumpChain(FrameworkElement from)
        {
            StringBuilder sb = new StringBuilder();
            DependencyObject cur = from;
            int depth = 0;
            while (cur != null && depth < 16)
            {
                FrameworkElement fe = cur as FrameworkElement;
                string cell = "";
                if (fe != null && VisualTreeHelper.GetParent(fe) is Grid)
                    cell = " cell r" + Grid.GetRow(fe) + " c" + Grid.GetColumn(fe);
                if (fe != null)
                    sb.AppendLine("  " + depth + ": " + fe.GetType().Name + " name='" + fe.Name + "' "
                        + fe.ActualWidth.ToString("0") + "x" + fe.ActualHeight.ToString("0")
                        + " vis=" + fe.Visibility + " align=" + fe.HorizontalAlignment + "/" + fe.VerticalAlignment + cell);
                else
                    sb.AppendLine("  " + depth + ": " + cur.GetType().Name);
                if (!IsVisualNode(cur))
                    break;
                cur = VisualTreeHelper.GetParent(cur);
                depth++;
            }
            Log(Environment.NewLine + sb.ToString());
        }

        private void DumpNamed()
        {
            List<FrameworkElement> all = new List<FrameworkElement>();
            FindAll(window, delegate(FrameworkElement fe)
            {
                string tn = fe.GetType().Name;
                return !string.IsNullOrEmpty(fe.Name) || tn.Contains("Trader") || tn.Contains("ChartControl") || tn.Contains("Selector");
            }, all);

            StringBuilder sb = new StringBuilder();
            int cap = Math.Min(all.Count, 250);
            for (int i = 0; i < cap; i++)
            {
                FrameworkElement fe = all[i];
                sb.AppendLine("  " + fe.GetType().Name + " name='" + fe.Name + "' " + fe.ActualWidth.ToString("0") + "x"
                    + fe.ActualHeight.ToString("0") + " vis=" + fe.Visibility);
            }
            Log(Environment.NewLine + sb.ToString());
        }
    }
}