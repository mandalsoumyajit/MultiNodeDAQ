using System.Diagnostics;
using System.Text.Json;
using MultiNodeDAQ.Protocol;
using MultiNodeDAQ.Recording;
using MultiNodeDAQ.Simulator;

/// <summary>Three axes at full rate without packing, through the real service, with recording and plots five times a second.</summary>
static class LoadTest
{
    internal static string Host()
    {
        // Next to a copied test program, or from the build folder
        string near=Path.Combine(AppContext.BaseDirectory,"host","MultiNodeDAQ.Host.exe");return File.Exists(near)?near:Path.GetFullPath("src/MultiNodeDAQ.Host/bin/Release/net10.0/MultiNodeDAQ.Host.exe");
    }
    public static async Task Run(double minutes,int count)
    {
        string dir=Path.GetFullPath($".artifacts/wideband/load-{DateTime.Now:yyyyMMdd-HHmmss}");Directory.CreateDirectory(dir);string file=Path.Combine(dir,"token.txt"),secret=Guid.NewGuid().ToString("N")+Guid.NewGuid().ToString("N");File.WriteAllText(file,WidebandSimulator.TestToken);
        double need=minutes*60*count*2.4e6+5e9;Wire.Check(new DriveInfo(Path.GetPathRoot(dir)!).AvailableFreeSpace>need,$"needs {need/1e9:F0} GB of free disk space");
        var signal=new WidebandSignal("loud");var nodes=Enumerable.Range(0,count).Select(_=>new WidebandSimulator(new("loud"),signal:signal)).ToArray();foreach(var n in nodes)n.Start();
        var probe=new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback,0);probe.Start();int port=((System.Net.IPEndPoint)probe.LocalEndpoint).Port;probe.Stop();
        var info=new ProcessStartInfo(Host()){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true,WorkingDirectory=dir};info.Environment["MULTINODEDAQ_IPC_TOKEN"]=secret;foreach(string a in new[]{"--port","0","--ipc-port",port.ToString()})info.ArgumentList.Add(a);
        using var host=Process.Start(info)!;host.OutputDataReceived+=(_,_)=>{};host.ErrorDataReceived+=(_,e)=>{if(e.Data is {} t)Console.Error.WriteLine(t);};host.BeginOutputReadLine();host.BeginErrorReadLine();
        Task<JsonElement> Do(string op,object args)=>ServiceTests.Call(port,secret,op,args);
        try
        {
            for(int i=0;;i++)try{await Do("status",new{});break;}catch(Exception e) when(i<50 && e is System.Net.Sockets.SocketException or IOException){await Task.Delay(200);}
            for(int i=0;i<count;i++)await Do("wideband_connect",new{name="node "+(i+1),host="127.0.0.1",port=nodes[i].Port,token_file=file,mode="DetectorAndSamples",rate="Full",packed=false});
            await Do("wideband_start_recording",new{directory=Path.Combine(dir,"recording")});var clock=Stopwatch.StartNew();double next=0,worstCall=0,mbit=0;int views=0;long peakQueue=0;JsonElement status=default;var memory=new List<double>();var cpu=host.TotalProcessorTime;
            while(clock.Elapsed.TotalMinutes<minutes)
            {
                var call=Stopwatch.StartNew();var v=await Do("wideband_view",new{name="node "+(views%count+1),seconds=2.0,axis=views%3,spectrum=views%2==0?"bands":"full"});worstCall=Math.Max(worstCall,call.Elapsed.TotalSeconds);T.Check(v.GetProperty("view").GetProperty("available").GetBoolean()||views<20,"view");views++;
                if(clock.Elapsed.TotalSeconds>=next)
                {
                    next+=minutes>5?60:10;status=await Do("wideband_status",new{});host.Refresh();memory.Add(host.WorkingSet64/1e6);var r=status.GetProperty("recording");peakQueue=Math.Max(peakQueue,r.GetProperty("peak_queued_bytes").GetInt64());
                    var n=status.GetProperty("nodes").EnumerateArray().Select(x=>x.GetProperty("node")).ToArray();mbit=n.Average(x=>x.GetProperty("mbit_per_second").GetDouble());
                    Console.WriteLine($"{clock.Elapsed.TotalMinutes,6:F1} min  {string.Join("  ",n.Select(x=>$"{x.GetProperty("mbit_per_second").GetDouble():F1} Mbit/s, gaps {x.GetProperty("gaps")}, silence {x.GetProperty("longest_silence_seconds").GetDouble():F3} s, work {x.GetProperty("longest_processing_seconds").GetDouble():F3} s, node queue peak {(x.GetProperty("gateway") is {ValueKind:JsonValueKind.Object} g?g.GetProperty("peak").GetInt32():0)}"))}, disk queue peak {peakQueue/1e6:F2} MB, memory {memory[^1]:F0} MB");
                    T.Check(r.GetProperty("state").GetString()=="recording","recording runs: "+r);
                }
                await Task.Delay(Math.Max(1,200-(int)call.ElapsedMilliseconds));
            }
            host.Refresh();double load=(host.TotalProcessorTime-cpu).TotalSeconds/clock.Elapsed.TotalSeconds;status=await Do("wideband_status",new{});await Do("wideband_stop_recording",new{});
            foreach(var x in status.GetProperty("nodes").EnumerateArray())
            {
                var n=x.GetProperty("node");T.Check(n.GetProperty("gaps").GetInt64()==0 && n.GetProperty("connections").GetInt64()==1 && n.GetProperty("missing_reports").GetInt64()==0,"no gap: "+n);
                T.Check(n.GetProperty("longest_silence_seconds").GetDouble()<.5 && n.GetProperty("longest_processing_seconds").GetDouble()<.5,"no pause above 0.5 s: "+n);T.Check(n.GetProperty("mbit_per_second").GetDouble() is >17 and <22,"rate");
            }
            var checking=Stopwatch.StartNew();var archive=WidebandArchive.Open(Path.Combine(dir,"recording"));T.Check(archive.Problems.Count==0 && archive.Tracks.Count==count && archive.Tracks.All(t=>t.Gaps.Count==0 && t.Seconds>minutes*60-5),"recording: "+string.Join("; ",archive.Problems));
            long size=Directory.GetFiles(Path.Combine(dir,"recording"),"*.wblog").Sum(f=>new FileInfo(f).Length);
            // Memory may settle during the first part. After that it must not grow steadily.
            if(memory.Count>=10)T.Check(memory.TakeLast(memory.Count/4).Average()<memory.Skip(memory.Count/4).Take(memory.Count/4).Average()*1.2+20,"memory does not grow: "+string.Join(" ",memory.Select(m=>m.ToString("F0"))));
            string text=JsonSerializer.Serialize(new{minutes,nodes=count,mbit_per_second_each=mbit,recorded_gb=size/1e9,seconds_recorded=archive.Tracks.Select(t=>t.Seconds),cores=load,peak_disk_queue_mb=peakQueue/1e6,views,longest_view_seconds=worstCall,memory_mb=memory.Max(),check_seconds=checking.Elapsed.TotalSeconds,status},new JsonSerializerOptions{WriteIndented=true});
            File.WriteAllText(Path.Combine(dir,"result.json"),text);Directory.Delete(Path.Combine(dir,"recording"),true);
            Console.WriteLine($"PASS: {minutes} min, {count} node(s) at {mbit:F1} Mbit/s, {size/1e9:F2} GB recorded and checked, {load:F2} cores, longest view {worstCall:F2} s. {dir}");
        }
        finally{try{await Do("shutdown",new{});if(!host.WaitForExit(15_000))host.Kill();}catch(Exception e) when(e is IOException or System.Net.Sockets.SocketException or ContractException or InvalidOperationException){if(!host.HasExited)host.Kill();}foreach(var n in nodes)await n.DisposeAsync();}
    }
}
