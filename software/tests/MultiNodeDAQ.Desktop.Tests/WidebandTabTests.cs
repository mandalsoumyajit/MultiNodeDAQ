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

/// <summary>The real window with the real service interface and a simulated wideband node.</summary>
static class WidebandTabTests
{
    internal static void Pump(Task task)
    {
        var frame=new DispatcherFrame();var clock=Stopwatch.StartNew();var timer=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(10)};timer.Tick+=(_,_)=>{if(task.IsCompleted||clock.Elapsed.TotalSeconds>25)frame.Continue=false;};timer.Start();Dispatcher.PushFrame(frame);timer.Stop();if(!task.IsCompleted)throw new TimeoutException("The window did not answer within 25 s");task.GetAwaiter().GetResult();
    }
    public static void Run(string root,Action<bool,string> check)
    {
        string settings=Path.Combine(root,"wideband-settings"),secret=new('w',64),given=Path.Combine(root,"given-token.txt");Directory.CreateDirectory(settings);File.WriteAllText(given,WidebandSimulator.TestToken+"\n");
        var signal=new WidebandSignal();var sim=new WidebandSimulator(new(AlarmFrom:2.6,WideInput:true),signal:signal);sim.Start();
        var receiver=new Receiver(new(Port:0));receiver.Start();var service=new LocalApi(receiver,secret,0,()=>receiver.Recording.Snapshot());service.Start(); // before the window's context is set, or its tasks would need the window to go on
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        Environment.SetEnvironmentVariable("MULTINODEDAQ_IPC_TOKEN",secret);Environment.SetEnvironmentVariable("MULTINODEDAQ_IPC_PORT",service.Port.ToString());
        var window=new MainWindow(Path.Combine(settings,"aliases.json"));var tab=(WidebandTab)window.FindName("Wideband");((TabControl)window.FindName("Workspace")).SelectedIndex=2;var client=new ApiClient(service.Port,secret);
        T Get<T>(string name)=>(T)tab.FindName(name);string Text(string name)=>Get<TextBlock>(name).Text;WidebandPlotData? Plot(string name)=>Get<WidebandPlot>(name).Data;
        void Until(Func<bool> done){var t=Stopwatch.StartNew();while(!done() && t.Elapsed.TotalSeconds<6)Follow(.1);} // the check after it says what is missing
        void Follow(double seconds){var t=Stopwatch.StartNew();do{Pump(tab.Poll());Pump(Task.Delay(150));}while(t.Elapsed.TotalSeconds<seconds);}
        var content=(FrameworkElement)window.Content;window.Content=null;
        int sharp=int.TryParse(Environment.GetEnvironmentVariable("PICTURE_SCALE"),out int k)?Math.Clamp(k,1,4):1; // 2 for pictures in print, same layout
        void Picture(string name)
        {
            content.Measure(new Size(1180,870));content.Arrange(new Rect(0,0,1180,870));content.UpdateLayout();var b=new RenderTargetBitmap(1180*sharp,870*sharp,96*sharp,96*sharp,PixelFormats.Pbgra32);var back=new DrawingVisual();using(var dc=back.RenderOpen())dc.DrawRectangle(WidebandPlot.Frozen("#F3F5F8"),null,new Rect(0,0,1180,870));b.Render(back);b.Render(content);
            using var f=File.Create(Path.Combine(root,name+".png"));var e=new PngBitmapEncoder();e.Frames.Add(BitmapFrame.Create(b));e.Save(f);
        }
        Pump(tab.Poll());check(Text("Link").Contains("Add a node") && !Get<Button>("ConnectButton").IsEnabled,"wideband tab without a node");
        bool refused=false;try{tab.SaveNode("Node 1","127.0.0.1",sim.Port,Path.Combine(root,"missing.txt"),60);}catch(ContractException){refused=true;}check(refused,"missing token file refused");
        tab.SaveNode("Node 1","127.0.0.1",sim.Port,given,60);string saved=File.ReadAllText(Path.Combine(settings,"wideband.json"));
        check(saved.Contains("Node 1") && !saved.Contains(WidebandSimulator.TestToken) && Directory.GetFiles(Path.Combine(settings,"tokens")).Length==1,"node saved without its token in the settings");
        bool On(string name)=>Get<Button>(name).IsEnabled;void Click(string name)=>Get<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        check(On("ConnectButton") && !On("StartButton") && !On("StopButton"),"buttons before connecting");Click("ConnectButton");Follow(.8);
        check(Text("AlarmText")=="STANDBY" && Text("Link").StartsWith("Standby") && Text("Link").Contains("asleep") && Text("Details").Contains("input 5.08 V") && Text("Details").Contains("°C") && Plot("Wave")!.Empty!.Contains("Press Start"),"standby after connecting: "+Text("Link")+" | "+Text("Details"));
        check((string)Get<Button>("ConnectButton").Content=="Disconnect" && On("StartButton") && !On("StopButton"),"buttons in standby");Picture("wideband-standby");
        Click("StartButton");Follow(1);check(Text("AlarmText")=="No alarm" && Text("Link").Contains("no gaps") && Text("Link").Contains("Mbit/s"),"live state: "+Text("Link"));
        var pause=Get<Button>("PauseButton");pause.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        string recording=Path.Combine(root,"wideband-recording");Pump(client.Call("wideband_start_recording",new{directory=recording}));{var t=Stopwatch.StartNew();while(t.Elapsed.TotalSeconds<2.6 || Text("AlarmText")!="ALARM" && t.Elapsed.TotalSeconds<8){Pump(tab.Poll(false));Pump(Task.Delay(150));}}
        check(Text("AlarmText")=="ALARM" && (string)((TabItem)window.FindName("WidebandItem")).Header=="Wideband node: ALARM","alarm with paused plots and another tab open");pause.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Follow(.4);
        check(Text("AlarmText")=="ALARM" && Text("Details").Contains("Recording 00:00"),"alarm and recording shown: "+Text("Details"));check((string)Get<Button>("RecordButton").Content=="Stop recording" && !On("StartButton") && On("StopButton"),"buttons follow the state");
        int[] Shown()=>[Plot("Wave")?.Series.Length??0,Plot("Motor")?.Marks?.Length??0,Plot("Speed")?.Marks?.Length??0,Plot("Score")?.Series.FirstOrDefault()?.X.Length??0];bool Full()=>Shown() is [3,3,2,>5];
        Until(Full);check(Full(),"plots hold samples, spectra and reports: "+string.Join(" ",Shown()));
        Get<ComboBox>("Units").SelectedIndex=1;double Micro()=>Plot("Motor")!.Marks!.Select(m=>m.Y).DefaultIfEmpty().Max();bool Right()=>Math.Abs(Micro()-20*Math.Log10(4000*4.096/8388608*1e6))<.1;Until(Right);double micro=Micro();check(Right(),$"level in µV: {micro:F2} dB");Picture("wideband-live");Get<ComboBox>("Units").SelectedIndex=0;
        Get<ComboBox>("Span").SelectedIndex=4;Get<ComboBox>("Spectrum").SelectedIndex=1;sim.Disturb("skip",12288);Until(()=>Plot("Wave")?.Gaps?.Length==1 && Text("Link").Contains("1 gap"));Follow(.5);check(Plot("Wave")!.Gaps!.Length==1 && Text("Link").Contains("1 gap") && Text("Link").Contains("skipped by the FPGA"),"gap shown: "+Text("Link"));check(Get<WidebandPlot>("Speed").Visibility==Visibility.Collapsed && Plot("Motor")!.XMax==125,"all frequencies");Picture("wideband-gap");
        Get<ComboBox>("Mode").SelectedIndex=2;Get<ComboBox>("Spectrum").SelectedIndex=0;Get<ComboBox>("Axis").SelectedIndex=1;check(On("StartButton") && (string)Get<Button>("StartButton").Content=="Apply" && !Get<ComboBox>("Rate").IsEnabled,"a changed mode can be applied");Pump(tab.StartAsync());Follow(1.5);check(Plot("Wave")!.Title.Contains("Motor band") && Plot("Speed")!.Series.Length==2,"bands shown");Picture("wideband-bands");
        string python=Path.GetFullPath(".venv/Scripts/python.exe");
        if(File.Exists(python))
        {
            var worker=new ProcessStartInfo(python){UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=Path.GetFullPath("python")};worker.Environment["MULTINODEDAQ_IPC_TOKEN"]=secret;foreach(string a in new[]{"-B","-m","multinodedaq.worker","--port",service.Port.ToString(),"--units",WidebandBands.UnitOf("Node 1"),"--rate","31250","--df","9.765625001"})worker.ArgumentList.Add(a);
            using var p=Process.Start(worker)!;try{Get<ComboBox>("Spectrum").SelectedIndex=2;var t=Stopwatch.StartNew();while(Get<PlotView>("Scf").Data is null&&t.Elapsed.TotalSeconds<15)Follow(.3);check(Get<PlotView>("Scf").Data?.Heat is not null && Text("ScfText").Contains("31,250 S/s"),"SCF of the motor band: "+Text("ScfText"));Picture("wideband-scf");}finally{p.Kill();}
            Get<ComboBox>("Spectrum").SelectedIndex=0;
        }
        else Console.WriteLine("SKIPPED: SCF in the wideband tab, no Python environment.");
        Click("StopButton");Follow(1);check(Text("AlarmText")=="STANDBY" && !On("StopButton") && Text("Details").Contains("no samples in standby") && !Text("Details").Contains("link lost") && Plot("Motor") is null,"stop goes back to standby: "+Text("Link")+" | "+Text("Details"));
        Get<ComboBox>("Mode").SelectedIndex=5;Pump(tab.StartAsync());{var t=Stopwatch.StartNew();do Follow(.3);while(Plot("Motor")?.Marks is not {Length:3} && t.Elapsed.TotalSeconds<6);} // the count starts from 0, and with it the signal
        check(Plot("Wave")!.Series.Length==0 && Plot("Motor")!.Marks!.Length==3,"reports only");Picture("wideband-reports");
        Pump(client.Call("wideband_stop_recording",new{},timeoutSeconds:20));Pump(tab.Open(recording));check(Text("Link").StartsWith("REPLAY") && Text("Details").StartsWith("Complete"),"recording opened: "+Text("Link")+Text("Details"));
        for(int i=0;i<12;i++) // a live update that is on its way must not write into the replay
        {
            ((Button)tab.FindName("LiveButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Pump(Task.Delay(120));var update=tab.Poll();Pump(Task.Delay(i));Pump(tab.Open(recording));Pump(update);Pump(Task.Delay(60));check(Text("Link").StartsWith("REPLAY"),"replay stays: "+Text("Link"));
        }
        Get<ComboBox>("Axis").SelectedIndex=0;Get<Slider>("Seek").Value=2.9;Pump(tab.DrawReplay());Pump(Task.Delay(300));check(Plot("Motor")!.Marks!.Length==3 && Text("ReplayPosition").StartsWith("2.90"),"replay shows samples and reports: "+Text("ReplayPosition"));Picture("wideband-replay");
        Get<Slider>("Seek").Value=.3;Pump(tab.DrawReplay());Follow(.3);check(Text("AlarmText")=="ALARM Node 1","a replay without an alarm does not hide the live one: "+Text("AlarmText"));
        ((Button)tab.FindName("LiveButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Follow(.3);check(!Text("Link").StartsWith("REPLAY"),"back to live");
        Pump(Task.Run(async()=>await sim.DisposeAsync()));Pump(tab.Poll(false));Follow(1);check((string)((TabItem)window.FindName("WidebandItem")).Header=="Wideband node","title of the tab without an alarm");check(Text("AlarmText")=="NO DATA" && Text("Link").StartsWith("Reconnecting"),"lost node: "+Text("Link"));Picture("wideband-lost");
        SynchronizationContext.SetSynchronizationContext(null);Task.Run(async()=>{await service.DisposeAsync();await receiver.DisposeAsync();}).GetAwaiter().GetResult();
    }
}
