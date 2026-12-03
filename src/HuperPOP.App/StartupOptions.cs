namespace HuperPOP.App;

public sealed record StartupOptions(
    bool IsCtlMode,
    string[] CtlArgs,
    string PipeName,
    string? SandboxPrefix,
    bool NoGlobalHooks,
    string? ConfigPath,
    bool StartMinimized = false)
{
    public static StartupOptions Parse(string[] args)
    {
        if (args.Length > 0 && string.Equals(args[0], "ctl", StringComparison.OrdinalIgnoreCase))
        {
            string pipe = "HuperPOP.IPC";
            var cmdArgs = new List<string>();
            for (int i = 1; i < args.Length; i++)
            {
                if (args[i] == "--pipe" && i + 1 < args.Length)
                {
                    pipe = args[++i];
                }
                else
                {
                    cmdArgs.Add(args[i]);
                }
            }
            return new StartupOptions(true, [.. cmdArgs], pipe, null, true, null);
        }

        string pipeName = "HuperPOP.IPC";
        string? sandbox = null;
        bool noHooks = false;
        string? configPath = null;
        bool startMinimized = false;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--pipe" when i + 1 < args.Length:
                    pipeName = args[++i];
                    break;
                case "--sandbox-prefix" when i + 1 < args.Length:
                    sandbox = args[++i];
                    break;
                case "--no-global-hooks":
                    noHooks = true;
                    break;
                case "--config" when i + 1 < args.Length:
                    configPath = args[++i];
                    break;
                case "--tray":
                case "--minimized":
                    startMinimized = true;
                    break;
            }
        }

        return new StartupOptions(false, [], pipeName, sandbox, noHooks, configPath, startMinimized);
    }
}
