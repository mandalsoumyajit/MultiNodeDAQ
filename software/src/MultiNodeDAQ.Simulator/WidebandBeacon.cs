using System.Net;
using System.Net.Sockets;
using MultiNodeDAQ.Protocol;
namespace MultiNodeDAQ.Simulator;

/// <summary>Answers for all simulated nodes of this program when a PC asks who is there. Real nodes have an address each, simulated ones only a port.</summary>
public sealed class WidebandBeacon : IAsyncDisposable
{
    private readonly Socket socket;
    private readonly IReadOnlyCollection<WidebandSimulator> nodes;
    private readonly CancellationTokenSource stop=new();
    private readonly Task run;
    private WidebandBeacon(Socket s,IReadOnlyCollection<WidebandSimulator> all){socket=s;nodes=all;run=Task.Run(Run);}
    public int Port=>((IPEndPoint)socket.LocalEndPoint!).Port;
    /// <param name="nodes">May change later, if the caller locks it while it does so.</param>
    /// <returns>Null if another program uses the port.</returns>
    public static WidebandBeacon? Start(string address,IReadOnlyCollection<WidebandSimulator> nodes,int port=WidebandIdentity.AskedPort)
    {
        var s=new Socket(AddressFamily.InterNetwork,SocketType.Dgram,ProtocolType.Udp);
        try{s.SendBufferSize=1<<20;s.Bind(new IPEndPoint(IPAddress.Parse(address),port));return new(s,nodes);}catch(SocketException){s.Dispose();return null;}
    }
    private async Task Run()
    {
        byte[] b=new byte[256];
        while(true)
        {
            try
            {
                var r=await socket.ReceiveFromAsync(b,SocketFlags.None,new IPEndPoint(IPAddress.Any,0),stop.Token);if(WidebandIdentity.Nonce(b.AsSpan(0,r.ReceivedBytes)) is not {} nonce)continue;
                WidebandSimulator[] all;lock(nodes)all=nodes.ToArray();foreach(var n in all)if(n.Identity(nonce) is {} answer)socket.SendTo(answer,r.RemoteEndPoint);
            }
            catch(OperationCanceledException){return;}
            catch(SocketException){} // the program that asked has gone
        }
    }
    public async ValueTask DisposeAsync(){stop.Cancel();await run;socket.Dispose();}
}
