using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MultiNodeDAQ.Acquisition;
using MultiNodeDAQ.Desktop;
using MultiNodeDAQ.Protocol;
using MultiNodeDAQ.Simulator;

/// <summary>The list of sources and the map, while a simulated source passes nine nodes.</summary>
static class SourceWindowTests
{
    public static void Run(string root,Action<bool,string> check)
    {
        string settings=Path.Combine(root,"source-settings"),secret=new('s',64),token=Path.Combine(root,"source-token.txt");Directory.CreateDirectory(settings);File.WriteAllText(token,WidebandSimulator.TestToken);
        double At(int i,bool x)=>((x?i%3:i/3)-1)*30;var flight=new WidebandFlight(t=>(-65+8*t,8+6*Math.Sin(t/4),12),_=>610,To:16);var signal=new WidebandSignal();
        var sims=Enumerable.Range(0,9).Select(i=>new WidebandSimulator(new(Sources:[flight.Heard(At(i,true),At(i,false))],Rssi:-45-i,Seed:i+1),signal:signal)).ToArray();
        var receiver=new Receiver(new(Port:0));receiver.Start();var service=new LocalApi(receiver,secret,0,()=>receiver.Recording.Snapshot());service.Start();
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());Environment.SetEnvironmentVariable("MULTINODEDAQ_IPC_TOKEN",secret);Environment.SetEnvironmentVariable("MULTINODEDAQ_IPC_PORT",service.Port.ToString());
        foreach(var s in sims)s.Start();var clock=Stopwatch.StartNew();
        // The first node has no position yet
        File.WriteAllText(Path.Combine(settings,"wideband.json"),JsonSerializer.Serialize(Enumerable.Range(0,9).Select(i=>new WidebandProfile("Node "+(i+1),"127.0.0.1",sims[i].Port,token,X:i==0?null:At(i,true),Y:i==0?null:At(i,false)))));
        var window=new MainWindow(Path.Combine(settings,"aliases.json"));var tab=(WidebandTab)window.FindName("Wideband");((TabControl)window.FindName("Workspace")).SelectedIndex=2;var list=(WidebandOverview)tab.FindName("Overview");var map=(WidebandMap)list.FindName("Map");var panel=(FrameworkElement)list.FindName("SourcePanel");
        string Link()=>((TextBlock)tab.FindName("Link")).Text;void Until(Func<bool> done,string what){var t=Stopwatch.StartNew();while(!done()){if(t.Elapsed.TotalSeconds>20)throw new Exception(what+": "+Link()+" | "+string.Join(" | ",list.SourceRows));WidebandTabTests.Pump(tab.Poll());WidebandTabTests.Pump(Task.Delay(100));}check(true,what);}
        var content=(FrameworkElement)window.Content;window.Content=null;
        void Draw(string name)
        {
            content.Measure(new Size(1180,870));content.Arrange(new Rect(0,0,1180,870));content.UpdateLayout();var b=new RenderTargetBitmap(1180,870,96,96,PixelFormats.Pbgra32);var back=new DrawingVisual();using(var dc=back.RenderOpen())dc.DrawRectangle(WidebandPlot.Frozen("#F3F5F8"),null,new Rect(0,0,1180,870));
            b.Render(back);b.Render(content);using var f=File.Create(Path.Combine(root,name+".png"));var e=new PngBitmapEncoder();e.Frames.Add(BitmapFrame.Create(b));e.Save(f);
        }
        WidebandTabTests.Pump(tab.Poll());check(panel.Visibility==Visibility.Collapsed,"nothing to show before the connection");
        ((Button)list.FindName("StartMany")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Until(()=>panel.Visibility==Visibility.Visible && map.Nodes.Count==8,"map of the nodes with a position");
        tab.SaveNode("Node 1","127.0.0.1",sims[0].Port,token,60,"Node 1",new(-30,-30));WidebandTabTests.Pump(tab.PlaceAsync("Node 1"));WidebandTabTests.Pump(tab.Poll());check(map.Nodes.Count==9 && File.ReadAllText(Path.Combine(settings,"wideband.json")).Contains("-30"),"new position at once, without another start");
        Until(()=>clock.Elapsed.TotalSeconds>9.5 && map.Sources.Count==1 && map.Sources[0].Current && map.Sources[0].Path.Length>6,"way of the source on the map");
        var row=list.SourceRows.Single();check(row.Current && row.Number==1 && row.Motor=="610" && row.Position.Contains('\u00b1') && row.Nodes.Contains(" dB)") && row.Nodes.StartsWith("Node "),"row of the source: "+row);
        var p=map.Sources[0].Path[^1];var q=flight.At(clock.Elapsed.TotalSeconds-1.3);check(Math.Abs(p.X-q.X)<14 && Math.Abs(p.Y-q.Y)<14,$"place on the map: {p}, really {q}");Draw("wideband-sources");
        Until(()=>list.SourceRows.Count==1 && !list.SourceRows[0].Current,"source gone");check(list.SourceRows[0].Nodes.Split(',').Length>=6 && !map.Sources[0].Current && map.Sources[0].Path.Length>15,"all nodes that heard it, and its way: "+list.SourceRows[0]);Draw("wideband-sources-after");
        var rows=JsonSerializer.Deserialize<JsonElement>("""{"current":[{"source":{"id":7,"began":null,"motor_hz":null,"x_m":null,"y_m":null,"radius_m":null,"evenly_strong":true,"nodes":[{"name":"A","level_db":0,"alarm":true}]},"seconds":3,"all_nodes":["A"],"path":[]}],"ended":[]}""");
        list.ShowSources(rows,JsonSerializer.SerializeToElement(Array.Empty<int>()));check(list.SourceRows.Single().Position.StartsWith("equal") && map.Visibility==Visibility.Collapsed && panel.Visibility==Visibility.Visible,"a distant source, and no map without positions");
        var dialog=new WidebandNodeDialog(new("N","h",1,"t",X:1.5,Y:-2,CorrectionDb:3));check(dialog.Place==new WidebandPlace(1.5,-2,3) && new WidebandNodeDialog(null).Place is null,"position in the dialog");
        SynchronizationContext.SetSynchronizationContext(null);Task.Run(async()=>{await service.DisposeAsync();await receiver.DisposeAsync();await Task.WhenAll(sims.Select(s=>s.DisposeAsync().AsTask()));}).GetAwaiter().GetResult();
    }
}
