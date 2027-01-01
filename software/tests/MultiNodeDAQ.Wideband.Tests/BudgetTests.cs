using System.Diagnostics;
using System.Text.Json;
using MultiNodeDAQ.Acquisition;
using MultiNodeDAQ.Protocol;
using MultiNodeDAQ.Recording;
using MultiNodeDAQ.Simulator;

/// <summary>Sharing the data rate of a Wi-Fi channel: who gets the bands, and whether every report still arrives.</summary>
static class BudgetTests
{
    public static async Task Run()
    {
        Rule();await Task.WhenAll(Five(20,2),Five(7,1),Quick(),Short());await Together(); // alone, because it keeps the processor busy and the others measure data rates
    }
    private static void Rule()
    {
        WidebandLoad N(string name,double level,double age=0,double? extra=null,int channel=1,bool weak=false,WidebandMode mode=WidebandMode.DetectorLines)=>new(name,channel,new(mode),3,age,level,weak,extra,0);
        void Is(string want,WidebandBudget b,params WidebandLoad[] n){string got=string.Join("",b.Choose(n).Order());T.Check(got==want,$"bands for \"{got}\" instead of \"{want}\"");}
        var rule=new WidebandBudget(true);var samples=WidebandMode.DetectorAndSamples;double never=double.PositiveInfinity;
        Is("",new(),N("a",50));Is("",rule,N("a",50,never));Is("bc",rule,N("a",40),N("b",60),N("c",50));Is("c",rule with{Most=1},N("a",40),N("b",48),N("c",50));
        Is("b",rule with{Mbit=7},N("a",40),N("b",60),N("c",50));Is("",rule with{Mbit=5},N("a",40));Is("abc",rule with{Most=9},N("a",1),N("b",2),N("c",3),N("d",0)); // three times 6 Mbit/s fit into 20
        Is("a",rule with{Most=1},N("a",50,extra:10),N("b",52));Is("b",rule with{Most=1},N("a",50,extra:10),N("b",54));Is("a",rule with{Most=1},N("a",50,extra:1),N("b",90)); // no taking turns
        Is("a",rule,N("a",50,4.9,10));Is("",rule,N("a",50,5.1,10));                                                   // a while after the alarm
        Is("",rule,N("a",50),N("s",0,never,mode:samples));Is("a",rule with{Mbit=25},N("a",50),N("s",0,never,mode:samples)); // what the user chose comes first
        Is("a",rule,N("a",50),N("b",60,mode:WidebandMode.Standby),N("c",60,mode:WidebandMode.DetectorBrief),N("d",60,mode:WidebandMode.DetectorBandsOnAlarm));
        Is("ab",rule with{Most=1},N("a",50),N("b",40,channel:6),N("c",30,channel:6),N("s",0,never,channel:11,mode:samples));       // each channel for itself
        Is("b",rule with{Most=1},N("a",70,weak:true),N("b",40));Is("a",rule,N("a",70,weak:true));
        T.Reject(()=>new WidebandBudget(true,0).Check(),"no data rate");T.Reject(()=>new WidebandBudget(true,double.NaN).Check(),"data rate that is no number");T.Reject(()=>new WidebandBudget(true,20,0).Check(),"no node");
    }
    private static WidebandOptions Options(string name,int port,WidebandMode mode)=>new(name,"127.0.0.1",System.Text.Encoding.ASCII.GetBytes(WidebandSimulator.TestToken),new(mode),port);
    /// <summary>Five nodes hear the same source for 9 s. First node 2 and 4 are the strongest, then it moves on to node 5.</summary>
    private static async Task Five(double limit,int most)
    {
        string dir=Path.GetFullPath($".artifacts/wideband/budget-{Guid.NewGuid().ToString("N")[..8]}");var signal=new WidebandSignal("loud");double[] gain=[.2,1,.3,.7,.1];
        var sims=gain.Select((g,i)=>new WidebandSimulator(new("loud",AlarmFrom:2,AlarmTo:11,JitterMs:3,Gain:t=>i==4&&t>6?5:g),signal:signal)).ToArray();foreach(var s in sims)s.Start();
        var had=new HashSet<string>();var history=new List<string>();double highest=0,shown=0;var got=new Queue<(double At,long Bytes)>();var clock=Stopwatch.StartNew();
        await using(var hub=new WidebandHub(new()))
        {
            hub.Share(new(true,limit,most));for(int i=0;i<5;i++)await hub.ConnectAsync(Options("N"+(i+1),sims[i].Port,WidebandMode.DetectorLines));hub.StartRecording(dir);
            while(clock.Elapsed.TotalSeconds<18)
            {
                await Task.Delay(100);var o=StreamTests.Json(hub.Overview());var channels=o.GetProperty("budget").GetProperty("channels").EnumerateArray().Where(c=>c.GetProperty("channel").GetInt32()==11).ToArray();if(channels.Length==0)continue;
                var c=channels[0];string bands=string.Join("",c.GetProperty("bands").EnumerateArray().Select(x=>x.GetString()));if(history.LastOrDefault()!=bands)history.Add(bands);foreach(var b in c.GetProperty("bands").EnumerateArray())had.Add(b.GetString()!);
                shown=Math.Max(shown,c.GetProperty("mbit_per_second").GetDouble());
                // What really arrived from all five within one second
                long bytes=StreamTests.Json(hub.Snapshot()).GetProperty("nodes").EnumerateArray().Sum(n=>n.GetProperty("node").GetProperty("bytes").GetInt64());got.Enqueue((clock.Elapsed.TotalSeconds,bytes));
                while(got.Count>1 && clock.Elapsed.TotalSeconds-got.ElementAt(1).At>=1)got.Dequeue();if(clock.Elapsed.TotalSeconds-got.Peek().At>=1)highest=Math.Max(highest,(bytes-got.Peek().Bytes)*8e-6/(clock.Elapsed.TotalSeconds-got.Peek().At));
            }
            var nodes=StreamTests.Json(hub.Overview()).GetProperty("nodes").EnumerateArray().ToArray();
            T.Check(nodes.All(n=>n.GetProperty("missing_reports").GetInt64()==0 && n.GetProperty("gaps").GetInt64()==0 && n.GetProperty("mode").GetString()=="DetectorLines"),"no report missing: "+string.Join(" ",nodes.Select(n=>n.GetProperty("missing_reports")+"/"+n.GetProperty("gaps"))));
            T.Check(nodes.All(n=>!n.GetProperty("bands_by_service").GetBoolean()),"all back to reports after the alarm");
        }
        T.Check(highest>4 && highest<=limit && shown<=limit,$"data rate within {limit}: {highest:F1} Mbit/s, shown {shown:F1}");
        // One report more at the beginning may come first, so the strongest two can take a moment to settle. At the end, the last alarm of node 2 may be one report older than that of node 4.
        string path=string.Join(" > ",history.Select(h=>h==""?"none":h));if(most==1)T.Check(path.EndsWith("N2 > N5 > none"),"the strongest one: "+path);else T.Check(history.Contains("N2N4") && (path.EndsWith("N2N5 > none")||path.EndsWith("N2N5 > N5 > none")||path.EndsWith("N2N5 > N2 > none")||path.EndsWith("N2N5 > N4N5 > none")),"the strongest two: "+path);
        var archive=WidebandArchive.Open(dir);T.Check(archive.Problems.Count==0 && archive.Tracks.All(t=>t.Gaps.Count==0),"recording: "+string.Join("; ",archive.Problems));
        foreach(var t in archive.Tracks)
        {
            var all=archive.Read(t,0,1e9).ToArray();var numbers=all.Select(x=>x.Value).OfType<WidebandReport>().Select(r=>r.Number).ToArray();
            T.Check(numbers.Length>110 && numbers.Zip(numbers.Skip(1)).All(p=>p.Second==p.First+1),$"{t.Node}: every report once, {numbers.Length}");T.Check(t.Blocks>100==had.Contains(t.Node),$"{t.Node}: bands recorded: {t.Blocks}");
        }
        Console.WriteLine(FormattableString.Invariant($"  five nodes, limit {limit} Mbit/s: bands from {path}, at most {highest:F1} Mbit/s (shown {shown:F1}), no report lost"));
        foreach(var s in sims)await s.DisposeAsync();Directory.Delete(dir,true);
    }
    /// <summary>A node at the limit of its detector has short alarms without a cause. They bring no bands.</summary>
    private static async Task Short()
    {
        var sims=new[]{2.4,5}.Select(end=>new WidebandSimulator(new("loud",AlarmFrom:2,AlarmTo:end))).ToArray();await using var hub=new WidebandHub(new());hub.Share(new(true));var given=new HashSet<string>();int alarms=0;
        for(int i=0;i<2;i++){sims[i].Start();await hub.ConnectAsync(Options(i==0?"short":"long",sims[i].Port,WidebandMode.DetectorLines));}
        for(int i=0;i<50;i++){await Task.Delay(100);foreach(var n in StreamTests.Json(hub.Overview()).GetProperty("nodes").EnumerateArray()){string name=n.GetProperty("name").GetString()!;if(n.GetProperty("bands_by_service").GetBoolean())given.Add(name);if(name=="short" && n.GetProperty("alarm").ValueKind==JsonValueKind.True)alarms++;}}
        T.Check(alarms>0 && given.SetEquals(["long"]),$"short alarm seen {alarms} times, bands from {string.Join(" ",given)}");foreach(var s in sims)await s.DisposeAsync();
    }
    /// <summary>Many changes in a row, and a change by the user in between.</summary>
    private static async Task Quick()
    {
        await using var sim=new WidebandSimulator(new(JitterMs:3));sim.Start();await using var node=new WidebandNode(Options("n",sim.Port,WidebandMode.DetectorLines));var numbers=new List<uint>();int bands=0;
        node.Attach(i=>{if(i.Value is WidebandReport r)lock(numbers)numbers.Add(r.Number);if(i.Value is WidebandBlock{Band:not 0})Interlocked.Increment(ref bands);},"test");node.Start();await Task.Delay(1000);
        for(int i=0;i<40;i++){node.GiveBands(i%2==0);await Task.Delay(i%5==0?10:150);}
        await Task.Delay(500);var s=StreamTests.Json(node.Snapshot());lock(numbers)T.Check(numbers.Count>=45 && numbers.Zip(numbers.Skip(1)).All(p=>p.Second==p.First+1),"40 quick changes cost no report: "+string.Join(" ",numbers.Zip(numbers.Skip(1)).Where(p=>p.Second!=p.First+1).Select(p=>p.First+">"+p.Second))+$" of {numbers.Count}, missing {s.GetProperty("missing_reports")}, connections {s.GetProperty("connections")}, lost {s.GetProperty("lost_connections")}");
        T.Check(bands>100 && s.GetProperty("lost_connections").GetInt64()==0 && s.GetProperty("missing_reports").GetInt64()==0 && s.GetProperty("request").GetProperty("mode").GetString()=="DetectorLines" && !s.GetProperty("bands_by_service").GetBoolean(),"quick changes: "+s);
        long links=s.GetProperty("connections").GetInt64();node.GiveBands(true);await Task.Delay(300);node.Change(new(WidebandMode.DetectorAndBands));await Task.Delay(300);s=StreamTests.Json(node.Snapshot());T.Check(s.GetProperty("connections").GetInt64()==links+1 && !s.GetProperty("bands_by_service").GetBoolean(),"the user takes the bands over without a new connection");
        node.GiveBands(false);node.Change(new(WidebandMode.Samples));node.GiveBands(true);await Task.Delay(300);T.Check(!StreamTests.Json(node.Snapshot()).GetProperty("bands_by_service").GetBoolean(),"never beside another mode");
        node.Change(new(WidebandMode.Standby));await Task.Delay(300);node.GiveBands(true);T.Check(StreamTests.Json(node.Snapshot()).GetProperty("status").GetString()=="standby","never in standby");
    }
    /// <summary>The node ends the connection at the moment when the service wants to change it.</summary>
    private static async Task Together()
    {
        var signal=new WidebandSignal("quiet");var sims=Enumerable.Range(0,8).Select(_=>new WidebandSimulator(new("quiet"),signal:signal)).ToArray();foreach(var s in sims)s.Start();var nodes=sims.Select((s,i)=>new WidebandNode(Options("t"+i,s.Port,WidebandMode.DetectorLines)with{RetrySeconds=.02})).ToArray();foreach(var n in nodes)n.Start();await Task.Delay(500);
        var clock=Stopwatch.StartNew();await Task.WhenAll(sims.Zip(nodes).Select(p=>Task.Run(async()=>{bool give=false;while(clock.Elapsed.TotalSeconds<3){p.First.Disturb("disconnect");for(int i=0;i<40;i++){p.Second.GiveBands(give=!give);Thread.SpinWait(2000);}await Task.Delay(30);}})));
        foreach(var n in nodes)n.GiveBands(false);await Task.Delay(1500);T.Check(nodes.All(n=>StreamTests.Json(n.Snapshot()).GetProperty("connected").GetBoolean()),"all connected after changes at the end of a connection: "+string.Join(" | ",nodes.Zip(sims).Where(p=>!StreamTests.Json(p.First.Snapshot()).GetProperty("connected").GetBoolean()).Select(p=>{var j=StreamTests.Json(p.First.Snapshot());return j.GetProperty("status")+", "+j.GetProperty("problem")+", connections "+j.GetProperty("connections")+", "+JsonSerializer.Serialize(p.Second.Snapshot());})));await Task.WhenAll(nodes.Select(n=>n.DisposeAsync().AsTask()));await Task.WhenAll(sims.Select(s=>s.DisposeAsync().AsTask()));
    }
}
