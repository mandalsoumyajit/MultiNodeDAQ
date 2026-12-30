using System.Text.Json;
using MultiNodeDAQ.Core;
using MultiNodeDAQ.Simulator;
var a=new Arguments(args);
if(a.Has("help")){Console.WriteLine("MultiNodeDAQ.Simulator --scenario scenarios/baseline-2.json --host 127.0.0.1 --port 45100 [--nodes 2 --seconds 30 --mode counter --encoding 1] --summary sim.json\nSimulated wideband node: --wideband --token-file FILE_TO_CREATE [--address 127.0.0.1 --port 39062 --signal quiet|tones|loud --rate 250000 --axes 3 --seconds 60 --faults 5:stall:4,12:disconnect]\nFaults, time:kind[:value]: "+string.Join(" ",WidebandFault.Kinds));return;}
if(a.Has("wideband"))
{
    // The token is a fixed text for tests. It opens no real node.
    string file=Path.GetFullPath(a.Get("token-file","simulated-token.txt"));if(!File.Exists(file))await File.WriteAllTextAsync(file,WidebandSimulator.TestToken);
    if((await File.ReadAllTextAsync(file)).Trim()!=WidebandSimulator.TestToken)throw new ArgumentException("The token file belongs to something else: "+file);
    await using var node=new WidebandSimulator(new(a.Get("signal","tones"),(uint)a.Int("rate",250_000),a.Int("axes",3),Faults:WidebandFault.Parse(a.Get("faults",""))),a.Get("address","127.0.0.1"),a.Int("port",39062));
    node.Start();Console.WriteLine($"Simulated wideband node on {a.Get("address","127.0.0.1")}:{node.Port}. Token file: {file}. Ctrl+C ends.");
    using var end=new CancellationTokenSource();Console.CancelKeyPress+=(_,e)=>{e.Cancel=true;end.Cancel();};if(a.Double("seconds",0)>0)end.CancelAfter(TimeSpan.FromSeconds(a.Double("seconds",0)));
    try{while(true){await Task.Delay(5000,end.Token);Console.WriteLine(JsonSerializer.Serialize(node.Snapshot()));}}catch(OperationCanceledException){}
    return;
}
var scenario=a.Has("scenario")?JsonSerializer.Deserialize<Scenario>(File.ReadAllText(a.Get("scenario","")),new JsonSerializerOptions{PropertyNameCaseInsensitive=true})!:new Scenario();
scenario.Nodes=a.Int("nodes",scenario.Nodes);scenario.Seconds=a.Double("seconds",scenario.Seconds);scenario.Mode=a.Get("mode",scenario.Mode);scenario.Encoding=(ushort)a.Int("encoding",scenario.Encoding);scenario.Validate();
using var stop=new CancellationTokenSource();Console.CancelKeyPress+=(_,e)=>{e.Cancel=true;stop.Cancel();};
var fleet=new Fleet(scenario,a.Get("host","127.0.0.1"),a.Int("port",45100));
Console.WriteLine($"Simulating {scenario.Nodes} units for {scenario.Seconds}s; {scenario.Mode}; finite buffer {scenario.BufferBytes} bytes/unit.");
try{await fleet.RunAsync(stop.Token);}catch(OperationCanceledException){}
await File.WriteAllTextAsync(a.Get("summary","sim-summary.json"),JsonSerializer.Serialize(fleet.Snapshot(),new JsonSerializerOptions{WriteIndented=true}));
Console.WriteLine(JsonSerializer.Serialize(fleet.Snapshot()));
