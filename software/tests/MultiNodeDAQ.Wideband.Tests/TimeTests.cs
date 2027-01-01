using System.Diagnostics;
using System.Text.Json;
using MultiNodeDAQ.Acquisition;
using MultiNodeDAQ.Protocol;
using MultiNodeDAQ.Recording;
using MultiNodeDAQ.Simulator;

/// <summary>The PC time of data from nodes whose clocks differ. The simulation knows the true time.</summary>
static class TimeTests
{
    public static async Task Run(string python){Fit();await Together(python);}
    private static byte[] Hello(string mode)=>WidebandNote.Create("connected",new{request=new{mode},hello=new{rate=250_000}}).Raw;
    private static WidebandReport Report(ulong tick,uint number)=>new(false,number,tick/192,tick,0,8,3,0,0,0,60,36.5,0,[[],[]],[],[]);

    /// <summary>An hour of reports with the delays of a real link: some milliseconds, sometimes 100 ms, and outages after which everything arrives at once.</summary>
    private static void Fit()
    {
        double worstEarly=0,worstLater=0,worstRead=0;
        Parallel.ForEach(from ppm in new[]{-100.0,-30,0,60,100} from every in new[]{.131072,1.048576} select (ppm,every),c=>
        {
            var random=new Random((int)(c.ppm*10+c.every*1000));WidebandTime live=new(),read=new(true);var true_=new List<(double Node,double Pc)>();double early=0,later=0;
            live.Follow(WidebandNote.Parse(Hello("DetectorLines")));read.Follow(WidebandNote.Parse(Hello("DetectorLines")));
            double start=1000+50*random.NextDouble(),free=0;uint number=0;
            for(double t=.3;t<3600;t+=c.every)
            {
                // The oscillator of the node also wanders by 2 ppm with the temperature, over 40 minutes.
                double node=t*(1+c.ppm*1e-6)+2e-6*2400/(2*Math.PI)*(1-Math.Cos(2*Math.PI*t/2400)),pc=start+t;
                double arrives=pc+.262144+WidebandTime.ReportDelay+.0365+.0005-.004*Math.Log(1-random.NextDouble())+(random.Next(50)==0?.1*random.NextDouble():0);
                if(t%600>590)arrives=Math.Max(arrives,start+t-t%600+601); // 10 s without a link
                free=arrives=Math.Max(free,arrives);var r=Report((ulong)(node*48e6),++number);
                live.Add(r,arrives);read.Follow(r);if(live.Fastest() is {} f)read.Add(f.Node,f.Pc);true_.Add((node,pc));
                double error=Math.Abs(live.Pc(0,node)!.Value-pc);if(t>120)later=Math.Max(later,error);else if(t>10)early=Math.Max(early,error);
            }
            double after=true_.Where(x=>x.Node>10).Max(x=>Math.Abs(read.Pc(0,x.Node)!.Value-x.Pc));T.Check(live.Run==0 && read.Run==0,"one run");
            lock(typeof(TimeTests)){worstEarly=Math.Max(worstEarly,early);worstLater=Math.Max(worstLater,later);worstRead=Math.Max(worstRead,after);}
        });
        Console.WriteLine(FormattableString.Invariant($"  clock fit, worst error in an hour: {1000*worstEarly:F1} ms in the first two minutes, {1000*worstLater:F1} ms later, {1000*worstRead:F1} ms from a recording"));
        T.Check(worstEarly<.01 && worstLater<.005 && worstRead<.01,"clock fit");
        // Standby, a restart without it, and a mode with blocks
        var w=new WidebandTime(true);w.Follow(WidebandNote.Parse(Hello("DetectorLines")));T.Check(w.Run==-1 && w.Pc(0,1) is null && w.Fastest() is null,"nothing known before the first data");
        ulong At(double s)=>(ulong)(s*48e6);void Feed(double from,double zero){for(int i=0;i<50;i++)w.Add(Report(At(from+i*.131),(uint)i),zero+from+i*.131+.262144+WidebandTime.ReportDelay+.0365);}
        Feed(0,100);Feed(20,100);T.Check(w.Run==0,"a pause is no restart");Feed(.1,200);T.Check(w.Run==1 && Math.Abs(w.Pc(0,3)!.Value-103)<1e-4 && Math.Abs(w.Pc(1,3)!.Value-203)<1e-4,"restart of the clock");
        w.Follow(WidebandNote.Parse(Hello("Standby")));w.Follow(WidebandNote.Parse(Hello("DetectorLines")));T.Check(w.Run==1,"still the old run in standby");Feed(30,300);T.Check(w.Run==2 && Math.Abs(w.Pc(2,31)!.Value-331)<1e-4,"new run after standby, also with a higher count");
        w.Follow(WidebandNote.Parse(Hello("DetectorAndSamples")));Feed(40,300.5);T.Check(w.Run==2 && Math.Abs(w.Pc(2,41)!.Value-341)<1e-4,"reports beside samples do not count");
    }
    private static async Task Together(string python)
    {
        string dir=Path.GetFullPath($".artifacts/wideband/time-{Guid.NewGuid().ToString("N")[..8]}");var signal=new WidebandSignal();
        (WidebandMode Mode,double Ppm,bool Again)[] plan=[(WidebandMode.DetectorLines,90,false),(WidebandMode.DetectorLines,-70,true),(WidebandMode.DetectorAndBands,-90,false),(WidebandMode.DetectorAndSamples,60,false),(WidebandMode.DetectorBandsOnAlarm,40,false)];
        var sims=plan.Select(p=>new WidebandSimulator(new(AlarmFrom:3,ClockPpm:p.Ppm,JitterMs:4,Faults:p.Mode==WidebandMode.DetectorAndBands?[new(7,"stall",1.5)]:null),signal:signal)).ToArray();var nodes=new List<WidebandNode>();
        var got=plan.Select(_=>new List<(WidebandReport Report,double True,double Live)>()).ToArray();var newest=new ulong[plan.Length];
        await using(var recording=new WidebandRecording(new(dir)))
        {
            for(int i=0;i<plan.Length;i++)
            {
                int k=i;sims[i].Start();var node=StreamTests.Connect(sims[i].Port,new(plan[i].Mode));nodes.Add(node);var w=recording.Add("Node "+(i+1));var own=new WidebandTime();
                node.Attach(x=>{own.Add(x.Value,x.Arrived/(double)Stopwatch.Frequency);if(x.Value is WidebandReport r){lock(got[k])got[k].Add((r,sims[k].TrueTime(r.Tick),own.Pc(own.Run,WidebandTime.First(r.Tick))??double.NaN));Interlocked.Exchange(ref newest[k],r.Tick);}},"test");node.Attach(x=>w.Offer(x.Raw),"recording_started");
                node.Start();await Task.Delay(300*i); // so that their counters begin at different times
            }
            await Task.Delay(4000);int before=got[1].Count;nodes[1].Change(new(WidebandMode.Standby));await Task.Delay(1200);nodes[1].Change(new(WidebandMode.DetectorLines));await Task.Delay(6500);
            for(int i=0;i<nodes.Count;i++)
            {
                JsonElement o;ulong tick;do{tick=Interlocked.Read(ref newest[i]);o=StreamTests.Json(nodes[i].Overview());}while(tick!=Interlocked.Read(ref newest[i]));
                double shown=(o.GetProperty("report_time").GetDateTimeOffset()-DateTimeOffset.UtcNow).TotalSeconds+Stopwatch.GetTimestamp()/(double)Stopwatch.Frequency;T.Check(Math.Abs(shown-sims[i].TrueTime(tick+4096*8*192))<.01,$"time in the overview, node {i+1}: {1000*(shown-sims[i].TrueTime(tick+4096*8*192)):F1} ms");
                if(i!=1)T.Check(o.GetProperty("alarm_began").ValueKind==JsonValueKind.String,"begin of the alarm");
            }
            T.Check(got[1].Count>before+20 && got[1][^1].Report.Tick<got[1][before-1].Report.Tick+(ulong)(4*48e6),"node 2 counts from 0 again");
            foreach(var n in nodes)await n.DisposeAsync();await recording.CompleteAsync();
        }
        var archive=WidebandArchive.Open(dir);T.Check(archive.Problems.Count==0 && archive.Tracks.Count==plan.Length,"recording: "+string.Join("; ",archive.Problems));
        double utc=(DateTimeOffset.UtcNow-DateTimeOffset.UnixEpoch).TotalSeconds-Stopwatch.GetTimestamp()/(double)Stopwatch.Frequency;double worst=0,least=0,most=0;
        JsonElement other=default;if(python!=""){var info=T.Python(python,"check_times.py",dir);info.RedirectStandardOutput=true;using var p=Process.Start(info)!;var error=p.StandardError.ReadToEndAsync();string text=await p.StandardOutput.ReadToEndAsync();await p.WaitForExitAsync();T.Check(p.ExitCode==0,"Python reader: "+await error);other=JsonDocument.Parse(text).RootElement.Clone();}
        for(int i=0;i<plan.Length;i++)
        {
            var g=got[i];double live=g.Where(x=>x.Report.Tick>2*48e6).Max( // a run needs 2 s to find a fast record
                x=>Math.Abs(x.Live-x.True));T.Check(live<.01,$"node {i+1}, live: {1000*live:F1} ms");
            var t=archive.Tracks[i];var read=archive.Read(t,0,1e9).Where(x=>x.Value is WidebandReport).Select(x=>(WidebandReport)x.Value).ToArray();T.Check(read.Length==g.Count,"all reports recorded");
            var errors=t.Scores.Select((_,k)=>(t.TimeOfReport(k)!.Value-DateTimeOffset.UnixEpoch).TotalSeconds-utc-g[k].True).ToArray();least=Math.Min(least,errors.Min());most=Math.Max(most,errors.Max());worst=Math.Max(worst,live);
            T.Check(errors.All(e=>Math.Abs(e)<.01),$"node {i+1}, recording: {1000*errors.Min():F1} to {1000*errors.Max():F1} ms");
            double where=t.Scores[t.Scores.Count/2].Time;T.Check(Math.Abs(t.PositionOf(t.At(where)!.Value)!.Value-where)<.003 && Math.Abs((t.At(where)!.Value-t.TimeOfReport(t.Scores.Count/2)!.Value).TotalSeconds)<.003,"position of a time");
            if(python!=""){var d=other.GetProperty(t.Node).EnumerateArray().Select(x=>x.GetDouble()).ToArray();T.Check(d.Length==g.Count,"Python: number of reports");double apart=d.Select((x,k)=>Math.Abs(x-utc-g[k].True-errors[k])).Max();T.Check(apart<.003,$"Python and C# differ by {1000*apart:F2} ms at node {i+1}");}
        }
        Console.WriteLine(FormattableString.Invariant($"  {plan.Length} nodes, clocks up to {plan.Max(p=>p.Ppm)-plan.Min(p=>p.Ppm)} ppm apart: live at most {1000*worst:F1} ms off, from the recording {1000*least:F1} to {1000*most:F1} ms"));T.Check(most-least<.01,"all nodes agree within 10 ms");
        foreach(var s in sims)await s.DisposeAsync();Directory.Delete(dir,true);
    }
}
