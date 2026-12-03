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

            // 6b. Column preset 3 (three equal 1/3 columns with 0px gap)
            await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch columns 3");
            await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch scrollto 0");
            int approxThird = mon.WorkArea.Width / 3;
            var rAlpha3 = await WaitForRectAsync(host.Hwnds[0], r => r.X == mon.WorkArea.X && Math.Abs(r.Width - approxThird) <= 2);
            var rBeta3 = await WaitForRectAsync(hwndBeta, r => r.X == rAlpha3.Right && Math.Abs(r.Width - approxThird) <= 2);
            var rGamma3 = await WaitForRectAsync(hwndGamma, r => r.X == rBeta3.Right && r.Right == mon.WorkArea.Right);
            Assert.Equal(0, rBeta3.X - rAlpha3.Right);
            Assert.Equal(0, rGamma3.X - rBeta3.Right);
            Assert.Equal(mon.WorkArea.Right, rGamma3.Right);

            // 6c. Column preset 4 -> 2x2 grid (4 equal rectangles, 0px horizontal & vertical gap)
            await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch columns 4");
            await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch scrollto 0");
            var rAlphaGrid = await WaitForRectAsync(host.Hwnds[0], r => r.X == mon.WorkArea.X && r.Y == mon.WorkArea.Y && r.Height <= (mon.WorkArea.Height / 2) + 2);
            var rBetaGrid = await WaitForRectAsync(hwndBeta, r => r.X == mon.WorkArea.X && r.Y == rAlphaGrid.Bottom && r.Bottom == mon.WorkArea.Bottom);
            var rGammaGrid = await WaitForRectAsync(hwndGamma, r => r.X == rAlphaGrid.Right && r.Y == mon.WorkArea.Y && r.Right == mon.WorkArea.Right);
            var rDeltaGrid = await WaitForRectAsync(hwndDelta, r => r.X == rBetaGrid.Right && r.Y == rGammaGrid.Bottom && r.Right == mon.WorkArea.Right && r.Bottom == mon.WorkArea.Bottom);
            Assert.Equal(rAlphaGrid.Width, rBetaGrid.Width);
            Assert.Equal(mon.WorkArea.Height, rAlphaGrid.Height + rBetaGrid.Height);
            Assert.Equal(mon.WorkArea.Width, rAlphaGrid.Width + rGammaGrid.Width);
            Assert.Equal(rGammaGrid.Right, rDeltaGrid.Right);

            // 6d. Restore 2 columns + live paired resize on Alpha -> Beta shrinks simultaneously with 0px gap
            await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch columns 2");
            await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch scrollto 0");
            await WaitForRectAsync(host.Hwnds[0], r => r.X == mon.WorkArea.X && r.Width == mon.WorkArea.Width / 2);
            for (int step = 0; step < 5; step++)
            {
                if (await QueryFocusedHwndAsync(pipeName) == (long)host.Hwnds[0]) break;
                await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch focus left");
                await Task.Delay(50);
            }
            await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch scrollto 0");
            await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch pairresize 0.65");
            int expectedPairAlphaW = (int)Math.Round(mon.WorkArea.Width * 0.65);
            var rAlphaPair = await WaitForRectAsync(host.Hwnds[0], r => r.X == mon.WorkArea.X && Math.Abs(r.Width - expectedPairAlphaW) <= 4);
            var rBetaPair = await WaitForRectAsync(hwndBeta, r => r.X == rAlphaPair.Right && r.Right == mon.WorkArea.Right);
            string clientsAfterPair = await NamedPipeIpcClient.SendCommandAsync(pipeName, "clients");
            string statusAfterPair = await NamedPipeIpcClient.SendCommandAsync(pipeName, "status");
            Assert.True(rBetaPair.X - rAlphaPair.Right == 0, $"Pair gap mismatch: Alpha={rAlphaPair}, Beta={rBetaPair}, ExpectedAlphaW={expectedPairAlphaW}, Status={statusAfterPair}, Clients={clientsAfterPair}");
            Assert.True(mon.WorkArea.Right == rBetaPair.Right, $"Pair right mismatch: Alpha={rAlphaPair}, Beta={rBetaPair}, WorkArea={mon.WorkArea}, Status={statusAfterPair}, Clients={clientsAfterPair}");

            // 6e. Follow-on-move (movetoworkspace 3) + MRU workspace history navigation (historyback / historyforward)
            await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch movetoworkspace 3");
            Assert.Equal(3, await QueryActiveWorkspaceIdAsync(pipeName));
            await WaitForRectAsync(host.Hwnds[0], r => r == mon.WorkArea);

            await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch historyback");
            Assert.Equal(1, await QueryActiveWorkspaceIdAsync(pipeName));
            await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch historyforward");
            Assert.Equal(3, await QueryActiveWorkspaceIdAsync(pipeName));

            // Move Alpha back to workspace 1 (appended on right -> [Beta, Gamma, Delta, Alpha])
            await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch movetoworkspace 1");
            Assert.Equal(1, await QueryActiveWorkspaceIdAsync(pipeName));
            await WaitForRectAsync(host.Hwnds[0], r => r.Width == mon.WorkArea.Width / 2 && r.Right == mon.WorkArea.Right);

            // 6f. Magnetic snap scroll: snap -1 -> [Gamma | Delta], snap -1 -> [Beta | Gamma], snap 2 -> [Delta | Alpha]
            await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch snap -1");
            var rGammaSnap = await WaitForRectAsync(hwndGamma, r => r.X == mon.WorkArea.X);
            var rDeltaSnap = await WaitForRectAsync(hwndDelta, r => r.X == rGammaSnap.Right && r.Right == mon.WorkArea.Right);
            string snapStatus = await NamedPipeIpcClient.SendCommandAsync(pipeName, "status");
            string snapClients = await NamedPipeIpcClient.SendCommandAsync(pipeName, "clients");
            Assert.True(mon.WorkArea.X == rGammaSnap.X, $"Gamma snap mismatch: rGammaSnap={rGammaSnap}, rDeltaSnap={rDeltaSnap}, Status={snapStatus}, Clients={snapClients}");
            Assert.True(mon.WorkArea.Right == rDeltaSnap.Right, $"Delta snap mismatch: rGammaSnap={rGammaSnap}, rDeltaSnap={rDeltaSnap}, Status={snapStatus}, Clients={snapClients}");

            await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch snap -1");
            var rBetaSnap = await WaitForRectAsync(hwndBeta, r => r.X == mon.WorkArea.X);
            Assert.Equal(mon.WorkArea.X, rBetaSnap.X);

            await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch snap 2");
            await WaitForRectAsync(host.Hwnds[0], r => r.Right == mon.WorkArea.Right);

            // 6g. Scrollable strip-maximize (dispatch maximize) + scroll away + restore
            await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch maximize");
            var rAlphaMax = await WaitForRectAsync(host.Hwnds[0], r => r == mon.WorkArea);
            Assert.Equal(mon.WorkArea, rAlphaMax);

            await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch snap -1");
            await WaitForRectAsync(hwndDelta, r => r.X == mon.WorkArea.X);
            await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch snap 1");
            await WaitForRectAsync(host.Hwnds[0], r => r == mon.WorkArea);
            await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch maximize");
            await WaitForRectAsync(host.Hwnds[0], r => r.Width == mon.WorkArea.Width / 2 && r.Right == mon.WorkArea.Right);

            // 6h. Floating window stays WS_EX_TOPMOST above tiled windows and supports full-workarea maximize + restore
            await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch float");
            Assert.True(await WaitForConditionAsync(() =>
                ((long)User32.GetWindowLongPtr(host.Hwnds[0], Win32Constants.GWL_EXSTYLE) & Win32Constants.WS_EX_TOPMOST) != 0));
            var rFloatInit = await WaitForRectAsync(host.Hwnds[0], r => r.Width < mon.WorkArea.Width);

            await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch maximize");
            var rFloatMax = await WaitForRectAsync(host.Hwnds[0], r => r == mon.WorkArea);
            Assert.Equal(mon.WorkArea, rFloatMax);
            Assert.True(((long)User32.GetWindowLongPtr(host.Hwnds[0], Win32Constants.GWL_EXSTYLE) & Win32Constants.WS_EX_TOPMOST) != 0);

            await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch maximize");
            var rFloatRestored = await WaitForRectAsync(host.Hwnds[0], r => r.Width == rFloatInit.Width && r.Height == rFloatInit.Height);
            Assert.Equal(rFloatInit, rFloatRestored);

            // Clicking Windows Maximize (SW_MAXIMIZE = 3) on a floating window docks it back into a Tiled strip cell!
            User32.ShowWindow(host.Hwnds[0], 3);
            Assert.True(await WaitForConditionAsync(() =>
                !User32.IsZoomed(host.Hwnds[0]) &&
                ((long)User32.GetWindowLongPtr(host.Hwnds[0], Win32Constants.GWL_EXSTYLE) & Win32Constants.WS_EX_TOPMOST) == 0));
            await WaitForRectAsync(host.Hwnds[0], r => r.Width == mon.WorkArea.Width / 2 && r.Right == mon.WorkArea.Right);

            // 7. Zero-jitter workspace hide via SWP_HIDEWINDOW -> clean restore on switch back -> rescue on exit
            await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch workspace 2");
            Assert.True(await WaitForConditionAsync(() => !User32.IsWindowVisible(host.Hwnds[0])));
            await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch workspace 1");
            Assert.True(await WaitForConditionAsync(() => User32.IsWindowVisible(host.Hwnds[0])));
            await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch workspace 2");
            Assert.True(await WaitForConditionAsync(() => !User32.IsWindowVisible(host.Hwnds[0])));

            await NamedPipeIpcClient.SendCommandAsync(pipeName, "dispatch exit");
            Assert.True(proc.WaitForExit(5000), "HuperPOP.exe did not exit gracefully");
            Assert.Equal(0, proc.ExitCode);

            Assert.True(User32.IsWindowVisible(host.Hwnds[0]));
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

    private static async Task<bool> WaitForConditionAsync(Func<bool> predicate, int timeoutMs = 4000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (predicate()) return true;
            await Task.Delay(30);
        }
        return predicate();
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

    private static async Task<nint> WaitForWindowHandleAsync(string title, int timeoutMs = 5000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            nint h = FindWindowW(null, title);
            if (h != 0 && User32.IsWindowVisible(h)) return h;
            await Task.Delay(40);
        }
        return 0;
    }

    private static async Task<AutomationElement?> WaitForAutomationIdAsync(AutomationElement root, string id, int timeoutMs = 5000)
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

    private static async Task<int> QueryActiveWorkspaceIdAsync(string pipeName)
    {
        string json = await NamedPipeIpcClient.SendCommandAsync(pipeName, "status");
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("activeWorkspaceId").GetInt32();
    }

    private static async Task<long> QueryFocusedHwndAsync(string pipeName)
    {
        string json = await NamedPipeIpcClient.SendCommandAsync(pipeName, "status");
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("focusedHwnd").GetInt64();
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
