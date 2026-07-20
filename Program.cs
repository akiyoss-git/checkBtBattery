namespace BtBatteryTray;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        // Диагностический режим: печатает найденные устройства и выходит.
        // Запуск: BtBatteryTray.exe --dump | Out-String
        if (args.Contains("--dump"))
        {
            var devices = BatteryReader.Read();

            // Подтягиваем живой заряд из GATT (как это делает трей), даём пару
            // секунд на подписку/чтение.
            using var monitor = new BtEventMonitor();
            monitor.Track(devices.Select(d => (d.Address, d.IsLe, d.IsClassic)));
            Thread.Sleep(2500);

            foreach (var d in devices)
            {
                var live = monitor.TryGetLiveBattery(d.Address, out var p) ? $" (GATT: {p}%)" : "";
                Console.WriteLine($"{d.Address}  {d.Battery,3}%{live}  {(d.Connected ? "online " : "offline")}  {d.UpdatedAt:yyyy-MM-dd HH:mm:ss}  {d.Name}");
            }
            return;
        }

        using var mutex = new Mutex(true, "BtBatteryTray_SingleInstance", out bool isFirst);
        if (!isFirst)
            return;

        ApplicationConfiguration.Initialize();
        Application.Run(new TrayAppContext());
    }
}
