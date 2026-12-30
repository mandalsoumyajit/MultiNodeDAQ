using System.Diagnostics;
using MultiNodeDAQ.Acquisition;
using MultiNodeDAQ.Protocol;
using MultiNodeDAQ.Simulator;

/// <summary>Every state of a connection must end promptly.</summary>
static class StopTests
{
    public static async Task Run()
    {
        async Task Ends(string what,Func<Task> prepare,Func<ValueTask> dispose){await prepare();var t=Stopwatch.StartNew();var d=dispose().AsTask();if(await Task.WhenAny(d,Task.Delay(4000))!=d)throw new Exception(what+": does not end");await d;T.Check(true,what);Console.WriteLine($"  Ends after {t.Elapsed.TotalSeconds:F2} s: {what}");}
        var sim=new WidebandSimulator(new());sim.Start();
        var hub=new WidebandHub(new LiveHub());await hub.ConnectAsync(new("a","127.0.0.1",StreamTests.Token,new(),sim.Port));await Task.Delay(700);
        await Ends("simulated node with a client",()=>Task.CompletedTask,sim.DisposeAsync);
        await Ends("node that reconnects",()=>Task.Delay(900),hub.DisposeAsync);
        var receiver=new Receiver(new(Port:0));receiver.Start();var api=new LocalApi(receiver,new string('x',64),0);api.Start();
        await Ends("service",()=>ServiceTests.Call(api.Port,new string('x',64),"wideband_status",new{}),api.DisposeAsync);await Ends("receiver",()=>Task.CompletedTask,receiver.DisposeAsync);
    }
}
