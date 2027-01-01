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

/// <summary>New nodes appear by themselves, are added with their token files only, and keep their name at another address.</summary>
static class FoundWindowTests
{
    public static void Run(string root,Action<bool,string> check)
    {
        string settings=Path.Combine(root,"found-settings"),secret=new('f',64),first=Path.Combine(root,"first-token.txt"),second=Path.Combine(root,"second-token.txt"),other=new('y',32);Directory.CreateDirectory(settings);File.WriteAllText(first,WidebandSimulator.TestToken);File.WriteAllText(second,other);
        var signal=new WidebandSignal("quiet");WidebandSimulator Make(int i,string? token=null)=>new(new("quiet"),token:token??WidebandSimulator.TestToken,signal:signal){Id=$"02:00:00:00:00:{i:X2}"};
        var sims=new List<WidebandSimulator>{Make(1),Make(2,other)};foreach(var s in sims)s.Start();var beacon=WidebandBeacon.Start("127.0.0.1",sims,WidebandFinder.OnlyLocal!.Value)??throw new Exception("port in use");
        var receiver=new Receiver(new(Port:0));receiver.Start();var service=new LocalApi(receiver,secret,0,()=>receiver.Recording.Snapshot());service.Start();
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());Environment.SetEnvironmentVariable("MULTINODEDAQ_IPC_TOKEN",secret);Environment.SetEnvironmentVariable("MULTINODEDAQ_IPC_PORT",service.Port.ToString());
        var window=new MainWindow(Path.Combine(settings,"aliases.json"));var tab=(WidebandTab)window.FindName("Wideband");((TabControl)window.FindName("Workspace")).SelectedIndex=2;var list=(WidebandOverview)tab.FindName("Overview");var bar=(FrameworkElement)tab.FindName("FoundBar");string Text()=>((TextBlock)tab.FindName("FoundText")).Text;string Link()=>((TextBlock)tab.FindName("Link")).Text;
        void Until(Func<bool> done,string what){var t=Stopwatch.StartNew();while(!done()){if(t.Elapsed.TotalSeconds>25)throw new Exception($"{what}: {bar.Visibility} {Text()} | {Link()}");WidebandTabTests.Pump(tab.Poll());WidebandTabTests.Pump(Task.Delay(100));}check(true,what);}
        List<WidebandProfile> Saved()=>JsonSerializer.Deserialize<List<WidebandProfile>>(File.ReadAllText(Path.Combine(settings,"wideband.json")))!;
        void Draw(FrameworkElement content,string name,double w,double h)
        {
            content.Measure(new Size(w,h));content.Arrange(new Rect(0,0,w,h));content.UpdateLayout();WidebandTabTests.Pump(Task.Delay(50));content.UpdateLayout();int height=(int)(double.IsInfinity(h)?content.DesiredSize.Height:h);var b=new RenderTargetBitmap((int)w,height,96,96,PixelFormats.Pbgra32);var back=new DrawingVisual();using(var dc=back.RenderOpen())dc.DrawRectangle(WidebandPlot.Frozen("#F3F5F8"),null,new Rect(0,0,w,height));
            b.Render(back);b.Render(content);using var f=File.Create(Path.Combine(root,name+".png"));var e=new PngBitmapEncoder();e.Frames.Add(BitmapFrame.Create(b));e.Save(f);
        }
        var client=new ApiClient(service.Port,secret);var content=(FrameworkElement)window.Content;window.Content=null;
        Until(()=>bar.Visibility==Visibility.Visible && Text().StartsWith("2 new nodes"),"new nodes appear without an address");

        // The program finds out which token belongs to which node
        WidebandFoundNode[] Find(params string[] files){var t=tab.FindAsync(files);WidebandTabTests.Pump(t);return t.Result;}
        var dialog=new WidebandFoundDialog(tab.FindAsync,tab.FreeNames,Find());check(dialog.Rows.Count==2 && dialog.Chosen.Count==0 && dialog.Rows.All(r=>r.Token=="missing"),"no token yet");WidebandTabTests.Pump(dialog.UseAsync([second]));check(dialog.Chosen.Count==1 && dialog.Chosen[0].Node.Id.EndsWith("02"),"one token fits one node");
        WidebandTabTests.Pump(dialog.UseAsync([first]));check(dialog.Chosen.Select(c=>c.Name).SequenceEqual(["Node 1","Node 2"]) && dialog.Chosen[0].Node.TokenFile==first && dialog.Chosen[1].Node.TokenFile==second,"both tokens found");dialog.Rows[1].Name="North ";
        var inside=(FrameworkElement)dialog.Content;dialog.Content=null;var chosen=dialog.Chosen;Draw(inside,"wideband-found-dialog",724,300);
        WidebandTabTests.Pump(tab.AddAsync(chosen));Until(()=>list.Rows.Count==2 && list.Rows.All(r=>r.State=="Standby") && bar.Visibility==Visibility.Collapsed,"both connected, and not new any more");
        check(Saved().Select(p=>(p.Name,p.Id)).SequenceEqual([("Node 1",sims[0].Id),("North",sims[1].Id)]) && !File.ReadAllText(Path.Combine(settings,"wideband.json")).Contains(other) && Saved().All(p=>p.TokenFile.StartsWith(settings)),"saved with their identity, without the tokens");

        // Another address
        var old=sims[1];lock(sims)sims.RemoveAt(1);Task.Run(async()=>await old.DisposeAsync()).GetAwaiter().GetResult();var moved=Make(2,other);moved.Start();lock(sims)sims.Add(moved);
        Until(()=>list.Rows.All(r=>r.State=="Standby") && Saved()[1].Port==moved.Port,"the node keeps its name at a new address, also in the settings");check(Saved()[1].Name=="North" && bar.Visibility==Visibility.Collapsed,"and is no new node");

        // A third one comes later, its token is already known. It can also be hidden.
        var third=Make(3);third.Start();lock(sims)sims.Add(third);Until(()=>bar.Visibility==Visibility.Visible && Text().Contains(third.Id),"a node that comes later");Draw(content,"wideband-found",1180,560);check(Find().Single().TokenFile is not null,"its token is known from another node");
        bool twice=false;try{WidebandTabTests.Pump(tab.AddAsync([("north",Find().Single())]));}catch(ContractException){twice=true;}check(twice && Saved().Count==2,"a name can be used once only");
        ((Button)((Panel)((Border)bar).Child).Children[2]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));for(int i=0;i<25;i++){WidebandTabTests.Pump(tab.Poll());WidebandTabTests.Pump(Task.Delay(100));}check(bar.Visibility==Visibility.Collapsed,"hidden");

        // Another address typed by hand: the identity is unknown again until the connection, and the node is the one that answers there
        check(Saved()[0].Id==sims[0].Id,"identity before");tab.SaveNode("Node 1","127.0.0.1",third.Port,first,60,"Node 1");check(Saved()[0].Id is null,"typed address");WidebandTabTests.Pump(client.Call("wideband_disconnect",new{name="Node 1"}));WidebandTabTests.Pump(tab.Poll());
        ((Button)list.FindName("ConnectMany")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Until(()=>Saved()[0].Id==third.Id,"identity of the node at the typed address");
        SynchronizationContext.SetSynchronizationContext(null);Task.Run(async()=>{await service.DisposeAsync();await receiver.DisposeAsync();await beacon.DisposeAsync();await Task.WhenAll(sims.Select(s=>s.DisposeAsync().AsTask()));}).GetAwaiter().GetResult();
    }
}
