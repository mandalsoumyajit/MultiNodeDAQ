using MultiNodeDAQ.Core;
using MultiNodeDAQ.Protocol;
namespace MultiNodeDAQ.Simulator;

/// <summary>Signals of the simulated wideband node: 1 to 1.6 s that repeat without a seam, packed in advance.</summary>
public sealed class WidebandSignal
{
    public const int Length=3<<17;              // whole blocks of every kind, and whole turns of the band oscillator
    public const double MotorHz=1000,CarrierHz=25_000; // made up
    public uint Rate {get;}
    public int Axes {get;}
    public string Kind {get;}
    public int Decimation {get;}
    public int[][] Samples {get;}
    /// <summary>Lines in the signal: frequency and amplitude in ADC codes on X. Y has half and Z a quarter.</summary>
    public (double Hz,double Amplitude)[] Lines {get;}
    private readonly Dictionary<(bool Plain,int Step),(byte[] Payload,int Coding)[]> blocks=[];
    public WidebandSignal(string kind="tones",uint rate=250_000,int axes=3,int seed=1)
    {
        Wire.Check(kind is "quiet" or "tones" or "loud" && rate is 250_000 or 390_625 && axes is 1 or 3,"simulated signal: quiet, tones or loud at 250000 or 390625 S/s, 1 or 3 axes");
        Kind=kind;Rate=rate;Axes=axes;Decimation=rate==250_000?8:12;
        double Grid(double hz)=>Math.Round(hz*Length/rate)*rate/Length;
        Lines=kind=="quiet"?[]:new[]{(MotorHz,4000.0),(2*MotorHz,1500),(3*MotorHz,900),(CarrierHz-MotorHz,2500),(CarrierHz+MotorHz,3200)}.Select(l=>(Grid(l.Item1),l.Item2)).ToArray();
        double noise=kind=="loud"?1_300_000:250;
        Samples=Enumerable.Range(0,axes).Select(a=>
        {
            var random=new Random(seed*100+a);var x=new int[Length];double gain=1.0/(1<<a);
            for(int i=0;i<Length;i++)
            {
                double v=noise*Math.Sqrt(-2*Math.Log(1-random.NextDouble()))*Math.Cos(2*Math.PI*random.NextDouble());
                foreach(var (hz,amplitude) in Lines)v+=gain*amplitude*Math.Cos(2*Math.PI*hz*i/rate+a);
                x[i]=(int)Math.Clamp(Math.Round(v),-8388608,8388607);
            }
            return x;
        }).ToArray();
    }
    public int SamplesPer(int step)=>step>2?512:2048;
    /// <summary>All blocks of one repetition, by group and channel. Step 1 all samples, 2 half rate, 8 or 12 bands.</summary>
    public (byte[] Payload,int Coding)[] Blocks(int step,bool plain,int word)
    {
        lock(blocks)
        {
            if(blocks.TryGetValue((plain,step),out var ready))return ready;
            int[][] channels=step switch
            {
                1=>Samples,
                2=>Samples.Select(x=>Enumerable.Range(0,Length/2).Select(i=>(x[2*i]+x[2*i+1])>>1).ToArray()).ToArray(),
                _=>Samples.SelectMany(x=>Bands(x,step,word)).ToArray()
            };
            int n=SamplesPer(step),groups=channels[0].Length/n;var list=new (byte[],int)[groups*channels.Length];
            Parallel.For(0,list.Length,new ParallelOptions{MaxDegreeOfParallelism=4},i=>
            {
                var x=channels[i%channels.Length].AsSpan(i/channels.Length*n,n);
                if(!plain){list[i]=WidebandCodec.Encode(x);return;}
                var p=new byte[3*n];for(int k=0;k<n;k++)WidebandCodec.P24(p,3*k,x[k]);list[i]=(p,0);
            });
            return blocks[(plain,step)]=list;
        }
    }
    private static int[][] Bands(int[] x,int step,int word)
    {
        const int Lead=4096;var f=new BandFilter(step,word);List<int>[] y=[[],[],[]];
        ulong? start=f.Add(x.AsSpan(Length-Lead*step),(ulong)(Length-Lead*step),y[0],y[1],y[2]);
        f.Add(x,Length,y[0],y[1],y[2]);f.Add(x.AsSpan(0,Lead),2*Length,y[0],y[1],y[2]);
        int skip=(int)((Length-start!.Value)/(ulong)step);return y.Select(v=>v.Skip(skip).Take(Length/step).ToArray()).ToArray();
    }
}
