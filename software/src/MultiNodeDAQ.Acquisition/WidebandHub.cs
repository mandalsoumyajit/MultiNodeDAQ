using System.Text.Json;
using MultiNodeDAQ.Protocol;
using MultiNodeDAQ.Recording;
namespace MultiNodeDAQ.Acquisition;

/// <summary>All wideband nodes of the service, their recording and the operations for clients. Their number has no fixed limit.</summary>
/// <param name="searchPort">For tests: searches only on this PC, at this port.</param>
public sealed class WidebandHub(LiveHub live,int? searchPort=null) : IAsyncDisposable
{
    private sealed record Entry(WidebandNode Node,WidebandDecoder Decoder);
    private const int MostInStatus=400;  // a reply holds 2 MB
    private readonly SemaphoreSlim turn=new(1);
    private readonly object gate=new();
    private readonly Dictionary<string,Entry> nodes=[];
    private WidebandRecording? recording;
    private WidebandBudget budget=new();
    private readonly CancellationTokenSource stop=new();
    private Task? watching;
    private bool shared;                // the rule was set
    private readonly WidebandSources sources=new();
    private readonly WidebandFinder finder=new(searchPort);
    private readonly Dictionary<string,long> seen=[]; // connections of each node that were followed by a search
    private readonly Dictionary<string,Action<WidebandItem>> recorders=[];
    public bool Active{get{lock(gate)return nodes.Count>0;}}
    public bool Failed{get{lock(gate)return recording?.Failed??false;}}
    /// <summary>The token file holds 32 characters. Its content never appears in a message.</summary>
    public static byte[] ReadToken(string path)
    {
        Wire.Check(File.Exists(path),"token file not found: "+path);Wire.Check(new FileInfo(path).Length<=256,"this is not a token file: "+path);
        byte[] b=System.Text.Encoding.ASCII.GetBytes(File.ReadAllText(path).Trim());Wire.Check(b.Length==WidebandWire.TokenSize,"the token file must hold 32 characters: "+path);return b;
    }
    /// <summary>A connected node keeps its token, so that another program can start and stop it. Never for another address.</summary>
    private byte[] KnownToken(string name,string host,int port,string? id)
    {
        lock(gate){Wire.Check(nodes.TryGetValue(name,out var e) && e.Node.Options is var o && (o.Host==host && o.Port==port || id is not null && o.Id==id),"token file missing");return e!.Node.Options.Token;}
    }
    public async Task ConnectAsync(WidebandOptions o)
    {
        o.Request.Check();o.Place?.Check();if(o.Id is {} given)o=o with{Id=WidebandIdentity.Check(given)};await turn.WaitAsync();
        try
        {
            Entry? old;lock(gate)nodes.TryGetValue(o.Name,out old);
            // The same node may have got another address since the caller last heard of it. The one that the service has found is newer.
            if(old is not null && old.Node.Options is var p && p.Token.AsSpan().SequenceEqual(o.Token) && (o.Id is not null && p.Id==o.Id || p.Host==o.Host && p.Port==o.Port && (o.Id is null || p.Id is null)))
            {if(p.Id is null && o.Id is not null)old.Node.Identify(o.Id);old.Node.Put(o.Place);old.Node.Change(o.Request);return;}
            lock(gate)Wire.Check(o.Id is null || !nodes.Values.Any(e=>e.Node.Name!=o.Name && e.Node.Options.Id==o.Id),"this node is connected under another name, and it accepts only one client");
            lock(gate)Wire.Check(!nodes.Values.Any(e=>e.Node.Name!=o.Name && e.Node.Options.Host==o.Host && e.Node.Options.Port==o.Port),"this node is connected under another name, and it accepts only one client");
            if(old is not null)await Remove(o.Name);
            var node=new WidebandNode(o);var entry=new Entry(node,new(node,live));lock(gate){nodes[o.Name]=entry;Record(entry);watching??=Task.Run(Watch);}
            node.Start();
        }
        finally{turn.Release();}
    }
    public async Task DisconnectAsync(string name){await turn.WaitAsync();try{await Remove(name);}finally{turn.Release();}}
    /// <summary>All at the same time, because each one may take a moment. Names that are not connected are left out.</summary>
    public async Task DisconnectAsync(IEnumerable<string> names){await turn.WaitAsync();try{string[] known;lock(gate)known=names.Distinct().Where(nodes.ContainsKey).ToArray();await Task.WhenAll(known.Select(Remove));}finally{turn.Release();}}
    private async Task Remove(string name)
    {
        Entry? e;lock(gate){Wire.Check(nodes.Remove(name,out e),"no wideband node "+name);seen.Remove(name);}
        await e!.Node.DisposeAsync();await e.Decoder.DisposeAsync();lock(gate)recorders.Remove(name);
    }
    private void Record(Entry e)
    {
        if(recorders.ContainsKey(e.Node.Name) || recording?.TryAdd(e.Node.Name) is not {} w)return;
        Action<WidebandItem> take=i=>w.Offer(i.Raw);recorders[e.Node.Name]=take;e.Node.Attach(take,"recording_started");
    }
    /// <summary>From now on the service shares the data rate of each Wi-Fi channel by this rule.</summary>
    public void Share(WidebandBudget rule){rule.Check();lock(gate){budget=rule;shared=true;}}
    /// <summary>Five times a second: puts the detections of all nodes together, and shares the data rate.</summary>
    private async Task Watch()
    {
        try
        {
            while(true)
            {
                await Task.Delay(200,stop.Token);if(Now-followed>=1){followed=Now;Follow();}
                WidebandNode[] all;WidebandBudget rule;bool share;lock(gate){all=nodes.Values.Select(e=>e.Node).ToArray();rule=budget;share=shared;}
                Combine(all);if(!share)continue;
                var chosen=rule.Choose(all.Select(n=>n.Load()).ToArray());
                // Take the bands away first, so that the sum stays within the limit.
                foreach(var n in all.OrderBy(n=>chosen.Contains(n.Name)))n.GiveBands(chosen.Contains(n.Name));
            }
        }
        catch(OperationCanceledException){}
    }
    private double followed=double.NegativeInfinity;
    /// <summary>Learns who the nodes are, and follows them to a new address. Only an answer signed with the token of the node counts.
    /// Nodes with older firmware do not answer. For them everything stays as it is.</summary>
    private void Follow()
    {
        lock(gate)
        {
            var links=nodes.Values.Select(e=>(e.Node,Link:e.Node.Link())).ToArray();double now=Now;
            finder.Ask(links.Select(l=>l.Link.Address).OfType<string>().Select(System.Net.IPAddress.Parse));
            foreach(var (node,l) in links)
            {
                if(l.Connected && (!seen.TryGetValue(node.Name,out long n) || n!=l.Connects)){seen[node.Name]=l.Connects;finder.Want(10);}
                if(l.Asleep){if(l.Listen)finder.Want(3,l.Rarely);}else if(!l.Connected && l.Options.Id is not null)finder.Want(3,rarely:l.DownSeconds>60);
            }
            var found=finder.Found;
            foreach(var (node,l) in links)
            {
                var o=l.Options;var here=found.Where(f=>f.Host==l.Address && f.Node.Port==o.Port).MaxBy(f=>f.Heard);
                if(o.Id is null){if((l.Connected || l.Asleep) && here is not null && here.Node.SignedWith(o.Token) && links.All(x=>x.Link.Options.Id!=here.Node.Id))node.Identify(here.Node.Id);continue;}
                var mine=found.Where(f=>f.Node.Id==o.Id && f.Node.SignedWith(o.Token)).MaxBy(f=>f.Heard);
                if(l.Asleep && mine is not null)node.Seen(mine);
                // Anyone can forge an unsigned answer. It must not end a connection that works, and whoever is connected has the token.
                bool other=here is not null && here.Node.Id!=o.Id && (!l.Connected || here.Node.SignedWith(o.Token));
                // A connection that works stays as it is, also if the node answers on two networks.
                bool elsewhere=mine is not null && (mine.Host!=l.Address || mine.Node.Port!=o.Port);
                if(elsewhere && (other || !l.Connected && l.DownSeconds>(l.Address is null?10:2)))node.Move(mine!.Host,mine.Node.Port);
                else node.Hold(other?$"another node ({here!.Node.Id}) has the address {o.Host} now":"");
            }
        }
    }
    /// <summary>The nodes on the network, and for each one which of the token files fits. Keeps searching for another 15 s.</summary>
    private object Find(string[] files)
    {
        finder.Want(15);var tokens=files.Select(f=>(File:f,Token:ReadToken(f))).ToArray();double now=Now;
        lock(gate)
        {
            var used=nodes.Values.Where(e=>e.Node.Options.Id is not null).GroupBy(e=>e.Node.Options.Id!).ToDictionary(g=>g.Key,g=>g.First().Node.Name);
            var all=finder.Found.Where(f=>now-f.Heard<WidebandFinder.Fresh).GroupBy(f=>f.Node.Id).Select(g=>g.MaxBy(f=>f.Heard)!).OrderBy(f=>f.Node.Id,StringComparer.Ordinal).ToArray();
            return new{count=all.Length,found=all.OrderBy(f=>used.ContainsKey(f.Node.Id)).Take(2000).Select(f=>new{id=f.Node.Id,host=f.Host,port=f.Node.Port,name=used.GetValueOrDefault(f.Node.Id),board=f.Node.BoardName,has_client=f.Node.HasClient,fpga_runs=f.Node.FpgaRuns,detector=f.Node.Detector,axes=f.Node.Axes,rate=f.Node.Rate,
                version=f.Node.Version,uptime_seconds=f.Node.UptimeMs/1000.0,age_seconds=Math.Round(now-f.Heard,1),token_file=tokens.FirstOrDefault(t=>f.Node.SignedWith(t.Token)).File}).ToArray()};
        }
    }
    private void Combine(WidebandNode[] all)
    {
        var ears=all.Select(n=>n.Ear()).OfType<WidebandEar>().ToArray();double now=Now;var notes=new List<(string Node,object Details)>();
        lock(sources)
        {
            foreach(var t in sources.Update(ears,now))notes.Add((t.Found.Members[0].Name,Describe(t,true)));
            // Once a second into the recording of the strongest node, so that it can be seen later what was known at the time.
            foreach(var t in sources.Current)if(t.Last==now && now-t.Told>=1){t.Told=now;notes.Add((t.Found.Members[0].Name,Describe(t,false)));}
        }
        foreach(var (name,details) in notes)all.FirstOrDefault(n=>n.Name==name)?.Tell("source",details);
    }
    private static double Now=>System.Diagnostics.Stopwatch.GetTimestamp()/(double)System.Diagnostics.Stopwatch.Frequency;
    private static object Describe(WidebandSourceTrack t,bool over)
    {
        var f=t.Found;double? M(double? v)=>v is {} x?Math.Round(x,1):null;
        return new{id=t.Id,ended=over,began=WidebandNode.Utc(t.Began),time=WidebandNode.Utc(f.Time),motor_hz=f.MotorHz>0?Math.Round(f.MotorHz,1):(double?)null,x_m=M(f.X),y_m=M(f.Y),radius_m=M(f.Radius),evenly_strong=f.Even,
            nodes=f.Members.Select(m=>new{name=m.Name,level_db=Math.Round(m.Level,1),alarm=m.Alarm}).ToArray()};
    }
    /// <summary>The sources that nodes hear now, and the last ones that are over, with their way.</summary>
    public object Sources()
    {
        lock(sources)
        {
            object One(WidebandSourceTrack t,bool over)=>new{source=Describe(t,over),seconds=Math.Round(t.Found.Time-t.Began,1),all_nodes=t.Nodes.Order(StringComparer.Ordinal).ToArray(),path=t.Path.Where((_,i)=>(t.Path.Count-1-i)%(1+t.Path.Count/120)==0).Select(p=>new[]{Math.Round(p.Time-t.Began,2),Math.Round(p.X,1),Math.Round(p.Y,1),Math.Round(p.Radius,1)}).ToArray()};
            return new{current=sources.Current.Select(t=>One(t,false)).ToArray(),ended=sources.Ended.Select(t=>One(t,true)).ToArray()};
        }
    }
    private object Shared()=>new{set=shared,automatic=budget.Automatic,mbit_per_second=budget.Mbit,most=budget.Most,
        channels=nodes.Values.Select(e=>e.Node.Load()).Where(n=>n.Request.Mode!=WidebandMode.Standby).GroupBy(n=>n.Channel).OrderBy(g=>g.Key).Select(g=>new{channel=g.Key,nodes=g.Count(),mbit_per_second=Math.Round(g.Sum(n=>n.Mbit),3),bands=g.Where(n=>n.ExtraAge is not null).Select(n=>n.Name).ToArray()}).ToArray()};
    public object StartRecording(string directory)
    {
        lock(gate)
        {
            Wire.Check(recording is null || JsonSerializer.SerializeToElement(recording.Snapshot()).GetProperty("state").GetString() is "complete" or "faulted","a wideband recording is running");Wire.Check(nodes.Count>0,"connect a wideband node first");
            foreach(var (n,r) in recorders)if(nodes.TryGetValue(n,out var e))e.Node.Detach(r);
            recorders.Clear();recording=new(new(directory));foreach(var e in nodes.Values)Record(e);return recording.Snapshot();
        }
    }
    public async Task<object?> StopRecordingAsync()
    {
        WidebandRecording? r;lock(gate){r=recording;foreach(var (n,a) in recorders)if(nodes.TryGetValue(n,out var e))e.Node.Detach(a);recorders.Clear();}
        if(r is null)return null;
        await r.CompleteAsync();return r.Snapshot();
    }
    /// <param name="name">Only this node. Null for all.</param>
    public object Snapshot(string? name=null){lock(gate)return new{nodes=nodes.Values.Where(e=>name is null || e.Node.Name==name).Select(e=>new{node=e.Node.Snapshot(),motor_session=e.Decoder.MotorSession,display_skipped=e.Decoder.Skipped}).ToArray(),recording=recording?.Snapshot()};}
    public object Overview(){lock(gate)return new{nodes=nodes.Values.Select(e=>e.Node.Overview()).ToArray(),recording=recording?.Overview(),budget=Shared()};}
    public object View(string name,double seconds,int axis,string spectrum)
    {
        Entry? e;lock(gate)Wire.Check(nodes.TryGetValue(name,out e),"no wideband node "+name);
        return new{node=e!.Node.Snapshot(),motor_session=e.Decoder.MotorSession,display_skipped=e.Decoder.Skipped,view=e.Decoder.View.Snapshot(seconds,axis,spectrum,e.Decoder.Now)};
    }
    public static WidebandRequest ReadRequest(JsonElement a)
    {
        T Pick<T>(string key,T other) where T:struct,Enum
        {
            if(!a.TryGetProperty(key,out var v))return other;
            Wire.Check(v.ValueKind==JsonValueKind.String && Enum.GetNames<T>().Contains(v.GetString()),$"{key}: one of {string.Join(", ",Enum.GetNames<T>())}");return Enum.Parse<T>(v.GetString()!);
        }
        double Number(string key,double other){if(!a.TryGetProperty(key,out var v))return other;Wire.Check(v.ValueKind==JsonValueKind.Number,"number "+key);return v.GetDouble();}
        var r=new WidebandRequest(Pick("mode",WidebandMode.DetectorAndSamples),Pick("rate",WidebandRate.Automatic),!a.TryGetProperty("packed",out _)||Metadata.Bool(a,"packed"),(int)Number("centre_hz",0),(int)Number("mains_hz",60),SleepSeconds:(int)Number("sleep_seconds",0));
        r.Check();return r;
    }
    /// <summary>A program that says nothing about the position leaves it as it is. Null takes it away.</summary>
    private WidebandPlace? ReadPlace(JsonElement a,string name)
    {
        bool x=a.TryGetProperty("x_m",out var vx),y=a.TryGetProperty("y_m",out var vy);Wire.Check(x==y,"x_m and y_m belong together");
        if(!x)lock(gate)return nodes.TryGetValue(name,out var e)?e.Node.Options.Place:null;
        if(vx.ValueKind==JsonValueKind.Null && vy.ValueKind==JsonValueKind.Null)return null;
        double Value(JsonElement v,string key){Wire.Check(v.ValueKind==JsonValueKind.Number,"number "+key);return v.GetDouble();}
        var p=new WidebandPlace(Value(vx,"x_m"),Value(vy,"y_m"),a.TryGetProperty("correction_db",out var c)?Value(c,"correction_db"):0);p.Check();return p;
    }
    private async Task<string> Connect(JsonElement a)
    {
        string host=Metadata.Text(a,"host").Trim(),name=a.TryGetProperty("name",out _)?Metadata.Text(a,"name").Trim():host;Wire.Check(host.Length is >0 and <=253 && Uri.CheckHostName(host)!=UriHostNameType.Unknown,"host name or address");
        int port=a.TryGetProperty("port",out _)?(int)Metadata.Number(a,"port"):WidebandWire.Port;string file=a.TryGetProperty("token_file",out _)?Metadata.Text(a,"token_file"):"";
        string? id=a.TryGetProperty("id",out var v) && v.ValueKind!=JsonValueKind.Null?WidebandIdentity.Check(Metadata.Text(a,"id")):null;
        await ConnectAsync(new(name,host,file==""?KnownToken(name,host,port,id):ReadToken(file),ReadRequest(a),port,Place:ReadPlace(a,name),Id:id));return name;
    }
    private static JsonElement.ArrayEnumerator List(JsonElement a,string key){var v=Metadata.Field(a,key);Wire.Check(v.ValueKind==JsonValueKind.Array && v.GetArrayLength()>0,"list "+key);return v.EnumerateArray();}
    /// <summary>Operations of the local interface. Returns null for an unknown one.</summary>
    public async Task<object?> Call(string op,JsonElement a)
    {
        switch(op)
        {
            case "wideband_connect":return Snapshot(await Connect(a));
            case "wideband_connect_many":
                var problems=new List<object>();int count=0; // one node with a problem must not hold up the others
                foreach(var n in List(a,"nodes"))
                {
                    count++;try{await Connect(n);}
                    catch(Exception e) when(e is ContractException or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException){problems.Add(new{index=count-1,name=n.ValueKind==JsonValueKind.Object && n.TryGetProperty("name",out var x)?x.ToString():"",error=e.Message});}
                }
                return new{requested=count,problems};
            case "wideband_disconnect":string gone=Metadata.Text(a,"name");await DisconnectAsync(gone);return Snapshot(gone);
            case "wideband_disconnect_many":await DisconnectAsync(List(a,"names").Select(x=>x.GetString()??"").ToArray());return Overview();
            case "wideband_status":lock(gate)Wire.Check(a.TryGetProperty("name",out _) || nodes.Count<=MostInStatus,"too many nodes for one reply: ask for one by name, or use wideband_overview");return Snapshot(a.TryGetProperty("name",out _)?Metadata.Text(a,"name"):null);
            case "wideband_overview":return Overview();
            case "wideband_sources":return Sources();
            case "wideband_find":return Find(a.TryGetProperty("token_files",out _)?List(a,"token_files").Take(256).Select(x=>x.GetString()??"").Distinct().ToArray():[]);
            case "wideband_budget":Share(new(Metadata.Bool(a,"automatic"),a.TryGetProperty("mbit_per_second",out _)?Metadata.Field(a,"mbit_per_second").GetDouble():20,a.TryGetProperty("most",out _)?(int)Metadata.Number(a,"most"):2));return Overview();
            case "wideband_view":
                var axis=Metadata.Number(a,"axis");Wire.Check(axis<4,"axis 0 to 3");return View(Metadata.Text(a,"name"),Metadata.Field(a,"seconds").GetDouble(),(int)axis,a.TryGetProperty("spectrum",out _)?Metadata.Text(a,"spectrum"):"bands");
            case "wideband_start_recording":return StartRecording(Metadata.Text(a,"directory"));
            case "wideband_stop_recording":return await StopRecordingAsync()??throw new ContractException("no wideband recording");
            default:return null;
        }
    }
    public static readonly string[] Operations=["wideband_connect","wideband_connect_many","wideband_disconnect","wideband_disconnect_many","wideband_overview","wideband_find","wideband_sources","wideband_budget","wideband_status","wideband_view","wideband_start_recording","wideband_stop_recording"];
    public async ValueTask DisposeAsync()
    {
        stop.Cancel();if(watching is not null)await watching;await finder.DisposeAsync();await StopRecordingAsync();string[] names;lock(gate)names=nodes.Keys.ToArray();await DisconnectAsync(names);
    }
}
