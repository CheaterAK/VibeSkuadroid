using System.Diagnostics;
using Skua.Core.Models;

// One client of a community army script, in its own process with its own HOME (as a full slot is). Folders come from
// Skua's ClientFileSources exactly as a script sees them; the file operations are the community scripts' own:
//   where                                          print ClientFileSources.SkuaOptionsDIR and LegacySkuaDIR
//   done <log> <player> <message> [count]          CoreArmyLite's ArmyLogging.WriteLog: File.AppendText(options/<log>.log)
//                                                  + WriteLine("<player>:done:<message>") (count > 1: "...#<i>" lines)
//   wait <log> <message> <timeoutMs> <player>...   CoreArmyLite's isDone(): poll the army log (File.OpenText, ReadLine)
//                                                  until every "<player>:done:<message>" is in it
//   write <options|legacy> <relative> <text>       File.WriteAllText (CoreBots' Butler map file, CoreUltra's .sync files)
//   wait-text <options|legacy> <relative> <text> <timeoutMs>   poll File.ReadAllText until it equals text
//   list <options|legacy> <relative folder>        Directory.GetFiles, one name per line (CoreBots' ButlerOnMe)
// Exit code 0 = done, 3 = timed out, 2 = bad usage.
if (args.Length == 0)
    return Usage();

string Root(string which) => which switch
{
    "options" => ClientFileSources.SkuaOptionsDIR,
    "legacy" => ClientFileSources.LegacySkuaDIR,
    _ => throw new ArgumentException($"unknown root {which}"),
};

string LogPath(string name) => Path.Combine(ClientFileSources.SkuaOptionsDIR, name + ".log");

switch (args[0])
{
    case "where":
        Console.WriteLine(ClientFileSources.SkuaOptionsDIR);
        Console.WriteLine(ClientFileSources.LegacySkuaDIR);
        return 0;

    case "done" when args.Length >= 4:
    {
        int count = args.Length > 4 ? int.Parse(args[4]) : 1;
        Directory.CreateDirectory(ClientFileSources.SkuaOptionsDIR);
        for (int i = 0; i < count; i++)
        {
            using StreamWriter w = File.AppendText(LogPath(args[1]));
            w.WriteLine(count == 1 ? $"{args[2]}:done:{args[3]}" : $"{args[2]}:done:{args[3]}#{i}");
        }
        return 0;
    }

    case "wait" when args.Length >= 5:
    {
        string path = LogPath(args[1]);
        string[] wanted = args.Skip(4).Select(p => $"{p.ToLowerInvariant()}:done:{args[2]}").ToArray();
        return Poll(int.Parse(args[3]), () =>
        {
            if (!File.Exists(path))
                return false;
            List<string> lines = new();
            using (StreamReader r = File.OpenText(path))
            {
                string? line;
                while ((line = r.ReadLine()) != null)
                    lines.Add(line);
            }
            string joined = string.Join(Environment.NewLine, lines);
            return wanted.All(joined.Contains);
        });
    }

    case "write" when args.Length >= 4:
    {
        string path = Path.Combine(Root(args[1]), args[2]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, args[3]);
        return 0;
    }

    case "wait-text" when args.Length >= 5:
    {
        string path = Path.Combine(Root(args[1]), args[2]);
        return Poll(int.Parse(args[4]), () => File.Exists(path) && File.ReadAllText(path).Trim() == args[3]);
    }

    case "list" when args.Length >= 3:
    {
        string dir = Path.Combine(Root(args[1]), args[2]);
        if (Directory.Exists(dir))
        {
            foreach (string file in Directory.GetFiles(dir).Order(StringComparer.Ordinal))
                Console.WriteLine(Path.GetFileName(file));
        }
        return 0;
    }

    default:
        return Usage();
}

static int Poll(int timeoutMs, Func<bool> condition)
{
    Stopwatch clock = Stopwatch.StartNew();
    while (true)
    {
        try
        {
            if (condition())
                return 0;
        }
        catch (IOException)
        {
            // A writer holds the file: the scripts retry too.
        }
        if (clock.ElapsedMilliseconds > timeoutMs)
            return 3;
        Thread.Sleep(50);
    }
}

static int Usage()
{
    Console.Error.WriteLine("usage: Skua.App.Droid.ArmySyncProbe where | done | wait | write | wait-text | list ... (see Program.cs)");
    return 2;
}
