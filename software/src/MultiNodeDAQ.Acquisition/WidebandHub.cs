using System.Text.Json;
using MultiNodeDAQ.Protocol;
using MultiNodeDAQ.Recording;
namespace MultiNodeDAQ.Acquisition;

/// <summary>All wideband nodes of the service, their recording and the operations for clients.</summary>
public sealed class WidebandHub(LiveHub live) : IAsyncDisposable
{
    private sealed record Entry(WidebandNode Node,WidebandDecoder Decoder);
    public const int MaxNodes=8;
    private readonly SemaphoreSlim turn=new(1);
    private readonly object gate=new();
    private readonly Dictionary<string,Entry> nodes=[];
    private WidebandRecording? recording;
    private readonly Dictionary<string,Action<WidebandItem>> recorders=[];
    public bool Active{get{lock(gate)return nodes.Count>0;}}
    public bool Failed{get{lock(gate)return recording?.Failed??false;}}
    /// <summary>The token file holds 32 characters. Its content never appears in a message.</summary>
    public static byte[] ReadToken(string path)
    {
        Wire.Check(File.Exists(path),"token file not found: "+path);Wire.Check(new FileInfo(path).Length<=256,"this is not a token file: "+path);
        byte[] b=System.Text.Encoding.ASCII.GetBytes(File.ReadAllText(path).Trim());Wire.Check(b.Length==WidebandWire.TokenSize,"the token file must hold 32 characters: "+path);return b;
    }
    public async Task ConnectAsync(WidebandOptions o)
    {
        o.Request.Check();await turn.WaitAsync();
        try
        {
            Entry? old;lock(gate)nodes.TryGetValue(o.Name,out old);
            if(old is not null && old.Node.Options is var p && p.Host==o.Host && p.Port==o.Port && p.Token.AsSpan().SequenceEqual(o.Token)){old.Node.Change(o.Request);return;}
            lock(gate)Wire.Check(old is not null || nodes.Count<MaxNodes,"up to 8 wideband nodes");
            lock(gate)Wire.Check(!nodes.Values.Any(e=>e.Node.Name!=o.Name && e.Node.Options.Host==o.Host && e.Node.Options.Port==o.Port),"this node is connected under another name, and it accepts only one client");
            if(old is not null)await Remove(o.Name);
            var node=new WidebandNode(o);var entry=new Entry(node,new(node,live));lock(gate){nodes[o.Name]=entry;Record(entry);}
            node.Start();
        }
        finally{turn.Release();}
    }
    public async Task DisconnectAsync(string name){await turn.WaitAsync();try{await Remove(name);}finally{turn.Release();}}
    private async Task Remove(string name)
    {
        Entry? e;lock(gate){Wire.Check(nodes.Remove(name,out e),"no wideband node "+name);}
        await e!.Node.DisposeAsync();await e.Decoder.DisposeAsync();lock(gate)recorders.Remove(name);
    }
    private void Record(Entry e)
    {
        if(recorders.ContainsKey(e.Node.Name) || recording?.TryAdd(e.Node.Name) is not {} w)return;
        Action<WidebandItem> take=i=>w.Offer(i.Raw);recorders[e.Node.Name]=take;e.Node.Attach(take,"recording_started");
    }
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
    public object Snapshot(){lock(gate)return new{nodes=nodes.Values.Select(e=>new{node=e.Node.Snapshot(),motor_session=e.Decoder.MotorSession,display_skipped=e.Decoder.Skipped}).ToArray(),recording=recording?.Snapshot()};}
    public object View(string name,double seconds,int axis,string spectrum)
    {
        Entry? e;lock(gate)Wire.Check(nodes.TryGetValue(name,out e),"no wideband node "+name);
        return new{node=e!.Node.Snapshot(),display_skipped=e.Decoder.Skipped,view=e.Decoder.View.Snapshot(seconds,axis,spectrum,e.Decoder.Now)};
    }
    public static WidebandRequest ReadRequest(JsonElement a)
    {
        T Pick<T>(string key,T other) where T:struct,Enum
        {
            if(!a.TryGetProperty(key,out var v))return other;
            Wire.Check(v.ValueKind==JsonValueKind.String && Enum.GetNames<T>().Contains(v.GetString()),$"{key}: one of {string.Join(", ",Enum.GetNames<T>())}");return Enum.Parse<T>(v.GetString()!);
        }
        double Number(string key,double other){if(!a.TryGetProperty(key,out var v))return other;Wire.Check(v.ValueKind==JsonValueKind.Number,"number "+key);return v.GetDouble();}
        var r=new WidebandRequest(Pick("mode",WidebandMode.DetectorAndSamples),Pick("rate",WidebandRate.Automatic),!a.TryGetProperty("packed",out _)||Metadata.Bool(a,"packed"),(int)Number("centre_hz",0),(int)Number("mains_hz",60));
        r.Check();return r;
    }
    /// <summary>Operations of the local interface. Returns null for an unknown one.</summary>
    public async Task<object?> Call(string op,JsonElement a)
    {
        switch(op)
        {
            case "wideband_connect":
                string host=Metadata.Text(a,"host").Trim(),name=a.TryGetProperty("name",out _)?Metadata.Text(a,"name").Trim():host;Wire.Check(host.Length is >0 and <=253 && Uri.CheckHostName(host)!=UriHostNameType.Unknown,"host name or address");
                await ConnectAsync(new(name,host,ReadToken(Metadata.Text(a,"token_file")),ReadRequest(a),a.TryGetProperty("port",out _)?(int)Metadata.Number(a,"port"):WidebandWire.Port));return Snapshot();
            case "wideband_disconnect":await DisconnectAsync(Metadata.Text(a,"name"));return Snapshot();
            case "wideband_status":return Snapshot();
            case "wideband_view":
                var axis=Metadata.Number(a,"axis");Wire.Check(axis<4,"axis 0 to 3");return View(Metadata.Text(a,"name"),Metadata.Field(a,"seconds").GetDouble(),(int)axis,a.TryGetProperty("spectrum",out _)?Metadata.Text(a,"spectrum"):"bands");
            case "wideband_start_recording":return StartRecording(Metadata.Text(a,"directory"));
            case "wideband_stop_recording":return await StopRecordingAsync()??throw new ContractException("no wideband recording");
            default:return null;
        }
    }
    public static readonly string[] Operations=["wideband_connect","wideband_disconnect","wideband_status","wideband_view","wideband_start_recording","wideband_stop_recording"];
    public async ValueTask DisposeAsync()
    {
        await StopRecordingAsync();string[] names;lock(gate)names=nodes.Keys.ToArray();foreach(string n in names)await DisconnectAsync(n);
    }
}
