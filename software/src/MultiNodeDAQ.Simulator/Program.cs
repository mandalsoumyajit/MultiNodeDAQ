using System.Text.Json;
using MultiNodeDAQ.Core;
using MultiNodeDAQ.Simulator;
var a=new Arguments(args);
if(a.Has("help")){Console.WriteLine("MultiNodeDAQ.Simulator --scenario scenarios/baseline-2.json --host 127.0.0.1 --port 45100 [--nodes 2 --seconds 30 --mode counter --encoding 1] --summary sim.json\nSimulated wideband node: --wideband --token-file FILE_TO_CREATE [--address 127.0.0.1 --port 39062 --nodes 1 --signal quiet|tones|loud --rate 250000 --axes 3 --seconds 60 --faults 5:stall:4,12:disconnect --flight SPACING [--motor 610]]\nFaults, time:kind[:value]: "+string.Join(" ",WidebandFault.Kinds));return;}
if(a.Has("wideband"))
{
    // The token is a fixed text for tests. It opens no real node.
    string file=Path.GetFullPath(a.Get("token-file","simulated-token.txt"));if(!File.Exists(file))await File.WriteAllTextAsync(file,WidebandSimulator.TestToken);
    if((await File.ReadAllTextAsync(file)).Trim()!=WidebandSimulator.TestToken)throw new ArgumentException("The token file belongs to something else: "+file);
    // Several nodes take one port each. A few of them have an alarm, one after another, and the faults concern the first.
    int count=a.Int("nodes",1),from=a.Int("port",39062);if(count is <1 or >2000)throw new ArgumentException("nodes: 1 to 2000");string kind=a.Get("signal","tones");uint sampleRate=(uint)a.Int("rate",250_000);int axes=a.Int("axes",3);var signal=new WidebandSignal(kind,sampleRate,axes);
    // --flight: nodes in a square with this distance in m, and a source that flies to and fro above them
    double space=a.Double("flight",0);int side=(int)Math.Ceiling(Math.Sqrt(count));double reach=space*(side+1)/2;double Cross(double t){double p=(t/2/Math.Max(reach,1)*8)%2;return reach*(p<1?2*p-1:3-2*p);}
    var flight=new WidebandFlight(t=>(Cross(t),.3*reach*Math.Sin(t/9),.4*space),t=>a.Has("motor")?a.Double("motor",610):610+10*Math.Sin(t/5));(double X,double Y) Place(int i)=>((i%side-(side-1)/2.0)*space,(i/side-(side-1)/2.0)*space);
    var nodes=Enumerable.Range(0,count).Select(i=>new WidebandSimulator(new(kind,sampleRate,axes,AlarmFrom:count==1?0:i%5==2?5+3*i:double.PositiveInfinity,AlarmTo:count==1?double.PositiveInfinity:20+3*i,Faults:i==0?WidebandFault.Parse(a.Get("faults","")):null,Rssi:count==1?-20:-45-i*7%40,ClockPpm:count==1?0:i*37%160-80,JitterMs:count==1?0:4,Sources:space>0?[flight.Heard(Place(i).X,Place(i).Y)]:null,Seed:space>0?i+1:1),a.Get("address","127.0.0.1"),from+i,signal:signal){Id=$"02:00:00:00:{(i+1)>>8:X2}:{(i+1)&255:X2}"}).ToArray();var node=nodes[0];
    await using var beacon=WidebandBeacon.Start(a.Get("address","127.0.0.1"),nodes);if(beacon is null)Console.WriteLine("The nodes cannot be found by a search, because another program uses this port.");
    foreach(var n in nodes)n.Start();Console.WriteLine($"Simulated wideband node{(count==1?"":"s")} on {a.Get("address","127.0.0.1")}:{node.Port}{(count==1?"":" to "+nodes[^1].Port)}. Token file: {file}. Ctrl+C ends.");
    using var end=new CancellationTokenSource();Console.CancelKeyPress+=(_,e)=>{e.Cancel=true;end.Cancel();};if(a.Double("seconds",0)>0)end.CancelAfter(TimeSpan.FromSeconds(a.Double("seconds",0)));
    try{while(true){await Task.Delay(5000,end.Token);Console.WriteLine(JsonSerializer.Serialize(node.Snapshot()));}}catch(OperationCanceledException){}
    await Task.WhenAll(nodes.Select(n=>n.DisposeAsync().AsTask()));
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
