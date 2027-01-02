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
public sealed record WidebandProfile(string Name,string Host,int Port,string TokenFile,string Mode="DetectorAndSamples",string Rate="Automatic",bool Packed=true,int CentreHz=0,int MainsHz=60,double? X=null,double? Y=null,double CorrectionDb=0,string? Id=null);

public partial class WidebandTab : UserControl
{
    internal static readonly (WidebandMode Mode,string Text)[] Modes=[(WidebandMode.DetectorAndSamples,"Detector and all samples"),(WidebandMode.Samples,"All samples"),(WidebandMode.DetectorAndBands,"Detector and bands"),(WidebandMode.Bands,"Bands"),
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
        Overview.Request=(names,mode)=>Run(()=>AskMany(names,mode));Overview.Sleeps=(names,seconds)=>Run(()=>AskMany(names,nameof(WidebandMode.Standby),seconds));Overview.Leave=names=>Run(async()=>{await api().Call("wideband_disconnect_many",new{names},timeoutSeconds:30);log(Count(names.Length,"node")+" disconnected");await Poll();});Overview.Forget=names=>Run(()=>{if(MessageBox.Show(Window.GetWindow(this)!,$"Remove {Count(names.Length,"node")} and the stored access tokens from this computer? Recordings are not changed.","Wideband nodes",MessageBoxButton.OKCancel,MessageBoxImage.Question)==MessageBoxResult.OK)RemoveNodes(names);return Task.CompletedTask;});
        Overview.Shared=(on,limit)=>Run(async()=>{budget=new(on,limit);Directory.CreateDirectory(folder);File.WriteAllText(BudgetFile,JsonSerializer.Serialize(budget));await Share();log(on?$"Bands of the strongest nodes in an alarm, up to {limit.ToString(CultureInfo.InvariantCulture)} Mbit/s for each Wi-Fi channel":"No bands added in an alarm");await Poll();});
        Overview.Opened=name=>{Nodes.SelectedItem=name;ShowOverview(false);_=Poll();};
    }
    /// <param name="startPython">Starts the SCF worker for a unit, a label and a whole sample rate.</param>
    public void Attach(Func<ApiClient> client,Action<string> events,string settingsFolder,Func<string,string,uint,Task> startPython)
    {
        api=client;log=events;folder=settingsFolder;python=startPython;
        try{if(File.Exists(ProfileFile))profiles=JsonSerializer.Deserialize<List<WidebandProfile>>(File.ReadAllBytes(ProfileFile))??[];}catch(Exception e) when(e is JsonException or IOException){log("Wideband nodes could not be loaded: "+e.Message);}
        try{if(File.Exists(BudgetFile))budget=JsonSerializer.Deserialize<WidebandBudget>(File.ReadAllBytes(BudgetFile))??new();budget.Check();}catch(Exception e) when(e is JsonException or IOException or ContractException){budget=new();log("The limit of the Wi-Fi channels could not be loaded: "+e.Message);}
        ShowProfiles(profiles.FirstOrDefault()?.Name);ShowOverview(profiles.Count>1);
    }
    private WidebandBudget budget=new();
    private string BudgetFile=>Path.Combine(folder,"wideband-budget.json");
    private Task Share()=>api().Call("wideband_budget",new{automatic=budget.Automatic,mbit_per_second=budget.Mbit,most=budget.Most});
    private string ProfileFile=>Path.Combine(folder,"wideband.json");
    /// <summary>Nodes that another program has connected are not saved, because their token is not known here.</summary>
    private void Save(){Directory.CreateDirectory(folder);File.WriteAllText(ProfileFile,JsonSerializer.Serialize(profiles.Where(p=>p.TokenFile!=""),new JsonSerializerOptions{WriteIndented=true}));}
    private void ShowProfiles(string? name){loading=true;Nodes.ItemsSource=profiles.Select(p=>p.Name).ToArray();loading=false;Nodes.SelectedItem=name;}
    private WidebandProfile? Current=>profiles.FirstOrDefault(p=>p.Name==Nodes.SelectedItem as string);
    /// <summary>Adds or replaces a node. The access token is copied into the settings folder.</summary>
    public void SaveNode(string name,string host,int port,string tokenFile,int mains,string? replaces=null,WidebandPlace? place=null,string? id=null)
    {
        place?.Check();Wire.Check(name.Length is >=1 and <=64 && host.Length>0 && port is >0 and <65536 && mains is 50 or 60,"enter a name, an address, a port, and 50 or 60 Hz");byte[] token=WidebandHub.ReadToken(tokenFile);
        var old=profiles.FirstOrDefault(p=>p.Name==(replaces??name));string copy=Path.Combine(folder,"tokens",string.Concat(name.Select(c=>char.IsAsciiLetterOrDigit(c)?c:'_'))+"-"+WidebandBands.UnitOf(name)[..6]+".txt");
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);File.WriteAllBytes(copy,token);
        var p=(old??new(name,host,port,copy)) with{Name=name,Host=host,Port=port,TokenFile=copy,MainsHz=mains,X=place?.X,Y=place?.Y,CorrectionDb=place?.CorrectionDb??0,Id=id??(old?.Host==host&&old.Port==port?old.Id:null)};int i=old is null?-1:profiles.IndexOf(old);if(i<0)profiles.Add(p);else profiles[i]=p;Save();ShowProfiles(name);
    }
    // ------------------------------------------------------------ nodes that are on the network
    private readonly HashSet<string> hidden=[];
    private WidebandFoundNode[] waiting=[];
    private long searched;
    private static WidebandFoundNode[] ReadFound(JsonElement reply)=>reply.GetProperty("found").EnumerateArray().Select(f=>new WidebandFoundNode(f.GetProperty("id").GetString()!,f.GetProperty("host").GetString()!,f.GetProperty("port").GetInt32(),f.GetProperty("board").GetString()!,f.GetProperty("has_client").GetBoolean(),f.GetProperty("name").ValueKind==JsonValueKind.String,f.GetProperty("token_file").GetString())).ToArray();
    /// <summary>A saved node without an identity gets it with the first connection, and is not new.</summary>
    private bool IsNew(WidebandFoundNode f)=>!f.Used&&!profiles.Any(p=>p.Id==f.Id||p.Id is null&&p.Host==f.Host&&p.Port==f.Port);
    private async Task Search()
    {
        if(searched!=0&&Stopwatch.GetElapsedTime(searched).TotalSeconds<2)return;searched=Stopwatch.GetTimestamp();
        waiting=ReadFound(await api().Call("wideband_find",new{})).Where(f=>IsNew(f)&&!hidden.Contains(f.Id)).ToArray();ShowFound();
    }
    private void ShowFound()
    {
        FoundBar.Visibility=waiting.Length>0&&archive is null?Visibility.Visible:Visibility.Collapsed;if(waiting.Length==0)return;
        FoundText.Text=waiting.Length==1?$"New node on the network: {waiting[0].Id} at {waiting[0].Host}":$"{waiting.Length} new nodes on the network";
    }
    private string Begin=>waiting.Length>0?"Press \"Add…\" to begin with what was found.":"Add a node with \"Node…\" to begin.";
    private void HideFound(object sender,RoutedEventArgs e){foreach(var f in waiting)hidden.Add(f.Id);waiting=[];ShowFound();}
    /// <summary>The nodes that are new, and which of the token files fits. Without files, those of the saved nodes are tried.</summary>
    public async Task<WidebandFoundNode[]> FindAsync(string[] files)
    {
        string[] all=files.Concat(profiles.Select(p=>p.TokenFile)).Where(f=>f!=""&&File.Exists(f)).Distinct().Take(256).ToArray();
        return ReadFound(all.Length==0?await api().Call("wideband_find",new{}):await api().Call("wideband_find",new{token_files=all})).Where(IsNew).ToArray();
    }
    /// <summary>Saves nodes that were found, and connects them. They stay in standby until Start.</summary>
    public async Task AddAsync(IReadOnlyList<(string Name,WidebandFoundNode Node)> chosen)
    {
        Wire.Check(chosen.Select(c=>c.Name).Concat(profiles.Select(p=>p.Name)).GroupBy(n=>n,StringComparer.OrdinalIgnoreCase).All(g=>g.Count()==1),"every node needs a name of its own");
        foreach(var (name,f) in chosen)SaveNode(name,f.Host,f.Port,f.TokenFile??throw new InvalidOperationException("No access token for "+name),profiles.FirstOrDefault()?.MainsHz??60,id:f.Id);
        waiting=waiting.Where(IsNew).ToArray();ShowFound();if(profiles.Count>1)ShowOverview(true);log(Count(chosen.Count,"node")+" added");await AskMany(chosen.Select(c=>c.Name).ToArray(),nameof(WidebandMode.Standby));
    }
    /// <summary>"Node 1", "Node 2" and so on, without the names that are taken.</summary>
    public string[] FreeNames(int count){var taken=profiles.Select(p=>p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);return Enumerable.Range(1,int.MaxValue).Select(i=>"Node "+i).Where(n=>!taken.Contains(n)).Take(count).ToArray();}
    private async void AddFound(object sender,RoutedEventArgs e)=>await Run(async()=>
    {
        var dialog=new WidebandFoundDialog(FindAsync,FreeNames,await FindAsync([])){Owner=Window.GetWindow(this)};if(dialog.ShowDialog()==true)await AddAsync(dialog.Chosen);
    });
    /// <summary>The service knows who a node is and where it is now. Both are kept for the next start.</summary>
    private void Learn(JsonElement nodes)
    {
        bool changed=false;
        foreach(var n in nodes.EnumerateArray())
        {
            string? id=n.GetProperty("id").GetString(),host=n.GetProperty("host").GetString();int port=n.GetProperty("port").GetInt32(),i=profiles.FindIndex(p=>p.Name==n.GetProperty("name").GetString());if(id is null||i<0)continue;
            var p=profiles[i];if(p.Id==id&&p.Host==host&&p.Port==port||p.Id is not null&&p.Id!=id||p.Id is null&&(p.Host!=host||p.Port!=port))continue;
            if(p.Id==id)log($"{p.Name} has a new address: {host}:{port}");profiles[i]=p with{Id=id,Host=host!,Port=port};changed=true;
        }
        if(changed)Save();
    }
    private static double? Number(JsonElement o,string key)=>o.GetProperty(key) is {ValueKind:JsonValueKind.Number} v?v.GetDouble():null;
    // ------------------------------------------------------------ all nodes
    /// <summary>The list of all nodes is shown instead of the plots of one.</summary>
    public bool OverviewShown=>Overview.Visibility==Visibility.Visible;
    public void ShowOverview(bool all)
    {
        Overview.Visibility=all?Visibility.Visible:Visibility.Collapsed;OverviewButton.Content=all?"One node":"All nodes";
        foreach(var x in new FrameworkElement[]{Nodes,ConnectButton,Mode,Rate,Packed,CentreLabel,Centre,StartButton,StopButton,SleepButton,ViewBar,Plots})x.Visibility=all?Visibility.Collapsed:Visibility.Visible;
    }
    private async void SwitchOverview(object sender,RoutedEventArgs e){ShowOverview(!OverviewShown);await Poll();}
    /// <summary>Forgets saved nodes. Only the app's own copies of the access tokens are deleted.</summary>
    public void RemoveNodes(string[] names)
    {
        string own=Path.Combine(Path.GetFullPath(folder),"tokens")+Path.DirectorySeparatorChar;
        foreach(var p in profiles.Where(p=>names.Contains(p.Name)).ToArray()){profiles.Remove(p);if(p.TokenFile!=""&&Path.GetFullPath(p.TokenFile).StartsWith(own,StringComparison.OrdinalIgnoreCase)&&profiles.All(q=>q.TokenFile!=p.TokenFile))File.Delete(p.TokenFile);}
        Save();ShowProfiles(profiles.Any(p=>p.Name==Nodes.SelectedItem as string)?Nodes.SelectedItem as string:profiles.FirstOrDefault()?.Name);log(Count(names.Length,"node")+" removed from the list");
    }
    private async Task AskMany(string[] names,string mode,int sleep=0)
    {
        if(names.Length==0)return;bool stop=mode==nameof(WidebandMode.Standby);
        if(!stop){foreach(string n in names){int i=profiles.FindIndex(p=>p.Name==n);if(i>=0)profiles[i]=profiles[i] with{Mode=mode};}Save();if(Current is {} c)Mode.SelectedIndex=Math.Max(0,Array.FindIndex(Modes,m=>m.Mode.ToString()==c.Mode));}
        var nodes=names.Select(n=>profiles.First(p=>p.Name==n)).Select(p=>new{name=p.Name,id=p.Id,host=p.Host,port=p.Port,token_file=p.TokenFile,mode,rate=p.Rate,packed=p.Packed,centre_hz=p.CentreHz,mains_hz=p.MainsHz,x_m=p.X,y_m=p.Y,correction_db=p.CorrectionDb,sleep_seconds=sleep}).ToArray();
        var reply=await api().Call("wideband_connect_many",new{nodes},timeoutSeconds:30);var bad=reply.GetProperty("problems").EnumerateArray().Select(x=>x.GetProperty("name")+": "+x.GetProperty("error")).ToArray();
        log($"{Count(names.Length-bad.Length,"node")}: {(sleep>0?"deep sleep, check-in every "+WidebandSleep.Interval(sleep)+",":stop?"standby":WidebandOverview.ModeText(mode))} requested");await Poll();
        if(bad.Length>0)throw new InvalidOperationException($"{Count(bad.Length,"node")} could not be asked:\n"+string.Join("\n",bad.Take(8))+(bad.Length>8?$"\nand {bad.Length-8} more":""));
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
        if(loading||StopButton is null)return;
        var mode=Modes[Math.Max(0,Mode.SelectedIndex)].Mode;Rate.IsEnabled=mode is WidebandMode.Samples or WidebandMode.DetectorAndSamples;Packed.IsEnabled=mode is not (WidebandMode.DetectorLines or WidebandMode.DetectorBrief);Centre.IsEnabled=mode!=WidebandMode.Samples;UpdateButtons();
    }
    private void UpdateButtons()
    {
        bool known=Node is {} n&&n.ValueKind==JsonValueKind.Object,running=known&&!InStandby(Node!.Value),same=false;
        if(running){var q=Node!.Value.GetProperty("request");var c=Chosen;same=q.GetProperty("mode").GetString()==c.Mode&&q.GetProperty("rate").GetString()==c.Rate&&q.GetProperty("packed").GetBoolean()==c.Packed&&q.GetProperty("centre_hz").GetInt32()==c.Centre;}
        ConnectButton.Content=known?"Disconnect":"Connect";ConnectButton.IsEnabled=Current is not null;
        StartButton.Content=running?"Apply":"Start";StartButton.IsEnabled=known&&!same;StopButton.IsEnabled=running;SleepButton.Content=Asleep?"Wake":"Sleep…";SleepButton.IsEnabled=known;
    }
    /// <summary>In deep sleep, or on the way there, because the user wants it.</summary>
    private bool Asleep=>Node is {ValueKind:JsonValueKind.Object} n&&WidebandSleep.Wanted(n);
    /// <summary>What the user asked for. The node confirms it with its own status.</summary>
    private static bool InStandby(JsonElement node)=>(node.TryGetProperty("request",out var q)?q:node).GetProperty("mode").GetString()==nameof(WidebandMode.Standby);
    private JsonElement? Node=>last is {} l&&l.TryGetProperty("node",out var n)?n:null;
    private void EditNode(object sender,RoutedEventArgs e)
    {
        var dialog=new WidebandNodeDialog(Current){Owner=Window.GetWindow(this)};if(dialog.ShowDialog()!=true)return;
        _=Run(async()=>
        {
            SaveNode(dialog.NodeName,dialog.Host,dialog.Port,dialog.TokenFile,dialog.Mains,dialog.Adds?null:Current?.Name,dialog.Place);log("Wideband node saved: "+dialog.NodeName);
            await PlaceAsync(dialog.NodeName);
        });
    }
    /// <summary>A connected node gets its new position at once. What it sends does not change.</summary>
    public async Task PlaceAsync(string name)
    {
        var p=profiles.First(x=>x.Name==name);var n=(await api().Call("wideband_overview",new{})).GetProperty("nodes").EnumerateArray().FirstOrDefault(x=>x.GetProperty("name").GetString()==name);
        if(n.ValueKind==JsonValueKind.Undefined||n.GetProperty("host").GetString()!=p.Host||n.GetProperty("port").GetInt32()!=p.Port)return;
        var q=(await api().Call("wideband_status",new{name})).GetProperty("nodes")[0].GetProperty("node").GetProperty("request");
        await api().Call("wideband_connect",new{name,id=p.Id,host=p.Host,port=p.Port,mode=q.GetProperty("mode").GetString(),rate=q.GetProperty("rate").GetString(),packed=q.GetProperty("packed").GetBoolean(),centre_hz=q.GetProperty("centre_hz").GetInt32(),mains_hz=q.GetProperty("mains_hz").GetInt32(),x_m=p.X,y_m=p.Y,correction_db=p.CorrectionDb,sleep_seconds=q.GetProperty("sleep_seconds").GetInt32()});await Poll();
    }
    private async void Connect(object sender,RoutedEventArgs e)=>await Run(Node is null?ConnectAsync:DisconnectAsync);
    private async void Start(object sender,RoutedEventArgs e)=>await Run(StartAsync);
    private async void Stop(object sender,RoutedEventArgs e)=>await Run(StopAsync);
    private void Sleep(object sender,RoutedEventArgs e){if(Asleep)_=Run(WakeAsync);else WidebandSleep.Choose(SleepButton,s=>_=Run(()=>SleepAsync(s)));}
    /// <summary>Deep sleep. The node checks in at this interval and sleeps on if nobody wants anything.</summary>
    public Task SleepAsync(int seconds)=>Ask(Current??throw new InvalidOperationException("Add a node first."),nameof(WidebandMode.Standby),$"deep sleep, check-in every {WidebandSleep.Interval(seconds)}",seconds);
    public Task WakeAsync()=>Ask(Current??throw new InvalidOperationException("Add a node first."),nameof(WidebandMode.Standby),"standby at the next check-in");
    /// <summary>Connects and leaves the node in standby.</summary>
    public Task ConnectAsync()=>Ask(Current??throw new InvalidOperationException("Add a node first."),nameof(WidebandMode.Standby),"connecting, standby");
    public Task StopAsync()=>Ask(Current??throw new InvalidOperationException("Add a node first."),nameof(WidebandMode.Standby),"stopped, back to standby");
    private async Task Ask(WidebandProfile p,string mode,string text,int sleep=0)
    {
        await api().Call("wideband_connect",new{name=p.Name,id=p.Id,host=p.Host,port=p.Port,token_file=p.TokenFile,mode,rate=p.Rate,packed=p.Packed,centre_hz=p.CentreHz,mains_hz=p.MainsHz,x_m=p.X,y_m=p.Y,correction_db=p.CorrectionDb,sleep_seconds=sleep});log($"{p.Name}: {text}");await Poll();
    }
    /// <summary>Starts the chosen mode, or changes to it.</summary>
    public async Task StartAsync()
    {
        if(Current is not {} p)throw new InvalidOperationException("Add a node first.");var c=Chosen;if(c.Centre is not (0 or >=10 and <=195_000))throw new InvalidOperationException("The centre must be 0 (setting of the node) or a whole number from 10 to 195000 Hz.");
        profiles[profiles.IndexOf(p)]=p=p with{Mode=c.Mode,Rate=c.Rate,Packed=c.Packed,CentreHz=c.Centre};Save();
        await Ask(p,p.Mode,$"{Modes[Mode.SelectedIndex].Text} requested from {p.Host}:{p.Port}");
    }
    private async Task DisconnectAsync(){if(Current is {} p){await api().Call("wideband_disconnect",new{name=p.Name},timeoutSeconds:15);log(p.Name+": disconnected");last=null;await Poll();}}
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
            var status=await api().Call("wideband_overview",new{});var r=status.GetProperty("recording");recording=r.ValueKind==JsonValueKind.Object&&r.GetProperty("state").GetString() is "recording" or "draining";RecordButton.Content=recording?"Stop recording":"Start recording…";
            if(budget.Automatic&&!status.GetProperty("budget").GetProperty("set").GetBoolean())await Share(); // a service that has just started
            Learn(status.GetProperty("nodes"));ShowAlarm(status);if(archive is not null||!shown)return;
            await Search();
            var names=profiles.Select(p=>p.Name).ToHashSet();var others=status.GetProperty("nodes").EnumerateArray().Where(x=>!names.Contains(x.GetProperty("name").GetString()!)).Select(x=>new WidebandProfile(x.GetProperty("name").GetString()!,x.GetProperty("host").GetString()!,x.GetProperty("port").GetInt32(),"",Id:x.GetProperty("id").GetString(),X:Number(x,"x_m"),Y:Number(x,"y_m"),CorrectionDb:Number(x,"correction_db")??0)).ToArray();
            if(others.Length>0){if(profiles.Count==0&&others.Length>1)ShowOverview(true);profiles.AddRange(others);ShowProfiles(Nodes.SelectedItem as string??others[0].Name);} // connected by another program
            if(OverviewShown)
            {
                var sources=await api().Call("wideband_sources",new{});if(!OverviewShown||archive is not null)return;
                Overview.Update(profiles.Select(p=>p.Name),status.GetProperty("nodes"));Overview.ShowSources(sources,status.GetProperty("nodes"));Overview.ShowBudget(status.GetProperty("budget"));var (text,attention)=Overview.Summary();Link.Text=profiles.Count==0?Begin:text;Link.Foreground=attention?Brushes.DarkGoldenrod:Brushes.DarkSlateGray;
                Details.Text=RecordText(r);Details.Foreground=Failed(r)?Brushes.Firebrick:WidebandPlot.Frozen("#5D6B7E");return;
            }
            var mine=status.GetProperty("nodes").EnumerateArray().FirstOrDefault(x=>x.GetProperty("name").GetString()==Current?.Name);
            if(mine.ValueKind==JsonValueKind.Undefined){last=null;UpdateButtons();Link.Text=Current is null?Begin:"Not connected";Link.Foreground=Brushes.DarkSlateGray;Details.Text=RecordText(r);if(!paused)foreach(var p in new[]{Wave,Motor,Speed,Score,Queue})p.Data=null;return;}
            string wanted=Current!.Name;var view=await api().Call("wideband_view",new{name=wanted,seconds=Seconds,axis=Axis.SelectedIndex,spectrum=Wanted});if(Current?.Name!=wanted||archive is not null||OverviewShown)return; // a recording was opened meanwhile
            last=view;UpdateButtons();LinkText(view.GetProperty("node"),r);if(!paused&&InStandby(view.GetProperty("node"))){foreach(var p in new[]{Motor,Speed,Score,Queue})p.Data=null;Scf.Data=null;ScfText.Text="";Wave.Data=new("a) Samples","","",-1,0,[],Lanes:true,Empty:WidebandSleep.Of(view.GetProperty("node")) is {} asleep?asleep.Text+". The node measures nothing until Start.":"Standby. Press Start to measure.");return;}
            if(!paused)Show(view);if(Spectrum.SelectedIndex==2&&!paused)await ShowScf(view);
        }
        catch(Exception e) when(e is IOException or System.Net.Sockets.SocketException or OperationCanceledException or ContractException)
        {ShowAlarm(null);if(archive is not null)return;last=null;Link.Text="Service unavailable or not up to date: "+e.Message;Link.Foreground=Brushes.Firebrick;Details.Text="";UpdateButtons();}
        finally{polling=false;}
    }
    /// <summary>Always the live state, also with paused plots and during a replay. An alarm of any node comes first.</summary>
    private void ShowAlarm(JsonElement? status)
    {
        var nodes=status?.GetProperty("nodes").EnumerateArray().Where(n=>n.GetProperty("connected").GetBoolean()).ToArray()??[];
        string Name(JsonElement n)=>n.GetProperty("name").GetString()!;var alarms=nodes.Where(n=>n.GetProperty("alarm").ValueKind==JsonValueKind.True).Select(Name).ToArray();
        var mine=nodes.FirstOrDefault(n=>Name(n)==Current?.Name);var sleeping=status?.GetProperty("nodes").EnumerateArray().Where(n=>WidebandSleep.Of(n) is {Trouble:false}).Select(Name).ToArray()??[];
        bool all=OverviewShown&&archive is null;string many=alarms.Length>3?$"{alarms.Length} nodes":string.Join(", ",alarms);int detect=nodes.Count(n=>!InStandby(n)&&n.GetProperty("alarm").ValueKind is JsonValueKind.True or JsonValueKind.False),saved=Math.Max(profiles.Count,nodes.Length);
        if(alarms.Length>0)Badge(!all&&alarms.Contains(Current?.Name)&&archive is null?"ALARM":"ALARM "+many,"#B3261E");
        else if(all?nodes.Length==0&&sleeping.Length>0:sleeping.Contains(Current?.Name))Badge("ASLEEP","#8894A5");
        else if(all&&nodes.Length==0)Badge("NO DATA","#8894A5");
        else if(all&&nodes.All(InStandby))Badge("STANDBY","#8894A5");
        else if(all)Badge(detect==saved?"No alarm":$"{detect} of {saved} detect",detect==saved?"#2E7D4F":"#9A6700"); // green only if every node guards
        else if(mine.ValueKind==JsonValueKind.Undefined)Badge("NO DATA","#8894A5");
        else if(InStandby(mine))Badge("STANDBY","#8894A5");
        else if(mine.GetProperty("alarm").ValueKind==JsonValueKind.False)Badge("No alarm","#2E7D4F");else Badge("No detector","#8894A5");
        AlarmBox.ToolTip=AlarmText.Text is "STANDBY" or "ASLEEP"?"The node measures nothing and detects nothing until Start":alarms.Length>0?"Alarm: "+string.Join(", ",alarms):"Live state of the connected nodes";AlarmChanged?.Invoke(many);
    }
    private void Badge(string text,string color){AlarmText.Text=text;AlarmBox.Background=WidebandPlot.Frozen(color);}
    private static string N(double v,string f="N0")=>v.ToString(f,CultureInfo.InvariantCulture);
    private static string Count(int n,string word)=>N(n)+" "+word+(n==1?"":"s");
    public static string Cause(string cause)=>string.Join(" and ",cause.Split('+').Select(c=>c switch{"gateway"=>"dropped by the node","fpga"=>"skipped by the FPGA","adc"=>"ADC restarted","restart"=>"stream restarted","reload"=>"node restarted","backwards"=>"sample count went back",_=>c}));
    private static string RecordText(JsonElement r)=>r.ValueKind!=JsonValueKind.Object?"Not recording":r.GetProperty("state").GetString() switch
    {
        "recording"=>$"Recording {TimeSpan.FromSeconds(r.GetProperty("seconds").GetDouble()):hh\\:mm\\:ss}, {N(r.GetProperty("bytes").GetDouble()/1e6)} MB, {Free(r)}",
        "faulted"=>"RECORDING FAILED: "+string.Join("; ",r.GetProperty("errors").EnumerateArray().Select(x=>x.GetString())),"complete"=>"Last recording complete",var s=>"Recording: "+s
    };
    private static bool Failed(JsonElement r)=>r.ValueKind==JsonValueKind.Object&&r.GetProperty("state").GetString()=="faulted";
    private static string Free(JsonElement r){try{return N(new DriveInfo(Path.GetPathRoot(r.GetProperty("directory").GetString())!).AvailableFreeSpace/1e9)+" GB free";}catch(Exception e) when(e is IOException or ArgumentException){return "free space unknown";}}
    private void LinkText(JsonElement n,JsonElement record)
    {
        bool connected=n.GetProperty("connected").GetBoolean();double V(JsonElement o,string k)=>o.TryGetProperty(k,out var v)&&v.ValueKind==JsonValueKind.Number?v.GetDouble():0;var g=n.GetProperty("gateway");var power=n.GetProperty("power");bool standby=InStandby(n),state=g.ValueKind==JsonValueKind.Object;
        bool weak=false;string Signal(double dbm){weak=dbm<WidebandOverview.WeakBelow(n.GetProperty("request").GetProperty("mode").GetString()!,n.GetProperty("bands_by_service").GetBoolean());return $"signal {N(dbm)} dBm"+(weak?", WEAK for this mode":"");}
        var parts=new List<string>();var sleep=WidebandSleep.Of(n);
        if(sleep is {} z)
        {
            parts.Add(z.Text);var s=n.GetProperty("sleep");parts.Add("every "+WidebandSleep.Interval(s.GetProperty("seconds").GetInt32()));
            if(s.GetProperty("last_check_in").ValueKind==JsonValueKind.String)parts.Add($"last at {WidebandSleep.Time(s.GetProperty("last_check_in"))}, {Count(s.GetProperty("check_ins").GetInt32(),"check-in")} so far");
        }
        else if(!connected)parts.Add(char.ToUpper(n.GetProperty("status").GetString()![0])+n.GetProperty("status").GetString()![1..]+(n.GetProperty("problem").GetString() is {Length:>0} why?": "+why:"")+(n.GetProperty("age_seconds").ValueKind==JsonValueKind.Number?$". Last data {N(V(n,"age_seconds"),"F0")} s ago":""));
        else if(standby)
        {
            parts.Add("Standby");
            if(power.ValueKind==JsonValueKind.Object){parts.Add(Signal(V(power,"rssi")));parts.Add(power.GetProperty("asleep").GetBoolean()?"FPGA and ADC asleep":V(power,"count")<2?"going to sleep":"FPGA not asleep");parts.Add($"status {N(V(power,"age_seconds"))} s ago");}
        }
        else
        {
            double rate=V(n,"mbit_per_second");parts.Add(rate<.1?N(rate*1000)+" kbit/s":N(rate,"F1")+" Mbit/s");if(state&&n.GetProperty("request").GetProperty("mode").GetString()!.EndsWith("Samples"))parts.Add(g.GetProperty("half").GetBoolean()?"HALF RATE":"full rate");if(n.GetProperty("bands_by_service").GetBoolean())parts.Add("with bands because of the alarm");
            if(state)parts.Add(Signal(V(g,"rssi")));if(state)parts.Add($"queue {N(V(g,"queued"))} of {N(V(g,"limit"))}");if(n.GetProperty("delay_ms").ValueKind==JsonValueKind.Number)parts.Add($"delay +{N(V(n,"delay_ms"))} ms");
        }
        double gaps=V(n,"gaps");var lost=n.GetProperty("last_gap");if(!standby)parts.Add(gaps==0?"no gaps":$"{N(gaps)} gap{(gaps==1?"":"s")}"+(lost.ValueKind==JsonValueKind.Object?$", last: {(lost.GetProperty("ms").ValueKind==JsonValueKind.Number?N(lost.GetProperty("ms").GetDouble(),"N1")+" ms, ":"")}{Cause(lost.GetProperty("cause").GetString()!)}":""));
        Link.Text=string.Join("  ·  ",parts);Link.Foreground=sleep is {Trouble:false}?Brushes.DarkSlateGray:!connected?Brushes.Firebrick:standby&&!weak?Brushes.DarkSlateGray:gaps>0||weak||state&&g.GetProperty("half").GetBoolean()?Brushes.DarkGoldenrod:Brushes.SeaGreen;
        var more=new List<string>{RecordText(record)+(standby&&recording?" (no samples in standby)":"")};if(connected&&SensorText(power) is {Length:>0} sensors)more.Add(sensors);
        if(n.GetProperty("detector").ValueKind==JsonValueKind.False)more.Add("This node has no detector");else if(n.GetProperty("spectra").ValueKind==JsonValueKind.False)more.Add("The FPGA image of this node computes no spectra, so the detector cannot run beside all samples");
        if(V(n,"lost_connections")>0)more.Add($"link lost {Count((int)V(n,"lost_connections"),"time")}");if(V(n,"damaged_records")>0)more.Add($"{N(V(n,"damaged_records"))} damaged records");if(V(n,"missing_reports")>0)more.Add($"{N(V(n,"missing_reports"))} reports missing");
        if(state){more.Add($"node: dropped {N(V(g,"dropped"))} blocks, {N(V(g,"memory_kb"))} kB free"+(V(g,"refused")>0?$", {(V(g,"refused")>=255?"255 or more":N(V(g,"refused")))} memory requests failed":""));}
        Details.Text=string.Join("  ·  ",more);Details.Foreground=Failed(record)?Brushes.Firebrick:WidebandPlot.Frozen("#5D6B7E");
        foreach(ComboBoxItem i in Mode.Items){var m=(WidebandMode)i.Tag;bool detects=new WidebandRequest(m).Detects;i.IsEnabled=!(detects&&n.GetProperty("detector").ValueKind==JsonValueKind.False)&&!(m==WidebandMode.DetectorAndSamples&&n.GetProperty("spectra").ValueKind==JsonValueKind.False);}
    }
    /// <summary>Supply and climate of boards that measure them.</summary>
    private static string SensorText(JsonElement power)
    {
        if(power.ValueKind!=JsonValueKind.Object)return "";var parts=new List<string>();
        if(power.GetProperty("supply") is {ValueKind:JsonValueKind.Array} supply)foreach(var r in supply.EnumerateArray())parts.Add($"{r.GetProperty("name").GetString() switch{"input"=>"input","fpga"=>"FPGA board",_=>"gateway"}} {N(r.GetProperty("volts").GetDouble(),"F2")} V, {N(r.GetProperty("amperes").GetDouble()*1000)} mA");
        if(power.GetProperty("celsius").ValueKind==JsonValueKind.Number)parts.Add($"{N(power.GetProperty("celsius").GetDouble(),"F1")} °C, {N(power.GetProperty("humidity").GetDouble())}% humidity");
        return string.Join("  ·  ",parts);
    }
    private static double[] Vector(JsonElement a)=>a.EnumerateArray().Select(x=>x.GetDouble()).ToArray();
    /// <summary>Draws a view. The same for live data and recordings.</summary>
    public void Show(JsonElement reply)
    {
        var v=reply.GetProperty("view");bool volts=Units.SelectedIndex==1;double scale=volts?WidebandWire.FullScaleOf(v)/8388608*1e6:1,shift=20*Math.Log10(scale);string unit=volts?"µV":"codes",level=volts?"dB re 1 µV":"dB re 1 code";string axis="XYZ"[Math.Max(0,Axis.SelectedIndex)].ToString();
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
        var (sx,sy)=Broken(st,Vector(h.GetProperty("score")),1.6);var (qx,qy)=Broken(qt,Vector(h.GetProperty("queued")),1.6);int limit=h.GetProperty("limit").GetInt32();
        Score.Data=new((full?"c":"d")+") Detector score"+now,"Time (s)","",-WidebandView.HistorySeconds,0,[new("Score",Brushes.RoyalBlue,sx,sy)],0,50,Empty:"No reports. This mode has no detector, or none have arrived yet.");
        Queue.Data=new((full?"d":"e")+") Queue on the node","Time (s)","Blocks",-WidebandView.HistorySeconds,0,[new("Queue",WidebandPlot.Frozen("#7FA6DC"),qx,qy,Fill:true)],0,limit,Limit:(limit/4.0,$"half rate from {limit/4}"));
        static string Time(int _)=>"Time before the newest sample (ms)";
    }
    /// <summary>Interrupts a line where nothing arrived, as in standby. Short reports come once a second.</summary>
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
        playing=false;PlayButton.Content="Play";ShowOverview(false);OverviewButton.Visibility=Visibility.Collapsed;ReplayBar.Visibility=LiveButton.Visibility=Visibility.Visible;archive=a;ShowFound();position=0;loading=true;Tracks.ItemsSource=a.Tracks;Tracks.SelectedIndex=0;loading=false;TrackChanged(this,null);log("Wideband recording opened: "+directory);await DrawReplay();
    }
    private void BackToLive(object sender,RoutedEventArgs e){archive=null;playing=false;ReplayBar.Visibility=LiveButton.Visibility=Visibility.Collapsed;OverviewButton.Visibility=Visibility.Visible;_=Poll();}
    private async void TrackChanged(object sender,SelectionChangedEventArgs? e)
    {
        if(loading||archive is not {} a||Track is not {} t)return;loading=true;Seek.Maximum=Math.Max(.1,t.Seconds);
        double wanted=e?.RemovedItems is {Count:>0} r&&r[0] is WidebandTrack before&&before.At(position) is {} same?t.PositionOf(same)??1:1;Seek.Value=position=Math.Min(t.Seconds,wanted);loading=false; // the same moment at another node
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
                    var view=new WidebandView();view.Begin(t.Rate,t.Axes,t.FullScale);ulong shown=0;foreach(var (_,x) in a.Read(t,at-WidebandView.KeepSeconds,at)){if(x is WidebandReport early&&t.Ahead.Any(y=>y.Report.First==early.First))continue;if(x is WidebandReport r)shown=r.First;view.Add(x,double.NaN);}
                    // After an outage the reports arrive before the samples. Each is shown at its own time.
                    if(t.Ahead.LastOrDefault(y=>y.Position<=at&&y.Position>at-WidebandView.KeepSeconds).Report is {} late&&late.First>shown)view.Add(late,double.NaN);
                    view.Load(t.Scores.Where(s=>s.Time>=at-WidebandView.HistorySeconds&&s.Time<=at),t.Queue.Where(s=>s.Time>=at-WidebandView.HistorySeconds&&s.Time<=at));return JsonSerializer.SerializeToElement(new{view=view.Snapshot(seconds,axis,wanted,at)});
                });
                if(archive!=a)return;
                Show(reply);loading=true;Seek.Value=at;loading=false;ReplayPosition.Text=$"{N(at,"F2")} of {N(t.Seconds,"F2")} s"+(t.At(at) is {} moment?$"  ·  {moment.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.ff",CultureInfo.InvariantCulture)}":"");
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
    private readonly TextBox name=new(),host=new(),port=new(),token=new(),x=new(),y=new(),correction=new();
    private readonly ComboBox mains=new(){ItemsSource=new[]{"60 Hz","50 Hz"}};
    private readonly CheckBox add=new(){Content="Add as a new node",Margin=new Thickness(3,8,3,3)};
    public string NodeName=>name.Text.Trim();
    public string Host=>host.Text.Trim();
    public int Port=>int.TryParse(port.Text,out int p)?p:0;
    public string TokenFile=>token.Text.Trim();
    public int Mains=>mains.SelectedIndex==1?50:60;
    public bool Adds=>add.IsChecked==true;
    /// <summary>Null if both fields are empty.</summary>
    public WidebandPlace? Place=>x.Text.Trim()==""&&y.Text.Trim()==""?null:new(Value(x),Value(y),correction.Text.Trim()==""?0:Value(correction));
    private static double Value(TextBox b){Wire.Check(double.TryParse(b.Text.Trim(),NumberStyles.Float,CultureInfo.InvariantCulture,out double v),"enter x and y in metres, for example 12.5, or leave both empty");return v;}
    public WidebandNodeDialog(WidebandProfile? p)
    {
        Title="Wideband node";Width=560;SizeToContent=SizeToContent.Height;WindowStartupLocation=WindowStartupLocation.CenterOwner;ResizeMode=ResizeMode.NoResize;var panel=new StackPanel{Margin=new Thickness(18)};Content=panel;
        if(p?.Id is {} id)panel.Children.Add(new TextBlock{Text="Identity: "+id+". The node is found again if its address changes.",TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,0,0,8)});
        name.Text=p?.Name??"Node 1";host.Text=p?.Host??"";port.Text=(p?.Port??WidebandWire.Port).ToString();token.Text=p?.TokenFile??"";mains.SelectedIndex=p?.MainsHz==50?1:0;string N(double? v)=>v?.ToString(CultureInfo.InvariantCulture)??"";x.Text=N(p?.X);y.Text=N(p?.Y);correction.Text=N(p?.CorrectionDb??0);
        foreach(var (label,box) in new (string,UIElement)[]{("Name",name),("Address of the node",host),("Port",port),("Mains frequency for the detector",mains)}){panel.Children.Add(new TextBlock{Text=label});panel.Children.Add(box);}
        panel.Children.Add(new TextBlock{Text="Access token file. Its 32 characters are copied into your local application data and never shown or recorded.",TextWrapping=TextWrapping.Wrap});
        var row=new DockPanel();var browse=new Button{Content="Browse…"};DockPanel.SetDock(browse,Dock.Right);browse.Click+=(_,_)=>{var o=new OpenFileDialog{Title="Access token of the node",Filter="Text file|*.txt|All files|*.*"};if(o.ShowDialog(this)==true)token.Text=o.FileName;};row.Children.Add(browse);row.Children.Add(token);panel.Children.Add(row);
        panel.Children.Add(new TextBlock{Text="Position for the map (optional): x and y in metres, and a correction in dB if the coils of this node are less sensitive",TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,8,0,0)});
        var place=new System.Windows.Controls.Primitives.UniformGrid{Rows=1};foreach(var b in new[]{x,y,correction})place.Children.Add(b);panel.Children.Add(place);
        if(p is not null)panel.Children.Add(add);
        var buttons=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right};var save=new Button{Content="Save",IsDefault=true};save.Click+=(_,_)=>DialogResult=true;buttons.Children.Add(new Button{Content="Cancel",IsCancel=true});buttons.Children.Add(save);panel.Children.Add(buttons);
    }
}
