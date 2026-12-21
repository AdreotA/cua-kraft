namespace Kraft;

static class Program
{
    const string Usage =
        "kraft mcp [--allow a.exe,b.exe] [--config-dir <dir>]\n" +
        "              local MCP server on stdin/stdout, runs as the calling user (no administrator rights, sshd or\n" +
        "              scheduled task). Configuration and log: <dir> (default %LOCALAPPDATA%\\cua-kraft), config.json is\n" +
        "              optional; --allow adds process names or patterns to its allow list\n" +
        "kraft serve   elevated agent in the user session (via task <instance>-agent)\n" +
        "kraft bridge  stdio <-> \\\\.\\pipe\\<instance> (invoked via SSH), starts the elevated agent if needed\n" +
        "              <instance> from config.json in the program folder (default cua-kraft)\n" +
        "kraft version";

    static int Main(string[] args)
    {
        var cmd = args.Length > 0 ? args[0] : "";
        switch (cmd)
        {
            case "mcp": return Mcp(args.Skip(1).ToArray());
            case "serve": return Server.Run();
            case "bridge": return Bridge.Run();
            case "version": Console.WriteLine("cua-kraft " + Server.Version); return 0;
            default: Console.Error.WriteLine(Usage); return 2;
        }
    }

    static int Mcp(string[] args)
    {
        string dir = null;
        for (int i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException(args[i] + " needs a value");
            try
            {
                switch (args[i])
                {
                    case "--allow":
                        foreach (var a in Next().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                            Config.ExtraAllow.Add(a);
                        break;
                    case "--config-dir": dir = Next(); break;
                    case "-h": case "--help": Console.Error.WriteLine(Usage); return 0;
                    default: throw new ArgumentException("unknown option " + args[i]);
                }
            }
            catch (ArgumentException e) { Console.Error.WriteLine("kraft mcp: " + e.Message + "\n" + Usage); return 2; }
        }
        dir ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "cua-kraft");
        try { Config.Dir = Path.GetFullPath(dir); Directory.CreateDirectory(Config.Dir); }
        catch (Exception e) { Console.Error.WriteLine("kraft mcp: configuration folder " + dir + " not usable: " + e.Message); return 2; }
        return Server.RunLocal();
    }
}
