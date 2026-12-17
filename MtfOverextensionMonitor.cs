#region Using declarations
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml.Serialization;
using NinjaTrader.Cbi;
using NinjaTrader.Data;
using NinjaTrader.Gui;
using NinjaTrader.Gui.Tools;
using NinjaTrader.NinjaScript;
#endregion

public enum OxBarsType { Tick, Second, Minute, Volume, Range }
public enum OxCalcMode { ATRNormalized, RawTicks, Both }
public enum OxState { Normal, Stretched, Extended, Overextended }
public enum OxDirection { Neutral, Bullish, Bearish }
public enum OxExpansion { Stable, Expanding, Contracting }

namespace NinjaTrader.Gui.NinjaScript
{
    // ------------------------------------------------------------------ MODELS
    public class OxRowConfig
    {
        public int RowId;
        public bool Enabled = true;
        public OxBarsType BarsType = OxBarsType.Tick;
        public int BarsValue = 1000;
        public int EmaPeriod;          // 0 = use global
        public int AtrPeriod;          // 0 = use global
        public double Weight = 1.0;
        public bool UseClosedBar = true;
        public bool IsVeto;
    }

    public class OxSettings
    {
        public string InstrumentName = "";
        public int GlobalEma = 20;
        public int GlobalAtr = 14;
        public double NormalMax = 0.75;
        public double StretchedMax = 1.25;
        public double ExtendedMax = 1.75;
        public OxCalcMode CalcMode = OxCalcMode.Both;
        public OxState VetoMin = OxState.Overextended;
        public int HistoryBars = 600;
        public int CrossConfirmBars = 2;
        public bool HasPos;
        public double WinLeft, WinTop;
        public double WinWidth = 1000, WinHeight = 420;
        public List<OxRowConfig> Rows = new List<OxRowConfig>();

        private static string FilePath
        {
            get { return System.IO.Path.Combine(NinjaTrader.Core.Globals.UserDataDir, "MtfOverextensionMonitor.xml"); }
        }

        public static OxSettings Load()
        {
            try
            {
                if (File.Exists(FilePath))
                    using (FileStream fs = File.OpenRead(FilePath))
                        return (OxSettings)new XmlSerializer(typeof(OxSettings)).Deserialize(fs);
            }
            catch { }
            return new OxSettings();
        }

        public void Save()
        {
            try
            {
                using (FileStream fs = File.Create(FilePath))
                    new XmlSerializer(typeof(OxSettings)).Serialize(fs, this);
            }
            catch { }
        }
    }

    public class OxResult
    {
        public bool Valid;
        public double Price, Ema, Atr;
        public double RawDisp, DispTicks, AtrDisp, PctDisp;
        public OxDirection Direction;
        public OxState State;
        public double Slope;               // EMA slope / ATR
        public OxExpansion Expansion;
        public double MaxAtrDisp;          // signed, since last confirmed EMA cross
    }

    // ------------------------------------------------------------------ ENGINE
    public static class OxEngine
    {
        public static OxState Classify(double atrDisp, OxSettings s)
        {
            double a = Math.Abs(atrDisp);
            if (a < s.NormalMax) return OxState.Normal;
            if (a < s.StretchedMax) return OxState.Stretched;
            if (a < s.ExtendedMax) return OxState.Extended;
            return OxState.Overextended;
        }

        // Full recompute over the series (EMA/ATR use NT's native formulas).
        public static OxResult Compute(Bars bars, int emaP, int atrP, bool closedBar, double tickSize, OxSettings s, DateTime maxReset)
        {
            OxResult r = new OxResult();
            if (bars == null) return r;
            int count = bars.Count;
            int last = closedBar ? count - 2 : count - 1;
            if (last < 1) return r;

            double k = 2.0 / (emaP + 1);
            double ema = 0, atr = 0, prevClose = 0;
            double emaPrevBar = 0, dispLast = 0, dispPrev = 0;
            int side = 0, pend = 0, pendCnt = 0;
            double maxAbs = 0;

            for (int i = 0; i <= last; i++)
            {
                double c = bars.GetClose(i), h = bars.GetHigh(i), l = bars.GetLow(i);
                double tr = i == 0 ? h - l : Math.Max(h - l, Math.Max(Math.Abs(h - prevClose), Math.Abs(l - prevClose)));
                if (i == 0) { ema = c; atr = tr; }
                else
                {
                    ema = c * k + (1.0 - k) * ema;
                    atr = i < atrP ? (atr * i + tr) / (i + 1) : (atr * (atrP - 1) + tr) / atrP;
                }
                prevClose = c;

                double d = atr > 0 ? (c - ema) / atr : 0;
                if (i == last - 1) { dispPrev = d; emaPrevBar = ema; }
                if (i == last) dispLast = d;

                int sgn = d > 0 ? 1 : (d < 0 ? -1 : 0);
                if (sgn != 0)
                {
                    if (side == 0) { side = sgn; maxAbs = 0; }
                    else if (sgn != side)
                    {
                        if (sgn == pend) pendCnt++; else { pend = sgn; pendCnt = 1; }
                        if (pendCnt >= s.CrossConfirmBars) { side = sgn; maxAbs = 0; pend = 0; pendCnt = 0; }
                    }
                    else { pend = 0; pendCnt = 0; }
                    if (sgn == side) maxAbs = Math.Max(maxAbs, Math.Abs(d));
                }
                if (bars.GetTime(i) < maxReset) maxAbs = 0;
            }

            r.Price = bars.GetClose(last);
            r.Ema = ema;
            r.Atr = atr;
            r.RawDisp = r.Price - ema;
            r.DispTicks = tickSize > 0 ? r.RawDisp / tickSize : 0;
            r.AtrDisp = dispLast;
            r.PctDisp = ema != 0 ? r.RawDisp / ema * 100.0 : 0;
            r.Direction = r.RawDisp > 0 ? OxDirection.Bullish : (r.RawDisp < 0 ? OxDirection.Bearish : OxDirection.Neutral);
            r.State = Classify(r.AtrDisp, s);
            r.Slope = atr > 0 ? (ema - emaPrevBar) / atr : 0;
            double chg = Math.Abs(dispLast) - Math.Abs(dispPrev);
            r.Expansion = chg > 0.005 ? OxExpansion.Expanding : (chg < -0.005 ? OxExpansion.Contracting : OxExpansion.Stable);
            r.MaxAtrDisp = side * maxAbs;
            r.Valid = true;
            return r;
        }
    }

    // ------------------------------------------------------------------ ROW UI / SUBSCRIPTION
    public class OxRowUi
    {
        public OxRowConfig Cfg;
        public Grid Root;
        public CheckBox CbEnable, CbClosed, CbVeto;
        public ComboBox CbType;
        public TextBox TbValue, TbEma, TbAtr, TbWt;
        public Border StatusBorder;
        public TextBlock StatusText, TxtTicks, TxtSlope, TxtChg, TxtMax;
        public Button BtnRemove;

        public BarsRequest Request;
        public Bars Bars;
        public volatile bool Dirty;
        public string Error;
        public OxResult Result;

        public void OnUpdate(object sender, BarsUpdateEventArgs e)
        {
            BarsRequest br = sender as BarsRequest;
            if (br != null && br.Bars != null)
                Bars = br.Bars;
            Dirty = true;
        }
    }

    // ------------------------------------------------------------------ WINDOW
    public class OxWindow : NTWindow
    {
        private static readonly double[] ColW = { 28, 78, 58, 42, 42, 42, 52, 44, -1, 62, 56, 92, 84, 30 };

        private OxSettings settings;
        private Instrument instrument;
        private InstrumentSelector instrumentSelector;
        private TextBox tbEma, tbAtr, tbNormal, tbStretched, tbExtended, tbHist, tbConfirm;
        private ComboBox cbMode, cbVetoMin;
        private StackPanel rowsPanel;
        private Border overallBorder;
        private TextBlock overallText, biasText, vetoText;
        private readonly List<OxRowUi> rows = new List<OxRowUi>();
        private DispatcherTimer timer;
        private DateTime maxReset = DateTime.MinValue;
        private bool ready;

        private static readonly Brush BgDark = Br(27, 27, 31);
        private static readonly Brush FgLight = Br(220, 220, 225);
        private static readonly Brush FgDim = Br(140, 140, 150);
        private static readonly Brush BgNeutral = Br(60, 60, 66);

        private static SolidColorBrush Br(byte r, byte g, byte b)
        {
            SolidColorBrush br = new SolidColorBrush(Color.FromRgb(r, g, b));
            br.Freeze();
            return br;
        }

        private static Brush StateBg(OxState s)
        {
            switch (s)
            {
                case OxState.Normal: return Br(46, 125, 50);
                case OxState.Stretched: return Br(214, 180, 20);
                case OxState.Extended: return Br(230, 120, 0);
                default: return Br(198, 40, 40);
            }
        }

        private static Brush StateFg(OxState s)
        {
            return s == OxState.Stretched ? Brushes.Black : Brushes.White;
        }

        public OxWindow()
        {
            Caption = "MTF Overextension Monitor";
            settings = OxSettings.Load();
            if (settings.Rows.Count == 0)
            {
                settings.Rows.Add(new OxRowConfig { RowId = 1, BarsValue = 800, Weight = 1.0 });
                settings.Rows.Add(new OxRowConfig { RowId = 2, BarsValue = 1600, Weight = 1.5 });
                settings.Rows.Add(new OxRowConfig { RowId = 3, BarsValue = 3000, Weight = 2.0, IsVeto = true });
                settings.Rows.Add(new OxRowConfig { RowId = 4, BarsValue = 5000, Weight = 3.0, IsVeto = true });
            }

            Width = Math.Max(700, settings.WinWidth);
            Height = Math.Max(250, settings.WinHeight);
            if (settings.HasPos)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = settings.WinLeft;
                Top = settings.WinTop;
            }

            Content = BuildUi();

            foreach (OxRowConfig cfg in settings.Rows)
                AddRowUi(cfg);

            if (!string.IsNullOrEmpty(settings.InstrumentName))
            {
                instrument = Instrument.GetInstrument(settings.InstrumentName);
                if (instrument != null) instrumentSelector.Instrument = instrument;
            }
            instrumentSelector.InstrumentChanged += (s, e) => OnInstrumentChanged();

            ready = true;
            RestartAll();

            timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            timer.Tick += OnTimerTick;
            timer.Start();

            Closed += OnWindowClosed;
        }

        // ------------------------------------------------------------ UI BUILD
        private TextBlock Lbl(string t)
        {
            return new TextBlock { Text = t, Foreground = FgLight, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 2, 0) };
        }

        private TextBox MkTb(string text, double w, Action commit)
        {
            TextBox tb = new TextBox { Text = text, Width = w, VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) };
            tb.LostFocus += (s, e) => commit();
            tb.KeyDown += (s, e) => { if (e.Key == System.Windows.Input.Key.Enter) commit(); };
            return tb;
        }

        private static string D(double v) { return v.ToString("0.###", CultureInfo.InvariantCulture); }

        private Grid BuildUi()
        {
            Grid root = new Grid { Background = BgDark };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            // global row 1
            WrapPanel p1 = new WrapPanel { Margin = new Thickness(6, 6, 6, 2) };
            instrumentSelector = new InstrumentSelector { Width = 170, Margin = new Thickness(0, 0, 6, 0) };
            p1.Children.Add(instrumentSelector);
            p1.Children.Add(Lbl("EMA"));
            tbEma = MkTb(settings.GlobalEma.ToString(), 40, ApplyGlobal); p1.Children.Add(tbEma);
            p1.Children.Add(Lbl("ATR"));
            tbAtr = MkTb(settings.GlobalAtr.ToString(), 40, ApplyGlobal); p1.Children.Add(tbAtr);
            p1.Children.Add(Lbl("Mode"));
            cbMode = new ComboBox { Width = 110, Margin = new Thickness(0, 0, 4, 0), ItemsSource = Enum.GetValues(typeof(OxCalcMode)), SelectedItem = settings.CalcMode };
            cbMode.SelectionChanged += (s, e) => ApplyGlobal();
            p1.Children.Add(cbMode);
            p1.Children.Add(Lbl("History"));
            tbHist = MkTb(settings.HistoryBars.ToString(), 50, ApplyGlobal); p1.Children.Add(tbHist);
            Grid.SetRow(p1, 0);
            root.Children.Add(p1);

            // global row 2
            WrapPanel p2 = new WrapPanel { Margin = new Thickness(6, 2, 6, 4) };
            p2.Children.Add(Lbl("Normal <"));
            tbNormal = MkTb(D(settings.NormalMax), 45, ApplyGlobal); p2.Children.Add(tbNormal);
            p2.Children.Add(Lbl("Stretched <"));
            tbStretched = MkTb(D(settings.StretchedMax), 45, ApplyGlobal); p2.Children.Add(tbStretched);
            p2.Children.Add(Lbl("Extended <"));
            tbExtended = MkTb(D(settings.ExtendedMax), 45, ApplyGlobal); p2.Children.Add(tbExtended);
            p2.Children.Add(Lbl("Veto >="));
            cbVetoMin = new ComboBox { Width = 110, Margin = new Thickness(0, 0, 4, 0), ItemsSource = Enum.GetValues(typeof(OxState)), SelectedItem = settings.VetoMin };
            cbVetoMin.SelectionChanged += (s, e) => ApplyGlobal();
            p2.Children.Add(cbVetoMin);
            p2.Children.Add(Lbl("Cross confirm"));
            tbConfirm = MkTb(settings.CrossConfirmBars.ToString(), 30, ApplyGlobal); p2.Children.Add(tbConfirm);

            Button btnReset = new Button { Content = "Reset Max", Margin = new Thickness(8, 0, 4, 0), Padding = new Thickness(8, 1, 8, 1) };
            btnReset.Click += (s, e) => { maxReset = DateTime.Now; MarkAllDirty(); };
            p2.Children.Add(btnReset);
            Button btnAdd = new Button { Content = "+ Add Timeframe", Margin = new Thickness(4, 0, 0, 0), Padding = new Thickness(8, 1, 8, 1) };
            btnAdd.Click += (s, e) => OnAddClicked();
            p2.Children.Add(btnAdd);
            Grid.SetRow(p2, 1);
            root.Children.Add(p2);

            // overall panel
            overallText = new TextBlock { FontSize = 15, FontWeight = FontWeights.Bold, Foreground = Brushes.White, Text = "OVERALL: --" };
            biasText = new TextBlock { Foreground = Brushes.White, Margin = new Thickness(0, 2, 0, 0), Text = "" };
            vetoText = new TextBlock { Foreground = Brushes.White, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 2, 0, 0), Text = "" };
            StackPanel op = new StackPanel();
            op.Children.Add(overallText);
            op.Children.Add(biasText);
            op.Children.Add(vetoText);
            overallBorder = new Border { Background = BgNeutral, Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(6, 2, 6, 4), CornerRadius = new CornerRadius(3), Child = op };
            Grid.SetRow(overallBorder, 2);
            root.Children.Add(overallBorder);

            // header
            Grid hdr = new Grid { Margin = new Thickness(6, 0, 6, 0) };
            ApplyCols(hdr);
            string[] names = { "On", "Type", "Value", "EMA", "ATR", "Wt", "Closed", "Veto", "Status", "Ticks", "Slope", "Change", "Max", "" };
            for (int i = 0; i < names.Length; i++)
            {
                TextBlock t = new TextBlock { Text = names[i], Foreground = FgDim, FontSize = 11, Margin = new Thickness(2, 0, 2, 2) };
                Grid.SetColumn(t, i);
                hdr.Children.Add(t);
            }
            Grid.SetRow(hdr, 3);
            root.Children.Add(hdr);

            rowsPanel = new StackPanel { Margin = new Thickness(6, 0, 6, 6) };
            ScrollViewer sv = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = rowsPanel };
            Grid.SetRow(sv, 4);
            root.Children.Add(sv);

            return root;
        }

        private static void ApplyCols(Grid g)
        {
            foreach (double w in ColW)
            {
                ColumnDefinition cd = new ColumnDefinition();
                if (w < 0) { cd.Width = new GridLength(1, GridUnitType.Star); cd.MinWidth = 240; }
                else cd.Width = new GridLength(w);
                g.ColumnDefinitions.Add(cd);
            }
        }

        private static void Put(Grid g, UIElement el, int col)
        {
            Grid.SetColumn(el, col);
            g.Children.Add(el);
        }

        private TextBlock MkCell(Grid g, int col, Brush fg)
        {
            TextBlock t = new TextBlock { Foreground = fg, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 2, 0), Text = "--" };
            Put(g, t, col);
            return t;
        }

        // ------------------------------------------------------------ ROWS
        private void AddRowUi(OxRowConfig cfg)
        {
            OxRowUi r = new OxRowUi { Cfg = cfg };
            Grid g = new Grid { Margin = new Thickness(0, 1, 0, 1), Height = 26 };
            ApplyCols(g);
            r.Root = g;

            r.CbEnable = new CheckBox { IsChecked = cfg.Enabled, VerticalAlignment = VerticalAlignment.Center };
            r.CbEnable.Click += (s, e) =>
            {
                cfg.Enabled = r.CbEnable.IsChecked == true;
                settings.Save();
                if (cfg.Enabled) StartSub(r); else { StopSub(r); SetStatus(r, "disabled", BgNeutral, FgDim); ClearCells(r); UpdateOverall(); }
            };
            Put(g, r.CbEnable, 0);

            r.CbType = new ComboBox { ItemsSource = Enum.GetValues(typeof(OxBarsType)), SelectedItem = cfg.BarsType, Margin = new Thickness(0, 0, 4, 0) };
            r.CbType.SelectionChanged += (s, e) =>
            {
                if (!ready || r.CbType.SelectedItem == null) return;
                OxBarsType t = (OxBarsType)r.CbType.SelectedItem;
                if (t == cfg.BarsType) return;
                cfg.BarsType = t; settings.Save(); StartSub(r);
            };
            Put(g, r.CbType, 1);

            r.TbValue = MkTb(cfg.BarsValue.ToString(), 52, () =>
            {
                int v = ParseInt(r.TbValue.Text, 1, 1000000, cfg.BarsValue);
                r.TbValue.Text = v.ToString();
                if (v == cfg.BarsValue) return;
                cfg.BarsValue = v; settings.Save(); StartSub(r);
            });
            Put(g, r.TbValue, 2);

            r.TbEma = MkTb(cfg.EmaPeriod > 0 ? cfg.EmaPeriod.ToString() : "", 36, () =>
            {
                cfg.EmaPeriod = ParseInt(r.TbEma.Text, 0, 500, cfg.EmaPeriod);
                r.TbEma.Text = cfg.EmaPeriod > 0 ? cfg.EmaPeriod.ToString() : "";
                settings.Save(); r.Dirty = true;
            });
            r.TbEma.ToolTip = "Blank = global EMA period";
            Put(g, r.TbEma, 3);

            r.TbAtr = MkTb(cfg.AtrPeriod > 0 ? cfg.AtrPeriod.ToString() : "", 36, () =>
            {
                cfg.AtrPeriod = ParseInt(r.TbAtr.Text, 0, 500, cfg.AtrPeriod);
                r.TbAtr.Text = cfg.AtrPeriod > 0 ? cfg.AtrPeriod.ToString() : "";
                settings.Save(); r.Dirty = true;
            });
            r.TbAtr.ToolTip = "Blank = global ATR period";
            Put(g, r.TbAtr, 4);

            r.TbWt = MkTb(D(cfg.Weight), 36, () =>
            {
                cfg.Weight = ParseDbl(r.TbWt.Text, 0.01, 1000, cfg.Weight);
                r.TbWt.Text = D(cfg.Weight);
                settings.Save(); UpdateOverall();
            });
            Put(g, r.TbWt, 5);

            r.CbClosed = new CheckBox { IsChecked = cfg.UseClosedBar, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            r.CbClosed.ToolTip = "Checked = closed bars only; unchecked = include forming bar";
            r.CbClosed.Click += (s, e) => { cfg.UseClosedBar = r.CbClosed.IsChecked == true; settings.Save(); r.Dirty = true; };
            Put(g, r.CbClosed, 6);

            r.CbVeto = new CheckBox { IsChecked = cfg.IsVeto, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            r.CbVeto.ToolTip = "Include this row in the directional veto";
            r.CbVeto.Click += (s, e) => { cfg.IsVeto = r.CbVeto.IsChecked == true; settings.Save(); UpdateOverall(); };
            Put(g, r.CbVeto, 7);

            r.StatusText = new TextBlock { Foreground = FgDim, VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.Bold, Text = "--" };
            r.StatusBorder = new Border { Background = BgNeutral, CornerRadius = new CornerRadius(2), Padding = new Thickness(8, 0, 8, 0), Margin = new Thickness(2, 0, 4, 0), Child = r.StatusText };
            Put(g, r.StatusBorder, 8);

            r.TxtTicks = MkCell(g, 9, FgLight);
            r.TxtSlope = MkCell(g, 10, FgLight);
            r.TxtChg = MkCell(g, 11, FgLight);
            r.TxtMax = MkCell(g, 12, FgLight);

            r.BtnRemove = new Button { Content = "X", Margin = new Thickness(2, 0, 0, 0) };
            r.BtnRemove.Click += (s, e) => RemoveRow(r);
            Put(g, r.BtnRemove, 13);

            rows.Add(r);
            rowsPanel.Children.Add(g);
            if (!cfg.Enabled) SetStatus(r, "disabled", BgNeutral, FgDim);
        }

        private void OnAddClicked()
        {
            OxRowConfig cfg = new OxRowConfig();
            cfg.RowId = settings.Rows.Count == 0 ? 1 : settings.Rows.Max(x => x.RowId) + 1;
            settings.Rows.Add(cfg);
            settings.Save();
            AddRowUi(cfg);
            StartSub(rows[rows.Count - 1]);
        }

        private void RemoveRow(OxRowUi r)
        {
            StopSub(r);
            rows.Remove(r);
            rowsPanel.Children.Remove(r.Root);
            settings.Rows.Remove(r.Cfg);
            settings.Save();
            UpdateOverall();
        }

        private void ClearCells(OxRowUi r)
        {
            r.TxtTicks.Text = r.TxtSlope.Text = r.TxtChg.Text = r.TxtMax.Text = "--";
        }

        private void SetStatus(OxRowUi r, string text, Brush bg, Brush fg)
        {
            r.StatusText.Text = text;
            r.StatusText.Foreground = fg;
            r.StatusBorder.Background = bg;
        }

        // ------------------------------------------------------------ SUBSCRIPTIONS
        private void StopSub(OxRowUi r)
        {
            try
            {
                if (r.Request != null)
                {
                    r.Request.Update -= r.OnUpdate;
                    r.Request.Dispose();
                }
            }
            catch { }
            r.Request = null;
            r.Bars = null;
            r.Result = null;
            r.Dirty = false;
            r.Error = null;
        }

        private void StartSub(OxRowUi r)
        {
            StopSub(r);
            ClearCells(r);
            if (!r.Cfg.Enabled) return;
            if (instrument == null) { SetStatus(r, "select instrument", BgNeutral, FgDim); UpdateOverall(); return; }

            SetStatus(r, "loading...", BgNeutral, FgDim);
            BarsRequest req = new BarsRequest(instrument, settings.HistoryBars);
            req.BarsPeriod = new BarsPeriod { BarsPeriodType = ToPeriodType(r.Cfg.BarsType), Value = r.Cfg.BarsValue };
            req.TradingHours = instrument.MasterInstrument.TradingHours;
            req.Update += r.OnUpdate;
            r.Request = req;
            req.Request((br, code, msg) =>
            {
                if (r.Request != req) return;
                if (code != ErrorCode.NoError) { r.Error = msg; return; }
                r.Bars = br.Bars;
                r.Dirty = true;
            });
            UpdateOverall();
        }

        private static BarsPeriodType ToPeriodType(OxBarsType t)
        {
            switch (t)
            {
                case OxBarsType.Second: return BarsPeriodType.Second;
                case OxBarsType.Minute: return BarsPeriodType.Minute;
                case OxBarsType.Volume: return BarsPeriodType.Volume;
                case OxBarsType.Range: return BarsPeriodType.Range;
                default: return BarsPeriodType.Tick;
            }
        }

        private void RestartAll()
        {
            foreach (OxRowUi r in rows) StartSub(r);
            UpdateOverall();
        }

        private void MarkAllDirty()
        {
            foreach (OxRowUi r in rows) r.Dirty = true;
        }

        private void OnInstrumentChanged()
        {
            if (!ready) return;
            instrument = instrumentSelector.Instrument;
            settings.InstrumentName = instrument != null ? instrument.FullName : "";
            settings.Save();
            RestartAll();
        }

        // ------------------------------------------------------------ SETTINGS
        private static int ParseInt(string s, int min, int max, int fallback)
        {
            int v;
            if (string.IsNullOrWhiteSpace(s) && min == 0) return 0;
            if (!int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v)) return fallback;
            return Math.Max(min, Math.Min(max, v));
        }

        private static double ParseDbl(string s, double min, double max, double fallback)
        {
            double v;
            if (!double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v)) return fallback;
            return Math.Max(min, Math.Min(max, v));
        }

        private void ApplyGlobal()
        {
            if (!ready) return;
            settings.GlobalEma = ParseInt(tbEma.Text, 1, 500, settings.GlobalEma);
            settings.GlobalAtr = ParseInt(tbAtr.Text, 1, 500, settings.GlobalAtr);
            settings.NormalMax = ParseDbl(tbNormal.Text, 0.01, 50, settings.NormalMax);
            settings.StretchedMax = Math.Max(settings.NormalMax + 0.01, ParseDbl(tbStretched.Text, 0.01, 50, settings.StretchedMax));
            settings.ExtendedMax = Math.Max(settings.StretchedMax + 0.01, ParseDbl(tbExtended.Text, 0.01, 50, settings.ExtendedMax));
            settings.CrossConfirmBars = ParseInt(tbConfirm.Text, 1, 50, settings.CrossConfirmBars);
            int hist = ParseInt(tbHist.Text, 50, 20000, settings.HistoryBars);
            bool histChanged = hist != settings.HistoryBars;
            settings.HistoryBars = hist;
            if (cbMode.SelectedItem != null) settings.CalcMode = (OxCalcMode)cbMode.SelectedItem;
            if (cbVetoMin.SelectedItem != null) settings.VetoMin = (OxState)cbVetoMin.SelectedItem;

            tbEma.Text = settings.GlobalEma.ToString();
            tbAtr.Text = settings.GlobalAtr.ToString();
            tbNormal.Text = D(settings.NormalMax);
            tbStretched.Text = D(settings.StretchedMax);
            tbExtended.Text = D(settings.ExtendedMax);
            tbConfirm.Text = settings.CrossConfirmBars.ToString();
            tbHist.Text = settings.HistoryBars.ToString();

            settings.Save();
            if (histChanged) RestartAll(); else MarkAllDirty();
        }

        // ------------------------------------------------------------ UPDATE LOOP
        private void OnTimerTick(object sender, EventArgs e)
        {
            if (instrument == null) return;
            bool any = false;
            double tick = instrument.MasterInstrument.TickSize;

            foreach (OxRowUi r in rows)
            {
                if (!r.Cfg.Enabled) continue;
                if (r.Error != null)
                {
                    SetStatus(r, "error: " + r.Error, Br(120, 30, 30), Brushes.White);
                    r.Error = null;
                    continue;
                }
                if (!r.Dirty) continue;
                r.Dirty = false;
                Bars b = r.Bars;
                if (b == null) continue;
                try
                {
                    int ema = r.Cfg.EmaPeriod > 0 ? r.Cfg.EmaPeriod : settings.GlobalEma;
                    int atr = r.Cfg.AtrPeriod > 0 ? r.Cfg.AtrPeriod : settings.GlobalAtr;
                    r.Result = OxEngine.Compute(b, ema, atr, r.Cfg.UseClosedBar, tick, settings, maxReset);
                    UpdateRowUi(r);
                    any = true;
                }
                catch { r.Dirty = true; }
            }
            if (any) UpdateOverall();
        }

        private static string Sg(double v, string fmt)
        {
            return v.ToString(fmt, CultureInfo.InvariantCulture);
        }

        private void UpdateRowUi(OxRowUi r)
        {
            OxResult res = r.Result;
            if (res == null || !res.Valid)
            {
                SetStatus(r, "waiting for bars...", BgNeutral, FgDim);
                ClearCells(r);
                return;
            }

            string arrow = res.Direction == OxDirection.Bullish ? "\u25B2" : (res.Direction == OxDirection.Bearish ? "\u25BC" : "-");
            string mag;
            switch (settings.CalcMode)
            {
                case OxCalcMode.RawTicks: mag = Sg(res.DispTicks, "+0.0;-0.0;0.0") + " tk"; break;
                case OxCalcMode.ATRNormalized: mag = Sg(res.AtrDisp, "+0.00;-0.00;0.00") + " ATR"; break;
                default: mag = Sg(res.AtrDisp, "+0.00;-0.00;0.00") + " ATR / " + Sg(res.DispTicks, "+0;-0;0") + " tk"; break;
            }
            SetStatus(r, mag + "  " + arrow + "  " + res.State.ToString().ToUpperInvariant(), StateBg(res.State), StateFg(res.State));
            r.StatusBorder.ToolTip = "Price " + Sg(res.Price, "0.00####") + "  EMA " + Sg(res.Ema, "0.00####") + "  ATR " + Sg(res.Atr, "0.00####") + "  Disp " + Sg(res.PctDisp, "+0.000;-0.000") + "%";

            r.TxtTicks.Text = Sg(res.DispTicks, "+0;-0;0");
            r.TxtSlope.Text = Sg(res.Slope, "+0.00;-0.00;0.00");
            r.TxtChg.Text = res.Expansion == OxExpansion.Expanding ? "EXPANDING" : (res.Expansion == OxExpansion.Contracting ? "CONTRACTING" : "STABLE");
            r.TxtMax.Text = Sg(res.MaxAtrDisp, "+0.00;-0.00;0.00") + " ATR";
        }

        private void UpdateOverall()
        {
            double tw = 0, ws = 0, bull = 0, bear = 0;
            int n = 0;
            foreach (OxRowUi r in rows)
            {
                if (!r.Cfg.Enabled || r.Result == null || !r.Result.Valid) continue;
                double sc = (int)r.Result.State;
                double w = r.Cfg.Weight;
                ws += sc * w; tw += w; n++;
                if (r.Result.Direction == OxDirection.Bullish) bull += sc * w;
                else if (r.Result.Direction == OxDirection.Bearish) bear += sc * w;
            }

            if (n == 0)
            {
                overallText.Text = "OVERALL: --";
                biasText.Text = "";
                vetoText.Text = "";
                overallBorder.Background = BgNeutral;
                return;
            }

            double score = ws / tw;
            OxState st = score < 0.5 ? OxState.Normal : (score < 1.5 ? OxState.Stretched : (score < 2.5 ? OxState.Extended : OxState.Overextended));
            overallText.Text = "OVERALL: " + st.ToString().ToUpperInvariant() + "   (" + score.ToString("0.00", CultureInfo.InvariantCulture) + " / 3)";
            biasText.Text = "Bullish ext wt " + bull.ToString("0.0", CultureInfo.InvariantCulture) + "   |   Bearish ext wt " + bear.ToString("0.0", CultureInfo.InvariantCulture);
            overallBorder.Background = StateBg(st);
            Brush fg = StateFg(st);
            overallText.Foreground = fg; biasText.Foreground = fg; vetoText.Foreground = fg;

            List<OxRowUi> v = rows.Where(x => x.Cfg.Enabled && x.Cfg.IsVeto && x.Result != null && x.Result.Valid).ToList();
            string veto = "Veto: none";
            if (v.Count > 0)
            {
                bool longs = v.All(x => x.Result.Direction == OxDirection.Bullish && x.Result.State >= settings.VetoMin);
                bool shorts = v.All(x => x.Result.Direction == OxDirection.Bearish && x.Result.State >= settings.VetoMin);
                if (longs) veto = "LONG VETO - veto timeframes bullish " + settings.VetoMin.ToString().ToLowerInvariant() + "+";
                else if (shorts) veto = "SHORT VETO - veto timeframes bearish " + settings.VetoMin.ToString().ToLowerInvariant() + "+";
            }
            vetoText.Text = veto;
        }

        // ------------------------------------------------------------ CLOSE
        private void OnWindowClosed(object sender, EventArgs e)
        {
            try
            {
                if (timer != null) { timer.Stop(); timer.Tick -= OnTimerTick; }
                foreach (OxRowUi r in rows) StopSub(r);
                if (WindowState == WindowState.Normal)
                {
                    settings.HasPos = true;
                    settings.WinLeft = Left; settings.WinTop = Top;
                    settings.WinWidth = Width; settings.WinHeight = Height;
                }
                settings.Save();
            }
            catch { }
        }
    }

    // ------------------------------------------------------------------ ADDON
    public class MtfOverextensionMonitor : AddOnBase
    {
        private NTMenuItem menuItem;
        private NTMenuItem newMenu;
        private static OxWindow win;

        protected override void OnStateChange()
        {
            if (State == State.SetDefaults)
            {
                Description = "Multi-timeframe EMA/ATR overextension monitor";
                Name = "MTF Overextension Monitor";
            }
        }

        protected override void OnWindowCreated(Window window)
        {
            ControlCenter cc = window as ControlCenter;
            if (cc == null) return;
            newMenu = cc.FindFirst("ControlCenterMenuItemNew") as NTMenuItem;
            if (newMenu == null) return;

            menuItem = new NTMenuItem
            {
                Header = "MTF Overextension Monitor",
                Style = Application.Current.TryFindResource("MainMenuItem") as Style
            };
            menuItem.Click += OnMenuClick;
            newMenu.Items.Add(menuItem);
        }

        protected override void OnWindowDestroyed(Window window)
        {
            if (menuItem == null || !(window is ControlCenter)) return;
            if (newMenu != null && newMenu.Items.Contains(menuItem)) newMenu.Items.Remove(menuItem);
            menuItem.Click -= OnMenuClick;
            menuItem = null;
        }

        private void OnMenuClick(object sender, RoutedEventArgs e)
        {
            NinjaTrader.Core.Globals.RandomDispatcher.BeginInvoke(new Action(() =>
            {
                if (win != null) { win.Activate(); return; }
                win = new OxWindow();
                win.Closed += (s, a) => { win = null; };
                win.Show();
            }));
        }
    }
}