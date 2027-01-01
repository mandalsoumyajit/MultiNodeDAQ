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
using MultiNodeDAQ.Simulator;

/// <summary>Deep sleep from the window: a sleeping node does not look lost, and Start waits for its check-in.</summary>
static class SleepWindowTests
{
    public static void Run(string root,Action<bool,string> check)
    {
        string settings=Path.Combine(root,"sleep-settings"),secret=new('s',64),token=Path.Combine(root,"sleep-token.txt");Directory.CreateDirectory(settings);File.WriteAllText(token,WidebandSimulator.TestToken);
        var signal=new WidebandSignal();var sims=Enumerable.Range(1,2).Select(i=>new WidebandSimulator(new(AlarmFrom:double.PositiveInfinity,CheckInSeconds:8),signal:signal){Id=$"02:00:00:00:03:{i:X2}"}).ToList();foreach(var s in sims)s.Start();
        var beacon=WidebandBeacon.Start("127.0.0.1",sims,WidebandFinder.OnlyLocal!.Value)??throw new Exception("port in use");var receiver=new Receiver(new(Port:0));receiver.Start();var service=new LocalApi(receiver,secret,0,()=>receiver.Recording.Snapshot());service.Start();
        File.WriteAllText(Path.Combine(settings,"wideband.json"),JsonSerializer.Serialize(sims.Select((s,i)=>new WidebandProfile("Node "+(i+1),"127.0.0.1",s.Port,token,X:20*i,Y:0))));
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());Environment.SetEnvironmentVariable("MULTINODEDAQ_IPC_TOKEN",secret);Environment.SetEnvironmentVariable("MULTINODEDAQ_IPC_PORT",service.Port.ToString());
        var window=new MainWindow(Path.Combine(settings,"aliases.json"));var tab=(WidebandTab)window.FindName("Wideband");((TabControl)window.FindName("Workspace")).SelectedIndex=2;var list=(WidebandOverview)tab.FindName("Overview");
        Button B(string n)=>(Button)(list.FindName(n)??tab.FindName(n));void Click(string n)=>B(n).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));string Text(string n)=>((TextBlock)tab.FindName(n)).Text;
        void Until(Func<bool> done,string what,double seconds=15){var t=Stopwatch.StartNew();while(!done()){if(t.Elapsed.TotalSeconds>seconds)throw new Exception($"{what}: {Text("Link")} | {string.Join(" | ",list.Rows.Select(r=>r.State))} | {Text("AlarmText")}");WidebandTabTests.Pump(tab.Poll());WidebandTabTests.Pump(Task.Delay(100));}check(true,what);}
        string[] Menu(string button){Click(button);var m=B(button).ContextMenu!;m.IsOpen=false;return m.Items.Cast<MenuItem>().Select(i=>(string)i.Header).ToArray();}
        var content=(FrameworkElement)window.Content;window.Content=null;
        void Draw(string name)
        {
            content.Measure(new Size(1180,560));content.Arrange(new Rect(0,0,1180,560));content.UpdateLayout();var b=new RenderTargetBitmap(1180,560,96,96,PixelFormats.Pbgra32);var back=new DrawingVisual();using(var dc=back.RenderOpen())dc.DrawRectangle(WidebandPlot.Frozen("#F3F5F8"),null,new Rect(0,0,1180,560));
            b.Render(back);b.Render(content);using var f=File.Create(Path.Combine(root,name+".png"));var e=new PngBitmapEncoder();e.Frames.Add(BitmapFrame.Create(b));e.Save(f);
        }
        WidebandTabTests.Pump(tab.Poll());check(!B("SleepMany").IsEnabled && B("WakeMany").Visibility==Visibility.Collapsed,"no sleep without a connection");
        Click("ConnectMany");Until(()=>list.Rows.All(r=>r.State=="Standby"),"both in standby");check(B("SleepMany").IsEnabled && Menu("SleepMany") is ["Sleep, and check in every","1 minute",..,"6 hours"],"choice of the interval");

        // Both by the menu
        ((MenuItem)B("SleepMany").ContextMenu!.Items[2]!).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));Until(()=>list.Rows.All(r=>r.State.StartsWith("Asleep, next check-in about ")),"both asleep for 5 minutes");
        check(list.Rows.All(r=>!r.IsTrouble && r.Signal=="") && Text("AlarmText")=="ASLEEP" && Text("Link").Contains("2 asleep") && !Text("Link").Contains("without a connection"),"not lost: "+Text("Link"));
        check(B("WakeMany").IsVisible || B("WakeMany").Visibility==Visibility.Visible,"wake offered");check((string)B("WakeMany").Content=="Wake all" && !B("SleepMany").IsEnabled && !B("StopMany").IsEnabled && B("StartMany").IsEnabled,"buttons for sleeping nodes");Draw("wideband-sleep-list");
        // As after a new battery
        foreach(var s in sims)s.Reset();Click("WakeMany");Until(()=>list.Rows.All(r=>r.State=="Standby"),"awake again",25);

        list.Opened("Node 1");WidebandTabTests.Pump(tab.Poll());Until(()=>B("SleepButton").IsEnabled && (string)B("SleepButton").Content=="Sleep…","button of one node");check(Menu("SleepButton").Length==6,"the same choice");
        WidebandTabTests.Pump(tab.SleepAsync(10));Until(()=>Text("Link").StartsWith("Asleep, next check-in about ") && Text("Link").Contains("every 10 s") && Text("AlarmText")=="ASLEEP","one node asleep");
        check((string)B("SleepButton").Content=="Wake" && B("StartButton").IsEnabled && !B("StopButton").IsEnabled && Text("AlarmText")=="ASLEEP" && ((WidebandPlot)tab.FindName("Wave")).Data!.Empty!.Contains("until Start"),"buttons while asleep");
        WidebandTabTests.Pump(tab.PlaceAsync("Node 1"));check(Text("Link").StartsWith("Asleep"),"a new position does not wake it");
        Until(()=>Text("Link").Contains("1 check-in so far"),"check-in shown",25);Draw("wideband-sleep");
        Until(()=>JsonSerializer.SerializeToElement(sims[0].Snapshot()).GetProperty("deep_sleep").GetBoolean(),"asleep again",12);Click("StartButton");Until(()=>Text("Link").StartsWith("Starts at the check-in, about "),"start waits",5);check((string)B("SleepButton").Content=="Sleep…" && Text("AlarmText")=="ASLEEP","and it is still asleep: "+Text("AlarmText"));
        Until(()=>Text("Link").Contains("no gaps") && Text("AlarmText")=="No alarm" && B("StopButton").IsEnabled,"started at the check-in",20);
        SynchronizationContext.SetSynchronizationContext(null);Task.Run(async()=>{await service.DisposeAsync();await receiver.DisposeAsync();await beacon.DisposeAsync();await Task.WhenAll(sims.Select(s=>s.DisposeAsync().AsTask()));}).GetAwaiter().GetResult();
    }
}
