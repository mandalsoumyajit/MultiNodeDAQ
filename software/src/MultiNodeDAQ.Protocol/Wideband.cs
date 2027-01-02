using System.Buffers.Binary;
namespace MultiNodeDAQ.Protocol;

// Records of the wideband node's live stream, format 2. Description: docs/wideband-stream.md
// All integers are big-endian, unlike the v1 protocol in Wire.cs.

/// <summary>One channel of 2048 samples, or 512 in the band stream.</summary>
public sealed record WidebandBlock(int Source,uint Sequence,ulong First,int Band,ulong Tick,int Step,int Coding,
    int Samples,uint Lost,int Faults,int FaultCode,int Starts,byte[] Raw)
{
    public ulong End=>First+(ulong)(Samples*Step);
    public ReadOnlySpan<byte> Payload=>Raw.AsSpan(WidebandWire.BlockHeader,Raw.Length-WidebandWire.BlockHeader-4);
}
/// <summary>State of the gateway, four times a second.</summary>
public sealed record WidebandState(int Rssi,uint UptimeMs,int Queued,int Limit,int Peak,bool Half,int PowerDbm,uint Dropped,uint Sent,
    int Bad,int Retries,int Resyncs,int Links,int Channel,int Refused,uint Lost,int MemoryKb,int MemoryLowKb,int StreamLoad,int SpectraLoad,byte[] Raw);
public enum WidebandActivity { Standby, Full, DetectorOnly }
public readonly record struct WidebandRail(double Volts,double Amperes);
/// <summary>State of the whole node, every few seconds and also in standby. Supply (input, FPGA board, gateway) and climate are null on boards without sensors.</summary>
public sealed record WidebandStatus(WidebandActivity Activity,uint UptimeMs,int EverySeconds,bool Asleep,int Rssi,int PowerDbm,WidebandRail[]? Supply,double? Celsius,double? Humidity,byte[] Raw);
/// <summary>Amplitude in ADC codes and phase in turns for each axis, as sent.</summary>
public sealed record WidebandLine(double Hz,double Surprise,double[] LevelDb,double[] Turns);
/// <summary>Detector report. Lines and Floor hold the motor band, then the speed band. Floor is in dB, by axis and block.</summary>
public sealed record WidebandReport(bool Alarm,uint Number,ulong First,ulong Tick,int Band,int Step,int Axes,double Score,double Control,
    double MotorHz,double MainsHz,double ComputeMs,int Missed,WidebandLine[][] Lines,double[][][] Floor,byte[] Raw);
/// <param name="FullScale">Input voltage of the highest ADC code, in volts.</param>
public sealed record WidebandHello(uint Rate,int BlockSamples,int Axes,int QueueLimit,bool Detector,bool Spectra,double FullScale=WidebandWire.FullScale);

public enum WidebandMode { DetectorAndSamples, Samples, DetectorAndBands, Bands, DetectorBandsOnAlarm, DetectorLines, DetectorBrief, Standby }
public enum WidebandRate { Automatic, Full, Half }
/// <summary>What a client asks for. Centre 0 leaves the centre of the speed-controller band to the node.</summary>
public sealed record WidebandRequest(WidebandMode Mode=WidebandMode.DetectorAndSamples,WidebandRate Rate=WidebandRate.Automatic,
    bool Packed=true,int CentreHz=0,int MainsHz=60,int QueueLimit=888,int SleepSeconds=0)
{
    /// <summary>Limits of SleepSeconds. Above 0 and with the mode Standby, the node goes into deep sleep and checks in at this interval.</summary>
    public const int LeastSleep=10,MostSleep=86_400;
    public bool Detects=>Mode is not (WidebandMode.Samples or WidebandMode.Bands or WidebandMode.Standby);
    public bool AllSamples=>Mode is WidebandMode.Samples or WidebandMode.DetectorAndSamples;
    /// <summary>Usual data rate in Mbit/s, for strong signals at 250 kS/s.</summary>
    public double UsualMbit(int axes)=>axes*Mode switch{WidebandMode.Samples or WidebandMode.DetectorAndSamples=>5.4,WidebandMode.Bands or WidebandMode.DetectorAndBands or WidebandMode.DetectorBandsOnAlarm=>2,WidebandMode.DetectorLines=>.03,WidebandMode.DetectorBrief=>.003,_=>0};
    /// <summary>Signal in dBm that leaves a margin of 15 dB for the data of this mode, by the data sheet of the ESP32-S3.</summary>
    public double WeakBelow=>Mode switch{WidebandMode.Samples or WidebandMode.DetectorAndSamples=>-62,WidebandMode.Bands or WidebandMode.DetectorAndBands or WidebandMode.DetectorBandsOnAlarm=>-73,_=>-76};
    public bool HasBlocks=>Mode is not (WidebandMode.DetectorLines or WidebandMode.DetectorBrief or WidebandMode.Standby);
    public uint Options
    {
        get
        {
            if(Mode==WidebandMode.Standby)return 0;
            uint o=(uint)Rate|(Packed?0u:512u)|(MainsHz==50?16384u:0u);
            if(Mode!=WidebandMode.Samples)o|=(uint)((CentreHz+5)/10)<<16;
            return o|Mode switch
            {
                WidebandMode.Samples=>0u,
                WidebandMode.Bands=>1024u,
                WidebandMode.DetectorAndSamples=>2048u|32768u,
                WidebandMode.DetectorAndBands=>2048u|1024u,
                WidebandMode.DetectorBandsOnAlarm=>2048u|4096u,
                WidebandMode.DetectorLines=>2048u,
                _=>2048u|8192u
            };
        }
    }
    public void Check()
    {
        Wire.Check(Enum.IsDefined(Mode) && Enum.IsDefined(Rate),"wideband mode");
        Wire.Check(SleepSeconds==0 || SleepSeconds is >=LeastSleep and <=MostSleep && Mode==WidebandMode.Standby,"deep sleep of 10 to 86400 s, only with the mode Standby");
        Wire.Check(CentreHz is 0 or >=10 and <=195_000 && MainsHz is 50 or 60,"centre 0 (of the node) or 10 to 195000 Hz, mains 50 or 60 Hz");
        Wire.Check(QueueLimit==0 || QueueLimit is >=16 and <=888,"queue limit");
    }
}

public static class WidebandWire
{
    public const int Port=39062,BlockHeader=36,MaxPayload=6144,RequestSize=44,HelloSize=16,StateSize=46,ReportHeader=40,StatusSize=32,TokenSize=32,MaxReport=4096;
    /// <summary>The noise floor of the speed band starts at this bin of 8192. That of the motor band starts at 0.</summary>
    public const int SpeedFloorBin=2880;
    public const double TickHz=48e6,FullScale=2.5,WideFullScale=4.096;
    /// <summary>Full scale from the description of a node. Recordings from before this field all have 2.5 V.</summary>
    public static double FullScaleOf(System.Text.Json.JsonElement hello)=>hello.TryGetProperty("full_scale_volts",out var v) && v.ValueKind==System.Text.Json.JsonValueKind.Number && v.GetDouble() is >0 and <1000 and var volts?volts:FullScale;
    private static uint U16(ReadOnlySpan<byte> b,int p)=>BinaryPrimitives.ReadUInt16BigEndian(b[p..]);
    private static uint U32(ReadOnlySpan<byte> b,int p)=>BinaryPrimitives.ReadUInt32BigEndian(b[p..]);
    private static ulong U48(ReadOnlySpan<byte> b,int p)=>(ulong)U16(b,p)<<32|U32(b,p+2);

    /// <param name="status">Asks for status records beside the stream. Only for a node that has confirmed standby before, because older firmware does not know this.</param>
    public static byte[] Request(WidebandRequest r,ReadOnlySpan<byte> token,bool status=false)
    {
        r.Check();Wire.Check(token.Length==TokenSize,"access token must have 32 characters");
        byte[] b=new byte[RequestSize];"AX2S"u8.CopyTo(b);BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(4),(uint)r.QueueLimit|(r.Mode==WidebandMode.Standby?0x10000u:0)|(status?0x20000u:0));
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(8),r.Options);token.CopyTo(b.AsSpan(12));return b;
    }
    public const int SleepAnswerSize=16;
    /// <summary>Order for deep sleep: the node sleeps for this time, can be reached for a moment, and sleeps again.</summary>
    public static byte[] SleepOrder(int seconds,ReadOnlySpan<byte> token)
    {
        Wire.Check(seconds is >=WidebandRequest.LeastSleep and <=WidebandRequest.MostSleep && token.Length==TokenSize,"deep sleep of 10 to 86400 s, token of 32 characters");
        byte[] b=new byte[RequestSize];"AXSL"u8.CopyTo(b);BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(4),(uint)seconds);token.CopyTo(b.AsSpan(12));return b;
    }
    /// <summary>Empty if the node goes to sleep, otherwise why not.</summary>
    public static string ParseSleepAnswer(ReadOnlySpan<byte> b)
    {
        Wire.Check(b.Length==SleepAnswerSize && b[..4].SequenceEqual("AXSA"u8),"not an answer to an order for deep sleep");return b[4] switch{0=>"",1=>"the node does not accept this time",2=>"new firmware of the node is on trial",_=>"the node does not go to sleep"};
    }
    public static WidebandHello ParseHello(ReadOnlySpan<byte> b)
    {
        Wire.Check(b.Length==HelloSize && b[..4].SequenceEqual("AX2H"u8) && b[11]==2,"not a wideband node with stream format 2");
        var h=new WidebandHello(U32(b,4),(int)U16(b,8),b[10],(int)U16(b,12),b[14]!=0,(b[15]&1)!=0,(b[15]&2)!=0?WideFullScale:FullScale);
        Wire.Check(h.Rate is >=1000 and <=1_000_000 && h.BlockSamples==2048 && h.Axes is >=1 and <=4,"hello fields");return h;
    }
    /// <summary>Length of the record that starts here, or 0 if more bytes are needed to tell.</summary>
    public static int RecordLength(ReadOnlySpan<byte> b)
    {
        if(b.Length<2)return 0;
        if(b[0]=='S' && b[1]=='2')
        {
            if(b.Length<10)return 0;
            int n=(int)U16(b,8);Wire.Check(n<=MaxPayload && n%3==0,"block size");return BlockHeader+n+4;
        }
        if(b[0]=='G' && b[1]=='2')return StateSize;
        if(b[0]=='N' && b[1]=='1')return StatusSize;
        if(b[0]=='D' && b[1]=='1')
        {
            if(b.Length<ReportHeader)return 0;
            int n=ReportSize(b);Wire.Check(b[23] is >=1 and <=4 && n<=MaxReport,"report size");return n;
        }
        throw new ContractException("lost record alignment");
    }
    private static int ReportSize(ReadOnlySpan<byte> b)=>ReportHeader+b[23]*(b[38]+b[39])+(b[36]+b[37])*(6+4*b[23])+4;
    private static void CheckCrc(ReadOnlySpan<byte> b)=>Wire.Check(Crc32.Compute(b[..^4])==U32(b,b.Length-4),"record CRC");

    public static WidebandBlock ParseBlock(byte[] b)
    {
        Wire.Check(b.Length>=BlockHeader+4 && b[0]=='S' && b[1]=='2' && b[2]==2 && RecordLength(b)==b.Length,"block header");CheckCrc(b);
        var x=new WidebandBlock(b[3],U32(b,4),U48(b,10),(int)U16(b,16),U48(b,18),b[24],b[25],(int)U16(b,26),U32(b,28),b[32],b[33],(int)U16(b,34),b);
        Wire.Check(x.Source<12 && x.Step is 1 or 2 or 8 or 12 && x.Samples is 2048 or 512 && x.Coding is 0 or 1,"block fields");return x;
    }
    public static WidebandState ParseState(byte[] b)
    {
        Wire.Check(b.Length==StateSize && b[0]=='G' && b[1]=='2' && b[2]==2,"state header");CheckCrc(b);
        return new((sbyte)b[3],U32(b,4),(int)U16(b,8),(int)U16(b,10),(int)U16(b,12),b[14]!=0,b[15],U32(b,16),U32(b,20),
            (int)U16(b,24),(int)U16(b,26),(int)U16(b,28),(int)U16(b,30),b[32],b[33],U32(b,34),b[38],b[39],b[40],b[41],b);
    }
    public static WidebandStatus ParseStatus(byte[] b)
    {
        Wire.Check(b.Length==StatusSize && b[0]=='N' && b[1]=='1' && b[2]==1,"status header");CheckCrc(b);Wire.Check(b[3]<=2 && b[8]>0,"status fields");
        WidebandRail Rail(int p)=>new((short)U16(b,p)/1000.0,(short)U16(b,p+2)/1000.0);bool climate=(b[9]&4)!=0;
        return new((WidebandActivity)b[3],U32(b,4),b[8],(b[9]&1)!=0,(sbyte)b[10],(sbyte)b[11],(b[9]&2)!=0?[Rail(12),Rail(16),Rail(20)]:null,climate?(short)U16(b,24)/100.0:null,climate?U16(b,26)/100.0:null,b);
    }
    /// <summary>Any record of the node.</summary>
    public static object Parse(byte[] b)=>b[0] switch{(byte)'S'=>ParseBlock(b),(byte)'G'=>ParseState(b),(byte)'N'=>ParseStatus(b),_=>ParseReport(b)};
    public static WidebandReport ParseReport(byte[] b)
    {
        Wire.Check(b.Length>=ReportHeader+4 && b[0]=='D' && b[1]=='1' && b[2]==1 && RecordLength(b)==b.Length,"report header");CheckCrc(b);
        int axes=b[23],at=ReportHeader;var floor=new double[2][][];var lines=new WidebandLine[2][];
        for(int k=0;k<2;k++)
        {
            int n=b[38+k];floor[k]=new double[axes][];
            for(int a=0;a<axes;a++,at+=n){floor[k][a]=new double[n];for(int i=0;i<n;i++)floor[k][a][i]=b[at+i]/2.0-30;}
        }
        for(int k=0;k<2;k++)
        {
            lines[k]=new WidebandLine[b[36+k]];
            for(int i=0;i<lines[k].Length;i++,at+=6+4*axes)
            {
                var level=new double[axes];var turns=new double[axes];
                for(int a=0;a<axes;a++){level[a]=U16(b,at+6+4*a)/256.0-80;turns[a]=U16(b,at+8+4*a)/65536.0;}
                lines[k][i]=new(U32(b,at)/1000.0,U16(b,at+4)/16.0,level,turns);
            }
        }
        return new((b[3]&1)!=0,U32(b,4),U48(b,8),U48(b,14),(int)U16(b,20),b[22],axes,U16(b,24)/64.0,U16(b,26)/64.0,U16(b,28)/16.0,U16(b,30)/1000.0,U16(b,32)/10.0,(int)U16(b,34),lines,floor,b);
    }
    /// <summary>Exact centre of the speed-controller band in Hz.</summary>
    public static double Centre(int band,double rate)=>(band&1023)*rate/1024;
}

/// <summary>A jump in the sample index. Samples and Ticks are null if the length cannot be known.</summary>
public sealed record WidebandGap(int Source,uint Before,ulong Start,long? Samples,long? Ticks,int? Skipped,string Cause);

/// <summary>Follows each channel and explains every discontinuity. Data that contradicts the rules is marked, and the stream goes on.</summary>
public sealed class WidebandLedger
{
    private readonly WidebandBlock?[] last=new WidebandBlock?[12];
    public ulong Blocks {get;private set;}
    public WidebandBlock? Last(int source)=>last[source];
    private void Restart(WidebandBlock b){Array.Clear(last);last[b.Source]=b;}
    public WidebandGap? Add(WidebandBlock b)
    {
        Blocks++;var p=last[b.Source];last[b.Source]=b;
        if(p is null)return null;
        if(b.Tick<p.Tick){Restart(b);return new(b.Source,b.Sequence,b.First,null,null,null,"reload");}
        if((b.Band==0)!=(p.Band==0))Restart(b); // samples or bands now, with other channels
        int lanes=Array.FindLastIndex(last,x=>x is not null)+1;
        long missing=(long)b.First-(long)p.End;
        // Whole groups of channels between the two blocks. A repeated number gives -1.
        int skipped=(int)((b.Sequence-p.Sequence)/(uint)lanes)-1;
        if(b.Starts!=p.Starts)skipped=Math.Max(skipped,0); // a restart may fall within a group of axes
        if(missing<0 || skipped<0){Restart(b);return new(b.Source,b.Sequence,p.End,null,null,null,"backwards");}
        var cause=new List<string>();
        if(b.Starts!=p.Starts)cause.Add("restart");
        if(b.Faults!=p.Faults)cause.Add("adc");
        if(skipped>0)cause.Add("gateway");
        if(b.Lost!=p.Lost)cause.Add("fpga");
        if(missing==0 && cause.Count==0)return null;
        return new(b.Source,b.Sequence,p.End,missing,(long)(b.Tick-p.Tick),skipped,cause.Count>0?string.Join("+",cause):"unexplained");
    }
}

/// <summary>Records that the PC adds to a recording: "H1", version 1, a zero, payload length (4), JSON, CRC-32 (4).</summary>
public sealed record WidebandNote(string Event,System.Text.Json.JsonElement Details,byte[] Raw)
{
    public const int MaxLength=1<<20;
    public static WidebandNote Create(string name,object details)
    {
        byte[] json=System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new{@event=name,utc=DateTimeOffset.UtcNow,details});
        Wire.Check(json.Length<=MaxLength,"note size");byte[] b=new byte[json.Length+12];b[0]=(byte)'H';b[1]=(byte)'1';b[2]=1;
        BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(4),json.Length);json.CopyTo(b,8);BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(b.Length-4),Crc32.Compute(b.AsSpan(0,b.Length-4)));
        return Parse(b);
    }
    /// <summary>Length of a note that starts here, or 0 if more bytes are needed.</summary>
    public static int Length(ReadOnlySpan<byte> b)
    {
        if(b.Length<8)return 0;
        int n=BinaryPrimitives.ReadInt32BigEndian(b[4..]);Wire.Check(b[2]==1 && n is >=2 and <=MaxLength,"note header");return n+12;
    }
    public static WidebandNote Parse(byte[] b)
    {
        Wire.Check(b.Length>=14 && b[0]=='H' && b[1]=='1' && Length(b)==b.Length,"note header");
        Wire.Check(Crc32.Compute(b.AsSpan(0,b.Length-4))==BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(b.Length-4)),"note CRC");
        byte[] json=b[8..^4];Wire.JsonObject(json);using var d=System.Text.Json.JsonDocument.Parse(json);var o=d.RootElement;
        Metadata.Object(o,"details");return new(Metadata.Text(o,"event"),o.GetProperty("details").Clone(),b);
    }
}
