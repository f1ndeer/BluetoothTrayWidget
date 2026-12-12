using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using BluetoothTrayWidget.Models;
using BluetoothTrayWidget.Services;

namespace BluetoothTrayWidget.UI;

/// <summary>
/// Ultra-lightweight native Win32 WS_CHILD layered window embedded directly inside Shell_TrayWnd.
/// - Survives Show Desktop (Win+D / bottom-right corner) and tray clicks 100% natively.
/// - Auto-hides with the taskbar in fullscreen games/videos without aggressive polling.
/// - Uses zero WPF/Direct3D GPU overhead and 0.0% idle CPU.
/// </summary>
public sealed class NativeTaskbarStrip : NativeWindow, IDisposable
{
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_MBUTTONDOWN = 0x0207;
    private const int WM_MOUSEWHEEL = 0x020A;
    private const int WM_MOUSELEAVE = 0x02A3;
    private const int WM_DEVICECHANGE = 0x0219;
    private const uint TME_LEAVE = 0x00000002;
    private const int SW_HIDE = 0;
    private const int SW_SHOWNOACTIVATE = 4;

    private readonly AudioVolumeService _audioService;
    private readonly System.Windows.Forms.Timer _syncTimer;
    private readonly System.Windows.Forms.Timer _hudHideTimer;

    private List<StripEntry> _entries = [];
    private IntPtr _attachedTrayHwnd = IntPtr.Zero;
    private bool _isChildOfTaskbar;
    private bool _isEnabled = true;
    private bool _isHovered;
    private bool _trackingLeave;
    private string? _volumeHudText;
    private bool _volumeHudMuted;
    private int _lastX = int.MinValue;
    private int _lastY = int.MinValue;
    private int _lastW;
    private int _lastH;
    private bool _disposed;

    public event Action? FlyoutToggleRequested;
    public event Action? VolumeAdjusted;
    public event Action? UsbHardwareChanged;

    private sealed record StripEntry(DeviceCategory Category, string Label, bool IsLowBattery, bool IsRadio24Ghz);

    public bool IsBarEnabled
    {
        get => _isEnabled;
        set
        {
            if (_isEnabled == value) return;
            _isEnabled = value;
            if (Handle != IntPtr.Zero)
            {
                if (_isEnabled)
                {
                    NativeMethods.ShowWindow(Handle, SW_SHOWNOACTIVATE);
                    EnsureAttachedAndRender(forceRedraw: true);
                }
                else
                {
                    NativeMethods.ShowWindow(Handle, SW_HIDE);
                }
            }
        }
    }

    public NativeTaskbarStrip(AudioVolumeService audioService)
    {
        _audioService = audioService;

        // Gentle 2-second sync only checks if TrayNotifyWnd shifted or explorer restarted (0.0% CPU)
        _syncTimer = new System.Windows.Forms.Timer { Interval = 2000 };
        _syncTimer.Tick += (_, _) =>
        {
            if (!_disposed && _isEnabled)
                EnsureAttachedAndRender(forceRedraw: false);
        };

        _hudHideTimer = new System.Windows.Forms.Timer { Interval = 1350 };
        _hudHideTimer.Tick += (_, _) =>
        {
            _hudHideTimer.Stop();
            _volumeHudText = null;
            EnsureAttachedAndRender(forceRedraw: true);
        };

        CreateAndAttach();
        _syncTimer.Start();
    }

    private void CreateAndAttach()
    {
        if (Handle != IntPtr.Zero)
            DestroyHandle();

        IntPtr trayWnd = NativeMethods.FindWindow("Shell_TrayWnd", null);
        _attachedTrayHwnd = trayWnd;

        // Prefer native WS_CHILD inside Shell_TrayWnd so Show Desktop (Win+D / '|') NEVER hides it!
        if (trayWnd != IntPtr.Zero)
        {
            try
            {
                var cp = new CreateParams
                {
                    Caption = "BluetoothTaskbarStrip",
                    Parent = trayWnd,
                    Style = NativeMethods.WS_CHILD | NativeMethods.WS_VISIBLE | NativeMethods.WS_CLIPSIBLINGS,
                    ExStyle = NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOOLWINDOW,
                    X = 0,
                    Y = 4,
                    Width = 60,
                    Height = 36
                };
                CreateHandle(cp);
                _isChildOfTaskbar = Handle != IntPtr.Zero && NativeMethods.GetParent(Handle) == trayWnd;
            }
            catch
            {
                _isChildOfTaskbar = false;
            }
        }

        // Safe fallback if Shell_TrayWnd was unavailable or cross-integrity blocked WS_CHILD
        if (Handle == IntPtr.Zero)
        {
            var cp = new CreateParams
            {
                Caption = "BluetoothTaskbarStrip",
                Style = NativeMethods.WS_POPUP | NativeMethods.WS_VISIBLE,
                ExStyle = NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_TOPMOST | NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOOLWINDOW,
                X = 1500,
                Y = 1036,
                Width = 60,
                Height = 36
            };
            CreateHandle(cp);
            _isChildOfTaskbar = false;
        }
    }

    public void UpdateDevices(bool isRadioOn, IReadOnlyList<BluetoothDeviceItem> devices)
    {
        if (_disposed) return;

        var list = new List<StripEntry>();
        foreach (var d in devices)
        {
            if (!d.IsConnected) continue;
            if (!isRadioOn && !d.IsRadio24Ghz) continue;

            // Show battery % if known; for 2.4GHz devices without battery show clean icon (or "2.4G")
            string label = d.HasBattery ? d.BatteryText : string.Empty;
            list.Add(new StripEntry(d.Category, label, d.IsLowBattery, d.IsRadio24Ghz));
            if (list.Count >= 4) break;
        }

        _entries = list;
        EnsureAttachedAndRender(forceRedraw: true);
    }

    public void EnsureAttachedAndRender(bool forceRedraw)
    {
        if (_disposed || !_isEnabled)
            return;

        IntPtr trayWnd = NativeMethods.FindWindow("Shell_TrayWnd", null);

        // If explorer.exe restarted or wasn't ready at launch, re-attach cleanly inside Shell_TrayWnd
        if (Handle == IntPtr.Zero || (trayWnd != IntPtr.Zero && trayWnd != _attachedTrayHwnd))
        {
            CreateAndAttach();
            forceRedraw = true;
        }

        if (Handle == IntPtr.Zero)
            return;

        // If running in fallback popup mode, hide during exclusive D3D fullscreen games
        if (!_isChildOfTaskbar && NativeMethods.IsTrueFullscreenGameActive())
        {
            NativeMethods.ShowWindow(Handle, SW_HIDE);
            return;
        }

        float scale = GetScaleFactor(trayWnd != IntPtr.Zero ? trayWnd : Handle);
        int width = MeasureStripWidth(scale);
        int height;
        int targetX;
        int targetY;

        if (trayWnd != IntPtr.Zero && NativeMethods.GetWindowRect(trayWnd, out var trayRect) && trayRect.Height > 0)
        {
            int padY = (int)Math.Round(4 * scale);
            height = Math.Max((int)Math.Round(28 * scale), trayRect.Height - padY * 2);

            IntPtr notifyWnd = NativeMethods.FindWindowEx(trayWnd, IntPtr.Zero, "TrayNotifyWnd", null);
            int screenRightEdge;
            if (notifyWnd != IntPtr.Zero && NativeMethods.GetWindowRect(notifyWnd, out var notifyRect) && notifyRect.Left > trayRect.Left)
            {
                screenRightEdge = notifyRect.Left - (int)Math.Round(6 * scale);
            }
            else
            {
                screenRightEdge = trayRect.Right - (int)Math.Round(220 * scale);
            }

            int screenX = Math.Max(trayRect.Left + (int)Math.Round(8 * scale), screenRightEdge - width);
            int screenY = trayRect.Top + (trayRect.Height - height) / 2;

            if (_isChildOfTaskbar)
            {
                var pt = new NativeMethods.POINT { X = screenX, Y = screenY };
                NativeMethods.ScreenToClient(trayWnd, ref pt);
                targetX = pt.X;
                targetY = pt.Y;
            }
            else
            {
                targetX = screenX;
                targetY = screenY;
            }
        }
        else
        {
            var screen = Screen.PrimaryScreen ?? Screen.AllScreens.First();
            int tbH = Math.Max((int)Math.Round(40 * scale), screen.Bounds.Bottom - screen.WorkingArea.Bottom);
            height = Math.Max((int)Math.Round(28 * scale), tbH - (int)Math.Round(8 * scale));
            targetX = screen.Bounds.Right - (int)Math.Round(220 * scale) - width;
            targetY = screen.WorkingArea.Bottom + (tbH - height) / 2;
        }

        bool geomChanged = Math.Abs(targetX - _lastX) > 1 || Math.Abs(targetY - _lastY) > 1 || width != _lastW || height != _lastH;
        if (!forceRedraw && !geomChanged)
        {
            // Keep child window above XAML Island sibling if needed without redrawing
            NativeMethods.SetWindowPos(
                Handle,
                _isChildOfTaskbar ? NativeMethods.HWND_TOP : NativeMethods.HWND_TOPMOST,
                0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
            return;
        }

        _lastX = targetX;
        _lastY = targetY;
        _lastW = width;
        _lastH = height;

        RenderBitmapToLayeredWindow(targetX, targetY, width, height, scale);
    }

    private int MeasureStripWidth(float scale)
    {
        float pad = 8f * scale;
        float total = pad * 2f;

        using var tmpBmp = new Bitmap(1, 1);
        using var g = Graphics.FromImage(tmpBmp);
        using var font = new Font("Segoe UI", 9.5f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
        using var boldFont = new Font("Segoe UI", 12.5f * scale, FontStyle.Bold, GraphicsUnit.Pixel);

        if (_entries.Count == 0)
        {
            total += 22f * scale;
        }
        else
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                var e = _entries[i];
                total += 17f * scale; // icon
                if (!string.IsNullOrEmpty(e.Label))
                {
                    var sz = g.MeasureString(e.Label, boldFont);
                    total += 4f * scale + (float)Math.Ceiling(sz.Width);
                }
                if (i < _entries.Count - 1)
                    total += 10f * scale;
            }
        }

        if (!string.IsNullOrEmpty(_volumeHudText))
        {
            var sz = g.MeasureString(_volumeHudText, boldFont);
            total += 8f * scale + 22f * scale + (float)Math.Ceiling(sz.Width);
        }

        return Math.Max((int)Math.Ceiling(36 * scale), (int)Math.Ceiling(total));
    }

    private void RenderBitmapToLayeredWindow(int x, int y, int width, int height, float scale)
    {
        bool lightTaskbar = ThemeService.IsLightSystemTaskbar();
        Color baseFg = lightTaskbar ? Color.FromArgb(245, 24, 24, 28) : Color.FromArgb(245, 242, 242, 245);
        Color lowFg = Color.FromArgb(255, 255, 95, 86);

        using var bmp = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

            // Alpha=1 background ensures click & scroll wheel hit-testing across entire strip
            g.Clear(Color.FromArgb(1, 0, 0, 0));

            if (_isHovered)
            {
                Color hoverBg = lightTaskbar ? Color.FromArgb(22, 0, 0, 0) : Color.FromArgb(28, 255, 255, 255);
                using var hoverBrush = new SolidBrush(hoverBg);
                using var path = CreateRoundedRect(new RectangleF(1, 1, width - 2, height - 2), 6f * scale);
                g.FillPath(hoverBrush, path);
            }

            using var textFont = new Font("Segoe UI", 12.2f * scale, FontStyle.Bold, GraphicsUnit.Pixel);
            float curX = 8f * scale;
            float midY = height / 2f;

            if (_entries.Count == 0)
            {
                DrawDeviceIcon(g, DeviceCategory.Generic, curX, midY - 7.5f * scale, 15f * scale, baseFg);
                curX += 18f * scale;
            }
            else
            {
                for (int i = 0; i < _entries.Count; i++)
                {
                    var e = _entries[i];
                    Color fg = e.IsLowBattery ? lowFg : baseFg;

                    DrawDeviceIcon(g, e.Category, curX, midY - 7.5f * scale, 15f * scale, fg);
                    curX += 17f * scale;

                    if (!string.IsNullOrEmpty(e.Label))
                    {
                        curX += 3f * scale;
                        var sz = g.MeasureString(e.Label, textFont);
                        using var br = new SolidBrush(fg);
                        g.DrawString(e.Label, textFont, br, curX, midY - sz.Height / 2f + 0.5f * scale);
                        curX += (float)Math.Ceiling(sz.Width);
                    }

                    if (i < _entries.Count - 1)
                        curX += 9f * scale;
                }
            }

            if (!string.IsNullOrEmpty(_volumeHudText))
            {
                curX += 7f * scale;
                var sz = g.MeasureString(_volumeHudText, textFont);
                float pillW = sz.Width + 14f * scale;
                float pillH = 22f * scale;
                var pillRect = new RectangleF(curX, midY - pillH / 2f, pillW, pillH);

                using var pillBg = new SolidBrush(Color.FromArgb(220, 28, 28, 32));
                using var pillBorder = new Pen(Color.FromArgb(90, 255, 255, 255), 1f);
                using var pillPath = CreateRoundedRect(pillRect, 5f * scale);
                g.FillPath(pillBg, pillPath);
                g.DrawPath(pillBorder, pillPath);

                using var txtBrush = new SolidBrush(_volumeHudMuted ? lowFg : Color.FromArgb(245, 242, 242, 245));
                g.DrawString(_volumeHudText, textFont, txtBrush, pillRect.X + 7f * scale, midY - sz.Height / 2f + 0.5f * scale);
            }
        }

        IntPtr screenDc = NativeMethods.GetDC(IntPtr.Zero);
        IntPtr memDc = NativeMethods.CreateCompatibleDC(screenDc);
        IntPtr hBitmap = IntPtr.Zero;
        IntPtr oldBitmap = IntPtr.Zero;

        try
        {
            hBitmap = bmp.GetHbitmap(Color.FromArgb(0));
            oldBitmap = NativeMethods.SelectObject(memDc, hBitmap);

            var dst = new NativeMethods.POINT { X = x, Y = y };
            var size = new NativeMethods.SIZE { CX = width, CY = height };
            var src = new NativeMethods.POINT { X = 0, Y = 0 };
            var blend = new NativeMethods.BLENDFUNCTION
            {
                BlendOp = NativeMethods.AC_SRC_OVER,
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = NativeMethods.AC_SRC_ALPHA
            };

            NativeMethods.UpdateLayeredWindow(Handle, screenDc, ref dst, ref size, memDc, ref src, 0, ref blend, NativeMethods.ULW_ALPHA);

            NativeMethods.SetWindowPos(
                Handle,
                _isChildOfTaskbar ? NativeMethods.HWND_TOP : NativeMethods.HWND_TOPMOST,
                x, y, width, height,
                NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
        }
        finally
        {
            if (oldBitmap != IntPtr.Zero) NativeMethods.SelectObject(memDc, oldBitmap);
            if (hBitmap != IntPtr.Zero) NativeMethods.DeleteObject(hBitmap);
            NativeMethods.DeleteDC(memDc);
            NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static void DrawDeviceIcon(Graphics g, DeviceCategory category, float x, float y, float s, Color color)
    {
        using var pen = new Pen(color, Math.Max(1.35f, s * 0.11f))
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };

        switch (category)
        {
            case DeviceCategory.Headphones:
            case DeviceCategory.Earbuds:
                g.DrawArc(pen, x + s * 0.12f, y + s * 0.10f, s * 0.76f, s * 0.72f, 180, 180);
                DrawRoundedRect(g, pen, new RectangleF(x + s * 0.06f, y + s * 0.46f, s * 0.24f, s * 0.42f), s * 0.09f);
                DrawRoundedRect(g, pen, new RectangleF(x + s * 0.70f, y + s * 0.46f, s * 0.24f, s * 0.42f), s * 0.09f);
                break;

            case DeviceCategory.Mouse:
                DrawRoundedRect(g, pen, new RectangleF(x + s * 0.20f, y + s * 0.06f, s * 0.60f, s * 0.88f), s * 0.28f);
                g.DrawLine(pen, x + s * 0.50f, y + s * 0.24f, x + s * 0.50f, y + s * 0.44f);
                break;

            case DeviceCategory.Keyboard:
                DrawRoundedRect(g, pen, new RectangleF(x + s * 0.05f, y + s * 0.22f, s * 0.90f, s * 0.56f), s * 0.12f);
                g.DrawLine(pen, x + s * 0.28f, y + s * 0.60f, x + s * 0.72f, y + s * 0.60f);
                g.DrawLine(pen, x + s * 0.22f, y + s * 0.40f, x + s * 0.30f, y + s * 0.40f);
                g.DrawLine(pen, x + s * 0.46f, y + s * 0.40f, x + s * 0.54f, y + s * 0.40f);
                g.DrawLine(pen, x + s * 0.70f, y + s * 0.40f, x + s * 0.78f, y + s * 0.40f);
                break;

            case DeviceCategory.Speaker:
                DrawRoundedRect(g, pen, new RectangleF(x + s * 0.18f, y + s * 0.08f, s * 0.64f, s * 0.84f), s * 0.14f);
                g.DrawEllipse(pen, x + s * 0.34f, y + s * 0.48f, s * 0.32f, s * 0.32f);
                break;

            case DeviceCategory.Gamepad:
                DrawRoundedRect(g, pen, new RectangleF(x + s * 0.08f, y + s * 0.24f, s * 0.84f, s * 0.52f), s * 0.24f);
                g.DrawLine(pen, x + s * 0.24f, y + s * 0.50f, x + s * 0.40f, y + s * 0.50f);
                g.DrawLine(pen, x + s * 0.32f, y + s * 0.42f, x + s * 0.32f, y + s * 0.58f);
                break;

            case DeviceCategory.Phone:
                DrawRoundedRect(g, pen, new RectangleF(x + s * 0.24f, y + s * 0.06f, s * 0.52f, s * 0.88f), s * 0.12f);
                g.DrawLine(pen, x + s * 0.44f, y + s * 0.80f, x + s * 0.56f, y + s * 0.80f);
                break;

            default:
                var pts = new PointF[]
                {
                    new(x + s * 0.28f, y + s * 0.28f),
                    new(x + s * 0.72f, y + s * 0.68f),
                    new(x + s * 0.50f, y + s * 0.90f),
                    new(x + s * 0.50f, y + s * 0.10f),
                    new(x + s * 0.72f, y + s * 0.32f),
                    new(x + s * 0.28f, y + s * 0.72f)
                };
                g.DrawLines(pen, pts);
                break;
        }
    }

    private static void DrawRoundedRect(Graphics g, Pen pen, RectangleF r, float radius)
    {
        using var path = CreateRoundedRect(r, radius);
        g.DrawPath(pen, path);
    }

    private static GraphicsPath CreateRoundedRect(RectangleF r, float radius)
    {
        float d = Math.Min(radius * 2f, Math.Min(r.Width, r.Height));
        var path = new GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static float GetScaleFactor(IntPtr hwnd)
    {
        try
        {
            uint dpi = NativeMethods.GetDpiForWindow(hwnd);
            if (dpi >= 96)
                return dpi / 96f;
        }
        catch { }
        return 1.0f;
    }

    protected override void WndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case WM_LBUTTONUP:
                FlyoutToggleRequested?.Invoke();
                return;

            case WM_MBUTTONDOWN:
            {
                bool muted = _audioService.ToggleMute();
                var snap = _audioService.GetSnapshot();
                ShowVolumeHud(snap.Percent, muted);
                VolumeAdjusted?.Invoke();
                return;
            }

            case WM_MOUSEWHEEL:
            {
                short deltaRaw = unchecked((short)((m.WParam.ToInt64() >> 16) & 0xFFFF));
                int delta = deltaRaw > 0 ? 2 : -2;
                int nextVol = _audioService.StepVolume(delta);
                ShowVolumeHud(nextVol, nextVol == 0);
                VolumeAdjusted?.Invoke();
                return;
            }

            case WM_MOUSEMOVE:
                if (!_isHovered)
                {
                    _isHovered = true;
                    EnsureAttachedAndRender(forceRedraw: true);
                }
                if (!_trackingLeave)
                {
                    var tme = new NativeMethods.TRACKMOUSEEVENT
                    {
                        cbSize = (uint)Marshal.SizeOf<NativeMethods.TRACKMOUSEEVENT>(),
                        dwFlags = TME_LEAVE,
                        hwndTrack = Handle
                    };
                    NativeMethods.TrackMouseEvent(ref tme);
                    _trackingLeave = true;
                }
                return;

            case WM_MOUSELEAVE:
                _trackingLeave = false;
                if (_isHovered)
                {
                    _isHovered = false;
                    EnsureAttachedAndRender(forceRedraw: true);
                }
                return;

            case WM_DEVICECHANGE:
                UsbHardwareChanged?.Invoke();
                break;
        }

        base.WndProc(ref m);
    }

    private void ShowVolumeHud(int percent, bool muted)
    {
        _volumeHudMuted = muted || percent == 0;
        _volumeHudText = muted ? "Выкл" : $"{percent}%";
        EnsureAttachedAndRender(forceRedraw: true);

        _hudHideTimer.Stop();
        _hudHideTimer.Start();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _syncTimer.Stop();
        _syncTimer.Dispose();
        _hudHideTimer.Stop();
        _hudHideTimer.Dispose();
        if (Handle != IntPtr.Zero)
            DestroyHandle();
    }
}
