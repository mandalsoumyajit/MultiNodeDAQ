using System.Diagnostics;
using System.Numerics;
using System.Threading.Channels;
using MultiNodeDAQ.Core;
using MultiNodeDAQ.Protocol;
namespace MultiNodeDAQ.Acquisition;

/// <summary>What the plots need: the last two seconds of samples, spectra of them and two minutes of detector and queue.
/// All levels are true amplitudes at the ADC, so those of the speed-controller band are twice what the node's band filter gives.</summary>
public sealed class WidebandView
{
    public const double KeepSeconds=2.4,HistorySeconds=120;
    private const double SpeedDb=6.020599913279624;
    private readonly object gate=new();
    private readonly List<(WidebandBlock Block,int[] X)>[] kept=Enumerable.Range(0,12).Select(_=>new List<(WidebandBlock,int[])>()).ToArray();
    private readonly Queue<(double Time,double Score,bool Alarm)> scores=[];
    private readonly Queue<(double Time,int Queued,bool Half)> queues=[];
    private readonly Dictionary<int,(Fourier Fft,double[] Window,Complex[] Work)> transforms=[];
    private WidebandReport? report,detailed;
    private WidebandState? state;
    private double rate;
    private int axes;
    private double fullScale=WidebandWire.FullScale;
    private WidebandMode? mode;
    private ulong newest,lastReport;
    private double origin=double.NaN,lastTime;  // time of sample 0, from the report that came fastest
    public void Begin(double sampleRate,int axisCount,double fullScaleVolts=WidebandWire.FullScale){lock(gate){if(sampleRate!=rate||axisCount!=axes)Clear();rate=sampleRate;axes=axisCount;fullScale=fullScaleVolts;}}
    public void Clear(){lock(gate){foreach(var k in kept)k.Clear();report=detailed=null;newest=0;}}
    public void Load(IEnumerable<(double Time,double Score,bool Alarm)> s,IEnumerable<(double Time,int Queued,bool Half)> q)
    {lock(gate){scores.Clear();queues.Clear();foreach(var x in s)scores.Enqueue(x);foreach(var x in q)queues.Enqueue(x);}}
    /// <param name="time">Seconds on any steady clock, for the two history plots. NaN adds nothing to them.</param>
    public void Add(object value,double time)
    {
        lock(gate)
        {
            if(value is WidebandNote n)
            {
                if(n.Details.TryGetProperty("hello",out var h) && h.ValueKind==System.Text.Json.JsonValueKind.Object)Begin(h.GetProperty("rate").GetDouble(),h.GetProperty("axes").GetInt32(),WidebandWire.FullScaleOf(h));
                if(n.Details.TryGetProperty("request",out var q) && Enum.TryParse<WidebandMode>(q.GetProperty("mode").GetString(),out var m))mode=m;
                if(n.Event=="settings"){Clear();origin=double.NaN;}return;
            }
            if(value is WidebandState s)
            {state=s;if(double.IsNaN(time))return;queues.Enqueue((time,s.Queued,s.Half));while(queues.Peek().Time<time-HistorySeconds)queues.Dequeue();return;}
            if(value is WidebandReport r)
            {
                report=r;if(r.Lines[0].Length+r.Lines[1].Length+r.Floor[0][0].Length>0)detailed=r;
                // Between alarms no bands come. The last ones must not stay on the screen as if they were live.
                if(mode==WidebandMode.DetectorBandsOnAlarm && r.First>newest+3*rate)foreach(var k in kept)k.Clear();
                if(double.IsNaN(time))return;
                // Reports from an outage arrive together. Each is shown at its own time.
                if(rate>0)
                {
                    double o=time-r.First/rate;origin=double.IsNaN(origin)||r.First<lastReport?o:Math.Min(origin+1e-4*Math.Max(0,time-lastTime),o); // follows clocks that differ
                    lastReport=r.First;lastTime=time;time=Math.Min(time,origin+r.First/rate);
                }
                scores.Enqueue((time,r.Score,r.Alarm));while(scores.Peek().Time<time-HistorySeconds)scores.Dequeue();return;
            }
            if(value is not WidebandBlock b)return;
            if(rate<=0 || mode is {} now && !new WidebandRequest(now).HasBlocks)return; // the node may still send some from before the change
            var list=kept[b.Source];
            if(b.End+(ulong)(10*rate)<newest || kept.Any(k=>k.Count>0 && (k[^1].Block.Band!=0)!=(b.Band!=0))){foreach(var k in kept)k.Clear();newest=0;} // new count or other content
            if(list.Count>0 && b.First<list[^1].Block.End)list.Clear();
            list.Add((b,WidebandCodec.Samples(b)));newest=Math.Max(newest,b.End);
            foreach(var k in kept){int old=0;while(old<k.Count && k[old].Block.End+(ulong)(KeepSeconds*rate)<newest)old++;if(old>0)k.RemoveRange(0,old);}
        }
    }
    /// <param name="spectrum">"bands" or "full" (all frequencies, only with all samples)</param>
    public object Snapshot(double seconds,int axis,string spectrum="bands",double now=double.NaN,int bins=600)
    {
        Wire.Check(double.IsFinite(seconds) && seconds is >=.002 and <=2 && axis is >=0 and <4 && spectrum is "bands" or "full","view of 2 ms to 2 s, axis 0 to 3, spectrum bands or full");
        lock(gate)
        {
            bool bands=kept.Any(k=>k.Count>0 && k[^1].Block.Band!=0),any=kept.Any(k=>k.Count>0);axis=Math.Min(axis,Math.Max(0,axes-1));
            return new
            {
                available=any||report is not null||state is not null,rate,axes,full_scale_volts=fullScale,content=!any?"none":bands?"bands":"samples",axis,
                wave=any?Wave(seconds,bands,bins):null,spectra=Spectra(axis,bands,any,spectrum=="full"),
                report=report is {} r?new{alarm=r.Alarm,number=r.Number,score=r.Score,control=r.Control,motor_hz=r.MotorHz,mains_hz=r.MainsHz,compute_ms=r.ComputeMs,missed=r.Missed,lines=r.Lines.Sum(l=>l.Length),centre_hz=WidebandWire.Centre(r.Band,rate)}:null,
                history=new
                {
                    score_time=scores.Select(s=>s.Time-End(now)).ToArray(),score=scores.Select(s=>s.Score).ToArray(),
                    queue_time=queues.Select(q=>q.Time-End(now)).ToArray(),queued=queues.Select(q=>q.Queued).ToArray(),half=queues.Select(q=>q.Half).ToArray(),limit=state?.Limit??888
                }
            };
        }
        double End(double t)=>double.IsNaN(t)?Math.Max(scores.Count>0?scores.Last().Time:0,queues.Count>0?queues.Last().Time:0):t;
    }
    private object Wave(double seconds,bool bands,int bins)
    {
        int channels=Math.Max(1,axes);
        // The axes arrive one after the other. Ends where all of them have data, unless one is missing for longer.
        ulong newest=Enumerable.Range(0,channels).Select(a=>kept[bands?3*a:a]).Where(k=>k.Count>0 && k[^1].Block.End+(ulong)(.05*rate)>=this.newest).Select(k=>k[^1].Block.End).DefaultIfEmpty(this.newest).Min();ulong length=(ulong)(seconds*rate),first=newest>length?newest-length:0;double width=(newest-first)/(double)bins;
        var low=new double?[channels][];var high=new double?[channels][];var rms=new double?[channels];int clipped=0;var gaps=new List<object>();
        for(int a=0;a<channels;a++)
        {
            var lo=low[a]=new double?[bins];var hi=high[a]=new double?[bins];double square=0,sum=0;long count=0;ulong cursor=first;
            foreach(var (b,x) in kept[bands?3*a:a])
            {
                if(b.End<=first||b.First>=newest)continue;
                if(b.First>cursor && (count>0||cursor>first)){if(a==0||gaps.Count==0)gaps.Add(new{start_ms=((double)cursor-newest)/rate*1000,length_ms=(b.First-cursor)/rate*1000});}
                cursor=b.End;
                for(int i=b.First>=first?0:(int)((first-b.First+(ulong)b.Step-1)/(ulong)b.Step);i<x.Length && b.First+(ulong)(i*b.Step)<newest;i++)
                {
                    double v=x[i];double p=(b.First+(ulong)(i*b.Step)-first)/width;int k=Math.Min(bins-1,(int)p),end=Math.Min(bins-1,(int)(p+(b.Step-1)/width)); // a wide step may span bins
                    for(;k<=end;k++){lo[k]=lo[k] is {} l?Math.Min(l,v):v;hi[k]=hi[k] is {} h?Math.Max(h,v):v;}
                    sum+=v;square+=v*v;count++;if(v is <=-8388608 or >=8388607)clipped++;
                }
            }
            // A channel may be up to one block behind the newest one. Longer than that is a gap.
            if(cursor+(ulong)(.02*rate)<newest && a==0 && count>0)gaps.Add(new{start_ms=((double)cursor-newest)/rate*1000,length_ms=(newest-cursor)/rate*1000});
            rms[a]=count>0?Math.Sqrt(Math.Max(0,square/count-sum/count*sum/count)):null;
        }
        return new{seconds=(newest-first)/rate,end_sample=newest.ToString(),content=bands?"motor band":"samples",half=kept[0].Count>0 && kept[0][^1].Block.Step==2,minimum=low,maximum=high,rms,clipped,gaps};
    }
    private object[] Spectra(int axis,bool bands,bool any,bool full)
    {
        var result=new List<object>();double centre=detailed is {} d?WidebandWire.Centre(d.Band,rate):kept.SelectMany(k=>k).FirstOrDefault(k=>k.Block.Band!=0).Block is {} b?WidebandWire.Centre(b.Band,rate):25_000; // nothing from the node tells its centre
        if(any && full && !bands){var s=Levels(kept[axis],null,out double df);result.Add(Panel("full",0,rate/2,s,0,df,axis));return result.ToArray();}
        double[]? motor=null,speed=null;double motorStep=1,speedStep=1,speedStart=0;
        if(any && bands){motor=Levels(kept[3*axis],null,out motorStep);speed=Levels(kept[3*axis+1],kept[3*axis+2],out speedStep);speedStart=centre-(speed?.Length??0)/2*speedStep;}
        else if(any){motor=speed=Levels(kept[axis],null,out motorStep);speedStep=motorStep;}
        result.Add(Panel("motor",0,11_000,motor,0,motorStep,axis));result.Add(Panel("speed",Math.Max(0,centre-11_000),centre+11_000,speed,speedStart,speedStep,axis));
        return result.ToArray();
    }
    /// <summary>Level of each frequency in dB re 1 code from the newest unbroken 0.26 s (Hann window), or null.</summary>
    private double[]? Levels(List<(WidebandBlock Block,int[] X)> x,List<(WidebandBlock Block,int[] X)>? imaginary,out double df)
    {
        df=1;
        for(int last=x.Count-1;last>=0;last--)
        {
            int step=x[last].Block.Step,size=step>2?8192:(rate>300_000?98_304:65_536)/step,need=size/x[last].X.Length,from=last-need+1;df=rate/step/size;
            if(from<0)return null;
            bool whole=true;for(int i=last;i>from && whole;i--)whole=x[i].Block.First==x[i-1].Block.End && x[i-1].Block.Step==step;
            if(!whole)continue;
            int other=0;if(imaginary is not null){other=imaginary.FindIndex(b=>b.Block.First==x[from].Block.First);if(other<0||other+need>imaginary.Count||imaginary[other+need-1].Block.First!=x[last].Block.First)continue;}
            if(!transforms.TryGetValue(size,out var t))
            {var w=Enumerable.Range(0,size).Select(i=>.5-.5*Math.Cos(2*Math.PI*i/size)).ToArray();transforms[size]=t=(new(size),w,new Complex[size]);}
            int n=x[last].X.Length;double scale=2/t.Window.Sum(); // also for the complex band, because the band filter halves its amplitude
            for(int i=0;i<need;i++)for(int k=0;k<n;k++){int p=i*n+k;double v=t.Window[p]*scale;t.Work[p]=new(v*x[from+i].X[k],imaginary is null?0:v*imaginary[other+i].X[k]);}
            t.Fft.Forward(t.Work);
            int bins=imaginary is null?size/2+1:size;var level=new double[bins];
            for(int i=0;i<bins;i++){var z=t.Work[imaginary is null?i:(i+size/2)%size];level[i]=10*Math.Log10(Math.Max(1e-12,z.Real*z.Real+z.Imaginary*z.Imaginary));}
            return level;
        }
        return null;
    }
    /// <summary>At most 800 points. Each is the highest level of its stretch, so that no line gets lost.</summary>
    private object Panel(string name,double from,double to,double[]? level,double start,double df,int axis)
    {
        var hz=new List<double>();var db=new List<double>();
        if(level is not null)
        {
            int a=Math.Max(0,(int)Math.Ceiling((from-start)/df)),b=Math.Min(level.Length-1,(int)((to-start)/df)),group=Math.Max(1,(b-a+800)/800);
            for(int i=a;i<=b;i+=group){int best=i;for(int k=i+1;k<Math.Min(i+group,b+1);k++)if(level[k]>level[best])best=k;hz.Add(start+best*df);db.Add(level[best]);}
        }
        var lines=new List<object>();var floorHz=new List<double>();var floorDb=new List<double>();
        if(detailed is {} r && axis<r.Axes)for(int k=0;k<2;k++)
        {
            double up=k==1?SpeedDb:0,bin=rate/r.Step/8192,origin=k==1?WidebandWire.Centre(r.Band,rate)-4096*bin:0;
            foreach(var l in r.Lines[k])if(l.Hz>=from && l.Hz<=to)lines.Add(new{hz=l.Hz,db=l.LevelDb[axis]+up,surprise=l.Surprise});
            if(name=="full" || (name=="speed")==(k==1))for(int i=0;i<r.Floor[k][axis].Length;i++)
            {double f=origin+((k==1?WidebandWire.SpeedFloorBin:0)+64*i+31.5)*bin;if(r.Floor[k][axis][i]>-30 && f>=from && f<=to){floorHz.Add(f);floorDb.Add(r.Floor[k][axis][i]+up);}} // -30 is "not measured or less"
        }
        return new{name,from_hz=from,to_hz=to,resolution_hz=df,measured=level is not null,hz,db,lines,floor_hz=floorHz,floor_db=floorDb};
    }
}

/// <summary>Decodes for the display and the SCF worker beside the receiver. If it falls behind, it skips and counts.</summary>
public sealed class WidebandDecoder : IAsyncDisposable
{
    private readonly Channel<WidebandItem> queue;
    private readonly Task run;
    private readonly WidebandNode node;
    private readonly WidebandMotorFeed feed;
    private long skipped;
    public WidebandView View {get;}=new();
    public WidebandDecoder(WidebandNode node,LiveHub live)
    {
        this.node=node;feed=new(live,node);queue=Channel.CreateBounded<WidebandItem>(new BoundedChannelOptions(1024){FullMode=BoundedChannelFullMode.DropOldest,SingleReader=true},_=>Interlocked.Increment(ref skipped));
        run=Task.Run(Run);node.Attach(Offer,"display");
    }
    public string MotorSession=>feed.Session;
    public long Skipped=>Interlocked.Read(ref skipped);
    public double Now=>Stopwatch.GetTimestamp()/(double)Stopwatch.Frequency;
    private void Offer(WidebandItem i)=>queue.Writer.TryWrite(i);
    private async Task Run()
    {
        await foreach(var i in queue.Reader.ReadAllAsync())
            try{View.Add(i.Value,i.Arrived/(double)Stopwatch.Frequency);feed.Add(i.Value);}catch(ContractException){Interlocked.Increment(ref skipped);} // cannot be unpacked, although its CRC is right
    }
    public async ValueTask DisposeAsync(){node.Detach(Offer);queue.Writer.TryComplete();await run;}
}

/// <summary>Gives the motor band to the present interface for analysis, as frames of three axes at 31,250 S/s.
/// The sample numbers count band outputs. A gap leaves numbers out, so that the worker starts a new window.</summary>
public sealed class WidebandMotorFeed(LiveHub live,WidebandNode node)
{
    /// <summary>Session under which the worker reports its results.</summary>
    public string Session=>Convert.ToHexString(session);
    private readonly byte[] unit=Convert.FromHexString(WidebandBands.UnitOf(node.Name));
    private byte[] session=[];
    private double rate;
    private int axes,step;
    private uint config;
    private ulong sequence,last;
    private readonly BandFilter?[] filters=new BandFilter?[4];
    private readonly ulong[] next=new ulong[4];
    private readonly SortedDictionary<ulong,int>[] held=Enumerable.Range(0,4).Select(_=>new SortedDictionary<ulong,int>()).ToArray();
    private const int Rows=512;
    private void Begin()
    {
        session=Guid.NewGuid().ToByteArray();sequence=0;last=0;foreach(var h in held)h.Clear();Array.Clear(filters);step=rate>300_000?12:8;config=1;
        uint whole=(uint)Math.Round(rate/step);var state=new{state="sampling",next_sample="0"};
        live.Publish(Metadata.Json(1,unit,session,sequence++,0,new{firmware="wideband-node",protocol=1,synthetic=false,axes=new[]{"X","Y","Z"},encodings=new[]{2},capabilities=Array.Empty<string>(),label=node.Name+", motor band",state=state.state,state.next_sample},whole,config));
        live.Publish(Metadata.Json(5,unit,session,sequence++,0,new{request_id="1",ok=true,state="sampling",effective_sample="0",error=(string?)null,
            details=new{config=new{id=config,sample_rate_hz=whole,encoding=2,synthetic=false,band="motor, 0 to 11 kHz",exact_sample_rate_hz=rate/step,axes_present=axes}}},whole,config));
    }
    public void Add(object value)
    {
        if(value is WidebandNote n)
        {
            if(n.Details.TryGetProperty("hello",out var h) && h.ValueKind==System.Text.Json.JsonValueKind.Object){rate=h.GetProperty("rate").GetDouble();axes=Math.Min(3,h.GetProperty("axes").GetInt32());}
            if(n.Event=="settings")session=[];return;
        }
        if(value is not WidebandBlock b || rate<=0)return;
        if(session.Length==0 || b.First+(ulong)(10*rate)<last)Begin();
        last=Math.Max(last,b.First);
        if(b.Band!=0){if(b.Source%3!=0||b.Source/3>=axes)return;var y=WidebandCodec.Samples(b);for(int i=0;i<y.Length;i++)held[b.Source/3][b.First/(ulong)step+(ulong)i]=y[i];}
        else
        {
            if(b.Source>=axes)return;
            if(b.Step!=1){filters[b.Source]=null;return;} // the filter needs the full rate
            var f=filters[b.Source]??=new BandFilter(step,100);if(b.First!=next[b.Source])f.Reset();next[b.Source]=b.End;
            var y=new List<int>(300);if(f.Add(WidebandCodec.Samples(b),b.First,y) is {} first)for(int i=0;i<y.Count;i++)held[b.Source][first/(ulong)step+(ulong)i]=y[i];
        }
        while(Take());
    }
    /// <summary>Sends the next run of rows that all axes have, and drops what can no longer be completed.</summary>
    private bool Take()
    {
        if(Enumerable.Range(0,axes).Any(a=>held[a].Count==0)){for(int a=0;a<axes;a++)while(held[a].Count>4*Rows)held[a].Remove(held[a].First().Key);return false;}
        ulong start=Enumerable.Range(0,axes).Max(a=>held[a].First().Key);
        for(int a=0;a<axes;a++)while(held[a].Count>0 && held[a].First().Key<start)held[a].Remove(held[a].First().Key);
        if(Enumerable.Range(0,axes).Any(a=>held[a].Count<Rows))return false;
        int count=0;while(count<Rows && Enumerable.Range(0,axes).All(a=>held[a].ContainsKey(start+(ulong)count)))count++;
        if(count==0)return true; // the axes disagree, look again from the next start
        byte[] payload=new byte[12*count];
        for(int i=0;i<count;i++)for(int a=0;a<axes;a++){ulong k=start+(ulong)i;Wire.P32(payload,12*i+4*a,(uint)held[a][k]);held[a].Remove(k);}
        live.Publish(new Frame(2,0,unit,session,sequence++,start,(uint)count,(uint)Math.Round(rate/step),config,0,0,3,2,payload));return true;
    }
}
