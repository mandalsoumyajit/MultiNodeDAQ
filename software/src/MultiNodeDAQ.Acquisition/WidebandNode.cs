using System.Diagnostics;
using System.Net.Sockets;
using MultiNodeDAQ.Protocol;
namespace MultiNodeDAQ.Acquisition;

public sealed record WidebandOptions(string Name,string Host,byte[] Token,WidebandRequest Request,int Port=WidebandWire.Port,
    double SilenceSeconds=4,double HelloSeconds=5,double ConnectSeconds=2,double RetrySeconds=.5);

/// <summary>One received record: a WidebandBlock, WidebandState, WidebandReport or WidebandNote. Arrived is a Stopwatch time.</summary>
public readonly record struct WidebandItem(object Value,long Arrived)
{
    public byte[] Raw=>Value switch{WidebandBlock b=>b.Raw,WidebandState s=>s.Raw,WidebandReport r=>r.Raw,WidebandNote n=>n.Raw,_=>throw new InvalidOperationException()};
}

/// <summary>Connection to one wideband node: reads, checks, finds gaps, reconnects. Consumers get every record
/// on the reading task and must only queue it, because the node's own queue covers no more than 2.7 s at 16 Mbit/s.</summary>
public sealed class WidebandNode : IAsyncDisposable
{
    private readonly object gate=new();
    private readonly CancellationTokenSource stop=new();
    private readonly List<Action<WidebandItem>> consumers=[];
    private WidebandOptions options;
    private CancellationTokenSource? connection;
    private Task? run;
    private WidebandLedger ledger=new();
    private WidebandHello? hello;
    private WidebandState? state;
    private WidebandReport? report;
    private readonly Queue<(uint Number,ulong First,ulong Tick)> lately=[];  // reports that the node may send again
    private uint? repeated;             // number of the last repeated report on this connection
    private bool returning;             // no new report yet on this connection
    private string status="connecting",problem="";
    private bool connected,changed;
    private long connects,damaged,bytes,records,reports,missingReports,repeatedReports,unexplained;
    private double longestSilence,longestWork;
    private long since,lastRecord;
    private readonly ulong[] good=new ulong[12],missing=new ulong[12];
    private readonly long[] gapCount=new long[12];
    private readonly Queue<(long Time,long Bytes)> rate=[];
    private readonly Queue<(long Slot,double Least)> delays=[];
    private double delay;
    private readonly Queue<WidebandGap> recent=[];
    private readonly List<WidebandGap> undecided=[];
    private uint droppedBefore;
    private bool brokenSince;           // a connection ended since the last state record
    public WidebandNode(WidebandOptions options){options.Request.Check();Wire.Check(options.Token.Length==WidebandWire.TokenSize,"access token must have 32 characters");Wire.Check(options.Name.Length is >=1 and <=64,"node name");this.options=options;}
    public string Name=>options.Name;
    public WidebandOptions Options{get{lock(gate)return options;}}
    public WidebandHello? Hello{get{lock(gate)return hello;}}
    public Guid Session {get;private set;}=Guid.NewGuid();
    public void Start(){since=Stopwatch.GetTimestamp();run=Task.Run(Run);}
    /// <summary>Adds a consumer. The first thing it gets is a note with what is known at this moment.</summary>
    public void Attach(Action<WidebandItem> consumer,string note)
    {lock(gate){consumer(new(WidebandNote.Create(note,Context()),Stopwatch.GetTimestamp()));consumers.Add(consumer);}}
    public void Detach(Action<WidebandItem> consumer){lock(gate)consumers.Remove(consumer);}
    /// <summary>Asks for another mode. This needs a new connection.</summary>
    public void Change(WidebandRequest request)
    {
        request.Check();lock(gate){if(options.Request==request)return;options=options with{Request=request};changed=true;connection?.Cancel();}
    }
    private object Context()=>new{node=options.Name,host=options.Host,port=options.Port,request=Describe(options.Request),
        hello=hello is null?null:new{rate=hello.Rate,axes=hello.Axes,queue_limit=hello.QueueLimit,detector=hello.Detector,spectra=hello.Spectra},connected,session=Session.ToString("N")};
    public static object Describe(WidebandRequest r)=>new{mode=r.Mode.ToString(),rate=r.Rate.ToString(),packed=r.Packed,centre_hz=r.CentreHz,mains_hz=r.MainsHz,queue_limit=r.QueueLimit,options=r.Options};
    private void Send(object value,long now){foreach(var c in consumers)c(new(value,now));}
    private void Note(string name,object details)=>Send(WidebandNote.Create(name,details),Stopwatch.GetTimestamp());

    private async Task Run()
    {
        try
        {
            while(!stop.IsCancellationRequested)
            {
                string reason;long began=Stopwatch.GetTimestamp();
                try{reason=await Connection();}
                catch(ContractException e){reason="damaged data: "+e.Message;lock(gate)damaged++;}
                catch(Exception e) when(e is SocketException or IOException or ObjectDisposedException){reason=e.Message;}
                catch(OperationCanceledException){reason="cancelled";}
                if(stop.IsCancellationRequested)break;
                lock(gate)
                {
                    if(connected){if(!changed)Note("disconnected",new{reason});brokenSince=true;since=Stopwatch.GetTimestamp();}
                    connected=false;status=changed?"changing mode":"reconnecting";problem=changed?"":reason;
                    if(changed)continue;
                }
                // After a minute without success the node is probably off, so ask less often.
                double wait=Stopwatch.GetElapsedTime(since).TotalSeconds>60?Math.Max(2,options.RetrySeconds):options.RetrySeconds;
                await Task.Delay(TimeSpan.FromSeconds(wait),stop.Token);
            }
        }
        catch(OperationCanceledException){}
    }
    private async Task<string> Connection()
    {
        WidebandOptions o;CancellationTokenSource own;
        lock(gate)
        {
            // A new mode takes effect here. Its first block may be of another kind, so nothing before it counts.
            if(changed){changed=false;Note("settings",Context());ledger=new();Session=Guid.NewGuid();report=null;undecided.Clear();}
            o=options;connection=own=CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        }
        using(own)
        try
        {
            using var client=new TcpClient();client.NoDelay=true;
            if(!await Within(o.ConnectSeconds,t=>client.ConnectAsync(o.Host,o.Port,t).AsTask(),own.Token))return "no answer from "+o.Host;
            var stream=client.GetStream();byte[] greeting=new byte[WidebandWire.HelloSize];int got=0;
            await stream.WriteAsync(WidebandWire.Request(o.Request,o.Token),own.Token);
            // The node leaves a dead connection for a new client after 2.5 s without an acknowledgement.
            bool closed=false;
            bool answered=await Within(o.HelloSeconds,async t=>{while(got<greeting.Length){int n=await stream.ReadAsync(greeting.AsMemory(got),t);if(n==0){closed=true;return;}got+=n;}},own.Token);
            if(!answered)return "connected, but the node does not start the stream";
            if(closed)return "the node refused: wrong access token, or its FPGA is not running";
            var h=WidebandWire.ParseHello(greeting);
            lock(gate)
            {
                hello=h;connected=true;status="streaming";problem="";connects++;state=null;returning=true;repeated=null;long now=Stopwatch.GetTimestamp();lastRecord=now;rate.Clear();delays.Clear();
                Note("connected",Context());
            }
            await Read(stream,o,own.Token);return "the node closed the connection";
        }
        catch(TimeoutException){return $"nothing received for {o.SilenceSeconds:G3} s";}
        finally{lock(gate)connection=null;}
    }
    private static async Task<bool> Within(double seconds,Func<CancellationToken,Task> action,CancellationToken token)
    {
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(token);limit.CancelAfter(TimeSpan.FromSeconds(seconds));
        try{await action(limit.Token);return true;}catch(OperationCanceledException) when(!token.IsCancellationRequested){return false;}
    }
    private async Task Read(NetworkStream stream,WidebandOptions o,CancellationToken token)
    {
        byte[] buffer=new byte[1<<18];int start=0,end=0;
        while(true)
        {
            if(buffer.Length-end<WidebandNote.MaxLength/64){buffer.AsSpan(start,end-start).CopyTo(buffer);end-=start;start=0;}
            long asked=Stopwatch.GetTimestamp();int n=0;
            if(!await Within(o.SilenceSeconds,async t=>n=await stream.ReadAsync(buffer.AsMemory(end),t),token)){lock(gate)longestSilence=Math.Max(longestSilence,o.SilenceSeconds);throw new TimeoutException();}
            long now=Stopwatch.GetTimestamp();if(n==0)return;
            end+=n;
            while(true)
            {
                int length=WidebandWire.RecordLength(buffer.AsSpan(start,end-start));if(length==0 || length>end-start)break;
                byte[] raw=buffer.AsSpan(start,length).ToArray();start+=length;Take(raw,now);
            }
            double silent=Stopwatch.GetElapsedTime(asked,now).TotalSeconds,work=Stopwatch.GetElapsedTime(now).TotalSeconds;
            lock(gate){longestSilence=Math.Max(longestSilence,silent);longestWork=Math.Max(longestWork,work);}
        }
    }
    private void Take(byte[] raw,long now)
    {
        lock(gate)
        {
            records++;bytes+=raw.Length;lastRecord=now;rate.Enqueue((now,raw.Length));
            while(Stopwatch.GetElapsedTime(rate.Peek().Time,now).TotalSeconds>2)rate.Dequeue();
            switch(raw[0])
            {
                case (byte)'S':
                {
                    var b=WidebandWire.ParseBlock(raw);Send(b,now);
                    if(ledger.Add(b) is {} gap)Gap(gap);
                    good[b.Source]+=(ulong)(b.Samples*b.Step);Delay(b,now);break;
                }
                case (byte)'G':
                {
                    var s=WidebandWire.ParseState(raw);Send(s,now);state=s;
                    foreach(var g in undecided)Count(g.Cause=="gateway" && !brokenSince && s.Dropped==droppedBefore?g with{Cause="not sent"}:g);
                    undecided.Clear();brokenSince=false;droppedBefore=s.Dropped;
                    Note("time",new{stopwatch_ns=((UInt128)now*1_000_000_000/(ulong)Stopwatch.Frequency).ToString()});break;
                }
                default:
                {
                    var r=WidebandWire.ParseReport(raw);var key=(r.Number,r.First,r.Tick);
                    // After a return the node repeats what the last connection did not acknowledge. That says nothing new.
                    // Their numbers rise. A lower one means that the node has started again.
                    if(returning && lately.Contains(key) && !(r.Number<=repeated)){repeated=r.Number;repeatedReports++;break;}
                    returning=false;lately.Enqueue(key);if(lately.Count>160)lately.Dequeue();
                    Send(r,now);reports++;
                    // Short reports leave most frames out on purpose.
                    if(options.Request.Mode!=WidebandMode.DetectorBrief && report is {} p && r.Number>p.Number && r.Tick>p.Tick)missingReports+=r.Number-p.Number-1;
                    report=r;break;
                }
            }
        }
    }
    private void Gap(WidebandGap g)
    {
        if(g.Samples is null)Session=Guid.NewGuid();
        // Between alarms the node leaves blocks out without counting them. The next state record tells the two cases apart.
        if(options.Request.Mode==WidebandMode.DetectorBandsOnAlarm && undecided.Count<1024)undecided.Add(g);else Count(g);
    }
    private void Count(WidebandGap g)
    {
        if(g.Cause!="not sent"){gapCount[g.Source]++;missing[g.Source]+=(ulong)(g.Samples??0);if(g.Cause is "unexplained" or "backwards")unexplained++;}
        recent.Enqueue(g);while(recent.Count>256)recent.Dequeue();
        Note("gap",new{source=g.Source,before_block=g.Before,start=g.Start.ToString(),samples=g.Samples,ticks=g.Ticks,skipped_blocks=g.Skipped,cause=g.Cause});
    }
    /// <summary>Delay above the fastest block of the last five minutes. The clocks are not synchronised, so only this difference is known.</summary>
    private void Delay(WidebandBlock b,long now)
    {
        double late=now/(double)Stopwatch.Frequency-(b.Tick/WidebandWire.TickHz+b.Samples*b.Step/(double)hello!.Rate);long slot=now/(10*Stopwatch.Frequency);
        if(delays.Count==0 || delays.Last().Slot!=slot)delays.Enqueue((slot,late));
        else if(late<delays.Last().Least){var all=delays.ToArray();all[^1]=(slot,late);delays.Clear();foreach(var d in all)delays.Enqueue(d);}
        while(delays.Peek().Slot<slot-30)delays.Dequeue();
        delay=late-delays.Min(d=>d.Least);if(Math.Abs(delay)>3600)delays.Clear();
    }
    public object Snapshot()
    {
        lock(gate)
        {
            long now=Stopwatch.GetTimestamp();int worst=Enumerable.Range(0,12).MaxBy(i=>missing[i]*1024+(ulong)gapCount[i]);
            double seconds=rate.Count>1?Math.Max(.25,Stopwatch.GetElapsedTime(rate.Peek().Time,now).TotalSeconds):1;
            return new
            {
                name=options.Name,host=options.Host,port=options.Port,status,problem,connected,session=Session.ToString("N"),unit=WidebandBands.UnitOf(options.Name),request=Describe(options.Request),
                rate=hello?.Rate,axes=hello?.Axes,detector=hello?.Detector,spectra=hello?.Spectra,
                mbit_per_second=connected?rate.Sum(r=>r.Bytes)*8e-6/seconds:0,age_seconds=lastRecord==0?(double?)null:Stopwatch.GetElapsedTime(lastRecord,now).TotalSeconds,
                delay_ms=connected?delay*1000:(double?)null,connections=connects,damaged_records=damaged,records,bytes,longest_silence_seconds=longestSilence,longest_processing_seconds=longestWork,
                gaps=gapCount[worst],missing_samples=missing[worst],received_samples=good.Max(),unexplained_gaps=unexplained,
                last_gap=recent.LastOrDefault(g=>g.Cause!="not sent") is {} g?new{samples=g.Samples,cause=g.Cause,ms=hello is null?null:g.Samples*1000.0/hello.Rate}:null,
                reports,missing_reports=missingReports,repeated_reports=repeatedReports,alarm=report?.Alarm,score=report?.Score,
                gateway=state is {} s?new{rssi=s.Rssi,queued=s.Queued,limit=s.Limit,peak=s.Peak,half=s.Half,power_dbm=s.PowerDbm,dropped=s.Dropped,fpga_skipped=s.Lost,bad=s.Bad,retries=s.Retries,resyncs=s.Resyncs,links=s.Links,channel=s.Channel,refused=s.Refused,memory_kb=s.MemoryKb,memory_low_kb=s.MemoryLowKb,uptime_seconds=s.UptimeMs/1000.0,stream_load=s.StreamLoad,spectra_load=s.SpectraLoad}:null
            };
        }
    }
    public async ValueTask DisposeAsync(){stop.Cancel();if(run is not null)await run;lock(gate)Note("stopped",new{node=options.Name});stop.Dispose();}
}
