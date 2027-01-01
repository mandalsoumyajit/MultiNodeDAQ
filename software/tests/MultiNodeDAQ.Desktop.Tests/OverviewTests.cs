using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MultiNodeDAQ.Acquisition;
using MultiNodeDAQ.Desktop;
using MultiNodeDAQ.Protocol;
using MultiNodeDAQ.Simulator;

/// <summary>The list of all nodes, with 40 simulated ones, one that does not answer, and the real service interface.</summary>
static class OverviewTests
{
    private const int Count=40;
    public static void Run(string root,Action<bool,string> check)
    {
        string settings=Path.Combine(root,"overview-settings"),secret=new('o',64),token=Path.Combine(root,"overview-token.txt");Directory.CreateDirectory(settings);File.WriteAllText(token,WidebandSimulator.TestToken);
        var signal=new WidebandSignal();var sims=Enumerable.Range(0,Count).Select(i=>new WidebandSimulator(new(AlarmFrom:i is 6 or 21?1:double.PositiveInfinity,AlarmTo:i==21?4:double.PositiveInfinity,Rssi:i==11?-80:-45-i%9),signal:signal)).ToArray();foreach(var s in sims)s.Start();
        var receiver=new Receiver(new(Port:0));receiver.Start();var service=new LocalApi(receiver,secret,0,()=>receiver.Recording.Snapshot());service.Start();
        File.WriteAllText(Path.Combine(settings,"wideband.json"),JsonSerializer.Serialize(Enumerable.Range(0,Count+1).Select(i=>new WidebandProfile("Node "+(i+1),"127.0.0.1",i<Count?sims[i].Port:1,token))));
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());Environment.SetEnvironmentVariable("MULTINODEDAQ_IPC_TOKEN",secret);Environment.SetEnvironmentVariable("MULTINODEDAQ_IPC_PORT",service.Port.ToString());
        var window=new MainWindow(Path.Combine(settings,"aliases.json"));var tab=(WidebandTab)window.FindName("Wideband");((TabControl)window.FindName("Workspace")).SelectedIndex=2;var list=(WidebandOverview)tab.FindName("Overview");var grid=(DataGrid)list.FindName("Grid");
        Button B(string n)=>(Button)(list.FindName(n)??tab.FindName(n));void Click(string n)=>B(n).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));string Text(string n)=>((TextBlock)(list.FindName(n)??tab.FindName(n))).Text;WidebandRow Row(int i)=>list.Rows.Single(r=>r.Name=="Node "+i);
        void Until(Func<bool> done,string what){var t=Stopwatch.StartNew();while(!done()){if(t.Elapsed.TotalSeconds>15)throw new Exception(what+": "+Text("Link"));WidebandTabTests.Pump(tab.Poll());WidebandTabTests.Pump(Task.Delay(100));}check(true,what);}
        var content=(FrameworkElement)window.Content;window.Content=null;
        double Draw(string? name)
        {
            var t=Stopwatch.StartNew();content.Measure(new Size(1180,870));content.Arrange(new Rect(0,0,1180,870));content.UpdateLayout();double ms=t.Elapsed.TotalMilliseconds;if(name is null)return ms;
            var b=new RenderTargetBitmap(1180,870,96,96,PixelFormats.Pbgra32);var back=new DrawingVisual();using(var dc=back.RenderOpen())dc.DrawRectangle(WidebandPlot.Frozen("#F3F5F8"),null,new Rect(0,0,1180,870));b.Render(back);b.Render(content);using var f=File.Create(Path.Combine(root,name+".png"));var e=new PngBitmapEncoder();e.Frames.Add(BitmapFrame.Create(b));e.Save(f);return ms;
        }
        WidebandTabTests.Pump(tab.Poll());check(tab.OverviewShown && list.Rows.Count==Count+1 && Text("AlarmText")=="NO DATA" && B("ConnectMany").IsEnabled && !B("StopMany").IsEnabled,"list of the saved nodes at the start: "+Text("Link"));
        check(list.Rows.Select(r=>r.Name).SequenceEqual(Enumerable.Range(1,Count+1).Select(i=>"Node "+i)),"order by number");
        Click("ConnectMany");Until(()=>list.Rows.Count(r=>r.State=="Standby")==Count && list.Rows[0].Name=="Node 41","all in standby, the one that does not answer comes first");
        check(Text("AlarmText")=="STANDBY" && list.Rows[0].IsTrouble && Text("Link").Contains("40 in standby") && Text("Link").Contains("1 without a connection"),"summary in standby: "+Text("Link"));check(Row(12).IsWeak && list.Rows.Count(r=>r.IsWeak)==1 && Text("Link").Contains("1 with a weak signal"),"weak signal marked: "+Row(12).Signal);
        grid.SelectedItems.Add(Row(2));grid.SelectedItems.Add(Row(7));check((string)B("StartMany").Content=="Start 2 selected" && Text("Cost").Contains("2 nodes"),"buttons for the selected ones: "+Text("Cost"));
        var client=new ApiClient(service.Port,secret);string recording=Path.Combine(root,"overview-recording");WidebandTabTests.Pump(client.Call("wideband_start_recording",new{directory=recording}));
        Click("StartMany");Until(()=>Row(7).IsAlarm && Row(2).Alarm=="no","only the selected ones run");
        check(DateTime.TryParseExact(Row(7).Alarm,"'ALARM 'HH:mm:ss.f",System.Globalization.CultureInfo.InvariantCulture,System.Globalization.DateTimeStyles.None,out var began) && Math.Abs((DateTime.Now-began).TotalSeconds)<10,"begin of the alarm: "+Row(7).Alarm);check(list.Rows.Count(r=>r.State=="Standby")==Count-2 && list.Rows[0].Name=="Node 7" && Text("AlarmText")=="ALARM Node 7","alarm comes first: "+Text("AlarmText"));
        check(grid.SelectedItems.Count==2 && grid.SelectedItems.Contains(Row(7)),"selection stays when the order changes");Click("ClearSelection");check((string)B("StartMany").Content=="Start all","selection cleared");
        var mode=(ComboBox)list.FindName("ManyMode");mode.SelectedIndex=0;check(Text("Cost").Contains("One Wi-Fi channel"),"note about the data rate: "+Text("Cost"));mode.SelectedIndex=5;
        Click("StartMany");Until(()=>list.Rows.Count(r=>r.Alarm!="")==Count && Row(22).IsAlarm,"all run");check(Text("AlarmText").StartsWith("ALARM Node") && Text("AlarmText").Contains("Node 22"),"both alarms named: "+Text("AlarmText"));WidebandTabTests.Pump(Task.Delay(800));WidebandTabTests.Pump(tab.Poll());Draw("wideband-overview");
        Until(()=>Row(22).Alarm.StartsWith("last "),"alarm over, its time stays");check(list.Rows.Take(2).Any(r=>r.Name=="Node 22"),"it stays at the top for a while");
        // The limit for each channel: one alarm, so one node sends its bands as long as they fit
        var share=(CheckBox)list.FindName("Share");var limit=(TextBox)list.FindName("Limit");void Set(object o)=>((UIElement)o).RaiseEvent(new RoutedEventArgs(o==share?Button.ClickEvent:Keyboard.LostKeyboardFocusEvent));
        check(share.IsChecked==false && limit.Text=="20" && Text("Channels").StartsWith("Channel 11: ") && !Text("Channels").Contains("bands"),"nothing is added at first: "+Text("Channels"));
        share.IsChecked=true;Set(share);Until(()=>Row(7).State.EndsWith("+ bands now") && Row(7).Rate.EndsWith("Mbit/s") && Text("Channels").EndsWith("bands from Node 7"),"bands of the node with the alarm");check(list.Rows.Count(r=>r.State.Contains("bands now"))==1 && Text("Link").Contains("40 detecting"),"only of this one: "+Text("Link"));Draw("wideband-overview-bands");
        list.Opened("Node 7");Until(()=>Text("Link").Contains("with bands because of the alarm") && ((WidebandPlot)tab.FindName("Motor")).Data is {Series.Length:>0},"shown at the node too");Click("OverviewButton");WidebandTabTests.Pump(tab.Poll());
        limit.Text="nonsense";Limit();check(limit.Text=="20","a wrong limit is not taken");limit.Text="5";Limit();Until(()=>!Row(7).State.Contains("bands now") && Text("Channels").Contains(" of 5 Mbit/s"),"no bands beyond the limit");check(File.ReadAllText(Path.Combine(settings,"wideband-budget.json")).Contains("\"Mbit\":5") && Row(7).IsAlarm && Row(7).Gaps=="0","limit saved, no gap: "+Row(7).Gaps);
        void Limit()=>limit.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice,0,limit,share){RoutedEvent=Keyboard.LostKeyboardFocusEvent});
        share.IsChecked=false;Set(share);Until(()=>share.IsChecked==false && StatusOf().GetProperty("automatic").GetBoolean()==false,"switched off");JsonElement StatusOf(){var t=client.Call("wideband_overview",new{});WidebandTabTests.Pump(t);return t.Result.GetProperty("budget");}
        WidebandTabTests.Pump(Task.Run(async()=>await sims[2].DisposeAsync()));Until(()=>Row(3).IsTrouble,"lost node marked");check(Row(3).State.StartsWith("Reconnecting") && Row(3).Group<2,"state of the lost node: "+Row(3).State);
        list.Opened("Node 5");WidebandTabTests.Pump(Task.Delay(400));WidebandTabTests.Pump(tab.Poll());check(!tab.OverviewShown && Text("Link").Contains("no gaps") && ((WidebandPlot)tab.FindName("Score")).Data is not null && (string)B("OverviewButton").Content=="All nodes","one node opened: "+Text("Link"));
        Click("OverviewButton");WidebandTabTests.Pump(tab.Poll());check(tab.OverviewShown,"back to the list");
        Click("StopMany");Until(()=>list.Rows.Count(r=>r.State=="Standby")==Count-1,"all stopped");check(Text("AlarmText")=="STANDBY" && !Row(7).IsAlarm,"no alarm in standby");
        Click("DisconnectMany");Until(()=>list.Rows.All(r=>r.State=="Not connected"),"all disconnected");check(File.ReadAllText(Path.Combine(settings,"wideband.json")).Contains("DetectorLines"),"mode saved");
        string copy=Path.Combine(settings,"tokens");tab.SaveNode("Extra","127.0.0.1",9,token,60);WidebandTabTests.Pump(tab.Poll());check(list.Rows.Any(r=>r.Name=="Extra") && Directory.GetFiles(copy).Length==1,"node added");grid.SelectedItem=list.Rows.Single(r=>r.Name=="Extra");check(B("RemoveMany").Visibility==Visibility.Visible,"a node without a connection can be removed");
        tab.RemoveNodes(["Extra","Node 41"]);WidebandTabTests.Pump(tab.Poll());check(list.Rows.Count==Count && Directory.GetFiles(copy).Length==0 && File.Exists(token) && !File.ReadAllText(Path.Combine(settings,"wideband.json")).Contains("Extra"),"node removed, only the own copy of the token is deleted");
        // The same moment of the recording at a node that started later
        WidebandTabTests.Pump(client.Call("wideband_stop_recording",new{},timeoutSeconds:20));WidebandTabTests.Pump(tab.Open(recording));var tracks=(ComboBox)tab.FindName("Tracks");void Track(string n){tracks.SelectedItem=tracks.Items.Cast<object>().Single(x=>x.ToString()==n);WidebandTabTests.Pump(Task.Delay(300));}
        (double At,DateTime Time) Shown(){string[] p=Text("ReplayPosition").Split("  ·  ");return(double.Parse(p[0].Split(' ')[0],System.Globalization.CultureInfo.InvariantCulture),DateTime.ParseExact(p[1],"yyyy-MM-dd HH:mm:ss.ff",System.Globalization.CultureInfo.InvariantCulture));}
        Track("Node 2");((Slider)tab.FindName("Seek")).Value=4;WidebandTabTests.Pump(Task.Delay(300));var one=Shown();Track("Node 5");var two=Shown();Track("Node 2");var again=Shown();
        check(Math.Abs(one.At-4)<.01 && two.At<one.At-.5 && Math.Abs((two.Time-one.Time).TotalSeconds)<.03 && Math.Abs(again.At-one.At)<.03 && Math.Abs((DateTime.Now-one.Time).TotalMinutes)<2,$"same moment at another node: {one}, {two}, {again}");Draw("wideband-replay-time");Click("LiveButton");
        // Time of the window for an update with 500 nodes, all values changed and some of them in a new order
        var times=new List<double>();string[] none=[];
        for(int i=0;i<15;i++)
        {
            var made=JsonSerializer.SerializeToElement(Enumerable.Range(0,500).Select(k=>new{name="Node "+k,mode="DetectorLines",status="streaming",problem="",connected=true,asleep=false,bands_by_service=false,alarm=(k+i)%50==0,alarm_age_seconds=(k+i)%50==0?0:(double?)null,alarm_began=(k+i)%50==0?DateTimeOffset.UtcNow:(DateTimeOffset?)null,score=k%7+i,motor_hz=(double?)null,rssi=-50-(k+i)%9,mbit_per_second=.08+.001*i,gaps=0,age_seconds=.1}));
            var t=Stopwatch.StartNew();list.Update(none,made);Draw(null);times.Add(t.Elapsed.TotalMilliseconds);
        }
        double median=times.Skip(3).Order().ElementAt(6);check(list.Rows.Count==500 && list.Rows[0].IsAlarm && median<100,$"update with 500 nodes: {median:F0} ms");Console.WriteLine($"  overview with 500 nodes: {median:F0} ms for each update");
        SynchronizationContext.SetSynchronizationContext(null);Task.Run(async()=>{await service.DisposeAsync();await receiver.DisposeAsync();await Task.WhenAll(sims.Where(s=>s!=sims[2]).Select(s=>s.DisposeAsync().AsTask()));}).GetAwaiter().GetResult();
    }
}
