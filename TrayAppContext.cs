using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace BtBatteryTray;

public sealed class TrayAppContext : ApplicationContext
{
    // Опрос — только страховка: основные обновления приходят из BtEventMonitor.
    private const int PollIntervalMs = 5 * 60 * 1000;
    private const int LowThreshold = 15;   // уведомить, когда заряд опустился сюда
    private const int ResetThreshold = 25; // сбросить "уже уведомляли" после зарядки выше этого
    private const int DebounceMs = 400;    // склеить пачку событий в одно обновление

    private const string AppName = "BtBatteryTray";
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    private readonly NotifyIcon _icon;
    private readonly System.Windows.Forms.Timer _timer;
    private readonly System.Windows.Forms.Timer _debounce;
    private readonly ToolStripMenuItem _autostartItem;
    private readonly HashSet<string> _lowNotified = [];
    private readonly BtEventMonitor _monitor = new();
    // Скрытый контрол только ради маршалинга событий WinRT в UI-поток.
    private readonly Control _marshal = new();

    // Определение зарядки по тренду: заряд растёт → заряжается.
    private readonly Dictionary<string, int> _prevBattery = [];
    private readonly HashSet<string> _charging = [];

    private List<BtDevice> _devices = [];

    public TrayAppContext()
    {
        var menu = new ContextMenuStrip();
        _autostartItem = new ToolStripMenuItem("Запускать при входе в Windows", null, OnToggleAutostart)
        {
            Checked = IsAutostartEnabled(),
        };

        _icon = new NotifyIcon
        {
            Visible = true,
            ContextMenuStrip = menu,
            Text = "Заряд Bluetooth-устройств",
        };
        _icon.DoubleClick += (_, _) => { Refresh(); ShowSummaryBalloon(); };
        menu.Opening += (_, _) => RebuildMenu();

        _timer = new System.Windows.Forms.Timer { Interval = PollIntervalMs };
        _timer.Tick += (_, _) => Refresh();
        _timer.Start();

        // Debounce: события BT прилетают пачкой, обновляемся один раз.
        _debounce = new System.Windows.Forms.Timer { Interval = DebounceMs };
        _debounce.Tick += (_, _) => { _debounce.Stop(); Refresh(); };

        // Событие может прийти из фонового потока WinRT — маршалим в UI-поток
        // через handle скрытого контрола (создаём его сейчас, на UI-потоке).
        _ = _marshal.Handle;
        _monitor.Changed += () =>
        {
            try { _marshal.BeginInvoke(() => { _debounce.Stop(); _debounce.Start(); }); }
            catch { /* контрол уже уничтожен при выходе */ }
        };

        Refresh();
    }

    private void Refresh()
    {
        try
        {
            _devices = BatteryReader.Read();
        }
        catch
        {
            // Ошибка чтения не должна валить трей — покажем прошлое состояние
            return;
        }

        // Для BLE-устройств предпочитаем живое значение из GATT: кэш Windows
        // обновляется лениво и может сильно отставать от реального заряда.
        _devices = _devices
            .Select(d => _monitor.TryGetLiveBattery(d.Address, out var live) && live != d.Battery
                ? d with { Battery = live }
                : d)
            .ToList();

        UpdateCharging();
        _monitor.Track(_devices.Select(d => (d.Address, d.IsLe, d.IsClassic)));
        UpdateIcon();
        CheckLowBattery();
    }

    // Обновляет множество заряжающихся устройств, сравнивая с прошлым замером,
    // и уведомляет о полной зарядке.
    private void UpdateCharging()
    {
        foreach (var d in _devices)
        {
            if (!d.Connected)
            {
                _charging.Remove(d.Address);
                _prevBattery.Remove(d.Address);
                continue;
            }

            if (_prevBattery.TryGetValue(d.Address, out var prev))
            {
                if (d.Battery > prev) _charging.Add(d.Address);
                else if (d.Battery < prev) _charging.Remove(d.Address);
            }

            if (d.Battery >= 100)
            {
                if (_charging.Remove(d.Address))
                    _icon.ShowBalloonTip(5000, "Заряжено",
                        $"{d.Name}: 100%", ToolTipIcon.Info);
            }

            _prevBattery[d.Address] = d.Battery;
        }
    }

    private bool IsCharging(BtDevice d) => _charging.Contains(d.Address);

    // Иконка и уведомления учитывают только реально подключённые устройства —
    // закэшированный Windows заряд отключённой периферии игнорируем.
    private List<BtDevice> Connected => _devices.Where(d => d.Connected).ToList();

    private void UpdateIcon()
    {
        var connected = Connected;
        // Показываем самый разряженный из подключённых; молния — если он заряжается.
        var lowest = connected.Count > 0 ? connected.MinBy(d => d.Battery) : null;

        var oldIcon = _icon.Icon;
        _icon.Icon = DrawIcon(lowest?.Battery, lowest is not null && IsCharging(lowest));
        if (oldIcon is not null)
        {
            var handle = oldIcon.Handle;
            oldIcon.Dispose();
            DestroyIcon(handle);
        }

        // Лимит NotifyIcon.Text — 127 символов
        var text = connected.Count == 0
            ? "Нет подключённых устройств с батареей"
            : string.Join("\n", connected.Select(d => $"{Truncate(d.Name, 30)}: {d.Battery}%{(IsCharging(d) ? " ⚡" : "")}"));
        _icon.Text = Truncate(text, 127);
    }

    private void CheckLowBattery()
    {
        foreach (var d in Connected)
        {
            if (d.Battery <= LowThreshold && _lowNotified.Add(d.Address))
            {
                _icon.ShowBalloonTip(10000, "Батарея садится",
                    $"{d.Name}: осталось {d.Battery}%", ToolTipIcon.Warning);
            }
            else if (d.Battery >= ResetThreshold)
            {
                _lowNotified.Remove(d.Address);
            }
        }
    }

    private void ShowSummaryBalloon()
    {
        var text = _devices.Count == 0
            ? "Устройства с данными о заряде не найдены"
            : string.Join("\n", _devices.Select(d =>
                d.Connected
                    ? $"{d.Name}: {d.Battery}%{(IsCharging(d) ? " ⚡ заряжается" : "")}"
                    : $"{d.Name}: отключено"));
        _icon.ShowBalloonTip(5000, "Заряд устройств", text, ToolTipIcon.Info);
    }

    private void RebuildMenu()
    {
        var menu = _icon.ContextMenuStrip!;
        menu.Items.Clear();

        if (_devices.Count == 0)
        {
            menu.Items.Add(new ToolStripMenuItem("Нет устройств с данными о заряде") { Enabled = false });
        }
        else
        {
            foreach (var d in _devices)
            {
                var label = d.Connected
                    ? $"{d.Name} — {d.Battery}%{(IsCharging(d) ? " ⚡" : "")}"
                    : $"{d.Name} — отключено (было {d.Battery}%)";
                menu.Items.Add(new ToolStripMenuItem(label) { Enabled = false });
            }
        }

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Обновить", null, (_, _) => Refresh()));
        menu.Items.Add(_autostartItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Выход", null, (_, _) => ExitApp()));
    }

    // --- Автозапуск ---

    private static bool IsAutostartEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
        return key?.GetValue(AppName) is not null;
    }

    private void OnToggleAutostart(object? sender, EventArgs e)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath);
        if (_autostartItem.Checked)
        {
            key.DeleteValue(AppName, throwOnMissingValue: false);
            _autostartItem.Checked = false;
        }
        else if (Environment.ProcessPath is { } exe)
        {
            key.SetValue(AppName, $"\"{exe}\"");
            _autostartItem.Checked = true;
        }
    }

    // --- Иконка ---

    private static Icon DrawIcon(int? level, bool charging)
    {
        var color = level switch
        {
            null => Color.FromArgb(120, 120, 120),
            <= LowThreshold => Color.FromArgb(220, 53, 53),
            <= 40 => Color.FromArgb(235, 150, 30),
            _ => Color.FromArgb(45, 160, 70),
        };

        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

            using var back = new SolidBrush(color);
            using var path = RoundedRect(new Rectangle(0, 0, 31, 31), 8);
            g.FillPath(back, path);

            var text = level?.ToString() ?? "–";
            // 100% не влезает — рисуем "F" (full)
            if (level >= 100) text = "F";
            using var font = new Font("Segoe UI", text.Length > 1 ? 15f : 18f, FontStyle.Bold, GraphicsUnit.Pixel);
            var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString(text, font, Brushes.White, new RectangleF(0, 1, 32, 31), fmt);

            if (charging)
                DrawBolt(g);
        }

        return Icon.FromHandle(bmp.GetHicon());
    }

    // Жёлтая молния в правом нижнем углу с тёмной окантовкой для контраста.
    private static void DrawBolt(Graphics g)
    {
        PointF[] bolt =
        [
            new(21, 15), new(26, 15), new(23, 21),
            new(28, 21), new(19, 32), new(22, 24),
            new(18, 24),
        ];
        using var pen = new Pen(Color.FromArgb(30, 30, 30), 2.4f) { LineJoin = LineJoin.Round };
        using var fill = new SolidBrush(Color.FromArgb(255, 214, 0));
        g.DrawPolygon(pen, bolt);
        g.FillPolygon(fill, bolt);
    }

    private static GraphicsPath RoundedRect(Rectangle r, int radius)
    {
        var path = new GraphicsPath();
        int d = radius * 2;
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..(max - 1)] + "…";

    private void ExitApp()
    {
        _timer.Stop();
        _debounce.Stop();
        _monitor.Dispose();
        _marshal.Dispose();
        _icon.Visible = false;
        _icon.Dispose();
        Application.Exit();
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);
}
