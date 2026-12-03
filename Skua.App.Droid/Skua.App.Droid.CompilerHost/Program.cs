using Skua.App.Droid.Scripting;

// One compile, as the Android :compiler service does it: request (ScriptCompileProtocol JSON) on stdin, response on
// stdout, then exit (all memory back to the system).
// Test hook: "--append <file> <lines> <tag> <shim|plain>" appends lines as several army processes' scripts do, through the
// compile-time append shim (CompatFile, what scripts' File.Append* calls are redirected to) or File's own methods.
if (args.Length == 5 && args[0] == "--append")
{
    int count = int.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture);
    bool shim = args[4] == "shim";
    for (int i = 0; i < count; i++)
    {
        string line = $"{args[3]} {i:D6} {new string('x', 40)}";
        switch (i % 3)
        {
            case 0 when shim:
                Skua.Core.Scripts.Compat.CompatFile.AppendAllText(args[1], line + "\n");
                break;
            case 1 when shim:
                Skua.Core.Scripts.Compat.CompatFile.AppendAllLines(args[1], [line.Replace("\r", "")]);
                break;
            case 2 when shim:
                using (StreamWriter w = Skua.Core.Scripts.Compat.CompatFile.AppendText(args[1]))
                    w.Write(line + "\n");
                break;
            default:
                File.AppendAllText(args[1], line + "\n");
                break;
        }
    }
    return 0;
}
if (args.Length < 2)
{
    Console.Error.WriteLine("usage: Skua.App.Droid.CompilerHost <data folder> <script-refs folder> [lock file] < request.json");
    return 2;
}
string data = args[0];
ScriptReferenceSet refs = ScriptReferenceSet.Load(new DirectoryScriptReferenceSource(args[1]));
using MemoryStream input = new();
Console.OpenStandardInput().CopyTo(input);
CompileRequest? request = ScriptCompileProtocol.DecodeRequest(input.ToArray());
if (request is null)
{
    Console.Error.WriteLine("not a compile request");
    return 3;
}
// Test hook: a compiler that dies mid-compile (as when Android kills it for memory).
if (Environment.GetEnvironmentVariable("SKUA_COMPILER_HOST_DIE") == "1")
    Environment.FailFast("compiler host: dying on purpose (test)");
await using ScriptCompileWorker worker = new(refs, args.Length > 2 ? args[2] : null, o => o.DataDirectory = data);
CompileResponse response = worker.Compile(request);
using Stream output = Console.OpenStandardOutput();
output.Write(ScriptCompileProtocol.Encode(response));
return 0;
