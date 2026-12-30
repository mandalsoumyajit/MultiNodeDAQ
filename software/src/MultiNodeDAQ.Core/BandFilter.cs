namespace MultiNodeDAQ.Core;

/// <summary>Splits a stream of all samples into a low band, and a band around a centre frequency moved to 0 Hz.
/// Windowed-sinc low-pass filter (Kaiser window, about 100 dB), then 1/8 or 1/12 of the rate.
/// Flat to 0.4 and closed from 0.6 of the output rate. The shifted band has half the amplitude: x·exp(-2jπ·word·n/1024).</summary>
public sealed class BandFilter
{
    private readonly double[] taps,cosine;
    private readonly int word;
    private readonly double[][] history;  // written twice, so that the newest taps.Length values are always in one piece
    private int at,filled;
    public int Step {get;}
    public BandFilter(int step,int word)
    {
        if(step is not (8 or 12))throw new ArgumentException("Decimation is 8 or 12");
        Step=step;this.word=word;int half=16*step;const double Beta=10;
        taps=Enumerable.Range(-half,2*half+1).Select(i=>
        {
            double x=Math.PI*i/step,r=(double)i/half;return(i==0?1:Math.Sin(x)/x)*Bessel(Beta*Math.Sqrt(1-r*r));
        }).ToArray();
        double sum=taps.Sum();for(int i=0;i<taps.Length;i++)taps[i]/=sum;
        cosine=Enumerable.Range(0,1024).Select(i=>Math.Cos(2*Math.PI*i/1024)).ToArray();
        history=Enumerable.Range(0,3).Select(_=>new double[2*taps.Length]).ToArray();
    }
    /// <summary>Modified Bessel function of order 0, for the Kaiser window.</summary>
    private static double Bessel(double x){double sum=1,term=1;for(int k=1;term>1e-17*sum;k++){term*=x/(2*k)*(x/(2*k));sum+=term;}return sum;}
    public void Reset(){at=filled=0;}
    /// <summary>Filters samples that follow the ones before without a gap. Call Reset at a gap.
    /// Outputs belong to samples whose index is a multiple of Step. Returns the index of the first one, or null.</summary>
    public ulong? Add(ReadOnlySpan<int> x,ulong first,List<int> low,List<int>? real=null,List<int>? imaginary=null)
    {
        int n=taps.Length,centre=n/2;ulong? start=null;
        for(int i=0;i<x.Length;i++)
        {
            ulong index=first+(ulong)i;double v=x[i];
            history[0][at]=history[0][at+n]=v;
            if(real is not null)
            {
                int p=(int)(index*(ulong)word&1023);
                history[1][at]=history[1][at+n]=v*cosine[p];
                history[2][at]=history[2][at+n]=v*cosine[(p+256)&1023];   // -sin
            }
            at=at+1==n?0:at+1;if(filled<n)filled++;
            if(filled<n || index<(ulong)centre || (index-(ulong)centre)%(ulong)Step!=0)continue;
            start??=index-(ulong)centre;low.Add(Output(0));
            if(real is not null){real.Add(Output(1));imaginary!.Add(Output(2));}
        }
        return start;
    }
    private int Output(int k)
    {
        var h=history[k].AsSpan(at,taps.Length);int n=h.Length,centre=n/2;double sum=h[centre]*taps[centre];
        for(int i=0;i<centre;i++)sum+=(h[i]+h[n-1-i])*taps[i];   // the filter is symmetric
        return (int)Math.Clamp(Math.Round(sum),-8388608,8388607);
    }
}
