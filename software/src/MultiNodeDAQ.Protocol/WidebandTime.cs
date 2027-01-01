using System.Text.Json;
namespace MultiNodeDAQ.Protocol;

/// <summary>Gives the PC time for the FPGA clock of one node. Both clocks run freely and every record arrives with another delay, so only
/// the fastest ones count: the highest straight line below the delays of five minutes. A new run begins when the FPGA clock starts again.
/// Gets all records and notes in order. Node times are seconds of the FPGA clock, PC times seconds of a steady clock.</summary>
/// <param name="all">Keeps every run, for a recording. Otherwise only what the newest data needs.</param>
public sealed class WidebandTime(bool all=false)
{
    /// <summary>From the end of the data to the arrival of the fastest record, measured with the real node at 250 kS/s. That of a report comes on top of its computing time.</summary>
    public const double BlockDelay=.004,ReportDelay=.093;
    private const double Slot=5,Window=300,Firm=60; // s. Before Firm the drift cannot be told from the varying delay.
    private const int MostPpm=150;
    private readonly record struct Point(double Node,double Offset);
    private readonly List<List<Point>> runs=[];
    private readonly ulong[] last=new ulong[13];  // tick of the last record of each channel and of the reports
    private double rate;
    private bool slept=true,byReports;
    private (double Node,double Pc)? fastest;
    private (int Run,int From,int Count) known;private (double Middle,double Height,double Slope) line;
    /// <summary>Number of the run, from 0, or -1 before the first data.</summary>
    public int Run=>runs.Count-1;
    /// <summary>Time of the first sample of a block or report.</summary>
    public static double First(ulong tick)=>tick/WidebandWire.TickHz;
    /// <summary>Middle of the 0.26 s (at 250 kS/s) that a report covers.</summary>
    public double Middle(WidebandReport r)=>First(r.Tick)+4096*r.Step/rate;

    /// <summary>Follows restarts and changes of mode.</summary>
    public void Follow(object value)
    {
        if(value is WidebandNote n)
        {
            var d=n.Details;if(d.TryGetProperty("context",out var c) && c.ValueKind==JsonValueKind.Object)d=c;
            if(d.TryGetProperty("hello",out var h) && h.ValueKind==JsonValueKind.Object)rate=Metadata.Number(h,"rate");
            if(d.TryGetProperty("request",out var q) && q.ValueKind==JsonValueKind.Object && q.TryGetProperty("mode",out var m) && Enum.TryParse<WidebandMode>(m.GetString(),out var mode))
            {slept|=mode==WidebandMode.Standby;byReports=mode is WidebandMode.DetectorLines or WidebandMode.DetectorBrief or WidebandMode.DetectorBandsOnAlarm;}
            return;
        }
        var (source,tick)=value switch{WidebandBlock b=>(b.Source,b.Tick),WidebandReport r=>(12,r.Tick),_=>(-1,0ul)};if(source<0)return;
        if(slept || tick<last[source]){if(!all && runs.Count>0)runs[^1].Clear();runs.Add([]);Array.Clear(last);slept=false;fastest=null;}
        last[source]=tick;
    }
    /// <summary>Takes a record that has just arrived. Returns by how many seconds it is later than usual, or null if it says nothing about the time.</summary>
    public double? Add(object value,double arrived)
    {
        Follow(value);if(rate<=0)return null;
        // Beside a steady stream the reports take longer, and the blocks tell the time better.
        (double End,double Delay)? p=value switch{WidebandBlock b=>(First(b.Tick)+b.Samples*b.Step/rate,BlockDelay),WidebandReport r when byReports=>(First(r.Tick)+8192*r.Step/rate,ReportDelay+r.ComputeMs/1000),_=>null};
        if(p is not {} x)return null;
        double pc=arrived-x.Delay;if(!(fastest is {} f && f.Pc-f.Node<=pc-x.End))fastest=(x.End,pc);
        Add(x.End,pc);return pc-Pc(Run,x.End);
    }
    /// <summary>The fastest record since the last call, for the recording: at this node time the PC clock showed this, at the latest.</summary>
    public (double Node,double Pc)? Fastest(){var f=fastest;fastest=null;return f;}
    public void Add(double node,double pc)
    {
        if(Run<0)return;var p=runs[^1];double offset=pc-node;
        if(p.Count>0 && Math.Floor(node/Slot)<=Math.Floor(p[^1].Node/Slot)){if(offset>=p[^1].Offset || node<Math.Floor(p[^1].Node/Slot)*Slot)return;p[^1]=new(node,offset);}
        else p.Add(new(node,offset));
        known=default;if(!all && p.Count>130)p.RemoveRange(0,60);
    }
    /// <summary>PC time for a time of the node, or null if unknown.</summary>
    public double? Pc(int run,double node)
    {
        if(run<0 || run>=runs.Count || runs[run].Count==0)return null;var p=runs[run];
        double from=Math.Max(p[0].Node,Math.Min(node-Window/2,p[^1].Node-Window));int i=p.FindIndex(x=>x.Node>=from),n=p.FindLastIndex(x=>x.Node<=from+Window)-i+1;
        if(n<1){i=Math.Max(0,i-1);n=Math.Min(2,p.Count-i);} // nothing for more than five minutes
        if(known!=(run,i,n)){line=Line(p.GetRange(i,n));known=(run,i,n);}
        return node+line.Height+line.Slope*(node-line.Middle);
    }
    /// <summary>By how much the PC clock runs faster than that of the node, in millionths.</summary>
    public double DriftPpm=>line.Slope*1e6;
    private static (double Middle,double Height,double Slope) Line(List<Point> p)
    {
        double middle=p.Average(x=>x.Node),height=double.NegativeInfinity,slope=0;int most=p[^1].Node-p[0].Node<Firm?0:MostPpm;
        for(int s=-most;s<=most;s++){double least=double.PositiveInfinity;foreach(var x in p)least=Math.Min(least,x.Offset-s*1e-6*(x.Node-middle));if(least>height){height=least;slope=s*1e-6;}}
        return(middle,height,slope);
    }
}
