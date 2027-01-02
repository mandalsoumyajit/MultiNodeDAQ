using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using MultiNodeDAQ.Acquisition;
using MultiNodeDAQ.Protocol;
using MultiNodeDAQ.Recording;
using MultiNodeDAQ.Simulator;

/// <summary>Recordings must give back the bytes that the node sent, also after a crash.</summary>
static class RecordingTests
{
    private static readonly List<string> made=[];
    private static string Fresh(string name){string p=Path.GetFullPath($".artifacts/wideband/recording/{DateTime.UtcNow:yyyyMMddHHmmssfff}-{name}");Directory.CreateDirectory(Path.GetDirectoryName(p)!);lock(made)made.Add(p);return p;}
    public static async Task Run(string python)
    {
        var signal=new WidebandSignal();
        await Task.WhenAll(Complete(signal,python),Killed(python),Overflow(signal),Failing(signal),TwoNodes(signal),Return(signal),StartStop(signal,python));
        lock(made)foreach(string d in made)if(Directory.Exists(d))Directory.Delete(d,true); // kept only after a failure
    }
    /// <summary>Records until it is killed.</summary>
    public static async Task Child(string directory,int port)
    {
        await using var node=StreamTests.Connect(port,new());await using var recording=new WidebandRecording(new(directory));var w=recording.Add("test");
        node.Attach(i=>w.Offer(i.Raw),"recording_started");node.Start();await Task.Delay(60_000);
    }
    private static byte[] Sent(string directory)
    {
        using var all=new MemoryStream();
        foreach(string p in Directory.GetFiles(directory,"*.wblog").Order(StringComparer.Ordinal))WidebandArchive.Records(p,0,b=>{if(b[0]!='H')all.Write(b);}).Count();
        return all.ToArray();
    }
    private static async Task Complete(WidebandSignal signal,string python)
    {
        var faults=new WidebandFault[]{new(20,"drop"),new(35,"disconnect"),new(50,"skip"),new(65,"damage"),new(80,"adc"),new(110,"reload")};
        foreach(var mode in new[]{WidebandMode.DetectorAndSamples,WidebandMode.DetectorAndBands})
        {
            string dir=Fresh("complete-"+mode);await using var sim=new WidebandSimulator(new(Groups:200,Faults:faults,WideInput:mode==WidebandMode.DetectorAndBands),signal:signal);sim.Start();
            var node=StreamTests.Connect(sim.Port,new(mode));using var sent=new MemoryStream();
            var recording=new WidebandRecording(new(dir,SegmentBytes:400_000));var w=recording.Add("test");
            node.Attach(i=>{if(i.Value is not WidebandNote)sent.Write(i.Raw);},"test");node.Attach(i=>w.Offer(i.Raw),"recording_started");node.Start();
            await sim.Finished.WaitAsync(TimeSpan.FromSeconds(40));var status=StreamTests.Json(node.Snapshot());await node.DisposeAsync();await recording.CompleteAsync();
            byte[] want=sent.ToArray();T.Check(want.Length>1_000_000 && Sent(dir).AsSpan().SequenceEqual(want),mode+": the files hold the bytes that were sent");
            var archive=WidebandArchive.Open(dir);var t=archive.Tracks.Single();
            T.Check(archive.Problems.Count==0 && archive.Intact,mode+": complete: "+string.Join("; ",archive.Problems));T.Check(Directory.GetFiles(dir,"*.wblog").Length>2,"several files");
            T.Check(t.FullScale==(mode==WidebandMode.DetectorAndBands?4.096:2.5) && status.GetProperty("full_scale_volts").GetDouble()==t.FullScale,$"{mode}: full scale {t.FullScale} V live and in the file");
            int worst=Enumerable.Range(0,12).Max(i=>t.Gaps.Count(g=>g.Source==i));
            T.Check(status.GetProperty("gaps").GetInt64()==worst && worst>=4,$"{mode}: gaps live {status.GetProperty("gaps")} and in the file {worst}");
            T.Check(status.GetProperty("missing_samples").GetUInt64()==t.Missing.Max(),mode+": missing samples live and in the file");
            Positions(archive,t,mode);
            if(python!="")await Compare(python,dir,archive);
            if(mode==WidebandMode.DetectorAndSamples){Export(archive,t,dir);Damaged(dir);Cut(dir);}
        }
    }
    /// <summary>After an outage all reports arrive first, then the samples. Both must appear at their own times.</summary>
    private static async Task Return(WidebandSignal signal)
    {
        await using var sim=new WidebandSimulator(new(Groups:600),signal:signal);sim.Start();var node=StreamTests.Connect(sim.Port,new());var got=new List<WidebandItem>();
        node.Attach(got.Add,"recording_started");node.Start();await sim.Finished.WaitAsync(TimeSpan.FromSeconds(40));await node.DisposeAsync();
        int from=got.FindIndex(i=>i.Value is WidebandBlock b && b.First>=250_000);var late=got[from..];string dir=Fresh("return");
        await using(var recording=new WidebandRecording(new(dir))){var w=recording.Add("test");foreach(var i in got[..from].Concat(late.Where(i=>i.Value is WidebandReport)).Concat(late.Where(i=>i.Value is WidebandBlock)))w.Offer(i.Raw);await recording.CompleteAsync();}
        var archive=WidebandArchive.Open(dir);var t=archive.Tracks.Single();T.Check(archive.Problems.Count==0 && t.Ahead.Count>5,$"reports ahead of the samples: {t.Ahead.Count}, "+string.Join("; ",archive.Problems));
        foreach(double at in new[]{1.5,2.5,4})
        {
            var blocks=archive.Read(t,at-1,at).Select(x=>x.Value).OfType<WidebandBlock>().ToList();double end=blocks.Count==0?0:blocks.Max(b=>b.End)/250_000d,start=blocks.Count==0?0:blocks.Min(b=>b.First)/250_000d;
            T.Check(Math.Abs(end-at)<.03 && start<at-.95,$"replay at {at} s holds the samples from {start:F2} to {end:F2} s");
        }
        T.Check(t.Scores.Zip(t.Scores.Skip(1),(a,b)=>b.Time-a.Time).All(d=>Math.Abs(d-32768/250_000d)<1e-6),"reports at their own times");
    }
    private static void Positions(WidebandArchive archive,WidebandTrack t,WidebandMode mode)
    {
        var all=archive.Read(t,0,1e9).ToList();T.Check(all.Count(x=>x.Value is WidebandBlock)==(int)t.Blocks,mode+": everything can be read");
        for(int i=1;i<all.Count;i++)if(all[i].Position<all[i-1].Position)throw new Exception(mode+": position runs backwards");
        foreach(double from in new[]{.6,t.Seconds*.5,t.Seconds*.9})
        {
            // Reading from the middle must give the same blocks at the same positions as reading from the start.
            var a=all.Where(x=>x.Value is WidebandBlock && x.Position>=from && x.Position<=from+.3).Select(x=>(((WidebandBlock)x.Value).Sequence,Math.Round(x.Position,6))).ToList();
            var b=archive.Read(t,from,from+.3).Where(x=>x.Value is WidebandBlock && x.Position>=from).Select(x=>(((WidebandBlock)x.Value).Sequence,Math.Round(x.Position,6))).ToList();
            T.Check(a.Count>0 && a.SequenceEqual(b),$"{mode}: replay from {from:F2} s gives {b.Count} of {a.Count} blocks");
        }
    }
    public static Task Same(string python,string dir)=>Compare(python,Path.GetFullPath(dir),WidebandArchive.Open(dir));
    private static async Task Compare(string python,string dir,WidebandArchive archive)
    {
        var info=T.Python(python,"check_reader.py",dir);info.RedirectStandardOutput=true;
        using var p=Process.Start(info)!;var error=p.StandardError.ReadToEndAsync();string text=await p.StandardOutput.ReadToEndAsync();await p.WaitForExitAsync();T.Check(p.ExitCode==0,"Python reader: "+await error);
        using var doc=JsonDocument.Parse(text);
        foreach(var t in archive.Tracks)
        {
            var e=doc.RootElement.GetProperty(t.Node);T.Check(e.GetProperty("rate").GetUInt32()==t.Rate && e.GetProperty("axes").GetInt32()==t.Axes,"Python reader: rate and axes");
            T.Check(e.GetProperty("blocks").GetUInt64()==t.Blocks && e.GetProperty("reports").GetUInt64()==t.Reports,"Python reader: number of records");
            using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);var pieces=new List<long[]>();ulong end=0;int step=0;
            foreach(var (_,v) in archive.Read(t,0,1e9))if(v is WidebandBlock b)
            {
                var x=WidebandCodec.Samples(b);byte[] d=new byte[4*x.Length];Buffer.BlockCopy(x,0,d,0,d.Length);hash.AppendData(d);
                if(b.Band!=0 || b.Source!=0)continue;
                if(pieces.Count==0 || b.First!=end || b.Step!=step)pieces.Add([(long)b.First,step=b.Step,0,0]);
                pieces[^1][2]+=x.Length;pieces[^1][3]+=x.Sum(k=>(long)k);end=b.End;
            }
            T.Check(e.GetProperty("samples").GetString()==Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant(),"Python reader: samples");
            T.Check(e.GetProperty("pieces").GetRawText().Replace(" ","")==JsonSerializer.Serialize(pieces),"Python reader: unbroken stretches");
            var gaps=t.Gaps.Select(g=>new object?[]{g.Source,g.Before,g.Samples,g.Ticks,g.Skipped,g.Cause});T.Check(e.GetProperty("gaps").GetRawText().Replace(" ","")==JsonSerializer.Serialize(gaps).Replace("\\u002B","+"),"Python reader: gaps\n"+e.GetProperty("gaps")+"\n"+JsonSerializer.Serialize(gaps));
            if(pieces.Count==0){T.Check(e.GetProperty("speed").GetArrayLength()>3,"Python reader: speed band");continue;}
            var y=archive.Read(t,0,1e9).Select(v=>v.Value).OfType<WidebandBlock>().Where(v=>v.Source==1).ToList();double At(ulong k)=>((double)k-y[0].First)/t.Rate;
            long want=y.TakeWhile(v=>At(v.First)<.75).Where(v=>At(v.End)>.5).Sum(v=>(long)v.Samples*v.Step),got=e.GetProperty("cut").EnumerateArray().Sum(c=>c[1].GetInt64()*c[2].GetInt64());
            T.Check(want==got && (want>30_000 || want==0 && t.Gaps.Count>0),$"Python reader: 0.25 s cut out, {got} for {want}");
        }
    }
    private static void Export(WidebandArchive archive,WidebandTrack t,string dir)
    {
        string file=Path.Combine(dir,"part.csv");int rows=archive.ExportCsv(file,t,.5,.7);var lines=File.ReadAllLines(file);T.Check(lines[0]=="sample,x,y,z" && rows==lines.Length-1 && rows>40_000,"CSV export");
        var want=archive.Read(t,.5,.7).Select(x=>x.Value).OfType<WidebandBlock>().First(b=>b.Source==1);var samples=WidebandCodec.Samples(want);
        var row=lines.First(l=>l.StartsWith(want.First+",")).Split(',');T.Check(row[2]==samples[0].ToString(),"CSV value");File.Delete(file);
    }
    private static void Copy(string from,string to){Directory.CreateDirectory(to);foreach(string f in Directory.GetFiles(from))File.Copy(f,Path.Combine(to,Path.GetFileName(f)));}
    private static void Damaged(string dir)
    {
        var random=new Random(5);
        for(int i=0;i<8;i++)
        {
            string copy=dir+"-damaged-"+i;Copy(dir,copy);string file=Directory.GetFiles(copy,"*.wblog").Order().ElementAt(i%3);
            using(var f=new FileStream(file,FileMode.Open)){long at=random.NextInt64(f.Length);f.Position=at;int b=f.ReadByte();f.Position=at;f.WriteByte((byte)(b^1<<random.Next(8)));}
            var a=WidebandArchive.Open(copy);T.Check(!a.Intact || a.Problems.Count>0,"a changed byte is found");Directory.Delete(copy,true);
        }
        string less=dir+"-less";Copy(dir,less);File.Delete(Directory.GetFiles(less,"*.wblog").Order().ElementAt(1));T.Check(!WidebandArchive.Open(less).Intact,"a missing file is found");Directory.Delete(less,true);
    }
    private static void Cut(string dir)
    {
        var random=new Random(6);
        for(int i=0;i<6;i++)
        {
            // As after a crash: the last file ends anywhere and the manifest is the one from the start.
            string copy=dir+"-cut-"+i;Copy(dir,copy);var files=Directory.GetFiles(copy,"*.wblog").Order().ToArray();
            using(var f=new FileStream(files[^1],FileMode.Open))f.SetLength(200+random.NextInt64(f.Length-300));
            File.WriteAllText(Path.Combine(copy,"manifest.json"),"{\"state\":\"recording\",\"errors\":[],\"segments\":[]}");
            var a=WidebandArchive.Open(copy);T.Check(a.Intact && a.Problems.Count is 2 && a.Tracks.Single().Blocks>100,"cut file: "+string.Join("; ",a.Problems));Directory.Delete(copy,true);
        }
    }
    private static async Task Killed(string python)
    {
        string dir=Fresh("killed");await using var sim=new WidebandSimulator(new());sim.Start();
        var info=new ProcessStartInfo(Environment.ProcessPath!){UseShellExecute=false,CreateNoWindow=true};foreach(var a in new[]{"record",dir,sim.Port.ToString()})info.ArgumentList.Add(a);
        using var p=Process.Start(info)!;await Task.Delay(6000);T.Check(!p.HasExited,"recording runs");p.Kill();await p.WaitForExitAsync();
        var archive=WidebandArchive.Open(dir);var t=archive.Tracks.Single();T.Check(archive.Intact && archive.Problems.Count>=2 && t.Seconds>2.5 && t.Gaps.Count==0,$"after a forced stop: {t.Seconds:F1} s, {string.Join("; ",archive.Problems)}");
        if(python!="")await Compare(python,dir,archive);
    }
    private sealed class Bad(string path,int allowed,int wait) : ILogOutput
    {
        private readonly DiskLogOutput disk=new(path);private int count;
        public long Position=>disk.Position;public void Write(byte[] b){if(++count>allowed){if(wait==0)throw new IOException("disk full");Thread.Sleep(wait);}disk.Write(b);}public void FlushDurable()=>disk.FlushDurable();public void Dispose()=>disk.Dispose();
    }
    private static async Task Overflow(WidebandSignal signal)
    {
        await using var sim=new WidebandSimulator(new(),signal:signal);sim.Start();await using var node=StreamTests.Connect(sim.Port,new());string dir=Fresh("slow");
        var recording=new WidebandRecording(new(dir,QueueBytes:1<<20,DrainSeconds:12,OutputFactory:p=>new Bad(p,50,15)));var w=recording.Add("test");node.Attach(i=>w.Offer(i.Raw),"recording_started");node.Start();
        await StreamTests.Until(()=>recording.Failed,10,"a slow disk ends the recording");await Task.Delay(500);var s=StreamTests.Json(node.Snapshot());
        T.Check(s.GetProperty("gaps").GetInt64()==0 && s.GetProperty("connected").GetBoolean(),"a slow disk does not disturb the reception");
        await recording.CompleteAsync();T.Check(StreamTests.Json(recording.Snapshot()).GetProperty("state").GetString()=="faulted","slow disk: marked as faulted");
        T.Check(WidebandArchive.Open(dir).Problems.Any(x=>x.Contains("faulted")),"slow disk: the reader says so");
    }
    private static async Task Failing(WidebandSignal signal)
    {
        await using var sim=new WidebandSimulator(new(),signal:signal);sim.Start();await using var node=StreamTests.Connect(sim.Port,new());string dir=Fresh("full");
        var recording=new WidebandRecording(new(dir,OutputFactory:p=>new Bad(p,100,0)));var w=recording.Add("test");node.Attach(i=>w.Offer(i.Raw),"recording_started");node.Start();
        await StreamTests.Until(()=>recording.Failed,10,"a full disk ends the recording");await Task.Delay(300);await recording.CompleteAsync();
        var a=WidebandArchive.Open(dir);T.Check(a.Intact && a.Tracks.Single().Blocks>50 && a.Problems.Any(x=>x.Contains("disk full")),"full disk: data before it stays readable");
        T.Check(StreamTests.Json(node.Snapshot()).GetProperty("gaps").GetInt64()==0,"a full disk does not disturb the reception");
    }
    /// <summary>Two short runs with standby between them. The node counts from 0 in each, and the pause takes no time in the recording.</summary>
    private static async Task StartStop(WidebandSignal signal,string python)
    {
        await using var sim=new WidebandSimulator(new(StatusSeconds:1),signal:signal);sim.Start();var node=StreamTests.Connect(sim.Port,new(WidebandMode.Standby));string dir=Fresh("standby");var recording=new WidebandRecording(new(dir));
        node.Start();await StreamTests.Until(()=>StreamTests.Json(node.Snapshot()).GetProperty("connected").GetBoolean(),4,"standby");node.Change(new());await Task.Delay(900);
        var w=recording.Add("test");node.Attach(i=>w.Offer(i.Raw),"recording_started");await Task.Delay(1500);node.Change(new(WidebandMode.Standby));await Task.Delay(1300);node.Change(new());await Task.Delay(1500);await node.DisposeAsync();await recording.CompleteAsync();
        var archive=WidebandArchive.Open(dir);var t=archive.Tracks.Single();var all=archive.Read(t,0,1e9).ToList();var blocks=all.Where(x=>x.Value is WidebandBlock{Source:0}).Select(x=>(x.Position,Block:(WidebandBlock)x.Value)).ToList();
        int second=blocks.FindIndex(1,x=>x.Block.First<blocks[0].Block.First);double length=blocks.Sum(x=>(double)(x.Block.End-x.Block.First))/250_000;
        T.Check(archive.Problems.Count==0 && t.Gaps.Count==0 && second>50 && blocks.Count-second>50,$"standby in a recording: {blocks.Count} blocks, second run from {second}, {t.Gaps.Count} gaps, "+string.Join("; ",archive.Problems));
        // If a report comes first, the recording begins with the time that it covers, a little before the first block.
        double blocksFrom=blocks[0].Position;T.Check(blocksFrom<.6 && Math.Abs(t.Seconds-blocksFrom-length)<.1 && blocks.Zip(blocks.Skip(1),(a,b)=>b.Position-a.Position).All(d=>d is >-1e-9 and <.05),$"both runs follow each other: {t.Seconds:F2} s of {length:F2} s, first block at {blocksFrom:F2} s");
        T.Check(all.Any(x=>x.Value is WidebandStatus{Activity:WidebandActivity.Standby}) && all.Any(x=>x.Value is WidebandStatus{Activity:WidebandActivity.Full}),"the status is in the recording");
        if(python!="")await Compare(python,dir,archive);
    }
    private static async Task TwoNodes(WidebandSignal signal)
    {
        await using var one=new WidebandSimulator(new(),signal:signal);await using var two=new WidebandSimulator(new(),signal:signal);one.Start();two.Start();string dir=Fresh("two");
        await using var a=StreamTests.Connect(one.Port,new());await using var b=StreamTests.Connect(two.Port,new(WidebandMode.Bands));var recording=new WidebandRecording(new(dir));
        var wa=recording.Add("north/1");var wb=recording.Add("north 1");a.Attach(i=>wa.Offer(i.Raw),"recording_started");b.Attach(i=>wb.Offer(i.Raw),"recording_started");a.Start();b.Start();
        await Task.Delay(2500);b.Change(new(WidebandMode.DetectorLines));await Task.Delay(1500);await recording.CompleteAsync();
        var archive=WidebandArchive.Open(dir);T.Check(archive.Problems.Count==0 && archive.Tracks.Select(t=>t.Node).Order().SequenceEqual(new[]{"north 1","north/1"}),"two nodes in one recording: "+string.Join("; ",archive.Problems));
        T.Check(archive.Tracks.All(t=>t.Gaps.Count==0 && t.Blocks>50) && archive.Tracks.Single(t=>t.Node=="north 1").Reports>3,"a change of mode within a recording");
    }
}
