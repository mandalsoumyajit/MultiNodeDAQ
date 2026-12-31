using System.Diagnostics;
using System.Text.Json;
using MultiNodeDAQ.Acquisition;
using MultiNodeDAQ.Core;
using MultiNodeDAQ.Protocol;
using MultiNodeDAQ.Simulator;

/// <summary>Levels, frequencies, gaps and scaling of the plots, for signals whose values are known.</summary>
static class ViewTests
{
    private static WidebandBlock Block(int source,ulong first,int step,int band,int[] x)
    {
        byte[] raw=new byte[40+3*x.Length];for(int i=0;i<x.Length;i++)WidebandCodec.P24(raw,36+3*i,x[i]);
        return new(source,0,first,band,first*192,step,0,x.Length,0,0,0,1,raw);
    }
    private static JsonElement Look(WidebandView v,double seconds=.1,int axis=0,string spectrum="bands")=>StreamTests.Json(v.Snapshot(seconds,axis,spectrum));
    private static (double Hz,double Db) Peak(JsonElement panel)
    {var db=panel.GetProperty("db").EnumerateArray().Select(x=>x.GetDouble()).ToArray();int i=Array.IndexOf(db,db.Max());return(panel.GetProperty("hz")[i].GetDouble(),db[i]);}
    /// <summary>Reports that arrive together after an outage appear at their own times.</summary>
    private static void Late()
    {
        var v=new WidebandView();v.Begin(250_000,1);const double each=32768/250_000d;
        for(uint i=0;i<100;i++)
        {
            double arrived=1000+i*each+(i%3)*.004;if(i is >=40 and <80)arrived=1000+80*each; // 5.2 s without a connection
            v.Add(new WidebandReport(false,i,i*32768UL,i*32768UL*192,32870,8,1,i,0,0,60,0,0,[[],[]],[[[]],[[]]],[]),arrived);
        }
        var s=StreamTests.Json(v.Snapshot(.1,0,"bands",1000+99*each)).GetProperty("history");var t=s.GetProperty("score_time").EnumerateArray().Select(x=>x.GetDouble()).ToArray();
        T.Check(t.Length==100 && t.Select((x,i)=>Math.Abs(x-(i-99)*each)).Max()<.01,"late reports at their own times");
    }
    /// <summary>Blocks from before a change of mode, and bands after an alarm, do not stay on the screen.</summary>
    private static void Changed()
    {
        var hello=new{rate=250_000,axes=1};void To(WidebandView v,string mode)=>v.Add(WidebandNote.Create("settings",new{request=new{mode},hello}),0);
        WidebandReport Report(ulong first)=>new(false,1,first,first*192,32870,8,1,3,0,0,60,0,0,[[],[]],[[[]],[[]]],[]);string Content(WidebandView v)=>Look(v).GetProperty("content").GetString()!;
        foreach(var (mode,late,want) in new[]{("DetectorLines",0UL,"none"),("DetectorBandsOnAlarm",0UL,"bands"),("DetectorBandsOnAlarm",1_000_000UL,"none"),("DetectorAndBands",1_000_000UL,"bands")})
        {
            var v=new WidebandView();To(v,mode);for(int c=0;c<3;c++)v.Add(Block(c,65536,8,32870,new int[512]),1);v.Add(Report(65536+late),2);T.Check(Content(v)==want,$"{mode}, report {late} samples later: {Content(v)}");
        }
    }
    /// <summary>The noise floor lies at the frequencies of its blocks: 64 bins each, from bin 0 and from bin 2880.</summary>
    private static void Floor()
    {
        var v=new WidebandView();v.Begin(250_000,1);double[] motor=new double[41],speed=new double[53];motor[10]=speed[35]=40;const double bin=250_000/8d/8192;
        v.Add(new WidebandReport(false,1,0,0,32870,8,1,3,0,0,60,0,0,[[],[]],[[motor],[speed]],[]),1);
        foreach(var (name,want) in new[]{("motor",(640+31.5)*bin),("speed",250_000*102/1024d+(2880+35*64+31.5-4096)*bin)})
        {
            var p=Look(v).GetProperty("spectra").EnumerateArray().Single(s=>s.GetProperty("name").GetString()==name);var db=p.GetProperty("floor_db").EnumerateArray().Select(x=>x.GetDouble()).ToArray();double got=p.GetProperty("floor_hz")[Array.IndexOf(db,db.Max())].GetDouble();
            T.Check(Math.Abs(got-want)<.01,$"noise floor of the {name} band: {got:F0} Hz for {want:F0} Hz");
        }
    }
    public static void Run()
    {
        Late();Changed();Floor();
        foreach(var (rate,size) in new[]{(250_000,65_536),(390_625,98_304)})
        {
            int step=rate==250_000?8:12;double df=(double)rate/size;int word=step==8?100:64;double centre=(double)rate*word/1024;
            // One tone in each band, both in the middle of a frequency bin, so the Hann window gives the exact amplitude.
            double low=Math.Round(1000/df)*df,high=centre+Math.Round(1500/df)*df;const double A=100_000,B=50_000;
            int total=size+2048*8;total=total/6144*6144;var x=Enumerable.Range(0,total).Select(i=>(int)Math.Round(A*Math.Cos(2*Math.PI*low*i/rate)+B*Math.Cos(2*Math.PI*high*i/rate+1))).ToArray();
            void Check(WidebandView v,string name,string kind,double hz,double amplitude,double tolerance)
            {
                var p=Look(v,.1,0,kind=="full"?"full":"bands").GetProperty("spectra").EnumerateArray().Single(s=>s.GetProperty("name").GetString()==kind);T.Check(p.GetProperty("measured").GetBoolean(),$"{name} {kind}: measured");
                var (f,db)=Peak(p);T.Check(Math.Abs(f-hz)<1e-6*rate && Math.Abs(db-20*Math.Log10(amplitude))<tolerance,$"{name} at {rate}, {kind}: {f:F2} Hz {db:F3} dB for {hz:F2} Hz {20*Math.Log10(amplitude):F3} dB");
            }
            var full=new WidebandView();full.Begin(rate,1);for(int i=0;i<total;i+=2048)full.Add(Block(0,(ulong)i,1,0,x[i..(i+2048)]),double.NaN);
            Check(full,"all samples","motor",low,A,.01);Check(full,"all samples","speed",high,B,.01);Check(full,"all samples","full",low,A,.01);
            var half=new WidebandView();half.Begin(rate,1);for(int i=0;i+4096<=total;i+=4096)half.Add(Block(0,(ulong)i,2,0,Enumerable.Range(0,2048).Select(k=>(x[i+2*k]+x[i+2*k+1])>>1).ToArray()),double.NaN);
            Check(half,"half rate","motor",low,A,.01);Check(half,"half rate","speed",high,B*Math.Cos(Math.PI*high/rate),.01); // the mean of two samples lowers high frequencies
            var filter=new BandFilter(step,word);List<int>[] y=[[],[],[]];ulong start=filter.Add(x,0,y[0],y[1],y[2])!.Value;
            var more=Enumerable.Range(0,2*total).Select(i=>(int)Math.Round(A*Math.Cos(2*Math.PI*low*i/rate)+B*Math.Cos(2*Math.PI*high*i/rate+1))).ToArray();foreach(var l in y)l.Clear();filter.Reset();start=filter.Add(more,0,y[0],y[1],y[2])!.Value;
            var bands=new WidebandView();bands.Begin(rate,1);for(int i=0;i+512<=y[0].Count;i+=512)for(int c=0;c<3;c++)bands.Add(Block(c,start+(ulong)(i*step),step,32768+word,y[c].GetRange(i,512).ToArray()),double.NaN);
            Check(bands,"bands","motor",low,A,.05);Check(bands,"bands","speed",high,B,.05);
            T.Check(Look(bands).GetProperty("content").GetString()=="bands" && Look(bands,.1,0,"full").GetProperty("spectra").GetArrayLength()==2,"no full spectrum from bands");
        }
        Gaps();Reports();Speed();
    }
    private static void Gaps()
    {
        var v=new WidebandView();v.Begin(250_000,3);for(int g=0;g<60;g++)if(g!=50)for(int a=0;a<3;a++)v.Add(Block(a,(ulong)g*2048,1,0,Enumerable.Repeat((a+1)*1000+(g==55?500:0),2048).ToArray()),double.NaN);
        var w=Look(v,.12).GetProperty("wave");var gap=w.GetProperty("gaps").EnumerateArray().Single();T.Check(Math.Abs(gap.GetProperty("length_ms").GetDouble()-8.192)<1e-9 && Math.Abs(gap.GetProperty("start_ms").GetDouble()+81.92)<1e-9,"position of the gap: "+gap);
        var lo=w.GetProperty("minimum")[1].EnumerateArray().ToArray();T.Check(lo.Count(x=>x.ValueKind==JsonValueKind.Null) is >=39 and <=42 && lo.Where(x=>x.ValueKind==JsonValueKind.Number).All(x=>x.GetDouble()>=2000),"gap stays empty");
        T.Check(w.GetProperty("maximum")[2].EnumerateArray().Where(x=>x.ValueKind==JsonValueKind.Number).Max(x=>x.GetDouble())==3500,"highest value is kept");
        T.Check(Look(v).GetProperty("spectra")[0].GetProperty("measured").GetBoolean(),"spectrum from the 50 blocks before the gap");
        var few=new WidebandView();few.Begin(250_000,1);for(int g=0;g<60;g++)if(g!=30)few.Add(Block(0,(ulong)g*2048,1,0,new int[2048]),double.NaN);T.Check(!Look(few).GetProperty("spectra")[0].GetProperty("measured").GetBoolean(),"no spectrum across a gap");
        v.Add(Block(0,0,1,0,new int[2048]),double.NaN);T.Check(Look(v).GetProperty("wave").GetProperty("end_sample").GetString()=="122880","late data does not move the end");
    }
    private static void Reports()
    {
        // Lines and noise floor of a report must lie on the spectrum of the same signal.
        using var stop=new CancellationTokenSource();
        foreach(var mode in new[]{WidebandMode.DetectorAndSamples,WidebandMode.DetectorAndBands,WidebandMode.DetectorLines})Task.Run(async()=>
        {
            await using var sim=new WidebandSimulator(new());sim.Start();await using var node=StreamTests.Connect(sim.Port,new(mode));var view=new WidebandView();double t=0;
            node.Attach(i=>view.Add(i.Value,t+=.001),"display");node.Start();await Task.Delay(2500);
            var all=Look(view).GetProperty("spectra").EnumerateArray().ToArray();T.Check(all.Length==2,"two panels");
            foreach(var p in all)
            {
                var lines=p.GetProperty("lines").EnumerateArray().ToArray();T.Check(lines.Length==(p.GetProperty("name").GetString()=="motor"?3:2),$"{mode}: lines");
                if(mode==WidebandMode.DetectorLines){T.Check(!p.GetProperty("measured").GetBoolean(),"reports only: nothing measured");continue;}
                var hz=p.GetProperty("hz").EnumerateArray().Select(x=>x.GetDouble()).ToArray();var db=p.GetProperty("db").EnumerateArray().Select(x=>x.GetDouble()).ToArray();
                foreach(var l in lines){double f=l.GetProperty("hz").GetDouble(),want=l.GetProperty("db").GetDouble(),got=Enumerable.Range(0,hz.Length).Where(i=>Math.Abs(hz[i]-f)<4).Max(i=>db[i]);T.Check(got<want+.3 && got>want-1.7,$"{mode}: line at {f:F0} Hz has {want:F1} dB in the report and {got:F1} dB in the spectrum");}
                double floor=p.GetProperty("floor_db").EnumerateArray().Average(x=>x.GetDouble()),power=10*Math.Log10(db.Select((d,i)=>(d,i)).Where(x=>lines.All(l=>Math.Abs(hz[x.i]-l.GetProperty("hz").GetDouble())>60)).Average(x=>Math.Pow(10,x.d/10)));
                T.Check(power-floor is >1 and <6,$"{mode}: noise floor {floor:F1} dB, highest bins {power:F1} dB"); // the plot shows the highest of several bins
            }
            T.Check(Look(view).GetProperty("history").GetProperty("score").GetArrayLength()>5 && Look(view).GetProperty("history").GetProperty("queued").GetArrayLength()>5,"histories");
        }).GetAwaiter().GetResult();
    }
    private static void Speed()
    {
        var v=new WidebandView();v.Begin(250_000,3);var random=new Random(1);var x=Enumerable.Range(0,2048).Select(_=>random.Next(-1_000_000,1_000_000)).ToArray();for(int g=0;g<300;g++)for(int a=0;a<3;a++)v.Add(Block(a,(ulong)g*2048,1,0,x),double.NaN);
        var clock=Stopwatch.StartNew();for(int i=0;i<20;i++)_=JsonSerializer.Serialize(v.Snapshot(2,1));double ms=clock.Elapsed.TotalMilliseconds/20;T.Check(ms<100,$"plots take {ms:F0} ms");Console.WriteLine($"  Plot data for 2 s of three axes: {ms:F1} ms.");
    }
}
