using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using MultiNodeDAQ.Protocol;
namespace MultiNodeDAQ.Recording;

public sealed record WidebandRecordingOptions(string Directory,long QueueBytes=64<<20,long SegmentBytes=256<<20,double FlushSeconds=1,double DrainSeconds=15,Func<string,ILogOutput>? OutputFactory=null);

/// <summary>Stores the records of wideband nodes byte for byte in .wblog files. Format: docs/wideband-stream.md
/// Offer never waits for the disk. If the queue overflows, the recording is marked as faulted and ends.</summary>
public sealed class WidebandRecording : IAsyncDisposable
{
    private readonly WidebandRecordingOptions options;
    private readonly object gate=new();
    private readonly List<Writer> writers=[];
    private readonly List<object> segments=[];
    private readonly List<string> problems=[];
    private readonly DateTimeOffset started=DateTimeOffset.UtcNow;
    private long queued,peak;
    private string state="recording";
    private readonly string build=System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(WidebandRecording).Assembly)?.InformationalVersion??"";
    public Guid Id {get;}=Guid.NewGuid();
    public string DirectoryPath {get;}
    public WidebandRecording(WidebandRecordingOptions options)
    {
        Wire.Check(options.QueueBytes>=65536 && options.SegmentBytes>=65536 && options.FlushSeconds>0 && options.DrainSeconds>0,"recording options");this.options=options;DirectoryPath=Path.GetFullPath(options.Directory);
        Wire.Check(!Directory.Exists(DirectoryPath),"recording directory must be new");Directory.CreateDirectory(DirectoryPath);SaveManifest();
    }
    public bool Failed{get{lock(gate)return problems.Count>0;}}
    /// <summary>Adds a node, or returns null if the recording has ended.</summary>
    public Writer? TryAdd(string node){lock(gate)return state=="recording"?Add(node):null;}
    public Writer Add(string node)
    {
        string safe=new(node.Select(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_'?c:'_').ToArray());
        lock(gate){Wire.Check(state=="recording","recording has ended");if(writers.Any(w=>w.FileName==safe))safe+="_"+writers.Count;var w=new Writer(this,node,safe);writers.Add(w);return w;}
    }
    private void Fail(string reason){lock(gate){if(problems.Count<64)problems.Add(reason);if(state!="complete")state="faulted";}}
    /// <param name="all">All finished files, for the manifest. Otherwise the last four, because a client asks five times a second.</param>
    public object Snapshot(bool all=false)
    {
        lock(gate)return new{format="wblog",version=1,recording=Id.ToString("N"),state,directory=DirectoryPath,started,seconds=(DateTimeOffset.UtcNow-started).TotalSeconds,queued_bytes=queued,peak_queued_bytes=peak,queue_limit=options.QueueBytes,
            errors=problems.ToArray(),nodes=writers.Select(w=>w.Snapshot()).ToArray(),segment_count=segments.Count,segments=(all?segments:segments.TakeLast(4)).ToArray(),software=build};
    }
    /// <summary>The few values that a display needs, whatever the number of nodes.</summary>
    public object Overview(){lock(gate)return new{state,directory=DirectoryPath,seconds=(DateTimeOffset.UtcNow-started).TotalSeconds,nodes=writers.Count,bytes=writers.Sum(w=>w.Bytes),errors=problems.ToArray()};}
    private void SaveManifest()
    {
        byte[] bytes=JsonSerializer.SerializeToUtf8Bytes(Snapshot(true),new JsonSerializerOptions{WriteIndented=true});string temp=Path.Combine(DirectoryPath,"manifest.pending.json");
        using(var f=new FileStream(temp,FileMode.Create,FileAccess.Write,FileShare.None)){f.Write(bytes);f.Flush(true);}
        File.Move(temp,Path.Combine(DirectoryPath,"manifest.json"),true);
    }
    public async Task CompleteAsync()
    {
        Writer[] all;lock(gate){if(state is "complete" or "draining")return;if(state=="recording")state="draining";all=writers.ToArray();}
        foreach(var w in all)w.Complete();
        try{await Task.WhenAll(all.Select(w=>w.Done)).WaitAsync(TimeSpan.FromSeconds(options.DrainSeconds));}catch(TimeoutException){Fail("writing did not finish in time");}
        lock(gate)state=problems.Count>0?"faulted":"complete";
        try{SaveManifest();}catch(Exception e) when(e is IOException or UnauthorizedAccessException){Fail("manifest: "+e.Message);}
    }
    public ValueTask DisposeAsync()=>new(CompleteAsync());

    public sealed class Writer
    {
        private readonly WidebandRecording owner;
        private readonly Channel<byte[]> channel=Channel.CreateUnbounded<byte[]>(new(){SingleReader=true});
        private readonly string node;
        private long records,bytes,flushed;
        private JsonElement? context;
        internal string FileName {get;}
        internal Task Done {get;}
        internal Writer(WidebandRecording owner,string node,string file){this.owner=owner;this.node=node;FileName=file;Done=Task.Factory.StartNew(Run,CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);}
        internal long Bytes=>Interlocked.Read(ref bytes);
        internal object Snapshot()=>new{node,file=FileName,records=Interlocked.Read(ref records),bytes=Interlocked.Read(ref bytes),flushed_bytes=Interlocked.Read(ref flushed)};
        internal void Complete()=>channel.Writer.TryComplete();
        /// <summary>Queues one record. Returns false once the recording has ended or failed.</summary>
        public bool Offer(byte[] raw)
        {
            lock(owner.gate)
            {
                if(owner.state!="recording")return false;
                if(owner.queued+raw.Length<=owner.options.QueueBytes && channel.Writer.TryWrite(raw)){owner.queued+=raw.Length;owner.peak=Math.Max(owner.peak,owner.queued);return true;}
            }
            owner.Fail(node+": the disk is too slow, the recording ends here");return false;
        }
        private void Run()
        {
            ILogOutput? output=null;IncrementalHash? hash=null;string file="";int number=0;long written=0,first=0;var clock=System.Diagnostics.Stopwatch.StartNew();
            void Write(byte[] b){output!.Write(b);hash!.AppendData(b);written++;Interlocked.Increment(ref records);Interlocked.Add(ref bytes,b.Length);}
            void Flush(){output!.FlushDurable();Interlocked.Exchange(ref flushed,Interlocked.Read(ref bytes));}
            void Open()
            {
                file=$"{FileName}-{number:D5}.wblog";string path=Path.Combine(owner.DirectoryPath,file);output=owner.options.OutputFactory?.Invoke(path)??new DiskLogOutput(path);hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);written=0;first=Interlocked.Read(ref bytes);
                Write(WidebandNote.Create("segment",new{format="wblog",version=1,recording=owner.Id.ToString("N"),node,segment=number++,software=owner.build,context}).Raw);
            }
            void Close()
            {
                Write(WidebandNote.Create("segment_end",new{records=written}).Raw);Flush();output!.Dispose();output=null;
                lock(owner.gate)owner.segments.Add(new{file,node,records=written,bytes=Interlocked.Read(ref bytes)-first,sha256=Convert.ToHexString(hash!.GetHashAndReset()).ToLowerInvariant()});hash.Dispose();
            }
            try
            {
                Open();
                while(true)
                {
                    if(!channel.Reader.TryRead(out var raw))
                    {
                        var more=channel.Reader.WaitToReadAsync().AsTask();
                        if(more.Wait(TimeSpan.FromMilliseconds(100)) && !more.Result)break;
                    }
                    else
                    {
                        try
                        {
                            if(raw[0]=='H'){var n=WidebandNote.Parse(raw);if(n.Event is "recording_started" or "connected" or "settings")context=n.Details;}
                            Write(raw);
                        }
                        finally{lock(owner.gate)owner.queued-=raw.Length;}
                        if(output!.Position>=owner.options.SegmentBytes){Close();Open();}
                    }
                    if(clock.Elapsed.TotalSeconds>=owner.options.FlushSeconds){clock.Restart();Flush();}
                }
                Close();
            }
            catch(Exception e)
            {
                owner.Fail(node+": "+e.Message);try{output?.Dispose();}catch(IOException){}
                channel.Writer.TryComplete();while(channel.Reader.TryRead(out var rest))lock(owner.gate)owner.queued-=rest.Length;
            }
        }
    }
}
