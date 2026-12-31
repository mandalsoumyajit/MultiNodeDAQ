using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using MultiNodeDAQ.Acquisition;
using MultiNodeDAQ.Protocol;
using MultiNodeDAQ.Recording;
namespace MultiNodeDAQ.Desktop;

/// <summary>Saved settings of a node. TokenFile is a copy in the user's local application data.</summary>
public sealed record WidebandProfile(string Name,string Host,int Port,string TokenFile,string Mode="DetectorAndSamples",string Rate="Automatic",bool Packed=true,int CentreHz=0,int MainsHz=60);

public partial class WidebandTab : UserControl
{
    private static readonly (WidebandMode Mode,string Text)[] Modes=[(WidebandMode.DetectorAndSamples,"Detector and all samples"),(WidebandMode.Samples,"All samples"),(WidebandMode.DetectorAndBands,"Detector and bands"),(WidebandMode.Bands,"Bands"),
        (WidebandMode.DetectorBandsOnAlarm,"Detector, bands on alarm"),(WidebandMode.DetectorLines,"Detector only, all reports"),(WidebandMode.DetectorBrief,"Detector only, short reports")];
    private Func<ApiClient> api=()=>throw new InvalidOperationException("Not ready");
    private Action<string> log=_=>{};
    private Func<string,string,uint,Task> python=(_,_,_)=>Task.CompletedTask;
    private string folder="";
    private List<WidebandProfile> profiles=[];
    private bool loading,polling,paused,playing,recording;
    private WidebandArchive? archive;
    private double position;
    private long tick;
    private JsonElement? last;
    public WidebandTab()
    {
        loading=true;InitializeComponent();foreach(var m in Modes)Mode.Items.Add(new ComboBoxItem{Content=m.Text,Tag=m.Mode});Mode.SelectedIndex=0;Rate.SelectedIndex=0;loading=false;
    }
    /// <param name="startPython">Starts the SCF worker for a unit, a label and a whole sample rate.</param>
    public void Attach(Func<ApiClient> client,Action<string> events,string settingsFolder,Func<string,string,uint,Task> startPython)
    {
        api=client;log=events;folder=settingsFolder;python=startPython;
        try{if(File.Exists(ProfileFile))profiles=JsonSerializer.Deserialize<List<WidebandProfile>>(File.ReadAllBytes(ProfileFile))??[];}catch(Exception e) when(e is JsonException or IOException){log("Wideband nodes could not be loaded: "+e.Message);}
        ShowProfiles(profiles.FirstOrDefault()?.Name);
    }
    private string ProfileFile=>Path.Combine(folder,"wideband.json");
    private void Save(){Directory.CreateDirectory(folder);File.WriteAllText(ProfileFile,JsonSerializer.Serialize(profiles,new JsonSerializerOptions{WriteIndented=true}));}
    private void ShowProfiles(string? name){loading=true;Nodes.ItemsSource=profiles.Select(p=>p.Name).ToArray();loading=false;Nodes.SelectedItem=name;}
    private WidebandProfile? Current=>profiles.FirstOrDefault(p=>p.Name==Nodes.SelectedItem as string);
    /// <summary>Adds or replaces a node. The access token is copied into the settings folder.</summary>
    public void SaveNode(string name,string host,int port,string tokenFile,int mains,string? replaces=null)
    {
        Wire.Check(name.Length is >=1 and <=64 && host.Length>0 && port is >0 and <65536 && mains is 50 or 60,"enter a name, an address, a port, and 50 or 60 Hz");byte[] token=WidebandHub.ReadToken(tokenFile);
        var old=profiles.FirstOrDefault(p=>p.Name==(replaces??name));string copy=Path.Combine(folder,"tokens",string.Concat(name.Select(c=>char.IsAsciiLetterOrDigit(c)?c:'_'))+"-"+WidebandBands.UnitOf(name)[..6]+".txt");
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);File.WriteAllBytes(copy,token);
        var p=(old??new(name,host,port,copy)) with{Name=name,Host=host,Port=port,TokenFile=copy,MainsHz=mains};int i=old is null?-1:profiles.IndexOf(old);if(i<0)profiles.Add(p);else profiles[i]=p;Save();ShowProfiles(name);
    }
    private async Task Run(Func<Task> action)
    {try{await action();}catch(Exception e) when(e is not OutOfMemoryException){log(e.Message);if(IsVisible)MessageBox.Show(Window.GetWindow(this)!,e.Message,"Wideband node",MessageBoxButton.OK,MessageBoxImage.Warning);}}

    // ------------------------------------------------------------ settings and connection
    private void NodeChanged(object sender,SelectionChangedEventArgs e)
    {
        if(loading||Current is not {} p)return;loading=true;
        Mode.SelectedIndex=Math.Max(0,Array.FindIndex(Modes,m=>m.Mode.ToString()==p.Mode));Rate.SelectedIndex=Enum.TryParse<WidebandRate>(p.Rate,out var r)?(int)r:0;Packed.IsChecked=p.Packed;Centre.Text=p.CentreHz.ToString(CultureInfo.InvariantCulture);
        loading=false;last=null;SettingChanged(this,e);
    }
    private (string Mode,string Rate,bool Packed,int Centre) Chosen=>(Modes[Math.Max(0,Mode.SelectedIndex)].Mode.ToString(),((WidebandRate)Math.Max(0,Rate.SelectedIndex)).ToString(),Packed.IsChecked==true,int.TryParse(Centre.Text,out int c)?c:-1);
    private void SettingChanged(object sender,RoutedEventArgs e)
    {
        if(loading||ConnectButton is null)return;
        var mode=Modes[Math.Max(0,Mode.SelectedIndex)].Mode;Rate.IsEnabled=mode is WidebandMode.Samples or WidebandMode.DetectorAndSamples;Packed.IsEnabled=mode is not (WidebandMode.DetectorLines or WidebandMode.DetectorBrief);Centre.IsEnabled=mode!=WidebandMode.Samples;UpdateButtons();
    }
    private void UpdateButtons()
    {
        bool known=Node is {} n&&n.ValueKind==JsonValueKind.Object,same=false;
        if(known){var q=Node!.Value.GetProperty("request");var c=Chosen;same=q.GetProperty("mode").GetString()==c.Mode&&q.GetProperty("rate").GetString()==c.Rate&&q.GetProperty("packed").GetBoolean()==c.Packed&&q.GetProperty("centre_hz").GetInt32()==c.Centre;}
        ConnectButton.Content=known?"Apply":"Connect";ConnectButton.IsEnabled=Current is not null&&(!known||!same);DisconnectButton.IsEnabled=known;
    }
    private JsonElement? Node=>last is {} l&&l.TryGetProperty("node",out var n)?n:null;
    private void EditNode(object sender,RoutedEventArgs e)
    {
        var dialog=new WidebandNodeDialog(Current){Owner=Window.GetWindow(this)};if(dialog.ShowDialog()!=true)return;
        _=Run(()=>{SaveNode(dialog.NodeName,dialog.Host,dialog.Port,dialog.TokenFile,dialog.Mains,dialog.Adds?null:Current?.Name);log("Wideband node saved: "+dialog.NodeName);return Task.CompletedTask;});
    }
    private async void Connect(object sender,RoutedEventArgs e)=>await Run(ConnectAsync);
    public async Task ConnectAsync()
    {
        if(Current is not {} p)throw new InvalidOperationException("Add a node first.");var c=Chosen;if(c.Centre is not (0 or >=10 and <=195_000))throw new InvalidOperationException("The centre must be 0 (setting of the node) or a whole number from 10 to 195000 Hz.");
        profiles[profiles.IndexOf(p)]=p=p with{Mode=c.Mode,Rate=c.Rate,Packed=c.Packed,CentreHz=c.Centre};Save();
        await api().Call("wideband_connect",new{name=p.Name,host=p.Host,port=p.Port,token_file=p.TokenFile,mode=p.Mode,rate=p.Rate,packed=p.Packed,centre_hz=p.CentreHz,mains_hz=p.MainsHz});log($"{p.Name}: {Modes[Mode.SelectedIndex].Text} requested from {p.Host}:{p.Port}");await Poll();
    }
    private async void Disconnect(object sender,RoutedEventArgs e)=>await Run(async()=>{if(Current is {} p){await api().Call("wideband_disconnect",new{name=p.Name},timeoutSeconds:15);log(p.Name+": disconnected");last=null;await Poll();}});
    private async void Record(object sender,RoutedEventArgs e)=>await Run(async()=>
    {
        if(recording){var r=await api().Call("wideband_stop_recording",new{},timeoutSeconds:30);log("Wideband recording "+r.GetProperty("state")+": "+r.GetProperty("directory"));}
        else
        {
            var dialog=new OpenFolderDialog{Title="Choose the parent folder of the new wideband recording"};if(dialog.ShowDialog(Window.GetWindow(this))!=true)return;
            string path=Path.Combine(dialog.FolderName,"Wideband-"+DateTime.Now.ToString("yyyyMMdd-HHmmss"));await api().Call("wideband_start_recording",new{directory=path});log("Wideband recording started, all connected nodes: "+path);
        }
        await Poll();
    });
    private async void StartPython(object sender,RoutedEventArgs e)=>await Run(async()=>
    {
        if(Node is not {} n||n.GetProperty("rate").ValueKind!=JsonValueKind.Number)throw new InvalidOperationException("Connect the node first.");double rate=n.GetProperty("rate").GetDouble();
        await python(n.GetProperty("unit").GetString()!,Current!.Name,(uint)Math.Round(rate/(rate>300_000?12:8)));
    });

    // ------------------------------------------------------------ display
    private double Seconds=>new[]{.01,.05,.1,.5,2}[Math.Max(0,Span.SelectedIndex)];
    private string Wanted=>Spectrum.SelectedIndex==1?"full":"bands";
    private async void ViewChanged(object sender,SelectionChangedEventArgs e){if(Queue is null||loading)return;if(archive is not null)await Run(DrawReplay);else if(paused&&last is {} l)Show(l);}
    private void Pause(object sender,RoutedEventArgs e){paused=!paused;PauseButton.Content=paused?"Resume plots":"Pause plots";}
    /// <summary>Nodes with an alarm have changed, for the title of the tab. Empty for none.</summary>
    public Action<string>? AlarmChanged {get;set;}
    /// <summary>Called five times a second. The alarm is followed even if another tab is open.</summary>
    public async Task Poll(bool shown=true)
    {
        if(polling)return;polling=true;
        try
        {
            if(archive is not null&&shown){if(playing){position+=Stopwatch.GetElapsedTime(tick).TotalSeconds;tick=Stopwatch.GetTimestamp();if(position>=Track!.Seconds){playing=false;PlayButton.Content="Play";}await DrawReplay();}}
            var status=await api().Call("wideband_status",new{});var r=status.GetProperty("recording");recording=r.ValueKind==JsonValueKind.Object&&r.GetProperty("state").GetString() is "recording" or "draining";RecordButton.Content=recording?"Stop recording":"Start recording…";
            ShowAlarm(status);if(archive is not null||!shown)return;
            foreach(var x in status.GetProperty("nodes").EnumerateArray())if(x.GetProperty("node").GetProperty("name").GetString() is {} name&&profiles.All(p=>p.Name!=name)){profiles.Add(new(name,x.GetProperty("node").GetProperty("host").GetString()!,x.GetProperty("node").GetProperty("port").GetInt32(),""));ShowProfiles(Nodes.SelectedItem as string??name);} // connected by another program
            var mine=status.GetProperty("nodes").EnumerateArray().FirstOrDefault(x=>x.GetProperty("node").GetProperty("name").GetString()==Current?.Name);
            if(mine.ValueKind==JsonValueKind.Undefined){last=null;UpdateButtons();Link.Text=Current is null?"Add a node with \"Node…\" to begin.":"Not connected";Link.Foreground=Brushes.DarkSlateGray;Details.Text=RecordText(r);if(!paused)foreach(var p in new[]{Wave,Motor,Speed,Score,Queue})p.Data=null;return;}
            string wanted=Current!.Name;var view=await api().Call("wideband_view",new{name=wanted,seconds=Seconds,axis=Axis.SelectedIndex,spectrum=Wanted});if(Current?.Name!=wanted||archive is not null)return; // a recording was opened meanwhile
            last=view;UpdateButtons();LinkText(view.GetProperty("node"),r);if(!paused)Show(view);if(Spectrum.SelectedIndex==2&&!paused)await ShowScf(mine);
        }
        catch(Exception e) when(e is IOException or System.Net.Sockets.SocketException or OperationCanceledException or ContractException)
        {ShowAlarm(null);if(archive is not null)return;last=null;Link.Text="Service unavailable or not up to date: "+e.Message;Link.Foreground=Brushes.Firebrick;Details.Text="";UpdateButtons();}
        finally{polling=false;}
    }
    /// <summary>Always the live state, also with paused plots and during a replay. An alarm of any node comes first.</summary>
    private void ShowAlarm(JsonElement? status)
    {
        var nodes=status?.GetProperty("nodes").EnumerateArray().Select(x=>x.GetProperty("node")).Where(n=>n.GetProperty("connected").GetBoolean()).ToArray()??[];
        string Name(JsonElement n)=>n.GetProperty("name").GetString()!;var alarms=nodes.Where(n=>n.GetProperty("alarm").ValueKind==JsonValueKind.True).Select(Name).ToArray();
        var mine=nodes.FirstOrDefault(n=>Name(n)==Current?.Name);
        if(alarms.Length>0)Badge(alarms.Contains(Current?.Name)&&archive is null?"ALARM":"ALARM "+string.Join(", ",alarms),"#B3261E");
        else if(mine.ValueKind==JsonValueKind.Undefined)Badge("NO DATA","#8894A5");
        else if(mine.GetProperty("alarm").ValueKind==JsonValueKind.False)Badge("No alarm","#2E7D4F");else Badge("No detector","#8894A5");
        AlarmBox.ToolTip="Live state of the connected nodes";AlarmChanged?.Invoke(string.Join(", ",alarms));
    }
    private void Badge(string text,string color){AlarmText.Text=text;AlarmBox.Background=WidebandPlot.Frozen(color);}
    private static string N(double v,string f="N0")=>v.ToString(f,CultureInfo.InvariantCulture);
    private static string Count(int n,string word)=>N(n)+" "+word+(n==1?"":"s");
    public static string Cause(string cause)=>string.Join(" and ",cause.Split('+').Select(c=>c switch{"gateway"=>"dropped by the node","fpga"=>"skipped by the FPGA","adc"=>"ADC restarted","restart"=>"stream restarted","reload"=>"node restarted","backwards"=>"sample count went back",_=>c}));
    private static string RecordText(JsonElement r)=>r.ValueKind!=JsonValueKind.Object?"Not recording":r.GetProperty("state").GetString() switch
    {
        "recording"=>$"Recording {TimeSpan.FromSeconds(r.GetProperty("seconds").GetDouble()):hh\\:mm\\:ss}, {N(r.GetProperty("nodes").EnumerateArray().Sum(n=>n.GetProperty("bytes").GetDouble())/1e6)} MB, {Free(r)}",
        "faulted"=>"RECORDING FAILED: "+string.Join("; ",r.GetProperty("errors").EnumerateArray().Select(x=>x.GetString())),"complete"=>"Last recording complete",var s=>"Recording: "+s
    };
    private static string Free(JsonElement r){try{return N(new DriveInfo(Path.GetPathRoot(r.GetProperty("directory").GetString())!).AvailableFreeSpace/1e9)+" GB free";}catch(Exception e) when(e is IOException or ArgumentException){return "free space unknown";}}
    private void LinkText(JsonElement n,JsonElement record)
    {
        bool connected=n.GetProperty("connected").GetBoolean();double V(JsonElement o,string k)=>o.TryGetProperty(k,out var v)&&v.ValueKind==JsonValueKind.Number?v.GetDouble():0;var g=n.GetProperty("gateway");bool state=g.ValueKind==JsonValueKind.Object;
        var parts=new List<string>();
        if(!connected)parts.Add(char.ToUpper(n.GetProperty("status").GetString()![0])+n.GetProperty("status").GetString()![1..]+(n.GetProperty("problem").GetString() is {Length:>0} why?": "+why:"")+(n.GetProperty("age_seconds").ValueKind==JsonValueKind.Number?$". Last data {N(V(n,"age_seconds"),"F0")} s ago":""));
        else
        {
            double rate=V(n,"mbit_per_second");parts.Add(rate<.1?N(rate*1000)+" kbit/s":N(rate,"F1")+" Mbit/s");if(state&&n.GetProperty("request").GetProperty("mode").GetString()!.EndsWith("Samples"))parts.Add(g.GetProperty("half").GetBoolean()?"HALF RATE":"full rate");
            if(state)parts.Add($"signal {N(V(g,"rssi"))} dBm");if(state)parts.Add($"queue {N(V(g,"queued"))} of {N(V(g,"limit"))}");if(Enum.TryParse<WidebandMode>(n.GetProperty("request").GetProperty("mode").GetString(),out var mode)&&new WidebandRequest(mode).HasBlocks&&V(n,"received_samples")>0)parts.Add($"delay +{N(V(n,"delay_ms"))} ms");
        }
        double gaps=V(n,"gaps");var lost=n.GetProperty("last_gap");parts.Add(gaps==0?"no gaps":$"{N(gaps)} gap{(gaps==1?"":"s")}"+(lost.ValueKind==JsonValueKind.Object?$", last: {(lost.GetProperty("ms").ValueKind==JsonValueKind.Number?N(lost.GetProperty("ms").GetDouble(),"N1")+" ms, ":"")}{Cause(lost.GetProperty("cause").GetString()!)}":""));
        Link.Text=string.Join("  ·  ",parts);Link.Foreground=!connected?Brushes.Firebrick:gaps>0||state&&g.GetProperty("half").GetBoolean()?Brushes.DarkGoldenrod:Brushes.SeaGreen;
        var more=new List<string>{RecordText(record)};
        if(n.GetProperty("detector").ValueKind==JsonValueKind.False)more.Add("This node has no detector");else if(n.GetProperty("spectra").ValueKind==JsonValueKind.False)more.Add("The FPGA image of this node computes no spectra, so the detector cannot run beside all samples");
        if(V(n,"connections")>1)more.Add($"connected {N(V(n,"connections"))} times");if(V(n,"damaged_records")>0)more.Add($"{N(V(n,"damaged_records"))} damaged records");if(V(n,"missing_reports")>0)more.Add($"{N(V(n,"missing_reports"))} reports missing");
        if(state){more.Add($"node: dropped {N(V(g,"dropped"))} blocks, {N(V(g,"memory_kb"))} kB free"+(V(g,"refused")>0?$", {(V(g,"refused")>=255?"255 or more":N(V(g,"refused")))} memory requests failed":""));}
        Details.Text=string.Join("  ·  ",more);Details.Foreground=record.ValueKind==JsonValueKind.Object&&record.GetProperty("state").GetString()=="faulted"?Brushes.Firebrick:WidebandPlot.Frozen("#5D6B7E");
        foreach(ComboBoxItem i in Mode.Items){var m=(WidebandMode)i.Tag;bool detects=new WidebandRequest(m).Detects;i.IsEnabled=!(detects&&n.GetProperty("detector").ValueKind==JsonValueKind.False)&&!(m==WidebandMode.DetectorAndSamples&&n.GetProperty("spectra").ValueKind==JsonValueKind.False);}
    }
    private static double[] Vector(JsonElement a)=>a.EnumerateArray().Select(x=>x.GetDouble()).ToArray();
    /// <summary>Draws a view. The same for live data and recordings.</summary>
    public void Show(JsonElement reply)
    {
        var v=reply.GetProperty("view");bool volts=Units.SelectedIndex==1;double scale=volts?WidebandWire.VoltsPerCode*1e6:1,shift=20*Math.Log10(scale);string unit=volts?"µV":"codes",level=volts?"dB re 1 µV":"dB re 1 code";string axis="XYZ"[Math.Max(0,Axis.SelectedIndex)].ToString();
        var w=v.GetProperty("wave");
        if(w.ValueKind!=JsonValueKind.Object)Wave.Data=new("a) Samples",Time(1),unit,-Seconds*1000,0,[],Lanes:true,Empty:"This mode sends no samples, or none have arrived yet.");
        else
        {
            double?[] Get(JsonElement a)=>a.EnumerateArray().Select(x=>x.ValueKind==JsonValueKind.Null?(double?)null:x.GetDouble()*scale).ToArray();
            int n=w.GetProperty("minimum").GetArrayLength(),bins=w.GetProperty("minimum")[0].GetArrayLength();double end=w.GetProperty("seconds").GetDouble(),factor=1000;var x=Enumerable.Range(0,bins).Select(i=>(-end+end*(i+.5)/bins)*factor).ToArray();
            string rms=string.Join(", ",w.GetProperty("rms").EnumerateArray().Select((r,i)=>r.ValueKind==JsonValueKind.Null?null:"XYZ"[Math.Min(2,i)]+" "+N(r.GetDouble()*scale,volts?"N1":"N0")).Where(s=>s is not null));int clipped=w.GetProperty("clipped").GetInt32();
            Wave.Data=new($"a) {(w.GetProperty("content").GetString()=="samples"?"Samples":"Motor band")}{(w.GetProperty("half").GetBoolean()?", half rate":"")}. RMS {rms} {unit}{(clipped>0?$". CLIPPED: {clipped} values":"")}",Time(1),unit,-end*factor,0,
                Enumerable.Range(0,Math.Min(3,n)).Select(a=>new PlotSeries("XYZ"[a].ToString(),WidebandPlot.Axes[a],x,Get(w.GetProperty("minimum")[a]),Get(w.GetProperty("maximum")[a]))).ToArray(),Lanes:true,
                Gaps:w.GetProperty("gaps").EnumerateArray().Select(g=>{double s=g.GetProperty("start_ms").GetDouble(),l=g.GetProperty("length_ms").GetDouble();return(s,s+l,$"gap {N(l,"N1")} ms");}).ToArray());
        }
        var spectra=v.GetProperty("spectra").EnumerateArray().ToArray();bool scf=Spectrum.SelectedIndex==2&&archive is null,full=spectra.Length==1;
        ScfPanel.Visibility=scf?Visibility.Visible:Visibility.Collapsed;Motor.Visibility=scf?Visibility.Collapsed:Visibility.Visible;Speed.Visibility=scf||full?Visibility.Collapsed:Visibility.Visible;Grid.SetColumnSpan(Motor,full?2:1);
        if(spectra.Length>0)Motor.Data=Panel(spectra[0],full?"b) All frequencies, "+axis:"b) Motor band, "+axis);if(spectra.Length>1)Speed.Data=Panel(spectra[1],"c) Speed-controller band, "+axis);
        WidebandPlotData Panel(JsonElement p,string title)
        {
            bool measured=p.GetProperty("measured").GetBoolean();double[] hz=Vector(p.GetProperty("hz")).Select(f=>f/1000).ToArray();double?[] Shift(JsonElement a)=>a.EnumerateArray().Select(d=>(double?)(d.GetDouble()+shift)).ToArray();var db=Shift(p.GetProperty("db"));
            var marks=p.GetProperty("lines").EnumerateArray().Select(l=>new PlotMark(l.GetProperty("hz").GetDouble()/1000,l.GetProperty("db").GetDouble()+shift,$"Node: {N(l.GetProperty("hz").GetDouble(),"N1")} Hz, {N(l.GetProperty("db").GetDouble()+shift,"F1")} dB")).ToArray();
            var series=new List<PlotSeries>();if(measured)series.Add(new("Level",WidebandPlot.Axes[Math.Max(0,Axis.SelectedIndex)],hz,db));if(p.GetProperty("floor_hz").GetArrayLength()>0&&!full)series.Add(new("Noise floor of the node",Brushes.DimGray,Vector(p.GetProperty("floor_hz")).Select(f=>f/1000).ToArray(),Shift(p.GetProperty("floor_db")),Dashed:true));
            string extra=marks.Length>0?". Triangles: lines found by the node":"";return new(title+extra,"Frequency (kHz)",level,p.GetProperty("from_hz").GetDouble()/1000,p.GetProperty("to_hz").GetDouble()/1000,series.ToArray(),Marks:marks,Empty:"No unbroken 0.26 s of samples yet");
        }
        var h=v.GetProperty("history");var report=v.GetProperty("report");double[] st=Vector(h.GetProperty("score_time")),qt=Vector(h.GetProperty("queue_time"));
        string now=report.ValueKind!=JsonValueKind.Object?"":$". Now {N(report.GetProperty("score").GetDouble(),"F0")}"+(report.GetProperty("motor_hz").GetDouble()>0?$", motor {N(report.GetProperty("motor_hz").GetDouble())} Hz":"")+$", mains {N(report.GetProperty("mains_hz").GetDouble(),"F2")} Hz, control pattern {N(report.GetProperty("control").GetDouble(),"F0")}";
        var (sx,sy)=Broken(st,Vector(h.GetProperty("score")),3);var (qx,qy)=Broken(qt,Vector(h.GetProperty("queued")),3);int limit=h.GetProperty("limit").GetInt32();
        Score.Data=new((full?"c":"d")+") Detector score"+now,"Time (s)","",-WidebandView.HistorySeconds,0,[new("Score",Brushes.RoyalBlue,sx,sy)],0,50,Empty:"No reports. This mode has no detector, or none have arrived yet.");
        Queue.Data=new((full?"d":"e")+") Queue on the node","Time (s)","Blocks",-WidebandView.HistorySeconds,0,[new("Queue",WidebandPlot.Frozen("#7FA6DC"),qx,qy,Fill:true)],0,limit,Limit:(limit/4.0,$"half rate from {limit/4}"));
        static string Time(int _)=>"Time before the newest sample (ms)";
    }
    /// <summary>Interrupts a line where nothing arrived for some seconds.</summary>
    private static (double[] X,double?[] Y) Broken(double[] t,double[] y,double pause)
    {
        var x=new List<double>();var v=new List<double?>();for(int i=0;i<t.Length;i++){if(i>0&&t[i]-t[i-1]>pause){x.Add(t[i-1]);v.Add(null);}x.Add(t[i]);v.Add(y[i]);}return(x.ToArray(),v.ToArray());
    }
    private async Task ShowScf(JsonElement entry)
    {
        string unit=entry.GetProperty("node").GetProperty("unit").GetString()!,session=entry.GetProperty("motor_session").GetString()!;
        var s=await api().Call("status",new{compact=true,analysis_unit=unit,analysis_session=session});var a=s.GetProperty("analysis").EnumerateArray().FirstOrDefault();
        if(a.ValueKind==JsonValueKind.Undefined){Scf.Data=null;ScfText.Text="No result yet. \"Start Python for SCF…\" starts the optional worker. It needs the full rate or the bands.";return;}
        var r=a.GetProperty("result");var p=r.GetProperty("parameters");var v=r.GetProperty("values");double age=a.GetProperty("age_seconds").GetDouble();
        if(!r.GetProperty("valid").GetBoolean()){Scf.Data=null;ScfText.Text="No valid window: "+v.GetProperty("reason").GetString();return;}
        int axis=Math.Max(0,Axis.SelectedIndex);var mask=v.GetProperty("scf_grid_valid");var heat=v.GetProperty("scf_magnitude").EnumerateArray().Select((row,y)=>row.EnumerateArray().Select((c,x)=>mask[y][x].GetBoolean()?(double?)c[axis].GetDouble():null).ToArray()).ToArray();
        Scf.Data=new("Cyclic frequency α (Hz)","Spectral frequency (Hz), colour: magnitude in code²/Hz",Vector(v.GetProperty("alpha_hz")),[],[],heat,Vector(v.GetProperty("scf_frequency_hz")));
        ScfText.Text=$"{(age>3?"STALE, ":"")}{N(age,"F1")} s old. Resolution {N(p.GetProperty("actual_df").GetDouble(),"F2")} Hz, cyclic {N(p.GetProperty("actual_dalpha").GetDouble(),"F2")} Hz. Reduced preview of the motor band at {N(p.GetProperty("rate").GetDouble())} S/s.";
    }

    // ------------------------------------------------------------ recordings
    private WidebandTrack? Track=>Tracks.SelectedItem as WidebandTrack;
    private async void OpenRecording(object sender,RoutedEventArgs e)=>await Run(async()=>{var choose=new OpenFolderDialog{Title="Open a wideband recording"};if(choose.ShowDialog(Window.GetWindow(this))==true)await Open(choose.FolderName);});
    public async Task Open(string directory)
    {
        if(!WidebandArchive.Is(directory))throw new InvalidOperationException("This folder holds no wideband recording (.wblog files).");
        Link.Text="Checking the recording…";var a=await Task.Run(()=>WidebandArchive.Open(directory));if(a.Tracks.Count==0)throw new InvalidOperationException("Nothing can be read: "+string.Join("; ",a.Problems));
        playing=false;PlayButton.Content="Play";ReplayBar.Visibility=LiveButton.Visibility=Visibility.Visible;archive=a;position=0;loading=true;Tracks.ItemsSource=a.Tracks;Tracks.SelectedIndex=0;loading=false;TrackChanged(this,null);log("Wideband recording opened: "+directory);await DrawReplay();
    }
    private void BackToLive(object sender,RoutedEventArgs e){archive=null;playing=false;ReplayBar.Visibility=LiveButton.Visibility=Visibility.Collapsed;_=Poll();}
    private async void TrackChanged(object sender,SelectionChangedEventArgs? e)
    {
        if(loading||archive is not {} a||Track is not {} t)return;loading=true;Seek.Maximum=Math.Max(.1,t.Seconds);Seek.Value=position=Math.Min(t.Seconds,1);loading=false;
        Link.Text=$"REPLAY  ·  {t.Node}  ·  {TimeSpan.FromSeconds(t.Seconds):hh\\:mm\\:ss}  ·  {N(t.Rate/1000.0,"0.###")} kS/s, {t.Axes} {(t.Axes==1?"axis":"axes")}  ·  {Count(t.Alarms,"alarm")}  ·  {(t.Gaps.Count==0?"no gaps":Count(t.Gaps.GroupBy(g=>g.Source).Max(g=>g.Count()),"gap")+": "+string.Join(", ",t.Gaps.Select(g=>Cause(g.Cause)).Distinct().Take(3)))}";
        Link.Foreground=a.Intact?Brushes.DarkSlateGray:Brushes.Firebrick;Details.Text=(a.Problems.Count==0?"Complete and checked":(a.Intact?"Incomplete: ":"DAMAGED: ")+string.Join("; ",a.Problems))+"  ·  "+a.DirectoryPath;if(e is not null)await Run(DrawReplay);
    }
    private async void SeekChanged(object sender,RoutedPropertyChangedEventArgs<double> e){if(loading||archive is null)return;position=Seek.Value;if(!drawing)await Run(DrawReplay);}
    private void Play(object sender,RoutedEventArgs e){if(Track is null)return;playing=!playing;if(playing&&position>=Track.Seconds-.05)position=0;PlayButton.Content=playing?"Pause":"Play";tick=Stopwatch.GetTimestamp();}
    private bool drawing;
    public async Task DrawReplay()
    {
        if(drawing||archive is not {} a||Track is not {} t)return;drawing=true;
        try
        {
            while(true)
            {
                double at=Math.Min(position,t.Seconds),seconds=Seconds;int axis=Axis.SelectedIndex;string wanted=Wanted;
                var reply=await Task.Run(()=>
                {
                    var view=new WidebandView();view.Begin(t.Rate,t.Axes);ulong shown=0;foreach(var (_,x) in a.Read(t,at-WidebandView.KeepSeconds,at)){if(x is WidebandReport early&&t.Ahead.Any(y=>y.Report.First==early.First))continue;if(x is WidebandReport r)shown=r.First;view.Add(x,double.NaN);}
                    // After an outage the reports arrive before the samples. Each is shown at its own time.
                    if(t.Ahead.LastOrDefault(y=>y.Position<=at&&y.Position>at-WidebandView.KeepSeconds).Report is {} late&&late.First>shown)view.Add(late,double.NaN);
                    view.Load(t.Scores.Where(s=>s.Time>=at-WidebandView.HistorySeconds&&s.Time<=at),t.Queue.Where(s=>s.Time>=at-WidebandView.HistorySeconds&&s.Time<=at));return JsonSerializer.SerializeToElement(new{view=view.Snapshot(seconds,axis,wanted,at)});
                });
                if(archive!=a)return;
                Show(reply);loading=true;Seek.Value=at;loading=false;ReplayPosition.Text=$"{N(at,"F2")} of {N(t.Seconds,"F2")} s";
                if(playing||Math.Abs(position-at)<1e-9||position>=t.Seconds)return; // otherwise the slider has moved on
            }
        }
        finally{drawing=false;}
    }
    private async void Export(object sender,RoutedEventArgs e)=>await Run(async()=>
    {
        if(archive is not {} a||Track is not {} t)return;var save=new SaveFileDialog{Filter="CSV|*.csv",FileName="wideband.csv"};if(save.ShowDialog(Window.GetWindow(this))!=true)return;if(File.Exists(save.FileName))throw new InvalidOperationException("Choose a new file name.");
        double to=position,from=Math.Max(0,to-Seconds);int rows=await Task.Run(()=>a.ExportCsv(save.FileName,t,from,to));log($"{rows:N0} rows from {from:F2} to {to:F2} s (whole blocks, ADC codes): {save.FileName}");
    });
}

public sealed class WidebandNodeDialog : Window
{
    private readonly TextBox name=new(),host=new(),port=new(),token=new();
    private readonly ComboBox mains=new(){ItemsSource=new[]{"60 Hz","50 Hz"}};
    private readonly CheckBox add=new(){Content="Add as a new node",Margin=new Thickness(3,8,3,3)};
    public string NodeName=>name.Text.Trim();
    public string Host=>host.Text.Trim();
    public int Port=>int.TryParse(port.Text,out int p)?p:0;
    public string TokenFile=>token.Text.Trim();
    public int Mains=>mains.SelectedIndex==1?50:60;
    public bool Adds=>add.IsChecked==true;
    public WidebandNodeDialog(WidebandProfile? p)
    {
        Title="Wideband node";Width=560;SizeToContent=SizeToContent.Height;WindowStartupLocation=WindowStartupLocation.CenterOwner;ResizeMode=ResizeMode.NoResize;var panel=new StackPanel{Margin=new Thickness(18)};Content=panel;
        name.Text=p?.Name??"Node 1";host.Text=p?.Host??"";port.Text=(p?.Port??WidebandWire.Port).ToString();token.Text=p?.TokenFile??"";mains.SelectedIndex=p?.MainsHz==50?1:0;
        foreach(var (label,box) in new (string,UIElement)[]{("Name",name),("Address of the node",host),("Port",port),("Mains frequency for the detector",mains)}){panel.Children.Add(new TextBlock{Text=label});panel.Children.Add(box);}
        panel.Children.Add(new TextBlock{Text="Access token file. Its 32 characters are copied into your local application data and never shown or recorded.",TextWrapping=TextWrapping.Wrap});
        var row=new DockPanel();var browse=new Button{Content="Browse…"};DockPanel.SetDock(browse,Dock.Right);browse.Click+=(_,_)=>{var o=new OpenFileDialog{Title="Access token of the node",Filter="Text file|*.txt|All files|*.*"};if(o.ShowDialog(this)==true)token.Text=o.FileName;};row.Children.Add(browse);row.Children.Add(token);panel.Children.Add(row);
        if(p is not null)panel.Children.Add(add);
        var buttons=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right};var save=new Button{Content="Save",IsDefault=true};save.Click+=(_,_)=>DialogResult=true;buttons.Children.Add(new Button{Content="Cancel",IsCancel=true});buttons.Children.Add(save);panel.Children.Add(buttons);
    }
}
