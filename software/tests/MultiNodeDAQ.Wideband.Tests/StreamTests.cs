using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MultiNodeDAQ.Acquisition;
using MultiNodeDAQ.Protocol;
using MultiNodeDAQ.Simulator;

/// <summary>The receiver against the simulated node, in all modes and with every fault.</summary>
static class StreamTests
{
    public static readonly byte[] Token=Encoding.ASCII.GetBytes(WidebandSimulator.TestToken);
    public static JsonElement Json(object x)=>JsonSerializer.SerializeToElement(x);
    public static WidebandNode Connect(int port,WidebandRequest request,double silence=4,double hello=5)=>new(new("test","127.0.0.1",Token,request,port,silence,hello));
    public static async Task Until(Func<bool> done,double seconds,string what)
    {var t=Stopwatch.StartNew();while(!done()){if(t.Elapsed.TotalSeconds>seconds)throw new Exception("Timed out: "+what);await Task.Delay(20);}T.Check(true,what);}

    /// <summary>The same scripted stream through the node's Python client and through the C# receiver.</summary>
    public static async Task Compare(string python)
    {
        string dir=Path.GetFullPath(".artifacts/wideband/compare");Directory.CreateDirectory(dir);
        var faults=new WidebandFault[]{new(20,"drop"),new(35,"disconnect"),new(50,"skip"),new(65,"damage"),new(80,"adc"),new(95,"drop",3),new(110,"reload"),new(125,"disconnect")};
        var shared=new Dictionary<(string,uint,int),WidebandSignal>();
        WidebandSignal Signal(string kind,uint rate,int axes)=>shared.TryGetValue((kind,rate,axes),out var s)?s:shared[(kind,rate,axes)]=new(kind,rate,axes);
        var cases=new List<(string Name,WidebandRequest Request,WidebandSignal Signal)>();
        foreach(var mode in Enum.GetValues<WidebandMode>().Where(m=>m!=WidebandMode.Standby))cases.Add((mode.ToString(),new(mode),Signal("tones",250_000,3)));
        cases.Add(("Plain",new(WidebandMode.Samples,Packed:false),Signal("tones",250_000,3)));cases.Add(("Half",new(WidebandMode.Samples,WidebandRate.Half),Signal("tones",250_000,3)));
        cases.Add(("Full",new(WidebandMode.DetectorAndSamples,WidebandRate.Full),Signal("loud",250_000,3)));cases.Add(("OneAxis",new(WidebandMode.DetectorAndSamples),Signal("tones",390_625,1)));
        cases.Add(("OneAxisBands",new(WidebandMode.DetectorAndBands),Signal("quiet",390_625,1)));
        int blocks=0,gaps=0;
        await Parallel.ForEachAsync(cases,new ParallelOptions{MaxDegreeOfParallelism=6},async (c,cancel)=>
        {
            // Alarm from 0.7 to 1.4 s of stream time for the mode that sends blocks only then
            var scenario=new WidebandScenario(Groups:150,Rate:c.Signal.Rate,Axes:c.Signal.Axes,AlarmFrom:.7,AlarmTo:1.4,Faults:faults);
            await using var forPython=new WidebandSimulator(scenario,signal:c.Signal);await using var forCs=new WidebandSimulator(scenario,signal:c.Signal);forPython.Start();forCs.Start();
            string file=Path.Combine(dir,c.Name+".python.jsonl");
            var info=T.Python(python,"check_client.py",forPython.Port.ToString(),WidebandSimulator.TestToken,c.Request.Options.ToString(),file);
            using var process=Process.Start(info)!;var error=process.StandardError.ReadToEndAsync(cancel);
            var rows=new List<string>();var ledger=new WidebandLedger();int links=0;bool failed=false;
            var node=Connect(forCs.Port,c.Request);
            node.Attach(i=>
            {
                void Row(params object?[] r)=>rows.Add(JsonSerializer.Serialize(r));
                switch(i.Value)
                {
                    case WidebandState s:Row("state",s.Sent,s.Dropped,s.Lost);break;
                    case WidebandReport r:Row("report",r.Number,r.First,r.Alarm?1:0,Math.Round(r.Score,6),r.Lines.Select(b=>b.Select(g=>Math.Round(g.Hz,3))));break;
                    case WidebandBlock b:
                        byte[] data=new byte[4*b.Samples];Buffer.BlockCopy(WidebandCodec.Samples(b),0,data,0,data.Length);
                        Row("block",b.Source,b.Sequence,b.First,b.Step,b.Band,b.Coding,Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant()[..16]);Interlocked.Increment(ref blocks);
                        if(ledger.Add(b) is {} g){Row("gap",g.Source,g.Before,g.Samples,g.Ticks,g.Skipped,g.Cause);Interlocked.Increment(ref gaps);if(g.Cause is "unexplained" or "backwards")failed=true;}
                        break;
                    case WidebandNote n when n.Event=="connected":links++;break;
                }
            },"test");
            node.Start();await forCs.Finished.WaitAsync(TimeSpan.FromSeconds(50),cancel);long again=Json(node.Snapshot()).GetProperty("repeated_reports").GetInt64();await node.DisposeAsync();
            T.Check(again>0==(c.Request.Options&2048)>0,$"{c.Name}: {again} repeated reports");
            await process.WaitForExitAsync(cancel).WaitAsync(TimeSpan.FromSeconds(50),cancel);T.Check(process.ExitCode==0,"Python client: "+await error);
            rows.Add(JsonSerializer.Serialize(new object[]{"links",links,again}));await File.WriteAllLinesAsync(Path.Combine(dir,c.Name+".cs.jsonl"),rows,cancel);
            var want=(await File.ReadAllLinesAsync(file,cancel)).Select(l=>Canonical(l)).ToArray();var got=rows.Select(l=>Canonical(l)).ToArray();
            for(int i=0;i<Math.Min(want.Length,got.Length);i++)if(want[i]!=got[i])throw new Exception($"{c.Name}, line {i+1}\n Python {want[i]}\n C#     {got[i]}");
            T.Check(want.Length==got.Length && want.Length>10,$"{c.Name}: {want.Length} and {got.Length} records");T.Check(!failed,c.Name+": all gaps explained");T.Check(links==(c.Request.HasBlocks?4:3),$"{c.Name}: {links} connections");
        });
        Console.WriteLine($"  Python and C# agree in {cases.Count} streams: {blocks} blocks, {gaps} gaps.");
    }
    private static string Canonical(string line)
    {
        using var d=JsonDocument.Parse(line);var s=new StringBuilder();Write(d.RootElement);return s.ToString();
        void Write(JsonElement e){if(e.ValueKind==JsonValueKind.Array){s.Append('[');foreach(var x in e.EnumerateArray()){Write(x);s.Append(',');}s.Append(']');}else if(e.ValueKind==JsonValueKind.Number)s.Append(e.GetDouble().ToString("R",System.Globalization.CultureInfo.InvariantCulture));else s.Append(e.ToString());}
    }

    /// <summary>Real time: outages, a node that is away, changes of mode, wrong token.</summary>
    public static async Task Live()
    {
        await Task.WhenAll(Steady(),Stall(),Dead(),Away(),Modes(),OnAlarm(),Refused(),ChangedWhileAway(),StartStop(),Quiet(),OldFirmware());
    }
    private static async Task Steady()
    {
        await using var sim=new WidebandSimulator(new(Kind:"loud"));sim.Start();await using var node=Connect(sim.Port,new(WidebandMode.DetectorAndSamples,WidebandRate.Full,false));node.Start();
        await Task.Delay(8000);var s=Json(node.Snapshot());
        T.Check(s.GetProperty("gaps").GetInt64()==0 && s.GetProperty("connections").GetInt64()==1,"steady stream without gaps");
        T.Check(Math.Abs(s.GetProperty("mbit_per_second").GetDouble()-18.5)<1.5,"rate "+s.GetProperty("mbit_per_second"));
        T.Check(s.GetProperty("reports").GetInt64()>40 && s.GetProperty("missing_reports").GetInt64()==0,"reports");T.Check(s.GetProperty("delay_ms").GetDouble()<200,"delay "+s.GetProperty("delay_ms"));
    }
    private static async Task Stall()
    {
        // 3 s without the radio. The queue fills, the node goes to half rate, and nothing is lost.
        await using var sim=new WidebandSimulator(new(Faults:[new(3,"stall",3)]));sim.Start();await using var node=Connect(sim.Port,new());bool half=false;
        node.Attach(i=>half|=i.Value is WidebandBlock{Step:2},"test");node.Start();await Task.Delay(9000);var s=Json(node.Snapshot());
        T.Check(half && s.GetProperty("gaps").GetInt64()==0 && s.GetProperty("connections").GetInt64()==1,"3 s stall costs nothing: "+s);
        T.Check(s.GetProperty("longest_silence_seconds").GetDouble()>2.5,"stall was seen");
    }
    private static async Task Dead()
    {
        // 6 s stall: the client gives up after 4 s, and its next connection waits until the node is free again.
        await using var sim=new WidebandSimulator(new(Faults:[new(2,"stall",6)]));sim.Start();await using var node=Connect(sim.Port,new());var seen=new List<uint>();node.Attach(i=>{if(i.Value is WidebandReport r)seen.Add(r.Number);},"test");node.Start();
        await Until(()=>Json(node.Snapshot()).GetProperty("connections").GetInt64()==2,14,"back after a dead connection");await Task.Delay(1500);var s=Json(node.Snapshot());
        T.Check(s.GetProperty("connected").GetBoolean() && s.GetProperty("unexplained_gaps").GetInt64()==0,"stream goes on: "+s);
        // The queue holds this signal for the whole time. The reports of the outage follow, and the repeated ones are left out.
        T.Check(s.GetProperty("gaps").GetInt64()<=1 && s.GetProperty("missing_reports").GetInt64()==0 && s.GetProperty("repeated_reports").GetInt64()==2 && seen.Count>40 && seen.Zip(seen.Skip(1)).All(p=>p.Second==p.First+1) && s.GetProperty("longest_silence_seconds").GetDouble()>3.9,"what a dead connection costs: "+s);
    }
    private static async Task Away()
    {
        // Longer than the node waits for a client (here 2 s): a new stream, marked as a restart.
        await using var sim=new WidebandSimulator(new(GraceSeconds:2,Faults:[new(2,"vanish",4)]));sim.Start();var notes=new List<WidebandNote>();await using var node=Connect(sim.Port,new(WidebandMode.Samples));
        node.Attach(i=>{if(i.Value is WidebandNote n)lock(notes)notes.Add(n);},"test");node.Start();
        await Until(()=>Json(node.Snapshot()).GetProperty("connections").GetInt64()==2,12,"back after the node was away");await Task.Delay(800);
        lock(notes){T.Check(notes.Any(n=>n.Event=="disconnected") && notes.Any(n=>n.Event=="gap" && n.Details.GetProperty("cause").GetString()!.Contains("restart")),"restart is marked");}
        T.Check(Json(node.Snapshot()).GetProperty("unexplained_gaps").GetInt64()==0,"no unexplained gap");
    }
    private static async Task ChangedWhileAway()
    {
        // A mode chosen while the node is off must not hide the loss of a later outage.
        var probe=new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback,0);probe.Start();int port=((System.Net.IPEndPoint)probe.LocalEndpoint).Port;probe.Stop();
        await using var node=Connect(port,new());int settings=0;node.Attach(i=>{if(i.Value is WidebandNote{Event:"settings"})settings++;},"test");node.Start();await Task.Delay(200);node.Change(new(WidebandMode.Samples));
        await using var sim=new WidebandSimulator(new(GraceSeconds:1,Faults:[new(4,"vanish",2)]),port:port);sim.Start();
        await Until(()=>Json(node.Snapshot()).GetProperty("connections").GetInt64()==2,14,"connected twice");await Task.Delay(700);var s=Json(node.Snapshot());
        T.Check(s.GetProperty("gaps").GetInt64()==1 && s.GetProperty("missing_samples").GetInt64()>100_000 && s.GetProperty("request").GetProperty("mode").GetString()=="Samples" && settings==1,"outage after a change of mode is counted: "+s);
    }
    private static async Task Modes()
    {
        await using var sim=new WidebandSimulator(new());sim.Start();await using var node=Connect(sim.Port,new());var steps=new HashSet<int>();int reports=0;
        node.Attach(i=>{lock(steps){if(i.Value is WidebandBlock b)steps.Add(b.Step);if(i.Value is WidebandReport)reports++;}},"test");node.Start();
        async Task Next(WidebandRequest r,Func<bool> seen,string what){lock(steps){steps.Clear();reports=0;}node.Change(r);await Until(()=>{lock(steps)return seen();},4,what);}
        await Until(()=>{lock(steps)return steps.Contains(1);},4,"samples");
        await Next(new(WidebandMode.Bands),()=>steps.Contains(8),"change to bands");await Next(new(WidebandMode.Samples,WidebandRate.Half),()=>steps.Contains(2),"change to half rate");
        await Next(new(WidebandMode.DetectorLines),()=>reports>5,"change to reports only");await Task.Delay(300);lock(steps)steps.Clear();await Task.Delay(500);lock(steps)T.Check(steps.Count==0,"no blocks with reports only");
        await Next(new(),()=>steps.Contains(1) && reports>2,"back to all samples");var s=Json(node.Snapshot());
        T.Check(s.GetProperty("gaps").GetInt64()==0 && s.GetProperty("damaged_records").GetInt64()==0,"a change of mode is not a loss: "+s);
    }
    private static async Task OnAlarm()
    {
        await using var sim=new WidebandSimulator(new(AlarmFrom:2,AlarmTo:2.5,GraceSeconds:10));sim.Start();await using var node=Connect(sim.Port,new(WidebandMode.DetectorBandsOnAlarm));int blocks=0;
        node.Attach(i=>{if(i.Value is WidebandBlock)Interlocked.Increment(ref blocks);},"test");node.Start();await Task.Delay(1500);T.Check(blocks==0,"quiet: no blocks");
        await Until(()=>blocks>50,4,"blocks during an alarm");await Task.Delay(4500);int then=blocks;await Task.Delay(500);T.Check(blocks==then,"blocks end after the alarm");
        T.Check(Json(node.Snapshot()).GetProperty("gaps").GetInt64()==0,"pauses between alarms are no loss");
    }
    private static async Task StartStop()
    {
        // Standby, start, stop and start again. In standby only the status arrives, and a pause is no loss.
        await using var sim=new WidebandSimulator(new(StatusSeconds:1));sim.Start();await using var node=Connect(sim.Port,new(WidebandMode.Standby));var status=new List<WidebandStatus>();int blocks=0,other=0;
        node.Attach(i=>{lock(status){if(i.Value is WidebandStatus w)status.Add(w);else if(i.Value is WidebandBlock)blocks++;else if(i.Value is not WidebandNote)other++;}},"test");node.Start();
        await Until(()=>{lock(status)return status.Count>=3;},5,"status in standby");var s=Json(node.Snapshot());var p=s.GetProperty("power");
        lock(status)T.Check(blocks==0 && other==0 && status.All(w=>w.Activity==WidebandActivity.Standby && w.Asleep && w.Supply!.Length==3),"nothing but the status in standby");
        T.Check(s.GetProperty("status").GetString()=="standby" && s.GetProperty("connected").GetBoolean() && p.GetProperty("supply")[0].GetProperty("volts").GetDouble() is >5 and <5.2 && Math.Abs(p.GetProperty("celsius").GetDouble()-23.5)<.3,"standby is shown: "+s);
        for(int k=0;k<3;k++)
        {
            lock(status){blocks=0;status.Clear();}node.Change(new());await Until(()=>{lock(status)return blocks>50 && status.Any(w=>w.Activity==WidebandActivity.Full && !w.Asleep);},4,"samples and status after start");
            long seen=Json(node.Snapshot()).GetProperty("reports").GetInt64();await Until(()=>Json(node.Snapshot()).GetProperty("reports").GetInt64()>=seen+2,4,"reports after start");
            node.Change(new(WidebandMode.Standby));await Until(()=>{lock(status)return status.Count>0 && status[^1].Activity==WidebandActivity.Standby;},4,"standby after stop");
            int then;lock(status)then=blocks;await Task.Delay(300);lock(status)T.Check(blocks==then,"no samples after stop");
        }
        node.Change(new(WidebandMode.DetectorLines));await Until(()=>{lock(status)return status[^1].Activity==WidebandActivity.DetectorOnly;},4,"detector only");s=Json(node.Snapshot());
        T.Check(s.GetProperty("gaps").GetInt64()==0 && s.GetProperty("damaged_records").GetInt64()==0 && s.GetProperty("repeated_reports").GetInt64()==0 && s.GetProperty("missing_reports").GetInt64()==0 && s.GetProperty("lost_connections").GetInt64()==0 && s.GetProperty("connections").GetInt64()==8,"start and stop cost nothing: "+s);
    }
    private static async Task Quiet()
    {
        // The status comes every 6 s here. The usual limit of 4 s without data must not end the connection.
        await using var sim=new WidebandSimulator(new(StatusSeconds:6,Sensors:false));sim.Start();await using var node=Connect(sim.Port,new(WidebandMode.Standby));node.Start();await Task.Delay(9000);var s=Json(node.Snapshot());
        T.Check(s.GetProperty("connections").GetInt64()==1 && s.GetProperty("connected").GetBoolean() && s.GetProperty("records").GetInt64()==2,"silence in standby is normal: "+s);
        T.Check(s.GetProperty("power").GetProperty("supply").ValueKind==JsonValueKind.Null && s.GetProperty("power").GetProperty("celsius").ValueKind==JsonValueKind.Null,"no sensors, no values");
    }
    private static async Task OldFirmware()
    {
        // It answers a request for standby with a stream. The receiver must not ask again and again.
        await using var sim=new WidebandSimulator(new(Standby:false));sim.Start();await using var node=Connect(sim.Port,new(WidebandMode.Standby));node.Start();
        await Until(()=>Json(node.Snapshot()).GetProperty("problem").GetString()!.Contains("no standby"),4,"old firmware is explained");await Task.Delay(1500);
        T.Check(Json(sim.Snapshot()).GetProperty("links").GetInt32()==1 && !Json(node.Snapshot()).GetProperty("connected").GetBoolean(),"old firmware is asked once");
        node.Change(new());await Until(()=>Json(node.Snapshot()).GetProperty("received_samples").GetInt64()>50_000,4,"old firmware starts as before");T.Check(Json(node.Snapshot()).GetProperty("power").ValueKind==JsonValueKind.Null,"and is not asked for a status");
    }
    private static async Task Refused()
    {
        await using var sim=new WidebandSimulator(new(),token:"another-token-0123456789abcdefgh");sim.Start();await using var node=Connect(sim.Port,new());node.Start();
        await Until(()=>Json(node.Snapshot()).GetProperty("problem").GetString()!.Contains("access token"),4,"wrong token is explained");
        T.Check(!JsonSerializer.Serialize(node.Snapshot()).Contains(WidebandSimulator.TestToken),"token stays out of the status");
    }
}
