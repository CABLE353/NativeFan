namespace NativeFan;

internal static class Program
{
    private static FanEngine? _engine;

    [STAThread]
    private static void Main(string[] args)
    {
        using var mutex = new Mutex(true, @"Global\NativeFan_SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            MessageBox.Show("NativeFan is already running (check the system tray).", "NativeFan",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        ApplicationConfiguration.Initialize();

        Application.ThreadException += (_, e) =>
        {
            _engine?.RestoreAllDefaults();
            MessageBox.Show($"Unexpected error (BIOS fan control restored):\n\n{e.Exception.Message}",
                "NativeFan Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, _) => _engine?.RestoreAllDefaults();

        bool startMin = args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));

        try
        {
            _engine = new FanEngine();
            _engine.Initialize();
            Application.Run(new MainForm(_engine, startMin));
        }
        catch (Exception ex)
        {
            _engine?.RestoreAllDefaults();
            MessageBox.Show($"Failed to start NativeFan:\n\n{ex.Message}",
                "NativeFan Startup Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}