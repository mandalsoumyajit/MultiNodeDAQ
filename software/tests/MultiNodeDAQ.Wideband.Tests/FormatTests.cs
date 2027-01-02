using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;
using MultiNodeDAQ.Core;
using MultiNodeDAQ.Protocol;

/// <summary>Records, packing, gaps and filters. With the reference folder also against files that the node's own Python code wrote.</summary>
static class FormatTests
{
    public static void Run()
    {
        if(T.Reference!="")
        {
            string root=Path.Combine(T.Reference,"fixtures");using var doc=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root,"expected.json")));var expected=doc.RootElement;
            Records(expected.GetProperty("records"),File.ReadAllBytes(Path.Combine(root,"records.bin")),File.ReadAllBytes(Path.Combine(root,"samples.bin")));Gaps(expected.GetProperty("ledgers"));
        }
        Packing();Causes();Bands();Requests();Transform();FullScale();
    }
    private static void FullScale()
    {
        byte[] b=new byte[16];"AX2H"u8.CopyTo(b);BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(4),250_000);b[8]=8;b[10]=3;b[11]=2;b[14]=1;
        foreach(var (flags,spectra,volts) in new[]{(0,false,2.5),(1,true,2.5),(2,false,4.096),(3,true,4.096)}){b[15]=(byte)flags;var h=WidebandWire.ParseHello(b);T.Check(h.Spectra==spectra && h.FullScale==volts && h.Detector,$"spectra and full scale from {flags}");}
        double Of(string json){using var d=JsonDocument.Parse(json);return WidebandWire.FullScaleOf(d.RootElement);}
        T.Check(Of("{\"rate\":250000}")==2.5 && Of("{\"full_scale_volts\":4.096}")==4.096 && Of("{\"full_scale_volts\":null}")==2.5 && Of("{\"full_scale_volts\":-1}")==2.5,"full scale of old and new recordings");
    }
    private static WidebandBlock Block(int source,uint sequence,ulong first,int[] x,int starts=1,int faults=0,uint lost=0,int step=1,ulong? tick=null)
    {
        var (payload,coding)=WidebandCodec.Encode(x);byte[] b=new byte[40+payload.Length];b[0]=(byte)'S';b[1]=(byte)'2';b[2]=2;b[3]=(byte)source;
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(4),sequence);BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(8),(ushort)payload.Length);Six(10,first);Six(18,tick??first*192);
        b[24]=(byte)step;b[25]=(byte)coding;BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(26),(ushort)x.Length);BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(28),lost);b[32]=(byte)faults;BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(34),(ushort)starts);
        payload.CopyTo(b,36);BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(b.Length-4),Crc32.Compute(b.AsSpan(0,b.Length-4)));return WidebandWire.ParseBlock(b);
        void Six(int p,ulong v){BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(p),(ushort)(v>>32));BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(p+2),(uint)v);}
    }
    /// <summary>What was packed comes out again, and damaged records are refused.</summary>
    private static void Packing()
    {
        var random=new Random(5);int Clip(double v)=>(int)Math.Clamp(Math.Round(v),-8388608,8388607);double walk=0;int packed=0;
        foreach(var (name,f) in new (string,Func<int,int>)[]{("zero",_=>0),("lowest",_=>-8388608),("noise",_=>random.Next(-400,400)),("walk",_=>Clip(walk+=random.Next(-90,91))),("smooth",i=>Clip(8e6*Math.Sin(2*Math.PI*i/2048))),
            ("tones",i=>Clip(1e6*Math.Sin(i/40.0)+1e6*Math.Sin(i*.6)+random.Next(-250,250))),("full-scale noise",_=>random.Next(-8388608,8388608)),("one spike",i=>i==700?8388607:0),("extremes",i=>i%2==0?8388607:-8388608)})
            foreach(int n in new[]{2048,512})
            {
                var x=Enumerable.Range(0,n).Select(f).ToArray();var b=Block(2,uint.MaxValue,1UL<<47,x,65535,3,70000);packed+=b.Coding;
                T.Check(WidebandCodec.Samples(b).AsSpan().SequenceEqual(x) && b.Source==2 && b.Sequence==uint.MaxValue && b.First==1UL<<47 && b.Starts==65535 && b.Faults==3 && b.Lost==70000,$"{name}, {n} samples: packed and read");
                T.Check(b.Payload.Length<=3*n && WidebandWire.RecordLength(b.Raw)==b.Raw.Length,name+" length");if(b.Coding==1 && n==2048)Damage(b,random);
                for(int i=0;i<40;i++){int p=random.Next(b.Raw.Length);b.Raw[p]^=(byte)(1<<random.Next(8));byte[] raw=b.Raw;T.Reject(()=>WidebandWire.ParseBlock(raw),name+" damaged at "+p);b=Block(2,1,0,x);}
            }
        T.Check(packed>10,"most signals are packed");T.Reject(()=>WidebandWire.RecordLength("XX"u8),"unknown record");
    }
    /// <summary>One gap for every cause.</summary>
    private static void Causes()
    {
        var x=new int[2048];
        foreach(var (name,b,samples,cause) in new (string,WidebandBlock,long?,string?)[]{("next block",Block(0,1,2048,x),0,null),("dropped",Block(0,3,6144,x),4096,"gateway"),("skipped",Block(0,1,7048,x,lost:5000),5000,"fpga"),("ADC restart",Block(0,1,2748,x,2,1),700,"restart+adc"),
            ("restart without a loss",Block(0,1,2048,x,2),0,"restart"),("node restarted",Block(0,0,0,x,tick:1),null,"reload"),("no reason",Block(0,1,9999,x),7951,"unexplained"),("backwards",Block(0,1,2047,x),null,"backwards")})
        {
            var book=new WidebandLedger();book.Add(Block(0,0,0,x,tick:1000));var gap=book.Add(b);T.Check(cause is null?gap is null:gap?.Cause==cause && gap.Samples==samples,$"{name}: {gap}");
        }
    }
    /// <summary>Tones keep their level in the band and vanish outside it.</summary>
    private static void Bands()
    {
        foreach(int step in new[]{8,12})
        {
            const int word=100;double Level(double turns,int part)
            {
                var f=new BandFilter(step,word);List<int>[] y=[[],[],[]];var x=Enumerable.Range(0,40_000).Select(i=>(int)Math.Round(4e6*Math.Cos(2*Math.PI*turns*i))).ToArray();ulong? start=null;
                for(int i=0;i<x.Length;){int k=Math.Min(x.Length-i,1+i%700);var s=f.Add(x.AsSpan(i,k),(ulong)i,y[0],y[1],y[2]);start??=s;i+=k;}
                T.Check(start==(ulong)(16*step),"band filter position");
                return part==0?Math.Sqrt(2*y[0].Average(v=>(double)v*v))/4e6:Math.Sqrt(y[1].Zip(y[2],(a,b)=>(double)a*a+(double)b*b).Average())/2e6;
            }
            foreach(double inside in new[]{.05,.2,.39})T.Check(Math.Abs(Level(inside/step,0)-1)<1e-3 && Math.Abs(Level(word/1024.0+inside/step,1)-1)<1e-3 && Math.Abs(Level(word/1024.0-inside/step,1)-1)<1e-3,$"band 1/{step}, {inside} of its rate");
            foreach(double outside in new[]{.61,1.05,2.3})T.Check(Level(outside/step,0)<2e-5 && (outside>1.2||Level(word/1024.0+outside/step,1)<2e-5),$"outside of band 1/{step}, {outside} of its rate");
        }
    }
    private static double[] Numbers(JsonElement a)=>a.EnumerateArray().Select(x=>x.ValueKind is JsonValueKind.True or JsonValueKind.False?(x.GetBoolean()?1:0):x.GetDouble()).ToArray();
    private static void Same(double[] got,JsonElement want,string name)
    {
        var w=Numbers(want);T.Check(got.Length==w.Length,name+" count");for(int i=0;i<w.Length;i++)T.Check(Math.Abs(got[i]-w[i])<=1e-9*Math.Max(1,Math.Abs(w[i])),$"{name} field {i}: {got[i]} for {w[i]}");
    }
    private static void Records(JsonElement cases,byte[] all,byte[] samples)
    {
        int at=0,sample=0;var random=new Random(7);
        foreach(var c in cases.EnumerateArray())
        {
            string name=c.GetProperty("name").GetString()!,kind=c.GetProperty("kind").GetString()!;int size=c.GetProperty("size").GetInt32();
            byte[] raw=all[at..(at+size)];at+=size;
            T.Check(WidebandWire.RecordLength(raw)==size,name+" length");T.Check(Crc32.Compute(raw)==Wire.Crc(raw),name+" CRC as before");
            Action parse;
            if(kind=="block")
            {
                var b=WidebandWire.ParseBlock(raw);parse=()=>WidebandWire.ParseBlock(raw);
                Same([b.Source,b.Sequence,b.First,b.Band,b.Tick,b.Step,b.Coding,b.Samples,b.Lost,b.Faults,b.FaultCode,b.Starts],c.GetProperty("fields"),name);
                var x=WidebandCodec.Samples(b);
                for(int i=0;i<x.Length;i++,sample+=4)if(x[i]!=BinaryPrimitives.ReadInt32LittleEndian(samples.AsSpan(sample)))throw new Exception($"{name}: sample {i}");
                T.Check(true,name);
                var (payload,coding)=WidebandCodec.Encode(x);
                if(!name.EndsWith("plain"))T.Check(coding==b.Coding && b.Payload.SequenceEqual(payload),name+" encodes to the same bytes");
                if(b.Coding==1)Damage(b,random);
            }
            else if(kind=="state")
            {
                var s=WidebandWire.ParseState(raw);parse=()=>WidebandWire.ParseState(raw);
                Same([s.Rssi,s.UptimeMs,s.Queued,s.Limit,s.Peak,s.Half?1:0,s.PowerDbm,s.Dropped,s.Sent,s.Bad,s.Retries,s.Resyncs,s.Links,s.Channel,s.Refused,s.Lost,s.MemoryKb,s.MemoryLowKb,s.StreamLoad,s.SpectraLoad],c.GetProperty("fields"),name);
            }
            else
            {
                var r=WidebandWire.ParseReport(raw);parse=()=>WidebandWire.ParseReport(raw);
                Same([r.Alarm?1:0,r.Number,r.First,r.Tick,r.Band,r.Step,r.Axes,r.Score,r.Control,r.MotorHz,r.MainsHz,r.ComputeMs,r.Missed],c.GetProperty("fields"),name);
                for(int k=0;k<2;k++)
                {
                    var lines=c.GetProperty("lines")[k];T.Check(lines.GetArrayLength()==r.Lines[k].Length,name+" lines");
                    for(int i=0;i<r.Lines[k].Length;i++)
                    {
                        var g=r.Lines[k][i];T.Check(g.Hz==lines[i][0].GetDouble() && g.Surprise==lines[i][1].GetDouble(),name+" line");
                        for(int a=0;a<r.Axes;a++)
                        {
                            T.Check(Math.Abs(Math.Pow(10,g.LevelDb[a]/20)/lines[i][2][a].GetDouble()-1)<1e-9,name+" level");
                            T.Check(Math.Abs(Math.IEEERemainder(g.Turns[a]*2*Math.PI-lines[i][3][a].GetDouble(),2*Math.PI))<1e-9,name+" phase");
                        }
                    }
                    for(int a=0;a<r.Axes;a++)Same(r.Floor[k][a],c.GetProperty("floor")[k][a],name+" floor");
                }
            }
            for(int i=0;i<40;i++)
            {
                int p=random.Next(size);byte old=raw[p];raw[p]^=(byte)(1<<random.Next(8));T.Reject(parse,name+" damaged at "+p);raw[p]=old;
            }
            for(int n=0;n<Math.Min(size,60);n++){byte[] part=raw[..n];if(kind=="block")T.Reject(()=>WidebandWire.ParseBlock(part),name+" cut");else if(kind=="state")T.Reject(()=>WidebandWire.ParseState(part),name+" cut");else T.Reject(()=>WidebandWire.ParseReport(part),name+" cut");}
        }
        T.Check(at==all.Length && sample==samples.Length,"whole files read");T.Reject(()=>WidebandWire.RecordLength("XX"u8),"unknown record");
    }
    /// <summary>Damaged payloads must fail or give samples in range, and must never read outside or hang.</summary>
    private static void Damage(WidebandBlock b,Random random)
    {
        var x=new int[b.Samples];
        for(int i=0;i<200;i++)
        {
            byte[] p=b.Payload.ToArray();if(i%4==0)p=p[..(3*random.Next(p.Length/3))];else for(int k=0;k<1+i%3;k++)p[random.Next(i%2==0?15:p.Length)]=(byte)random.Next(256);
            try{WidebandCodec.Decode(p,1,x);foreach(int v in x)if(v is < -8388608 or >8388607)throw new Exception("range");}catch(ContractException){}
        }
        T.Check(true,"damaged payloads");
        T.Reject(()=>WidebandCodec.Decode(new byte[600],1,x),"payload of zeros");
    }
    private static void Gaps(JsonElement ledgers)
    {
        foreach(var c in ledgers.EnumerateArray())
        {
            string name=c.GetProperty("name").GetString()!;var book=new WidebandLedger();var gaps=c.GetProperty("gaps");int i=0;
            foreach(var row in c.GetProperty("blocks").EnumerateArray())
            {
                var v=row.EnumerateArray().Select(x=>x.GetInt64()).ToArray();
                var gap=book.Add(new((int)v[0],(uint)v[1],(ulong)v[2],(int)v[3],(ulong)v[4],(int)v[5],0,(int)v[6],(uint)v[7],(int)v[8],0,(int)v[9],[]));var want=gaps[i++];
                if(want.ValueKind==JsonValueKind.Null)T.Check(gap is null,$"{name}: no gap at {i-1}, got {gap}");
                else if(want.ValueKind==JsonValueKind.String)T.Check(gap?.Cause is "unexplained" or "backwards",name+": marked");
                else
                {
                    long? L(int k)=>want[k].ValueKind==JsonValueKind.Null?null:want[k].GetInt64();
                    T.Check(gap is not null && gap.Source==L(0) && gap.Before==L(1) && gap.Samples==L(2) && gap.Ticks==L(3) && gap.Skipped==L(4) && gap.Cause==want[5].GetString(),$"{name}: {gap} for {want}");
                }
            }
        }
    }
    private static void Requests()
    {
        foreach(var (mode,options) in new[]{(WidebandMode.Samples,0u),(WidebandMode.Bands,1024u|2500u<<16),(WidebandMode.DetectorBrief,2048u|8192u|2500u<<16),
            (WidebandMode.DetectorLines,2048u|2500u<<16),(WidebandMode.DetectorAndBands,2048u|1024u|2500u<<16),(WidebandMode.DetectorBandsOnAlarm,2048u|4096u|2500u<<16),(WidebandMode.DetectorAndSamples,2048u|32768u|2500u<<16)})
            T.Check(new WidebandRequest(mode,CentreHz:25_000).Options==options,"options of "+mode);
        T.Check(new WidebandRequest(WidebandMode.DetectorAndBands).Options==(2048u|1024u),"centre of the node");
        T.Check(new WidebandRequest(WidebandMode.Samples,WidebandRate.Half,false,MainsHz:50).Options==(2u|512u|16384u),"half rate, plain, 50 Hz");
        byte[] r=WidebandWire.Request(new(WidebandMode.Samples),"0123456789abcdef0123456789abcdef"u8);T.Check(r.Length==44 && r.AsSpan(0,12).SequenceEqual(new byte[]{65,88,50,83,0,0,3,120,0,0,0,0}),"request bytes");
        byte[] Head(WidebandRequest q,bool status)=>WidebandWire.Request(q,"0123456789abcdef0123456789abcdef"u8,status)[4..12];
        T.Check(Head(new(WidebandMode.Standby,CentreHz:25_000),false).SequenceEqual(new byte[]{0,1,3,120,0,0,0,0}) && Head(new(WidebandMode.Samples),true).SequenceEqual(new byte[]{0,2,3,120,0,0,0,0}),"request for standby and for the status");
        // Written by the node's own Python definition
        byte[] n=Convert.FromHexString("4E310102075BCD150A06B914139D0138FFFDFFF4137B00A0FB2E162E0FDD7246");var w=WidebandWire.ParseStatus(n);T.Check(WidebandWire.RecordLength(n)==32 && WidebandWire.Parse(n) is WidebandStatus,"status length");
        T.Check(w is {Activity:WidebandActivity.DetectorOnly,UptimeMs:123456789,EverySeconds:10,Asleep:false,Rssi:-71,PowerDbm:20,Celsius:-12.34,Humidity:56.78} && w.Supply!.SequenceEqual(new WidebandRail[]{new(5.021,.312),new(-.003,-.012),new(4.987,.16)}),"status fields: "+w);
        n[13]^=1;T.Reject(()=>WidebandWire.ParseStatus(n),"damaged status");
        T.Reject(()=>WidebandWire.Request(new(),"short"u8),"short token");T.Reject(()=>new WidebandRequest(QueueLimit:889).Check(),"queue limit");
    }
    private static void Transform()
    {
        var random=new Random(3);
        foreach(int n in new[]{2,8,64,24,96,768})
        {
            var x=Enumerable.Range(0,n).Select(_=>new Complex(random.NextDouble()-.5,random.NextDouble()-.5)).ToArray();var y=x.ToArray();new Fourier(n).Forward(y);
            for(int k=0;k<n;k++){Complex s=0;for(int i=0;i<n;i++)s+=x[i]*Complex.FromPolarCoordinates(1,-2*Math.PI*((long)i*k%n)/n);if((s-y[k]).Magnitude>1e-10*n)throw new Exception($"transform {n}, bin {k}");}
            T.Check(true,"transform");
        }
    }
}
