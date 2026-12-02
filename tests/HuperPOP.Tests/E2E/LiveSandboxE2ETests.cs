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
using HuperPOP.Win32.Native;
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

        public T OnUi<T>(Func<T> fn) => _app!.Dispatcher.Invoke(fn);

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
    public async Task EndToEnd_TwoUpStrip_Scroll_Workspaces_InfiniteCanvas_DockUia_AndRescue()
    {
        string appExe = FindBuiltExe();
        string tempRoot = Path.Combine(Path.GetTempPath(), $"HuperPOP_E2E_{Guid.NewGuid():N}");
        string appData = Path.Combine(tempRoot, "AppData");
        string localAppData = Path.Combine(tempRoot, "LocalAppData");
        string configPath = Path.Combine(tempRoot, "config.json");
        Directory.CreateDirectory(appData);
        Directory.CreateDirectory(localAppData);

        var cfg = new HuperConfig
        {
            GapsIn = 10,
            GapsOut = 12,
            DockHeightPx = 56,
            DockBottomMarginPx = 10,
            AnimationMode = AnimationMode.Instant,
            EnableGradientBorderOverlay = false,
            SandboxTitlePrefix = "HUPERPOP_E2E_"
        };
        await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(cfg, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        }));

        string pipeName = $"HuperPOP.E2E.{Guid.NewGuid():N}";
        using var host = new SandboxWindowHost(
            "HUPERPOP_E2E_Alpha",
            "HUPERPOP_E2E_Beta");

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
            // Wait for Named Pipe readiness
            string statusJson = await SendWithRetryAsync(pipeName, "status");
            using (var statusDoc = JsonDocument.Parse(statusJson))
            {
                Assert.True(statusDoc.RootElement.GetProperty("ok").GetBoolean());
            }

            await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch rescan");
            await Task.Delay(250);

            var mon = DisplayMonitorService.GetPrimaryMonitor();
            int dockTopLimit = mon.WorkArea.Bottom - cfg.DockHeightPx - cfg.DockBottomMarginPx - cfg.GapsOut + 2;

            // 1. Verify 2-Up Side-by-Side Tiling for Alpha & Beta
            var rAlpha = WindowPositioner.QueryVisibleBounds(host.Hwnds[0])!.Value;
            var rBeta = WindowPositioner.QueryVisibleBounds(host.Hwnds[1])!.Value;

            Assert.Equal(10, rBeta.X - rAlpha.Right);
            Assert.Equal(rAlpha.Y, rBeta.Y);
            Assert.Equal(rAlpha.Height, rBeta.Height);
            Assert.True(rAlpha.Bottom <= dockTopLimit, $"Alpha bottom {rAlpha.Bottom} overlapped dock top {dockTopLimit}");
            Assert.False(rAlpha.Intersects(rBeta));

            // 2. Verify Bottom Fluent Dock is rendered via Win32 + UIA
            nint dockHwnd = FindWindowW(null, "HuperPOP Dock");
            Assert.NotEqual((nint)0, dockHwnd);
            var dockRect = WindowPositioner.QueryVisibleBounds(dockHwnd)!.Value;
            Assert.True(dockRect.Y >= mon.WorkArea.Bottom - cfg.DockHeightPx - cfg.DockBottomMarginPx - 10);

            var dockUia = AutomationElement.FromHandle(dockHwnd);
            Assert.NotNull(FindByAutomationId(dockUia, "BtnOpenLauncher"));
            Assert.NotNull(FindByAutomationId(dockUia, "BtnWorkspace1"));
            Assert.NotNull(FindByAutomationId(dockUia, "StripMinimapCanvas"));
            Assert.NotNull(FindByAutomationId(dockUia, "BtnCycleLayout"));
            Assert.NotNull(FindByAutomationId(dockUia, "BtnOverview"));

            // 3. Dynamically spawn Gamma & Delta and verify Horizontal Strip Scroll across 4 windows
            nint hwndGamma = host.AddWindow("HUPERPOP_E2E_Gamma");
            nint hwndDelta = host.AddWindow("HUPERPOP_E2E_Delta");
            await Task.Delay(250);
            await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch rescan");
            await Task.Delay(200);

            int stepPx = rAlpha.Width + cfg.GapsIn;
            await NamedPipeIpcClient.SendCommandAsync(pipeName, $"dispatch scroll {stepPx * 2}");
            await Task.Delay(200);

            var rGamma = WindowPositioner.QueryVisibleBounds(hwndGamma)!.Value;
            var rDelta = WindowPositioner.QueryVisibleBounds(hwndDelta)!.Value;
            Assert.InRange(rGamma.X, mon.WorkArea.X, mon.WorkArea.X + 40);
            Assert.InRange(rDelta.Right, mon.WorkArea.Right - 40, mon.WorkArea.Right);

            await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch scrollto 0");
            await Task.Delay(150);
            var rAlphaBack = WindowPositioner.QueryVisibleBounds(host.Hwnds[0])!.Value;
            Assert.Equal(rAlpha, rAlphaBack);

            // 4. Verify Custom Workspaces (Alt+2) park inactive windows preserving size and restore cleanly
            await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch workspace 2");
            await Task.Delay(200);
            var rAlphaParked = WindowPositioner.QueryVisibleBounds(host.Hwnds[0])!.Value;
            Assert.True(rAlphaParked.Y > mon.Bounds.Bottom, $"Expected parked Y > {mon.Bounds.Bottom}, got {rAlphaParked.Y}");
            Assert.Equal(rAlpha.Width, rAlphaParked.Width);
            Assert.Equal(rAlpha.Height, rAlphaParked.Height);

            await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch workspace 1");
            await Task.Delay(200);
            Assert.Equal(rAlpha, WindowPositioner.QueryVisibleBounds(host.Hwnds[0])!.Value);

            // 5. Verify Infinite 2D Canvas layout & 2D panning
            await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch layout canvas");
            await Task.Delay(150);
            var canvasBefore = WindowPositioner.QueryVisibleBounds(host.Hwnds[0])!.Value;
            await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch pan 300 150");
            await Task.Delay(150);
            var canvasAfter = WindowPositioner.QueryVisibleBounds(host.Hwnds[0])!.Value;
            Assert.Equal(canvasBefore.X - 300, canvasAfter.X);
            Assert.Equal(canvasBefore.Y - 150, canvasAfter.Y);

            // 6. Verify Graceful Exit & Rescue restores all windows (even parked ones)
            await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch workspace 2");
            await Task.Delay(150);
            await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch exit");
            bool exited = proc.WaitForExit(5000);
            Assert.True(exited, "HuperPOP.exe did not exit gracefully");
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

    private static AutomationElement? FindByAutomationId(AutomationElement root, string id)
    {
        return root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, id));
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
