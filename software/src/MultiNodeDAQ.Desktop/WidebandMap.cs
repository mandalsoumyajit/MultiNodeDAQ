using System.Globalization;
using System.Windows;
using System.Windows.Media;
namespace MultiNodeDAQ.Desktop;

public sealed record MapNode(string Name,double X,double Y,bool Alarm,bool Detects);
/// <param name="Path">The last point is the newest one.</param>
public sealed record MapSource(string Text,Point[] Path,double Radius,bool Current);

/// <summary>Nodes and sources from above, with the same scale in both directions.</summary>
public sealed class WidebandMap : FrameworkElement
{
    private static readonly Brush Ink=WidebandPlot.Frozen("#233044"),Soft=WidebandPlot.Frozen("#5D6B7E"),Line=WidebandPlot.Frozen("#E3E8EE"),Alarm=WidebandPlot.Frozen("#B3261E"),Source=WidebandPlot.Frozen("#2A62C4"),Area=WidebandPlot.Frozen("#302A62C4"),Gone=WidebandPlot.Frozen("#A9B4C2");
    private MapNode[] nodes=[];
    private MapSource[] sources=[];
    public IReadOnlyList<MapNode> Nodes=>nodes;
    public IReadOnlyList<MapSource> Sources=>sources;
    public WidebandMap(){ClipToBounds=true;}
    public void Show(MapNode[] n,MapSource[] s){nodes=n;sources=s;InvalidateVisual();}
    private static FormattedText Format(string s,Brush brush,double size)=>new(s,CultureInfo.InvariantCulture,FlowDirection.LeftToRight,new Typeface("Segoe UI"),size,brush,1.25);
    protected override void OnRender(DrawingContext dc)
    {
        double w=ActualWidth,h=ActualHeight;dc.DrawRectangle(Brushes.White,new Pen(WidebandPlot.Frozen("#DCE1E8"),1),new Rect(0,0,w,h));if(w<80||h<80||nodes.Length==0)return;
        double x0=nodes.Min(n=>n.X),x1=nodes.Max(n=>n.X),y0=nodes.Min(n=>n.Y),y1=nodes.Max(n=>n.Y),room=Math.Max(1,.3*Math.Max(x1-x0,y1-y0));x0-=room;x1+=room;y0-=room;y1+=room;
        var box=new Rect(44,8,w-54,h-34);double scale=Math.Min(box.Width/(x1-x0),box.Height/(y1-y0)),cx=(x0+x1)/2,cy=(y0+y1)/2;Point At(double x,double y)=>new(box.X+box.Width/2+(x-cx)*scale,box.Y+box.Height/2-(y-cy)*scale);
        double wide=box.Width/scale/2,high=box.Height/scale/2;var grid=new Pen(Line,1);
        foreach(double v in WidebandPlot.Ticks(cx-wide,cx+wide,6)){double x=At(v,0).X;dc.DrawLine(grid,new(x,box.Top),new(x,box.Bottom));var t=Format(v.ToString("#,0.##",CultureInfo.InvariantCulture),Soft,10);dc.DrawText(t,new(x-t.Width/2,box.Bottom+2));}
        foreach(double v in WidebandPlot.Ticks(cy-high,cy+high,4)){double y=At(0,v).Y;dc.DrawLine(grid,new(box.Left,y),new(box.Right,y));var t=Format(v.ToString("#,0.##",CultureInfo.InvariantCulture),Soft,10);dc.DrawText(t,new(box.Left-t.Width-4,y-t.Height/2));}
        var unit=Format("x, y (m)",Soft,10);dc.DrawText(unit,new(4,h-unit.Height-3));dc.PushClip(new RectangleGeometry(box));
        foreach(var s in sources.Where(s=>s.Path.Length>0).OrderBy(s=>s.Current))
        {
            var points=s.Path.Select(p=>At(p.X,p.Y)).ToArray();
            if(points.Length>1){var g=new StreamGeometry();using(var c=g.Open()){c.BeginFigure(points[0],false,false);c.PolyLineTo(points[1..],true,true);}g.Freeze();dc.DrawGeometry(null,new Pen(s.Current?Source:Gone,2),g);}
            if(s.Current)dc.DrawEllipse(Area,new Pen(Source,1),points[^1],s.Radius*scale,s.Radius*scale);
        }
        bool names=nodes.Length<=60;
        foreach(var n in nodes){var p=At(n.X,n.Y);dc.DrawEllipse(n.Alarm?Alarm:n.Detects?Soft:Brushes.White,new Pen(n.Alarm?Alarm:Soft,1.2),p,4.5,4.5);if(names)dc.DrawText(Format(n.Name,n.Alarm?Alarm:Soft,10),new(p.X+7,p.Y-7));}
        foreach(var s in sources.Where(s=>s.Current&&s.Path.Length>0)){var p=At(s.Path[^1].X,s.Path[^1].Y);dc.DrawEllipse(Source,null,p,4,4);var t=Format(s.Text,Source,11);t.SetFontWeight(FontWeights.SemiBold);dc.DrawText(t,new(Math.Min(p.X+8,box.Right-t.Width),p.Y+3));}
        dc.Pop();
    }
}
