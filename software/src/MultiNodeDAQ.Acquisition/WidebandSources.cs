using MultiNodeDAQ.Protocol;
namespace MultiNodeDAQ.Acquisition;

/// <summary>Where a node stands, in metres on a plane of the user's choice.</summary>
/// <param name="CorrectionDb">Added to the levels of this node, if its coils are less sensitive than those of the others.</param>
public sealed record WidebandPlace(double X,double Y,double CorrectionDb=0)
{
    public void Check()=>Wire.Check(Math.Abs(X)<=1e6 && Math.Abs(Y)<=1e6 && Math.Abs(CorrectionDb)<=60,"position within 1000 km, correction within 60 dB");
}
/// <summary>One detector report on the PC clock, with its clear lines in rising order.</summary>
public sealed class WidebandHeard
{
    /// <summary>A line with less surprise than this may be noise.</summary>
    public const double Clear=5;
    public double Time {get;}
    public WidebandReport Report {get;}
    /// <summary>Frequency, and strength of all axes together in dB.</summary>
    public (double Hz,double Level)[] Lines {get;}
    private readonly double bin,needed;
    public WidebandHeard(double time,WidebandReport r,double rate)
    {
        Time=time;Report=r;bin=rate/r.Step/8192;needed=5.7+1.3*r.Axes; // so far above the mean noise of an axis, all axes together make a clear line
        Lines=r.Lines.SelectMany(b=>b).Where(l=>l.Surprise>Clear).Select(l=>(l.Hz,10*Math.Log10(l.LevelDb.Sum(d=>Math.Pow(10,d/10))))).Where(l=>double.IsFinite(l.Item2)).OrderBy(l=>l.Hz).ToArray();
        centre=WidebandWire.Centre(r.Band,rate);
    }
    private readonly double centre;
    /// <summary>Strength that a line of this frequency needs to be clear at this node, or null if the report does not tell.</summary>
    public double? Needed(double hz)
    {
        int k=hz<12_500?0:1,at=(int)Math.Floor((k==0?hz/bin:(hz-centre)/bin+4096-WidebandWire.SpeedFloorBin)/64);double sum=0;int n=0;
        foreach(var axis in Report.Floor[k])if(at>=0 && at<axis.Length && axis[at]>-30){sum+=Math.Pow(10,axis[at]/10);n++;}
        return n==0?null:10*Math.Log10(sum/n)+needed;
    }
}
/// <summary>A node with its last reports, the oldest first.</summary>
public sealed record WidebandEar(string Name,WidebandPlace? Place,WidebandHeard[] Reports);
/// <param name="Same">Both hear the same source.</param>
/// <param name="Follows">The alarm of the second node comes from this source as well.</param>
/// <param name="Level">How much stronger the second node hears it, in dB.</param>
/// <param name="Limit">From this level on the second node would hear it, if it does not. Null if this is not known.</param>
public readonly record struct WidebandComparison(bool Same,bool Follows,double Level,double? Limit);
/// <param name="Level">Strength at this node against the strongest one, in dB.</param>
public sealed record WidebandMember(string Name,double Level,bool Alarm);
/// <param name="Members">The strongest node comes first.</param>
/// <param name="Radius">About two thirds of the positions are right within this distance, in m.</param>
/// <param name="Even">Equally strong at four nodes or more. This is the case for a distant source, such as a machine or a radio transmitter.</param>
public sealed record WidebandFound(WidebandMember[] Members,double Time,double MotorHz,double? X,double? Y,double? Radius,bool Even);

/// <summary>One source over time.</summary>
public sealed class WidebandSourceTrack(double began)
{
    public int Id {get;internal set;}
    public double Began {get;}=began;
    public double Last {get;internal set;}
    public WidebandFound Found {get;internal set;}=null!;
    public HashSet<string> Nodes {get;}=[];
    public List<(double Time,double X,double Y,double Radius)> Path {get;}=[];
    internal WidebandHeard[] Reports=[];
    internal WidebandPlace? Place;        // of the node that heard it best
    internal double Told;
    internal double Due;                  // it counts as a source of its own if it still exists at this time
    internal readonly Dictionary<string,double> Alarms=[]; // when each node last took part with an alarm
}

/// <summary>Puts the reports of neighbouring nodes together: who hears the same source, and roughly where it is.
/// Two nodes hear the same source if their reports share lines at the same time, all with the same level ratio. The motor
/// frequency alone is not enough, because two nodes may follow different motors of one machine.</summary>
public sealed class WidebandSources
{
    /// <summary>So many reports count, about one second.</summary>
    public const int Window=8;
    /// <summary>So many lines of each report must agree, within so many Hz and with the same level ratio within so many dB.</summary>
    public const int Shared=3;
    public const double SameHz=4,SameRatio=8;
    /// <summary>Nodes farther apart than this never hear the same source, in m.</summary>
    public const double Reach=150;
    /// <summary>A track ends this long after the last alarm, in s.</summary>
    public const double Keep=5;
    /// <summary>The detector of a node keeps its alarm for up to about 2 s after it has lost a source, without lines in common with the others.
    /// A node that hears two sources may fit neither while it changes over. So beside other tracks, a new one has to last if it has
    /// only one node with an alarm, or if all of them took part in the others during this time, in s. That long at nearly the same motor
    /// frequency, half as long at another one.</summary>
    public const double Fading=3;
    /// <summary>Scatter of a level around the 1/r³ law, in dB. Most of it comes from the unknown direction of the source's field.</summary>
    public const double Scatter=4;
    /// <summary>Four nodes or more within this span count as equally strong, in dB.</summary>
    public const double EvenDb=3;
    private const double SameTime=.1,Old=2,Motors=.05; // the motors of one machine differ by less
    private readonly List<WidebandSourceTrack> current=[],waiting=[],ended=[];
    private int count;
    public IReadOnlyList<WidebandSourceTrack> Current=>current;
    /// <summary>The last ones, the newest first.</summary>
    public IReadOnlyList<WidebandSourceTrack> Ended=>ended;

    private sealed class Listener(WidebandEar ear,double now)
    {
        public readonly WidebandEar Ear=ear;
        public readonly WidebandHeard[] Recent=ear.Reports.TakeLast(Window).Where(r=>now-r.Time<Old+Window*.2).ToArray();
        public readonly bool Alarm=ear.Reports.TakeLast(Window).Where(r=>now-r.Time<Old+Window*.2).Count(r=>r.Report.Alarm)>=WidebandBudget.Lasting && !Fades(ear.Reports);
        public double Level=>Recent.Length==0?double.NegativeInfinity:Median(Recent.Select(r=>r.Lines.Length==0?-200:10*Math.Log10(r.Lines.Sum(l=>Math.Pow(10,l.Level/10)))))+(Ear.Place?.CorrectionDb??0);
    }
    /// <summary>The score of a node holds 85% of the one before. So two reports tell which score the present signal alone would keep up.
    /// If that is less than half, the source has just gone, and the alarm is only what is left of it.</summary>
    public static bool Fades(WidebandHeard[] reports)
    {
        if(reports.Length==0)return false;var last=reports[^1].Report;
        for(int i=reports.Length-2;i>=0;i--)
        {
            long n=(long)last.Number-reports[i].Report.Number;if(n is <0 or >6)return false;if(n<4)continue;
            double held=Math.Pow(.85,n);return(last.Score-held*reports[i].Report.Score)/(1-held)<last.Score/2;
        }
        return false;
    }
    /// <summary>Takes the last reports of all nodes. Returns the tracks that ended.</summary>
    public IReadOnlyList<WidebandSourceTrack> Update(IEnumerable<WidebandEar> nodes,double now)
    {
        var all=nodes.Select(n=>new Listener(n,now)).Where(n=>n.Recent.Length>0 && now-n.Recent[^1].Time<Old).ToArray();
        var found=new List<(WidebandFound Found,WidebandHeard[] Reports,WidebandPlace? Place)>();var taken=new HashSet<string>();
        foreach(var first in all.Where(n=>n.Alarm).OrderByDescending(n=>n.Level).ThenBy(n=>n.Ear.Name,StringComparer.Ordinal))
            if(!taken.Contains(first.Ear.Name)){var f=Around(first,all,taken);found.Add((f,first.Recent,first.Ear.Place));}
        Follow(found,now);var over=current.Where(t=>now-t.Last>Keep).ToArray();
        foreach(var t in over){current.Remove(t);ended.Insert(0,t);}
        if(ended.Count>20)ended.RemoveRange(20,ended.Count-20);
        return over;
    }
    private static WidebandFound Around(Listener first,Listener[] all,HashSet<string> taken)
    {
        var members=new List<(Listener Node,double Level)>{(first,0)};var silent=new List<(WidebandPlace Place,double Limit)>();taken.Add(first.Ear.Name);int deaf=0;
        foreach(var n in all.Where(n=>n!=first).OrderByDescending(n=>n.Alarm).ThenByDescending(n=>n.Level))
        {
            double correction=(n.Ear.Place?.CorrectionDb??0)-(first.Ear.Place?.CorrectionDb??0);
            if(first.Ear.Place is {} a && n.Ear.Place is {} b && Math.Sqrt((a.X-b.X)*(a.X-b.X)+(a.Y-b.Y)*(a.Y-b.Y))>Reach)continue;
            var c=Compare(first.Recent,n.Ear.Reports);
            // A node between two sources hears both. If its alarm comes from the other one, it takes part here and there.
            if(n.Alarm && c.Follows)taken.Add(n.Ear.Name);
            if(c.Same)members.Add((n,c.Level+correction));
            else if(c.Limit is {} l && !n.Alarm){if(l+correction<0)deaf++;if(n.Ear.Place is {} p)silent.Add((p,l+correction));}
        }
        var heard=members.OrderByDescending(m=>m.Level).ToArray();double top=heard[0].Level;
        bool even=heard.Length>=4 && deaf==0 && top-heard[^1].Level<EvenDb;
        var placed=heard.Where(m=>m.Node.Ear.Place is not null).Select(m=>(m.Node.Ear.Place!,m.Level)).ToArray();var at=even || placed.Length<2?null:Locate(placed,silent);
        return new(heard.Select(m=>new WidebandMember(m.Node.Ear.Name,m.Level-top,m.Node.Alarm)).ToArray(),first.Recent[^1].Time,Motor(first.Recent),at?.X,at?.Y,at?.Radius,even);
    }
    /// <summary>Compares reports of the same time. One source gives all of its lines the same level ratio between two nodes. The lines at
    /// the motor frequency of a tell this ratio, and those at the motor frequency of b tell whether b follows the same source.</summary>
    public static WidebandComparison Compare(WidebandHeard[] a,WidebandHeard[] b)
    {
        int together=0,j=0;var shared=new List<double>();var mine=new List<double>();var yours=new List<double>();var limits=new List<double>();var needed=new List<double>();double ma=Motor(a),mb=a.Length==0?0:Motor(b.Where(x=>x.Time>=a[0].Time-SameTime && x.Time<=a[^1].Time+SameTime));
        foreach(var x in a)
        {
            while(j+1<b.Length && Math.Abs(b[j+1].Time-x.Time)<=Math.Abs(b[j].Time-x.Time))j++;
            if(b.Length==0 || Math.Abs(b[j].Time-x.Time)>SameTime)continue;
            together++;var y=b[j];int k=0;double fa=x.Report.MotorHz>0?x.Report.MotorHz:ma,fb=y.Report.MotorHz>0?y.Report.MotorHz:mb;
            foreach(var l in x.Lines)
            {
                while(k<y.Lines.Length && y.Lines[k].Hz<=l.Hz-SameHz)k++;
                if(k==y.Lines.Length)break;
                if(k+1<y.Lines.Length && Math.Abs(y.Lines[k+1].Hz-l.Hz)<Math.Abs(y.Lines[k].Hz-l.Hz))k++;
                if(Math.Abs(y.Lines[k].Hz-l.Hz)>=SameHz)continue;
                double d=y.Lines[k].Level-l.Level;k++;shared.Add(d);if(OfMotor(l.Hz,fa))mine.Add(d);if(OfMotor(l.Hz,fb))yours.Add(d);
            }
            needed.Clear();foreach(var l in x.Lines)if(y.Needed(l.Hz) is {} n)needed.Add(n-l.Level);
            if(needed.Count>Shared){needed.Sort();limits.Add(needed[Shared]);}
        }
        if(together<Window/2)return new(false,false,0,null);
        // The same motor frequency and common lines are enough for the alarm, also if a second source blurs the ratio.
        bool equal=ma>0 && Math.Abs(mb/ma-1)<.01 && shared.Count>=Shared*together;
        if(mine.Count>=together)
        {
            double ratio=Median(mine);var group=shared.Where(d=>Math.Abs(d-ratio)<SameRatio).ToArray();
            if(group.Length>=Shared*together)return new(true,equal || yours.Count>=together && Math.Abs(Median(yours)-ratio)<SameRatio,Median(group),null);
        }
        return new(false,equal,0,limits.Count==0?null:Median(limits));
    }
    /// <summary>A frequency that was really reported. The mean of two sources would belong to none.</summary>
    private static double Motor(IEnumerable<WidebandHeard> r){var m=r.Where(x=>x.Report.MotorHz>0).Select(x=>x.Report.MotorHz).Order().ToArray();return m.Length==0?0:m[(m.Length-1)/2];}
    /// <summary>The motors of one machine run at slightly different speeds.</summary>
    private static bool OfMotor(double hz,double motor)
    {
        if(motor<=0)return false;double order=hz/motor;foreach(int h in Orders)if(Math.Abs(order/h-1)<Motors-.01)return true;return false;
    }
    private static readonly int[] Orders=[1,5,7,11,13];
    /// <summary>Most likely position for levels that fall as 1/r³, from a source of unknown strength above the nodes. Nodes that hear nothing help as well.</summary>
    private static (double X,double Y,double Radius)? Locate((WidebandPlace Place,double Level)[] heard,List<(WidebandPlace Place,double Limit)> silent)
    {
        double x0=heard.Min(h=>h.Place.X),x1=heard.Max(h=>h.Place.X),y0=heard.Min(h=>h.Place.Y),y1=heard.Max(h=>h.Place.Y),span=Math.Max(x1-x0,y1-y0);if(!(span>0))return null;
        double cx=(x0+x1)/2,cy=(y0+y1)/2;var near=silent.OrderBy(s=>(s.Place.X-cx)*(s.Place.X-cx)+(s.Place.Y-cy)*(s.Place.Y-cy)).Take(12).ToArray();
        double[] heights=[.05,.15,.3,.5,.8];double scatter=Scatter*Math.Sqrt(1+1.0/heard.Length);
        (double X,double Y,double Radius) Look(double ax,double bx,double ay,double by,int n)
        {
            var value=new double[n*n];double best=double.NegativeInfinity;Span<double> far=stackalloc double[heard.Length<=256?heard.Length:0];double[]? many=heard.Length>256?new double[heard.Length]:null;if(many is not null)far=many;
            var ll=new double[n*n*heights.Length];
            for(int i=0;i<n;i++)for(int j=0;j<n;j++)for(int h=0;h<heights.Length;h++)
            {
                double x=ax+(bx-ax)*i/(n-1),y=ay+(by-ay)*j/(n-1),z=heights[h]*span,strength=0,sum=0;
                // Nodes on a circle allow a second solution farther out, for a much stronger source. Places near the nodes are more likely.
                double ox=Math.Max(0,Math.Max(x0-x,x-x1)),oy=Math.Max(0,Math.Max(y0-y,y-y1));sum-=2*Math.Sqrt(ox*ox+oy*oy)/span;
                for(int k=0;k<heard.Length;k++){var p=heard[k];double dx=x-p.Place.X,dy=y-p.Place.Y;far[k]=p.Level+30*Math.Log10(dx*dx+dy*dy+z*z);strength+=far[k]/heard.Length;}
                for(int k=0;k<heard.Length;k++)sum-=(far[k]-strength)*(far[k]-strength)/2/Scatter/Scatter;
                foreach(var (p,limit) in near){double dx=x-p.X,dy=y-p.Y,over=(strength-30*Math.Log10(dx*dx+dy*dy+z*z)-limit)/scatter;sum+=Math.Log(.02+.98/(1+Math.Exp(1.7*over)));}
                ll[(i*n+j)*heights.Length+h]=sum;best=Math.Max(best,sum);
            }
            double total=0,mx=0,my=0,r=0;
            for(int i=0;i<n*n;i++)for(int h=0;h<heights.Length;h++)value[i]+=Math.Exp(ll[i*heights.Length+h]-best);
            for(int i=0;i<n;i++)for(int j=0;j<n;j++){double w=value[i*n+j];total+=w;mx+=w*(ax+(bx-ax)*i/(n-1));my+=w*(ay+(by-ay)*j/(n-1));}
            mx/=total;my/=total;for(int i=0;i<n;i++)for(int j=0;j<n;j++){double dx=ax+(bx-ax)*i/(n-1)-mx,dy=ay+(by-ay)*j/(n-1)-my;r+=value[i*n+j]/total*(dx*dx+dy*dy);}
            return(mx,my,Math.Sqrt(r));
        }
        double edge=1.5*span;var rough=Look(x0-edge,x1+edge,y0-edge,y1+edge,41);double step=(Math.Max(x1-x0,y1-y0)+2*edge)/40,around=Math.Max(3*rough.Radius,3*step);
        return rough.Radius>6*step?rough:Look(rough.X-around,rough.X+around,rough.Y-around,rough.Y+around,31);
    }
    /// <summary>A found source continues the track whose lines it shares, or whose nodes if the track was away for a moment.</summary>
    private void Follow(List<(WidebandFound Found,WidebandHeard[] Reports,WidebandPlace? Place)> found,double now)
    {
        var pairs=new List<(double Rank,int Track,int Found)>();var before=current.Concat(waiting).ToArray();
        for(int t=0;t<before.Length;t++)for(int f=0;f<found.Count;f++)
        {
            var old=before[t].Found.Members.Select(m=>m.Name).ToHashSet();var names=found[f].Found.Members.Select(m=>m.Name).ToArray();int common=names.Count(old.Contains);
            double change=Math.Abs(found[f].Found.MotorHz/Math.Max(1,before[t].Found.MotorHz)-1);if(change>Motors)continue;
            // The node that was the strongest may have lost the source. Then the others tell where it goes on.
            var overlap=Overlap(before[t].Reports,found[f].Reports);if(overlap is false && !(change<.01 && common>1) || common==0 && (overlap is true || !Near(before[t],found[f])))continue;
            // At a node between two sources, the alarm may change over from one to the other. The motor frequency tells them apart.
            pairs.Add(((change<.01?20:0)+(overlap is true?.5:0)-(t<current.Count?0:.5)+common/(double)(old.Count+names.Length-common),t,f));
        }
        var usedTracks=new HashSet<int>();var usedFound=new HashSet<int>();
        foreach(var p in pairs.OrderByDescending(p=>p.Rank))if(!usedTracks.Contains(p.Track) && !usedFound.Contains(p.Found)){usedTracks.Add(p.Track);usedFound.Add(p.Found);Put(before[p.Track],found[p.Found]);}
        for(int f=0;f<found.Count;f++)if(!usedFound.Contains(f)){var t=new WidebandSourceTrack(found[f].Reports.First(r=>r.Report.Alarm).Time){Due=now+Wait(found[f].Found)};waiting.Add(t);Put(t,found[f]);}
        foreach(var t in waiting.Where(t=>t.Last==now).ToArray())
            // It is the old source, if the old track has just lost the node that it followed
            if(current.Find(c=>c.Last<now && t.Found.Members.Any(m=>m.Alarm && In(c,m.Name)) && Alike(c,t.Found)) is {} lost){waiting.Remove(t);Put(lost,(t.Found,t.Reports,t.Place));}
        foreach(var t in waiting.ToArray())if(t.Last==now && now>=t.Due){t.Id=++count;waiting.Remove(t);current.Add(t);}else if(now-t.Last>.5)waiting.Remove(t);
        double Wait(WidebandFound f)
        {
            var loud=f.Members.Where(m=>m.Alarm).ToArray();if(current.Count==0 || loud.Length>1 && !loud.All(m=>current.Any(t=>In(t,m.Name))))return 0;
            return current.Any(t=>Alike(t,f) && loud.Any(m=>In(t,m.Name)))?Fading:Fading/2;
        }
        bool In(WidebandSourceTrack t,string name)=>t.Alarms.TryGetValue(name,out double at) && now-at<Fading;
        static bool Alike(WidebandSourceTrack t,WidebandFound f)=>Math.Abs(f.MotorHz/Math.Max(1,t.Found.MotorHz)-1)<=Motors;
        void Put(WidebandSourceTrack t,(WidebandFound Found,WidebandHeard[] Reports,WidebandPlace? Place) f)
        {
            t.Found=f.Found;t.Place=f.Place;t.Reports=f.Reports;t.Last=now;foreach(var m in f.Found.Members){t.Nodes.Add(m.Name);if(m.Alarm)t.Alarms[m.Name]=now;}
            if(f.Found is {X:{} x,Y:{} y,Radius:{} r} && (t.Path.Count==0 || f.Found.Time-t.Path[^1].Time>=.5)){t.Path.Add((f.Found.Time,x,y,r));if(t.Path.Count>1200)t.Path.RemoveRange(0,200);}
        }
    }
    /// <summary>After a pause other nodes may hear the source first. Then the distance must fit.</summary>
    private static bool Near(WidebandSourceTrack t,(WidebandFound Found,WidebandHeard[] Reports,WidebandPlace? Place) f)=>t.Place is {} a && f.Place is {} b && Math.Sqrt((a.X-b.X)*(a.X-b.X)+(a.Y-b.Y)*(a.Y-b.Y))<Reach/2;
    /// <summary>Whether both share their lines, or null if they have too little time in common.</summary>
    private static bool? Overlap(WidebandHeard[] a,WidebandHeard[] b)
    {
        if(a.Count(x=>b.Any(y=>Math.Abs(x.Time-y.Time)<=SameTime))<Window/2)return null;
        return Compare(a,b).Follows;
    }
    internal static double Median(IEnumerable<double> values){var v=values.ToArray();Array.Sort(v);return v.Length==0?double.NaN:(v[(v.Length-1)/2]+v[v.Length/2])/2;}
}
