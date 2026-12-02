using System.Text.Json;
using HuperPOP.Win32.Ipc;

namespace HuperPOP.App;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        var options = StartupOptions.Parse(args);
        if (options.IsCtlMode)
        {
            return RunCtlAsync(options).GetAwaiter().GetResult();
        }

        Mutex? singleInstance = null;
        if (string.IsNullOrWhiteSpace(options.SandboxPrefix))
        {
            singleInstance = new Mutex(true, "Local\\HuperPOP.SingleInstance", out bool createdNew);
            if (!createdNew)
            {
                singleInstance.Dispose();
                return 0;
            }
        }

        try
        {
            var app = new App(options);
            app.InitializeComponent();
            return app.Run();
        }
        finally
        {
            singleInstance?.ReleaseMutex();
            singleInstance?.Dispose();
        }
    }

    private static async Task<int> RunCtlAsync(StartupOptions options)
    {
        string cmd = string.Join(' ', options.CtlArgs);
        if (string.IsNullOrWhiteSpace(cmd))
        {
            Console.WriteLine("""{"ok":false,"message":"Usage: HuperPOP.exe ctl <status|workspaces|clients|dispatch ...>"}""");
            return 1;
        }

        try
        {
            string response = await NamedPipeIpcClient.SendCommandAsync(options.PipeName, cmd);
            Console.WriteLine(response);
            using var doc = JsonDocument.Parse(response);
            bool ok = doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.GetBoolean();
            return ok ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { ok = false, message = ex.Message }));
            return 1;
        }
    }
}
