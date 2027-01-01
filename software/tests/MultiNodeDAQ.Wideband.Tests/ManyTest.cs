using System.Diagnostics;
using System.Text.Json;
using MultiNodeDAQ.Acquisition;
using MultiNodeDAQ.Protocol;
using MultiNodeDAQ.Recording;
using MultiNodeDAQ.Simulator;

/// <summary>Many simulated nodes at one service, detector only, with recording and the overview five times a second.</summary>
static class ManyTest
{
    public static async Task Run(int count,double seconds)
    {
        string dir=Path.GetFullPath($".artifacts/wideband/many-{Guid.NewGuid().ToString("N")[..8]}");Directory.CreateDirectory(dir);string file=Path.Combine(dir,"token.txt"),secret=new('m',64);File.WriteAllText(file,WidebandSimulator.TestToken);
        var signal=new WidebandSignal();var sims=Enumerable.Range(0,count).Select(i=>new WidebandSimulator(new(AlarmFrom:i%10==3?1.5:double.PositiveInfinity,GraceSeconds:60),signal:signal)).ToArray();foreach(var s in sims)s.Start();
        // The real service in its own process, so that its load can be told from that of the simulation
        var probe=new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback,0);probe.Start();int port=((System.Net.IPEndPoint)probe.LocalEndpoint).Port;probe.Stop();
        var info=new ProcessStartInfo(LoadTest.Host()){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,WorkingDirectory=dir};info.Environment["MULTINODEDAQ_IPC_TOKEN"]=secret;foreach(string a in new[]{"--port","0","--ipc-port",port.ToString()})info.ArgumentList.Add(a);
        using var host=Process.Start(info)!;host.OutputDataReceived+=(_,_)=>{};host.BeginOutputReadLine();Task<JsonElement> Do(string op,object args)=>ServiceTests.Call(port,secret,op,args);
        object Node(int i,string mode)=>new{name="Node "+(i+1),host="127.0.0.1",port=i<count?sims[i].Port:1,token_file=i==count+1?file+"x":file,mode};
        JsonElement[] Rows(JsonElement o)=>o.GetProperty("nodes").EnumerateArray().ToArray();bool On(JsonElement n)=>n.GetProperty("connected").GetBoolean();string State(JsonElement n)=>n.GetProperty("status").GetString()!;
        async Task<(double Seconds,JsonElement Last)> Until(Func<JsonElement[],bool> done,string what)
        {var t=Stopwatch.StartNew();while(true){var o=await Do("wideband_overview",new{});if(done(Rows(o)))return(t.Elapsed.TotalSeconds,o);if(t.Elapsed.TotalSeconds>20)throw new Exception(what+" after 20 s: "+string.Join("; ",Rows(o).GroupBy(n=>State(n)+" "+n.GetProperty("problem")).Select(g=>g.Count()+" "+g.Key)));await Task.Delay(50);}}
        try
        {
            for(int i=0;;i++)try{await Do("status",new{});break;}catch(Exception e) when(i<50 && e is System.Net.Sockets.SocketException or IOException){await Task.Delay(200);}
            // One more that does not answer, and one without a token file. Neither may hold up the others.
            var asked=await Do("wideband_connect_many",new{nodes=Enumerable.Range(0,count+2).Select(i=>Node(i,"Standby")).ToArray()});var bad=asked.GetProperty("problems");
            T.Check(asked.GetProperty("requested").GetInt32()==count+2 && bad.GetArrayLength()==1 && bad[0].GetProperty("name").GetString()=="Node "+(count+2) && bad[0].GetProperty("error").GetString()!.Contains("not found"),"one refused: "+bad);
            var (connected,_)=await Until(n=>n.Count(x=>On(x) && State(x)=="standby" && x.GetProperty("rssi").ValueKind==JsonValueKind.Number)==count,"all in standby");
            string recording=Path.Combine(dir,"r");await Do("wideband_start_recording",new{directory=recording});
            await Do("wideband_connect_many",new{nodes=Enumerable.Range(0,count).Select(i=>Node(i,"DetectorLines")).ToArray()});var (started,_)=await Until(n=>n.Count(x=>x.GetProperty("score").ValueKind==JsonValueKind.Number)==count,"all report");
            host.Refresh();var cpu=host.TotalProcessorTime;var clock=Stopwatch.StartNew();double worst=0;int calls=0,size=0;JsonElement last=default;
            while(clock.Elapsed.TotalSeconds<seconds){var t=Stopwatch.StartNew();last=await Do("wideband_overview",new{});worst=Math.Max(worst,t.Elapsed.TotalSeconds);calls++;size=JsonSerializer.SerializeToUtf8Bytes(last).Length;await Task.Delay(Math.Max(1,200-(int)t.ElapsedMilliseconds));}
            host.Refresh();double cores=(host.TotalProcessorTime-cpu).TotalSeconds/clock.Elapsed.TotalSeconds,memory=host.WorkingSet64/1e6;var rows=Rows(last);
            T.Check(rows.Length==count+1 && rows.Count(On)==count,"all but the one that does not answer");T.Check(rows.Where(On).All(n=>n.GetProperty("gaps").GetInt64()==0 && n.GetProperty("missing_reports").GetInt64()==0),"no gap, no missing report");
            string[] alarms=rows.Where(n=>n.GetProperty("alarm").ValueKind==JsonValueKind.True).Select(n=>n.GetProperty("name").GetString()!).ToArray();T.Check(alarms.SequenceEqual(Enumerable.Range(0,count).Where(i=>i%10==3).Select(i=>"Node "+(i+1))),"alarms of the right nodes: "+string.Join(", ",alarms));
            T.Check(rows.Where(On).All(n=>(n.GetProperty("motor_hz").ValueKind==JsonValueKind.Number)==(n.GetProperty("alarm").ValueKind==JsonValueKind.True) && n.GetProperty("mode").GetString()=="DetectorLines"),"values of each node");var r=last.GetProperty("recording");T.Check(r.GetProperty("state").GetString()=="recording" && r.GetProperty("nodes").GetInt32()==count+1,"recording of all");
            await Do("wideband_connect_many",new{nodes=Enumerable.Range(0,count).Select(i=>Node(i,"Standby")).ToArray()});var (stopped,_)=await Until(n=>n.Count(x=>State(x)=="standby" && x.GetProperty("asleep").ValueKind==JsonValueKind.True && x.GetProperty("alarm").ValueKind==JsonValueKind.Null)==count,"all in standby again");
            await Do("wideband_stop_recording",new{});var left=Stopwatch.StartNew();var end=await Do("wideband_disconnect_many",new{names=Enumerable.Range(0,count+1).Select(i=>"Node "+(i+1)).Append("nobody").ToArray()});T.Check(Rows(end).Length==0,"all disconnected");double leaving=left.Elapsed.TotalSeconds;
            var archive=WidebandArchive.Open(recording);T.Check(archive.Problems.Count==0 && archive.Tracks.Count(t=>t.Reports>seconds*6)==count,"recording: "+archive.Tracks.Count+" "+string.Join("; ",archive.Problems.Take(3)));
            Console.WriteLine(FormattableString.Invariant($"  {count} nodes for {seconds:F0} s: all in standby after {connected:F1} s, all report after {started:F1} s, all stopped after {stopped:F1} s, all disconnected after {leaving:F1} s. Overview {size/1000} kB, longest call {1000*worst:F0} ms of {calls}. Service {cores:F2} cores, {memory:F0} MB."));
        }
        finally{try{await Do("shutdown",new{});if(!host.WaitForExit(15_000))host.Kill();}catch(Exception e) when(e is IOException or System.Net.Sockets.SocketException or ContractException or InvalidOperationException){if(!host.HasExited)host.Kill();}await Task.WhenAll(sims.Select(s=>s.DisposeAsync().AsTask()));}
        Directory.Delete(dir,true);
    }
    /// <summary>A long run has many sessions of the motor band. The newest must always be available for analysis.</summary>
    public static void Sessions()
    {
        var hub=new LiveHub();byte[] unit=new byte[16],busy=new byte[16];unit[0]=1;busy[0]=255;var taken=hub.Subscribe([Convert.ToHexString(unit)]);int blocks=0;
        void Session(byte[] id,ulong n){hub.Publish(Metadata.Json(1,unit,id,n,0,new{text="definition"},31_250,1));}
        void Data(byte[] id,ulong n){hub.Publish(new Frame(2,0,unit,id,n,0,4,31_250,1,0,0,3,2,new byte[48]));}
        Session(busy,0);
        for(int i=0;i<3000;i++){byte[] id=BitConverter.GetBytes(i+1).Concat(new byte[12]).ToArray();Session(id,0);Data(id,1);Data(busy,(ulong)i+1);while(taken.Take() is {} p){blocks++;T.Check(JsonDocument.Parse(p.Context).RootElement.GetProperty("metadata").GetArrayLength()==1,"definition kept for session "+i);}}
        T.Check(blocks==6000,"every block arrives: "+blocks);
    }
}
