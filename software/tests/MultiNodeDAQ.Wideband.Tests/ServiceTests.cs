using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;
using MultiNodeDAQ.Acquisition;
using MultiNodeDAQ.Protocol;
using MultiNodeDAQ.Recording;
using MultiNodeDAQ.Simulator;

/// <summary>The service through its local interface, as the desktop app and Python use it.</summary>
static class ServiceTests
{
    public static async Task<JsonElement> Call(int port,string token,string op,object args)
    {
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(30));using var client=new TcpClient();await client.ConnectAsync("127.0.0.1",port,limit.Token);var stream=client.GetStream();JsonElement result=default;ulong id=0;
        foreach(var (name,a) in new[]{("authenticate",new{protocol=1,role="gui",token}),(op,args)})
        {
            id++;await stream.WriteAsync(Ipc.Encode(1,id,JsonSerializer.SerializeToUtf8Bytes(new{op=name,request_id=id.ToString(),args=a})),limit.Token);
            byte[] prefix=new byte[12];await stream.ReadExactlyAsync(prefix,limit.Token);byte[] b=new byte[Wire.U32(prefix,8)];prefix.CopyTo(b,0);await stream.ReadExactlyAsync(b.AsMemory(12),limit.Token);
            using var d=JsonDocument.Parse(Ipc.Decode(b).Payload);if(!d.RootElement.GetProperty("ok").GetBoolean())throw new ContractException(d.RootElement.GetProperty("error").GetString()??"");result=d.RootElement.GetProperty("details").Clone();
        }
        return result;
    }
    public static async Task Run(string python)
    {
        string dir=Path.GetFullPath(".artifacts/wideband/service-"+Guid.NewGuid().ToString("N")[..8]);Directory.CreateDirectory(dir);string file=Path.Combine(dir,"token.txt"),secret=new('t',64);File.WriteAllText(file,WidebandSimulator.TestToken+"\r\n");
        var signal=new WidebandSignal();await using var one=new WidebandSimulator(new(),signal:signal);await using var two=new WidebandSimulator(new(),signal:signal);one.Start();two.Start();
        await using var receiver=new Receiver(new(Port:0));receiver.Start();await using var api=new LocalApi(receiver,secret,0,()=>receiver.Recording.Snapshot());api.Start();
        Task<JsonElement> Do(string op,object args)=>Call(api.Port,secret,op,args);
        async Task Refused(string op,object args,string why){try{await Do(op,args);}catch(ContractException e){T.Check(e.Message.Contains(why) && !e.Message.Contains(WidebandSimulator.TestToken),$"{op}: {e.Message}");return;}throw new Exception(op+" accepted");}
        await Refused("wideband_connect",new{host="127.0.0.1",port=one.Port,token_file=Path.Combine(dir,"none.txt")},"not found");
        await Refused("wideband_connect",new{host="127.0.0.1",port=one.Port,token_file=file,mode="Everything"},"mode");await Refused("wideband_connect",new{host="127.0.0.1",port=one.Port,token_file=file,centre_hz=5},"centre");
        await Refused("wideband_start_recording",new{directory=Path.Combine(dir,"r")},"connect a wideband node first");await Refused("wideband_view",new{name="x",seconds=.1,axis=0},"no wideband node");await Refused("wideband_something",new{},"unsupported");
        await Do("wideband_connect",new{name="samples",host="127.0.0.1",port=one.Port,token_file=file});await Do("wideband_connect",new{name="bands",host="127.0.0.1",port=two.Port,token_file=file,mode="DetectorAndBands"});
        await Refused("wideband_connect",new{name="again",host="127.0.0.1",port=two.Port,token_file=file},"another name");
        await Do("wideband_start_recording",new{directory=Path.Combine(dir,"r")});await Refused("wideband_start_recording",new{directory=Path.Combine(dir,"r2")},"is running");
        await Task.Delay(1500);var v=await Do("wideband_view",new{name="samples",seconds=.1,axis=0,spectrum="full"});
        T.Check(v.GetProperty("view").GetProperty("content").GetString()=="samples" && v.GetProperty("view").GetProperty("spectra")[0].GetProperty("name").GetString()=="full" && v.GetProperty("node").GetProperty("connected").GetBoolean(),"view of the samples");
        T.Check((await Do("wideband_view",new{name="bands",seconds=.1,axis=2})).GetProperty("view").GetProperty("content").GetString()=="bands","view of the bands");
        if(python!="")
        {
            // The worker's interface must deliver the motor band of the recording, and the same SCF.
            var info=T.Python(python,"check_scf.py",api.Port.ToString(),WidebandBands.UnitOf("samples"),WidebandBands.UnitOf("bands"),Path.Combine(dir,"r"));info.RedirectStandardOutput=true;info.Environment["MULTINODEDAQ_IPC_TOKEN"]=secret;
            using var p=Process.Start(info)!;var error=p.StandardError.ReadToEndAsync();var text=p.StandardOutput.ReadToEndAsync();await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));T.Check(p.ExitCode==0,"SCF: "+await error+await text);Console.WriteLine("  "+(await text).Trim());
        }
        await Do("wideband_connect",new{name="samples",host="127.0.0.1",port=one.Port,token_file=file,mode="DetectorBrief"});await Task.Delay(1500);
        var s=(await Do("wideband_status",new{})).GetProperty("nodes")[0].GetProperty("node");T.Check(s.GetProperty("request").GetProperty("mode").GetString()=="DetectorBrief" && s.GetProperty("connected").GetBoolean(),"mode changed without a new node");
        await Do("wideband_connect",new{name="samples",host="127.0.0.1",port=one.Port,mode="Standby"});await Task.Delay(700);s=(await Do("wideband_status",new{})).GetProperty("nodes")[0].GetProperty("node"); // without the token file
        T.Check(s.GetProperty("status").GetString()=="standby" && s.GetProperty("power").GetProperty("asleep").GetBoolean(),"standby through the service");
        await Refused("wideband_connect",new{name="samples",host="localhost",port=one.Port,mode="Standby"},"token file missing");await Refused("wideband_connect",new{name="unknown",host="127.0.0.1",port=one.Port},"token file missing");
        await Do("wideband_connect",new{name="samples",host="127.0.0.1",port=one.Port,mode="DetectorAndSamples"});await Task.Delay(700);
        await Do("wideband_disconnect",new{name="bands"});T.Check((await Do("wideband_stop_recording",new{})).GetProperty("state").GetString()=="complete","recording ends");
        await Do("wideband_connect",new{name="bands",host="127.0.0.1",port=two.Port,token_file=file,mode="Bands"});await Do("wideband_start_recording",new{directory=Path.Combine(dir,"second")}); // a new node and a new recording after a finished one
        await Do("wideband_disconnect",new{name="samples"});await Do("wideband_connect",new{name="samples",host="127.0.0.1",port=one.Port,token_file=file});await Task.Delay(1200);await Do("wideband_stop_recording",new{});
        var second=WidebandArchive.Open(Path.Combine(dir,"second"));T.Check(second.Problems.Count==0 && second.Tracks.Select(t=>t.Node).Order().SequenceEqual(new[]{"bands","samples","samples (2)"}) && second.Tracks.Single(t=>t.Node=="samples (2)").Blocks>20,"node connected again during a recording: "+string.Join(", ",second.Tracks.Select(t=>t.Node)));
        var archive=WidebandArchive.Open(Path.Combine(dir,"r"));T.Check(archive.Problems.Count==0 && archive.Tracks.Count==2 && archive.Tracks.All(t=>t.Gaps.Count==0),"recording through the service: "+string.Join("; ",archive.Problems));
        foreach(string f in Directory.GetFiles(Path.Combine(dir,"r")))T.Check(File.ReadAllBytes(f).AsSpan().IndexOf(StreamTests.Token)<0,"token is not in "+Path.GetFileName(f));
        await api.DisposeAsync();Directory.Delete(dir,true);
    }
}
