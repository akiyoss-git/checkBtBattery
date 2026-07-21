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
            foreach (var d in BatteryReader.Read())
                Console.WriteLine($"{d.Address}  {d.Battery,3}%  {(d.Connected ? "online " : "offline")}  {d.UpdatedAt:yyyy-MM-dd HH:mm:ss}  {d.Name}");
            return;
        }

        using var mutex = new Mutex(true, "BtBatteryTray_SingleInstance", out bool isFirst);
        if (!isFirst)
            return;

        ApplicationConfiguration.Initialize();
        Application.Run(new TrayAppContext());
    }
}
