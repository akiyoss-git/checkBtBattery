using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;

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
    private bool _disposed;

    /// <summary>Что-то изменилось — трею стоит перечитать состояние.</summary>
    public event Action? Changed;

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

        // Уведомление используем только как триггер обновления: отображаемый заряд
        // берём из кэша Windows (он совпадает с индикатором устройства). Сырое
        // значение характеристики 0x2A19 у части устройств «залипает» и врёт.
        characteristic.ValueChanged += (_, _) => Raise();
        lock (_gate) _batterySubscribed.Add(addr);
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
                _batterySubscribed.Remove(addr); // при переподключении переподпишемся заново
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
