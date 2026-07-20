using Windows.Devices.Bluetooth;

namespace BtBatteryTray;

/// <summary>
/// Проверяет, подключено ли BT-устройство прямо сейчас, через WinRT.
/// Нужно, чтобы не показывать закэшированный Windows заряд для устройства,
/// которое отключили или увели на другой канал (2.4 ГГц / USB).
/// </summary>
internal static class ConnectionChecker
{
    public static bool IsConnected(string address12Hex, bool isLe, bool isClassic)
    {
        if (!ulong.TryParse(address12Hex, System.Globalization.NumberStyles.HexNumber, null, out var addr))
            return true; // адрес не распарсили — не прячем устройство

        try
        {
            // Устройство может быть заявлено и как LE, и как classic — достаточно
            // одного канала в состоянии Connected.
            if (isLe && QueryLe(addr))
                return true;
            if (isClassic && QueryClassic(addr))
                return true;
            // Если оба флага сняты (нестандартный enumerator) — не прячем.
            return !isLe && !isClassic;
        }
        catch
        {
            return true; // WinRT недоступен — деградируем к «показываем как есть»
        }
    }

    private static bool QueryLe(ulong addr)
    {
        using var dev = Await(BluetoothLEDevice.FromBluetoothAddressAsync(addr).AsTask());
        return dev is not null && dev.ConnectionStatus == BluetoothConnectionStatus.Connected;
    }

    private static bool QueryClassic(ulong addr)
    {
        using var dev = Await(BluetoothDevice.FromBluetoothAddressAsync(addr).AsTask());
        return dev is not null && dev.ConnectionStatus == BluetoothConnectionStatus.Connected;
    }

    private static T? Await<T>(Task<T> task) where T : class
    {
        // WinRT-вызовы обычно мгновенны для уже спаренных устройств, но подстрахуемся.
        return task.Wait(TimeSpan.FromSeconds(3)) ? task.Result : null;
    }
}
