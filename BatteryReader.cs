using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace BtBatteryTray;

/// <summary>
/// Одно Bluetooth-устройство с известным уровнем заряда.
/// Connected — реально ли устройство подключено сейчас (а не показывает
/// закэшированный Windows заряд после отключения / перехода на другой канал).
/// </summary>
public sealed record BtDevice(
    string Address, string Name, int Battery, DateTime? UpdatedAt, bool Connected,
    bool IsLe, bool IsClassic);

/// <summary>
/// Читает уровень заряда Bluetooth-периферии из кэша Windows
/// (DEVPKEY_Bluetooth_Battery) через CfgMgr32, без WinRT.
/// Свойство заполняется системой: для BLE — из GATT Battery Service (0x180F),
/// для классических устройств — из Hands-Free профиля.
/// </summary>
public static partial class BatteryReader
{
    // DEVPKEY_Bluetooth_Battery: {104EA319-6EE2-4701-BD47-8DDBF425BBE5}, pid 2 (BYTE, проценты)
    private static readonly Guid BluetoothPropsGuid = new("104EA319-6EE2-4701-BD47-8DDBF425BBE5");
    private static DEVPROPKEY KeyBattery = new() { fmtid = BluetoothPropsGuid, pid = 2 };
    // pid 7 — FILETIME последнего обновления заряда
    private static DEVPROPKEY KeyBatteryUpdated = new() { fmtid = BluetoothPropsGuid, pid = 7 };
    private static DEVPROPKEY KeyFriendlyName = new() { fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), pid = 14 };

    private static readonly string[] Enumerators = ["BTHENUM", "BTHLE"];

    public static List<BtDevice> Read()
    {
        // Адрес BT-устройства -> накопленные сведения со всех его devnode'ов
        var byAddress = new Dictionary<string, Acc>(StringComparer.OrdinalIgnoreCase);

        foreach (var enumerator in Enumerators)
        {
            foreach (var instanceId in GetDeviceIds(enumerator))
            {
                var address = ExtractAddress(instanceId);
                if (address is null)
                    continue;

                if (CM_Locate_DevNodeW(out uint devInst, instanceId, 0) != 0)
                    continue;

                if (!byAddress.TryGetValue(address, out var acc))
                    byAddress[address] = acc = new Acc();

                if (enumerator == "BTHLE")
                    acc.IsLe = true;
                else
                    acc.IsClassic = true;

                // Корневой devnode (BTHENUM\DEV_x / BTHLE\DEV_x) носит чистое имя устройства
                var name = ReadString(devInst, ref KeyFriendlyName);
                if (name is not null)
                {
                    if (instanceId.StartsWith(enumerator + @"\DEV_", StringComparison.OrdinalIgnoreCase))
                        acc.RootName = name;
                    else
                        acc.FallbackName ??= name;
                }

                var battery = ReadByte(devInst, ref KeyBattery);
                if (battery is not null)
                {
                    var updated = ReadFileTime(devInst, ref KeyBatteryUpdated);
                    // Один физический девайс может отдавать заряд на нескольких
                    // сервисных devnode'ах — берём самое свежее показание
                    if (acc.Battery is null || (updated ?? DateTime.MinValue) >= (acc.Updated ?? DateTime.MinValue))
                    {
                        acc.Battery = battery;
                        acc.Updated = updated;
                    }
                }
            }
        }

        return byAddress
            .Where(kv => kv.Value.Battery is not null)
            .Select(kv => new BtDevice(
                kv.Key,
                kv.Value.RootName ?? CleanupName(kv.Value.FallbackName) ?? kv.Key,
                kv.Value.Battery!.Value,
                kv.Value.Updated,
                ConnectionChecker.IsConnected(kv.Key, kv.Value.IsLe, kv.Value.IsClassic),
                kv.Value.IsLe,
                kv.Value.IsClassic))
            .OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private sealed class Acc
    {
        public string? RootName;
        public string? FallbackName;
        public int? Battery;
        public DateTime? Updated;
        public bool IsLe;
        public bool IsClassic;
    }

    [GeneratedRegex(@"(?:DEV_|&)([0-9A-F]{12})(?:_C|\\|$)", RegexOptions.IgnoreCase)]
    private static partial Regex AddressRegex();

    private static string? ExtractAddress(string instanceId)
    {
        var m = AddressRegex().Match(instanceId);
        return m.Success ? m.Groups[1].Value.ToUpperInvariant() : null;
    }

    private static string? CleanupName(string? name)
    {
        if (name is null) return null;
        name = Regex.Replace(name, @"^Транспорт AVRCP\s+", "", RegexOptions.IgnoreCase);
        name = Regex.Replace(name, @"\s+Hands-Free AG$", "", RegexOptions.IgnoreCase);
        return name;
    }

    // --- CfgMgr32 ---

    private const uint CM_GETIDLIST_FILTER_ENUMERATOR = 0x1;
    private const uint CM_GETIDLIST_FILTER_PRESENT = 0x100;

    private const uint DEVPROP_TYPE_BYTE = 0x03;
    private const uint DEVPROP_TYPE_UINT32 = 0x08;
    private const uint DEVPROP_TYPE_FILETIME = 0x10;
    private const uint DEVPROP_TYPE_STRING = 0x12;

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVPROPKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    private static IEnumerable<string> GetDeviceIds(string enumerator)
    {
        const uint flags = CM_GETIDLIST_FILTER_ENUMERATOR | CM_GETIDLIST_FILTER_PRESENT;
        if (CM_Get_Device_ID_List_SizeW(out uint size, enumerator, flags) != 0 || size <= 1)
            return [];

        var buffer = new char[size];
        if (CM_Get_Device_ID_ListW(enumerator, buffer, size, flags) != 0)
            return [];

        return new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    private static byte[]? ReadRaw(uint devInst, ref DEVPROPKEY key, out uint propType)
    {
        uint size = 0;
        propType = 0;
        CM_Get_DevNode_PropertyW(devInst, ref key, out propType, null, ref size, 0);
        if (size == 0)
            return null;

        var buffer = new byte[size];
        return CM_Get_DevNode_PropertyW(devInst, ref key, out propType, buffer, ref size, 0) == 0
            ? buffer
            : null;
    }

    private static int? ReadByte(uint devInst, ref DEVPROPKEY key)
    {
        var data = ReadRaw(devInst, ref key, out uint type);
        return data switch
        {
            null => null,
            _ when type == DEVPROP_TYPE_BYTE && data.Length >= 1 => data[0],
            _ when type == DEVPROP_TYPE_UINT32 && data.Length >= 4 => (int)BitConverter.ToUInt32(data),
            _ => null,
        };
    }

    private static DateTime? ReadFileTime(uint devInst, ref DEVPROPKEY key)
    {
        var data = ReadRaw(devInst, ref key, out uint type);
        if (data is null || type != DEVPROP_TYPE_FILETIME || data.Length < 8)
            return null;
        try
        {
            return DateTime.FromFileTime(BitConverter.ToInt64(data));
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static string? ReadString(uint devInst, ref DEVPROPKEY key)
    {
        var data = ReadRaw(devInst, ref key, out uint type);
        if (data is null || type != DEVPROP_TYPE_STRING)
            return null;
        return System.Text.Encoding.Unicode.GetString(data).TrimEnd('\0');
    }

    [LibraryImport("CfgMgr32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CM_Get_Device_ID_List_SizeW(out uint size, string filter, uint flags);

    [LibraryImport("CfgMgr32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CM_Get_Device_ID_ListW(string filter, [Out] char[] buffer, uint bufferLen, uint flags);

    [LibraryImport("CfgMgr32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CM_Locate_DevNodeW(out uint devInst, string deviceId, uint flags);

    [LibraryImport("CfgMgr32.dll")]
    private static partial int CM_Get_DevNode_PropertyW(
        uint devInst, ref DEVPROPKEY propKey, out uint propType,
        [Out] byte[]? buffer, ref uint bufferSize, uint flags);
}
