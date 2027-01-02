using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using MultiNodeDAQ.Protocol;
namespace MultiNodeDAQ.Simulator;

/// <summary>What goes wrong, and at which group of blocks (script) or after which time (real time).</summary>
public sealed record WidebandFault(double At,string Kind,double Value=0)
{
    public static readonly string[] Kinds=["stall","disconnect","vanish","skip","adc","reload","damage","drop"];
    /// <summary>Reads "5:stall:4,12:disconnect".</summary>
    public static WidebandFault[] Parse(string text)=>text.Split(',',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries).Select(p=>
    {
        var f=p.Split(':');Wire.Check(f.Length is 2 or 3 && Kinds.Contains(f[1]),"fault: time:kind[:value], kinds "+string.Join(" ",Kinds));
        double N(string s)=>double.Parse(s,System.Globalization.CultureInfo.InvariantCulture);return new WidebandFault(N(f[0]),f[1],f.Length==3?N(f[2]):0);
    }).OrderBy(f=>f.At).ToArray();
}
/// <param name="Standby">False for a node with older firmware, which starts a stream instead.</param>
/// <param name="ClockPpm">By how much the clock of the node runs fast.</param>
/// <param name="JitterMs">Mean of a random delay of the link, every 50 ms or for each report.</param>
/// <param name="Gain">Factor for the lines in the reports over the time of the stream.</param>
/// <param name="Sources">What the reports tell instead of the lines in the samples. A line that is too weak is left out, and the alarm needs six clear ones.</param>
/// <param name="CheckInSeconds">How long the node can be reached between two deep sleeps. 0 for a node with older firmware, which has no deep sleep.</param>
/// <param name="Groups">If above 0, sends this many groups of blocks as fast as the client reads, always in the same way, and ends.</param>
public sealed record WidebandScenario(string Kind="tones",uint Rate=250_000,int Axes=3,double Speed=1,bool Detector=true,bool Spectra=true,int Groups=0,double GraceSeconds=10,int Seed=1,double AlarmFrom=0,double AlarmTo=double.PositiveInfinity,WidebandFault[]? Faults=null,bool Standby=true,int StatusSeconds=10,bool Sensors=true,int Rssi=-20,double ClockPpm=0,double JitterMs=0,int Channel=11,Func<double,double>? Gain=null,WidebandSource[]? Sources=null,double CheckInSeconds=20,bool WideInput=false);

/// <summary>Stands in for the gateway of a wideband node. Follows the queue, half rate, detector and
/// reconnection rules of the real node, without the radio and the FPGA. Reports are made up from the known lines.</summary>
public sealed class WidebandSimulator : IAsyncDisposable
{
    private readonly WidebandScenario s;
    private readonly WidebandSignal signal;
    private readonly byte[] token;
    private TcpListener listener;
    private readonly CancellationTokenSource stop=new();
    private readonly object gate=new();
    private readonly Queue<byte[]> queue=[];
    private readonly LinkedList<(byte[] Data,double Due)> reports=[];   // with the time when the node has finished computing
    private readonly Queue<(byte[] Data,double Due)> given=[];    // the last ones sent, which a returning client gets again
    private readonly Queue<WidebandFault> faults;
    private Task? serve,produce;
    private uint sequence,lost,dropped,sent,number,links;
    private ulong index,nextFrame;
    private ulong? unread; // the FPGA keeps the first blocks that nobody fetches
    private int starts,reloads,faultCount,limit=888,peak,word=100;
    private long queued;
    private uint options;
    private bool ordered,inDeepSleep,checking,reset;private uint deep;private int checkIns;private long wokeMs; // deep sleep
    private bool armed,client,half,damageNext,standby,tells,slept;
    private double behind; // seconds of stream time that a stopped stream did not produce
    private long clientLost,stallUntil,awayUntil;
    private double calm,raised,hold=3;
    private readonly Stopwatch clock=new();
    private readonly Random random=new(1);
    public const string TestToken="simulated-node-token-0123456789a";
    public WidebandSimulator(WidebandScenario scenario,string address="127.0.0.1",int port=0,string token=TestToken,WidebandSignal? signal=null)
    {
        s=scenario;this.signal=signal??new(s.Kind,s.Rate,s.Axes,s.Seed);this.token=System.Text.Encoding.ASCII.GetBytes(token);Wire.Check(this.token.Length==32,"token of 32 characters");
        asked=port;faults=new((s.Faults??[]).OrderBy(f=>f.At));listener=new(IPAddress.Parse(address),port);
    }
    private readonly int asked;
    public int Port {get;private set;}
    /// <summary>A made-up MAC address. The first byte marks it as not given by a manufacturer.</summary>
    public string Id {get;init;}="02:00:00:00:00:01";
    /// <summary>Never started, but answers as if it were at its port. For tests of forged answers.</summary>
    public bool Pretends {get;init;}
    /// <summary>Answer to the question of a PC, or null while the node is not on the network.</summary>
    internal byte[]? Identity(byte[] nonce)
    {lock(gate)return Port==0 && !Pretends || stop.IsCancellationRequested || inDeepSleep || Stopwatch.GetTimestamp()<awayUntil?null:WidebandIdentity.Answer(Id,Pretends?asked:Port,(byte)((client?1:0)|2|(s.Detector?4:0)|(checking?8:0)),s.Axes,s.Rate,UpMs,nonce,token);}
    private uint UpMs=>(uint)(clock.ElapsedMilliseconds-wokeMs);
    /// <summary>As after a new battery: ends a deep sleep, and the node stays in standby.</summary>
    public void Reset(){lock(gate)reset=true;}
    /// <summary>Ends when a script has been sent.</summary>
    public Task Finished=>serve!;
    public object Snapshot(){lock(gate)return new{deep_sleep=inDeepSleep,check_ins=checkIns,sequence,index,lost,dropped,sent,links,starts,half,standby,queued_blocks=Full(queued),peak,armed,client,reports=number};}
    public void Start(){listener.Start(2);Port=((IPEndPoint)listener.LocalEndpoint).Port;serve=Task.Run(s.Groups>0?Script:Serve);if(s.Groups==0)produce=Task.Run(Produce);}
    private static int Full(long bytes)=>(int)((bytes+6183)/6184);
    private bool Whole=>(options&32768)!=0;
    private bool Detects=>(options&2048)!=0 && s.Detector;
    private bool BandStream=>(options&1024)!=0 && !Whole;
    private bool Brief=>(options&8192)!=0;
    private int Wanted=>Detects?(options&4096)!=0?2:Whole||(options&1024)!=0?1:0:1;
    private double Now=>clock.Elapsed.TotalSeconds*s.Speed*(1+s.ClockPpm*1e-6);
    private const double Compute=.048;   // computing time in the reports, s
    private long begun;
    /// <summary>A fault right now.</summary>
    public void Disturb(string kind,double value=0){lock(gate)Apply(new(0,kind,value));}
    /// <summary>True PC time of a sample that the node has made since its last start, in seconds of the Stopwatch.</summary>
    public double TrueTime(ulong tick){lock(gate)return begun/(double)Stopwatch.Frequency+(tick/WidebandWire.TickHz+behind)/s.Speed/(1+s.ClockPpm*1e-6);}
    private bool AlarmAt(double t)=>signal.Lines.Length>0 && t>=s.AlarmFrom && t<s.AlarmTo;
    private static void P48(Span<byte> b,ulong v){BinaryPrimitives.WriteUInt16BigEndian(b,(ushort)(v>>32));BinaryPrimitives.WriteUInt32BigEndian(b[2..],(uint)v);}
    private static void P16(byte[] b,int p,double v)=>BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(p),(ushort)Math.Clamp(Math.Round(v),0,65535));
    private static void P32(byte[] b,int p,uint v)=>BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(p),v);
    private static byte[] Seal(byte[] b){P32(b,b.Length-4,Crc32.Compute(b.AsSpan(0,b.Length-4)));return b;}
    private ulong Ticks(ulong i)=>(ulong)(i*(UInt128)48_000_000/s.Rate);

    /// <summary>The blocks of all channels for the next stretch of time.</summary>
    private List<byte[]> Group()
    {
        // The stream rate may only change where both kinds of block fit into the repeating signal.
        int step=BandStream?signal.Decimation:half && index%4096==0?2:1;bool band=BandStream;
        var all=signal.Blocks(step,(options&512)!=0,word);int n=signal.SamplesPer(step),lanes=band?3*s.Axes:s.Axes;
        int group=(int)(index%WidebandSignal.Length)/(n*step);var list=new List<byte[]>();
        for(int c=0;c<lanes;c++)
        {
            var (payload,coding)=all[group*lanes+c];byte[] b=new byte[40+payload.Length];b[0]=(byte)'S';b[1]=(byte)'2';b[2]=2;b[3]=(byte)c;
            P32(b,4,sequence++);P16(b,8,payload.Length);P48(b.AsSpan(10),index);P16(b,16,band?32768+word:0);P48(b.AsSpan(18),Ticks(index));
            b[24]=(byte)step;b[25]=(byte)coding;P16(b,26,n);P32(b,28,lost);b[32]=(byte)faultCount;b[33]=(byte)(faultCount>0?3:0);P16(b,34,starts);payload.CopyTo(b,36);list.Add(Seal(b));
        }
        index+=(ulong)(n*step);return list;
    }
    private byte[] Report(ulong first)
    {
        bool alarm=AlarmAt(first/(double)s.Rate);bool full=!Brief;double df=(double)s.Rate/signal.Decimation/8192,centre=word*(double)s.Rate/1024;
        var lines=new[]{new List<(double Hz,double Amplitude)>(),[]};double noise=signal.Kind=="loud"?1.3e6:250;double Floor(int k)=>20*Math.Log10(noise)+10*Math.Log10(1.5/8192/signal.Decimation*(k==0?4:1));
        double motor=WidebandSignal.MotorHz;
        if(s.Sources is not null)
        {
            // Time since the start of the simulation, so that all nodes tell the same story
            var clear=new List<(double Hz,double Amplitude,double Motor)>();double t=first/(double)s.Rate+behind;
            foreach(var source in s.Sources)foreach(var (hz,amplitude) in source.Lines(t)){double a=amplitude*(hz<11_000?1:.5)*Math.Exp(.115*Normal());if(20*Math.Log10(a*1.146)>Floor(hz<11_000?0:1)+9.6)clear.Add((hz+.3*Normal(),a,source.MotorHz(t)));}
            alarm=clear.Count>=6;remembered=.85*remembered+(alarm?50:0);if(alarm)lastMotor=motor=clear.GroupBy(c=>c.Motor).MaxBy(g=>g.Sum(c=>c.Amplitude*c.Amplitude))!.Key;else if(remembered>35){alarm=true;motor=lastMotor*=1+.005*Normal();}
            if(full)foreach(var c in clear.OrderByDescending(c=>c.Amplitude).Take(40).OrderBy(c=>c.Hz)){var band=lines[c.Hz<11_000?0:1];if(band.Count<24)band.Add((c.Hz,c.Amplitude));}
        }
        else if(alarm && full)foreach(var l in signal.Lines){if(l.Hz<11_000)lines[0].Add(l);else if(Math.Abs(l.Hz-centre)<11_000)lines[1].Add((l.Hz,l.Amplitude/2));} // the band filter halves it
        int[] floors=full?[41,53]:[0,0];byte[] b=new byte[40+s.Axes*(floors[0]+floors[1])+(lines[0].Count+lines[1].Count)*(6+4*s.Axes)+4];
        b[0]=(byte)'D';b[1]=(byte)'1';b[2]=1;b[3]=(byte)(alarm?1:0);P32(b,4,number);P48(b.AsSpan(8),first);P48(b.AsSpan(14),Ticks(first));P16(b,20,32768+word);b[22]=(byte)signal.Decimation;b[23]=(byte)s.Axes;
        P16(b,24,(s.Sources is not null?remembered+2+Math.Sin(number):alarm?160+10*Math.Sin(number):3+2*Math.Sin(number)+.25*reloads)*64);P16(b,26,(alarm?9:2)*64);P16(b,28,alarm?motor*16:0);P16(b,30,60_000);P16(b,32,Compute*1e4);
        for(int k=0;k<2;k++){b[36+k]=(byte)lines[k].Count;b[38+k]=(byte)floors[k];}
        int at=40;
        // Mean noise power per bin with a Hann window of 8192, for one ADC code of noise per sample
        for(int k=0;k<2;k++)for(int i=0;i<s.Axes*floors[k];i++)b[at++]=(byte)Math.Clamp(Math.Round(2*Floor(k)+60),0,255);
        foreach(var band in lines)foreach(var (hz,amplitude) in band)
        {
            P32(b,at,(uint)Math.Round(hz*1000));P16(b,at+4,300*16);at+=6;
            for(int a=0;a<s.Axes;a++,at+=4)
            {
                P16(b,at,(20*Math.Log10(amplitude*(s.Gain?.Invoke(first/(double)s.Rate)??1)/(1<<a))+80)*256);double turns=(ReferenceEquals(band,lines[1])?hz-centre:hz)*first/s.Rate+a/(2*Math.PI);
                BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(at+2),(ushort)(int)Math.Floor((turns-Math.Floor(turns))*65536));
            }
        }
        return Seal(b);
    }
    private readonly Random scatter=new(1);
    private double remembered,lastMotor; // the detector of a node remembers: the alarm goes on for one or two seconds after a loud source
    private double Normal()=>Math.Sqrt(-2*Math.Log(1-scatter.NextDouble()))*Math.Cos(2*Math.PI*scatter.NextDouble());
    private byte[] State()
    {
        byte[] b=new byte[46];b[0]=(byte)'G';b[1]=(byte)'2';b[2]=2;b[3]=unchecked((byte)s.Rssi);P32(b,4,s.Groups>0?sent:UpMs);P16(b,8,Full(queued));P16(b,10,limit);P16(b,12,peak);
        b[14]=(byte)(half?1:0);b[15]=2;P32(b,16,dropped);P32(b,20,sent);P16(b,30,links);b[32]=(byte)s.Channel;P32(b,34,lost);b[38]=101;b[39]=19;b[40]=60;b[41]=20;return Seal(b);
    }
    /// <summary>State of the whole node with made-up sensor values.</summary>
    private byte[] Status()
    {
        byte[] b=new byte[32];b[0]=(byte)'N';b[1]=(byte)'1';b[2]=1;b[3]=(byte)(!armed?0:Wanted==0?2:1);P32(b,4,UpMs);b[8]=(byte)s.StatusSeconds;b[9]=(byte)((armed?0:1)|(s.Sensors?6:0));b[10]=unchecked((byte)s.Rssi);b[11]=2;
        if(s.Sensors){double wave=Math.Sin(clock.Elapsed.TotalSeconds/20);int[] v=armed?[5020,320,4880,150,4890,165]:[5080,25,0,0,5010,20];for(int i=0;i<6;i++)P16(b,12+2*i,v[i]+(v[i]>0?3*wave:0));P16(b,24,2350+20*wave);P16(b,26,4100-50*wave);}
        return Seal(b);
    }
    private void AddReports()
    {
        ulong span=8192UL*(ulong)signal.Decimation;
        for(;nextFrame+span<=index;nextFrame+=span/2,number++)
        {
            if(!Detects)continue;
            double t=nextFrame/(double)s.Rate,before=t-span/2/(double)s.Rate;
            if(Brief && number%8!=0 && AlarmAt(t)==AlarmAt(before))continue;
            if(reports.Count==128)reports.RemoveFirst();
            reports.AddLast((Report(nextFrame),(nextFrame+span)/(double)s.Rate+behind+(WidebandTime.ReportDelay+Compute)*s.Speed));
        }
    }
    private (byte[] Data,double Due) TakeReport()
    {var r=reports.First!.Value;reports.RemoveFirst();given.Enqueue(r);if(given.Count>2)given.Dequeue();return r;}
    private void Request(byte[] r)
    {
        uint wanted=BinaryPrimitives.ReadUInt32BigEndian(r.AsSpan(4)),before=options;
        if(s.Standby)
        {
            standby=(wanted&0x10000)!=0;tells=(wanted&0x30000)!=0;wanted&=0xffff;
            if(standby){slept=true;armed=half=false;queue.Clear();queued=0;reports.Clear();given.Clear();links++;client=true;return;}
        }
        options=BinaryPrimitives.ReadUInt32BigEndian(r.AsSpan(8));
        int c=(int)(options>>16)*10,w=c>0?(int)Math.Min(511,((long)c*1024+s.Rate/2)/s.Rate):100;
        bool other=armed && ((before^options)&(1024|32768|2048))!=0;
        bool fresh=!armed;
        if(slept){slept=false;index=nextFrame=0;sequence=lost=0;starts=faultCount=0;behind=Now;} // the FPGA begins again after its sleep
        if(!armed){limit=wanted is >=16 and <=888?(int)wanted:448;peak=0;dropped=sent=links=0;hold=3;raised=0;half=false;}
        // The detector goes on if only the blocks change. Blocks of the new kind start at the next place that suits all kinds.
        if(other && w==word && (before&options&2048)!=0 && s.Spectra)
        {
            other=false;if(s.Groups==0)index=(index+12287)/12288*12288;
            if(unread is {} at && BandStream){ulong now=index;index=at;for(int i=0;i<3;i++)foreach(var b in Group()){queue.Enqueue(b);queued+=b.Length;}index=now;lost++;}
        }
        unread=null;
        if(!armed || other || w!=word){word=w;starts++;queue.Clear();queued=0;nextFrame=(index+65535)/65536*65536;number=0;armed=true;}
        // Reports go on for a client that returns and wants the same ones. Two of them count as not acknowledged.
        const uint kind=0xffff0000|2048|8192|16384;if(fresh || ((before^options)&kind)!=0)reports.Clear();else foreach(var x in given.Reverse())reports.AddFirst(x);given.Clear();
        half=(options&255)==2 || half && (options&255)==0;links++;client=true;
    }
    private byte[] Hello()
    {byte[] h=new byte[16];"AX2H"u8.CopyTo(h);P32(h,4,s.Rate);P16(h,8,2048);h[10]=(byte)s.Axes;h[11]=2;P16(h,12,standby?0:limit);h[14]=(byte)(s.Detector?1:0);h[15]=(byte)((s.Detector&&s.Spectra?1:0)|(s.WideInput?2:0));return h;}
    private async Task<TcpClient?> Accept()
    {
        var c=await listener.AcceptTcpClientAsync(stop.Token);c.NoDelay=true;c.SendBufferSize=48*1024;byte[] r=new byte[44];
        try
        {
            using var limitTime=CancellationTokenSource.CreateLinkedTokenSource(stop.Token);limitTime.CancelAfter(3000);await c.GetStream().ReadExactlyAsync(r,limitTime.Token);
            if(s.CheckInSeconds>0 && r.AsSpan(0,4).SequenceEqual("AXSL"u8) && r.AsSpan(12).SequenceEqual(token))
            {
                byte[] a=new byte[WidebandWire.SleepAnswerSize];"AXSA"u8.CopyTo(a);r.AsSpan(4,4).CopyTo(a.AsSpan(8));lock(gate){P16(a,6,checkIns);P32(a,12,UpMs);checkIns=0;deep=BinaryPrimitives.ReadUInt32BigEndian(r.AsSpan(4));ordered=true;checking=false;}
                await c.GetStream().WriteAsync(a,limitTime.Token);c.Dispose();return null;
            }
            if(!r.AsSpan(0,4).SequenceEqual("AX2S"u8) || !r.AsSpan(12).SequenceEqual(token)){c.Dispose();return null;}
            byte[] hello;lock(gate){checking=false;Request(r);hello=Hello();}
            await c.GetStream().WriteAsync(hello,limitTime.Token);return c;
        }
        catch(Exception e) when(e is IOException or OperationCanceledException && !stop.IsCancellationRequested){c.Dispose();lock(gate){client=false;clientLost=Stopwatch.GetTimestamp();}return null;}
    }

    // ---------------------------------------------------------------- real time
    private async Task Produce()
    {
        begun=Stopwatch.GetTimestamp();clock.Start();
        try
        {
            while(true)
            {
                await Task.Delay(2,stop.Token);
                lock(gate)
                {
                    if(armed && !client && Stopwatch.GetElapsedTime(clientLost).TotalSeconds>s.GraceSeconds){armed=false;queue.Clear();queued=0;}
                    while(faults.TryPeek(out var f) && clock.Elapsed.TotalSeconds>=f.At){faults.Dequeue();Apply(f);}
                    if(!armed){double t=(Now-behind)*s.Rate;index=Math.Max(index,(ulong)t/12288*12288);continue;}
                    if((ulong)Math.Max(0,(Now-behind)*s.Rate)+100_000_000<index)behind=0;
                    while(index+(Wanted==0?12288UL:BandStream?512UL*(ulong)signal.Decimation:half && index%4096==0?4096UL:2048)<=(ulong)Math.Max(0,(Now-behind)*s.Rate))
                    {
                        long depth=queued,most=limit*6184L;
                        if((options&255)!=0)half=(options&255)==2;
                        else if(!half){if(depth*4>most){half=true;calm=Now;hold=Now-raised<15 && raised>0?Math.Min(hold*2,12):3;}}
                        else if(depth*32>most)calm=Now;
                        else if(Now-calm>hold){half=false;raised=Now;}
                        double t=index/(double)s.Rate;if(Wanted==0){unread??=index;index+=12288;AddReports();continue;} // no blocks to make, and every kind of block can start at the next index
                        var group=Group();AddReports();
                        if(Wanted==2 && !AlarmAt(t) && !(t>=s.AlarmTo && t<s.AlarmTo+3))continue;
                        foreach(var b in group)
                        {
                            while(queue.Count>0 && queued+b.Length>most){queued-=queue.Dequeue().Length;dropped++;}
                            queue.Enqueue(b);queued+=b.Length;peak=Math.Max(peak,Full(queued));
                        }
                    }
                }
            }
        }
        catch(OperationCanceledException){}
    }
    private void Apply(WidebandFault f)
    {
        switch(f.Kind)
        {
            case "stall":stallUntil=Stopwatch.GetTimestamp()+(long)(f.Value*Stopwatch.Frequency);break;
            case "disconnect":awayUntil=Stopwatch.GetTimestamp();break;
            case "vanish":awayUntil=Stopwatch.GetTimestamp()+(long)(f.Value*Stopwatch.Frequency);break;
            case "damage":damageNext=true;break;
            default:behind+=Jump(f)/(double)s.Rate;break;
        }
    }
    /// <summary>Changes the position in the stream. Returns by how much the index falls behind the clock.</summary>
    private double Jump(WidebandFault f)
    {
        ulong n=(ulong)(f.Value>0?f.Value:12288)/12288*12288; // stays on the borders of all block sizes
        if(n==0)n=12288;
        switch(f.Kind)
        {
            case "skip":index+=n;lost+=(uint)n;break;
            case "adc":index+=n;faultCount=faultCount+1&255;starts++;break;
            case "drop":for(int i=0;i<Math.Max(1,(int)f.Value);i++)dropped+=(uint)Group().Count;break;
            case "reload":double back=index;reloads++;index=0;sequence=0;starts=1;lost=0;faultCount=0;nextFrame=0;number=0;queue.Clear();queued=0;return back;
        }
        return 0;
    }
    /// <summary>False if nobody comes during a check-in.</summary>
    private async Task<bool> Somebody(){var t=Stopwatch.StartNew();while(!listener.Pending()){if(t.Elapsed.TotalSeconds>s.CheckInSeconds)return false;await Task.Delay(10,stop.Token);}return true;}
    /// <summary>Not on the network for the ordered time. Afterwards the node has started again.</summary>
    private async Task DeepSleep()
    {
        lock(gate){inDeepSleep=slept=true;armed=half=client=reset=false;queue.Clear();queued=0;reports.Clear();given.Clear();}
        var own=(IPEndPoint)listener.LocalEndpoint;listener.Stop();var t=Stopwatch.StartNew();
        while(t.Elapsed.TotalSeconds<deep){lock(gate)if(reset)break;await Task.Delay(20,stop.Token);}
        listener=new(own);listener.Start(2);lock(gate){inDeepSleep=false;checking=!reset;if(checking)checkIns++;wokeMs=clock.ElapsedMilliseconds;}
    }
    private async Task Serve()
    {
        try
        {
            while(true)
            {
                if(checking && !await Somebody()){await DeepSleep();continue;}
                using var c=await Accept();if(ordered){ordered=false;await DeepSleep();continue;}if(c is null)continue;
                var stream=c.GetStream();long told=0,held=0,statusTold=0,connected=Stopwatch.GetTimestamp(),moved=connected;
                try
                {
                    while(true)
                    {
                        stop.Token.ThrowIfCancellationRequested();
                        long now=Stopwatch.GetTimestamp();
                        if(now<Interlocked.Read(ref stallUntil))  // like a send that hangs
                        {
                            double silent=Stopwatch.GetElapsedTime(moved).TotalSeconds;if(silent>=8 || silent>=2.5 && listener.Pending())break; // another client takes over
                            await Task.Delay(5,stop.Token);continue;
                        }
                        moved=now;
                        if(Interlocked.Read(ref awayUntil)>connected)break;
                        if(c.Client.Poll(0,SelectMode.SelectRead))break;            // the client left
                        byte[]? b=null,state=null;
                        lock(gate)
                        {
                            if(tells && (statusTold==0 || Stopwatch.GetElapsedTime(statusTold).TotalSeconds>=s.StatusSeconds)){statusTold=now;state=Status();}
                            else if(standby){}
                            else if(Stopwatch.GetElapsedTime(told).TotalMilliseconds>=250){told=now;state=State();}
                            else if(reports.Count>0 && reports.First!.Value.Due<=Now)b=TakeReport().Data;
                            else if(queue.Count>0){b=queue.Dequeue();queued-=b.Length;sent++;if(damageNext){damageNext=false;b=b.ToArray();b[b.Length/2]^=16;}}
                        }
                        if(s.JitterMs>0 && b is not null && Stopwatch.GetElapsedTime(held).TotalMilliseconds>50){held=now;await Task.Delay(TimeSpan.FromMilliseconds(-s.JitterMs*Math.Log(1-random.NextDouble())),stop.Token);}
                        if((state??b) is {} data)await stream.WriteAsync(data,stop.Token);else await Task.Delay(1,stop.Token);
                    }
                }
                catch(Exception e) when(e is IOException or SocketException){}
                lock(gate){client=false;clientLost=Stopwatch.GetTimestamp();}
                c.Dispose();
                if(Stopwatch.GetTimestamp()<Interlocked.Read(ref awayUntil))
                {
                    var own=(IPEndPoint)listener.LocalEndpoint;listener.Stop();
                    while(Stopwatch.GetTimestamp()<Interlocked.Read(ref awayUntil))await Task.Delay(20,stop.Token);
                    listener=new(own);listener.Start(2);
                }
            }
        }
        catch(OperationCanceledException){}
        catch(InvalidOperationException) when(stop.IsCancellationRequested){} // the listener closed just before it was asked again
    }

    // ---------------------------------------------------------------- script: the same bytes in every run
    private async Task Script()
    {
        TcpClient? c=null;
        try
        {
            async Task<TcpClient> Next(){c?.Dispose();c=null;while(c is null)c=await Accept();return c;}
            await Next();
            for(int g=0;g<s.Groups;g++)
            {
                WidebandFault? fault=null;if(faults.TryPeek(out var f) && f.At<=g)fault=faults.Dequeue();
                if(fault is not null && fault.Kind is "skip" or "adc" or "reload" or "drop")lock(gate)Jump(fault);
                if(fault?.Kind=="disconnect")await Next(); // everything before arrives, then the end of the connection
                half=(options&255)==2 || (options&255)==0 && g%40>=20; // changes the rate now and then
                var data=new List<byte[]>();double t=index/(double)s.Rate;int before=reports.Count;
                lock(gate){var blocks=Group();AddReports();if(Wanted==1 || Wanted==2 && AlarmAt(t))data.AddRange(blocks);while(reports.Count>0)data.Add(TakeReport().Data);if(g%16==0)data.Add(State());}
                foreach(var b in data)
                {
                    if(fault?.Kind=="damage" && b[0]=='S'){fault=null;b[b.Length/2]^=16;await c!.GetStream().WriteAsync(b,stop.Token);await Closed(c.GetStream());await Next();break;}
                    await c!.GetStream().WriteAsync(b,stop.Token);sent++;
                }
            }
            var last=c!.GetStream();c.Client.Shutdown(SocketShutdown.Send);listener.Stop();await Closed(last);
        }
        catch(OperationCanceledException){}
        finally{c?.Dispose();}
        async Task Closed(NetworkStream stream){try{while(await stream.ReadAsync(new byte[16],stop.Token)>0);}catch(IOException){}}
    }
    public async ValueTask DisposeAsync()
    {
        stop.Cancel();listener.Stop();
        foreach(var t in new[]{serve,produce})if(t is not null)try{await t;}catch(Exception e) when(e is SocketException or ObjectDisposedException or OperationCanceledException){}
        stop.Dispose();
    }
}
