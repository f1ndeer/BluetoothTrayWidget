using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using BluetoothTrayWidget.Models;

namespace BluetoothTrayWidget.Services;

public sealed class TrayIconManager : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly ToolStripMenuItem _startupMenuItem;
    private readonly ToolStripMenuItem _taskbarStripMenuItem;
    private Icon? _currentIcon;
    private bool _disposed;

    public event Action? ToggleFlyoutRequested;
    public event Action? RefreshRequested;
    public event Action? SettingsRequested;
    public event Action<bool>? TaskbarStripToggled;
    public event Action<bool>? StartupToggled;
    public event Action? ExitRequested;

    public TrayIconManager()
    {
        var menu = new ContextMenuStrip
        {
            BackColor = Color.FromArgb(24, 25, 31),
            ForeColor = Color.FromArgb(243, 244, 246),
            ShowImageMargin = false,
            ShowCheckMargin = true,
            Renderer = new FullBlackMenuRenderer()
        };

        var openItem = new ToolStripMenuItem("Показать виджет");
        openItem.Click += (_, _) => ToggleFlyoutRequested?.Invoke();

        var refreshItem = new ToolStripMenuItem("Обновить список");
        refreshItem.Click += (_, _) => RefreshRequested?.Invoke();

        _taskbarStripMenuItem = new ToolStripMenuItem("Индикаторы на панели задач")
        {
            CheckOnClick = true,
            Checked = true
        };
        _taskbarStripMenuItem.Click += (_, _) => TaskbarStripToggled?.Invoke(_taskbarStripMenuItem.Checked);

        var settingsItem = new ToolStripMenuItem("Параметры Bluetooth");
        settingsItem.Click += (_, _) => SettingsRequested?.Invoke();

        _startupMenuItem = new ToolStripMenuItem("Запускать с Windows")
        {
            CheckOnClick = true,
            Checked = StartupService.IsEnabled()
        };
        _startupMenuItem.Click += (_, _) => StartupToggled?.Invoke(_startupMenuItem.Checked);

        var exitItem = new ToolStripMenuItem("Выход");
        exitItem.Click += (_, _) => ExitRequested?.Invoke();

        menu.Items.Add(openItem);
        menu.Items.Add(refreshItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_taskbarStripMenuItem);
        menu.Items.Add(_startupMenuItem);
        menu.Items.Add(settingsItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exitItem);

        _notifyIcon = new NotifyIcon
        {
            ContextMenuStrip = menu,
            Visible = true,
            Text = "Bluetooth"
        };

        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                ToggleFlyoutRequested?.Invoke();
            }
        };

        UpdateState(isRadioOn: true, devices: []);
    }

    public void SetStartupChecked(bool isEnabled)
    {
        _startupMenuItem.Checked = isEnabled;
    }

    public void UpdateState(bool isRadioOn, IReadOnlyList<BluetoothDeviceItem> devices)
    {
        if (_disposed)
            return;

        var connected = devices.Where(d => d.IsConnected).ToList();
        bool isLightTaskbar = ThemeService.IsLightSystemTaskbar();

        var newIcon = CreateBluetoothIcon(isLightTaskbar, isRadioOn, connected.Count > 0);
        var oldIcon = _currentIcon;
        _currentIcon = newIcon;
        _notifyIcon.Icon = newIcon;
        oldIcon?.Dispose();

        _notifyIcon.Text = BuildSafeTooltip(isRadioOn, connected);
    }

    private static string BuildSafeTooltip(bool isRadioOn, List<BluetoothDeviceItem> connected)
    {
        if (!isRadioOn)
            return "Bluetooth выключен";

        if (connected.Count == 0)
            return "Bluetooth • нет подключённых";

        string text;
        if (connected.Count == 1)
        {
            var d = connected[0];
            text = d.HasBattery ? $"{d.Name} ({d.BatteryText})" : $"{d.Name} • подключено";
        }
        else
        {
            var summary = string.Join(", ", connected.Take(2).Select(d =>
                d.HasBattery ? $"{ShortName(d.Name)} {d.BatteryText}" : ShortName(d.Name)));
            text = $"BT ({connected.Count}): {summary}";
        }

        // WinForms NotifyIcon.Text strictly requires <= 63 characters
        return text.Length <= 63 ? text : text[..62] + "…";
    }

    private static string ShortName(string name)
    {
        const int max = 14;
        return name.Length <= max ? name : name[..(max - 1)] + "…";
    }

    private static Icon CreateBluetoothIcon(bool isLightTaskbar, bool isRadioOn, bool hasConnected)
    {
        const int size = 32;
        using var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Transparent);

            Color strokeColor = isLightTaskbar
                ? Color.FromArgb(isRadioOn ? 235 : 120, 28, 30, 36)
                : Color.FromArgb(isRadioOn ? 245 : 120, 248, 250, 252);

            using var pen = new Pen(strokeColor, 2.35f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            };

            // Minimalist geometric Bluetooth rune centered at x=15
            var pts = new PointF[]
            {
                new(10.0f, 10.2f),
                new(20.5f, 20.4f),
                new(15.2f, 25.8f),
                new(15.2f, 6.2f),
                new(20.5f, 11.6f),
                new(10.0f, 21.8f)
            };
            g.DrawLines(pen, pts);

            if (!isRadioOn)
            {
                // Subtle diagonal off slash
                using var slashPen = new Pen(Color.FromArgb(200, 239, 68, 68), 2.2f)
                {
                    StartCap = LineCap.Round,
                    EndCap = LineCap.Round
                };
                g.DrawLine(slashPen, 7f, 25f, 25f, 7f);
            }
            else if (hasConnected)
            {
                // Crisp subtle green active dot in bottom-right corner
                using var dotBrush = new SolidBrush(isLightTaskbar
                    ? Color.FromArgb(255, 16, 163, 94)
                    : Color.FromArgb(255, 74, 222, 128));
                g.FillEllipse(dotBrush, 21.5f, 21.5f, 7.5f, 7.5f);
            }
        }

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            NativeMethods.DestroyIcon(hIcon);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _currentIcon?.Dispose();
    }

    private sealed class FullBlackMenuRenderer : ToolStripProfessionalRenderer
    {
        public FullBlackMenuRenderer() : base(new FullBlackColorTable()) { }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = Color.FromArgb(244, 244, 246);
            base.OnRenderItemText(e);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            using var pen = new Pen(Color.FromArgb(34, 34, 40));
            int y = e.Item.Height / 2;
            e.Graphics.DrawLine(pen, 8, y, e.Item.Width - 8, y);
        }
    }

    private sealed class FullBlackColorTable : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Color.FromArgb(11, 11, 14);
        public override Color MenuBorder => Color.FromArgb(39, 39, 44);
        public override Color MenuItemBorder => Color.FromArgb(26, 26, 31);
        public override Color MenuItemSelected => Color.FromArgb(26, 26, 31);
        public override Color MenuItemSelectedGradientBegin => Color.FromArgb(26, 26, 31);
        public override Color MenuItemSelectedGradientEnd => Color.FromArgb(26, 26, 31);
        public override Color MenuItemPressedGradientBegin => Color.FromArgb(34, 34, 40);
        public override Color MenuItemPressedGradientEnd => Color.FromArgb(34, 34, 40);
        public override Color CheckBackground => Color.FromArgb(34, 34, 40);
        public override Color CheckSelectedBackground => Color.FromArgb(44, 44, 52);
        public override Color ImageMarginGradientBegin => Color.FromArgb(11, 11, 14);
        public override Color ImageMarginGradientMiddle => Color.FromArgb(11, 11, 14);
        public override Color ImageMarginGradientEnd => Color.FromArgb(11, 11, 14);
    }
}
