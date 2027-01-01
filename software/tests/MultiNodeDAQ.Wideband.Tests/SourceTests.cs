using System.Diagnostics;
using System.Text.Json;
using MultiNodeDAQ.Acquisition;
using MultiNodeDAQ.Protocol;
using MultiNodeDAQ.Recording;
using MultiNodeDAQ.Simulator;

/// <summary>Detections of several nodes put together: one source, one track, and how far the position is off.</summary>
static class SourceTests
{
    public static async Task Run()
    {
        Lines();Load();await Task.WhenAll(Task.Run(Flights),Task.Run(Two),Task.Run(Others));await Service(); // on its own, because late data makes late times
    }
    private sealed record Spot(string Name,double X,double Y,double Late);
    private static Spot[] Grid(int side,double space,int seed=1){var r=new Random(seed);return Enumerable.Range(0,side*side).Select(i=>new Spot("N"+(i+1),(i%side-(side-1)/2.0)*space,(i/side-(side-1)/2.0)*space,r.NextDouble()*.131)).ToArray();}
    private const double Hop=.131072,Noise=7.5; // dB
    private static double Normal(Random r)=>Math.Sqrt(-2*Math.Log(1-r.NextDouble()))*Math.Cos(2*Math.PI*r.NextDouble());
    /// <summary>The detector of a node remembers: after a loud source is gone, its alarm stays for one or two seconds, and the motor frequency wanders.</summary>
    private sealed class Memory {public double Score,Motor;public uint Number;}
    private static WidebandHeard Heard(double time,IEnumerable<WidebandSource> sources,Random r,double clutter=0,Memory? memory=null)
    {
        double Floor(double hz)=>hz<12_500?Noise:Noise-6;var lines=new List<(double Hz,double Level)>();double motor=0,top=double.NegativeInfinity;
        foreach(var s in sources)foreach(var (hz,a) in s.Lines(time)){double level=20*Math.Log10(a*1.146*(hz<12_500?1:.5))+Normal(r);if(level>Floor(hz)+9.6){lines.Add((hz+.3*Normal(r),level));if(level>top){top=level;motor=s.MotorHz(time);}}}
        bool alarm=lines.Count>=6;if(memory is not null){memory.Score=.85*memory.Score+(alarm?50:0);if(alarm)memory.Motor=motor;else{memory.Motor*=1+.005*Normal(r);motor=memory.Motor;}alarm=memory.Score>35;memory.Number++;}
        for(int i=0;i<clutter;i++)lines.Add((300+r.NextDouble()*9500,Noise+10+4*r.NextDouble())); // noise that looks like lines, different at each node
        WidebandLine[] Band(bool low)=>lines.Where(l=>l.Hz<12_500==low).OrderByDescending(l=>l.Level).Take(24).OrderBy(l=>l.Hz).Select(l=>new WidebandLine(l.Hz,20,[l.Level-1.2,l.Level-7.2,l.Level-13.2],[0,0,0])).ToArray();
        double[][] Axes(int n,double v)=>Enumerable.Range(0,3).Select(_=>Enumerable.Repeat(v,n).ToArray()).ToArray();
        return new(time,new(alarm,memory?.Number??0,0,0,32768+96,8,3,memory?.Score??(alarm?160:3),2,alarm?motor:0,60,48,0,[Band(true),Band(false)],[Axes(41,Noise),Axes(53,Noise-6)],[]),250_000);
    }
    /// <summary>Plays the sources past the nodes and calls "each" five times a second.</summary>
    private static WidebandSources Play(Spot[] spots,WidebandFlight[] flights,double seconds,int seed,Action<double,WidebandSources>? each=null,bool placed=true,double clutter=3,double calibration=1)
    {
        var r=new Random(seed);var all=new WidebandSources();var sensitivity=spots.Select(_=>Math.Pow(10,calibration*Normal(r)/20)).ToArray();
        var heard=spots.Select((s,i)=>flights.Select(f=>f.Heard(s.X,s.Y,sensitivity[i])).ToArray()).ToArray();var history=spots.Select(_=>new Queue<WidebandHeard>()).ToArray();var next=spots.Select(s=>s.Late).ToArray();var memory=spots.Select(_=>new Memory()).ToArray();
        for(double now=.2;now<seconds;now+=.2)
        {
            for(int i=0;i<spots.Length;i++)while(next[i]+.18<=now){history[i].Enqueue(Heard(next[i],heard[i],r,clutter,memory[i]));if(history[i].Count>16)history[i].Dequeue();next[i]+=Hop;}
            all.Update(spots.Select((s,i)=>new WidebandEar(s.Name,placed?new(s.X,s.Y):null,history[i].ToArray())),now);each?.Invoke(now,all);
        }
        return all;
    }
    private static void Lines()
    {
        var r=new Random(1);WidebandSource S(double hz,double gain=1)=>new(_=>hz,_=>gain);WidebandHeard[] N(double late,double step,params WidebandSource[] s)=>Enumerable.Range(0,8).Select(i=>Heard(late+i*step,s,r,3)).ToArray();
        var a=N(0,Hop,S(700));var c=WidebandSources.Compare(a,N(.06,Hop,S(700,.1)));T.Check(c.Same && Math.Abs(c.Level+20)<1.5,$"same source, 20 dB weaker: {c}");
        c=WidebandSources.Compare(a,N(.06,Hop,S(715)));T.Check(!c.Same && c.Limit<-25,$"another motor frequency: {c}");c=WidebandSources.Compare(a,N(.06,Hop));T.Check(!c.Same && c.Limit is <-25 and >-45,$"a node that hears nothing: {c}");
        T.Check(!WidebandSources.Compare(a,N(3,Hop,S(700))).Same && WidebandSources.Compare(a,N(3,Hop,S(700))).Limit is null,"another time");T.Check(WidebandSources.Compare(a,[]) is {Same:false,Limit:null},"no report");
        var both=N(.03,Hop,S(700,.5),S(880,.25));c=WidebandSources.Compare(a,both);var d=WidebandSources.Compare(N(0,Hop,S(880)),both);T.Check(c.Same && d.Same && c.Follows && !d.Follows,$"a node that hears two sources follows one of them: {c}, {d}");
        // Each of the two nodes is near to another source and hears the other one weakly
        var left=N(0,Hop,S(700),S(880,.05));var right=N(.05,Hop,S(700,.05),S(880));c=WidebandSources.Compare(left,right);T.Check(!c.Follows && (!c.Same || c.Level<-20),$"nodes near different sources: {c}");
        T.Reject(()=>new WidebandPlace(double.NaN,0).Check(),"position that is no number");T.Reject(()=>new WidebandPlace(0,0,100).Check(),"correction");
    }
    private static (double Median,double Ninety) Errors(List<double> e){e.Sort();return(e[e.Count/2],e[e.Count*9/10]);}
    private static void Flights()
    {
        foreach(var (space,low,high,most) in new[]{(30.0,8.0,15.0,8.0),(30,20,30,12),(50,10,20,14)})
        {
            var results=Enumerable.Range(0,24).AsParallel().Select(k=>
            {
                var r=new Random(100+k);var spots=Grid(5,space,k);double turn=2*Math.PI*r.NextDouble(),side=(r.NextDouble()-.5)*2*space,z=low+(high-low)*r.NextDouble(),hz=450+300*r.NextDouble(),reach=3.2*space,speed=2*reach/24;double cx=Math.Cos(turn),sx=Math.Sin(turn);
                var f=new WidebandFlight(t=>{double s=-reach+speed*t;return(s*cx-side*sx,s*sx+side*cx,z);},t=>hz+10*Math.Sin(t/5));var errors=new List<double>();int inside=0,even=0,shown=0,nodes=0;
                var all=Play(spots,[f],26,k,(now,s)=>{foreach(var t in s.Current)if(t.Last==now){shown++;nodes+=t.Found.Members.Length;if(t.Found.Even)even++;if(t.Found is {X:{} x,Y:{} y,Radius:{} radius}){var p=f.At(t.Found.Time-.5);if(Math.Abs(p.X)>2*space||Math.Abs(p.Y)>2*space)continue;double e=Math.Sqrt((x-p.X)*(x-p.X)+(y-p.Y)*(y-p.Y));errors.Add(e);if(e<radius)inside++;}}});
                return(Tracks:all.Current.Count+all.Ended.Count,errors,inside,even,shown,nodes);
            }).ToArray();
            var (median,ninety)=Errors(results.SelectMany(x=>x.errors).ToList());int n=results.Sum(x=>x.errors.Count),shown=results.Sum(x=>x.shown);double within=results.Sum(x=>x.inside)/(double)n;
            Console.WriteLine(FormattableString.Invariant($"  nodes {space} m apart, source {low}-{high} m above: {results.Length} flights, {results.Sum(x=>x.Tracks)} tracks, {results.Sum(x=>x.nodes)/(double)shown:F1} nodes hear it, position off by {median:F1} m (90%: {ninety:F1} m), {within:P0} within the stated distance, {results.Sum(x=>x.even)} of {shown} taken for a distant source"));
            T.Check(results.All(x=>x.Tracks==1),"one track for each flight: "+string.Join(" ",results.Select(x=>x.Tracks)));T.Check(median<most && within>.55,$"position: {median:F1} m, {within:P0}");T.Check(results.Sum(x=>x.even)<.02*shown,"near sources are not taken for distant ones");
        }
    }
    /// <summary>Two sources that cross the same nodes.</summary>
    private static void Two()
    {
        var counts=Enumerable.Range(0,16).AsParallel().Select(k=>
        {
            var f=new WidebandFlight(t=>(-60+5*t,10,12),_=>520+k);var g=new WidebandFlight(t=>(60-5*t,-15+k,15),t=>610+k+3*Math.Sin(t/3));int two=0,times=0;
            var all=Play(Grid(5,30,k),[f,g],24,k,(now,s)=>{if(now<3)return;times++;if(s.Current.Count(t=>t.Last==now)==2)two++;});var tracks=all.Current.Concat(all.Ended).OrderByDescending(t=>t.Path.Count).ToArray();
            bool straight=tracks.Length==2 && tracks.All(t=>t.Path.Count>20 && Math.Abs(t.Path[^3].X-t.Path[2].X)>60);return(tracks.Length,Share:two/(double)times,straight);
        }).ToArray();
        Console.WriteLine($"  two sources cross: {string.Join(" ",counts.Select(c=>c.Length))} tracks, both seen {counts.Average(c=>c.Share):P0} of the time");// Right above the same node, one of them may be hidden for so long that it gets a new number.
        T.Check(counts.Count(c=>c.Length==2 && c.straight)>=15 && counts.All(c=>c.Length<=3),"two tracks that keep their direction: "+string.Join(" ",counts.Select(c=>c.Length+(c.straight?"":"?"))));
    }
    private static void Others()
    {
        // Equally strong everywhere
        var far=new WidebandFlight(_=>(4000,0,10),_=>500);var spots=Grid(4,30);int seen=0,even=0,placed=0;var loud=spots.Select(s=>1.0).ToArray();
        var all=Play(spots,[new WidebandFlight(_=>(4000,0,0),_=>500)],6,1);T.Check(all.Current.Count==0,"nothing to hear from a weak distant source");
        var r=new Random(4);var sources=new WidebandSources();var history=spots.Select(_=>new List<WidebandHeard>()).ToArray();var gain=spots.Select(_=>Math.Pow(10,.5*Normal(r)/20)).ToArray();
        for(int i=0;i<40;i++){for(int n=0;n<spots.Length;n++)history[n].Add(Heard(spots[n].Late+i*Hop,[new(_=>500,_=>.3*gain[n])],r,3));sources.Update(spots.Select((s,n)=>new WidebandEar(s.Name,new(s.X,s.Y),history[n].TakeLast(16).ToArray())),(i+2)*Hop);foreach(var t in sources.Current){seen++;if(t.Found.Even)even++;if(t.Found.X is not null)placed++;}}
        T.Check(seen>20 && sources.Current.Count==1 && even>.9*seen && placed<.1*seen,$"equally strong everywhere: {even} of {seen}, {placed} with a position");
        // Without positions, and single nodes with something of their own
        var f=new WidebandFlight(t=>(-60+5*t,5,12),_=>520);all=Play(Grid(5,30),[f],20,3,placed:false);T.Check(all.Current.Count+all.Ended.Count==1 && all.Current.Concat(all.Ended).Single().Path.Count==0,"without positions: the nodes, but no place");
        var single=Enumerable.Range(0,3).Select(i=>new WidebandFlight(_=>(-30+30*i+2,-30+30*i,1.5),_=>500+37*i)).ToArray();all=Play(Grid(3,30),single,6,5);
        T.Check(all.Current.Count==3 && all.Current.All(t=>t.Nodes.Contains("N1")||t.Nodes.Contains("N5")||t.Nodes.Contains("N9")),"three different small sources stay apart: "+string.Join(" | ",all.Current.Select(t=>string.Join(",",t.Nodes))));
        // One node loses the source at once, while the others go on hearing it. What is left of its alarm is no second source
        int extra=0;for(int k=0;k<12;k++)
        {
            var near=Grid(2,20,k).Append(new Spot("M",0,0,.05)).ToArray();var mixed=new Random(k);var steady=new WidebandFlight(_=>(4,3,9),_=>700);var notes=near.Select(_=>new List<WidebandHeard>()).ToArray();var minds=near.Select(_=>new Memory()).ToArray();var joint=new WidebandSources();
            for(int i=0;i<110;i++){for(int n=0;n<near.Length;n++){var own=steady.Heard(near[n].X,near[n].Y);if(n==4 && i%50>=25)own=new(_=>700,_=>0);notes[n].Add(Heard(near[n].Late+i*Hop,[own],mixed,3,minds[n]));}joint.Update(near.Select((s,n)=>new WidebandEar(s.Name,new(s.X,s.Y),notes[n].TakeLast(16).ToArray())),(i+2)*Hop);}
            extra+=joint.Current.Count+joint.Ended.Count-1;
        }
        T.Check(extra==0,$"a node that loses the source makes no second one: {extra} in 12 runs");
        // Gone for two seconds, and gone for five
        foreach(var (gap,tracks) in new[]{(3.0,1),(8,2)}){var on=new WidebandFlight(_=>(5,5,12),_=>520,To:6);var again=new WidebandFlight(_=>(8,5,12),_=>530,From:6+gap);all=Play(Grid(3,30),[on,again],20,6);T.Check(all.Current.Count+all.Ended.Count==tracks,$"away for {gap} s: {all.Current.Count+all.Ended.Count} tracks");}
    }
    private static void Load()
    {
        var spots=Grid(18,30);var flights=Enumerable.Range(0,6).Select(k=>new WidebandFlight(t=>(-200+80*k+4*t,-150+60*k,12),_=>420+45*k)).ToArray();double worst=0,sum=0;int n=0;var clock=new Stopwatch();var r=new Random(1);
        var heard=spots.Select(s=>flights.Select(f=>f.Heard(s.X,s.Y)).ToArray()).ToArray();var all=new WidebandSources();var ears=spots.Select((s,i)=>new WidebandEar(s.Name,new(s.X,s.Y),Enumerable.Range(0,16).Select(k=>Heard(s.Late+k*Hop,heard[i],r,3)).ToArray())).ToArray();
        for(int i=0;i<10;i++){clock.Restart();all.Update(ears,2.4);if(i>1){worst=Math.Max(worst,clock.Elapsed.TotalMilliseconds);sum+=clock.Elapsed.TotalMilliseconds;n++;}}
        Console.WriteLine(FormattableString.Invariant($"  {spots.Length} nodes and {all.Current.Count} sources: {sum/n:F0} ms for each update, at most {worst:F0} ms"));T.Check(all.Current.Count==6 && sum/n<100,$"six sources among {spots.Length} nodes: {all.Current.Count}, {sum/n:F0} ms");
    }
    /// <summary>The same through the service: nine simulated nodes with clocks and delays of their own, a source that flies past, a lost connection, and the recording.</summary>
    private static async Task Service()
    {
        string dir=Path.GetFullPath($".artifacts/wideband/sources-{Guid.NewGuid().ToString("N")[..8]}");Directory.CreateDirectory(dir);string token=Path.Combine(dir,"token.txt");File.WriteAllText(token,WidebandSimulator.TestToken);
        var flight=new WidebandFlight(t=>(-70+8*t,6,12),t=>600+8*Math.Sin(t/3));var signal=new WidebandSignal();double At(int i,bool x)=>((x?i%3:i/3)-1)*30;
        var sims=Enumerable.Range(0,9).Select(i=>new WidebandSimulator(new(Sources:[flight.Heard(At(i,true),At(i,false))],ClockPpm:i*37%160-80,JitterMs:4,Seed:i+1),signal:signal)).ToArray();var clock=Stopwatch.StartNew();foreach(var s in sims)s.Start();
        await using(var hub=new WidebandHub(new()))
        {
            async Task<JsonElement> Do(string op,object a)=>StreamTests.Json(await hub.Call(op,StreamTests.Json(a))??throw new Exception("unknown operation "+op));
            await Do("wideband_connect_many",new{nodes=Enumerable.Range(0,9).Select(i=>new{name="N"+(i+1),host="127.0.0.1",port=sims[i].Port,token_file=token,mode="DetectorLines",x_m=At(i,true),y_m=At(i,false)}).ToArray()});await Do("wideband_start_recording",new{directory=Path.Combine(dir,"r")});
            var errors=new List<double>();double worst=0;var ids=new HashSet<int>();int most=0,with=0;bool cut=false;
            while(clock.Elapsed.TotalSeconds<17)
            {
                await Task.Delay(200);if(!cut && clock.Elapsed.TotalSeconds>8){cut=true;sims[4].Disturb("disconnect");}
                var now=(await Do("wideband_sources",new{})).GetProperty("current").EnumerateArray().ToArray();most=Math.Max(most,now.Length);
                foreach(var t in now)
                {
                    var s=t.GetProperty("source");ids.Add(s.GetProperty("id").GetInt32());if(s.GetProperty("x_m").ValueKind!=JsonValueKind.Number)continue;with++;
                    double seconds=clock.Elapsed.TotalSeconds-(DateTimeOffset.UtcNow-s.GetProperty("time").GetDateTimeOffset()).TotalSeconds-.5;var p=flight.At(seconds);if(Math.Abs(p.X)>45)continue;double e=Math.Sqrt(Math.Pow(s.GetProperty("x_m").GetDouble()-p.X,2)+Math.Pow(s.GetProperty("y_m").GetDouble()-p.Y,2));errors.Add(e);worst=Math.Max(worst,e-s.GetProperty("radius_m").GetDouble());
                }
            }
            var (median,ninety)=Errors(errors);var all=await Do("wideband_sources",new{});var one=all.GetProperty("current").EnumerateArray().Concat(all.GetProperty("ended").EnumerateArray()).First();
            T.Check(ids.Count==1 && most==1,$"one track through the service: {ids.Count}, at most {most} at a time");T.Check(errors.Count>30 && median<8 && worst<12,$"position through the service: {median:F1} m of {errors.Count}, at worst {worst:F1} m beyond the stated distance");
            T.Check(one.GetProperty("all_nodes").GetArrayLength()>=7 && one.GetProperty("path").GetArrayLength()>=18,"way and nodes: "+one);
            var overview=(await Do("wideband_overview",new{})).GetProperty("nodes").EnumerateArray().ToArray();T.Check(overview.All(n=>n.GetProperty("missing_reports").GetInt64()==0) && overview[0].GetProperty("x_m").GetDouble()==-30,"no report lost");
            // Starting another mode leaves the position as it is, and null takes it away
            async Task<JsonElement> Node(object a){await Do("wideband_connect",a);return (await Do("wideband_overview",new{})).GetProperty("nodes")[0].GetProperty("x_m");}
            T.Check((await Node(new{name="N1",host="127.0.0.1",port=sims[0].Port,mode="Standby"})).GetDouble()==-30 && (await Node(new{name="N1",host="127.0.0.1",port=sims[0].Port,mode="Standby",x_m=(double?)null,y_m=(double?)null})).ValueKind==JsonValueKind.Null,"position kept, then taken away");
            bool refused=false;try{await Do("wideband_connect",new{name="N1",host="127.0.0.1",port=sims[0].Port,mode="Standby",x_m=5});}catch(ContractException){refused=true;}T.Check(refused,"half a position is refused");
            await Do("wideband_stop_recording",new{});Console.WriteLine(FormattableString.Invariant($"  nine nodes at the service: one track, position off by {median:F1} m (90%: {ninety:F1} m), with one of them gone for a moment"));
        }
        var archive=WidebandArchive.Open(Path.Combine(dir,"r"));var notes=archive.Tracks.SelectMany(t=>archive.Read(t,0,1e9).Select(x=>x.Value)).OfType<WidebandNote>().Where(n=>n.Event=="source").ToArray();
        T.Check(archive.Problems.Count==0 && notes.Length is >=9 and <=20 && notes.Select(n=>n.Details.GetProperty("id").GetInt32()).Distinct().Count()==1,$"one note for each second in the recording: {notes.Length} {string.Join("; ",archive.Problems)}");
        foreach(var s in sims)await s.DisposeAsync();Directory.Delete(dir,true);
    }
}
