using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MultiNodeDAQ.Protocol;
namespace MultiNodeDAQ.Desktop;

/// <summary>One node in the list. Its texts change in place, so that selection and position stay.</summary>
public sealed partial class WidebandRow(string name) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public string Name {get;}=name;
    /// <summary>"Node 10" comes after "Node 2".</summary>
    internal string Key {get;}=Digits().Replace(name,m=>m.Value.PadLeft(20,'0'));
    [GeneratedRegex("[0-9]+")] private static partial Regex Digits();
    public string State {get;private set;}="Not connected";
    public string Alarm {get;private set;}="";
    public string Score {get;private set;}="";
    public string Motor {get;private set;}="";
    public string Signal {get;private set;}="";
    public string Rate {get;private set;}="";
    public string Gaps {get;private set;}="";
    public string Last {get;private set;}="";
    public bool IsAlarm {get;private set;}
    public bool IsTrouble {get;private set;}
    public bool IsWeak {get;private set;}
    public bool HasGaps {get;private set;}
    /// <summary>The service holds a connection or tries to get one.</summary>
    internal bool Known {get;private set;}
    internal bool Connected {get;private set;}
    internal bool Standby {get;private set;}
    /// <summary>In deep sleep or on the way there, because the user wants it.</summary>
    internal bool Sleeps {get;private set;}
    internal bool Detects {get;private set;}
    /// <summary>The service has added the bands for an alarm.</summary>
    internal bool Extra {get;private set;}
    internal string Mode {get;private set;}="";
    internal double Mbit {get;private set;}
    /// <summary>A node stays at the top for a while after its alarm, or the list would jump.</summary>
    public int Group {get;private set;}=3;
    internal void Update(JsonElement? row)
    {
        string before=string.Join('\n',State,Alarm,Score,Motor,Signal,Rate,Gaps,Last,IsAlarm,IsTrouble,IsWeak);
        if(row is not {} n){Known=Connected=Standby=Sleeps=Detects=Extra=IsAlarm=IsTrouble=IsWeak=HasGaps=false;State="Not connected";Mode=Alarm=Score=Motor=Signal=Rate=Gaps=Last="";Mbit=0;Group=3;}
        else
        {
            double? V(string k)=>n.GetProperty(k) is {ValueKind:JsonValueKind.Number} v?v.GetDouble():null;string F(double? v,string f="N0")=>v?.ToString(f,CultureInfo.InvariantCulture)??"";string status=n.GetProperty("status").GetString()!,problem=n.GetProperty("problem").GetString()!;
            Known=true;Connected=n.GetProperty("connected").GetBoolean();Mode=n.GetProperty("mode").GetString()!;Standby=Mode==nameof(WidebandMode.Standby);Extra=n.GetProperty("bands_by_service").GetBoolean();IsAlarm=Connected&&n.GetProperty("alarm").ValueKind==JsonValueKind.True;Detects=Connected&&!Standby&&n.GetProperty("alarm").ValueKind is JsonValueKind.True or JsonValueKind.False;
            var sleep=WidebandSleep.Of(n);Sleeps=WidebandSleep.Wanted(n);
            IsTrouble=sleep?.Trouble??(!Connected&&(problem!=""||V("age_seconds")>0));State=sleep is {} s?s.Text:!Connected?Capital(status)+(problem==""?"":": "+problem):Standby?"Standby":WidebandOverview.ModeText(Mode)+(Extra?" + bands now":"");
            double? since=V("alarm_age_seconds");Alarm=IsAlarm?"ALARM"+(n.GetProperty("alarm_began") is {ValueKind:JsonValueKind.String} b?" "+b.GetDateTimeOffset().ToLocalTime().ToString("HH:mm:ss.f",CultureInfo.InvariantCulture):""):since is {} a?"last "+Ago(a)+" ago":Detects?"no":"";Score=Connected&&!Standby?F(V("score")):"";Motor=Connected&&!Standby?F(V("motor_hz")):"";
            IsWeak=Connected&&V("rssi")<WidebandOverview.WeakBelow(Mode,Extra);Signal=Connected?F(V("rssi"))+(IsWeak?"  weak":""):"";Mbit=V("mbit_per_second")??0;Rate=!Connected||Standby?"":WidebandOverview.RateText(Mbit);HasGaps=!Standby&&V("gaps")>0;Gaps=Connected&&!Standby?F(V("gaps")):"";
            Last=V("age_seconds") is {} age?age<2?"now":Ago(age):"";Group=IsAlarm||since<10?0:IsTrouble?1:2;
        }
        if(before!=string.Join('\n',State,Alarm,Score,Motor,Signal,Rate,Gaps,Last,IsAlarm,IsTrouble,IsWeak))PropertyChanged?.Invoke(this,new(null));
    }
    private static string Capital(string s)=>s==""?s:char.ToUpperInvariant(s[0])+s[1..];
    private static string Ago(double s)=>s<60?$"{s:F0} s":s<3600?$"{s/60:F0} min":$"{s/3600:F0} h";
}

/// <summary>A source that one or several nodes hear, as shown in the list.</summary>
public sealed record WidebandSourceRow(int Number,string Since,string Duration,string Motor,string Position,string Nodes,bool Current);

/// <summary>List of all nodes, with start and stop for all or for the selected ones. Made for any number of nodes.</summary>
public partial class WidebandOverview : UserControl
{
    private readonly ObservableCollection<WidebandRow> rows=[];
    private readonly Dictionary<string,WidebandRow> byName=[];
    private bool busy;
    /// <summary>Connects, or changes the mode of, these nodes. Mode Standby stops them.</summary>
    internal Func<string[],string,Task> Request {get;set;}=(_,_)=>Task.CompletedTask;
    /// <summary>Sends these nodes into deep sleep, with the interval in seconds.</summary>
    internal Func<string[],int,Task> Sleeps {get;set;}=(_,_)=>Task.CompletedTask;
    internal Func<string[],Task> Leave {get;set;}=_=>Task.CompletedTask;
    internal Func<string[],Task> Forget {get;set;}=_=>Task.CompletedTask;
    public Action<string> Opened {get;set;}=_=>{};
    public IReadOnlyList<WidebandRow> Rows=>rows;
    public WidebandOverview()
    {
        InitializeComponent();foreach(var (m,text) in WidebandTab.Modes)ManyMode.Items.Add(new ComboBoxItem{Content=text,Tag=m});ManyMode.SelectedIndex=Array.FindIndex(WidebandTab.Modes,m=>m.Mode==WidebandMode.DetectorLines);Grid.ItemsSource=rows;UpdateButtons();
    }
    internal static string ModeText(string mode)=>WidebandTab.Modes.FirstOrDefault(m=>m.Mode.ToString()==mode).Text??mode;
    internal static string RateText(double mbit)=>mbit<.1?(mbit*1000).ToString("N0",CultureInfo.InvariantCulture)+" kbit/s":mbit.ToString("N1",CultureInfo.InvariantCulture)+" Mbit/s";
    internal static double WeakBelow(string mode,bool bands)=>new WidebandRequest(bands?WidebandMode.DetectorAndBands:Enum.Parse<WidebandMode>(mode)).WeakBelow;
    /// <summary>Whether the service adds bands in an alarm, and the limit for each channel in Mbit/s.</summary>
    internal Func<bool,double,Task> Shared {get;set;}=(_,_)=>Task.CompletedTask;
    private double limit=20;
    private void ShareChanged(object sender,RoutedEventArgs e)
    {
        bool good=double.TryParse(Limit.Text,NumberStyles.Float,CultureInfo.InvariantCulture,out double v)&&v is >=1 and <=1000;
        if(!good)Limit.Text=limit.ToString(CultureInfo.InvariantCulture);if(sender==Limit&&(!good||v==limit))return;
        if(good)limit=v;bool on=Share.IsChecked==true;Act(()=>Shared(on,limit));
    }
    internal void ShowBudget(JsonElement b)
    {
        if(!busy){Share.IsChecked=b.GetProperty("automatic").GetBoolean();limit=b.GetProperty("mbit_per_second").GetDouble();if(!Limit.IsKeyboardFocused)Limit.Text=limit.ToString(CultureInfo.InvariantCulture);}
        var used=b.GetProperty("channels").EnumerateArray().Where(c=>c.GetProperty("channel").GetInt32()>0).Select(c=>(Number:c.GetProperty("channel").GetInt32(),Mbit:c.GetProperty("mbit_per_second").GetDouble(),Bands:c.GetProperty("bands").EnumerateArray().Select(x=>x.GetString()).ToArray())).ToArray();
        Channels.Text=string.Join("  ·  ",used.Select(c=>$"Channel {c.Number}: {c.Mbit.ToString("N1",CultureInfo.InvariantCulture)} of {limit.ToString(CultureInfo.InvariantCulture)} Mbit/s"+(c.Bands.Length>0?", bands from "+string.Join(" and ",c.Bands):"")));
        Channels.Foreground=WidebandPlot.Frozen(used.Any(c=>c.Mbit>limit)?"#8A5A00":"#5D6B7E");
    }
    /// <param name="known">Names of the saved nodes, also those that are not connected.</param>
    public void Update(IEnumerable<string> known,JsonElement nodes)
    {
        var live=nodes.EnumerateArray().ToDictionary(n=>n.GetProperty("name").GetString()!);var wanted=known.Concat(live.Keys).ToHashSet();
        foreach(string gone in byName.Keys.Where(n=>!wanted.Contains(n)).ToArray()){rows.Remove(byName[gone]);byName.Remove(gone);}
        foreach(string n in wanted){if(!byName.TryGetValue(n,out var r)){byName[n]=r=new(n);rows.Add(r);}r.Update(live.TryGetValue(n,out var x)?x:null);}
        var order=rows.OrderBy(r=>r.Group).ThenBy(r=>r.Key,StringComparer.OrdinalIgnoreCase).ToArray();var chosen=Grid.SelectedItems.Cast<WidebandRow>().ToArray();bool moved=false;
        for(int i=0;i<order.Length;i++)if(rows[i]!=order[i]){rows.Move(rows.IndexOf(order[i]),i);moved=true;}
        if(moved)foreach(var r in chosen)if(!Grid.SelectedItems.Contains(r))Grid.SelectedItems.Add(r);
        UpdateButtons();
    }
    /// <summary>Sources that nodes hear now come first, then the last ones. The map needs the positions of two nodes.</summary>
    public void ShowSources(JsonElement s,JsonElement nodes)
    {
        static double? V(JsonElement o,string k)=>o.GetProperty(k) is {ValueKind:JsonValueKind.Number} v?v.GetDouble():null;string F(double v,string f="0")=>v.ToString(f,CultureInfo.InvariantCulture);
        var list=new List<WidebandSourceRow>();var drawn=new List<MapSource>();
        foreach(string kind in new[]{"current","ended"})foreach(var one in s.GetProperty(kind).EnumerateArray())
        {
            var x=one.GetProperty("source");bool now=kind=="current";int id=x.GetProperty("id").GetInt32();
            string position=x.GetProperty("evenly_strong").GetBoolean()?"equal, far away?":V(x,"x_m") is {} px&&V(x,"y_m") is {} py&&V(x,"radius_m") is {} r?$"{F(px)}, {F(py)}  \u00b1 {F(r)}":"";
            string heard=now?string.Join(", ",x.GetProperty("nodes").EnumerateArray().Select((n,i)=>n.GetProperty("name").GetString()+(i==0?"":$" ({F(n.GetProperty("level_db").GetDouble())} dB)"))):string.Join(", ",one.GetProperty("all_nodes").EnumerateArray().Select(n=>n.GetString()));
            list.Add(new(id,x.GetProperty("began") is {ValueKind:JsonValueKind.String} b?b.GetDateTimeOffset().ToLocalTime().ToString("HH:mm:ss.f",CultureInfo.InvariantCulture):"",F(one.GetProperty("seconds").GetDouble())+" s",V(x,"motor_hz") is {} m?F(m):"",now?position:"",heard.Replace("-","\u2212"),now));
            var path=one.GetProperty("path").EnumerateArray().Select(p=>new Point(p[1].GetDouble(),p[2].GetDouble())).ToArray();if(path.Length>0&&drawn.Count<8)drawn.Add(new("Source "+id,path,V(x,"radius_m")??0,now&&V(x,"x_m") is not null));
        }
        if(!list.SequenceEqual(SourceRows))SourceGrid.ItemsSource=SourceRows=list.ToArray();
        var placed=nodes.EnumerateArray().Where(n=>V(n,"x_m") is not null).Select(n=>new MapNode(n.GetProperty("name").GetString()!,V(n,"x_m")!.Value,V(n,"y_m")!.Value,n.GetProperty("alarm").ValueKind==JsonValueKind.True,n.GetProperty("connected").GetBoolean()&&n.GetProperty("alarm").ValueKind is JsonValueKind.True or JsonValueKind.False)).ToArray();
        bool map=placed.Length>1;MapColumn.Width=new(map?380:0);Map.Visibility=map?Visibility.Visible:Visibility.Collapsed;if(map)Map.Show(placed,drawn.ToArray());SourcePanel.Visibility=map||list.Count>0?Visibility.Visible:Visibility.Collapsed;
    }
    public IReadOnlyList<WidebandSourceRow> SourceRows {get;private set;}=[];
    /// <summary>One line for the whole list, and whether something in it needs attention.</summary>
    public (string Text,bool Attention) Summary()
    {
        int connected=rows.Count(r=>r.Connected),detect=rows.Count(r=>r.Detects),standby=rows.Count(r=>r.Connected&&r.Standby),alarm=rows.Count(r=>r.IsAlarm),trouble=rows.Count(r=>r.IsTrouble),weak=rows.Count(r=>r.IsWeak),gaps=rows.Count(r=>r.HasGaps),asleep=rows.Count(r=>r.Sleeps);
        var parts=new List<string>{$"{rows.Count} node{(rows.Count==1?"":"s")}",$"{connected} connected",$"{detect} detecting"};if(standby>0)parts.Add($"{standby} in standby");if(asleep>0)parts.Add($"{asleep} asleep");if(alarm>0)parts.Add($"{alarm} with an alarm");if(trouble>0)parts.Add($"{trouble} without a connection");if(weak>0)parts.Add($"{weak} with a weak signal");if(gaps>0)parts.Add($"{gaps} with gaps");
        parts.Add(RateText(rows.Sum(r=>r.Mbit))+" in all");return(string.Join("  ·  ",parts),trouble+weak+gaps>0);
    }
    private WidebandRow[] Targets=>Grid.SelectedItems.Count>0?Grid.SelectedItems.Cast<WidebandRow>().ToArray():rows.ToArray();
    private WidebandMode Chosen=>ManyMode.SelectedItem is ComboBoxItem{Tag:WidebandMode m}?m:WidebandMode.DetectorLines;
    private void UpdateButtons()
    {
        if(ClearSelection is null)return;var t=Targets;int chosen=Grid.SelectedItems.Count;string which=chosen>0?$"{chosen} selected":"all";
        ConnectMany.Content="Connect "+which;StartMany.Content="Start "+which;StopMany.Content="Stop "+which;DisconnectMany.Content="Disconnect "+which;ClearSelection.Visibility=chosen>0?Visibility.Visible:Visibility.Collapsed;
        RemoveMany.Visibility=chosen>0&&t.All(r=>!r.Known)?Visibility.Visible:Visibility.Collapsed;RemoveMany.IsEnabled=!busy;
        ConnectMany.IsEnabled=!busy&&t.Any(r=>!r.Known);StartMany.IsEnabled=!busy&&t.Any(r=>r.Mode!=Chosen.ToString());bool sleeping=t.Any(r=>r.Sleeps);WakeMany.Visibility=sleeping?Visibility.Visible:Visibility.Collapsed;WakeMany.Content="Wake "+which;WakeMany.IsEnabled=!busy;SleepMany.Content="Sleep "+which+"…";SleepMany.IsEnabled=!busy&&t.Any(r=>r.Known&&!r.Sleeps);
        StopMany.IsEnabled=!busy&&t.Any(r=>r.Known&&!r.Standby);DisconnectMany.IsEnabled=!busy&&t.Any(r=>r.Known);
        double mbit=new WidebandRequest(Chosen).UsualMbit(3)*t.Length;Cost.Text=t.Length==0?"":$"About {RateText(mbit)} for {t.Length} node{(t.Length==1?"":"s")}"+(Chosen==WidebandMode.DetectorBandsOnAlarm?" if all have an alarm":"")+(mbit>20?". One Wi-Fi channel carries about 26 Mbit/s":"");Cost.Foreground=WidebandPlot.Frozen(mbit>20?"#8A5A00":"#5D6B7E");
    }
    private async void Act(Func<Task> action){if(busy)return;busy=true;UpdateButtons();try{await action();}finally{busy=false;UpdateButtons();}}
    private static string[] Names(IEnumerable<WidebandRow> r)=>r.Select(x=>x.Name).ToArray();
    private void Connect(object sender,RoutedEventArgs e)=>Act(()=>Request(Names(Targets.Where(r=>!r.Known)),nameof(WidebandMode.Standby)));
    private void Start(object sender,RoutedEventArgs e)=>Act(()=>Request(Names(Targets),Chosen.ToString()));
    private void Stop(object sender,RoutedEventArgs e)=>Act(()=>Request(Names(Targets.Where(r=>r.Known&&!r.Sleeps)),nameof(WidebandMode.Standby)));
    private void Sleep(object sender,RoutedEventArgs e)=>WidebandSleep.Choose(SleepMany,s=>Act(()=>Sleeps(Names(Targets.Where(r=>r.Known&&!r.Sleeps)),s)));
    private void Wake(object sender,RoutedEventArgs e)=>Act(()=>Request(Names(Targets.Where(r=>r.Sleeps)),nameof(WidebandMode.Standby)));
    private void Disconnect(object sender,RoutedEventArgs e)=>Act(()=>Leave(Names(Targets.Where(r=>r.Known))));
    private void Remove(object sender,RoutedEventArgs e)=>Act(()=>Forget(Names(Targets)));
    private void Clear(object sender,RoutedEventArgs e)=>Grid.UnselectAll();
    private void Selected(object sender,SelectionChangedEventArgs e)=>UpdateButtons();
    private void ModeChanged(object sender,SelectionChangedEventArgs e)=>UpdateButtons();
    private void OpenNode(object sender,MouseButtonEventArgs e){if(ItemsControl.ContainerFromElement(Grid,(DependencyObject)e.OriginalSource) is DataGridRow{Item:WidebandRow r})Opened(r.Name);}
    private void Keys(object sender,KeyEventArgs e){if(e.Key==Key.Enter&&Grid.SelectedItem is WidebandRow r){e.Handled=true;Opened(r.Name);}else if(e.Key==Key.Escape)Grid.UnselectAll();}
}
