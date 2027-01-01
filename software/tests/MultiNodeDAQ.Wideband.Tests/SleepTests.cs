using System.Diagnostics;
using System.Net;
using System.Text.Json;
using MultiNodeDAQ.Acquisition;
using MultiNodeDAQ.Protocol;
using MultiNodeDAQ.Simulator;

/// <summary>Deep sleep: nodes that are not on the network for most of the time, and are neither lost nor woken by accident.</summary>
static class SleepTests
{
    private static string Id(int i)=>$"02:00:00:00:02:{i:X2}";
    public static async Task Run()
    {
        foreach(int bad in new[]{9,86_401,-1})T.Reject(()=>new WidebandRequest(WidebandMode.Standby,SleepSeconds:bad).Check(),"sleep "+bad);T.Reject(()=>new WidebandRequest(WidebandMode.Samples,SleepSeconds:60).Check(),"sleep while measuring");
        byte[] order=WidebandWire.SleepOrder(600,StreamTests.Token);T.Check(order.Length==44 && Convert.ToHexString(order.AsSpan(0,12))=="4158534C0000025800000000","order");T.Reject(()=>WidebandWire.ParseSleepAnswer(new byte[16]),"wrong answer");
        T.Check(!WidebandNode.Overdue(1000,900,10) && WidebandNode.Overdue(1001,900,10) && !WidebandNode.Overdue(1500,900,3600) && WidebandNode.Overdue(1600,900,3600),"when a check-in is overdue");

        var quiet=new WidebandSignal("quiet");WidebandSimulator Node(int i,double awake=8)=>new(new("quiet",CheckInSeconds:awake),signal:quiet){Id=Id(i)};
        string file=Path.GetFullPath(".artifacts/wideband/sleep-"+Guid.NewGuid().ToString("N")[..8]+".txt");Directory.CreateDirectory(Path.GetDirectoryName(file)!);File.WriteAllText(file,WidebandSimulator.TestToken);
        // The tests for the identity use the other port at the same time.
        int port=IdentityTests.FreePort();var all=new List<WidebandSimulator>{Node(1),Node(2),Node(3),Node(4,0)};foreach(var s in all)s.Start();
        await using var beacon=WidebandBeacon.Start("127.0.0.1",all,port)??throw new Exception("port in use");await using var hub=new WidebandHub(new(),port);
        Task Ask(int i,string mode,int sleep=0){WidebandSimulator s;lock(all)s=all.Single(x=>x.Id==Id(i));return hub.Call("wideband_connect",JsonSerializer.SerializeToElement(new{name="n"+i,host="127.0.0.1",port=s.Port,token_file=file,mode,sleep_seconds=sleep}));}
        JsonElement Row(int i)=>JsonSerializer.SerializeToElement(hub.Overview()).GetProperty("nodes").EnumerateArray().Single(n=>n.GetProperty("name").GetString()=="n"+i);string Status(int i)=>Row(i).GetProperty("status").GetString()!;JsonElement Sleep(int i)=>Row(i).GetProperty("sleep");int CheckIns(int i)=>Sleep(i).GetProperty("check_ins").GetInt32();
        uint Links(int k)=>JsonSerializer.SerializeToElement(all[k].Snapshot()).GetProperty("links").GetUInt32();
        async Task Until(Func<bool> done,double seconds,string what){var t=Stopwatch.StartNew();while(!done()){if(t.Elapsed.TotalSeconds>seconds)throw new Exception($"not within {seconds} s: {what}. "+JsonSerializer.Serialize(hub.Overview()));await Task.Delay(50);}T.Check(true,what);}

        await Task.WhenAll(Ask(1,"DetectorLines"),Ask(2,"Standby"),Ask(4,"Standby"));await Until(()=>Status(1)=="streaming" && Status(2)=="standby" && Status(4)=="standby",5,"connected");
        // n1 out of a running stream, n3 without a connection before
        await Task.WhenAll(Ask(1,"Standby",10),Ask(2,"Standby",10),Ask(3,"Standby",10),Ask(4,"Standby",10));await Until(()=>new[]{1,2,3}.All(i=>Status(i)=="asleep"),6,"asleep");
        T.Check(!Row(1).GetProperty("connected").GetBoolean() && Row(1).GetProperty("problem").GetString()=="" && !Sleep(1).GetProperty("overdue").GetBoolean() && Sleep(1).GetProperty("next_check_in").GetDateTimeOffset()>DateTimeOffset.UtcNow.AddSeconds(3),"a sleeping node is not lost");
        await Until(()=>Status(4)=="stopped" && Row(4).GetProperty("problem").GetString()!.Contains("no deep sleep"),6,"older firmware");await Ask(4,"DetectorLines");await Until(()=>Status(4)=="streaming",5,"and it still works");

        // n2 gets a new battery. The service takes it back into standby by itself.
        all[1].Reset();await Until(()=>Status(2)=="standby" && Sleep(2).ValueKind==JsonValueKind.Null,20,"awake after a reset");

        // n1 and n3 check in several times, and the service leaves them alone. A new position does not wake them either.
        uint before=Links(0);await Until(()=>CheckIns(1)==1 && CheckIns(3)==1,25,"first check-in, also of a node that was never connected");T.Check(Row(3).GetProperty("id").GetString()==Id(3),"identity learned at the check-in");
        await hub.Call("wideband_connect",JsonSerializer.SerializeToElement(new{name="n1",host="127.0.0.1",port=all[0].Port,mode="Standby",sleep_seconds=10,x_m=5,y_m=6}));
        await Until(()=>CheckIns(1)==2,25,"second check-in");T.Check(Status(1)=="asleep" && Links(0)==before,"not woken by accident");

        // Start waits for the check-in. Sleep again before it comes changes nothing.
        await Until(()=>JsonSerializer.SerializeToElement(all[0].Snapshot()).GetProperty("deep_sleep").GetBoolean(),12,"asleep again");
        await Ask(1,"DetectorLines");await Until(()=>Status(1)=="waiting" && Row(1).GetProperty("problem").GetString()!.Contains("check-in") && !Sleep(1).GetProperty("wanted").GetBoolean(),3,"start waits");
        await Ask(1,"Standby",10);await Until(()=>Status(1)=="asleep" && CheckIns(1)==2,3,"taken back");await Ask(1,"DetectorLines");
        // n3 comes back at another address, awake
        var old=all[2];lock(all)all.RemoveAt(2);await old.DisposeAsync();var moved=Node(3);moved.Start();lock(all)all.Add(moved);
        await Until(()=>Status(1)=="streaming" && Sleep(1).ValueKind==JsonValueKind.Null,20,"started at the check-in");await Until(()=>JsonSerializer.SerializeToElement(hub.Snapshot("n1")).GetProperty("nodes")[0].GetProperty("node").GetProperty("reports").GetInt64()>3,10,"with reports");
        var node=JsonSerializer.SerializeToElement(hub.Snapshot("n1")).GetProperty("nodes")[0].GetProperty("node");T.Check(node.GetProperty("gaps").GetInt64()==0 && node.GetProperty("lost_connections").GetInt64()==0 && node.GetProperty("missing_reports").GetInt64()==0,"no gap and no loss counted");
        await Until(()=>Status(3)=="standby" && Row(3).GetProperty("port").GetInt32()==moved.Port,30,"found awake at another address");
        await Task.WhenAll(all.Select(s=>s.DisposeAsync().AsTask()));File.Delete(file);
    }
}
