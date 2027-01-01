using System.Globalization;
using System.Text.Json;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
namespace MultiNodeDAQ.Desktop;

/// <summary>Deep sleep in the window: the choice of the interval, and what is said about a sleeping node.</summary>
internal static class WidebandSleep
{
    public static readonly (int Seconds,string Text)[] Intervals=[(60,"1 minute"),(300,"5 minutes"),(900,"15 minutes"),(3600,"1 hour"),(21600,"6 hours")];
    public static string Interval(int s)=>Intervals.FirstOrDefault(i=>i.Seconds==s).Text??(s%3600==0?$"{s/3600} hours":s%60==0?$"{s/60} minutes":$"{s} s");
    /// <summary>Opens the choice below the button.</summary>
    public static void Choose(Button button,Action<int> chosen)
    {
        var menu=new ContextMenu{PlacementTarget=button,Placement=PlacementMode.Bottom};menu.Items.Add(new MenuItem{Header="Sleep, and check in every",IsEnabled=false});
        foreach(var (seconds,text) in Intervals){var i=new MenuItem{Header=text};i.Click+=(_,_)=>chosen(seconds);menu.Items.Add(i);}
        button.ContextMenu=menu;menu.IsOpen=true;
    }
    /// <summary>In deep sleep or on the way there, because the user wants it.</summary>
    public static bool Wanted(JsonElement node)=>node.TryGetProperty("sleep",out var s)&&s.ValueKind==JsonValueKind.Object&&s.GetProperty("wanted").GetBoolean();
    /// <summary>Null for a node that is not in deep sleep. Trouble: it should have checked in by now.</summary>
    public static (string Text,bool Trouble,bool Wanted)? Of(JsonElement node)
    {
        if(!node.TryGetProperty("sleep",out var s)||s.ValueKind!=JsonValueKind.Object||!s.GetProperty("asleep").GetBoolean())return null;
        bool wanted=s.GetProperty("wanted").GetBoolean(),late=s.GetProperty("overdue").GetBoolean(),standby=(node.TryGetProperty("request",out var q)?q:node).GetProperty("mode").GetString()=="Standby";
        string next=Time(s.GetProperty("next_check_in"));
        return(late?$"No check-in, expected at {next}":wanted?$"Asleep, next check-in about {next}":$"{(standby?"Wakes":"Starts")} at the check-in, about {next}",late,wanted);
    }
    public static string Time(JsonElement t)
    {
        if(t.ValueKind!=JsonValueKind.String)return "?";var local=t.GetDateTimeOffset().ToLocalTime();return local.ToString(Math.Abs((local-DateTimeOffset.Now).TotalHours)>12?"ddd HH:mm":Math.Abs((local-DateTimeOffset.Now).TotalMinutes)<5?"HH:mm:ss":"HH:mm",CultureInfo.InvariantCulture);
    }
}
