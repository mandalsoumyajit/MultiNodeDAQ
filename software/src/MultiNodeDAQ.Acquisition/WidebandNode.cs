using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using MultiNodeDAQ.Protocol;
namespace MultiNodeDAQ.Acquisition;

public sealed record WidebandOptions(string Name,string Host,byte[] Token,WidebandRequest Request,int Port=WidebandWire.Port,
    double SilenceSeconds=4,double HelloSeconds=5,double ConnectSeconds=2,double RetrySeconds=.5,WidebandPlace? Place=null,string? Id=null);
/// <summary>What the search for nodes needs to know about a connection. Address is null if only a name is known.</summary>
internal sealed record WidebandLink(WidebandOptions Options,bool Connected,long Connects,double DownSeconds,string? Address,bool Asleep,bool Listen,bool Rarely);

/// <summary>One received record: a WidebandBlock, WidebandState, WidebandReport, WidebandStatus or WidebandNote. Arrived is a Stopwatch time.</summary>
public readonly record struct WidebandItem(object Value,long Arrived)
{
    public byte[] Raw=>Value switch{WidebandBlock b=>b.Raw,WidebandState s=>s.Raw,WidebandReport r=>r.Raw,WidebandStatus s=>s.Raw,WidebandNote n=>n.Raw,_=>throw new InvalidOperationException()};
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
    private Action? goodbye;            // ends the connection in order, without losing what is on its way
    private bool extra;private long extraSince; // the service has added the bands to what the user asked for
    private double level=double.NegativeInfinity; // of the lines in an alarm, in dB
    private WidebandRequest? running;   // what the node was last asked for
    private byte alarms;private long lasting; // the last eight reports, one bit each, and the time when an alarm was last seen to last
    private double? wantedSince;private int old; // blocks were asked for from a node that sent none, and the number of older ones left out
    private Task? run;
    private WidebandLedger ledger=new();
    private WidebandHello? hello;
    private WidebandState? state;
    private WidebandReport? report;
    private WidebandStatus? power;       // state of the whole node, also in standby
    private long powerTime;
    private int powerCount;             // since the connection
    private long alarmed;               // time of the last report with an alarm
    private bool knowsStandby;          // the node has confirmed standby, so it also knows status records
    private readonly Queue<(uint Number,ulong First,ulong Tick)> lately=[];  // reports that the node may send again
    private uint? repeated;             // number of the last repeated report on this connection
    private bool returning;             // no new report yet on this connection
    private string status="connecting",problem="";
    private bool connected,changed;
    private string hold="";             // why this address must not be used now
    private string? remote;             // address behind the name
    // Deep sleep. Times are of the steady PC clock in seconds.
    private bool asleep;                // the node has accepted the order, and has not been seen awake since
    private int interval,checkIns,refused;
    private double ordered,nextCheckIn,answered;
    private double? checkedIn;
    private long connects,losses,damaged,bytes,records,reports,missingReports,repeatedReports,unexplained;
    private double longestSilence,longestWork;
    private long since,lastRecord;
    private readonly ulong[] good=new ulong[12],missing=new ulong[12];
    private readonly long[] gapCount=new long[12];
    private readonly Queue<(long Time,long Bytes)> rate=[];
    private readonly WidebandTime time=new();
    private double? delay;              // of the last record, above the usual one
    private double? alarmBegan;         // middle of the first report of the last alarm, on the PC clock
    private readonly Queue<WidebandHeard> heard=[]; // the last reports, for the comparison with other nodes
    private readonly Queue<WidebandGap> recent=[];
    private readonly List<WidebandGap> undecided=[];
    private int channel;                // of the Wi-Fi, 0 until the node has told it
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
        request.Check();lock(gate){if(options.Request==request)return;var before=Effective;options=options with{Request=request};extra&=request.Mode==WidebandMode.DetectorLines;if(Effective!=before)Renew();}
    }
    /// <summary>Tells where the node stands. Null if this is not known.</summary>
    public void Put(WidebandPlace? place){place?.Check();lock(gate)options=options with{Place=place};}
    internal WidebandLink Link()
    {
        lock(gate)
        {
            double now=Seconds(Stopwatch.GetTimestamp());
            return new(options,connected,connects,connected?0:Stopwatch.GetElapsedTime(since).TotalSeconds,remote??(IPAddress.TryParse(options.Host,out var a)?a.ToString():null),asleep,asleep && now>nextCheckIn-.15*interval-5-CheckInSeconds,asleep && now>nextCheckIn+interval+3600);
        }
    }
    /// <summary>How long the node is awake at a check-in: joining the Wi-Fi and 20 s in which it can be reached.</summary>
    private const double CheckInSeconds=23;
    /// <summary>A check-in without an access point is repeated after 10 minutes at the latest, so one that fails is no reason for a warning.</summary>
    public static bool Overdue(double now,double next,int interval)=>now>next+Math.Min(interval,600)+90;
    /// <summary>The node sleeps as it should, and nobody wants anything from it.</summary>
    private bool Sleeps=>asleep && options.Request.SleepSeconds==interval;
    /// <summary>A sleeping node has answered with its token: it checks in, or something else has woken it.</summary>
    internal void Seen(WidebandAnswer a)
    {
        lock(gate)
        {
            if(!asleep || a.Heard<ordered+3 || a.Heard<=answered)return;answered=a.Heard;double start=a.Heard-a.Node.UptimeMs/1000.0;
            if(a.Node.WillSleep)
            {
                nextCheckIn=start+CheckInSeconds+interval;if(checkedIn is {} c && start-c<5)return;
                checkedIn=start;checkIns++;Note("check_in",new{number=checkIns,next=Utc(nextCheckIn)});return;
            }
            // A reset, a new battery or another program. From now on it is a node in standby like any other.
            asleep=false;Note("awake",new{uptime_seconds=a.Node.UptimeMs/1000.0});
            if(options.Request.SleepSeconds>0){options=options with{Request=options.Request with{SleepSeconds=0}};Renew();}
        }
    }
    /// <summary>Null for a node that is not in deep sleep and should not be.</summary>
    private object? Sleep()
    {
        if(!asleep && options.Request.SleepSeconds==0)return null;double now=Seconds(Stopwatch.GetTimestamp());
        return new{asleep,seconds=asleep?interval:options.Request.SleepSeconds,wanted=options.Request.SleepSeconds>0,check_ins=checkIns,last_check_in=Utc(checkedIn),next_check_in=asleep?Utc(nextCheckIn):null,overdue=asleep && Overdue(now,nextCheckIn,interval)};
    }
    /// <summary>The identity of the node is known from now on.</summary>
    internal void Identify(string id){lock(gate){options=options with{Id=id};Note("identity",new{id});}}
    /// <summary>The same node has another address now.</summary>
    internal void Move(string host,int port)
    {
        lock(gate){Note("moved",new{from=new{host=options.Host,port=options.Port},to=new{host,port}});options=options with{Host=host,Port=port};remote=null;hold="";since=Stopwatch.GetTimestamp();Leave();}
    }
    /// <summary>Another node has the address of this one. An empty reason ends the wait.</summary>
    internal void Hold(string why){lock(gate){if(hold==why)return;hold=why;if(why!=""){Note("address_in_use",new{reason=why});Leave();}}}
    /// <summary>If connected, this was another node, and its data count as another stream.</summary>
    private void Leave(){if(connected)Renew();else connection?.Cancel();}
    /// <summary>The last reports, or null if the node sends none that can be compared. Short reports have no lines.</summary>
    internal WidebandEar? Ear(){lock(gate)return connected && options.Request.Detects && options.Request.Mode!=WidebandMode.DetectorBrief && heard.Count>0?new(options.Name,options.Place,heard.ToArray()):null;}
    /// <summary>Writes a note into the recording of this node.</summary>
    internal void Tell(string name,object details){lock(gate)if(connected)Note(name,details);}
    /// <summary>Adds the bands to the reports, or takes them away again. The detector of the node goes on.</summary>
    public void GiveBands(bool give){lock(gate){if(extra==give || give && options.Request.Mode!=WidebandMode.DetectorLines)return;extra=give;extraSince=Stopwatch.GetTimestamp();Renew();}}
    private WidebandRequest Effective=>extra?options.Request with{Mode=WidebandMode.DetectorAndBands}:options.Request;
    private void Renew(){changed=true;if(goodbye is null)connection?.Cancel();else goodbye();}
    /// <summary>Whether the detector of the node goes on from one request to the other, with the numbers of its reports.</summary>
    private static bool SameReports(WidebandRequest? a,WidebandRequest b)=>a is not null && a.Detects && b.Detects && a.CentreHz==b.CentreHz && a.MainsHz==b.MainsHz && (a.Mode==WidebandMode.DetectorBrief)==(b.Mode==WidebandMode.DetectorBrief);
    internal WidebandLoad Load()
    {
        lock(gate)
        {
            long now=Stopwatch.GetTimestamp();int? rssi=state?.Rssi??power?.Rssi;
            return new(options.Name,channel,options.Request,hello?.Axes??3,lasting==0?double.PositiveInfinity:Stopwatch.GetElapsedTime(lasting,now).TotalSeconds,level,rssi<new WidebandRequest(WidebandMode.DetectorAndBands).WeakBelow,extra?Stopwatch.GetElapsedTime(extraSince,now).TotalSeconds:null,Mbit(now));
        }
    }
    private object Context()=>new{node=options.Name,id=options.Id,host=options.Host,port=options.Port,request=Describe(Effective),bands_by_service=extra,
        hello=hello is null?null:new{rate=hello.Rate,axes=hello.Axes,queue_limit=hello.QueueLimit,detector=hello.Detector,spectra=hello.Spectra,full_scale_volts=hello.FullScale},connected,session=Session.ToString("N")};
    public static object Describe(WidebandRequest r)=>new{mode=r.Mode.ToString(),rate=r.Rate.ToString(),packed=r.Packed,centre_hz=r.CentreHz,mains_hz=r.MainsHz,queue_limit=r.QueueLimit,options=r.Options,sleep_seconds=r.SleepSeconds};
    private static double Seconds(long stopwatch)=>stopwatch/(double)Stopwatch.Frequency;
    /// <summary>UTC for a time of the steady PC clock.</summary>
    internal static DateTimeOffset? Utc(double? pc)=>pc is {} t?DateTimeOffset.UtcNow.AddSeconds(t-Seconds(Stopwatch.GetTimestamp())):null;
    private void Send(object value,long now){if(time.Add(value,Seconds(now)) is {} late)delay=late;foreach(var c in consumers)c(new(value,now));}
    private void Note(string name,object details)=>Send(WidebandNote.Create(name,details),Stopwatch.GetTimestamp());

    private async Task Run()
    {
        try
        {
            while(!stop.IsCancellationRequested)
            {
                bool wait,order;lock(gate){order=options.Request.SleepSeconds>0;wait=Sleeps || hold!="";if(Sleeps){status="asleep";problem="";}else if(wait){status="waiting";problem=hold;}else if(asleep)Awaits();}
                if(wait){await Task.Delay(200,stop.Token);continue;}
                string? reason;
                try{reason=order?await Order():await Connection();if(reason is null)continue;}
                catch(ContractException e){reason="damaged data: "+e.Message;lock(gate)damaged++;}
                catch(Exception e) when(e is SocketException or IOException or ObjectDisposedException){reason=e.Message;}
                catch(OperationCanceledException){reason="cancelled";}
                if(stop.IsCancellationRequested)break;
                lock(gate)
                {
                    if(connected){if(!changed){losses++;Note("disconnected",new{reason});}brokenSince=true;since=Stopwatch.GetTimestamp();}
                    connected=false;power=null;powerCount=0;status=changed?"changing mode":"reconnecting";problem=changed?"":reason;
                    if(changed)continue;if(asleep)Awaits();
                }
                // After a minute without success the node is probably off, so ask less often.
                double pause=Stopwatch.GetElapsedTime(since).TotalSeconds>60?Math.Max(2,options.RetrySeconds):options.RetrySeconds;
                await Task.Delay(TimeSpan.FromSeconds(pause),stop.Token);
            }
        }
        catch(OperationCanceledException){}
    }
    private void Awaits(){status="waiting";problem="the node sleeps until its next check-in";}
    /// <summary>Sends the node into deep sleep. Returns null when it has confirmed this.</summary>
    private async Task<string?> Order()
    {
        WidebandOptions o;CancellationTokenSource own;
        lock(gate){if(changed){changed=false;refused=0;Note("settings",Context());}running=null;o=options;connection=own=CancellationTokenSource.CreateLinkedTokenSource(stop.Token);if(!asleep)status="going to sleep";}
        using(own)
        try
        {
            using var client=new TcpClient();client.NoDelay=true;
            if(!await Within(o.ConnectSeconds,t=>client.ConnectAsync(o.Host,o.Port,t).AsTask(),own.Token))return "no answer from "+o.Host;
            var stream=client.GetStream();byte[] answer=new byte[WidebandWire.SleepAnswerSize];int got=0;bool closed=false;await stream.WriteAsync(WidebandWire.SleepOrder(o.Request.SleepSeconds,o.Token),own.Token);
            // The FPGA goes to sleep first, which takes up to 3.5 s.
            if(!await Within(o.HelloSeconds,async t=>{while(got<answer.Length){int n=await stream.ReadAsync(answer.AsMemory(got),t);if(n==0){closed=true;return;}got+=n;}},own.Token))return "connected, but the node does not answer";
            if(closed)
            {
                string why="the node refused: wrong access token, or its firmware has no deep sleep";bool again;lock(gate){again=++refused<3;if(!again){status="stopped";problem=why;}}
                if(!again)await Task.Delay(Timeout.Infinite,own.Token);
                return why;
            }
            if(WidebandWire.ParseSleepAnswer(answer) is {Length:>0} no)return no;
            lock(gate){asleep=true;interval=o.Request.SleepSeconds;checkIns=refused=0;checkedIn=null;answered=ordered=Seconds(Stopwatch.GetTimestamp());nextCheckIn=ordered+interval;since=Stopwatch.GetTimestamp();knowsStandby=true;Note("asleep",new{seconds=interval});}
            return null;
        }
        finally{lock(gate)connection=null;}
    }
    private async Task<string?> Connection()
    {
        WidebandOptions o;CancellationTokenSource own;bool tell;
        lock(gate)
        {
            // A new mode takes effect here. Its first block may be of another kind, so nothing before it counts.
            if(changed){changed=false;Note("settings",Context());ledger=new();Session=Guid.NewGuid();if(!SameReports(running,Effective)){report=null;alarms=0;heard.Clear();}wantedSince=SameReports(running,Effective) && !running!.HasBlocks && Effective.HasBlocks?Seconds(Stopwatch.GetTimestamp()):null;old=0;undecided.Clear();}
            running=Effective;o=options with{Request=running};tell=knowsStandby;connection=own=CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        }
        using(own)
        try
        {
            using var client=new TcpClient();client.NoDelay=true;
            if(!await Within(o.ConnectSeconds,t=>client.ConnectAsync(o.Host,o.Port,t).AsTask(),own.Token))return "no answer from "+o.Host;
            lock(gate)if(options.Host==o.Host)remote=client.Client.RemoteEndPoint is IPEndPoint p?(p.Address.IsIPv4MappedToIPv6?p.Address.MapToIPv4():p.Address).ToString():null;
            var stream=client.GetStream();byte[] greeting=new byte[WidebandWire.HelloSize];int got=0;
            await stream.WriteAsync(WidebandWire.Request(o.Request,o.Token,tell),own.Token);
            // The node leaves a dead connection for a new client after 2.5 s without an acknowledgement.
            bool closed=false;
            bool answered=await Within(o.HelloSeconds,async t=>{while(got<greeting.Length){int n=await stream.ReadAsync(greeting.AsMemory(got),t);if(n==0){closed=true;return;}got+=n;}},own.Token);
            if(!answered)return "connected, but the node does not start the stream";
            if(closed)return "the node refused: wrong access token, or its FPGA is not running";
            var h=WidebandWire.ParseHello(greeting);bool standby=o.Request.Mode==WidebandMode.Standby;
            if(standby && h.QueueLimit!=0)
            {
                // Older firmware starts a stream instead. Without a client it stops after 10 s. Trying again would start it again.
                client.Close();lock(gate){hello=h;status="stopped";problem="the firmware of this node has no standby";}
                await Task.Delay(Timeout.Infinite,own.Token);
            }
            lock(gate)
            {
                hello=h;connected=true;asleep=false;knowsStandby|=standby;if(standby)lately.Clear();status=standby?"standby":"streaming";problem="";connects++;state=null;returning=true;repeated=null;long now=Stopwatch.GetTimestamp();lastRecord=now;rate.Clear();delay=null;
                Note("connected",Context());
                // The node closes the connection when it sees the goodbye. Until then its last records still arrive.
                var socket=client.Client; // the client forgets its socket when it closes, which may be at the same moment
                goodbye=()=>{try{socket.Shutdown(SocketShutdown.Send);own.CancelAfter(500);}catch(Exception e) when(e is SocketException or ObjectDisposedException){own.Cancel();}};
                if(changed)goodbye();
            }
            await Read(stream,o,own.Token);return "the node closed the connection";
        }
        catch(TimeoutException e){return e.Message;}
        finally{lock(gate){connection=null;goodbye=null;}}
    }
    private static async Task<bool> Within(double seconds,Func<CancellationToken,Task> action,CancellationToken token)
    {
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(token);limit.CancelAfter(TimeSpan.FromSeconds(seconds));
        try{await action(limit.Token);return true;}catch(OperationCanceledException) when(!token.IsCancellationRequested){return false;}
    }
    private async Task Read(NetworkStream stream,WidebandOptions o,CancellationToken token)
    {
        byte[] buffer=new byte[1<<18];int start=0,end=0;bool standby=o.Request.Mode==WidebandMode.Standby;
        while(true)
        {
            if(buffer.Length-end<WidebandNote.MaxLength/64){buffer.AsSpan(start,end-start).CopyTo(buffer);end-=start;start=0;}
            long asked=Stopwatch.GetTimestamp();int n=0;
            double patience=o.SilenceSeconds;if(standby)lock(gate)patience=Math.Max(patience,2.5*(power?.EverySeconds??10)); // only the status arrives
            if(!await Within(patience,async t=>n=await stream.ReadAsync(buffer.AsMemory(end),t),token)){if(!standby)lock(gate)longestSilence=Math.Max(longestSilence,patience);throw new TimeoutException($"nothing received for {patience:G3} s");}
            long now=Stopwatch.GetTimestamp();if(n==0)return;
            end+=n;
            while(true)
            {
                int length=WidebandWire.RecordLength(buffer.AsSpan(start,end-start));if(length==0 || length>end-start)break;
                byte[] raw=buffer.AsSpan(start,length).ToArray();start+=length;Take(raw,now);
            }
            double silent=Stopwatch.GetElapsedTime(asked,now).TotalSeconds,work=Stopwatch.GetElapsedTime(now).TotalSeconds;
            lock(gate){if(!standby)longestSilence=Math.Max(longestSilence,silent);longestWork=Math.Max(longestWork,work);}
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
                    var b=WidebandWire.ParseBlock(raw);
                    // The FPGA keeps the last blocks that nobody fetched, and the node sends them first. They would only make a gap.
                    if(wantedSince is {} since)
                    {
                        if(time.Pc(time.Run,WidebandTime.First(b.Tick))<since-.5){old++;break;}
                        wantedSince=null;if(old>0)Note("old_blocks_left_out",new{blocks=old});
                    }
                    Send(b,now);
                    if(ledger.Add(b) is {} gap)Gap(gap);
                    good[b.Source]+=(ulong)(b.Samples*b.Step);break;
                }
                case (byte)'G':
                {
                    var s=WidebandWire.ParseState(raw);Send(s,now);state=s;channel=s.Channel;
                    foreach(var g in undecided)Count(g.Cause=="gateway" && !brokenSince && s.Dropped==droppedBefore?g with{Cause="not sent"}:g);
                    undecided.Clear();brokenSince=false;droppedBefore=s.Dropped;
                    var f=time.Fastest();Note("time",new{stopwatch_ns=((UInt128)now*1_000_000_000/(ulong)Stopwatch.Frequency).ToString(),clock=f is {} c?new{node=c.Node,pc=c.Pc,utc=Utc(c.Pc)}:null});break;
                }
                case (byte)'N':power=WidebandWire.ParseStatus(raw);powerTime=now;powerCount++;Send(power,now);break;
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
                    alarms=(byte)(alarms<<1|(r.Alarm?1:0));if(System.Numerics.BitOperations.PopCount(alarms)>=WidebandBudget.Lasting)lasting=now;
                    if(hello is {} h && time.Pc(time.Run,time.Middle(r)) is {} middle){if(heard.Count>0 && heard.Last().Time>=middle)heard.Clear();heard.Enqueue(new(middle,r,h.Rate));if(heard.Count>2*WidebandSources.Window)heard.Dequeue();}
                    report=r;if(r.Alarm){if(alarmed==0 || Stopwatch.GetElapsedTime(alarmed,now).TotalSeconds>2){alarmBegan=time.Pc(time.Run,time.Middle(r));level=double.NegativeInfinity;}alarmed=now;double l=Level(r);level=double.IsFinite(level)&&double.IsFinite(l)?level+.3*(l-level):Math.Max(level,l);}break;
                }
            }
        }
    }
    private static double Level(WidebandReport r)=>10*Math.Log10(r.Lines.Sum(b=>b.Sum(l=>l.LevelDb.Sum(d=>Math.Pow(10,d/10)))));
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
    public object Snapshot()
    {
        lock(gate)
        {
            long now=Stopwatch.GetTimestamp();int worst=Enumerable.Range(0,12).MaxBy(i=>missing[i]*1024+(ulong)gapCount[i]);
            return new
            {
                name=options.Name,id=options.Id,host=options.Host,port=options.Port,status,problem,connected,session=Session.ToString("N"),unit=WidebandBands.UnitOf(options.Name),request=Describe(options.Request),bands_by_service=extra,
                rate=hello?.Rate,axes=hello?.Axes,detector=hello?.Detector,spectra=hello?.Spectra,full_scale_volts=hello?.FullScale,
                mbit_per_second=Mbit(now),age_seconds=lastRecord==0?(double?)null:Stopwatch.GetElapsedTime(lastRecord,now).TotalSeconds,
                sleep=Sleep(),delay_ms=connected?delay*1000:null,drift_ppm=time.DriftPpm,connections=connects,lost_connections=losses,damaged_records=damaged,records,bytes,longest_silence_seconds=longestSilence,longest_processing_seconds=longestWork,
                gaps=gapCount[worst],missing_samples=missing[worst],received_samples=good.Max(),unexplained_gaps=unexplained,
                last_gap=recent.LastOrDefault(g=>g.Cause!="not sent") is {} g?new{samples=g.Samples,cause=g.Cause,ms=hello is null?null:g.Samples*1000.0/hello.Rate}:null,
                reports,missing_reports=missingReports,repeated_reports=repeatedReports,alarm=options.Request.Detects?report?.Alarm:null,score=report?.Score,
                power=power is {} w?new{activity=w.Activity.ToString(),asleep=w.Asleep,count=powerCount,rssi=w.Rssi,power_dbm=w.PowerDbm,uptime_seconds=w.UptimeMs/1000.0,every_seconds=w.EverySeconds,age_seconds=Stopwatch.GetElapsedTime(powerTime,now).TotalSeconds,
                    supply=w.Supply?.Select((r,i)=>new{name=new[]{"input","fpga","gateway"}[i],volts=r.Volts,amperes=r.Amperes}).ToArray(),celsius=w.Celsius,humidity=w.Humidity}:null,
                gateway=state is {} s?new{rssi=s.Rssi,queued=s.Queued,limit=s.Limit,peak=s.Peak,half=s.Half,power_dbm=s.PowerDbm,dropped=s.Dropped,fpga_skipped=s.Lost,bad=s.Bad,retries=s.Retries,resyncs=s.Resyncs,links=s.Links,channel=s.Channel,refused=s.Refused,memory_kb=s.MemoryKb,memory_low_kb=s.MemoryLowKb,uptime_seconds=s.UptimeMs/1000.0,stream_load=s.StreamLoad,spectra_load=s.SpectraLoad}:null
            };
        }
    }
    private double Mbit(long now)=>!connected?0:rate.Sum(r=>r.Bytes)*8e-6/Math.Max(1,rate.Count>1?Stopwatch.GetElapsedTime(rate.Peek().Time,now).TotalSeconds:1); // the first blocks arrive together
    /// <summary>The few values for a list of many nodes.</summary>
    public object Overview()
    {
        lock(gate)
        {
            long now=Stopwatch.GetTimestamp();double? Age(long t)=>t==0?null:Math.Round(Stopwatch.GetElapsedTime(t,now).TotalSeconds,1);bool standby=options.Request.Mode==WidebandMode.Standby;
            return new
            {
                name=options.Name,id=options.Id,host=options.Host,port=options.Port,mode=options.Request.Mode.ToString(),bands_by_service=extra,status,problem,connected,sleep=Sleep(),asleep=power?.Asleep,alarm=options.Request.Detects?report?.Alarm:null,alarm_age_seconds=Age(alarmed),alarm_began=Utc(alarmBegan),report_time=report is {} last?Utc(time.Pc(time.Run,time.Middle(last))):null,
                score=report is {} r?Math.Round(r.Score,1):(double?)null,motor_hz=report is {MotorHz:>0} m?Math.Round(m.MotorHz,1):(double?)null,rssi=standby?power?.Rssi:state?.Rssi??power?.Rssi,
                x_m=options.Place?.X,y_m=options.Place?.Y,correction_db=options.Place?.CorrectionDb,mbit_per_second=Math.Round(Mbit(now),4),gaps=gapCount.Max(),missing_reports=missingReports,age_seconds=Age(lastRecord)
            };
        }
    }
    public async ValueTask DisposeAsync(){stop.Cancel();if(run is not null)await run;lock(gate)Note("stopped",new{node=options.Name});stop.Dispose();}
}
