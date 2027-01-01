using MultiNodeDAQ.Protocol;
namespace MultiNodeDAQ.Acquisition;

/// <summary>Gives the bands to the nodes that hear a source best, within the data rate of their Wi-Fi channel.</summary>
/// <param name="Mbit">Limit for each channel in Mbit/s.</param>
/// <param name="Most">Most nodes of a channel that get the bands at the same time.</param>
public sealed record WidebandBudget(bool Automatic=false,double Mbit=20,int Most=2)
{
    /// <summary>Of the last eight reports, about one second, so many must have an alarm. Single ones at the limit of the detector do not count.</summary>
    public const int Lasting=6;
    /// <summary>The bands stay this long after the last alarm, and at least this long after they were given.</summary>
    public const double AfterAlarm=5,AtLeast=3;
    /// <summary>Another node must be stronger by this many dB to take over, so that two similar ones do not take turns.</summary>
    public const double Advantage=3;
    public void Check()=>Wire.Check(Mbit is >=1 and <=1000 && Most is >=1 and <=100,"data limit from 1 to 1000 Mbit/s, 1 to 100 nodes");
    /// <summary>Names of the nodes that should have the bands now. Only nodes that were set to send all reports take part.</summary>
    public HashSet<string> Choose(IReadOnlyCollection<WidebandLoad> nodes)
    {
        var chosen=new HashSet<string>();if(!Automatic)return chosen;
        foreach(var channel in nodes.GroupBy(n=>n.Channel))
        {
            // What the user has asked for comes first, with its usual rate, because an alarm also makes the signals harder to pack.
            double left=Mbit-channel.Sum(n=>n.Request.UsualMbit(n.Axes));int count=0;
            foreach(var n in channel.Where(n=>n.Request.Mode==WidebandMode.DetectorLines && n.AlarmAge<AfterAlarm).OrderByDescending(Rank).ThenBy(n=>n.Name,StringComparer.Ordinal))
            {
                double more=(n.Request with{Mode=WidebandMode.DetectorAndBands}).UsualMbit(n.Axes)-n.Request.UsualMbit(n.Axes);
                if(count>=Most || more>left)break;
                left-=more;count++;chosen.Add(n.Name);
            }
        }
        return chosen;
    }
    /// <summary>A weak radio signal comes last, because its data takes more time on the air.</summary>
    private static double Rank(WidebandLoad n)=>n.Level+(n.ExtraAge is {} age?Advantage+(age<AtLeast?10_000:0):0)-(n.Weak?1000:0);
}
/// <param name="Request">What the user has asked for.</param>
/// <param name="AlarmAge">Seconds since the last alarm that lasted.</param>
/// <param name="Level">Strength of the lines found by the node, all axes together, in dB re one ADC code.</param>
/// <param name="ExtraAge">Seconds since the node was given the bands, or null.</param>
public sealed record WidebandLoad(string Name,int Channel,WidebandRequest Request,int Axes,double AlarmAge,double Level,bool Weak,double? ExtraAge,double Mbit);
