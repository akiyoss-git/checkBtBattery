using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Storage.Streams;

namespace BtBatteryTray;

/// <summary>
/// Держит живые WinRT-объекты BT-устройств и поднимает <see cref="Changed"/>,
/// когда меняется статус подключения или приходит GATT-уведомление о заряде.
/// Это убирает лаг опроса: иконка и алерты реагируют мгновенно, а периодический
/// таймер в трее остаётся только как страховка.
/// </summary>
internal sealed class BtEventMonitor : IDisposable
{
    private static readonly Guid BatteryServiceUuid = new("0000180f-0000-1000-8000-00805f9b34fb");
    private static readonly Guid BatteryLevelUuid = new("00002a19-0000-1000-8000-00805f9b34fb");

    private readonly object _gate = new();
    private readonly Dictionary<ulong, BluetoothLEDevice> _le = new();
    private readonly Dictionary<ulong, BluetoothDevice> _classic = new();
    private readonly HashSet<ulong> _batterySubscribed = new();
    // Живой заряд, прочитанный прямо из GATT (в обход ленивого кэша Windows).
    private readonly Dictionary<ulong, int> _liveBattery = new();
    private bool _disposed;

    /// <summary>Что-то изменилось — трею стоит перечитать состояние.</summary>
    public event Action? Changed;

    /// <summary>
    /// Свежий заряд из GATT для адреса (12 hex), если BLE-устройство его отдавало.
    /// Точнее и актуальнее, чем кэш Windows.
    /// </summary>
    public bool TryGetLiveBattery(string address12Hex, out int percent)
    {
        percent = 0;
        if (!ulong.TryParse(address12Hex, System.Globalization.NumberStyles.HexNumber, null, out var addr))
            return false;
        lock (_gate) return _liveBattery.TryGetValue(addr, out percent);
    }

    /// <summary>
    /// Синхронизирует набор отслеживаемых устройств с текущим списком.
    /// Вызывается после каждого чтения; новые адреса подписываются, зачищать
    /// старые не обязательно — их немного и они живут до выхода.
    /// </summary>
    public void Track(IEnumerable<(string Address, bool IsLe, bool IsClassic)> devices)
    {
        foreach (var d in devices)
        {
            if (!ulong.TryParse(d.Address, System.Globalization.NumberStyles.HexNumber, null, out var addr))
                continue;
            if (d.IsLe) _ = TrackLeAsync(addr);
            if (d.IsClassic) _ = TrackClassicAsync(addr);
        }
    }

    private async Task TrackLeAsync(ulong addr)
    {
        lock (_gate) { if (_disposed || _le.ContainsKey(addr)) { /* уже есть */ } }
        try
        {
            bool needDevice;
            lock (_gate) needDevice = !_le.ContainsKey(addr);

            BluetoothLEDevice? dev;
            if (needDevice)
            {
                dev = await BluetoothLEDevice.FromBluetoothAddressAsync(addr);
                if (dev is null) return;
                lock (_gate)
                {
                    if (_disposed) { dev.Dispose(); return; }
                    if (_le.ContainsKey(addr)) { dev.Dispose(); dev = _le[addr]; }
                    else { _le[addr] = dev; dev.ConnectionStatusChanged += OnStatusChanged; }
                }
            }
            else
            {
                lock (_gate) dev = _le[addr];
            }

            await TrySubscribeBatteryAsync(addr, dev!);
        }
        catch { /* устройство недоступно — повторим на следующем опросе */ }
    }

    private async Task TrySubscribeBatteryAsync(ulong addr, BluetoothLEDevice dev)
    {
        lock (_gate) { if (_batterySubscribed.Contains(addr)) return; }
        if (dev.ConnectionStatus != BluetoothConnectionStatus.Connected) return;

        var svc = await dev.GetGattServicesForUuidAsync(BatteryServiceUuid);
        var service = svc.Services.FirstOrDefault();
        if (service is null) return;

        var chr = await service.GetCharacteristicsForUuidAsync(BatteryLevelUuid);
        var characteristic = chr.Characteristics.FirstOrDefault();
        if (characteristic is null) return;
        if (!characteristic.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Notify)) return;

        var status = await characteristic.WriteClientCharacteristicConfigurationDescriptorAsync(
            GattClientCharacteristicConfigurationDescriptorValue.Notify);
        if (status != GattCommunicationStatus.Success) return;

        characteristic.ValueChanged += (_, e) =>
        {
            if (TryReadPercent(e.CharacteristicValue, out var pct))
                StoreLive(addr, pct);
            Raise();
        };
        lock (_gate) _batterySubscribed.Add(addr);

        // Сразу прочитаем текущее значение, не дожидаясь первого уведомления.
        var read = await characteristic.ReadValueAsync(BluetoothCacheMode.Uncached);
        if (read.Status == GattCommunicationStatus.Success && TryReadPercent(read.Value, out var now))
        {
            StoreLive(addr, now);
            Raise();
        }
    }

    private void StoreLive(ulong addr, int percent)
    {
        lock (_gate) _liveBattery[addr] = percent;
    }

    private static bool TryReadPercent(IBuffer buffer, out int percent)
    {
        percent = 0;
        if (buffer is null || buffer.Length == 0) return false;
        var reader = DataReader.FromBuffer(buffer);
        percent = reader.ReadByte(); // Battery Level (0x2A19) — один байт 0..100
        return percent is >= 0 and <= 100;
    }

    private async Task TrackClassicAsync(ulong addr)
    {
        try
        {
            lock (_gate) { if (_disposed || _classic.ContainsKey(addr)) return; }
            var dev = await BluetoothDevice.FromBluetoothAddressAsync(addr);
            if (dev is null) return;
            lock (_gate)
            {
                if (_disposed) { dev.Dispose(); return; }
                if (_classic.ContainsKey(addr)) { dev.Dispose(); return; }
                _classic[addr] = dev;
                dev.ConnectionStatusChanged += OnStatusChanged;
            }
        }
        catch { }
    }

    private void OnStatusChanged(BluetoothLEDevice sender, object args)
    {
        if (sender.ConnectionStatus == BluetoothConnectionStatus.Disconnected)
        {
            var addr = sender.BluetoothAddress;
            lock (_gate)
            {
                _batterySubscribed.Remove(addr); // при переподключении переподпишемся и перечитаем
                _liveBattery.Remove(addr);        // старое значение больше не актуально
            }
        }
        Raise();
    }

    private void OnStatusChanged(BluetoothDevice sender, object args) => Raise();

    private void Raise()
    {
        Action? handler;
        lock (_gate) { if (_disposed) return; handler = Changed; }
        handler?.Invoke();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var d in _le.Values) { try { d.Dispose(); } catch { } }
            foreach (var d in _classic.Values) { try { d.Dispose(); } catch { } }
            _le.Clear();
            _classic.Clear();
        }
    }
}
