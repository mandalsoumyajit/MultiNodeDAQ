using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using MultiNodeDAQ.Protocol;
namespace MultiNodeDAQ.Acquisition;

/// <summary>A node that has answered. Heard is a time of the steady PC clock in seconds.</summary>
public sealed record WidebandAnswer(WidebandIdentity Node,string Host,double Heard);

/// <summary>Asks the networks of this PC which wideband nodes are there, as long as somebody wants to know.
/// The nodes only answer, and only to the port that asked, so that no rule of the firewall is needed.</summary>
/// <param name="onlyLocal">For tests: asks only this PC, at this port.</param>
public sealed class WidebandFinder(int? onlyLocal=null) : IAsyncDisposable
{
    /// <summary>A node is on the network if it has answered within this time, which covers three rounds.</summary>
    public const double Fresh=16;
    private const double Round=1.5,Often=5,Seldom=30,Kept=90;
    private const int Most=10_000; // against a flood of forged answers
    /// <summary>For tests: asks only this PC, at this port.</summary>
    public static int? OnlyLocal {get;set;}
    private readonly int? local=onlyLocal??OnlyLocal;
    private readonly object gate=new();
    private readonly Dictionary<(string Id,string Host,int Port),WidebandAnswer> found=[];
    private readonly CancellationTokenSource stop=new();
    private IPAddress[] direct=[];
    private double often=double.NegativeInfinity,seldom=double.NegativeInfinity;
    private Task? run;
    public static double Now=>Stopwatch.GetTimestamp()/(double)Stopwatch.Frequency;
    /// <summary>Asks for so many seconds from now on, every 5 s, or every 30 s for nodes that have been away for long.</summary>
    public void Want(double seconds,bool rarely=false)
    {
        lock(gate){if(rarely)seldom=Math.Max(seldom,Now+seconds);else often=Math.Max(often,Now+seconds);if(!stop.IsCancellationRequested)run??=Task.Run(Run);}
    }
    /// <summary>Addresses that are also asked one by one, because broadcasts do not reach every network.</summary>
    public void Ask(IEnumerable<IPAddress> addresses){lock(gate)direct=addresses.Where(a=>a.AddressFamily==AddressFamily.InterNetwork).Distinct().Take(Most).ToArray();}
    /// <summary>All answers of the last minute and a half. A node that has changed its address is in it twice.</summary>
    public WidebandAnswer[] Found{get{lock(gate){double now=Now;foreach(var k in found.Where(f=>now-f.Value.Heard>Kept).Select(f=>f.Key).ToArray())found.Remove(k);return found.Values.ToArray();}}}
    private async Task Run()
    {
        double last=double.NegativeInfinity;
        try
        {
            while(true)
            {
                double now=Now;bool due;IPAddress[] also;lock(gate){due=now<often && now-last>=Often || now<seldom && now-last>=Seldom;also=direct;}
                if(due){last=now;await AskAll(also);}else await Task.Delay(100,stop.Token);
            }
        }
        catch(OperationCanceledException){}
    }
    /// <summary>Own address and broadcast address of each network. The networks may change at any time.</summary>
    private static List<(IPAddress Own,IPAddress To)> Networks()
    {
        var list=new List<(IPAddress,IPAddress)>();
        try
        {
            foreach(var n in NetworkInterface.GetAllNetworkInterfaces().Where(n=>n.OperationalStatus==OperationalStatus.Up))foreach(var a in n.GetIPProperties().UnicastAddresses.Where(a=>a.Address.AddressFamily==AddressFamily.InterNetwork))
            {
                if(IPAddress.IsLoopback(a.Address)){list.Add((a.Address,a.Address));continue;}
                byte[] ip=a.Address.GetAddressBytes(),mask=a.IPv4Mask.GetAddressBytes();if(a.PrefixLength is >0 and <31)list.Add((a.Address,new(ip.Select((b,i)=>(byte)(b|~mask[i])).ToArray())));
            }
        }
        catch(NetworkInformationException){}
        return list;
    }
    private async Task AskAll(IPAddress[] also)
    {
        int port=local??WidebandIdentity.AskedPort;byte[] nonce=RandomNumberGenerator.GetBytes(WidebandIdentity.NonceSize);var open=new List<(Socket Socket,byte[] Question,IPAddress[] To)>();
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(stop.Token);limit.CancelAfter(TimeSpan.FromSeconds(Round));
        void Open(IPAddress own,IPAddress[] to,bool one)
        {
            var s=new Socket(AddressFamily.InterNetwork,SocketType.Dgram,ProtocolType.Udp);
            try{s.EnableBroadcast=true;s.ReceiveBufferSize=1<<20;s.Bind(new IPEndPoint(own,0));open.Add((s,WidebandIdentity.Question(nonce,one),to));}catch(SocketException){s.Dispose();}
        }
        try
        {
            if(local is not null)Open(IPAddress.Loopback,[IPAddress.Loopback],false);
            else{foreach(var (own,to) in Networks())Open(own,[to],false);if(also.Length>0)Open(IPAddress.Any,also,true);}
            var answers=open.Select(o=>Listen(o.Socket,nonce,limit.Token)).ToArray();
            for(int i=0;i<2;i++) // the radio does not repeat a broadcast that got lost
            {
                foreach(var (s,question,to) in open)foreach(var a in to)try{s.SendTo(question,new IPEndPoint(a,port));}catch(SocketException){} // for example a network that has just gone
                await Task.WhenAny(Task.Delay(500,limit.Token));
            }
            await Task.WhenAll(answers);stop.Token.ThrowIfCancellationRequested();
        }
        finally{foreach(var o in open)o.Socket.Dispose();}
    }
    private async Task Listen(Socket s,byte[] nonce,CancellationToken token)
    {
        byte[] b=new byte[WidebandIdentity.AnswerSize+1];
        while(true)
        {
            try
            {
                var r=await s.ReceiveFromAsync(b,SocketFlags.None,new IPEndPoint(IPAddress.Any,0),token);
                if(WidebandIdentity.Parse(b.AsSpan(0,r.ReceivedBytes),nonce) is not {} node)continue;string host=((IPEndPoint)r.RemoteEndPoint).Address.ToString();var key=(node.Id,host,node.Port);
                lock(gate)if(found.Count<Most || found.ContainsKey(key))found[key]=new(node,host,Now);
            }
            catch(OperationCanceledException){return;}
            catch(SocketException e) when(e.SocketErrorCode is SocketError.ConnectionReset or SocketError.MessageSize){} // no node at an address, or something else on this port
            catch(SocketException){return;}
        }
    }
    public async ValueTask DisposeAsync(){Task? r;lock(gate){stop.Cancel();r=run;}if(r is not null)await r;}
}
