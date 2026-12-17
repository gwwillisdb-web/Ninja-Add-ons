#region Using declarations
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Xml.Linq;
using NinjaTrader.Cbi;
using NinjaTrader.Data;
using NinjaTrader.Gui;
using NinjaTrader.Gui.Tools;
using NinjaTrader.NinjaScript;
#endregion

namespace NinjaTrader.NinjaScript.AddOns
{
    // ------------------------------------------------------------------
    // Menu hook: Control Center > New > "MTF Trend States"
    // ------------------------------------------------------------------
    public class MtfTrendStatesAddOn : AddOnBase
    {
        private NTMenuItem myMenuItem;
        private NTMenuItem existingMenuItemInControlCenter;

        protected override void OnStateChange()
        {
            if (State == State.SetDefaults)
            {
                Description = "Madrid ribbon trend state per timeframe";
                Name = "MTF Trend States";
            }
        }

        protected override void OnWindowCreated(Window window)
        {
            ControlCenter cc = window as ControlCenter;
            if (cc == null)
                return;

            existingMenuItemInControlCenter = cc.FindFirst("ControlCenterMenuItemNew") as NTMenuItem;
            if (existingMenuItemInControlCenter == null)
                return;

            myMenuItem = new NTMenuItem
            {
                Header = "MTF Trend States",
                Style = Application.Current.TryFindResource("MainMenuItem") as Style
            };
            existingMenuItemInControlCenter.Items.Add(myMenuItem);
            myMenuItem.Click += OnMenuItemClick;
        }

        protected override void OnWindowDestroyed(Window window)
        {
            if (myMenuItem == null || !(window is ControlCenter))
                return;

            if (existingMenuItemInControlCenter != null && existingMenuItemInControlCenter.Items.Contains(myMenuItem))
                existingMenuItemInControlCenter.Items.Remove(myMenuItem);

            myMenuItem.Click -= OnMenuItemClick;
            myMenuItem = null;
        }

        private void OnMenuItemClick(object sender, RoutedEventArgs e)
        {
            Core.Globals.RandomDispatcher.BeginInvoke(new Action(() => new MtfTrendStatesWindow().Show()));
        }
    }

    // ------------------------------------------------------------------
    // One timeframe row
    // ------------------------------------------------------------------
    internal class TfRow
    {
        public ComboBox TypeBox;
        public TextBox ValueBox;
        public TextBlock StateText;
        public Border StateBorder;
        public TextBlock MaText;
        public Button RemoveBtn;

        public BarsRequest Request;
        public EventHandler<BarsUpdateEventArgs> Handler;
        public int Gen;
        public string LastState;
        public DateTime LastUi = DateTime.MinValue;
        public DateTime LastEval = DateTime.MinValue;

        // snapshot of settings used by this row's request
        public Instrument Instr;
        public int Increment;
        public int Ribbons;
        public int MaType;   // index into MaTypes
        public int Scheme;   // 0 = Trend, 1 = Price
    }

    // ------------------------------------------------------------------
    // Window
    // ------------------------------------------------------------------
    public class MtfTrendStatesWindow : NTWindow, IWorkspacePersistence
    {
        private static readonly BarsPeriodType[] PeriodTypes =
        {
            BarsPeriodType.Tick,
            BarsPeriodType.Second,
            BarsPeriodType.Minute,
            BarsPeriodType.Day,
            BarsPeriodType.Week,
            BarsPeriodType.Volume,
            BarsPeriodType.Range,
            BarsPeriodType.Renko
        };

        private static readonly string[] MaTypes = { "EMA", "SMA", "WMA", "HMA", "DEMA", "TEMA", "TMA", "VWMA" };
        private static readonly string[] Schemes = { "Trend", "Price" };

        private static Brush Make(byte r, byte g, byte b)
        {
            SolidColorBrush br = new SolidColorBrush(Color.FromRgb(r, g, b));
            br.Freeze();
            return br;
        }

        private static readonly Brush BgBrush      = Make(0x1B, 0x1B, 0x1F);
        private static readonly Brush FgBrush      = Make(0xD8, 0xD8, 0xD8);
        private static readonly Brush BullBrush    = Make(0x1E, 0x8E, 0x3E);
        private static readonly Brush BullMixBrush = Make(0x5C, 0x7A, 0x1F);
        private static readonly Brush BearBrush    = Make(0xC6, 0x28, 0x28);
        private static readonly Brush BearMixBrush = Make(0xB8, 0x6A, 0x1F);
        private static readonly Brush NeutralBrush = Make(0x55, 0x55, 0x55);

        private InstrumentSelector instrumentSelector;
        private TextBox tbIncrement, tbRibbons;
        private ComboBox cbMa, cbScheme;
        private StackPanel rowsPanel;
        private TextBlock statusText;

        private readonly List<TfRow> rows = new List<TfRow>();
        private Instrument instrument;
        private int incrementP = 10;
        private int ribbonsP = 10;
        private int maTypeP;
        private int schemeP;
        private bool closed;

        public WorkspaceOptions WorkspaceOptions { get; set; }

        public MtfTrendStatesWindow()
        {
            Caption = "MTF Trend States";
            Width = 680;
            Height = 400;

            Content = BuildUI();

            AddRow(BarsPeriodType.Minute, 1);
            AddRow(BarsPeriodType.Minute, 5);
            AddRow(BarsPeriodType.Minute, 15);
            AddRow(BarsPeriodType.Minute, 60);
            AddRow(BarsPeriodType.Day, 1);

            Loaded += (s, e) =>
            {
                if (WorkspaceOptions == null)
                    WorkspaceOptions = new WorkspaceOptions("MtfTrendStates-" + Guid.NewGuid().ToString("N"), this);
                Apply();
            };
            Closed += (s, e) => Shutdown();
        }

        #region UI
        private TextBlock Label(string text)
        {
            return new TextBlock
            {
                Text = text,
                Foreground = FgBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 4, 0)
            };
        }

        private UIElement BuildUI()
        {
            StackPanel root = new StackPanel { Margin = new Thickness(8) };
            Grid container = new Grid { Background = BgBrush };
            container.Children.Add(root);

            // settings bar
            WrapPanel bar = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };

            instrumentSelector = new InstrumentSelector { Width = 150, VerticalAlignment = VerticalAlignment.Center };
            try
            {
                Instrument def = Instrument.GetInstrument("NQ 12-26");
                if (def != null)
                    instrumentSelector.Instrument = def;
            }
            catch { }
            instrumentSelector.InstrumentChanged += (s, e) => { if (IsLoaded) Apply(); };

            tbIncrement = new TextBox { Text = "10", Width = 40 };
            tbRibbons = new TextBox { Text = "10", Width = 40 };

            cbMa = new ComboBox { Width = 70 };
            foreach (string m in MaTypes)
                cbMa.Items.Add(m);
            cbMa.SelectedIndex = 0;

            cbScheme = new ComboBox { Width = 70 };
            foreach (string c in Schemes)
                cbScheme.Items.Add(c);
            cbScheme.SelectedIndex = 0;

            Button apply = new Button { Content = "Apply", Width = 60, Margin = new Thickness(10, 0, 0, 0) };
            apply.Click += (s, e) => Apply();

            Button add = new Button { Content = "+ TF", Width = 50, Margin = new Thickness(6, 0, 0, 0) };
            add.Click += (s, e) =>
            {
                TfRow r = AddRow(BarsPeriodType.Minute, 30);
                StartRow(r);
            };

            bar.Children.Add(Label("Instrument"));
            bar.Children.Add(instrumentSelector);
            bar.Children.Add(Label("Increment"));
            bar.Children.Add(tbIncrement);
            bar.Children.Add(Label("Ribbons"));
            bar.Children.Add(tbRibbons);
            bar.Children.Add(Label("MA type"));
            bar.Children.Add(cbMa);
            bar.Children.Add(Label("Colors"));
            bar.Children.Add(cbScheme);
            bar.Children.Add(apply);
            bar.Children.Add(add);
            root.Children.Add(bar);

            // header
            Grid header = MakeRowGrid();
            AddCell(header, 0, Label("Type"));
            AddCell(header, 1, Label("Value"));
            AddCell(header, 2, Label("State"));
            AddCell(header, 3, Label("Ribbons"));
            root.Children.Add(header);

            rowsPanel = new StackPanel();
            root.Children.Add(rowsPanel);

            statusText = new TextBlock { Foreground = FgBrush, Margin = new Thickness(8, 10, 0, 0) };
            root.Children.Add(statusText);

            return container;
        }

        private static Grid MakeRowGrid()
        {
            Grid g = new Grid { Margin = new Thickness(0, 2, 0, 2) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(95) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(65) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 150 });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(170) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
            return g;
        }

        private static void AddCell(Grid g, int col, UIElement el)
        {
            Grid.SetColumn(el, col);
            g.Children.Add(el);
        }

        private TfRow AddRow(BarsPeriodType type, int value)
        {
            TfRow r = new TfRow();

            r.TypeBox = new ComboBox { Margin = new Thickness(0, 0, 4, 0) };
            foreach (BarsPeriodType t in PeriodTypes)
                r.TypeBox.Items.Add(t);
            r.TypeBox.SelectedItem = type;

            r.ValueBox = new TextBox { Text = value.ToString(CultureInfo.InvariantCulture), Margin = new Thickness(0, 0, 4, 0) };

            r.StateText = new TextBlock
            {
                Text = "-",
                Foreground = Brushes.White,
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            r.StateBorder = new Border
            {
                Background = NeutralBrush,
                CornerRadius = new CornerRadius(3),
                Margin = new Thickness(0, 0, 4, 0),
                Padding = new Thickness(4, 3, 4, 3),
                Child = r.StateText
            };

            r.MaText = new TextBlock { Foreground = FgBrush, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };

            r.RemoveBtn = new Button { Content = "X", Width = 24 };

            Grid g = MakeRowGrid();
            AddCell(g, 0, r.TypeBox);
            AddCell(g, 1, r.ValueBox);
            AddCell(g, 2, r.StateBorder);
            AddCell(g, 3, r.MaText);
            AddCell(g, 4, r.RemoveBtn);

            TfRow row = r;
            row.TypeBox.SelectionChanged += (s, e) => { if (IsLoaded) StartRow(row); };
            row.ValueBox.LostFocus += (s, e) => { if (IsLoaded) StartRow(row); };
            row.ValueBox.KeyDown += (s, e) => { if (e.Key == System.Windows.Input.Key.Enter) StartRow(row); };
            row.RemoveBtn.Click += (s, e) =>
            {
                StopRow(row);
                rows.Remove(row);
                rowsPanel.Children.Remove(g);
            };

            rows.Add(r);
            rowsPanel.Children.Add(g);
            return r;
        }
        #endregion

        #region Logic
        private void ReadSettings()
        {
            int inc, rib;
            if (!int.TryParse(tbIncrement.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out inc) || inc < 1) inc = 10;
            if (!int.TryParse(tbRibbons.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out rib) || rib < 1) rib = 10;
            if (rib > 30) rib = 30;

            incrementP = inc;
            ribbonsP = rib;
            tbIncrement.Text = inc.ToString(CultureInfo.InvariantCulture);
            tbRibbons.Text = rib.ToString(CultureInfo.InvariantCulture);
            maTypeP = Math.Max(0, cbMa.SelectedIndex);
            schemeP = Math.Max(0, cbScheme.SelectedIndex);

            instrument = instrumentSelector.Instrument;
            statusText.Text = instrument == null
                ? "No instrument selected"
                : "Instrument: " + instrument.FullName + "   Periods: " + inc + " to " + (inc * rib);
        }

        private void Apply()
        {
            ReadSettings();
            foreach (TfRow r in rows)
                StartRow(r);
        }

        private void StartRow(TfRow r)
        {
            StopRow(r);

            if (instrument == null)
            {
                SetUi(r, r.Gen, "No instrument", NeutralBrush, "");
                return;
            }

            int value;
            if (!int.TryParse(r.ValueBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value) || value < 1)
            {
                SetUi(r, r.Gen, "Bad value", NeutralBrush, "");
                return;
            }

            BarsPeriodType type = (BarsPeriodType)r.TypeBox.SelectedItem;

            r.Instr = instrument;
            r.Increment = incrementP;
            r.Ribbons = ribbonsP;
            r.MaType = maTypeP;
            r.Scheme = schemeP;
            r.LastState = null;
            r.LastEval = DateTime.MinValue;

            int gen = r.Gen;
            SetUi(r, gen, "Loading...", NeutralBrush, "");

            try
            {
                int maxPeriod = incrementP * ribbonsP;
                BarsRequest req = new BarsRequest(instrument, Math.Max(maxPeriod * 5 + 20, 300));
                req.BarsPeriod = new BarsPeriod { BarsPeriodType = type, Value = value };
                req.TradingHours = instrument.MasterInstrument.TradingHours;

                EventHandler<BarsUpdateEventArgs> h = (s, e) => Evaluate(r, req, gen, false);
                req.Update += h;
                r.Handler = h;
                r.Request = req;

                req.Request((b, code, msg) =>
                {
                    if (closed || gen != r.Gen)
                        return;
                    if (code != ErrorCode.NoError)
                    {
                        SetUi(r, gen, "Err: " + code, NeutralBrush, "");
                        return;
                    }
                    Evaluate(r, req, gen, true);
                });
            }
            catch (Exception ex)
            {
                SetUi(r, gen, "Err", NeutralBrush, ex.Message);
            }
        }

        private void StopRow(TfRow r)
        {
            r.Gen++;
            BarsRequest req = r.Request;
            EventHandler<BarsUpdateEventArgs> h = r.Handler;
            r.Request = null;
            r.Handler = null;
            if (req == null)
                return;
            try
            {
                if (h != null)
                    req.Update -= h;
                req.Dispose();
            }
            catch { }
        }

        private void Shutdown()
        {
            closed = true;
            foreach (TfRow r in rows)
                StopRow(r);
        }

        #region MA math (mirrors NT8 definitions, computed on raw arrays)
        private static double[] Ema(double[] x, int p)
        {
            double[] y = new double[x.Length];
            double k = 2.0 / (p + 1);
            y[0] = x[0];
            for (int i = 1; i < x.Length; i++)
                y[i] = x[i] * k + y[i - 1] * (1.0 - k);
            return y;
        }

        private static double[] Sma(double[] x, int p)
        {
            double[] y = new double[x.Length];
            double sum = 0;
            for (int i = 0; i < x.Length; i++)
            {
                sum += x[i];
                if (i >= p)
                    sum -= x[i - p];
                y[i] = sum / Math.Min(p, i + 1);
            }
            return y;
        }

        private static double[] Wma(double[] x, int p)
        {
            double[] y = new double[x.Length];
            for (int i = 0; i < x.Length; i++)
            {
                int n = Math.Min(p, i + 1);
                double num = 0;
                for (int j = 0; j < n; j++)
                    num += x[i - j] * (n - j);
                y[i] = num / (n * (n + 1) / 2.0);
            }
            return y;
        }

        private static double[] Vwma(double[] x, double[] v, int p)
        {
            double[] y = new double[x.Length];
            for (int i = 0; i < x.Length; i++)
            {
                int n = Math.Min(p, i + 1);
                double pv = 0, vv = 0;
                for (int j = 0; j < n; j++)
                {
                    pv += x[i - j] * v[i - j];
                    vv += v[i - j];
                }
                y[i] = vv > 0 ? pv / vv : x[i];
            }
            return y;
        }

        private static double[] BuildMa(double[] c, double[] v, int p, int type)
        {
            switch (type)
            {
                case 1: return Sma(c, p);
                case 2: return Wma(c, p);
                case 3: // HMA
                {
                    int half = Math.Max(1, p / 2);
                    int sq = Math.Max(1, (int)Math.Sqrt(p));
                    double[] w1 = Wma(c, half);
                    double[] w2 = Wma(c, p);
                    double[] d = new double[c.Length];
                    for (int i = 0; i < d.Length; i++)
                        d[i] = 2.0 * w1[i] - w2[i];
                    return Wma(d, sq);
                }
                case 4: // DEMA
                {
                    double[] e1 = Ema(c, p);
                    double[] e2 = Ema(e1, p);
                    double[] y = new double[c.Length];
                    for (int i = 0; i < y.Length; i++)
                        y[i] = 2.0 * e1[i] - e2[i];
                    return y;
                }
                case 5: // TEMA
                {
                    double[] e1 = Ema(c, p);
                    double[] e2 = Ema(e1, p);
                    double[] e3 = Ema(e2, p);
                    double[] y = new double[c.Length];
                    for (int i = 0; i < y.Length; i++)
                        y[i] = 3.0 * e1[i] - 3.0 * e2[i] + e3[i];
                    return y;
                }
                case 6: // TMA
                {
                    int p1 = (int)Math.Ceiling((p + 1) / 2.0);
                    int p2 = (int)Math.Floor((p + 1) / 2.0) + 1;
                    return Sma(Sma(c, p1), p2);
                }
                case 7: return Vwma(c, v, p);
                default: return Ema(c, p);
            }
        }
        #endregion

        private void Evaluate(TfRow r, BarsRequest req, int gen, bool force)
        {
            try
            {
                if (closed || gen != r.Gen)
                    return;

                DateTime now = DateTime.UtcNow;
                if (!force && (now - r.LastEval).TotalMilliseconds < 250)
                    return;
                r.LastEval = now;

                Bars bars = req.Bars;
                if (bars == null)
                    return;

                int n = bars.Count;
                if (n < 3)
                {
                    SetUi(r, gen, "No data", NeutralBrush, "");
                    return;
                }

                int cnt = r.Ribbons;
                int maxPeriod = r.Increment * cnt;

                if (n < maxPeriod)
                {
                    SetUi(r, gen, "WARMUP", NeutralBrush, n + " / " + maxPeriod + " bars");
                    return;
                }

                int w = Math.Min(n, maxPeriod * 5 + 20);
                int start = n - w;
                double[] c = new double[w];
                double[] v = new double[w];
                for (int j = 0; j < w; j++)
                {
                    c[j] = bars.GetClose(start + j);
                    v[j] = bars.GetVolume(start + j);
                }

                double[][] mas = new double[cnt][];
                for (int i = 0; i < cnt; i++)
                    mas[i] = BuildMa(c, v, r.Increment * (i + 1), r.MaType);

                int L = w - 1;
                double close = c[L];
                int bull = 0, bear = 0;

                for (int i = 0; i < cnt; i++)
                {
                    double ma = mas[i][L];
                    if (r.Scheme == 0)
                    {
                        // Trend: vs next slower ribbon; slowest vs its own previous value
                        double other = (i < cnt - 1) ? mas[i + 1][L] : mas[i][L - 1];
                        if (ma > other) bull++;
                        else if (ma < other) bear++;
                    }
                    else
                    {
                        // Price: close vs ribbon
                        if (close > ma) bull++;
                        else if (close < ma) bear++;
                    }
                }

                string state;
                Brush brush;

                if (bull == cnt)       { state = "BULL"; brush = BullBrush; }
                else if (bear == cnt)  { state = "BEAR"; brush = BearBrush; }
                else if (bull > bear)  { state = "MIXED (BULL)"; brush = BullMixBrush; }
                else if (bear > bull)  { state = "MIXED (BEAR)"; brush = BearMixBrush; }
                else                   { state = "NEUTRAL"; brush = NeutralBrush; }

                if (!force && state == r.LastState && (now - r.LastUi).TotalMilliseconds < 300)
                    return;

                r.LastState = state;
                r.LastUi = now;

                SetUi(r, gen, state, brush, bull + " bull / " + bear + " bear of " + cnt);
            }
            catch { }
        }

        private void SetUi(TfRow r, int gen, string text, Brush brush, string detail)
        {
            if (closed)
                return;
            try
            {
                Dispatcher.InvokeAsync(() =>
                {
                    if (closed || gen != r.Gen)
                        return;
                    r.StateText.Text = text;
                    r.StateBorder.Background = brush;
                    r.MaText.Text = detail;
                });
            }
            catch { }
        }
        #endregion

        #region Workspace persistence
        public void Save(XDocument document, XElement element)
        {
            Instrument ins = instrumentSelector.Instrument;
            element.Add(new XElement("Instrument", ins != null ? ins.FullName : ""));
            element.Add(new XElement("Increment", tbIncrement.Text.Trim()));
            element.Add(new XElement("Ribbons", tbRibbons.Text.Trim()));
            element.Add(new XElement("MaType", cbMa.SelectedIndex.ToString(CultureInfo.InvariantCulture)));
            element.Add(new XElement("Scheme", cbScheme.SelectedIndex.ToString(CultureInfo.InvariantCulture)));

            XElement rowsEl = new XElement("Rows");
            foreach (TfRow r in rows)
            {
                rowsEl.Add(new XElement("Row",
                    new XAttribute("Type", r.TypeBox.SelectedItem.ToString()),
                    new XAttribute("Value", r.ValueBox.Text.Trim())));
            }
            element.Add(rowsEl);
        }

        public void Restore(XDocument document, XElement element)
        {
            XElement e;

            e = element.Element("Instrument");
            if (e != null && !string.IsNullOrEmpty(e.Value))
            {
                Instrument ins = Instrument.GetInstrument(e.Value);
                if (ins != null)
                    instrumentSelector.Instrument = ins;
            }
            e = element.Element("Increment");
            if (e != null) tbIncrement.Text = e.Value;
            e = element.Element("Ribbons");
            if (e != null) tbRibbons.Text = e.Value;

            int idx;
            e = element.Element("MaType");
            if (e != null && int.TryParse(e.Value, out idx) && idx >= 0 && idx < cbMa.Items.Count)
                cbMa.SelectedIndex = idx;
            e = element.Element("Scheme");
            if (e != null && int.TryParse(e.Value, out idx) && idx >= 0 && idx < cbScheme.Items.Count)
                cbScheme.SelectedIndex = idx;

            XElement rowsEl = element.Element("Rows");
            if (rowsEl != null)
            {
                foreach (TfRow r in rows)
                    StopRow(r);
                rows.Clear();
                rowsPanel.Children.Clear();

                foreach (XElement re in rowsEl.Elements("Row"))
                {
                    BarsPeriodType t;
                    int v;
                    XAttribute ta = re.Attribute("Type");
                    XAttribute va = re.Attribute("Value");
                    if (ta == null || va == null) continue;
                    if (!Enum.TryParse(ta.Value, out t)) continue;
                    if (!int.TryParse(va.Value, out v)) continue;
                    AddRow(t, v);
                }
            }

            if (IsLoaded)
                Apply();
        }
        #endregion
    }
}