using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Interop;
using HuperPOP.Core.Config;
using HuperPOP.Core.Primitives;
using HuperPOP.Win32.Ipc;
using HuperPOP.Win32.Positioning;
using Xunit;

namespace HuperPOP.Tests.E2E;

public sealed class LiveSandboxE2ETests
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowW(string? lpClassName, string? lpWindowName);

    private sealed class SandboxWindowHost : IDisposable
    {
        private readonly Thread _uiThread;
        private readonly ManualResetEventSlim _ready = new(false);
        private Application? _app;
        private readonly List<Window> _windows = [];

        public List<nint> Hwnds { get; } = [];

        public SandboxWindowHost(params string[] titles)
        {
            _uiThread = new Thread(() =>
            {
                _app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                foreach (string t in titles)
                {
                    CreateWindowOnUi(t);
                }
                _ready.Set();
                System.Windows.Threading.Dispatcher.Run();
            });
            _uiThread.SetApartmentState(ApartmentState.STA);
            _uiThread.IsBackground = true;
            _uiThread.Start();
            _ready.Wait(TimeSpan.FromSeconds(10));
        }

        public nint AddWindow(string title) => _app!.Dispatcher.Invoke(() => CreateWindowOnUi(title));

        private nint CreateWindowOnUi(string title)
        {
            var win = new Window
            {
                Title = title,
                Width = 600,
                Height = 400,
                Left = 80,
                Top = 80,
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                ShowActivated = false
            };
            win.Show();
            nint hwnd = new WindowInteropHelper(win).Handle;
            Hwnds.Add(hwnd);
            _windows.Add(win);
            return hwnd;
        }

        public void Dispose()
        {
            try
            {
                _app?.Dispatcher.Invoke(() =>
                {
                    foreach (var w in _windows) w.Close();
                    System.Windows.Threading.Dispatcher.ExitAllFrames();
                });
            }
            catch
            {
            }
            _uiThread.Join(2000);
        }
    }

    [Fact]
    public async Task EndToEnd_Spring_SingleFullStretch_ZeroGapTwoUp_MenuUia_AndRescue()
    {
        string appExe = FindBuiltExe();
        string tempRoot = Path.Combine(Path.GetTempPath(), $"HuperPOP_E2E_{Guid.NewGuid():N}");
        string appData = Path.Combine(tempRoot, "AppData");
        string localAppData = Path.Combine(tempRoot, "LocalAppData");
        string configPath = Path.Combine(tempRoot, "config.json");
        Directory.CreateDirectory(appData);
        Directory.CreateDirectory(localAppData);

        // Seed a legacy v1 config.json (no configVersion, gapsIn=10, gapsOut=12) to verify automatic v2 migration!
        await File.WriteAllTextAsync(configPath, """{"gapsIn":10,"gapsOut":12,"animationMode":"Spring","enableActiveWindowBorder":true,"sandboxTitlePrefix":"HUPERPOP_E2E_"}""");

        string pipeName = $"HuperPOP.E2E.{Guid.NewGuid():N}";
        using var host = new SandboxWindowHost("HUPERPOP_E2E_Alpha");

        var psi = new ProcessStartInfo(appExe)
        {
            Arguments = $"--pipe {pipeName} --sandbox-prefix HUPERPOP_E2E_ --no-global-hooks --config \"{configPath}\"",
            UseShellExecute = false
        };
        psi.Environment["APPDATA"] = appData;
        psi.Environment["LOCALAPPDATA"] = localAppData;

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start HuperPOP.exe");

        try
        {
            string statusJson = await SendWithRetryAsync(pipeName, "status");
            using (var statusDoc = JsonDocument.Parse(statusJson))
            {
                Assert.True(statusDoc.RootElement.GetProperty("ok").GetBoolean());
            }

            var mon = DisplayMonitorService.GetPrimaryMonitor();

            // 1. Verify NO bottom dock & NO overlay border window exist
            Assert.Equal((nint)0, FindWindowW(null, "HuperPOP Dock"));
            Assert.Equal((nint)0, FindWindowW(null, "HuperPOP Active Border"));

            // 2. Verify 1 single window stretches across 100% of WorkArea under AnimationMode.Spring
            await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch rescan");
            var rSingle = await WaitForRectAsync(host.Hwnds[0], r => r == mon.WorkArea);
            Assert.Equal(mon.WorkArea, rSingle);

            // 3. Add Beta -> verify seamless 50/50 split with 0px gap under Spring animation
            nint hwndBeta = host.AddWindow("HUPERPOP_E2E_Beta");
            var rAlpha = await WaitForRectAsync(host.Hwnds[0], r => r.X == mon.WorkArea.X && r.Width == mon.WorkArea.Width / 2 && r.Height == mon.WorkArea.Height);
            var rBeta = await WaitForRectAsync(hwndBeta, r => r.X == rAlpha.Right && r.Right == mon.WorkArea.Right);

            Assert.Equal(0, rBeta.X - rAlpha.Right);
            Assert.Equal(mon.WorkArea.Height, rAlpha.Height);
            Assert.Equal(mon.WorkArea.Height, rBeta.Height);
            Assert.False(rAlpha.Intersects(rBeta));

            // 4. Toggle Beta floating -> Alpha stretches back to 100% full WorkArea!
            await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch float");
            var rAlphaRestoredFull = await WaitForRectAsync(host.Hwnds[0], r => r == mon.WorkArea);
            Assert.Equal(mon.WorkArea, rAlphaRestoredFull);

            // Toggle Beta back to tiled
            await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch float");
            await WaitForRectAsync(host.Hwnds[0], r => r.Width == mon.WorkArea.Width / 2);

            // 5. Open Control Menu (Floating Apps & Settings) and verify UIA elements
            await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch menu");
            nint menuHwnd = await WaitForWindowHandleAsync("HuperPOP — Меню и плавающие окна");
            Assert.NotEqual((nint)0, menuHwnd);
            var menuUia = AutomationElement.FromHandle(menuHwnd);
            Assert.NotNull(await WaitForAutomationIdAsync(menuUia, "TxtCustomFloatProcess"));
            Assert.NotNull(await WaitForAutomationIdAsync(menuUia, "BtnAddFloatApp"));
            Assert.NotNull(await WaitForAutomationIdAsync(menuUia, "LstOpenWindows"));
            Assert.NotNull(await WaitForAutomationIdAsync(menuUia, "LstFloatingRules"));
            await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch menu"); // close menu

            // 6. Add Gamma & Delta -> verify horizontal strip scrolling
            nint hwndGamma = host.AddWindow("HUPERPOP_E2E_Gamma");
            nint hwndDelta = host.AddWindow("HUPERPOP_E2E_Delta");
            await WaitForRectAsync(hwndDelta, r => r.Right == mon.WorkArea.Right);
            await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch scrollto 0");
            var rAlphaBack = await WaitForRectAsync(host.Hwnds[0], r => r.X == mon.WorkArea.X);
            Assert.Equal(mon.WorkArea.X, rAlphaBack.X);

            int stepPx = mon.WorkArea.Width / 2;
            await NamedPipeIpcClient.SendCommandAsync(pipeName, $"dispatch scroll {stepPx * 2}");
            var rGamma = await WaitForRectAsync(hwndGamma, r => r.X == mon.WorkArea.X);
            var rDelta = await WaitForRectAsync(hwndDelta, r => r.Right == mon.WorkArea.Right);
            Assert.Equal(mon.WorkArea.X, rGamma.X);
            Assert.Equal(mon.WorkArea.Right, rDelta.Right);

            // 7. Switch workspace -> park preserving size, exit -> rescue back to WorkArea
            await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch workspace 2");
            var rAlphaParked = await WaitForRectAsync(host.Hwnds[0], r => r.Y > mon.Bounds.Bottom);
            Assert.True(rAlphaParked.Y > mon.Bounds.Bottom);
            Assert.Equal(rAlpha.Width, rAlphaParked.Width);

            await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch exit");
            Assert.True(proc.WaitForExit(5000), "HuperPOP.exe did not exit gracefully");
            Assert.Equal(0, proc.ExitCode);

            var rescuedAlpha = WindowPositioner.QueryVisibleBounds(host.Hwnds[0])!.Value;
            Assert.True(rescuedAlpha.Y >= mon.WorkArea.Y && rescuedAlpha.Y < mon.WorkArea.Bottom);
        }
        finally
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
            }
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static async Task<RectPx> WaitForRectAsync(nint hwnd, Func<RectPx, bool> predicate, int timeoutMs = 4000)
    {
        var sw = Stopwatch.StartNew();
        RectPx last = default;
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (WindowPositioner.QueryVisibleBounds(hwnd) is { } r)
            {
                last = r;
                if (predicate(r)) return r;
            }
            await Task.Delay(30);
        }
        return last;
    }

    private static async Task<nint> WaitForWindowHandleAsync(string title, int timeoutMs = 4000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            nint h = FindWindowW(null, title);
            if (h != 0) return h;
            await Task.Delay(40);
        }
        return 0;
    }

    private static async Task<AutomationElement?> WaitForAutomationIdAsync(AutomationElement root, string id, int timeoutMs = 3000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            var found = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, id));
            if (found is not null) return found;
            await Task.Delay(40);
        }
        return null;
    }

    private static async Task<string> SendWithRetryAsync(string pipeName, string cmd)
    {
        for (int i = 0; i < 30; i++)
        {
            try
            {
                return await NamedPipeIpcClient.SendCommandAsync(pipeName, cmd, timeoutMs: 500);
            }
            catch
            {
                await Task.Delay(150);
            }
        }
        return await NamedPipeIpcClient.SendCommandAsync(pipeName, cmd, timeoutMs: 2000);
    }

    private static string FindBuiltExe()
    {
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8; i++)
        {
            string candidate = Path.Combine(dir, "src", "HuperPOP.App", "bin", "Release", "net10.0-windows", "HuperPOP.exe");
            if (File.Exists(candidate)) return candidate;
            dir = Path.GetDirectoryName(dir) ?? dir;
        }
        throw new FileNotFoundException("Could not locate built HuperPOP.exe in src/HuperPOP.App/bin/Release/net10.0-windows/");
    }
}
