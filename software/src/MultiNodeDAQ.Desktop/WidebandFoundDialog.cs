using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Microsoft.Win32;
namespace MultiNodeDAQ.Desktop;

/// <summary>A node that has answered on the network. TokenFile is the one among the files at hand that fits, or null.</summary>
public sealed record WidebandFoundNode(string Id,string Host,int Port,string Board,bool HasClient,bool Used,string? TokenFile);

public sealed class WidebandFoundRow(WidebandFoundNode node,string name) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public WidebandFoundNode Node {get;private set;}=node;
    public bool Add {get;set{field=value;PropertyChanged?.Invoke(this,new(nameof(Add)));}}=node.TokenFile is not null&&!node.HasClient;
    public string Name {get;set;}=name;
    public string Id=>Node.Id;
    public string Address=>Node.Host+":"+Node.Port;
    public string Board=>Node.Board;
    public bool Ready=>Node.TokenFile is not null;
    public string Token=>(Ready?"found":"missing")+(Node.HasClient?", in use by another program":"");
    internal void Update(WidebandFoundNode n){bool before=Ready;Node=n;if(Ready&&!before&&!n.HasClient)Add=true;if(!Ready)Add=false;PropertyChanged?.Invoke(this,new(null));}
}

/// <summary>Adds nodes that were found. The user gives a name and the token files. Which token belongs to which node is found out by itself.</summary>
public sealed class WidebandFoundDialog : Window
{
    private readonly Func<string[],Task<WidebandFoundNode[]>> find;
    private readonly Button add=new(){Content="Add",IsDefault=true};
    private string[] files=[];
    public IReadOnlyList<WidebandFoundRow> Rows {get;}
    public IReadOnlyList<(string Name,WidebandFoundNode Node)> Chosen=>Rows.Where(r=>r.Add&&r.Ready).Select(r=>(r.Name.Trim(),r.Node)).ToArray();
    public WidebandFoundDialog(Func<string[],Task<WidebandFoundNode[]>> search,Func<int,string[]> names,WidebandFoundNode[] found)
    {
        find=search;string[] free=names(found.Length);Rows=found.Select((f,i)=>new WidebandFoundRow(f,free[i])).ToArray();
        Title="New wideband nodes";Width=760;SizeToContent=SizeToContent.Height;WindowStartupLocation=WindowStartupLocation.CenterOwner;ResizeMode=ResizeMode.NoResize;var panel=new StackPanel{Margin=new Thickness(18)};Content=panel;
        panel.Children.Add(new TextBlock{Text="These nodes have answered on the network. Choose their access token files, all at once if you like. The program finds out which one belongs to which node, and copies it into your local application data.",TextWrapping=TextWrapping.Wrap});
        var browse=new Button{Content="Access token files…",HorizontalAlignment=HorizontalAlignment.Left};browse.Click+=async(_,_)=>{var o=new OpenFileDialog{Title="Access tokens of the nodes",Filter="Text file|*.txt|All files|*.*",Multiselect=true};if(o.ShowDialog(this)!=true)return;try{await UseAsync(o.FileNames);}catch(Exception e) when(e is not OutOfMemoryException){MessageBox.Show(this,e.Message,Title,MessageBoxButton.OK,MessageBoxImage.Warning);}};panel.Children.Add(browse);
        var grid=new DataGrid{ItemsSource=Rows,AutoGenerateColumns=false,CanUserAddRows=false,CanUserDeleteRows=false,CanUserReorderColumns=false,CanUserSortColumns=false,HeadersVisibility=DataGridHeadersVisibility.Column,GridLinesVisibility=DataGridGridLinesVisibility.Horizontal,Background=System.Windows.Media.Brushes.White,RowHeight=32,MaxHeight=420,Margin=new Thickness(3,6,3,6)};
        var tick=new FrameworkElementFactory(typeof(CheckBox));tick.SetValue(VerticalAlignmentProperty,VerticalAlignment.Center);tick.SetValue(HorizontalAlignmentProperty,HorizontalAlignment.Center);tick.SetBinding(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty,new Binding("Add"){Mode=BindingMode.TwoWay,UpdateSourceTrigger=UpdateSourceTrigger.PropertyChanged});tick.SetBinding(IsEnabledProperty,new Binding("Ready"));
        grid.Columns.Add(new DataGridTemplateColumn{Header="Add",Width=46,CellTemplate=new(){VisualTree=tick}});
        var edit=new FrameworkElementFactory(typeof(TextBox));edit.SetValue(BorderThicknessProperty,new Thickness(0,0,0,1));edit.SetValue(PaddingProperty,new Thickness(2));edit.SetValue(MarginProperty,new Thickness(4,0,4,0));edit.SetValue(MinHeightProperty,0.0);edit.SetValue(VerticalAlignmentProperty,VerticalAlignment.Center);edit.SetBinding(TextBox.TextProperty,new Binding("Name"){Mode=BindingMode.TwoWay,UpdateSourceTrigger=UpdateSourceTrigger.PropertyChanged});
        grid.Columns.Add(new DataGridTemplateColumn{Header="Name",Width=new(1,DataGridLengthUnitType.Star),CellTemplate=new(){VisualTree=edit}});
        foreach(var (head,path,width) in new[]{("Identity (MAC address)","Id",150.0),("Address","Address",150),("Board","Board",80),("Access token","Token",150)})
        {
            var style=new Style(typeof(TextBlock));style.Setters.Add(new Setter(VerticalAlignmentProperty,VerticalAlignment.Center));style.Setters.Add(new Setter(MarginProperty,new Thickness(6,0,6,0)));style.Setters.Add(new Setter(TextBlock.TextTrimmingProperty,TextTrimming.CharacterEllipsis));style.Setters.Add(new Setter(ToolTipProperty,new Binding(path)));
            grid.Columns.Add(new DataGridTextColumn{Header=head,Binding=new Binding(path){Mode=BindingMode.OneWay},Width=width,IsReadOnly=true,ElementStyle=style});
        }
        panel.Children.Add(grid);var buttons=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right};add.Click+=(_,_)=>DialogResult=true;buttons.Children.Add(new Button{Content="Cancel",IsCancel=true});buttons.Children.Add(add);panel.Children.Add(buttons);
        foreach(var r in Rows)r.PropertyChanged+=(_,_)=>Count();Count();
    }
    private void Count(){int n=Chosen.Count;add.Content=n==0?"Add":n==1?"Add 1 node":$"Add {n} nodes";add.IsEnabled=n>0;}
    /// <summary>Tries these token files too. Rows keep their place and name.</summary>
    public async Task UseAsync(string[] more)
    {
        files=files.Concat(more).Distinct().ToArray();var now=(await find(files)).ToDictionary(f=>f.Id);foreach(var r in Rows)if(now.TryGetValue(r.Id,out var f))r.Update(f);
    }
}
