using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using OpenGamepadCompanion.Core.Config;
using OpenGamepadCompanion.Core.Engine;
using OpenGamepadCompanion.Core.Input;
using OpenGamepadCompanion.Core.Models;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Cursors = System.Windows.Input.Cursors;

namespace OpenGamepadCompanion.App.Views;

public partial class SpiralKeyboardWindow : Window, IVirtualKeyboardController
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int newStyle);

    private enum KeyCapAction
    {
        VirtualKey,
        ShiftedVirtualKey,
        UnicodeText,
        ToggleCaps,
        ToggleSymbols,
        ToggleImeShift,
        HideKeyboard
    }

    private sealed record KeyCapSpec(
        string NormalLabel,
        string ShiftLabel,
        string SymbolLabel,
        double WidthWeight,
        Keys Vk = Keys.None,
        KeyCapAction Special = KeyCapAction.VirtualKey
    );

    private static readonly KeyCapSpec[][] Rows =
    [
        // Row 0: Number & Candidate Row (1-9, 0 directly select Chinese Pinyin candidates!)
        [
            new("`", "~", "`", 1.0, Keys.Oemtilde),
            new("1", "!", "¡", 1.0, Keys.D1),
            new("2", "@", "™", 1.0, Keys.D2),
            new("3", "#", "£", 1.0, Keys.D3),
            new("4", "$", "¥", 1.0, Keys.D4),
            new("5", "%", "‰", 1.0, Keys.D5),
            new("6", "^", "§", 1.0, Keys.D6),
            new("7", "&", "¶", 1.0, Keys.D7),
            new("8", "*", "•", 1.0, Keys.D8),
            new("9", "(", "（", 1.0, Keys.D9),
            new("0", ")", "）", 1.0, Keys.D0),
            new("-", "_", "—", 1.0, Keys.OemMinus),
            new("=", "+", "≠", 1.0, Keys.Oemplus),
            new("⌫", "⌫", "⌫", 1.6, Keys.Back)
        ],
        // Row 1: Top QWERTY Row
        [
            new("Tab", "Tab", "Tab", 1.4, Keys.Tab),
            new("q", "Q", "1", 1.0, Keys.Q),
            new("w", "W", "2", 1.0, Keys.W),
            new("e", "E", "3", 1.0, Keys.E),
            new("r", "R", "4", 1.0, Keys.R),
            new("t", "T", "5", 1.0, Keys.T),
            new("y", "Y", "6", 1.0, Keys.Y),
            new("u", "U", "7", 1.0, Keys.U),
            new("i", "I", "8", 1.0, Keys.I),
            new("o", "O", "9", 1.0, Keys.O),
            new("p", "P", "0", 1.0, Keys.P),
            new("[", "{", "【", 1.0, Keys.OemOpenBrackets),
            new("]", "}", "】", 1.0, Keys.OemCloseBrackets),
            new("\\", "|", "、", 1.2, Keys.OemPipe)
        ],
        // Row 2: Home Row (Default cursor starts right on 'g' at [2][5]!)
        [
            new("Caps", "CAPS", "Caps", 1.6, Keys.None, KeyCapAction.ToggleCaps),
            new("a", "A", "@", 1.0, Keys.A),
            new("s", "S", "#", 1.0, Keys.S),
            new("d", "D", "$", 1.0, Keys.D),
            new("f", "F", "%", 1.0, Keys.F),
            new("g", "G", "&", 1.0, Keys.G),
            new("h", "H", "*", 1.0, Keys.H),
            new("j", "J", "-", 1.0, Keys.J),
            new("k", "K", "+", 1.0, Keys.K),
            new("l", "L", "=", 1.0, Keys.L),
            new(";", ":", "；", 1.0, Keys.OemSemicolon),
            new("'", "\"", "“”", 1.0, Keys.OemQuotes),
            new("↵ Enter", "↵ Enter", "↵ Enter", 2.0, Keys.Return)
        ],
        // Row 3: Bottom Letters Row
        [
            new("⇧", "⇧", "⇧", 1.8, Keys.None, KeyCapAction.ToggleCaps),
            new("z", "Z", "~", 1.0, Keys.Z),
            new("x", "X", "`", 1.0, Keys.X),
            new("c", "C", "<", 1.0, Keys.C),
            new("v", "V", ">", 1.0, Keys.V),
            new("b", "B", "《", 1.0, Keys.B),
            new("n", "N", "》", 1.0, Keys.N),
            new("m", "M", "…", 1.0, Keys.M),
            new(",", "<", "，", 1.0, Keys.Oemcomma),
            new(".", ">", "。", 1.0, Keys.OemPeriod),
            new("/", "?", "？", 1.0, Keys.OemQuestion),
            new("中/英", "中/英", "中/英", 1.8, Keys.None, KeyCapAction.ToggleImeShift)
        ],
        // Row 4: Space, Symbols & Cursor Row
        [
            new("#+=", "ABC", "ABC", 1.6, Keys.None, KeyCapAction.ToggleSymbols),
            new("Space 空格", "Space 空格", "Space 空格", 6.8, Keys.Space),
            new("←", "←", "←", 1.1, Keys.Left),
            new("↑", "↑", "↑", 1.1, Keys.Up),
            new("↓", "↓", "↓", 1.1, Keys.Down),
            new("→", "→", "→", 1.1, Keys.Right),
            new("✕", "✕", "✕", 1.4, Keys.None, KeyCapAction.HideKeyboard)
        ]
    ];

    private sealed class KeyCapVisual
    {
        public required KeyCapSpec Spec { get; init; }
        public required Border Border { get; init; }
        public required TextBlock Label { get; init; }
        public Border? HomeBar { get; init; }
    }

    private static readonly double[][] RowCenterRatios = ComputeRowCenterRatios();

    private static double[][] ComputeRowCenterRatios()
    {
        var ratios = new double[Rows.Length][];
        for (int r = 0; r < Rows.Length; r++)
        {
            var row = Rows[r];
            double total = 0;
            for (int c = 0; c < row.Length; c++)
                total += row[c].WidthWeight;

            ratios[r] = new double[row.Length];
            double before = 0;
            for (int c = 0; c < row.Length; c++)
            {
                ratios[r][c] = (before + row[c].WidthWeight * 0.5) / total;
                before += row[c].WidthWeight;
            }
        }
        return ratios;
    }

    private readonly ConfigManager _config;
    private readonly IInputSimulator _simulator;
    private readonly object _stateLock = new();
    private readonly object _sendLock = new();

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b, byte a = 255)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    private static readonly SolidColorBrush GlassTranslucentBg = CreateFrozenBrush(13, 16, 23, 238);
    private static readonly SolidColorBrush GlassOpaqueBg = CreateFrozenBrush(13, 16, 23, 252);
    private static readonly SolidColorBrush KeySelectedBg = CreateFrozenBrush(56, 189, 248);
    private static readonly SolidColorBrush KeySpecialActiveBg = CreateFrozenBrush(30, 58, 95);
    private static readonly SolidColorBrush KeyIdleBg = CreateFrozenBrush(22, 27, 39);
    private static readonly SolidColorBrush KeyIdleBorder = CreateFrozenBrush(38, 47, 66);
    private static readonly SolidColorBrush KeySelectedFg = CreateFrozenBrush(11, 15, 23);
    private static readonly SolidColorBrush KeySpecialFg = CreateFrozenBrush(186, 200, 218);

    private static readonly Thickness RowMargin = new(0, 2.5, 0, 2.5);
    private static readonly Thickness KeyMargin = new(2.5, 0, 2.5, 0);
    private static readonly Thickness KeyBorderThickness = new(1.5);
    private static readonly CornerRadius KeyCornerRadius = new(9);
    private static readonly CornerRadius HomeBarCornerRadius = new(1);
    private static readonly Thickness HomeBarMargin = new(0, 0, 0, 5);

    private KeyCapVisual[][]? _keyVisuals;
    private int _renderedRow = -1;
    private int _renderedCol = -1;
    private bool _renderedShift;
    private bool _renderedSym;
    private bool _hasRenderedMode;
    private int _syncScheduled;

    private int _row = 2;
    private int _col = 5; // Starts right in center home row ('g')!
    private double _stickAccumX;
    private double _stickAccumY;

    private bool _triggerShiftHeld;
    private bool _capsLocked;
    private bool _triggerAltGrHeld;
    private bool _symbolsLocked;
    private volatile bool _isVisibleCached;

    bool IVirtualKeyboardController.IsVisible => _isVisibleCached;

    public bool IsShiftActive
    {
        get
        {
            lock (_stateLock)
                return _triggerShiftHeld || _capsLocked;
        }
        set
        {
            bool changed;
            lock (_stateLock)
            {
                changed = _triggerShiftHeld != value;
                if (changed)
                    _triggerShiftHeld = value;
            }
            if (changed)
                ScheduleVisualSync();
        }
    }

    public bool IsAltGrActive
    {
        get
        {
            lock (_stateLock)
                return _triggerAltGrHeld || _symbolsLocked;
        }
        set
        {
            bool changed;
            lock (_stateLock)
            {
                changed = _triggerAltGrHeld != value;
                if (changed)
                    _triggerAltGrHeld = value;
            }
            if (changed)
                ScheduleVisualSync();
        }
    }

    public SpiralKeyboardWindow(ConfigManager config, IInputSimulator simulator)
    {
        InitializeComponent();
        _config = config;
        _simulator = simulator;

        var workArea = SystemParameters.WorkArea;
        Left = workArea.Left + (workArea.Width - Width) / 2;
        Top = workArea.Bottom - Height - 28;

        IsVisibleChanged += (_, _) => _isVisibleCached = IsVisible;
        Closed += (_, _) => _isVisibleCached = false;

        // Build all 60 keycap visuals once; subsequent highlights only swap 2 key brushes.
        BuildKeyDeckOnce();
        SyncVisualStateOnUiThread();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, exStyle | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
    }

    void IVirtualKeyboardController.Show()
    {
        _isVisibleCached = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            // Apply translucency preference
            var desiredBg = _config.Settings.KeyboardSettings.Type == VirtualKeyboardType.Spiral
                ? GlassTranslucentBg
                : GlassOpaqueBg;
            if (!ReferenceEquals(OuterGlassBorder.Background, desiredBg))
                OuterGlassBorder.Background = desiredBg;

            if (!IsVisible)
            {
                // Start at center home row ('g') so any key on screen is <= 4 steps away!
                lock (_stateLock)
                {
                    _row = 2;
                    _col = 5;
                    _stickAccumX = 0;
                    _stickAccumY = 0;
                }
                SyncVisualStateOnUiThread();
                base.Show();
                _isVisibleCached = true;
            }
        });
    }

    void IVirtualKeyboardController.Hide()
    {
        _isVisibleCached = false;
        Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            if (IsVisible) base.Hide();
            _isVisibleCached = IsVisible;
        });
    }

    public void StepSelection(int dx, int dy)
    {
        if (dx == 0 && dy == 0)
            return;

        bool changed;
        lock (_stateLock)
        {
            changed = MoveHighlightByStepLocked(dx, dy);
        }
        if (changed)
            ScheduleVisualSync();
    }

    public void UpdateStick(StickVector stick, double dtSeconds)
    {
        bool changed = false;
        lock (_stateLock)
        {
            if (stick.Magnitude < 0.22f)
            {
                _stickAccumX = 0;
                _stickAccumY = 0;
                return;
            }

            // Smooth velocity-proportional grid stepping (gentle push = 3.5 keys/s, full push = 14 keys/s!)
            double speed = 2.5 + Math.Pow(stick.Magnitude, 1.6) * 11.5;
            _stickAccumX += stick.X * speed * dtSeconds;
            _stickAccumY -= stick.Y * speed * dtSeconds; // Stick +Y is up -> row decreases

            int stepX = 0, stepY = 0;
            if (Math.Abs(_stickAccumX) >= 1.0)
            {
                stepX = Math.Sign(_stickAccumX);
                _stickAccumX -= stepX;
            }
            if (Math.Abs(_stickAccumY) >= 1.0)
            {
                stepY = Math.Sign(_stickAccumY);
                _stickAccumY -= stepY;
            }

            if (stepX != 0 || stepY != 0)
                changed = MoveHighlightByStepLocked(stepX, stepY);
        }

        if (changed)
            ScheduleVisualSync();
    }

    private bool MoveHighlightByStepLocked(int dx, int dy)
    {
        int prevRow = _row;
        int prevCol = _col;

        if (dy != 0)
        {
            double prevCenterRatio = RowCenterRatios[_row][_col];
            _row = (_row + dy + Rows.Length) % Rows.Length;
            _col = FindClosestColumnByRatio(_row, prevCenterRatio);
        }

        if (dx != 0)
        {
            int rowLen = Rows[_row].Length;
            _col = (_col + dx + rowLen) % rowLen;
        }

        return _row != prevRow || _col != prevCol;
    }

    private static int FindClosestColumnByRatio(int r, double targetRatio)
    {
        var ratios = RowCenterRatios[r];
        int bestIdx = 0;
        double bestDist = double.MaxValue;
        for (int i = 0; i < ratios.Length; i++)
        {
            double dist = Math.Abs(ratios[i] - targetRatio);
            if (dist < bestDist)
            {
                bestDist = dist;
                bestIdx = i;
            }
        }
        return bestIdx;
    }

    public void SelectHighlightedKey()
    {
        KeyCapSpec spec;
        bool sym;
        bool shift;
        lock (_stateLock)
        {
            spec = Rows[_row][_col];
            sym = _triggerAltGrHeld || _symbolsLocked;
            shift = _triggerShiftHeld || _capsLocked;
        }
        ExecuteKeySpec(spec, sym, shift);
    }

    public void CycleLanguage()
    {
        TapImeShift();
    }

    private void ExecuteKeySpec(KeyCapSpec spec, bool sym, bool shift)
    {
        switch (spec.Special)
        {
            case KeyCapAction.ToggleCaps:
                lock (_stateLock)
                    _capsLocked = !_capsLocked;
                ScheduleVisualSync();
                return;

            case KeyCapAction.ToggleSymbols:
                lock (_stateLock)
                    _symbolsLocked = !_symbolsLocked;
                ScheduleVisualSync();
                return;

            case KeyCapAction.ToggleImeShift:
                TapImeShift();
                return;

            case KeyCapAction.HideKeyboard:
                ((IVirtualKeyboardController)this).Hide();
                return;
        }

        if (sym)
        {
            // Send exact symbol character cleanly
            if (spec.Vk is Keys.Back or Keys.Tab or Keys.Return or Keys.Space or Keys.Left or Keys.Right or Keys.Up or Keys.Down)
            {
                TapVirtualKey(spec.Vk, withShift: false);
            }
            else
            {
                lock (_sendLock)
                    _simulator.SendUnicodeText(spec.SymbolLabel);
            }
            return;
        }

        // Send REAL hardware-mapped VirtualKey so Windows Chinese Pinyin IME & shortcuts work 100% natively!
        if (spec.Vk != Keys.None)
        {
            TapVirtualKey(spec.Vk, withShift: shift && spec.Vk is not (Keys.Back or Keys.Return or Keys.Space or Keys.Left or Keys.Right or Keys.Up or Keys.Down));
        }
    }

    private void TapVirtualKey(Keys vk, bool withShift)
    {
        lock (_sendLock)
        {
            if (withShift) _simulator.KeyDown(Keys.LShiftKey);
            _simulator.KeyDown(vk);
            _simulator.KeyUp(vk);
            if (withShift) _simulator.KeyUp(Keys.LShiftKey);
        }
    }

    private void TapImeShift()
    {
        lock (_sendLock)
        {
            _simulator.KeyDown(Keys.LShiftKey);
            _simulator.KeyUp(Keys.LShiftKey);
        }
    }

    private void ScheduleVisualSync()
    {
        if (Interlocked.Exchange(ref _syncScheduled, 1) == 0)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Render, SyncVisualStateOnUiThread);
        }
    }

    public void RenderRing()
    {
        if (Dispatcher.CheckAccess())
            SyncVisualStateOnUiThread();
        else
            ScheduleVisualSync();
    }

    private void BuildKeyDeckOnce()
    {
        if (_keyVisuals != null || RowsContainer == null)
            return;

        RowsContainer.Children.Clear();
        _keyVisuals = new KeyCapVisual[Rows.Length][];

        for (int r = 0; r < Rows.Length; r++)
        {
            var rowSpecs = Rows[r];
            var rowVisuals = new KeyCapVisual[rowSpecs.Length];
            var rowGrid = new Grid { Margin = RowMargin };

            for (int c = 0; c < rowSpecs.Length; c++)
            {
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition
                {
                    Width = new GridLength(rowSpecs[c].WidthWeight, GridUnitType.Star)
                });
            }

            for (int c = 0; c < rowSpecs.Length; c++)
            {
                var spec = rowSpecs[c];
                var keyBorder = new Border
                {
                    Margin = KeyMargin,
                    CornerRadius = KeyCornerRadius,
                    Background = KeyIdleBg,
                    BorderBrush = KeyIdleBorder,
                    BorderThickness = KeyBorderThickness,
                    Cursor = Cursors.Hand
                };

                var labelBlock = new TextBlock
                {
                    Text = spec.NormalLabel,
                    Foreground = (spec.Special != KeyCapAction.VirtualKey || spec.WidthWeight > 1.2)
                        ? KeySpecialFg
                        : Brushes.White,
                    FontSize = spec.NormalLabel.Length > 2 ? 12.5 : 15.5,
                    FontWeight = FontWeights.Medium,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };

                Border? homeBar = null;
                if (spec.Vk is Keys.F or Keys.J)
                {
                    var innerGrid = new Grid();
                    innerGrid.Children.Add(labelBlock);
                    homeBar = new Border
                    {
                        Width = 10,
                        Height = 2,
                        CornerRadius = HomeBarCornerRadius,
                        Background = KeySelectedBg,
                        HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Bottom,
                        Margin = HomeBarMargin
                    };
                    innerGrid.Children.Add(homeBar);
                    keyBorder.Child = innerGrid;
                }
                else
                {
                    keyBorder.Child = labelBlock;
                }

                int capturedR = r, capturedC = c;
                var capturedSpec = spec;
                keyBorder.MouseLeftButtonDown += (_, e) =>
                {
                    e.Handled = true;
                    bool curSym, curShift;
                    lock (_stateLock)
                    {
                        _row = capturedR;
                        _col = capturedC;
                        curSym = _triggerAltGrHeld || _symbolsLocked;
                        curShift = _triggerShiftHeld || _capsLocked;
                    }
                    ExecuteKeySpec(capturedSpec, curSym, curShift);
                    SyncVisualStateOnUiThread();
                };

                Grid.SetColumn(keyBorder, c);
                rowGrid.Children.Add(keyBorder);

                rowVisuals[c] = new KeyCapVisual
                {
                    Spec = spec,
                    Border = keyBorder,
                    Label = labelBlock,
                    HomeBar = homeBar
                };
            }

            _keyVisuals[r] = rowVisuals;
            RowsContainer.Children.Add(rowGrid);
        }
    }

    private void SyncVisualStateOnUiThread()
    {
        Interlocked.Exchange(ref _syncScheduled, 0);

        if (_keyVisuals == null)
            BuildKeyDeckOnce();
        if (_keyVisuals == null)
            return;

        int targetRow, targetCol;
        bool shift, sym;
        lock (_stateLock)
        {
            targetRow = _row;
            targetCol = _col;
            shift = _triggerShiftHeld || _capsLocked;
            sym = _triggerAltGrHeld || _symbolsLocked;
        }

        bool modeChanged = !_hasRenderedMode || shift != _renderedShift || sym != _renderedSym;
        bool posChanged = targetRow != _renderedRow || targetCol != _renderedCol;

        if (!modeChanged && !posChanged)
            return;

        if (modeChanged)
        {
            CapsBadge.Visibility = shift ? Visibility.Visible : Visibility.Collapsed;
            SymBadge.Visibility = sym ? Visibility.Visible : Visibility.Collapsed;

            for (int r = 0; r < _keyVisuals.Length; r++)
            {
                var rowVisuals = _keyVisuals[r];
                for (int c = 0; c < rowVisuals.Length; c++)
                {
                    ApplyKeyStyle(rowVisuals[c], selected: r == targetRow && c == targetCol, shift, sym, updateText: true);
                }
            }

            _hasRenderedMode = true;
            _renderedShift = shift;
            _renderedSym = sym;
            _renderedRow = targetRow;
            _renderedCol = targetCol;
            return;
        }

        // Fast incremental path: only repaint the previous keycap and the new keycap (2 elements, zero tree rebuild!)
        if (_renderedRow >= 0 && _renderedRow < _keyVisuals.Length &&
            _renderedCol >= 0 && _renderedCol < _keyVisuals[_renderedRow].Length)
        {
            ApplyKeyStyle(_keyVisuals[_renderedRow][_renderedCol], selected: false, shift, sym, updateText: false);
        }

        ApplyKeyStyle(_keyVisuals[targetRow][targetCol], selected: true, shift, sym, updateText: false);
        _renderedRow = targetRow;
        _renderedCol = targetCol;
    }

    private static void ApplyKeyStyle(KeyCapVisual visual, bool selected, bool shift, bool sym, bool updateText)
    {
        var spec = visual.Spec;
        bool isSpecialActive = (spec.Special == KeyCapAction.ToggleCaps && shift) ||
                               (spec.Special == KeyCapAction.ToggleSymbols && sym);

        visual.Border.Background = selected
            ? KeySelectedBg
            : (isSpecialActive ? KeySpecialActiveBg : KeyIdleBg);
        visual.Border.BorderBrush = selected
            ? Brushes.White
            : (isSpecialActive ? KeySelectedBg : KeyIdleBorder);

        visual.Label.Foreground = selected
            ? KeySelectedFg
            : (spec.Special != KeyCapAction.VirtualKey || spec.WidthWeight > 1.2
                ? KeySpecialFg
                : Brushes.White);
        visual.Label.FontWeight = selected ? FontWeights.Bold : FontWeights.Medium;

        if (updateText)
        {
            string label = sym ? spec.SymbolLabel : (shift ? spec.ShiftLabel : spec.NormalLabel);
            if (!string.Equals(visual.Label.Text, label, StringComparison.Ordinal))
                visual.Label.Text = label;

            double desiredSize = label.Length > 2 ? 12.5 : 15.5;
            if (visual.Label.FontSize != desiredSize)
                visual.Label.FontSize = desiredSize;
        }

        if (visual.HomeBar != null)
        {
            if (updateText)
                visual.HomeBar.Visibility = sym ? Visibility.Collapsed : Visibility.Visible;
            visual.HomeBar.Background = selected ? KeySelectedFg : KeySelectedBg;
        }
    }

    private void OnDragHandleMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }
}
