using System.Security.Cryptography;
using System.Text.Json;
using MultiNodeDAQ.Protocol;
namespace MultiNodeDAQ.Recording;

/// <summary>What one node left in a recording. Position counts seconds of stream time from the start and goes on after a restart of the node.</summary>
public sealed class WidebandTrack
{
    internal sealed record Entry(string Path,long Offset,double Position,bool ByReports,int Run,double Node); // Node: time of the FPGA clock at this position
    /// <summary>Reports that arrived more than 0.5 s ahead of the samples, as after an outage, with their own times.</summary>
    public List<(double Position,WidebandReport Report)> Ahead {get;}=[];
    internal readonly List<Entry> Index=[];
    public required string Node {get;init;}
    public uint Rate {get;internal set;}
    public int Axes {get;internal set;}
    /// <summary>Input voltage of the highest ADC code, in volts.</summary>
    public double FullScale {get;internal set;}=WidebandWire.FullScale;
    public double Seconds {get;internal set;}
    public ulong Blocks {get;internal set;}
    public ulong Reports {get;internal set;}
    public int Alarms {get;internal set;}
    public ulong[] Received {get;}=new ulong[12];
    public ulong[] Missing {get;}=new ulong[12];
    public List<WidebandGap> Gaps {get;}=[];
    public List<(double Position,string Text)> Events {get;}=[];
    public List<(double Time,double Score,bool Alarm)> Scores {get;}=[];
    public List<(double Time,int Queued,bool Half)> Queue {get;}=[];
    public DateTimeOffset? Started {get;internal set;}
    internal WidebandTime Time {get;}=new(true);
    internal readonly List<(double Pc,DateTimeOffset Utc)> Clock=[];
    private DateTimeOffset? Utc(int run,double node)
    {
        if(Time.Pc(run,node) is not {} pc || Clock.Count==0)return null;
        int i=Clock.FindIndex(c=>c.Pc>=pc);var near=Clock[i<0?^1:i];return near.Utc.AddSeconds(pc-near.Pc); // the nearest one, because Windows may have set its clock meanwhile
    }
    internal readonly List<(int Run,double Node)> ReportTimes=[];
    /// <summary>Time of the first sample of a report, counted like Scores.</summary>
    public DateTimeOffset? TimeOfReport(int i)=>Utc(ReportTimes[i].Run,ReportTimes[i].Node);
    /// <summary>Time of a position by the clock of the PC, good to about 10 ms. Null for recordings from before 2027, which hold no clock.</summary>
    public DateTimeOffset? At(double position)=>(Index.FindLast(e=>e.Run>=0 && e.Position<=position)??Index.Find(e=>e.Run>=0)) is {} e?Utc(e.Run,e.Node+position-e.Position):null;
    /// <summary>Position of a time, for example that of another node. The nearest one if this node sent nothing then.</summary>
    public double? PositionOf(DateTimeOffset utc)
    {
        int low=Index.FindIndex(e=>e.Run>=0),high=Index.Count;if(low<0 || At(Index[low].Position) is not {} start)return null;if(utc<=start)return Index[low].Position;
        while(high-low>1){int middle=(low+high)/2;if(At(Index[middle].Position)<=utc)low=middle;else high=middle;}
        return Math.Min(high<Index.Count?Index[high].Position:Seconds,Index[low].Position+(utc-At(Index[low].Position)!.Value).TotalSeconds);
    }
    public override string ToString()=>Node;
}
/// <summary>Turns sample numbers into the position in a recording.</summary>
public sealed class WidebandClock
{
    private double start;
    private ulong? first,last;
    private bool restarted;
    public double Rate {get;set;}
    public double Position {get;private set;}
    /// <summary>Takes the mode from a note that holds one. After standby the node counts from 0 again, however short the run before was. The pause does not count.</summary>
    public void Follow(WidebandNote n)
    {
        var d=n.Details;if(d.TryGetProperty("context",out var c) && c.ValueKind==JsonValueKind.Object)d=c;
        if(d.TryGetProperty("request",out var q) && q.ValueKind==JsonValueKind.Object && q.TryGetProperty("mode",out var m) && Enum.TryParse<WidebandMode>(m.GetString(),out var mode)){restarted|=mode==WidebandMode.Standby;ByReports=mode is WidebandMode.DetectorLines or WidebandMode.DetectorBrief or WidebandMode.DetectorBandsOnAlarm;}
    }
    public double At(ulong index)=>first is {} f && Rate>0?start+((double)index-f)/Rate:Position;
    /// <summary>Whether reports move the position. They do not in a stream of samples or bands: after an outage they arrive before the samples of the same time.</summary>
    public bool ByReports {get;set;}=true;
    public void Follow(ulong index,bool report=false)
    {
        if(Rate<=0)return;
        if(first is null || restarted || index+(ulong)(10*Rate)<last){start=Position;first=last=index;restarted=false;} // the node counts from the beginning again
        if(report && !ByReports)return;
        last=index;Position=Math.Max(Position,At(index));
    }
}
/// <summary>Reads and checks recordings of wideband nodes. The originals are never changed.</summary>
public sealed class WidebandArchive
{
    public required string DirectoryPath {get;init;}
    public List<WidebandTrack> Tracks {get;}=[];
    /// <summary>Empty for a complete recording.</summary>
    public List<string> Problems {get;}=[];
    /// <summary>False if data was changed. A missing end after a crash is no damage.</summary>
    public bool Intact {get;private set;}=true;
    public static bool Is(string directory)=>Directory.Exists(directory) && Directory.EnumerateFiles(directory,"*.wblog").Any();

    /// <summary>All records of a file from an offset on. Throws EndOfStreamException if the last one is cut off.</summary>
    public static IEnumerable<(long Offset,object Value)> Records(string path,long offset=0,Action<byte[]>? raw=null)
    {
        using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite,1<<20,FileOptions.SequentialScan);file.Position=offset;byte[] head=new byte[WidebandWire.ReportHeader];
        while(true)
        {
            long at=file.Position;int have=file.ReadAtLeast(head.AsSpan(0,10),10,false),length;if(have==0)yield break;
            if(have<10)throw new EndOfStreamException();
            bool note=head[0]=='H' && head[1]=='1';
            if(head[0]=='D'){file.ReadExactly(head.AsSpan(10));have=head.Length;}
            length=note?WidebandNote.Length(head):WidebandWire.RecordLength(head.AsSpan(0,have));
            byte[] b=new byte[length];head.AsSpan(0,have).CopyTo(b);file.ReadExactly(b.AsSpan(have));raw?.Invoke(b);
            yield return(at,note?WidebandNote.Parse(b):WidebandWire.Parse(b));
        }
    }
    public static WidebandArchive Open(string directory,Action<string>? progress=null,CancellationToken token=default)
    {
        var result=new WidebandArchive{DirectoryPath=Path.GetFullPath(directory)};var hashes=new Dictionary<string,string>();
        try
        {
            using var doc=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(result.DirectoryPath,"manifest.json")));var m=doc.RootElement;
            string state=Metadata.Text(m,"state");if(state!="complete")result.Problems.Add(state=="recording"?"the recording was not finished":"the recording is marked as "+state);
            foreach(var e in m.GetProperty("errors").EnumerateArray())result.Problems.Add(e.GetString()??"");
            foreach(var s in m.GetProperty("segments").EnumerateArray())hashes[Metadata.Text(s,"file")]=Metadata.Text(s,"sha256");
        }
        catch(Exception e) when(e is IOException or JsonException or ContractException or KeyNotFoundException or InvalidOperationException){result.Problems.Add("manifest: "+e.Message);}
        foreach(string name in hashes.Keys)if(!File.Exists(Path.Combine(result.DirectoryPath,name))){result.Problems.Add("missing file "+name);result.Intact=false;}
        var paths=Directory.GetFiles(result.DirectoryPath,"*.wblog").Order(StringComparer.Ordinal).ToArray();if(paths.Length==0){result.Problems.Add("no files");result.Intact=false;}
        // Files of one node follow each other. Different nodes are independent.
        foreach(var group in paths.GroupBy(p=>Path.GetFileName(p)[..^12]))
        {
            WidebandTrack? track=null;var ledger=new WidebandLedger();var clock=new WidebandClock();int number=0;string? recording=null;bool alarm=false;(double Position,double Node)? mark=null;int shown=-1;
            foreach(string path in group)
            {
                token.ThrowIfCancellationRequested();string file=Path.GetFileName(path);progress?.Invoke(file);
                using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);bool ended=false;long count=0;double marked=double.NegativeInfinity;
                try
                {
                    foreach(var (offset,value) in Records(path,0,hash.AppendData))
                    {
                        if(count%4096==0)token.ThrowIfCancellationRequested();
                        Wire.Check(!ended,"data after the end mark");
                        if(count++==0)
                        {
                            Wire.Check(value is WidebandNote{Event:"segment"},"file does not start with a segment note");var d=((WidebandNote)value).Details;
                            Wire.Check(Metadata.Text(d,"format")=="wblog" && Metadata.Number(d,"version")==1 && Metadata.Number(d,"segment")==number++,"format or order of the files");
                            Wire.Check((recording??=Metadata.Text(d,"recording"))==Metadata.Text(d,"recording"),"files of different recordings");
                            if(track is null){
                                string name=Metadata.Text(d,"node");int same=result.Tracks.Count(t=>t.Node==name||t.Node.StartsWith(name+" (",StringComparison.Ordinal));
                                result.Tracks.Add(track=new(){Node=same==0?name:$"{name} ({same+1})"}); // removed and connected again
                            }
                        }
                        var time=track!.Time;time.Follow(value);
                        switch(value)
                        {
                            case WidebandNote n:
                                clock.Follow(n);
                                if(n.Event=="time" && n.Details.TryGetProperty("clock",out var k) && k.ValueKind==JsonValueKind.Object){double pc=k.GetProperty("pc").GetDouble();time.Add(k.GetProperty("node").GetDouble(),pc);track.Clock.Add((pc,k.GetProperty("utc").GetDateTimeOffset()));}
                                if(n.Details.TryGetProperty("hello",out var h) && h.ValueKind==JsonValueKind.Object){track!.Rate=Metadata.Number(h,"rate");track.Axes=(int)Metadata.Number(h,"axes");track.FullScale=WidebandWire.FullScaleOf(h);clock.Rate=track.Rate;}
                                if(n.Event=="settings")ledger=new();if(n.Event=="recording_started" && track!.Events.Count==0){using var j=JsonDocument.Parse(n.Raw.AsMemory(8,n.Raw.Length-12));if(j.RootElement.TryGetProperty("utc",out var utc))track.Started=utc.GetDateTimeOffset();}
                                if(n.Event=="segment_end"){ended=true;Wire.Check(n.Details.GetProperty("records").GetInt64()==count-1,"number of records");}
                                else if(n.Event is not ("time" or "segment") && track!.Events.Count<10_000)track.Events.Add((clock.Position,n.Event+(n.Event is "gap" or "disconnected"?" "+n.Details.GetRawText():"")));
                                break;
                            case WidebandBlock b:
                                clock.Follow(b.First);mark=(clock.At(b.First),WidebandTime.First(b.Tick));track!.Blocks++;track.Received[b.Source]+=(ulong)(b.Samples*b.Step);_=WidebandCodec.Samples(b);
                                if(ledger.Add(b) is {} g){track.Missing[b.Source]+=(ulong)(g.Samples??0);if(track.Gaps.Count<100_000)track.Gaps.Add(g);}
                                track.Seconds=Math.Max(track.Seconds,clock.At(b.End));break;
                            case WidebandState s:track!.Queue.Add((clock.Position,s.Queued,s.Half));break;
                            case WidebandReport r:
                                clock.Follow(r.First,true);if(clock.ByReports)mark=(clock.At(r.First),WidebandTime.First(r.Tick));if(clock.At(r.First)>clock.Position+.5 && track!.Ahead.Count<10_000)track.Ahead.Add((clock.At(r.First),r));track!.Reports++;track.ReportTimes.Add((time.Run,WidebandTime.First(r.Tick)));track.Scores.Add((clock.At(r.First),r.Score,r.Alarm));if(r.Alarm && !alarm){track.Alarms++;track.Events.Add((clock.At(r.First),"alarm"));}alarm=r.Alarm;track.Seconds=Math.Max(track.Seconds,clock.Position);break;
                        }
                        int run=mark is null?-1:time.Run;
                        if(clock.Position-marked>=.25 || double.IsInfinity(marked) || run!=shown){shown=run;track!.Index.Add(new(path,offset,clock.Position,clock.ByReports,run,mark is {} p?p.Node+clock.Position-p.Position:0));marked=clock.Position;}
                    }
                    if(!ended)result.Problems.Add(file+": no end mark");
                }
                catch(EndOfStreamException){result.Problems.Add(file+": last record is incomplete");}
                catch(Exception e) when(e is ContractException or IOException or InvalidOperationException or KeyNotFoundException){result.Problems.Add($"{file}: {e.Message}");result.Intact=false;}
                string sum=Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
                if(hashes.TryGetValue(file,out var want) && want!=sum && result.Intact){result.Problems.Add(file+": checksum differs");result.Intact=false;}
            }
        }
        return result;
    }
    /// <summary>Everything between two positions, in the order of arrival. Starts up to 0.5 s early.</summary>
    public IEnumerable<(double Position,object Value)> Read(WidebandTrack track,double from,double to)
    {
        int i=track.Index.FindLastIndex(e=>e.Position<=from-.25);if(i<0)i=0;if(track.Index.Count==0)yield break;
        var clock=new WidebandClock{Rate=track.Rate,ByReports=track.Index[i].ByReports};bool begun=false;double start=track.Index[i].Position;string at=track.Index[i].Path;long offset=track.Index[i].Offset;
        foreach(string path in track.Index.Select(e=>e.Path).Distinct().SkipWhile(p=>p!=at))
        {
            using var records=Records(path,path==at?offset:0).GetEnumerator();
            while(true)
            {
                bool more;try{more=records.MoveNext();}catch(EndOfStreamException){break;}
                if(!more)break;
                object value=records.Current.Value;if(value is WidebandNote n)clock.Follow(n);
                if(value is WidebandBlock b){clock.Follow(b.First);begun=true;}else if(value is WidebandReport r){clock.Follow(r.First,true);begun=true;}
                double position=start+(begun?clock.Position:0);if(position>to)yield break;
                yield return(position,value);
            }
        }
    }
    /// <summary>One line for each sample and one column for each channel. A missing value stays empty.</summary>
    public int ExportCsv(string path,WidebandTrack track,double from,double to)
    {
        Wire.Check(to>from && to-from<=60,"export up to 60 s");var rows=new SortedDictionary<ulong,int?[]>();int step=0,sources=0;ulong run=0;bool other=false;
        foreach(var (_,value) in Read(track,from,to))
        {
            if(value is not WidebandBlock b)continue;
            if(step==0){step=b.Step>2?b.Step:1;sources=b.Step>2?3*track.Axes:track.Axes;run=b.First;}
            if((b.Step>2)!=(step>2) || b.First+(ulong)(10L*track.Rate)<run){other=true;break;}
            var x=WidebandCodec.Samples(b);
            for(int i=0;i<x.Length;i++){ulong at=b.First+(ulong)(i*b.Step);if(!rows.TryGetValue(at,out var row))rows[at]=row=new int?[sources];row[b.Source]=x[i];}
        }
        using var file=new StreamWriter(new FileStream(path,FileMode.CreateNew,FileAccess.Write));
        file.WriteLine("sample,"+(step>2?string.Join(",",Enumerable.Range(0,track.Axes).SelectMany(a=>new[]{"motor","speed_re","speed_im"}.Select(c=>c+"_"+"xyzw"[a]))):string.Join(",","xyzw"[..Math.Max(1,sources)].ToArray())));
        foreach(var (at,row) in rows)file.WriteLine(at+","+string.Join(",",row.Select(v=>v?.ToString(System.Globalization.CultureInfo.InvariantCulture))));
        if(other)file.WriteLine("# ends here because the mode or the sample count changed");
        return rows.Count;
    }
}
