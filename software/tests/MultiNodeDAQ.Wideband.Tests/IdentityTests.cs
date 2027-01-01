using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using MultiNodeDAQ.Acquisition;
using MultiNodeDAQ.Protocol;
using MultiNodeDAQ.Simulator;

/// <summary>Nodes say who they are, and the service follows them to another address.</summary>
static class IdentityTests
{
    private static string Id(int i)=>$"02:00:00:00:00:{i:X2}";
    private static WidebandSimulator Node(int i,int port=0,string token=WidebandSimulator.TestToken,WidebandSignal? signal=null){var s=new WidebandSimulator(new("quiet"),"127.0.0.1",port,token,signal:signal??quiet){Id=Id(i)};s.Start();return s;}
    private static readonly WidebandSignal quiet=new("quiet");
    private static JsonElement[] List(object o,string key)=>JsonSerializer.SerializeToElement(o).GetProperty(key).EnumerateArray().ToArray();
    private static async Task Until(Func<bool> done,double seconds,string what){var t=Stopwatch.StartNew();while(!done()){if(t.Elapsed.TotalSeconds>seconds)throw new Exception($"not within {seconds} s: {what}");await Task.Delay(50);}T.Check(true,what);}
    public static async Task Run()
    {
        Format();int port=WidebandFinder.OnlyLocal!.Value;string file=Path.GetFullPath(".artifacts/wideband/identity-"+Guid.NewGuid().ToString("N")[..8]+".txt"),foreign=file+"2";Directory.CreateDirectory(Path.GetDirectoryName(file)!);string other=new('z',32);File.WriteAllText(file,WidebandSimulator.TestToken);File.WriteAllText(foreign,other);
        var all=new List<WidebandSimulator>{Node(1),Node(2),Node(3),Node(4,token:other)};WidebandSimulator Sim(int i){lock(all)return all.Single(s=>s.Id==Id(i));}
        async Task Gone(int i){var s=Sim(i);lock(all)all.Remove(s);await s.DisposeAsync();}
        void Back(WidebandSimulator s){lock(all)all.Add(s);}
        await using var beacon=WidebandBeacon.Start("127.0.0.1",all,port)??throw new Exception("port in use");await using var hub=new WidebandHub(new());
        JsonElement Row(string name)=>List(hub.Overview(),"nodes").Single(n=>n.GetProperty("name").GetString()==name);string? IdOf(string name)=>Row(name).GetProperty("id").GetString();int PortOf(string name)=>Row(name).GetProperty("port").GetInt32();bool On(string name)=>Row(name).GetProperty("connected").GetBoolean();
        Task<object?> Do(string op,object a)=>hub.Call(op,JsonSerializer.SerializeToElement(a));JsonElement[] found=[];async Task Look(object a)=>found=List((await Do("wideband_find",a))!,"found");

        // A first search, without an address and without a node in the service
        var clock=Stopwatch.StartNew();await Look(new{});T.Check(found.Length==0,"nothing known before the first question");while(found.Length<4 && clock.Elapsed.TotalSeconds<3){await Task.Delay(50);await Look(new{token_files=new[]{file,foreign}});}
        T.Check(found.Select(f=>f.GetProperty("id").GetString()).SequenceEqual([Id(1),Id(2),Id(3),Id(4)]),"all nodes found");Console.WriteLine($"  4 nodes found in {clock.Elapsed.TotalSeconds:F2} s");
        T.Check(found.Select(f=>f.GetProperty("token_file").GetString()).SequenceEqual([file,file,file,foreign]),"each token goes to its node");T.Check(found[0].GetProperty("port").GetInt32()==Sim(1).Port && found[0].GetProperty("board").GetString()=="simulated" && found[0].GetProperty("rate").GetUInt32()==250_000 && !found[0].GetProperty("has_client").GetBoolean() && found[0].GetProperty("name").ValueKind==JsonValueKind.Null,"what the node says");

        // a: as it was found. b: typed as before, and its identity is learned
        await Do("wideband_connect",new{name="a",id=found[0].GetProperty("id").GetString()!.ToLowerInvariant(),host="127.0.0.1",port=Sim(1).Port,token_file=file,mode="DetectorLines"});await Do("wideband_connect",new{name="b",host="127.0.0.1",port=Sim(2).Port,token_file=file,mode="DetectorLines"});
        await Until(()=>On("a") && On("b") && IdOf("b")==Id(2),12,"identity learned after connecting");T.Check(IdOf("a")==Id(1),"identity in capital letters");await Look(new{});T.Check(found.Single(f=>f.GetProperty("id").GetString()==Id(1)).GetProperty("name").GetString()=="a","a found node that is connected has its name");
        try{await Do("wideband_connect",new{name="again",id=Id(1),host="127.0.0.1",port=Sim(3).Port,token_file=file});throw new Exception("accepted");}catch(ContractException e){T.Check(e.Message.Contains("another name"),e.Message);}
        try{await Do("wideband_connect",new{name="x",id="12345",host="127.0.0.1",port=Sim(3).Port,token_file=file});throw new Exception("accepted");}catch(ContractException e){T.Check(e.Message.Contains("identity"),e.Message);}

        // A new address. The name, the mode and the stream go on.
        var session=Row("a");string before=Session("a");int old=PortOf("a");await Gone(1);Back(Node(1));clock.Restart();await Until(()=>On("a") && PortOf("a")==Sim(1).Port,15,"followed to a new address");Console.WriteLine($"  followed to another address in {clock.Elapsed.TotalSeconds:F1} s");
        T.Check(Session("a")==before && Row("a").GetProperty("mode").GetString()=="DetectorLines" && PortOf("a")!=old,"same stream at another address");
        await Do("wideband_connect",new{name="a",id=Id(1),host="127.0.0.1",port=old,mode="DetectorLines"});await Task.Delay(300);T.Check(PortOf("a")==Sim(1).Port && On("a"),"a program that still knows the old address changes nothing");
        string Session(string name)=>List(hub.Snapshot(name),"nodes")[0].GetProperty("node").GetProperty("session").GetString()!;

        // Somebody claims to be the node, without knowing its token
        await Gone(2);var thief=Node(2,token:other);Back(thief);await Task.Delay(9000);T.Check(PortOf("b")!=thief.Port && !On("b") && JsonSerializer.SerializeToElement(thief.Snapshot()).GetProperty("links").GetUInt32()==0,"a forged identity does not get the token");
        await Gone(2);Back(Node(2));await Until(()=>On("b"),40,"the real node is found afterwards");

        // Somebody answers in the name of an address that is in use, without the token. The connection goes on.
        var real=Sim(1);lock(all)all.Remove(real);var fake=new WidebandSimulator(new("quiet"),"127.0.0.1",real.Port,other,signal:quiet){Id=Id(77),Pretends=true};Back(fake);long links=Connections("a");await Do("wideband_find",new{});
        await Until(()=>{Look(new{}).GetAwaiter().GetResult();return found.Any(f=>f.GetProperty("id").GetString()==Id(77));},8,"forged answer heard");await Task.Delay(2500);T.Check(On("a") && Connections("a")==links,"a forged answer does not end a connection");await Gone(77);Back(real);
        long Connections(string name)=>List(hub.Snapshot(name),"nodes")[0].GetProperty("node").GetProperty("connections").GetInt64();

        // Two nodes exchange their addresses, as after a power failure. Both have the same token, so that each would accept the client of the other.
        int p1=Sim(1).Port,p2=Sim(2).Port;await Task.WhenAll(Gone(1),Gone(2));Back(Node(1,p2));Back(Node(2,p1));clock.Restart();await Until(()=>On("a") && On("b") && PortOf("a")==p2 && PortOf("b")==p1,25,"two nodes with exchanged addresses");Console.WriteLine($"  exchanged addresses sorted out in {clock.Elapsed.TotalSeconds:F1} s");
        await Task.Delay(1500);T.Check(On("a") && On("b") && PortOf("a")==p2 && PortOf("b")==p1,"and it stays like this");

        // Another node has the address, and the right one is off
        await Gone(1);await Gone(3);Back(Node(3,p2));await Until(()=>!On("a") && Row("a").GetProperty("problem").GetString()!.Contains(Id(3)),25,"another node at the address is recognized");await Task.Delay(2500);T.Check(Row("a").GetProperty("status").GetString()=="waiting","and not used");
        await Gone(3);Back(Node(1,p2));await Until(()=>On("a"),25,"the right node is used again");

        // Older firmware does not answer. Everything works as before.
        await using(var silent=Node(9)){await Do("wideband_connect",new{name="old",host="127.0.0.1",port=silent.Port,token_file=file,mode="DetectorLines"});await Task.Delay(8000);T.Check(On("old") && IdOf("old") is null,"node without an identity");}
        await Do("wideband_disconnect_many",new{names=new[]{"a","b","old"}});

        // Many at once, and things on the port that are no answers
        lock(all)all.AddRange(Enumerable.Range(0,300).Select(i=>new WidebandSimulator(new("quiet"),signal:quiet){Id=$"02:00:00:01:{i>>8:X2}:{i&255:X2}"}));foreach(var s in all.Where(s=>s.Port==0).ToArray())s.Start();
        await Until(()=>{Look(new{}).GetAwaiter().GetResult();return found.Count(f=>f.GetProperty("id").GetString()!.StartsWith("02:00:00:01"))==300;},16,"300 nodes found");
        await Task.WhenAll(all.Select(s=>s.DisposeAsync().AsTask()));File.Delete(file);File.Delete(foreign);
    }
    private static void Format()
    {
        byte[] nonce=Enumerable.Range(0,16).Select(i=>(byte)(i*7)).ToArray(),token=StreamTests.Token,q=WidebandIdentity.Question(nonce,true);T.Check(q.Length==24 && q[4]==1 && WidebandIdentity.Nonce(q)!.SequenceEqual(nonce) && WidebandIdentity.Nonce(q.AsSpan(1)) is null,"question");
        byte[] a=WidebandIdentity.Answer(Id(0xAB),40123,5,3,250_000,123456,nonce,token);var n=WidebandIdentity.Parse(a,nonce)!;
        T.Check(n.Id==Id(0xAB) && n.Port==40123 && n.HasClient && !n.FpgaRuns && n.Detector && n.Axes==3 && n.Rate==250_000 && n.UptimeMs==123456 && n.SignedWith(token) && !n.SignedWith(new byte[32]),"answer");
        for(int i=0;i<a.Length;i++){byte[] b=a.ToArray();b[i]^=1;T.Check(WidebandIdentity.Parse(b,nonce) is not {} m || !m.SignedWith(token),"changed byte "+i);}
        for(int i=0;i<a.Length;i++)T.Check(WidebandIdentity.Parse(a.AsSpan(0,i),nonce) is null,"too short");T.Check(WidebandIdentity.Parse([..a,0],nonce) is null && WidebandIdentity.Parse(a,new byte[16]) is null,"too long, or to another question");
        byte[] zero=a.ToArray();zero.AsSpan(8,6).Clear();T.Check(WidebandIdentity.Parse(zero,nonce) is null,"no address");zero=a.ToArray();zero[14]=zero[15]=0;T.Check(WidebandIdentity.Parse(zero,nonce) is null,"no port");
        foreach(string bad in new[]{"","02:00:00:00:00","02-00-00-00-00-01","02:00:00:00:00:0G","02:00:00:00:00:011"})T.Reject(()=>WidebandIdentity.Check(bad),"identity "+bad);
    }
    public static int FreePort(){using var s=new Socket(AddressFamily.InterNetwork,SocketType.Dgram,ProtocolType.Udp);s.Bind(new IPEndPoint(IPAddress.Loopback,0));return((IPEndPoint)s.LocalEndPoint!).Port;}
}
