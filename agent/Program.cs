namespace Kraft;

static class Program
{
    const string Usage = "kraft serve   agent in the user session (via task <instance>-agent)\n" +
                         "kraft bridge  stdio <-> \\\\.\\pipe\\<instance> (invoked via SSH), starts the agent if needed\n" +
                         "              <instance> from config.json in the program folder (default cua-kraft)\n" +
                         "kraft version";

    static int Main(string[] args)
    {
        var cmd = args.Length > 0 ? args[0] : "";
        switch (cmd)
        {
            case "serve": return Server.Run();
            case "bridge": return Bridge.Run();
            case "version": Console.WriteLine("cua-kraft " + Server.Version); return 0;
            default: Console.Error.WriteLine(Usage); return 2;
        }
    }
}
