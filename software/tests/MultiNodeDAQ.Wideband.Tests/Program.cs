using System.Diagnostics;
using MultiNodeDAQ.Protocol;

// dotnet run --project tests/MultiNodeDAQ.Wideband.Tests -c Release --no-build -- [format|view|compare|live|stop|recording|time|budget|sources|identity|sleep|service|many|all]
// ... -- load MINUTES [NODES]  runs the load test through the real service [PYTHON]
// ... -- many NODES SECONDS  runs the test with many nodes for another number and time
// ... -- same FOLDER PYTHON REFERENCE  reads an existing recording with C# and Python and compares
// PART PYTHON REFERENCE compares with the node's own Python code. REFERENCE is a folder outside this repository.
MultiNodeDAQ.Acquisition.WidebandFinder.OnlyLocal=IdentityTests.FreePort(); // the tests ask no real network
string part=args.Length>0?args[0]:"all",python=args.Length>2?args[1]:"";var clock=Stopwatch.StartNew();
if(part=="load"){await LoadTest.Run(double.Parse(args[1],System.Globalization.CultureInfo.InvariantCulture),args.Length>2?int.Parse(args[2]):1);return;}
if(part=="many" && args.Length>1 && int.TryParse(args[1],out int nodes)){await ManyTest.Run(nodes,args.Length>2?double.Parse(args[2],System.Globalization.CultureInfo.InvariantCulture):10);Console.WriteLine($"PASS: {T.Checks} assertions with {nodes} nodes");return;}
if(part=="same"){T.Reference=args[3];await RecordingTests.Same(args[2],args[1]);Console.WriteLine($"PASS: C# and Python read the same from {args[1]}, {clock.Elapsed.TotalSeconds:F0} s");return;}
if(part=="record"){await RecordingTests.Child(args[1],int.Parse(args[2]));return;}
bool Wants(string p)=>part=="all"||part==p;
if(!new[]{"all","format","view","compare","live","stop","recording","time","budget","sources","identity","sleep","service","many"}.Contains(part))throw new ArgumentException("Unknown part "+part);
if(python!="")T.Reference=args[2];else Console.WriteLine("SKIPPED: comparisons with the node's own Python code. They need a Python with NumPy and SciPy, and the reference folder.");
// The parts are independent. Those that use the processor most run first, the ones that mostly wait run together.
if(Wants("format"))FormatTests.Run();
if(Wants("many")){ManyTest.Sessions();await ManyTest.Run(60,5);}
if(Wants("time"))await TimeTests.Run(python);
if(Wants("budget"))await BudgetTests.Run();
if(Wants("sources"))await SourceTests.Run();
if(Wants("compare") && python!="")await StreamTests.Compare(python);
await Task.WhenAll(
    Wants("view")?Task.Run(ViewTests.Run):Task.CompletedTask,Wants("live")?Task.Run(StreamTests.Live):Task.CompletedTask,Wants("stop")?Task.Run(StopTests.Run):Task.CompletedTask,
    Wants("recording")?Task.Run(()=>RecordingTests.Run(python)):Task.CompletedTask,Wants("service")?Task.Run(()=>ServiceTests.Run(python)):Task.CompletedTask,Wants("identity")?Task.Run(IdentityTests.Run):Task.CompletedTask,Wants("sleep")?Task.Run(SleepTests.Run):Task.CompletedTask);
Console.WriteLine($"PASS: {T.Checks} wideband assertions ({part}) in {clock.Elapsed.TotalSeconds:F1} s.");

static class T
{
    private static int checks;
    /// <summary>Folder with the node's test files and check_*.py.</summary>
    public static string Reference="";
    public static ProcessStartInfo Python(string python,string script,params string[] args)
    {
        var info=new ProcessStartInfo(Path.GetFullPath(python)){UseShellExecute=false,RedirectStandardError=true,CreateNoWindow=true};info.Environment["PYTHONPATH"]=Path.GetFullPath("python");
        foreach(string a in new[]{"-B",Path.Combine(Path.GetFullPath(Reference),script)}.Concat(args))info.ArgumentList.Add(a);return info;
    }
    public static int Checks=>checks;
    public static void Check(bool ok,string reason){Interlocked.Increment(ref checks);if(!ok)throw new Exception(reason);}
    public static void Reject(Action action,string what){try{action();}catch(ContractException){Interlocked.Increment(ref checks);return;}throw new Exception("Accepted: "+what);}
}
